using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace AssetStudio
{
    public sealed class MinMaxAABB
    {
        public Vector3 m_Min;
        public Vector3 m_Max;

        public MinMaxAABB(BinaryReader reader)
        {
            m_Min = reader.ReadVector3();
            m_Max = reader.ReadVector3();
        }
    }

    public sealed class CompressedMesh
    {
        public PackedFloatVector m_Vertices;
        public PackedFloatVector m_UV;
        public PackedFloatVector? m_BindPoses;
        public PackedFloatVector m_Normals;
        public PackedFloatVector m_Tangents;
        public PackedIntVector m_Weights;
        public PackedIntVector m_NormalSigns;
        public PackedIntVector m_TangentSigns;
        public PackedFloatVector? m_FloatColors;
        public PackedIntVector m_BoneIndices;
        public PackedIntVector m_Triangles;
        public PackedIntVector? m_Colors;
        public uint m_UVInfo;

        public CompressedMesh()
        {
            m_Vertices = new PackedFloatVector();
            m_UV = new PackedFloatVector();
            m_Normals = new PackedFloatVector();
            m_Tangents = new PackedFloatVector();
            m_Weights = new PackedIntVector();
            m_NormalSigns = new PackedIntVector();
            m_TangentSigns = new PackedIntVector();
            m_BoneIndices = new PackedIntVector();
            m_Triangles = new PackedIntVector();
        }

        public CompressedMesh(ObjectReader reader)
        {
            var version = reader.version;

            m_Vertices = new PackedFloatVector(reader);
            m_UV = new PackedFloatVector(reader);
            if (version[0] < 5)
            {
                m_BindPoses = new PackedFloatVector(reader);
            }
            m_Normals = new PackedFloatVector(reader);
            m_Tangents = new PackedFloatVector(reader);
            m_Weights = new PackedIntVector(reader);
            m_NormalSigns = new PackedIntVector(reader);
            m_TangentSigns = new PackedIntVector(reader);
            if (version[0] >= 5)
            {
                m_FloatColors = new PackedFloatVector(reader);
            }
            m_BoneIndices = new PackedIntVector(reader);
            m_Triangles = new PackedIntVector(reader);
            if (version[0] > 3 || (version[0] == 3 && version[1] >= 5)) //3.5 and up
            {
                if (version[0] < 5)
                {
                    m_Colors = new PackedIntVector(reader);
                }
                else
                {
                    m_UVInfo = reader.ReadUInt32();
                }
            }
        }
    }

    public sealed class StreamInfo
    {
        public uint channelMask;
        public uint offset;
        public uint stride;
        public uint align;
        public byte dividerOp;
        public ushort frequency;

        public StreamInfo() { }

        public StreamInfo(ObjectReader reader)
        {
            var version = reader.version;

            channelMask = reader.ReadUInt32();
            offset = reader.ReadUInt32();

            if (version[0] < 4) //4.0 down
            {
                stride = reader.ReadUInt32();
                align = reader.ReadUInt32();
            }
            else
            {
                stride = reader.ReadByte();
                dividerOp = reader.ReadByte();
                frequency = reader.ReadUInt16();
            }
        }
    }

    public sealed class ChannelInfo
    {
        public byte stream;
        public byte offset;
        public byte format;
        public byte dimension;

        // Unity stores the source dimension in the high nibble for padded attributes.
        internal byte dimensionFlags;
        internal byte SerializedDimension
        {
            get => (byte)(dimensionFlags | dimension);
            set
            {
                dimensionFlags = (byte)(value & 0xF0);
                dimension = (byte)(value & 0x0F);
            }
        }

        public ChannelInfo() { }

        public ChannelInfo(ObjectReader reader)
        {
            stream = reader.ReadByte();
            offset = reader.ReadByte();
            format = reader.ReadByte();
            SerializedDimension = reader.ReadByte();
        }
    }

    public sealed class VertexData
    {
        public uint m_CurrentChannels;
        public uint m_VertexCount;
        public ChannelInfo[] m_Channels = Array.Empty<ChannelInfo>();
        public StreamInfo[] m_Streams = Array.Empty<StreamInfo>();
        public byte[] m_DataSize = Array.Empty<byte>();
        internal long m_DeferredDataOffset = -1;
        internal int m_DeferredDataByteSize;

        public VertexData() { }

        public VertexData(ObjectReader reader) : this(reader, canDeferInlineData: false) { }

        internal VertexData(ObjectReader reader, bool canDeferInlineData)
        {
            var version = reader.version;

            if (version[0] < 2018)//2018 down
            {
                m_CurrentChannels = reader.ReadUInt32();
            }

            m_VertexCount = reader.ReadUInt32();

            if (version[0] >= 4) //4.0 and up
            {
                var m_ChannelsSize = reader.ReadInt32();
                reader.CheckArrayLength(m_ChannelsSize, 4);
                m_Channels = new ChannelInfo[m_ChannelsSize];
                for (int i = 0; i < m_ChannelsSize; i++)
                {
                    m_Channels[i] = new ChannelInfo(reader);
                }
            }

            if (version[0] < 5) //5.0 down
            {
                if (version[0] < 4)
                {
                    m_Streams = new StreamInfo[4];
                }
                else
                {
                    var streamCount = reader.ReadInt32();
                    reader.CheckArrayLength(streamCount, 12);
                    m_Streams = new StreamInfo[streamCount];
                }

                for (int i = 0; i < m_Streams.Length; i++)
                {
                    m_Streams[i] = new StreamInfo(reader);
                }

                if (version[0] < 4) //4.0 down
                {
                    GetChannels(version);
                }
            }
            else //5.0 and up
            {
                GetStreams(version);
            }

            if (canDeferInlineData)
            {
                int dataLen = reader.ReadInt32();
                reader.CheckArrayLength(dataLen);
                long remainingInObject = reader.RemainingBytes;
                const int DeferredThresholdBytes = 16384;
                if (dataLen >= DeferredThresholdBytes
                    && dataLen <= remainingInObject
                    && reader.BaseStream.CanSeek
                    && reader.Position >= 0
                    && reader.Position + dataLen <= reader.BaseStream.Length)
                {
                    m_DeferredDataOffset = reader.Position;
                    m_DeferredDataByteSize = dataLen;
                    reader.Position += dataLen;
                    m_DataSize = Array.Empty<byte>();
                }
                else
                {
                    m_DataSize = dataLen > 0 ? reader.ReadBytes(dataLen) : Array.Empty<byte>();
                }
            }
            else
            {
                m_DataSize = reader.ReadUInt8Array();
            }
            reader.AlignStream();
        }

        internal void GetStreams(int[] version)
        {
            int streamCount = 0;
            for (int i = 0; i < m_Channels.Length; i++)
            {
                int nextStream = m_Channels[i].stream + 1;
                if (nextStream > streamCount)
                {
                    streamCount = nextStream;
                }
            }
            m_Streams = new StreamInfo[streamCount];
            ulong offset = 0;
            for (int s = 0; s < streamCount; s++)
            {
                uint chnMask = 0;
                ulong stride = 0;
                for (int chn = 0; chn < m_Channels.Length; chn++)
                {
                    var m_Channel = m_Channels[chn];
                    if (m_Channel.stream == s)
                    {
                        if (m_Channel.dimension > 0)
                        {
                            if (chn >= 32)
                            {
                                continue;
                            }
                            if (version[0] < 2018 && chn == 2 && m_Channel.format == 2) //kShaderChannelColor && kChannelFormatColor
                            {
                                m_Channel.dimension = 4;
                            }
                            MeshHelper.VertexFormat vertexFormat;
                            uint formatSize;
                            try
                            {
                                vertexFormat = MeshHelper.ToVertexFormat(m_Channel.format, version);
                                formatSize = MeshHelper.GetFormatSize(vertexFormat);
                            }
                            catch (ArgumentOutOfRangeException ex)
                            {
                                throw new InvalidDataException($"Invalid mesh vertex channel format {m_Channel.format}.", ex);
                            }
                            chnMask |= 1u << chn;
                            stride += (ulong)m_Channel.dimension * formatSize;
                            if (stride > uint.MaxValue)
                            {
                                throw new InvalidDataException($"Vertex stream stride overflow ({stride}).");
                            }
                        }
                    }
                }
                if (offset > uint.MaxValue)
                {
                    throw new InvalidDataException($"Vertex stream offset overflow ({offset}).");
                }
                m_Streams[s] = new StreamInfo
                {
                    channelMask = chnMask,
                    offset = (uint)offset,
                    stride = (uint)stride,
                    dividerOp = 0,
                    frequency = 0
                };
                if (stride > 0 && m_VertexCount > (ulong.MaxValue - offset) / stride)
                {
                    throw new InvalidDataException($"Vertex stream size overflow (vertexCount={m_VertexCount}, stride={stride}).");
                }
                offset += m_VertexCount * stride;
                //static size_t AlignStreamSize (size_t size) { return (size + (kVertexStreamAlign-1)) & ~(kVertexStreamAlign-1); }
                if (offset > ulong.MaxValue - 15UL)
                {
                    throw new InvalidDataException($"Vertex stream aligned offset overflow ({offset}).");
                }
                offset = (offset + 15UL) & ~15UL;
            }
        }

        private void GetChannels(int[] version)
        {
            m_Channels = new ChannelInfo[6];
            for (int i = 0; i < 6; i++)
            {
                m_Channels[i] = new ChannelInfo();
            }
            for (var s = 0; s < m_Streams.Length; s++)
            {
                var m_Stream = m_Streams[s];
                uint channelMask = m_Stream.channelMask;
                byte offset = 0;
                for (int i = 0; i < 6; i++)
                {
                    if ((channelMask & (1u << i)) != 0)
                    {
                        var m_Channel = m_Channels[i];
                        m_Channel.stream = (byte)s;
                        m_Channel.offset = offset;
                        switch (i)
                        {
                            case 0: //kShaderChannelVertex
                            case 1: //kShaderChannelNormal
                                m_Channel.format = 0; //kChannelFormatFloat
                                m_Channel.dimension = 3;
                                break;
                            case 2: //kShaderChannelColor
                                m_Channel.format = 2; //kChannelFormatColor
                                m_Channel.dimension = 4;
                                break;
                            case 3: //kShaderChannelTexCoord0
                            case 4: //kShaderChannelTexCoord1
                                m_Channel.format = 0; //kChannelFormatFloat
                                m_Channel.dimension = 2;
                                break;
                            case 5: //kShaderChannelTangent
                                m_Channel.format = 0; //kChannelFormatFloat
                                m_Channel.dimension = 4;
                                break;
                        }
                        offset += (byte)(m_Channel.dimension * MeshHelper.GetFormatSize(MeshHelper.ToVertexFormat(m_Channel.format, version)));
                    }
                }
            }
        }
    }

    public sealed class BoneWeights4
    {
        public float[] weight;
        public int[] boneIndex;

        public BoneWeights4()
        {
            weight = new float[4];
            boneIndex = new int[4];
        }

        public BoneWeights4(ObjectReader reader)
        {
            weight = reader.ReadSingleArray(4);
            boneIndex = reader.ReadInt32Array(4);
        }
    }

    public sealed class BlendShapeVertex
    {
        public Vector3 vertex;
        public Vector3 normal;
        public Vector3 tangent;
        public uint index;

        public BlendShapeVertex() { }

        public BlendShapeVertex(ObjectReader reader)
        {
            vertex = reader.ReadVector3();
            normal = reader.ReadVector3();
            tangent = reader.ReadVector3();
            index = reader.ReadUInt32();
        }
    }

    public sealed class MeshBlendShape
    {
        public uint firstVertex;
        public uint vertexCount;
        public bool hasNormals;
        public bool hasTangents;

        public MeshBlendShape() { }

        public MeshBlendShape(ObjectReader reader)
        {
            var version = reader.version;

            if (version[0] == 4 && version[1] < 3) //4.3 down
            {
                var name = reader.ReadAlignedString();
            }
            firstVertex = reader.ReadUInt32();
            vertexCount = reader.ReadUInt32();
            if (version[0] == 4 && version[1] < 3) //4.3 down
            {
                var aabbMinDelta = reader.ReadVector3();
                var aabbMaxDelta = reader.ReadVector3();
            }
            hasNormals = reader.ReadBoolean();
            hasTangents = reader.ReadBoolean();
            if (version[0] > 4 || (version[0] == 4 && version[1] >= 3)) //4.3 and up
            {
                reader.AlignStream();
            }
        }
    }

    public sealed class MeshBlendShapeChannel
    {
        public string name;
        public uint nameHash;
        public int frameIndex;
        public int frameCount;

        public MeshBlendShapeChannel()
        {
            name = string.Empty;
        }

        public MeshBlendShapeChannel(ObjectReader reader)
        {
            name = reader.ReadAlignedString();
            nameHash = reader.ReadUInt32();
            frameIndex = reader.ReadInt32();
            frameCount = reader.ReadInt32();
        }
    }

    public sealed class BlendShapeData
    {
        public BlendShapeVertex[] vertices = Array.Empty<BlendShapeVertex>();
        public MeshBlendShape[] shapes = Array.Empty<MeshBlendShape>();
        public MeshBlendShapeChannel[] channels = Array.Empty<MeshBlendShapeChannel>();
        public float[] fullWeights = Array.Empty<float>();

        public BlendShapeData() { }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private readonly struct BlendShapeVertexRaw
        {
            public readonly Vector3 vertex;
            public readonly Vector3 normal;
            public readonly Vector3 tangent;
            public readonly uint index;
        }

        private static BlendShapeVertex[] ReadBlendShapeVertices(ObjectReader reader, int numVerts)
        {
            if (numVerts == 0)
            {
                return Array.Empty<BlendShapeVertex>();
            }

            const int StructByteSize = 40;
            const int MaxBatchVerts = 65536;
            var result = new BlendShapeVertex[numVerts];
            int batchVerts = Math.Min(numVerts, MaxBatchVerts);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(batchVerts * StructByteSize);
            try
            {
                bool needsSwap = reader.Endian == EndianType.BigEndian == BitConverter.IsLittleEndian;
                int offset = 0;
                while (offset < numVerts)
                {
                    int count = Math.Min(batchVerts, numVerts - offset);
                    int byteCount = count * StructByteSize;
                    Span<byte> span = buffer.AsSpan(0, byteCount);
                    reader.BaseStream.ReadExactly(span);

                    if (needsSwap)
                    {
                        Span<uint> words = MemoryMarshal.Cast<byte, uint>(span);
                        for (int w = 0; w < words.Length; w++)
                        {
                            words[w] = BinaryPrimitives.ReverseEndianness(words[w]);
                        }
                    }

                    ReadOnlySpan<BlendShapeVertexRaw> rawVerts = MemoryMarshal.Cast<byte, BlendShapeVertexRaw>(span);
                    for (int i = 0; i < count; i++)
                    {
                        ref readonly BlendShapeVertexRaw raw = ref rawVerts[i];
                        result[offset + i] = new BlendShapeVertex
                        {
                            vertex = raw.vertex,
                            normal = raw.normal,
                            tangent = raw.tangent,
                            index = raw.index
                        };
                    }

                    offset += count;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            return result;
        }

        public BlendShapeData(ObjectReader reader)
        {
            var version = reader.version;

            if (version[0] > 4 || (version[0] == 4 && version[1] >= 3)) //4.3 and up
            {
                int numVerts = reader.ReadInt32();
                reader.CheckArrayLength(numVerts, 40);
                vertices = ReadBlendShapeVertices(reader, numVerts);

                int numShapes = reader.ReadInt32();
                reader.CheckArrayLength(numShapes, 12);
                shapes = new MeshBlendShape[numShapes];
                for (int i = 0; i < numShapes; i++)
                {
                    shapes[i] = new MeshBlendShape(reader);
                }

                int numChannels = reader.ReadInt32();
                reader.CheckArrayLength(numChannels, 16);
                channels = new MeshBlendShapeChannel[numChannels];
                for (int i = 0; i < numChannels; i++)
                {
                    channels[i] = new MeshBlendShapeChannel(reader);
                }

                fullWeights = reader.ReadSingleArray();
            }
            else
            {
                var m_ShapesSize = reader.ReadInt32();
                reader.CheckArrayLength(m_ShapesSize, 38);
                var m_Shapes = new MeshBlendShape[m_ShapesSize];
                for (int i = 0; i < m_ShapesSize; i++)
                {
                    m_Shapes[i] = new MeshBlendShape(reader);
                }
                reader.AlignStream();
                var m_ShapeVerticesSize = reader.ReadInt32();
                reader.CheckArrayLength(m_ShapeVerticesSize, 40);
                _ = ReadBlendShapeVertices(reader, m_ShapeVerticesSize); //MeshBlendShapeVertex
            }
        }
    }

    public enum GfxPrimitiveType
    {
        Triangles = 0,
        TriangleStrip = 1,
        Quads = 2,
        Lines = 3,
        LineStrip = 4,
        Points = 5
    };

    public sealed class SubMesh
    {
        public uint firstByte;
        public uint indexCount;
        public GfxPrimitiveType topology;
        public uint triangleCount;
        public uint baseVertex;
        public uint firstVertex;
        public uint vertexCount;
        public AABB? localAABB;

        public SubMesh() { }

        public SubMesh(ObjectReader reader)
        {
            var version = reader.version;

            firstByte = reader.ReadUInt32();
            indexCount = reader.ReadUInt32();
            topology = (GfxPrimitiveType)reader.ReadInt32();

            if (version[0] < 4) //4.0 down
            {
                triangleCount = reader.ReadUInt32();
            }

            if (version[0] > 2017 || (version[0] == 2017 && version[1] >= 3)) //2017.3 and up
            {
                baseVertex = reader.ReadUInt32();
            }

            if (version[0] >= 3) //3.0 and up
            {
                firstVertex = reader.ReadUInt32();
                vertexCount = reader.ReadUInt32();
                localAABB = new AABB(reader);
            }
        }
    }

    public sealed partial class Mesh : NamedObject
    {
        public static bool LazyLoadMeshData { get; set; } = true;

        private bool m_Use16BitIndices = true;
        public SubMesh[] m_SubMeshes;
        private uint[] m_IndexBuffer = Array.Empty<uint>();
        private long m_DeferredIndexBufferOffset = -1;
        private int m_DeferredIndexBufferByteSize;
        private EndianType m_DeferredReaderEndian = EndianType.LittleEndian;
        public BlendShapeData? m_Shapes;
        public Matrix4x4[]? m_BindPose;
        public uint[] m_BoneNameHashes = Array.Empty<uint>();
        public uint[] m_VariableBoneCountWeights = Array.Empty<uint>();
        public int m_VertexCount;
        public float[]? m_Vertices;
        public BoneWeights4[]? m_Skin;
        public float[]? m_Normals;
        public float[]? m_Colors;
        public float[] m_UV0 = Array.Empty<float>();
        public float[]? m_UV1;
        public float[]? m_UV2;
        public float[]? m_UV3;
        public float[]? m_UV4;
        public float[]? m_UV5;
        public float[]? m_UV6;
        public float[]? m_UV7;
        public float[]? m_Tangents;
        public VertexData? m_VertexData;
        public CompressedMesh? m_CompressedMesh;
        public StreamingInfo? m_StreamData;
        public int m_MeshUsageFlags;
        public int m_CookingOptions;
        public bool m_PreBakeConvexCollisionMesh;
        public bool m_PreBakeTriangleCollisionMesh;
        public float m_MeshLodSlope;
        public float m_MeshLodBias;
        public int m_MeshLodNumLevels;
        public bool m_GenerateGeometryBuffer;
        public bool m_HasVirtualGeometryMesh;
        public TuanjieVirtualGeometryData? TuanjieVirtualGeometry { get; set; }
        public TuanjieVirtualGeometryDecodedMesh? DecodedVirtualGeometry { get; private set; }
        private bool m_DataProcessed;
        private bool m_CompressedColorsAdjusted;
        private bool m_IsCollisionMeshOnly;
        private uint[]? m_OriginalSubMeshIndexCounts;
        private SubMesh[]? m_OriginalSubMeshes;
        private object? m_ProcessLock = new object();
        private int m_ProcessedDataPinCount;
        private bool m_ReleaseProcessedDataDeferred;

        public bool IsDataProcessed => System.Threading.Volatile.Read(ref m_DataProcessed);

        public bool CanReleaseProcessedData
        {
            get
            {
                bool hasInlineReader = assetsFile?.reader?.BaseStream != null
                    && assetsFile.reader.BaseStream.CanRead
                    && assetsFile.reader.BaseStream.CanSeek;
                bool indexCanBeRestored = m_DeferredIndexBufferByteSize <= 0 || hasInlineReader;
                if (!indexCanBeRestored)
                {
                    return false;
                }

                bool versionSupportsReprocess = version != null
                    && version.Length >= 2
                    && (version[0] > 3 || (version[0] == 3 && version[1] >= 5));
                bool hasVertexDataSource = m_VertexData != null
                    && (!string.IsNullOrEmpty(m_StreamData?.path)
                        || (m_VertexData.m_DataSize != null && m_VertexData.m_DataSize.Length > 0)
                        || (m_VertexData.m_DeferredDataByteSize > 0 && hasInlineReader));
                bool hasCompressedSource = m_CompressedMesh != null
                    && ((m_CompressedMesh.m_Vertices?.m_NumItems ?? 0) > 0
                        || (m_CompressedMesh.m_Triangles?.m_NumItems ?? 0) > 0);
                bool hasVgSource = TuanjieVirtualGeometry != null && TuanjieVirtualGeometry.HasClusterPages;
                return (versionSupportsReprocess && hasVertexDataSource) || hasCompressedSource || hasVgSource;
            }
        }

        public List<uint> m_Indices = new List<uint>();

        private static void SkipBytesChecked(ObjectReader reader, long byteCount)
        {
            if (byteCount < 0 || reader.RemainingBytes < byteCount || (reader.BaseStream.CanSeek && reader.BaseStream.Length - reader.Position < byteCount))
            {
                throw new EndOfStreamException($"Cannot skip {byteCount} bytes; only {reader.RemainingBytes} bytes remain in mesh object.");
            }
            reader.Position += byteCount;
        }

        private static TuanjieVirtualGeometryData? ReadTuanjieMeshExtraData(ObjectReader reader)
        {
            // Tuanjie inserts GIFacetMesh, GISDFMesh, and SharedClusterData between m_KeepIndices and m_IndexFormat.
            // 1) GIFacetMesh: MinMaxAABB (24B) + bool m_doubleSide (aligned) + vector<GIFacetInfo> (52B each aligned)
            SkipBytesChecked(reader, 24);
            _ = reader.ReadBoolean();
            reader.AlignStream();
            int facetCount = reader.ReadInt32();
            reader.CheckArrayLength(facetCount, 52);
            for (int i = 0; i < facetCount; i++)
            {
                SkipBytesChecked(reader, 48); // Matrix3x4f
                _ = reader.ReadByte(); // orientation
                reader.AlignStream();
            }

            // 2) GISDFMesh: AABB (24B) + float sdfGenBias (4B) + bool is2Sided (aligned) + vector<GISDFMeshLOD>
            SkipBytesChecked(reader, 28);
            _ = reader.ReadBoolean();
            reader.AlignStream();
            int lodCount = reader.ReadInt32();
            reader.CheckArrayLength(lodCount, 52);
            for (int i = 0; i < lodCount; i++)
            {
                SkipBytesChecked(reader, 44); // 3x uint brickMappingSize + 6x float scale/bias + 2x float SDFDecodeScale/Bias
                int brickIdsCount = reader.ReadInt32();
                reader.CheckArrayLength(brickIdsCount, 4);
                SkipBytesChecked(reader, (long)brickIdsCount * 4);
                int brickDataCount = reader.ReadInt32();
                reader.CheckArrayLength(brickDataCount);
                SkipBytesChecked(reader, brickDataCount);
                reader.AlignStream();
            }
            reader.AlignStream();

            // 3) SharedClusterData: int m_LightmapUseUV1 + rootClusterPage + hierarchyNodes (416B) + pageStreamingInfos (24B) + pageIndicesOfDependencies + streamableClusterPageSize
            int lightmapUseUV1 = reader.ReadInt32();
            int rootPageSize = reader.ReadInt32();
            reader.CheckArrayLength(rootPageSize);
            byte[] rootClusterPage = rootPageSize > 0 ? reader.ReadBytes(rootPageSize) : Array.Empty<byte>();
            reader.AlignStream();

            int hierarchyNodeCount = reader.ReadInt32();
            reader.CheckArrayLength(hierarchyNodeCount, TuanjieVirtualGeometryDecoder.HierarchyNodeByteSize);
            var hierarchyNodes = hierarchyNodeCount > 0 ? new TuanjieVgHierarchyNode[hierarchyNodeCount] : Array.Empty<TuanjieVgHierarchyNode>();
            if (hierarchyNodeCount > 0)
            {
                Span<byte> nodeBytes = stackalloc byte[TuanjieVirtualGeometryDecoder.HierarchyNodeByteSize];
                for (int i = 0; i < hierarchyNodeCount; i++)
                {
                    int read = reader.BaseStream.ReadAtLeast(nodeBytes, nodeBytes.Length, throwOnEndOfStream: false);
                    if (read < nodeBytes.Length)
                    {
                        throw new InvalidDataException($"Hierarchy node requires {nodeBytes.Length} bytes, got {read}.");
                    }
                    hierarchyNodes[i] = TuanjieVirtualGeometryDecoder.ParseHierarchyNode(nodeBytes);
                }
            }

            int pageStreamingInfoCount = reader.ReadInt32();
            reader.CheckArrayLength(pageStreamingInfoCount, TuanjieVirtualGeometryDecoder.PageStreamingInfoByteSize);
            var pageInfos = pageStreamingInfoCount > 0 ? new TuanjieVgPageStreamingInfo[pageStreamingInfoCount] : Array.Empty<TuanjieVgPageStreamingInfo>();
            if (pageStreamingInfoCount > 0)
            {
                Span<byte> infoBytes = stackalloc byte[TuanjieVirtualGeometryDecoder.PageStreamingInfoByteSize];
                for (int i = 0; i < pageStreamingInfoCount; i++)
                {
                    int read = reader.BaseStream.ReadAtLeast(infoBytes, infoBytes.Length, throwOnEndOfStream: false);
                    if (read < infoBytes.Length)
                    {
                        throw new InvalidDataException($"Page streaming info requires {infoBytes.Length} bytes, got {read}.");
                    }
                    pageInfos[i] = TuanjieVirtualGeometryDecoder.ParsePageStreamingInfo(infoBytes);
                }
            }

            int depIndicesCount = reader.ReadInt32();
            reader.CheckArrayLength(depIndicesCount, 4);
            uint[] depIndices = depIndicesCount > 0 ? reader.ReadUInt32Array(depIndicesCount) : Array.Empty<uint>();

            int streamableClusterSize = reader.ReadInt32();
            reader.CheckArrayLength(streamableClusterSize);
            byte[] streamablePageData = streamableClusterSize > 0 ? reader.ReadBytes(streamableClusterSize) : Array.Empty<byte>();
            reader.AlignStream();

            if (rootClusterPage.Length == 0
                && hierarchyNodes.Length == 0
                && pageInfos.Length == 0
                && streamablePageData.Length == 0
                && facetCount == 0
                && lodCount == 0)
            {
                return null;
            }

            return new TuanjieVirtualGeometryData
            {
                LightmapUseUV1 = lightmapUseUV1 != 0,
                RootClusterPage = rootClusterPage,
                HierarchyNodes = hierarchyNodes,
                PageStreamingInfos = pageInfos,
                PageDependencyIndices = depIndices,
                StreamableClusterPageData = streamablePageData,
                FacetCount = facetCount,
                SdfLodCount = lodCount
            };
        }

        public bool HasDeclaredVertexData =>
            m_VertexCount > 0
            || (m_Vertices != null && m_Vertices.Length > 0)
            || (m_VertexData != null && m_VertexData.m_VertexCount > 0)
            || (m_StreamData != null && m_StreamData.size > 0 && !string.IsNullOrEmpty(m_StreamData.path))
            || (m_CompressedMesh?.m_Vertices != null && m_CompressedMesh.m_Vertices.m_NumItems > 0)
            || (TuanjieVirtualGeometry != null && TuanjieVirtualGeometry.HasClusterPages);

        // Unity serializes the e00, e01, ... fields of m_BindPose row by row.
        // Matrix4x4 stores columns contiguously, so a bulk read needs a transpose.
        private static void TransposeBindPosesInPlace(Matrix4x4[]? poses)
        {
            if (poses == null || poses.Length == 0)
            {
                return;
            }

            Matrix4x4.TransposeInPlace(poses.AsSpan());
        }

        private static uint[] ReadUInt16IndexBuffer(Stream stream, int indexCount, bool isLittleEndian)
        {
            if (indexCount <= 0)
            {
                return Array.Empty<uint>();
            }

            const int MaxChunkBytes = 262_144;
            var indices = new uint[indexCount];
            int bytesRemaining = checked(indexCount * 2);
            int chunkSize = Math.Min(bytesRemaining, MaxChunkBytes);
            byte[] raw = ArrayPool<byte>.Shared.Rent(chunkSize);
            try
            {
                int idx = 0;
                bool useSimdWiden = isLittleEndian && BitConverter.IsLittleEndian;
                while (bytesRemaining > 0)
                {
                    int toRead = Math.Min(bytesRemaining, MaxChunkBytes) & ~1;
                    Span<byte> chunk = raw.AsSpan(0, toRead);
                    stream.ReadExactly(chunk);
                    int pairs = toRead / 2;
                    if (useSimdWiden)
                    {
                        GeometrySimdKernels.WidenUInt16ToUInt32(
                            MemoryMarshal.Cast<byte, ushort>(chunk),
                            indices.AsSpan(idx, pairs));
                        idx += pairs;
                    }
                    else if (isLittleEndian)
                    {
                        for (int p = 0; p < pairs; p++)
                        {
                            indices[idx++] = BinaryPrimitives.ReadUInt16LittleEndian(chunk.Slice(p * 2, 2));
                        }
                    }
                    else
                    {
                        for (int p = 0; p < pairs; p++)
                        {
                            indices[idx++] = BinaryPrimitives.ReadUInt16BigEndian(chunk.Slice(p * 2, 2));
                        }
                    }
                    bytesRemaining -= toRead;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(raw);
            }

            return indices;
        }

        private static Matrix4x4[] ReadBindPoses(ObjectReader reader)
        {
            var poses = reader.ReadMatrixArray();
            TransposeBindPosesInPlace(poses);
            return poses;
        }

        /// <summary>
        /// Converts a canonical Unity column-vector bind-pose matrix (translation in M03/M13/M23)
        /// to a row-vector <see cref="System.Numerics.Matrix4x4"/> (translation in M41/M42/M43).
        /// </summary>
        public static System.Numerics.Matrix4x4 BindPoseToRowVectorNumerics(Matrix4x4 pose)
        {
            return new System.Numerics.Matrix4x4(
                pose.M00, pose.M10, pose.M20, pose.M30,
                pose.M01, pose.M11, pose.M21, pose.M31,
                pose.M02, pose.M12, pose.M22, pose.M32,
                pose.M03, pose.M13, pose.M23, pose.M33);
        }

        public Mesh(ObjectReader reader) : base(reader)
        {
            m_DeferredReaderEndian = reader.Endian;
            bool canDeferInline = LazyLoadMeshData
                && assetsFile?.reader?.BaseStream != null
                && assetsFile.reader.BaseStream.CanSeek
                && reader.BaseStream.CanSeek
                && assetsFile.reader.BaseStream.Length == reader.BaseStream.Length;

            if (!reader.IsTuanjie)
            {
                var resolvedTypeTree = TypeTreeLayoutHelper.ResolveTypeTree(reader);
                if (TypeTreeLayoutHelper.HasCustomMeshLayout(resolvedTypeTree))
                {
                    m_SubMeshes = Array.Empty<SubMesh>();
                    ReadFromTypeTree(reader, resolvedTypeTree!, canDeferInline);
                    if (LazyLoadMeshData)
                    {
                        m_VertexCount = GetDeferredVertexCount();
                    }
                    else
                    {
                        EnsureProcessed();
                    }
                    return;
                }
            }

            if (version[0] < 3 || (version[0] == 3 && version[1] < 5)) //3.5 down
            {
                m_Use16BitIndices = reader.ReadInt32() > 0;
            }

            if (version[0] == 2 && version[1] <= 5) //2.5 and down
            {
                int m_IndexBuffer_size = reader.ReadInt32();
                reader.CheckArrayLength(m_IndexBuffer_size);

                if (m_Use16BitIndices)
                {
                    m_IndexBuffer = ReadUInt16IndexBuffer(
                        reader.BaseStream,
                        m_IndexBuffer_size / 2,
                        reader.Endian == EndianType.LittleEndian);
                    if ((m_IndexBuffer_size & 1) != 0)
                    {
                        _ = reader.ReadByte();
                    }
                    reader.AlignStream();
                }
                else
                {
                    m_IndexBuffer = reader.ReadUInt32Array(m_IndexBuffer_size / 4);
                    if ((m_IndexBuffer_size & 3) != 0)
                    {
                        SkipBytesChecked(reader, m_IndexBuffer_size & 3);
                    }
                }
            }

            int m_SubMeshesSize = reader.ReadInt32();
            reader.CheckArrayLength(m_SubMeshesSize, version[0] >= 3 ? 44 : 12);
            m_SubMeshes = new SubMesh[m_SubMeshesSize];
            for (int i = 0; i < m_SubMeshesSize; i++)
            {
                m_SubMeshes[i] = new SubMesh(reader);
            }

            if (version[0] > 4 || (version[0] == 4 && version[1] >= 1)) //4.1 and up
            {
                m_Shapes = new BlendShapeData(reader);
            }

            if (version[0] > 4 || (version[0] == 4 && version[1] >= 3)) //4.3 and up
            {
                m_BindPose = ReadBindPoses(reader);
                m_BoneNameHashes = reader.ReadUInt32Array();
                var m_RootBoneNameHash = reader.ReadUInt32();
            }

            if (version[0] > 2 || (version[0] == 2 && version[1] >= 6)) //2.6.0 and up
            {
                if (version[0] >= 2019) //2019 and up
                {
                    var m_BonesAABBSize = reader.ReadInt32();
                    reader.CheckArrayLength(m_BonesAABBSize, 24);
                    var m_BonesAABB = new MinMaxAABB[m_BonesAABBSize];
                    for (int i = 0; i < m_BonesAABBSize; i++)
                    {
                        m_BonesAABB[i] = new MinMaxAABB(reader);
                    }

                    m_VariableBoneCountWeights = reader.ReadUInt32Array();
                }

                var m_MeshCompression = reader.ReadByte();
                if (version[0] >= 4)
                {
                    if (version[0] < 5)
                    {
                        var m_StreamCompression = reader.ReadByte();
                    }
                    var m_IsReadable = reader.ReadBoolean();
                    var m_KeepVertices = reader.ReadBoolean();
                    var m_KeepIndices = reader.ReadBoolean();
                }
                reader.AlignStream();

                if (reader.IsTuanjie)
                {
                    TuanjieVirtualGeometry = ReadTuanjieMeshExtraData(reader);
                }

                //Unity fixed it in 2017.3.1p1 and later versions
                if ((version[0] > 2017 || (version[0] == 2017 && version[1] >= 4)) || //2017.4
                    ((version[0] == 2017 && version[1] == 3 && version[2] == 1) && buildType?.IsPatch == true) || //fixed after 2017.3.1px
                    ((version[0] == 2017 && version[1] == 3) && m_MeshCompression == 0))//2017.3.xfx with no compression
                {
                    var m_IndexFormat = reader.ReadInt32();
                    m_Use16BitIndices = m_IndexFormat == 0;
                }

                int m_IndexBuffer_size = reader.ReadInt32();
                reader.CheckArrayLength(m_IndexBuffer_size);
                long remainingIdxObjectBytes = reader.RemainingBytes;
                if (canDeferInline
                    && m_IndexBuffer_size >= 16384
                    && m_IndexBuffer_size <= remainingIdxObjectBytes
                    && reader.Position >= 0
                    && reader.Position + m_IndexBuffer_size <= reader.BaseStream.Length)
                {
                    m_DeferredIndexBufferOffset = reader.Position;
                    m_DeferredIndexBufferByteSize = m_IndexBuffer_size;
                    reader.Position += m_IndexBuffer_size;
                    reader.AlignStream();
                    m_IndexBuffer = Array.Empty<uint>();
                }
                else if (m_Use16BitIndices)
                {
                    m_IndexBuffer = ReadUInt16IndexBuffer(
                        reader.BaseStream,
                        m_IndexBuffer_size / 2,
                        reader.Endian == EndianType.LittleEndian);
                    if ((m_IndexBuffer_size & 1) != 0)
                    {
                        _ = reader.ReadByte();
                    }
                    reader.AlignStream();
                }
                else
                {
                    m_IndexBuffer = reader.ReadUInt32Array(m_IndexBuffer_size / 4);
                    if ((m_IndexBuffer_size & 3) != 0)
                    {
                        SkipBytesChecked(reader, m_IndexBuffer_size & 3);
                        reader.AlignStream();
                    }
                }
            }

            if (version[0] < 3 || (version[0] == 3 && version[1] < 5)) //3.4.2 and earlier
            {
                m_VertexCount = reader.ReadInt32();
                reader.CheckArrayLength(m_VertexCount, 12);
                m_Vertices = reader.ReadSingleArray(checked(m_VertexCount * 3)); //Vector3

                var skinSize = reader.ReadInt32();
                reader.CheckArrayLength(skinSize, 32);
                m_Skin = new BoneWeights4[skinSize];
                for (int s = 0; s < m_Skin.Length; s++)
                {
                    m_Skin[s] = new BoneWeights4(reader);
                }

                m_BindPose = ReadBindPoses(reader);

                int uv0Count = reader.ReadInt32();
                reader.CheckArrayLength(uv0Count, 8);
                m_UV0 = reader.ReadSingleArray(checked(uv0Count * 2)); //Vector2

                int uv1Count = reader.ReadInt32();
                reader.CheckArrayLength(uv1Count, 8);
                m_UV1 = reader.ReadSingleArray(checked(uv1Count * 2)); //Vector2

                if (version[0] == 2 && version[1] <= 5) //2.5 and down
                {
                    int m_TangentSpace_size = reader.ReadInt32();
                    reader.CheckArrayLength(m_TangentSpace_size, 28);
                    m_Normals = new float[checked(m_TangentSpace_size * 3)];
                    m_Tangents = new float[checked(m_TangentSpace_size * 4)];
                    for (int v = 0; v < m_TangentSpace_size; v++)
                    {
                        m_Normals[v * 3] = reader.ReadSingle();
                        m_Normals[v * 3 + 1] = reader.ReadSingle();
                        m_Normals[v * 3 + 2] = reader.ReadSingle();
                        m_Tangents[v * 4] = reader.ReadSingle();
                        m_Tangents[v * 4 + 1] = reader.ReadSingle();
                        m_Tangents[v * 4 + 2] = reader.ReadSingle();
                        m_Tangents[v * 4 + 3] = reader.ReadSingle(); //handedness
                    }
                }
                else //2.6.0 and later
                {
                    int tangentCount = reader.ReadInt32();
                    reader.CheckArrayLength(tangentCount, 16);
                    m_Tangents = reader.ReadSingleArray(checked(tangentCount * 4)); //Vector4

                    int normalCount = reader.ReadInt32();
                    reader.CheckArrayLength(normalCount, 12);
                    m_Normals = reader.ReadSingleArray(checked(normalCount * 3)); //Vector3
                }
            }
            else
            {
                if (version[0] < 2018 || (version[0] == 2018 && version[1] < 2)) //2018.2 down
                {
                    var skinSize = reader.ReadInt32();
                    reader.CheckArrayLength(skinSize, 32);
                    m_Skin = new BoneWeights4[skinSize];
                    for (int s = 0; s < m_Skin.Length; s++)
                    {
                        m_Skin[s] = new BoneWeights4(reader);
                    }
                }

                if (version[0] == 3 || (version[0] == 4 && version[1] <= 2)) //4.2 and down
                {
                    m_BindPose = ReadBindPoses(reader);
                }

                m_VertexData = new VertexData(reader, canDeferInline);
            }

            if (version[0] > 2 || (version[0] == 2 && version[1] >= 6)) //2.6.0 and later
            {
                m_CompressedMesh = new CompressedMesh(reader);
            }

            SkipBytesChecked(reader, 24); //AABB m_LocalAABB

            if (version[0] < 3 || (version[0] == 3 && version[1] <= 4)) //3.4.2 and earlier
            {
                int m_Colors_size = reader.ReadInt32();
                reader.CheckArrayLength(m_Colors_size, 4);
                int colorComponentCount = checked(m_Colors_size * 4);
                m_Colors = new float[colorComponentCount];
                for (int v = 0; v < colorComponentCount; v++)
                {
                    m_Colors[v] = (float)reader.ReadByte() / 0xFF;
                }

                int m_CollisionTriangles_size = reader.ReadInt32();
                reader.CheckArrayLength(m_CollisionTriangles_size, 4);
                reader.Position += (long)m_CollisionTriangles_size * 4; //UInt32 indices
                int m_CollisionVertexCount = reader.ReadInt32();
            }

            if (reader.m_Version < SerializedFileFormatVersion.SharedTypeTrees)
                m_MeshUsageFlags = reader.ReadInt32();

            if (version[0] > 2022 || (version[0] == 2022 && version[1] >= 1)) //2022.1 and up
            {
                m_CookingOptions = reader.ReadInt32();
                if (reader.m_Version >= SerializedFileFormatVersion.SharedTypeTrees)
                {
                    m_PreBakeConvexCollisionMesh = reader.ReadBoolean();
                    m_PreBakeTriangleCollisionMesh = reader.ReadBoolean();
                    reader.AlignStream();
                }
            }

            if (version[0] >= 5) //5.0 and up
            {
                var m_BakedConvexCollisionMesh = reader.ReadUInt8Array();
                reader.AlignStream();
                var m_BakedTriangleCollisionMesh = reader.ReadUInt8Array();
                reader.AlignStream();
            }

            if (version[0] > 2018 || (version[0] == 2018 && version[1] >= 2)) //2018.2 and up
            {
                var m_MeshMetrics = new float[2];
                m_MeshMetrics[0] = reader.ReadSingle();
                m_MeshMetrics[1] = reader.ReadSingle();
            }

            if (version[0] > 2018 || (version[0] == 2018 && version[1] >= 3)) //2018.3 and up
            {
                reader.AlignStream();
                m_StreamData = new StreamingInfo(reader);
            }

            if (reader.IsTuanjie && reader.RemainingBytes >= 2)
            {
                m_GenerateGeometryBuffer = reader.ReadBoolean();
                m_HasVirtualGeometryMesh = reader.ReadBoolean();
                reader.AlignStream();
            }

            if (version[0] > 6000 || (version[0] == 6000 && version[1] >= 2)) //6000.2 and up (m_MeshLodInfo)
            {
                m_MeshLodSlope = reader.ReadSingle();
                m_MeshLodBias = reader.ReadSingle();
                reader.AlignStream();
                m_MeshLodNumLevels = reader.ReadInt32();
                reader.AlignStream();
                var m_LodSubMeshesSize = reader.ReadInt32();
                reader.CheckArrayLength(m_LodSubMeshesSize, 4);
                for (int i = 0; i < m_LodSubMeshesSize; i++)
                {
                    var m_LevelsSize = reader.ReadInt32();
                    reader.CheckArrayLength(m_LevelsSize, 8);
                    for (int j = 0; j < m_LevelsSize; j++)
                    {
                        var m_IndexStart = reader.ReadUInt32();
                        var m_IndexCount = reader.ReadUInt32();
                    }
                    reader.AlignStream();
                }
                reader.AlignStream();
            }

            if (LazyLoadMeshData)
            {
                m_VertexCount = GetDeferredVertexCount();
            }
            else
            {
                EnsureProcessed();
            }
        }

        private void ReadFromTypeTree(ObjectReader reader, TypeTree typeTree, bool canDeferInline)
        {
            reader.Reset();
            var nodes = typeTree.m_Nodes;
            var nextSibling = TypeTreeLayoutHelper.GetNextSiblingTable(nodes);

            bool collisionMeshOnly = false;
            bool collisionMeshBaked = false;
            for (int i = 1; i < nodes.Count; i++)
            {
                switch (nodes[i].m_Name)
                {
                    case "m_Name":
                        m_Name = TypeTreeLayoutHelper.ReadString(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_Use16BitIndices":
                        m_Use16BitIndices = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref i) > 0;
                        break;
                    case "m_SubMeshes":
                        m_SubMeshes = TypeTreeLayoutHelper.ReadArray(
                            nodes,
                            nextSibling,
                            reader,
                            ref i,
                            elemIdx =>
                            {
                                int idx = elemIdx;
                                return ReadSubMeshFromTypeTree(nodes, nextSibling, reader, ref idx, depth: 2);
                            },
                            minElementBytes: 12);
                        break;
                    case "m_Shapes":
                        m_Shapes = ReadBlendShapeDataFromTypeTree(nodes, nextSibling, reader, ref i, depth: 1);
                        break;
                    case "m_BindPose":
                        m_BindPose = TypeTreeLayoutHelper.ReadMatrix4x4Array(nodes, nextSibling, reader, ref i);
                        TransposeBindPosesInPlace(m_BindPose);
                        break;
                    case "m_BoneNameHashes":
                        m_BoneNameHashes = TypeTreeLayoutHelper.ReadUInt32Array(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_VariableBoneCountWeights":
                        m_VariableBoneCountWeights = ReadVariableBoneCountWeightsFromTypeTree(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_CollisionMeshOnly":
                        collisionMeshOnly = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_CollisionMeshBaked":
                        collisionMeshBaked = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_IndexFormat":
                        m_Use16BitIndices = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref i) == 0;
                        break;
                    case "m_IndexBuffer":
                        ReadIndexBufferFromTypeTree(nodes, nextSibling, reader, ref i, canDeferInline);
                        break;
                    case "m_VertexData":
                        m_VertexData = ReadVertexDataFromTypeTree(nodes, nextSibling, reader, ref i, version, canDeferInline);
                        break;
                    case "m_CompressedMesh":
                        if (collisionMeshOnly
                            && collisionMeshBaked
                            && (m_VertexData == null || m_VertexData.m_VertexCount == 0)
                            && m_IndexBuffer.Length == 0
                            && m_DeferredIndexBufferByteSize == 0)
                        {
                            // Baked collision-only meshes in some custom Unity builds omit m_CompressedMesh
                            // from the serialized payload even though the static TypeTree still lists it.
                            i = nextSibling[i] - 1;
                        }
                        else
                        {
                            m_CompressedMesh = ReadCompressedMeshFromTypeTree(nodes, nextSibling, reader, ref i);
                        }
                        break;
                    case "m_Skin":
                        var readSkin = TypeTreeLayoutHelper.ReadArray(
                            nodes,
                            nextSibling,
                            reader,
                            ref i,
                            elemIdx =>
                            {
                                int idx = elemIdx;
                                return ReadBoneWeights4FromTypeTree(nodes, nextSibling, reader, ref idx, depth: 2);
                            },
                            minElementBytes: 32);
                        m_Skin = readSkin.Length > 0 ? readSkin : null;
                        break;
                    case "m_MeshUsageFlags":
                        m_MeshUsageFlags = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_CookingOptions":
                        m_CookingOptions = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_PreBakeConvexCollisionMesh":
                        m_PreBakeConvexCollisionMesh = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_PreBakeTriangleCollisionMesh":
                        m_PreBakeTriangleCollisionMesh = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_StreamData":
                        m_StreamData = TypeTreeLayoutHelper.ReadStreamingInfo(nodes, nextSibling, reader, ref i);
                        break;
                    default:
                        TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref i);
                        break;
                }
            }

            m_IsCollisionMeshOnly = collisionMeshOnly;
        }

        private static uint[] ReadVariableBoneCountWeightsFromTypeTree(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index)
        {
            if (TypeTreeLayoutHelper.TryGetArrayElementNode(nodes, nextSibling, index, out _, out _))
            {
                return TypeTreeLayoutHelper.ReadUInt32Array(nodes, nextSibling, reader, ref index);
            }

            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            uint[] result = Array.Empty<uint>();
            for (int i = childStart; i < childEnd; i++)
            {
                if (nodes[i].m_Name == "m_Data")
                {
                    result = TypeTreeLayoutHelper.ReadUInt32Array(nodes, nextSibling, reader, ref i, depth: 2);
                }
                else
                {
                    TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref i, depth: 2);
                }
            }

            if (outerAlign) reader.AlignStream();
            return result;
        }

        private void ReadIndexBufferFromTypeTree(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            bool canDeferInline)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            bool arrayAlign = false;
            if (TypeTreeLayoutHelper.TryGetArrayElementNode(nodes, nextSibling, index, out int arrayIdx, out _))
            {
                arrayAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[arrayIdx]);
            }
            index = nextSibling[index] - 1;

            int byteLength = reader.ReadInt32();
            reader.CheckArrayLength(byteLength);
            long remainingIdxObjectBytes = reader.RemainingBytes;
            if (canDeferInline
                && byteLength >= 16384
                && byteLength <= remainingIdxObjectBytes
                && reader.Position >= 0
                && reader.Position + byteLength <= reader.BaseStream.Length)
            {
                m_DeferredIndexBufferOffset = reader.Position;
                m_DeferredIndexBufferByteSize = byteLength;
                reader.Position += byteLength;
                m_IndexBuffer = Array.Empty<uint>();
            }
            else if (m_Use16BitIndices)
            {
                m_IndexBuffer = ReadUInt16IndexBuffer(
                    reader.BaseStream,
                    byteLength / 2,
                    reader.Endian == EndianType.LittleEndian);
                if ((byteLength & 1) != 0)
                {
                    _ = reader.ReadByte();
                }
            }
            else
            {
                m_IndexBuffer = reader.ReadUInt32Array(byteLength / 4);
                if ((byteLength & 3) != 0)
                {
                    SkipBytesChecked(reader, byteLength & 3);
                }
            }

            if (arrayAlign || outerAlign)
            {
                reader.AlignStream();
            }
        }

        private static SubMesh ReadSubMeshFromTypeTree(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            int depth)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            var sm = new SubMesh();
            for (int i = childStart; i < childEnd; i++)
            {
                switch (nodes[i].m_Name)
                {
                    case "firstByte": sm.firstByte = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "indexCount": sm.indexCount = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "topology": sm.topology = (GfxPrimitiveType)TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "triangleCount": sm.triangleCount = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "baseVertex": sm.baseVertex = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "firstVertex": sm.firstVertex = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "vertexCount": sm.vertexCount = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "localAABB": sm.localAABB = TypeTreeLayoutHelper.ReadAABB(nodes, nextSibling, reader, ref i, depth + 1); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref i, depth + 1); break;
                }
            }

            if (outerAlign) reader.AlignStream();
            return sm;
        }

        private static BlendShapeData ReadBlendShapeDataFromTypeTree(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            int depth)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            var data = new BlendShapeData();
            for (int i = childStart; i < childEnd; i++)
            {
                switch (nodes[i].m_Name)
                {
                    case "vertices":
                        data.vertices = TypeTreeLayoutHelper.ReadArray(
                            nodes,
                            nextSibling,
                            reader,
                            ref i,
                            elemIdx =>
                            {
                                bool eAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]);
                                int cStart = elemIdx + 1;
                                int cEnd = nextSibling[elemIdx];
                                var v = new BlendShapeVertex();
                                for (int c = cStart; c < cEnd; c++)
                                {
                                    switch (nodes[c].m_Name)
                                    {
                                        case "vertex": v.vertex = TypeTreeLayoutHelper.ReadVector3(nodes, nextSibling, reader, ref c, depth + 3); break;
                                        case "normal": v.normal = TypeTreeLayoutHelper.ReadVector3(nodes, nextSibling, reader, ref c, depth + 3); break;
                                        case "tangent": v.tangent = TypeTreeLayoutHelper.ReadVector3(nodes, nextSibling, reader, ref c, depth + 3); break;
                                        case "index": v.index = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth + 3); break;
                                        default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth + 3); break;
                                    }
                                }
                                if (eAlign) reader.AlignStream();
                                return v;
                            },
                            minElementBytes: 40,
                            depth: depth + 1);
                        break;
                    case "shapes":
                        data.shapes = TypeTreeLayoutHelper.ReadArray(
                            nodes,
                            nextSibling,
                            reader,
                            ref i,
                            elemIdx =>
                            {
                                bool eAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]);
                                int cStart = elemIdx + 1;
                                int cEnd = nextSibling[elemIdx];
                                var s = new MeshBlendShape();
                                for (int c = cStart; c < cEnd; c++)
                                {
                                    switch (nodes[c].m_Name)
                                    {
                                        case "firstVertex": s.firstVertex = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth + 3); break;
                                        case "vertexCount": s.vertexCount = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth + 3); break;
                                        case "hasNormals": s.hasNormals = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref c, depth + 3); break;
                                        case "hasTangents": s.hasTangents = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref c, depth + 3); break;
                                        default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth + 3); break;
                                    }
                                }
                                if (eAlign) reader.AlignStream();
                                return s;
                            },
                            minElementBytes: 10,
                            depth: depth + 1);
                        break;
                    case "channels":
                        data.channels = TypeTreeLayoutHelper.ReadArray(
                            nodes,
                            nextSibling,
                            reader,
                            ref i,
                            elemIdx =>
                            {
                                bool eAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]);
                                int cStart = elemIdx + 1;
                                int cEnd = nextSibling[elemIdx];
                                var ch = new MeshBlendShapeChannel();
                                for (int c = cStart; c < cEnd; c++)
                                {
                                    switch (nodes[c].m_Name)
                                    {
                                        case "name": ch.name = TypeTreeLayoutHelper.ReadString(nodes, nextSibling, reader, ref c, depth + 3); break;
                                        case "nameHash": ch.nameHash = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth + 3); break;
                                        case "frameIndex": ch.frameIndex = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth + 3); break;
                                        case "frameCount": ch.frameCount = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth + 3); break;
                                        default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth + 3); break;
                                    }
                                }
                                if (eAlign) reader.AlignStream();
                                return ch;
                            },
                            minElementBytes: 16,
                            depth: depth + 1);
                        break;
                    case "fullWeights":
                        data.fullWeights = TypeTreeLayoutHelper.ReadSingleArray(nodes, nextSibling, reader, ref i, depth + 1);
                        break;
                    default:
                        TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref i, depth + 1);
                        break;
                }
            }

            if (outerAlign) reader.AlignStream();
            return data;
        }

        private static VertexData ReadVertexDataFromTypeTree(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            int[] version,
            bool canDeferInline)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            var vd = new VertexData();
            for (int i = childStart; i < childEnd; i++)
            {
                switch (nodes[i].m_Name)
                {
                    case "m_CurrentChannels":
                        vd.m_CurrentChannels = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref i, depth: 2);
                        break;
                    case "m_VertexCount":
                        vd.m_VertexCount = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref i, depth: 2);
                        break;
                    case "m_Channels":
                        vd.m_Channels = TypeTreeLayoutHelper.ReadArray(
                            nodes,
                            nextSibling,
                            reader,
                            ref i,
                            elemIdx =>
                            {
                                bool eAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]);
                                int cStart = elemIdx + 1;
                                int cEnd = nextSibling[elemIdx];
                                var ch = new ChannelInfo();
                                for (int c = cStart; c < cEnd; c++)
                                {
                                    switch (nodes[c].m_Name)
                                    {
                                        case "stream": ch.stream = TypeTreeLayoutHelper.ReadByte(nodes, nextSibling, reader, ref c, depth: 4); break;
                                        case "offset": ch.offset = TypeTreeLayoutHelper.ReadByte(nodes, nextSibling, reader, ref c, depth: 4); break;
                                        case "format": ch.format = TypeTreeLayoutHelper.ReadByte(nodes, nextSibling, reader, ref c, depth: 4); break;
                                        case "dimension": ch.SerializedDimension = TypeTreeLayoutHelper.ReadByte(nodes, nextSibling, reader, ref c, depth: 4); break;
                                        default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 4); break;
                                    }
                                }
                                if (eAlign) reader.AlignStream();
                                return ch;
                            },
                            minElementBytes: 4,
                            depth: 2);
                        break;
                    case "m_Streams":
                        vd.m_Streams = TypeTreeLayoutHelper.ReadArray(
                            nodes,
                            nextSibling,
                            reader,
                            ref i,
                            elemIdx =>
                            {
                                bool eAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]);
                                int cStart = elemIdx + 1;
                                int cEnd = nextSibling[elemIdx];
                                var st = new StreamInfo();
                                for (int c = cStart; c < cEnd; c++)
                                {
                                    switch (nodes[c].m_Name)
                                    {
                                        case "channelMask": st.channelMask = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 4); break;
                                        case "offset": st.offset = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 4); break;
                                        case "stride": st.stride = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 4); break;
                                        case "align": st.align = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 4); break;
                                        case "dividerOp": st.dividerOp = TypeTreeLayoutHelper.ReadByte(nodes, nextSibling, reader, ref c, depth: 4); break;
                                        case "frequency": st.frequency = TypeTreeLayoutHelper.ReadUInt16(nodes, nextSibling, reader, ref c, depth: 4); break;
                                        default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 4); break;
                                    }
                                }
                                if (eAlign) reader.AlignStream();
                                return st;
                            },
                            minElementBytes: 12,
                            depth: 2);
                        break;
                    case "m_DataSize":
                    {
                        bool dataOuterAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[i]);
                        bool dataArrayAlign = false;
                        if (nodes[i].m_Type != "TypelessData"
                            && TypeTreeLayoutHelper.TryGetArrayElementNode(nodes, nextSibling, i, out int dataArrIdx, out _))
                        {
                            dataArrayAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[dataArrIdx]);
                        }
                        i = nextSibling[i] - 1;

                        int dataLen = reader.ReadInt32();
                        reader.CheckArrayLength(dataLen);
                        const int DeferredThresholdBytes = 16384;
                        if (canDeferInline
                            && dataLen >= DeferredThresholdBytes
                            && dataLen <= reader.RemainingBytes
                            && reader.BaseStream.CanSeek
                            && reader.Position >= 0
                            && reader.Position + dataLen <= reader.BaseStream.Length)
                        {
                            vd.m_DeferredDataOffset = reader.Position;
                            vd.m_DeferredDataByteSize = dataLen;
                            reader.Position += dataLen;
                            vd.m_DataSize = Array.Empty<byte>();
                        }
                        else
                        {
                            vd.m_DataSize = dataLen > 0 ? reader.ReadBytes(dataLen) : Array.Empty<byte>();
                        }

                        if (dataOuterAlign || dataArrayAlign)
                        {
                            reader.AlignStream();
                        }
                        break;
                    }
                    default:
                        TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref i, depth: 2);
                        break;
                }
            }

            if (outerAlign) reader.AlignStream();
            if (vd.m_Streams.Length == 0 && version[0] >= 5)
            {
                vd.GetStreams(version);
            }
            return vd;
        }

        private static CompressedMesh ReadCompressedMeshFromTypeTree(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            var cm = new CompressedMesh();
            for (int i = childStart; i < childEnd; i++)
            {
                switch (nodes[i].m_Name)
                {
                    case "m_Vertices": cm.m_Vertices = ReadPackedFloatVectorFromTypeTree(nodes, nextSibling, reader, ref i); break;
                    case "m_UV": cm.m_UV = ReadPackedFloatVectorFromTypeTree(nodes, nextSibling, reader, ref i); break;
                    case "m_BindPoses": cm.m_BindPoses = ReadPackedFloatVectorFromTypeTree(nodes, nextSibling, reader, ref i); break;
                    case "m_Normals": cm.m_Normals = ReadPackedFloatVectorFromTypeTree(nodes, nextSibling, reader, ref i); break;
                    case "m_Tangents": cm.m_Tangents = ReadPackedFloatVectorFromTypeTree(nodes, nextSibling, reader, ref i); break;
                    case "m_Weights": cm.m_Weights = ReadPackedIntVectorFromTypeTree(nodes, nextSibling, reader, ref i); break;
                    case "m_NormalSigns": cm.m_NormalSigns = ReadPackedIntVectorFromTypeTree(nodes, nextSibling, reader, ref i); break;
                    case "m_TangentSigns": cm.m_TangentSigns = ReadPackedIntVectorFromTypeTree(nodes, nextSibling, reader, ref i); break;
                    case "m_FloatColors": cm.m_FloatColors = ReadPackedFloatVectorFromTypeTree(nodes, nextSibling, reader, ref i); break;
                    case "m_BoneIndices": cm.m_BoneIndices = ReadPackedIntVectorFromTypeTree(nodes, nextSibling, reader, ref i); break;
                    case "m_Triangles": cm.m_Triangles = ReadPackedIntVectorFromTypeTree(nodes, nextSibling, reader, ref i); break;
                    case "m_Colors": cm.m_Colors = ReadPackedIntVectorFromTypeTree(nodes, nextSibling, reader, ref i); break;
                    case "m_UVInfo": cm.m_UVInfo = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref i, depth: 2); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref i, depth: 2); break;
                }
            }

            if (outerAlign) reader.AlignStream();
            return cm;
        }

        private static PackedFloatVector ReadPackedFloatVectorFromTypeTree(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            var vec = new PackedFloatVector();
            for (int i = childStart; i < childEnd; i++)
            {
                switch (nodes[i].m_Name)
                {
                    case "m_NumItems": vec.m_NumItems = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref i, depth: 3); break;
                    case "m_Range": vec.m_Range = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref i, depth: 3); break;
                    case "m_Start": vec.m_Start = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref i, depth: 3); break;
                    case "m_Data": vec.m_Data = TypeTreeLayoutHelper.ReadByteArray(nodes, nextSibling, reader, ref i, depth: 3); break;
                    case "m_BitSize": vec.m_BitSize = TypeTreeLayoutHelper.ReadByte(nodes, nextSibling, reader, ref i, depth: 3); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref i, depth: 3); break;
                }
            }

            if (outerAlign) reader.AlignStream();
            return vec;
        }

        private static PackedIntVector ReadPackedIntVectorFromTypeTree(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            var vec = new PackedIntVector();
            for (int i = childStart; i < childEnd; i++)
            {
                switch (nodes[i].m_Name)
                {
                    case "m_NumItems": vec.m_NumItems = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref i, depth: 3); break;
                    case "m_Data": vec.m_Data = TypeTreeLayoutHelper.ReadByteArray(nodes, nextSibling, reader, ref i, depth: 3); break;
                    case "m_BitSize": vec.m_BitSize = TypeTreeLayoutHelper.ReadByte(nodes, nextSibling, reader, ref i, depth: 3); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref i, depth: 3); break;
                }
            }

            if (outerAlign) reader.AlignStream();
            return vec;
        }

        private static BoneWeights4 ReadBoneWeights4FromTypeTree(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            int depth)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            var bw = new BoneWeights4();
            for (int i = childStart; i < childEnd; i++)
            {
                switch (nodes[i].m_Name)
                {
                    case "weight[0]": bw.weight[0] = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "weight[1]": bw.weight[1] = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "weight[2]": bw.weight[2] = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "weight[3]": bw.weight[3] = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "boneIndex[0]": bw.boneIndex[0] = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "boneIndex[1]": bw.boneIndex[1] = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "boneIndex[2]": bw.boneIndex[2] = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "boneIndex[3]": bw.boneIndex[3] = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref i, depth + 1); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref i, depth + 1); break;
                }
            }

            if (outerAlign) reader.AlignStream();
            return bw;
        }

        public struct ProcessedDataLease : IDisposable
        {
            private Mesh? _mesh;

            internal ProcessedDataLease(Mesh mesh)
            {
                _mesh = mesh;
            }

            public void Dispose()
            {
                var mesh = System.Threading.Interlocked.Exchange(ref _mesh, null);
                mesh?.ReleaseProcessedDataLease();
            }
        }

        private object GetProcessLock()
        {
            var existing = System.Threading.Volatile.Read(ref m_ProcessLock);
            if (existing != null)
            {
                return existing;
            }

            var created = new object();
            return System.Threading.Interlocked.CompareExchange(ref m_ProcessLock, created, null) ?? created;
        }

        public void EnsureProcessed()
        {
            if (System.Threading.Volatile.Read(ref m_DataProcessed))
            {
                return;
            }

            var processLock = GetProcessLock();
            lock (processLock)
            {
                if (m_DataProcessed)
                {
                    return;
                }

                ProcessData();
                System.Threading.Volatile.Write(ref m_DataProcessed, true);
            }
        }

        /// <summary>
        /// Ensures decoded vertex and index buffers are available and pins them against concurrent
        /// <see cref="ReleaseProcessedData"/> calls until the returned lease is disposed.
        /// </summary>
        public ProcessedDataLease AcquireProcessedDataLease()
        {
            var processLock = GetProcessLock();
            lock (processLock)
            {
                if (!m_DataProcessed)
                {
                    ProcessData();
                    System.Threading.Volatile.Write(ref m_DataProcessed, true);
                }

                m_ProcessedDataPinCount++;
                return new ProcessedDataLease(this);
            }
        }

        private void ReleaseProcessedDataLease()
        {
            var processLock = GetProcessLock();
            lock (processLock)
            {
                if (m_ProcessedDataPinCount > 0)
                {
                    m_ProcessedDataPinCount--;
                }

                if (m_ProcessedDataPinCount == 0 && m_ReleaseProcessedDataDeferred)
                {
                    m_ReleaseProcessedDataDeferred = false;
                    if (m_DataProcessed && CanReleaseProcessedData)
                    {
                        ReleaseProcessedDataLocked();
                    }
                }
            }
        }

        /// <summary>
        /// Releases decoded CPU vertex/index/skin arrays while preserving the raw serialized vertex/index
        /// metadata so a subsequent <see cref="EnsureProcessed"/> call can re-decode identically.
        /// Returns <c>true</c> if processed buffers were released immediately.
        /// </summary>
        public bool ReleaseProcessedData()
        {
            if (!System.Threading.Volatile.Read(ref m_DataProcessed))
            {
                return false;
            }

            var processLock = GetProcessLock();
            lock (processLock)
            {
                if (!m_DataProcessed || !CanReleaseProcessedData)
                {
                    return false;
                }

                if (m_ProcessedDataPinCount > 0)
                {
                    m_ReleaseProcessedDataDeferred = true;
                    return false;
                }

                m_ReleaseProcessedDataDeferred = false;
                return ReleaseProcessedDataLocked();
            }
        }

        private bool ReleaseProcessedDataLocked()
        {
            bool canReleaseSkin = (version != null && version.Length >= 2
                    && (version[0] > 2018 || (version[0] == 2018 && version[1] >= 2)))
                || (m_CompressedMesh?.m_Weights?.m_NumItems ?? 0) > 0;

            m_Vertices = null;
            m_Normals = null;
            m_Tangents = null;
            m_Colors = null;
            m_UV0 = Array.Empty<float>();
            m_UV1 = null;
            m_UV2 = null;
            m_UV3 = null;
            m_UV4 = null;
            m_UV5 = null;
            m_UV6 = null;
            m_UV7 = null;
            if (canReleaseSkin)
            {
                m_Skin = null;
            }

            m_Indices.Clear();
            m_Indices.TrimExcess();

            bool canReReadInline = assetsFile?.reader?.BaseStream != null
                && assetsFile.reader.BaseStream.CanRead
                && assetsFile.reader.BaseStream.CanSeek;
            if (m_VertexData != null
                && (!string.IsNullOrEmpty(m_StreamData?.path)
                    || (m_VertexData.m_DeferredDataByteSize > 0 && canReReadInline)))
            {
                m_VertexData.m_DataSize = Array.Empty<byte>();
            }
            if (m_DeferredIndexBufferByteSize > 0 && canReReadInline)
            {
                m_IndexBuffer = Array.Empty<uint>();
            }

            if (m_OriginalSubMeshes != null)
            {
                m_SubMeshes = m_OriginalSubMeshes;
            }

            if (m_OriginalSubMeshIndexCounts != null && m_SubMeshes != null)
            {
                int restoreCount = Math.Min(m_OriginalSubMeshIndexCounts.Length, m_SubMeshes.Length);
                for (int i = 0; i < restoreCount; i++)
                {
                    m_SubMeshes[i].indexCount = m_OriginalSubMeshIndexCounts[i];
                }
            }

            DecodedVirtualGeometry = null;
            m_VertexCount = GetDeferredVertexCount();
            System.Threading.Volatile.Write(ref m_DataProcessed, false);
            return true;
        }

        public long EstimateProcessedByteSize()
        {
            long bytes = 0;
            if (m_Vertices != null) bytes += (long)m_Vertices.Length * sizeof(float);
            if (m_Normals != null) bytes += (long)m_Normals.Length * sizeof(float);
            if (m_Tangents != null) bytes += (long)m_Tangents.Length * sizeof(float);
            if (m_Colors != null) bytes += (long)m_Colors.Length * sizeof(float);
            if (m_UV0 != null) bytes += (long)m_UV0.Length * sizeof(float);
            if (m_UV1 != null) bytes += (long)m_UV1.Length * sizeof(float);
            if (m_UV2 != null) bytes += (long)m_UV2.Length * sizeof(float);
            if (m_UV3 != null) bytes += (long)m_UV3.Length * sizeof(float);
            if (m_UV4 != null) bytes += (long)m_UV4.Length * sizeof(float);
            if (m_UV5 != null) bytes += (long)m_UV5.Length * sizeof(float);
            if (m_UV6 != null) bytes += (long)m_UV6.Length * sizeof(float);
            if (m_UV7 != null) bytes += (long)m_UV7.Length * sizeof(float);
            if (m_Indices != null) bytes += (long)m_Indices.Capacity * sizeof(uint);
            if (m_Skin != null) bytes += (long)m_Skin.Length * 64L;
            if ((!string.IsNullOrEmpty(m_StreamData?.path) || (m_VertexData?.m_DeferredDataByteSize ?? 0) > 0) && m_VertexData?.m_DataSize != null)
            {
                bytes += m_VertexData.m_DataSize.Length;
            }
            if (m_DeferredIndexBufferByteSize > 0 && m_IndexBuffer != null)
            {
                bytes += (long)m_IndexBuffer.Length * sizeof(uint);
            }
            return bytes;
        }

        public long EstimateTotalRetainedByteSize()
        {
            long bytes = EstimateProcessedByteSize() + 4096L;
            if (m_DeferredIndexBufferByteSize <= 0 && m_IndexBuffer != null)
            {
                bytes += (long)m_IndexBuffer.Length * sizeof(uint);
            }
            if (string.IsNullOrEmpty(m_StreamData?.path) && (m_VertexData?.m_DeferredDataByteSize ?? 0) <= 0 && m_VertexData?.m_DataSize != null)
            {
                bytes += m_VertexData.m_DataSize.Length;
            }
            return bytes;
        }

        private int GetDeferredVertexCount()
        {
            if (m_VertexData?.m_VertexCount > 0)
            {
                return (int)Math.Min(m_VertexData.m_VertexCount, (uint)int.MaxValue);
            }
            if (m_CompressedMesh?.m_Vertices?.m_NumItems > 0)
            {
                return (int)(m_CompressedMesh.m_Vertices.m_NumItems / 3u);
            }
            return m_VertexCount;
        }

        private void ProcessData()
        {
            if (m_DataProcessed)
            {
                return;
            }

            bool needDeferredIndex = m_DeferredIndexBufferByteSize > 0 && m_IndexBuffer.Length == 0;
            bool needDeferredVertex = string.IsNullOrEmpty(m_StreamData?.path)
                && m_VertexData != null
                && m_VertexData.m_DeferredDataByteSize > 0
                && (m_VertexData.m_DataSize == null || m_VertexData.m_DataSize.Length == 0);
            if ((needDeferredIndex || needDeferredVertex) && assetsFile.reader != null)
            {
                using var clone = assetsFile.reader.Clone();
                clone.Endian = m_DeferredReaderEndian;
                if (needDeferredIndex)
                {
                    clone.Position = m_DeferredIndexBufferOffset;
                    if (m_Use16BitIndices)
                    {
                        m_IndexBuffer = ReadUInt16IndexBuffer(
                            clone.BaseStream,
                            m_DeferredIndexBufferByteSize / 2,
                            m_DeferredReaderEndian == EndianType.LittleEndian);
                    }
                    else
                    {
                        m_IndexBuffer = clone.ReadUInt32Array(m_DeferredIndexBufferByteSize / 4);
                    }
                }

                if (needDeferredVertex && m_VertexData != null)
                {
                    clone.Position = m_VertexData.m_DeferredDataOffset;
                    m_VertexData.m_DataSize = clone.ReadBytes(m_VertexData.m_DeferredDataByteSize);
                }
            }

            if (!string.IsNullOrEmpty(m_StreamData?.path))
            {
                if (m_VertexData != null && m_VertexData.m_VertexCount > 0)
                {
                    var resourceReader = new ResourceReader(m_StreamData.path, assetsFile, m_StreamData.offset, m_StreamData.size);
                    m_VertexData.m_DataSize = resourceReader.GetData();
                }
            }
            if (version[0] > 3 || (version[0] == 3 && version[1] >= 5)) //3.5 and up
            {
                ReadVertexData();
            }

            if (version[0] > 2 || (version[0] == 2 && version[1] >= 6)) //2.6.0 and later
            {
                DecompressCompressedMesh();
            }

            GetTriangles();

            if (m_VertexCount == 0 && TuanjieVirtualGeometry != null && TuanjieVirtualGeometry.HasClusterPages)
            {
                byte[]? externalVgStream = null;
                if (TuanjieVirtualGeometry.StreamableClusterPageData.Length == 0
                    && !string.IsNullOrEmpty(m_StreamData?.path)
                    && m_StreamData.size > 0)
                {
                    try
                    {
                        var rr = new ResourceReader(m_StreamData.path, assetsFile, m_StreamData.offset, m_StreamData.size);
                        externalVgStream = rr.GetData();
                    }
                    catch
                    {
                        // Leave externalVgStream null so root cluster page can still be decoded.
                    }
                }

                if (TuanjieVirtualGeometryDecoder.TryDecode(TuanjieVirtualGeometry, externalVgStream, out var decodedVg, out var vgDiag)
                    && decodedVg != null
                    && decodedVg.VertexCount > 0)
                {
                    DecodedVirtualGeometry = decodedVg;
                    m_VertexCount = decodedVg.VertexCount;
                    m_Vertices = decodedVg.Vertices;
                    if (decodedVg.Normals.Length > 0) m_Normals = decodedVg.Normals;
                    if (decodedVg.UV0.Length > 0) m_UV0 = decodedVg.UV0;
                    m_Indices = new List<uint>(decodedVg.Indices);
                    if (decodedVg.SubMeshes.Length > 0)
                    {
                        m_OriginalSubMeshes ??= m_SubMeshes;
                        m_SubMeshes = decodedVg.SubMeshes;
                    }
                }
                else
                {
                    TuanjieVirtualGeometry.Diagnostic = vgDiag;
                }
            }
        }

        private void ReadVertexData()
        {
            if (m_VertexData == null)
            {
                return;
            }

            if (m_VertexData.m_VertexCount > int.MaxValue)
            {
                throw new InvalidDataException($"Mesh vertex count {m_VertexData.m_VertexCount} exceeds supported signed 32-bit range.");
            }

            m_VertexCount = (int)m_VertexData.m_VertexCount;
            bool hasBlendWeights = false;
            bool hasBlendIndices = false;
            int blendIndicesDim = 0;

            for (var chn = 0; chn < m_VertexData.m_Channels.Length; chn++)
            {
                var m_Channel = m_VertexData.m_Channels[chn];
                if (m_Channel.dimension > 0)
                {
                    if (chn >= 32)
                    {
                        continue;
                    }
                    if (m_Channel.stream >= m_VertexData.m_Streams.Length)
                    {
                        throw new InvalidDataException($"Vertex channel {chn} references out-of-range stream {m_Channel.stream} (stream count {m_VertexData.m_Streams.Length}).");
                    }
                    var m_Stream = m_VertexData.m_Streams[m_Channel.stream];
                    if ((m_Stream.channelMask & (1u << chn)) != 0)
                    {
                        if (version[0] < 2018 && chn == 2 && m_Channel.format == 2) //kShaderChannelColor && kChannelFormatColor
                        {
                            m_Channel.dimension = 4;
                        }

                        MeshHelper.VertexFormat vertexFormat;
                        try
                        {
                            vertexFormat = MeshHelper.ToVertexFormat(m_Channel.format, version);
                        }
                        catch (ArgumentOutOfRangeException ex)
                        {
                            throw new InvalidDataException($"Invalid vertex channel format {m_Channel.format} on channel {chn}.", ex);
                        }

                        long baseOffsetLong = (long)m_Stream.offset + m_Channel.offset;
                        if (baseOffsetLong > int.MaxValue || m_Stream.stride > int.MaxValue)
                        {
                            throw new InvalidDataException($"Vertex stream layout overflow (offset={baseOffsetLong}, stride={m_Stream.stride}).");
                        }

                        int baseOffset = (int)baseOffsetLong;
                        int streamStride = (int)m_Stream.stride;
                        bool isBigEndian = reader.Endian == EndianType.BigEndian;

                        // Packed 10-10-10-2 signed octahedral normal channel (dimension == 1, 4 bytes per vertex)
                        if (version[0] >= 2018 && chn == 1 && m_Channel.dimension == 1 && MeshHelper.GetFormatSize(vertexFormat) == 4u)
                        {
                            m_Normals = MeshHelper.ReadStridedPackedOctahedralNormals10_10_10_2(
                                m_VertexData.m_DataSize,
                                m_VertexCount,
                                baseOffset,
                                streamStride,
                                isBigEndian);
                            continue;
                        }

                        int[]? componentsIntArray = null;
                        float[]? componentsFloatArray = null;
                        if (MeshHelper.IsIntFormat(vertexFormat))
                            componentsIntArray = MeshHelper.ReadStridedIntArray(m_VertexData.m_DataSize, m_VertexCount, baseOffset, streamStride, m_Channel.dimension, vertexFormat, isBigEndian);
                        else
                            componentsFloatArray = MeshHelper.ReadStridedFloatArray(m_VertexData.m_DataSize, m_VertexCount, baseOffset, streamStride, m_Channel.dimension, vertexFormat, isBigEndian);

                        if (version[0] >= 2018)
                        {
                            switch (chn)
                            {
                                case 0: //kShaderChannelVertex
                                    m_Vertices = componentsFloatArray;
                                    break;
                                case 1: //kShaderChannelNormal
                                    m_Normals = componentsFloatArray;
                                    break;
                                case 2: //kShaderChannelTangent
                                    m_Tangents = componentsFloatArray;
                                    break;
                                case 3: //kShaderChannelColor
                                    m_Colors = componentsFloatArray;
                                    break;
                                case 4: //kShaderChannelTexCoord0
                                    m_UV0 = componentsFloatArray ?? Array.Empty<float>();
                                    break;
                                case 5: //kShaderChannelTexCoord1
                                    m_UV1 = componentsFloatArray;
                                    break;
                                case 6: //kShaderChannelTexCoord2
                                    m_UV2 = componentsFloatArray;
                                    break;
                                case 7: //kShaderChannelTexCoord3
                                    m_UV3 = componentsFloatArray;
                                    break;
                                case 8: //kShaderChannelTexCoord4
                                    m_UV4 = componentsFloatArray;
                                    break;
                                case 9: //kShaderChannelTexCoord5
                                    m_UV5 = componentsFloatArray;
                                    break;
                                case 10: //kShaderChannelTexCoord6
                                    m_UV6 = componentsFloatArray;
                                    break;
                                case 11: //kShaderChannelTexCoord7
                                    m_UV7 = componentsFloatArray;
                                    break;
                                //2018.2 and up
                                case 12: //kShaderChannelBlendWeight
                                    if (componentsFloatArray == null)
                                    {
                                        break;
                                    }
                                    hasBlendWeights = true;
                                    if (m_Skin == null)
                                    {
                                        InitMSkin();
                                    }
                                    {
                                        int weightCount = m_Channel.dimension;
                                        int skinCount = Math.Min(m_VertexCount, m_Skin.Length);
                                        for (int i = 0; i < skinCount; i++)
                                        {
                                            if (weightCount > m_Skin[i].weight.Length)
                                            {
                                                Array.Resize(ref m_Skin[i].weight, weightCount);
                                            }
                                            for (int j = 0; j < weightCount; j++)
                                            {
                                                m_Skin[i].weight[j] = componentsFloatArray[i * weightCount + j];
                                            }
                                        }
                                    }
                                    break;
                                case 13: //kShaderChannelBlendIndices
                                    if (componentsIntArray == null)
                                    {
                                        break;
                                    }
                                    hasBlendIndices = true;
                                    blendIndicesDim = m_Channel.dimension;
                                    if (m_Skin == null)
                                    {
                                        InitMSkin();
                                    }
                                    {
                                        int indexCount = m_Channel.dimension;
                                        int skinCount = Math.Min(m_VertexCount, m_Skin.Length);
                                        for (int i = 0; i < skinCount; i++)
                                        {
                                            if (indexCount > m_Skin[i].boneIndex.Length)
                                            {
                                                Array.Resize(ref m_Skin[i].boneIndex, indexCount);
                                            }
                                            for (int j = 0; j < indexCount; j++)
                                            {
                                                m_Skin[i].boneIndex[j] = componentsIntArray[i * indexCount + j];
                                            }
                                        }
                                    }
                                    break;
                            }
                        }
                        else
                        {
                            switch (chn)
                            {
                                case 0: //kShaderChannelVertex
                                    m_Vertices = componentsFloatArray;
                                    break;
                                case 1: //kShaderChannelNormal
                                    m_Normals = componentsFloatArray;
                                    break;
                                case 2: //kShaderChannelColor
                                    m_Colors = componentsFloatArray;
                                    break;
                                case 3: //kShaderChannelTexCoord0
                                    m_UV0 = componentsFloatArray ?? Array.Empty<float>();
                                    break;
                                case 4: //kShaderChannelTexCoord1
                                    m_UV1 = componentsFloatArray;
                                    break;
                                case 5:
                                    if (version[0] >= 5) //kShaderChannelTexCoord2
                                    {
                                        m_UV2 = componentsFloatArray;
                                    }
                                    else //kShaderChannelTangent
                                    {
                                        m_Tangents = componentsFloatArray;
                                    }
                                    break;
                                case 6: //kShaderChannelTexCoord3
                                    m_UV3 = componentsFloatArray;
                                    break;
                                case 7: //kShaderChannelTangent
                                    m_Tangents = componentsFloatArray;
                                    break;
                            }
                        }
                    }
                }
            }

            // Unity 2020+ stores variable influences in an offset table followed
            // by packed UNorm16-weight/UInt16-joint words. This table remains
            // authoritative when the GPU stream also contains four top slots.
            bool hasLegacyVariableBoneIndices = hasBlendIndices && !hasBlendWeights && blendIndicesDim == 2 && m_Skin != null;
            if (!TryApplyVariableBoneCountWeights(hasLegacyVariableBoneIndices) && hasBlendIndices && !hasBlendWeights && m_Skin != null)
            {
                if (blendIndicesDim == 2 && m_VariableBoneCountWeights != null && m_VariableBoneCountWeights.Length > 0)
                {
                    ulong weightBufferLen = (ulong)m_VariableBoneCountWeights.Length;
                    for (int i = 0; i < m_VertexCount && i < m_Skin.Length; i++)
                    {
                        if (m_Skin[i].boneIndex.Length < 2)
                        {
                            continue;
                        }
                        ulong start = (uint)m_Skin[i].boneIndex[0];
                        int count = m_Skin[i].boneIndex[1];
                        if (count <= 0)
                        {
                            continue;
                        }
                        ulong end = start + (ulong)(uint)count;
                        bool isPairFormat = end <= weightBufferLen / 2UL;
                        bool isPackedFormat = !isPairFormat && end <= weightBufferLen;
                        if (!isPairFormat && !isPackedFormat)
                        {
                            throw new InvalidDataException($"Variable bone weight range [{start}, {end}) exceeds m_VariableBoneCountWeights length {weightBufferLen}.");
                        }
                        int slotCount = Math.Max(4, count);
                        var newIndices = new int[slotCount];
                        var newWeights = new float[slotCount];
                        if (isPairFormat)
                        {
                            for (int k = 0; k < count; k++)
                            {
                                int pairOffset = (int)((start + (ulong)(uint)k) * 2UL);
                                newIndices[k] = (int)m_VariableBoneCountWeights[pairOffset];
                                newWeights[k] = BitConverter.UInt32BitsToSingle(m_VariableBoneCountWeights[pairOffset + 1]);
                            }
                        }
                        else
                        {
                            for (int k = 0; k < count; k++)
                            {
                                uint packed = m_VariableBoneCountWeights[(int)(start + (ulong)(uint)k)];
                                newIndices[k] = (int)(packed & 0xFFFFu);
                                newWeights[k] = (packed >> 16) / 65535f;
                            }
                        }
                        m_Skin[i].boneIndex = newIndices;
                        m_Skin[i].weight = newWeights;
                    }
                }
                else
                {
                    for (int i = 0; i < m_VertexCount && i < m_Skin.Length; i++)
                    {
                        if (m_Skin[i].weight.Length > 0)
                        {
                            m_Skin[i].weight[0] = 1.0f;
                        }
                    }
                }
            }
        }

        private bool TryApplyVariableBoneCountWeights(bool allowLegacyFallback)
        {
            if (m_VertexCount <= 0
                || m_VariableBoneCountWeights == null
                || (long)m_VariableBoneCountWeights.Length < (long)m_VertexCount + 1L)
            {
                return false;
            }

            uint dataStart = (uint)m_VertexCount + 1u;
            if (m_VariableBoneCountWeights[0] != dataStart)
            {
                return false;
            }

            uint tableLength = (uint)m_VariableBoneCountWeights.Length;
            uint prev = dataStart;
            for (int vertex = 0; vertex < m_VertexCount; vertex++)
            {
                uint next = m_VariableBoneCountWeights[vertex + 1];
                if (next < prev || next > tableLength)
                {
                    if (allowLegacyFallback)
                    {
                        return false;
                    }
                    throw new InvalidDataException($"Variable bone-weight range [{prev}, {next}) is invalid.");
                }
                prev = next;
            }

            if (m_Skin == null || m_Skin.Length < m_VertexCount)
            {
                InitMSkin();
            }

            for (int vertex = 0; vertex < m_VertexCount; vertex++)
            {
                uint start = m_VariableBoneCountWeights[vertex];
                uint end = m_VariableBoneCountWeights[vertex + 1];
                int count = checked((int)(end - start));
                int slotCount = Math.Max(4, count);
                var indices = new int[slotCount];
                var weights = new float[slotCount];
                for (int i = 0; i < count; i++)
                {
                    uint packed = m_VariableBoneCountWeights[checked((int)start + i)];
                    indices[i] = (int)(packed & 0xFFFFu);
                    weights[i] = (packed >> 16) / 65535f;
                }
                m_Skin[vertex] ??= new BoneWeights4();
                m_Skin[vertex].boneIndex = indices;
                m_Skin[vertex].weight = weights;
            }
            return true;
        }

        private void DecompressCompressedMesh()
        {
            if (m_CompressedMesh == null)
            {
                return;
            }

            // Compute physically backed upper bounds for zero-bit (0-byte-data) compressed vectors so a corrupt
            // m_NumItems with m_BitSize == 0 cannot amplify 0 input bytes into tens of megabytes of allocations.
            ulong backedIndexUpperBound = (ulong)(m_IndexBuffer?.Length ?? 0);
            if (m_CompressedMesh.m_Triangles.m_BitSize > 0 && m_CompressedMesh.m_Triangles.m_Data != null)
            {
                ulong triFromData = ((ulong)m_CompressedMesh.m_Triangles.m_Data.Length * 8UL) / m_CompressedMesh.m_Triangles.m_BitSize;
                if (triFromData > backedIndexUpperBound)
                {
                    backedIndexUpperBound = triFromData;
                }
            }
            ulong subMeshMaxIndexEnd = 0;
            ulong subMeshVertexBound = 0;
            if (m_SubMeshes != null)
            {
                ulong idxDiv = m_Use16BitIndices ? 2UL : 4UL;
                foreach (var sm in m_SubMeshes)
                {
                    ulong end = (sm.firstByte / idxDiv) + sm.indexCount;
                    if (end > subMeshMaxIndexEnd)
                    {
                        subMeshMaxIndexEnd = end;
                    }
                    ulong vEnd = (ulong)sm.firstVertex + sm.vertexCount;
                    if (vEnd > subMeshVertexBound)
                    {
                        subMeshVertexBound = vEnd;
                    }
                }
            }

            ulong backedVertexUpperBound = m_Vertices is { Length: > 0 }
                ? (ulong)(m_Vertices.Length / 3)
                : backedIndexUpperBound;

            //Vertex
            if (m_CompressedMesh.m_Vertices.m_NumItems > 0)
            {
                if (m_CompressedMesh.m_Vertices.m_BitSize == 0)
                {
                    ulong claimedVertices = m_CompressedMesh.m_Vertices.m_NumItems / 3UL;
                    ulong allowedZeroBitVertices = subMeshVertexBound > 0 ? Math.Min(subMeshVertexBound, Math.Max(backedVertexUpperBound, 4096UL)) : backedVertexUpperBound;
                    if (claimedVertices > allowedZeroBitVertices)
                    {
                        throw new InvalidDataException($"Zero-bit compressed vertex count ({claimedVertices}) exceeds backed mesh bounds ({allowedZeroBitVertices}).");
                    }
                }
                m_Vertices = m_CompressedMesh.m_Vertices.UnpackFloats(3, 3 * 4);
                m_VertexCount = m_Vertices.Length / 3;
                backedVertexUpperBound = Math.Max(backedVertexUpperBound, (ulong)m_VertexCount);
            }
            //UV
            if (m_CompressedMesh.m_UV.m_NumItems > 0)
            {
                if (m_VertexCount < 0)
                {
                    throw new InvalidDataException($"Invalid mesh vertex count {m_VertexCount} for compressed UV unpacking.");
                }
                if (m_CompressedMesh.m_UV.m_BitSize == 0 && (ulong)m_VertexCount > backedVertexUpperBound)
                {
                    throw new InvalidDataException($"Zero-bit compressed UV vertex count ({m_VertexCount}) exceeds backed mesh bounds ({backedVertexUpperBound}).");
                }
                var m_UVInfo = m_CompressedMesh.m_UVInfo;
                if (m_UVInfo != 0)
                {
                    const int kInfoBitsPerUV = 4;
                    const int kUVDimensionMask = 3;
                    const int kUVChannelExists = 4;
                    const int kMaxTexCoordShaderChannels = 8;

                    int uvSrcOffset = 0;
                    for (int uv = 0; uv < kMaxTexCoordShaderChannels; uv++)
                    {
                        var texCoordBits = m_UVInfo >> (uv * kInfoBitsPerUV);
                        texCoordBits &= (1u << kInfoBitsPerUV) - 1u;
                        if ((texCoordBits & kUVChannelExists) != 0)
                        {
                            var uvDim = 1 + (int)(texCoordBits & kUVDimensionMask);
                            var m_UV = m_CompressedMesh.m_UV.UnpackFloats(uvDim, uvDim * 4, uvSrcOffset, m_VertexCount);
                            SetUV(uv, m_UV);
                            try
                            {
                                uvSrcOffset = checked(uvSrcOffset + checked(uvDim * m_VertexCount));
                            }
                            catch (OverflowException ex)
                            {
                                throw new InvalidDataException("Compressed UV offset overflow.", ex);
                            }
                        }
                    }
                }
                else
                {
                    m_UV0 = m_CompressedMesh.m_UV.UnpackFloats(2, 2 * 4, 0, m_VertexCount);
                    if (m_CompressedMesh.m_UV.m_NumItems >= (long)m_VertexCount * 4L)
                    {
                        m_UV1 = m_CompressedMesh.m_UV.UnpackFloats(2, 2 * 4, checked(m_VertexCount * 2), m_VertexCount);
                    }
                }
            }
            //BindPose
            if (version[0] < 5)
            {
                if (m_CompressedMesh.m_BindPoses?.m_NumItems > 0)
                {
                    if (m_CompressedMesh.m_BindPoses.m_BitSize == 0)
                    {
                        ulong maxBones = Math.Max((ulong)(m_BoneNameHashes?.Length ?? 0), backedVertexUpperBound);
                        if (m_CompressedMesh.m_BindPoses.m_NumItems / 16UL > maxBones)
                        {
                            throw new InvalidDataException($"Zero-bit compressed bind pose count ({m_CompressedMesh.m_BindPoses.m_NumItems / 16UL}) exceeds backed bone bounds ({maxBones}).");
                        }
                    }
                    var m_BindPoses_Unpacked = m_CompressedMesh.m_BindPoses.UnpackFloats(16, 4 * 16);
                    int matrixCount = m_BindPoses_Unpacked.Length / 16;
                    m_BindPose = new Matrix4x4[matrixCount];
                    if (matrixCount > 0)
                    {
                        MemoryMarshal.Cast<float, Matrix4x4>(m_BindPoses_Unpacked.AsSpan(0, matrixCount * 16)).CopyTo(m_BindPose);
                        TransposeBindPosesInPlace(m_BindPose);
                    }
                }
            }
            //Normal
            if (m_CompressedMesh.m_Normals.m_NumItems > 0)
            {
                uint expectedNormalCount = m_CompressedMesh.m_Normals.m_NumItems / 2u;
                if (m_CompressedMesh.m_NormalSigns.m_NumItems < expectedNormalCount)
                {
                    throw new InvalidDataException($"Compressed normal signs count ({m_CompressedMesh.m_NormalSigns.m_NumItems}) is smaller than normal count ({expectedNormalCount}).");
                }
                if (m_CompressedMesh.m_Normals.m_BitSize == 0 && expectedNormalCount > backedVertexUpperBound)
                {
                    throw new InvalidDataException($"Zero-bit compressed normal count ({expectedNormalCount}) exceeds backed mesh vertex count ({backedVertexUpperBound}).");
                }
                if (m_CompressedMesh.m_NormalSigns.m_BitSize == 0 && m_CompressedMesh.m_NormalSigns.m_NumItems != expectedNormalCount)
                {
                    throw new InvalidDataException($"Zero-bit compressed normal signs count ({m_CompressedMesh.m_NormalSigns.m_NumItems}) exceeds backed normal count ({expectedNormalCount}).");
                }
                var normalData = m_CompressedMesh.m_Normals.UnpackFloats(2, 4 * 2);
                var signs = m_CompressedMesh.m_NormalSigns.UnpackInts();
                int normalCount = normalData.Length / 2;
                if (signs.Length < normalCount)
                {
                    throw new InvalidDataException($"Compressed normal signs count ({signs.Length}) is smaller than normal count ({normalCount}).");
                }
                m_Normals = new float[checked(normalCount * 3)];
                for (int i = 0; i < normalCount; ++i)
                {
                    var x = normalData[i * 2 + 0];
                    var y = normalData[i * 2 + 1];
                    var zsqr = 1 - x * x - y * y;
                    float z;
                    if (zsqr >= 0f)
                        z = (float)Math.Sqrt(zsqr);
                    else
                    {
                        z = 0;
                        var normal = new Vector3(x, y, z);
                        normal.Normalize();
                        x = normal.X;
                        y = normal.Y;
                        z = normal.Z;
                    }
                    if (signs[i] == 0)
                        z = -z;
                    m_Normals[i * 3] = x;
                    m_Normals[i * 3 + 1] = y;
                    m_Normals[i * 3 + 2] = z;
                }
            }
            //Tangent
            if (m_CompressedMesh.m_Tangents.m_NumItems > 0)
            {
                uint expectedTangentCount = m_CompressedMesh.m_Tangents.m_NumItems / 2u;
                if (m_CompressedMesh.m_TangentSigns.m_NumItems < (ulong)expectedTangentCount * 2UL)
                {
                    throw new InvalidDataException($"Compressed tangent signs count ({m_CompressedMesh.m_TangentSigns.m_NumItems}) is smaller than required ({(ulong)expectedTangentCount * 2UL}).");
                }
                if (m_CompressedMesh.m_Tangents.m_BitSize == 0 && expectedTangentCount > backedVertexUpperBound)
                {
                    throw new InvalidDataException($"Zero-bit compressed tangent count ({expectedTangentCount}) exceeds backed mesh vertex count ({backedVertexUpperBound}).");
                }
                ulong expectedTangentSignCount = (ulong)expectedTangentCount * 2UL;
                if (m_CompressedMesh.m_TangentSigns.m_BitSize == 0 && m_CompressedMesh.m_TangentSigns.m_NumItems != expectedTangentSignCount)
                {
                    throw new InvalidDataException($"Zero-bit compressed tangent signs count ({m_CompressedMesh.m_TangentSigns.m_NumItems}) exceeds backed tangent sign count ({expectedTangentSignCount}).");
                }
                var tangentData = m_CompressedMesh.m_Tangents.UnpackFloats(2, 4 * 2);
                var signs = m_CompressedMesh.m_TangentSigns.UnpackInts();
                int tangentCount = tangentData.Length / 2;
                if (signs.Length < (long)tangentCount * 2L)
                {
                    throw new InvalidDataException($"Compressed tangent signs count ({signs.Length}) is smaller than required ({(long)tangentCount * 2L}).");
                }
                m_Tangents = new float[checked(tangentCount * 4)];
                for (int i = 0; i < tangentCount; ++i)
                {
                    var x = tangentData[i * 2 + 0];
                    var y = tangentData[i * 2 + 1];
                    var zsqr = 1 - x * x - y * y;
                    float z;
                    if (zsqr >= 0f)
                        z = (float)Math.Sqrt(zsqr);
                    else
                    {
                        z = 0;
                        var vector3f = new Vector3(x, y, z);
                        vector3f.Normalize();
                        x = vector3f.X;
                        y = vector3f.Y;
                        z = vector3f.Z;
                    }
                    if (signs[i * 2 + 0] == 0)
                        z = -z;
                    var w = signs[i * 2 + 1] > 0 ? 1.0f : -1.0f;
                    m_Tangents[i * 4] = x;
                    m_Tangents[i * 4 + 1] = y;
                    m_Tangents[i * 4 + 2] = z;
                    m_Tangents[i * 4 + 3] = w;
                }
            }
            //FloatColor
            if (version[0] >= 5)
            {
                if (m_CompressedMesh.m_FloatColors?.m_NumItems > 0)
                {
                    if (m_CompressedMesh.m_FloatColors.m_BitSize == 0 && m_CompressedMesh.m_FloatColors.m_NumItems > backedVertexUpperBound * 4UL)
                    {
                        throw new InvalidDataException($"Zero-bit compressed float color count ({m_CompressedMesh.m_FloatColors.m_NumItems}) exceeds backed mesh vertex count ({backedVertexUpperBound}).");
                    }
                    m_Colors = m_CompressedMesh.m_FloatColors.UnpackFloats(1, 4);
                }
            }
            //Skin
            if (m_CompressedMesh.m_Weights.m_NumItems > 0)
            {
                if (m_VertexCount <= 0
                    || m_CompressedMesh.m_BoneIndices.m_NumItems < m_CompressedMesh.m_Weights.m_NumItems
                    || (m_CompressedMesh.m_Weights.m_BitSize == 0 && m_CompressedMesh.m_Weights.m_NumItems > backedVertexUpperBound * 3UL))
                {
                    throw new InvalidDataException($"Compressed mesh skin weight count ({m_CompressedMesh.m_Weights.m_NumItems}) is inconsistent with backed vertex count ({backedVertexUpperBound}) or bone index count ({m_CompressedMesh.m_BoneIndices.m_NumItems}).");
                }
                if (m_Vertices == null && (ulong)m_VertexCount > m_CompressedMesh.m_Weights.m_NumItems)
                {
                    throw new InvalidDataException($"Compressed mesh skin vertex count ({m_VertexCount}) is inconsistent with backing vertex/weight data (weights={m_CompressedMesh.m_Weights.m_NumItems}).");
                }
                if (m_CompressedMesh.m_BoneIndices.m_BitSize == 0)
                {
                    ulong skinVertexBound = m_CompressedMesh.m_Weights.m_BitSize > 0
                        ? Math.Max(backedVertexUpperBound, (ulong)m_VertexCount)
                        : backedVertexUpperBound;
                    ulong maxBoneIndices = Math.Min(
                        (ulong)m_CompressedMesh.m_Weights.m_NumItems + skinVertexBound,
                        skinVertexBound * 4UL);
                    if (m_CompressedMesh.m_BoneIndices.m_NumItems > maxBoneIndices)
                    {
                        throw new InvalidDataException($"Zero-bit compressed bone index count ({m_CompressedMesh.m_BoneIndices.m_NumItems}) exceeds backed skin bounds ({maxBoneIndices}).");
                    }
                }
                var weights = m_CompressedMesh.m_Weights.UnpackInts();
                var boneIndices = m_CompressedMesh.m_BoneIndices.UnpackInts();
                if (m_Vertices == null && m_VertexCount > weights.Length)
                {
                    throw new InvalidDataException($"Compressed mesh skin vertex count ({m_VertexCount}) is inconsistent with backing vertex/weight data (weights={weights.Length}).");
                }

                InitMSkin();

                int bonePos = 0;
                int boneIndexPos = 0;
                int j = 0;
                int sum = 0;

                for (int i = 0; i < weights.Length; i++)
                {
                    if (bonePos >= m_Skin.Length || boneIndexPos >= boneIndices.Length)
                    {
                        throw new InvalidDataException($"Compressed skin stream exceeded vertex skin ({m_Skin.Length}) or bone index ({boneIndices.Length}) bounds.");
                    }

                    //read bone index and weight.
                    m_Skin[bonePos].weight[j] = weights[i] / 31.0f;
                    m_Skin[bonePos].boneIndex[j] = boneIndices[boneIndexPos++];
                    j++;
                    sum += weights[i];

                    //the weights add up to one. fill the rest for this vertex with zero, and continue with next one.
                    if (sum >= 31)
                    {
                        for (; j < 4; j++)
                        {
                            m_Skin[bonePos].weight[j] = 0;
                            m_Skin[bonePos].boneIndex[j] = 0;
                        }
                        bonePos++;
                        j = 0;
                        sum = 0;
                    }
                    //we read three weights, but they don't add up to one. calculate the fourth one, and read
                    //missing bone index. continue with next vertex.
                    else if (j == 3)
                    {
                        if (boneIndexPos >= boneIndices.Length)
                        {
                            throw new InvalidDataException($"Compressed skin stream missing fourth bone index at position {boneIndexPos} (length {boneIndices.Length}).");
                        }
                        m_Skin[bonePos].weight[j] = (31 - sum) / 31.0f;
                        m_Skin[bonePos].boneIndex[j] = boneIndices[boneIndexPos++];
                        bonePos++;
                        j = 0;
                        sum = 0;
                    }
                }
            }
            //IndexBuffer
            if (m_CompressedMesh.m_Triangles.m_NumItems > 0)
            {
                if (m_CompressedMesh.m_Triangles.m_BitSize == 0)
                {
                    ulong allowedZeroBitIndices = subMeshMaxIndexEnd > 0 ? Math.Min(subMeshMaxIndexEnd, Math.Max(backedIndexUpperBound, 4096UL)) : backedIndexUpperBound;
                    if (m_CompressedMesh.m_Triangles.m_NumItems > allowedZeroBitIndices)
                    {
                        throw new InvalidDataException($"Zero-bit compressed triangle index count ({m_CompressedMesh.m_Triangles.m_NumItems}) exceeds backed submesh bounds ({allowedZeroBitIndices}).");
                    }
                }
                m_IndexBuffer = m_CompressedMesh.m_Triangles.UnpackUInts();
            }
            //Color
            if (m_CompressedMesh.m_Colors?.m_NumItems > 0)
            {
                if (!m_CompressedColorsAdjusted)
                {
                    if (m_CompressedMesh.m_Colors.m_NumItems > uint.MaxValue / 4u)
                    {
                        throw new InvalidDataException($"Compressed color count overflow ({m_CompressedMesh.m_Colors.m_NumItems}).");
                    }
                    m_CompressedMesh.m_Colors.m_NumItems *= 4;
                    m_CompressedMesh.m_Colors.m_BitSize /= 4;
                    m_CompressedColorsAdjusted = true;
                }
                if (m_CompressedMesh.m_Colors.m_BitSize == 0 && m_CompressedMesh.m_Colors.m_NumItems > backedVertexUpperBound * 4UL)
                {
                    throw new InvalidDataException($"Zero-bit compressed color count ({m_CompressedMesh.m_Colors.m_NumItems}) exceeds backed mesh vertex count ({backedVertexUpperBound}).");
                }
                var tempColors = m_CompressedMesh.m_Colors.UnpackInts();
                m_Colors = new float[tempColors.Length];
                for (int v = 0; v < tempColors.Length; v++)
                {
                    m_Colors[v] = tempColors[v] / 255f;
                }
            }
        }

        private void GetTriangles()
        {
            m_Indices.Clear();
            if (m_SubMeshes == null || m_SubMeshes.Length == 0)
            {
                return;
            }

            if (m_OriginalSubMeshIndexCounts == null)
            {
                bool hasNonTriangleTopology = false;
                for (int i = 0; i < m_SubMeshes.Length; i++)
                {
                    if (m_SubMeshes[i].topology != GfxPrimitiveType.Triangles)
                    {
                        hasNonTriangleTopology = true;
                        break;
                    }
                }

                if (hasNonTriangleTopology)
                {
                    m_OriginalSubMeshIndexCounts = new uint[m_SubMeshes.Length];
                    for (int i = 0; i < m_SubMeshes.Length; i++)
                    {
                        m_OriginalSubMeshIndexCounts[i] = m_SubMeshes[i].indexCount;
                    }
                }
            }
            else
            {
                int restoreCount = Math.Min(m_OriginalSubMeshIndexCounts.Length, m_SubMeshes.Length);
                for (int i = 0; i < restoreCount; i++)
                {
                    m_SubMeshes[i].indexCount = m_OriginalSubMeshIndexCounts[i];
                }
            }

            ulong indexBufferLength = (ulong)(m_IndexBuffer?.Length ?? 0);
            if (m_IsCollisionMeshOnly && indexBufferLength == 0 && m_VertexCount == 0)
            {
                // Collision-only meshes strip render vertex/index buffers while keeping SubMesh metadata
                // for cooked physics collision data; leave m_Indices empty cleanly.
                return;
            }

            ulong indexElemBytes = m_Use16BitIndices ? 2UL : 4UL;
            long expectedTotalIndices = 0;
            for (int i = 0; i < m_SubMeshes.Length; i++)
            {
                var sm = m_SubMeshes[i];
                ulong first = sm.firstByte / indexElemBytes;
                ulong count = sm.indexCount;
                if (count == 0 || first > indexBufferLength || count > indexBufferLength - first)
                {
                    continue;
                }

                if (sm.topology == GfxPrimitiveType.Triangles)
                {
                    expectedTotalIndices += (long)(count - (count % 3UL));
                }
                else if (version[0] < 4 || sm.topology == GfxPrimitiveType.TriangleStrip)
                {
                    if (count >= 3UL)
                    {
                        expectedTotalIndices += (long)(count - 2UL) * 3L;
                    }
                }
                else if (sm.topology == GfxPrimitiveType.Quads)
                {
                    expectedTotalIndices += (long)(count / 4UL) * 6L;
                }
            }
            if (expectedTotalIndices > 0)
            {
                m_Indices.EnsureCapacity((int)Math.Min(expectedTotalIndices, Array.MaxLength));
            }

            foreach (var m_SubMesh in m_SubMeshes)
            {
                ulong firstIndex = m_SubMesh.firstByte / indexElemBytes;
                ulong indexCount = m_SubMesh.indexCount;
                var topology = m_SubMesh.topology;
                if (topology == GfxPrimitiveType.Triangles)
                {
                    if (indexCount > 0 && (firstIndex > indexBufferLength || indexCount > indexBufferLength - firstIndex))
                    {
                        throw new InvalidDataException($"SubMesh triangle index range [{firstIndex}, {firstIndex} + {indexCount}) exceeds index buffer length {indexBufferLength}.");
                    }
                    int triIndexCount = (int)(indexCount - (indexCount % 3UL));
                    if (triIndexCount > 0)
                    {
                        int dstOffset = m_Indices.Count;
                        CollectionsMarshal.SetCount(m_Indices, dstOffset + triIndexCount);
                        m_IndexBuffer.AsSpan((int)firstIndex, triIndexCount).CopyTo(CollectionsMarshal.AsSpan(m_Indices).Slice(dstOffset, triIndexCount));
                    }
                }
                else if (version[0] < 4 || topology == GfxPrimitiveType.TriangleStrip)
                {
                    if (indexCount > 0 && (firstIndex > indexBufferLength || indexCount > indexBufferLength - firstIndex))
                    {
                        throw new InvalidDataException($"SubMesh strip index range [{firstIndex}, {firstIndex} + {indexCount}) exceeds index buffer length {indexBufferLength}.");
                    }
                    // de-stripify :
                    uint triIndex = 0;
                    // 'i + 2UL < indexCount' prevents underflow for strips with fewer than 2 indices and signed wraparound for large counts.
                    for (ulong i = 0; i + 2UL < indexCount; i++)
                    {
                        int baseIdx = (int)(firstIndex + i);
                        var a = m_IndexBuffer![baseIdx];
                        var b = m_IndexBuffer[baseIdx + 1];
                        var c = m_IndexBuffer[baseIdx + 2];

                        // skip degenerates
                        if (a == b || a == c || b == c)
                            continue;

                        // do the winding flip-flop of strips :
                        if ((i & 1UL) == 1UL)
                        {
                            m_Indices.Add(b);
                            m_Indices.Add(a);
                        }
                        else
                        {
                            m_Indices.Add(a);
                            m_Indices.Add(b);
                        }
                        m_Indices.Add(c);
                        try
                        {
                            triIndex = checked(triIndex + 3u);
                        }
                        catch (OverflowException ex)
                        {
                            throw new InvalidDataException("Triangle strip expansion overflowed index count.", ex);
                        }
                    }
                    //fix indexCount
                    m_SubMesh.indexCount = triIndex;
                }
                else if (topology == GfxPrimitiveType.Quads)
                {
                    if (indexCount > 0 && (firstIndex > indexBufferLength || indexCount > indexBufferLength - firstIndex))
                    {
                        throw new InvalidDataException($"SubMesh quad index range [{firstIndex}, {firstIndex} + {indexCount}) exceeds index buffer length {indexBufferLength}.");
                    }
                    for (ulong q = 0; q + 3UL < indexCount; q += 4UL)
                    {
                        int baseIdx = (int)(firstIndex + q);
                        m_Indices.Add(m_IndexBuffer![baseIdx]);
                        m_Indices.Add(m_IndexBuffer[baseIdx + 1]);
                        m_Indices.Add(m_IndexBuffer[baseIdx + 2]);
                        m_Indices.Add(m_IndexBuffer[baseIdx]);
                        m_Indices.Add(m_IndexBuffer[baseIdx + 2]);
                        m_Indices.Add(m_IndexBuffer[baseIdx + 3]);
                    }
                    //fix indexCount
                    try
                    {
                        m_SubMesh.indexCount = checked((uint)(indexCount / 4UL) * 6u);
                    }
                    catch (OverflowException ex)
                    {
                        throw new InvalidDataException("Quad triangulation overflowed index count.", ex);
                    }
                }
                else
                {
                    // Non-polygon topology (Lines, LineStrip, Points): set indexCount = 0 so polygon exporters skip it without failing the mesh.
                    m_SubMesh.indexCount = 0;
                }
            }
        }

        [System.Diagnostics.CodeAnalysis.MemberNotNull(nameof(m_Skin))]
        private void InitMSkin()
        {
            if (m_VertexCount < 0)
            {
                throw new InvalidDataException($"Invalid mesh vertex count {m_VertexCount} for skin initialization.");
            }
            m_Skin = new BoneWeights4[m_VertexCount];
            for (int i = 0; i < m_VertexCount; i++)
            {
                m_Skin[i] = new BoneWeights4();
            }
        }

        private void SetUV(int uv, float[] m_UV)
        {
            switch (uv)
            {
                case 0:
                    m_UV0 = m_UV;
                    break;
                case 1:
                    m_UV1 = m_UV;
                    break;
                case 2:
                    m_UV2 = m_UV;
                    break;
                case 3:
                    m_UV3 = m_UV;
                    break;
                case 4:
                    m_UV4 = m_UV;
                    break;
                case 5:
                    m_UV5 = m_UV;
                    break;
                case 6:
                    m_UV6 = m_UV;
                    break;
                case 7:
                    m_UV7 = m_UV;
                    break;
                default:
                    throw new ArgumentOutOfRangeException();
            }
        }

        public int Uv0Stride
        {
            get
            {
                if (m_VertexCount <= 0 || m_UV0 == null || m_UV0.Length % m_VertexCount != 0) return 0;
                int stride = m_UV0.Length / m_VertexCount;
                return stride is >= 2 and <= 4 ? stride : 0;
            }
        }

        public bool HasFiniteUv0(int vertex, int stride)
        {
            if (m_UV0 == null || stride < 2 || vertex < 0) return false;
            long offset = (long)vertex * stride;
            return offset + 1 < m_UV0.Length
                && float.IsFinite(m_UV0[offset])
                && float.IsFinite(m_UV0[offset + 1]);
        }

        public float[]? GetUV(int uv)
        {
            EnsureProcessed();
            switch (uv)
            {
                case 0:
                    return m_UV0;
                case 1:
                    return m_UV1;
                case 2:
                    return m_UV2;
                case 3:
                    return m_UV3;
                case 4:
                    return m_UV4;
                case 5:
                    return m_UV5;
                case 6:
                    return m_UV6;
                case 7:
                    return m_UV7;
                default:
                    throw new ArgumentOutOfRangeException();
            }
        }
    }

    public static class MeshHelper
    {
        public enum VertexChannelFormat
        {
            Float,
            Float16,
            Color,
            Byte,
            UInt32
        }

        public enum VertexFormat2017
        {
            Float,
            Float16,
            Color,
            UNorm8,
            SNorm8,
            UNorm16,
            SNorm16,
            UInt8,
            SInt8,
            UInt16,
            SInt16,
            UInt32,
            SInt32
        }

        public enum VertexFormat
        {
            Float,
            Float16,
            UNorm8,
            SNorm8,
            UNorm16,
            SNorm16,
            UInt8,
            SInt8,
            UInt16,
            SInt16,
            UInt32,
            SInt32
        }

        public static VertexFormat ToVertexFormat(int format, int[] version)
        {
            if (version[0] < 2017)
            {
                switch ((VertexChannelFormat)format)
                {
                    case VertexChannelFormat.Float:
                        return VertexFormat.Float;
                    case VertexChannelFormat.Float16:
                        return VertexFormat.Float16;
                    case VertexChannelFormat.Color: //in 4.x is size 4
                        return VertexFormat.UNorm8;
                    case VertexChannelFormat.Byte:
                        return VertexFormat.UInt8;
                    case VertexChannelFormat.UInt32: //in 5.x
                        return VertexFormat.UInt32;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(format), format, null);
                }
            }
            else if (version[0] < 2019)
            {
                switch ((VertexFormat2017)format)
                {
                    case VertexFormat2017.Float:
                        return VertexFormat.Float;
                    case VertexFormat2017.Float16:
                        return VertexFormat.Float16;
                    case VertexFormat2017.Color:
                    case VertexFormat2017.UNorm8:
                        return VertexFormat.UNorm8;
                    case VertexFormat2017.SNorm8:
                        return VertexFormat.SNorm8;
                    case VertexFormat2017.UNorm16:
                        return VertexFormat.UNorm16;
                    case VertexFormat2017.SNorm16:
                        return VertexFormat.SNorm16;
                    case VertexFormat2017.UInt8:
                        return VertexFormat.UInt8;
                    case VertexFormat2017.SInt8:
                        return VertexFormat.SInt8;
                    case VertexFormat2017.UInt16:
                        return VertexFormat.UInt16;
                    case VertexFormat2017.SInt16:
                        return VertexFormat.SInt16;
                    case VertexFormat2017.UInt32:
                        return VertexFormat.UInt32;
                    case VertexFormat2017.SInt32:
                        return VertexFormat.SInt32;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(format), format, null);
                }
            }
            else
            {
                if (format < (int)VertexFormat.Float || format > (int)VertexFormat.SInt32)
                {
                    throw new ArgumentOutOfRangeException(nameof(format), format, null);
                }
                return (VertexFormat)format;
            }
        }


        public static uint GetFormatSize(VertexFormat format)
        {
            switch (format)
            {
                case VertexFormat.Float:
                case VertexFormat.UInt32:
                case VertexFormat.SInt32:
                    return 4u;
                case VertexFormat.Float16:
                case VertexFormat.UNorm16:
                case VertexFormat.SNorm16:
                case VertexFormat.UInt16:
                case VertexFormat.SInt16:
                    return 2u;
                case VertexFormat.UNorm8:
                case VertexFormat.SNorm8:
                case VertexFormat.UInt8:
                case VertexFormat.SInt8:
                    return 1u;
                default:
                    throw new ArgumentOutOfRangeException(nameof(format), format, null);
            }
        }

        public static bool IsIntFormat(VertexFormat format)
        {
            return format >= VertexFormat.UInt8;
        }

        private static void ValidateStridedReadParameters(
            byte[] data,
            int vertexCount,
            int baseOffset,
            int streamStride,
            int dimension,
            int componentByteSize,
            out int outputLength)
        {
            if (data == null)
            {
                throw new InvalidDataException("Vertex data buffer is null.");
            }
            if (vertexCount < 0 || dimension < 0 || baseOffset < 0 || streamStride < 0)
            {
                throw new InvalidDataException($"Invalid vertex read parameters (vertexCount={vertexCount}, dimension={dimension}, baseOffset={baseOffset}, streamStride={streamStride}).");
            }
            if (vertexCount == 0 || dimension == 0)
            {
                outputLength = 0;
                return;
            }
            if (vertexCount > 1 && streamStride <= 0)
            {
                throw new InvalidDataException($"Invalid zero stream stride for {vertexCount} vertices.");
            }
            long totalOutput = (long)vertexCount * dimension;
            if (totalOutput > Array.MaxLength)
            {
                throw new InvalidDataException($"Vertex component count {totalOutput} exceeds maximum array length.");
            }
            long channelSpan = (long)dimension * componentByteSize;
            long lastVertexOffset = (long)(vertexCount - 1) * streamStride;
            long requiredBytes = baseOffset + lastVertexOffset + channelSpan;
            if (requiredBytes > data.Length)
            {
                throw new InvalidDataException($"Vertex buffer too small ({data.Length} bytes); channel requires {requiredBytes} bytes (vertices={vertexCount}, offset={baseOffset}, stride={streamStride}, dim={dimension}, elemSize={componentByteSize}).");
            }
            outputLength = (int)totalOutput;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void DecodeSinglePackedOctahedralNormal10_10_10_2(int bits, out float nx, out float ny, out float nz)
        {
            const float InvScale = 1.0f / 511.0f;
            int sx = (bits << 22) >> 22;
            int sy = (bits << 12) >> 22;
            float ox = Math.Clamp(sx * InvScale, -1.0f, 1.0f);
            float oy = Math.Clamp(sy * InvScale, -1.0f, 1.0f);
            float oz = 1.0f - MathF.Abs(ox) - MathF.Abs(oy);
            nx = ox;
            ny = oy;
            if (oz < 0.0f)
            {
                nx = (1.0f - MathF.Abs(oy)) * (sx >= 0 ? 1.0f : -1.0f);
                ny = (1.0f - MathF.Abs(ox)) * (sy >= 0 ? 1.0f : -1.0f);
            }

            float lenSq = nx * nx + ny * ny + oz * oz;
            if (lenSq > 1e-12f)
            {
                float invLen = 1.0f / MathF.Sqrt(lenSq);
                nx *= invLen;
                ny *= invLen;
                nz = oz * invLen;
            }
            else
            {
                nx = 0.0f;
                ny = 0.0f;
                nz = 1.0f;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<int> ReverseEndianness256(Vector256<int> value)
        {
            if (Avx2.IsSupported)
            {
                Vector256<byte> mask = Vector256.Create(
                    (byte)3, 2, 1, 0, 7, 6, 5, 4, 11, 10, 9, 8, 15, 14, 13, 12,
                    3, 2, 1, 0, 7, 6, 5, 4, 11, 10, 9, 8, 15, 14, 13, 12);
                return Avx2.Shuffle(value.AsByte(), mask).AsInt32();
            }

            Vector256<uint> u = value.AsUInt32();
            Vector256<uint> b0 = Vector256.ShiftLeft(u, 24);
            Vector256<uint> b1 = Vector256.ShiftLeft(u & Vector256.Create(0x0000FF00u), 8);
            Vector256<uint> b2 = Vector256.ShiftRightLogical(u & Vector256.Create(0x00FF0000u), 8);
            Vector256<uint> b3 = Vector256.ShiftRightLogical(u, 24);
            return (b0 | b1 | b2 | b3).AsInt32();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<int> ReverseEndianness128(Vector128<int> value)
        {
            if (Ssse3.IsSupported)
            {
                Vector128<byte> mask = Vector128.Create(
                    (byte)3, 2, 1, 0, 7, 6, 5, 4, 11, 10, 9, 8, 15, 14, 13, 12);
                return Ssse3.Shuffle(value.AsByte(), mask).AsInt32();
            }

            Vector128<uint> u = value.AsUInt32();
            Vector128<uint> b0 = Vector128.ShiftLeft(u, 24);
            Vector128<uint> b1 = Vector128.ShiftLeft(u & Vector128.Create(0x0000FF00u), 8);
            Vector128<uint> b2 = Vector128.ShiftRightLogical(u & Vector128.Create(0x00FF0000u), 8);
            Vector128<uint> b3 = Vector128.ShiftRightLogical(u, 24);
            return (b0 | b1 | b2 | b3).AsInt32();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void StoreInterleaved4(
            Vector128<float> x,
            Vector128<float> y,
            Vector128<float> z,
            ref float dst,
            nuint dstOffset)
        {
            if (Sse.IsSupported)
            {
                Vector128<float> xyLo = Sse.UnpackLow(x, y);
                Vector128<float> xyHi = Sse.UnpackHigh(x, y);
                Vector128<float> zx = Sse.Shuffle(z, x, 0b_11_01_10_00);
                Vector128<float> yz = Sse.Shuffle(y, z, 0b_11_01_11_01);

                Vector128<float> out0 = Sse.Shuffle(xyLo, zx, 0b_10_00_01_00);
                Vector128<float> out1 = Sse.Shuffle(yz, xyHi, 0b_01_00_10_00);
                Vector128<float> out2 = Sse.Shuffle(zx, yz, 0b_11_01_11_01);

                Vector128.StoreUnsafe(out0, ref dst, dstOffset);
                Vector128.StoreUnsafe(out1, ref dst, dstOffset + 4);
                Vector128.StoreUnsafe(out2, ref dst, dstOffset + 8);
                return;
            }

            ref float p = ref Unsafe.Add(ref dst, dstOffset);
            Unsafe.Add(ref p, 0) = x.GetElement(0);
            Unsafe.Add(ref p, 1) = y.GetElement(0);
            Unsafe.Add(ref p, 2) = z.GetElement(0);
            Unsafe.Add(ref p, 3) = x.GetElement(1);
            Unsafe.Add(ref p, 4) = y.GetElement(1);
            Unsafe.Add(ref p, 5) = z.GetElement(1);
            Unsafe.Add(ref p, 6) = x.GetElement(2);
            Unsafe.Add(ref p, 7) = y.GetElement(2);
            Unsafe.Add(ref p, 8) = z.GetElement(2);
            Unsafe.Add(ref p, 9) = x.GetElement(3);
            Unsafe.Add(ref p, 10) = y.GetElement(3);
            Unsafe.Add(ref p, 11) = z.GetElement(3);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void StoreInterleaved8(
            Vector256<float> x,
            Vector256<float> y,
            Vector256<float> z,
            ref float dst,
            nuint dstOffset)
        {
            if (Avx.IsSupported)
            {
                Vector256<float> xyLo = Avx.UnpackLow(x, y);
                Vector256<float> xyHi = Avx.UnpackHigh(x, y);
                Vector256<float> zx = Avx.Shuffle(z, x, 0b_11_01_10_00);
                Vector256<float> yz = Avx.Shuffle(y, z, 0b_11_01_11_01);

                Vector256<float> out0 = Avx.Shuffle(xyLo, zx, 0b_10_00_01_00);
                Vector256<float> out1 = Avx.Shuffle(yz, xyHi, 0b_01_00_10_00);
                Vector256<float> out2 = Avx.Shuffle(zx, yz, 0b_11_01_11_01);

                Vector256<float> s0 = Avx.Permute2x128(out0, out1, 0x20);
                Vector256<float> s1 = Avx.Permute2x128(out2, out0, 0x30);
                Vector256<float> s2 = Avx.Permute2x128(out1, out2, 0x31);

                Vector256.StoreUnsafe(s0, ref dst, dstOffset);
                Vector256.StoreUnsafe(s1, ref dst, dstOffset + 8);
                Vector256.StoreUnsafe(s2, ref dst, dstOffset + 16);
                return;
            }

            StoreInterleaved4(x.GetLower(), y.GetLower(), z.GetLower(), ref dst, dstOffset);
            StoreInterleaved4(x.GetUpper(), y.GetUpper(), z.GetUpper(), ref dst, dstOffset + 12);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void DecodeOctahedralBlock8(Vector256<int> bits, ref float dst, nuint dstOffset)
        {
            Vector256<float> vInvScale = Vector256.Create(1.0f / 511.0f);
            Vector256<float> vOne = Vector256<float>.One;
            Vector256<float> vNegOne = Vector256.Create(-1.0f);
            Vector256<float> vZero = Vector256<float>.Zero;
            Vector256<float> vEps = Vector256.Create(1e-12f);
            Vector256<int> vSignBit = Vector256.Create(unchecked((int)0x80000000));

            Vector256<int> sx = Vector256.ShiftRightArithmetic(Vector256.ShiftLeft(bits, 22), 22);
            Vector256<int> sy = Vector256.ShiftRightArithmetic(Vector256.ShiftLeft(bits, 12), 22);

            Vector256<float> ox = Vector256.ClampNative(Vector256.ConvertToSingle(sx) * vInvScale, vNegOne, vOne);
            Vector256<float> oy = Vector256.ClampNative(Vector256.ConvertToSingle(sy) * vInvScale, vNegOne, vOne);

            Vector256<float> absOx = Vector256.Abs(ox);
            Vector256<float> absOy = Vector256.Abs(oy);
            Vector256<float> oz = (vOne - absOx) - absOy;

            Vector256<float> foldMask = Vector256.LessThan(oz, vZero);
            Vector256<float> foldedX = Vector256.BitwiseOr(vOne - absOy, Vector256.BitwiseAnd(sx, vSignBit).AsSingle());
            Vector256<float> foldedY = Vector256.BitwiseOr(vOne - absOx, Vector256.BitwiseAnd(sy, vSignBit).AsSingle());

            Vector256<float> nx = Vector256.ConditionalSelect(foldMask, foldedX, ox);
            Vector256<float> ny = Vector256.ConditionalSelect(foldMask, foldedY, oy);

            Vector256<float> lenSq = (nx * nx + ny * ny) + oz * oz;
            Vector256<float> validMask = Vector256.GreaterThan(lenSq, vEps);
            Vector256<float> invLen = vOne / Vector256.Sqrt(Vector256.ConditionalSelect(validMask, lenSq, vOne));

            nx = Vector256.ConditionalSelect(validMask, nx * invLen, vZero);
            ny = Vector256.ConditionalSelect(validMask, ny * invLen, vZero);
            Vector256<float> nz = Vector256.ConditionalSelect(validMask, oz * invLen, vOne);

            StoreInterleaved8(nx, ny, nz, ref dst, dstOffset);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void DecodeOctahedralBlock4(Vector128<int> bits, ref float dst, nuint dstOffset)
        {
            Vector128<float> vInvScale = Vector128.Create(1.0f / 511.0f);
            Vector128<float> vOne = Vector128<float>.One;
            Vector128<float> vNegOne = Vector128.Create(-1.0f);
            Vector128<float> vZero = Vector128<float>.Zero;
            Vector128<float> vEps = Vector128.Create(1e-12f);
            Vector128<int> vSignBit = Vector128.Create(unchecked((int)0x80000000));

            Vector128<int> sx = Vector128.ShiftRightArithmetic(Vector128.ShiftLeft(bits, 22), 22);
            Vector128<int> sy = Vector128.ShiftRightArithmetic(Vector128.ShiftLeft(bits, 12), 22);

            Vector128<float> ox = Vector128.ClampNative(Vector128.ConvertToSingle(sx) * vInvScale, vNegOne, vOne);
            Vector128<float> oy = Vector128.ClampNative(Vector128.ConvertToSingle(sy) * vInvScale, vNegOne, vOne);

            Vector128<float> absOx = Vector128.Abs(ox);
            Vector128<float> absOy = Vector128.Abs(oy);
            Vector128<float> oz = (vOne - absOx) - absOy;

            Vector128<float> foldMask = Vector128.LessThan(oz, vZero);
            Vector128<float> foldedX = Vector128.BitwiseOr(vOne - absOy, Vector128.BitwiseAnd(sx, vSignBit).AsSingle());
            Vector128<float> foldedY = Vector128.BitwiseOr(vOne - absOx, Vector128.BitwiseAnd(sy, vSignBit).AsSingle());

            Vector128<float> nx = Vector128.ConditionalSelect(foldMask, foldedX, ox);
            Vector128<float> ny = Vector128.ConditionalSelect(foldMask, foldedY, oy);

            Vector128<float> lenSq = (nx * nx + ny * ny) + oz * oz;
            Vector128<float> validMask = Vector128.GreaterThan(lenSq, vEps);
            Vector128<float> invLen = vOne / Vector128.Sqrt(Vector128.ConditionalSelect(validMask, lenSq, vOne));

            nx = Vector128.ConditionalSelect(validMask, nx * invLen, vZero);
            ny = Vector128.ConditionalSelect(validMask, ny * invLen, vZero);
            Vector128<float> nz = Vector128.ConditionalSelect(validMask, oz * invLen, vOne);

            StoreInterleaved4(nx, ny, nz, ref dst, dstOffset);
        }

        private static void DecodePackedOctahedralNormals10_10_10_2ByteSwapped(ReadOnlySpan<int> packed, Span<float> destination)
        {
            ref int srcRef = ref MemoryMarshal.GetReference(packed);
            ref float dstRef = ref MemoryMarshal.GetReference(destination);
            nuint count = (nuint)packed.Length;
            nuint i = 0;

            if (Vector256.IsHardwareAccelerated)
            {
                for (; i + 8 <= count; i += 8)
                {
                    Vector256<int> bits = ReverseEndianness256(Vector256.LoadUnsafe(ref srcRef, i));
                    DecodeOctahedralBlock8(bits, ref dstRef, i * 3);
                }
            }

            if (Vector128.IsHardwareAccelerated)
            {
                for (; i + 4 <= count; i += 4)
                {
                    Vector128<int> bits = ReverseEndianness128(Vector128.LoadUnsafe(ref srcRef, i));
                    DecodeOctahedralBlock4(bits, ref dstRef, i * 3);
                }
            }

            for (; i < count; i++)
            {
                int bits = BinaryPrimitives.ReverseEndianness(Unsafe.Add(ref srcRef, i));
                DecodeSinglePackedOctahedralNormal10_10_10_2(bits, out float nx, out float ny, out float nz);
                nuint outOff = i * 3;
                Unsafe.Add(ref dstRef, outOff) = nx;
                Unsafe.Add(ref dstRef, outOff + 1) = ny;
                Unsafe.Add(ref dstRef, outOff + 2) = nz;
            }
        }

        private static void DecodeStridedPackedOctahedralNormals10_10_10_2(
            byte[] data,
            int vertexCount,
            int baseOffset,
            int streamStride,
            bool needsByteSwap,
            float[] result)
        {
            ref byte baseRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(data), baseOffset);
            ref float dstRef = ref MemoryMarshal.GetArrayDataReference(result);
            nuint count = (nuint)vertexCount;
            nuint stride1 = (nuint)streamStride;
            nuint stride2 = stride1 * 2;
            nuint stride3 = stride1 * 3;
            nuint stride4 = stride1 * 4;
            nuint stride8 = stride1 * 8;
            nuint i = 0;
            nuint byteOffset = 0;

            if (!needsByteSwap)
            {
                if (Vector256.IsHardwareAccelerated)
                {
                    for (; i + 8 <= count; i += 8, byteOffset += stride8)
                    {
                        ref byte p0 = ref Unsafe.AddByteOffset(ref baseRef, byteOffset);
                        ref byte p4 = ref Unsafe.AddByteOffset(ref p0, stride4);
                        Vector128<int> lo = Vector128.Create(
                            Unsafe.ReadUnaligned<int>(ref p0),
                            Unsafe.ReadUnaligned<int>(ref Unsafe.AddByteOffset(ref p0, stride1)),
                            Unsafe.ReadUnaligned<int>(ref Unsafe.AddByteOffset(ref p0, stride2)),
                            Unsafe.ReadUnaligned<int>(ref Unsafe.AddByteOffset(ref p0, stride3)));
                        Vector128<int> hi = Vector128.Create(
                            Unsafe.ReadUnaligned<int>(ref p4),
                            Unsafe.ReadUnaligned<int>(ref Unsafe.AddByteOffset(ref p4, stride1)),
                            Unsafe.ReadUnaligned<int>(ref Unsafe.AddByteOffset(ref p4, stride2)),
                            Unsafe.ReadUnaligned<int>(ref Unsafe.AddByteOffset(ref p4, stride3)));
                        DecodeOctahedralBlock8(Vector256.Create(lo, hi), ref dstRef, i * 3);
                    }
                }

                if (Vector128.IsHardwareAccelerated)
                {
                    for (; i + 4 <= count; i += 4, byteOffset += stride4)
                    {
                        ref byte p0 = ref Unsafe.AddByteOffset(ref baseRef, byteOffset);
                        Vector128<int> bits = Vector128.Create(
                            Unsafe.ReadUnaligned<int>(ref p0),
                            Unsafe.ReadUnaligned<int>(ref Unsafe.AddByteOffset(ref p0, stride1)),
                            Unsafe.ReadUnaligned<int>(ref Unsafe.AddByteOffset(ref p0, stride2)),
                            Unsafe.ReadUnaligned<int>(ref Unsafe.AddByteOffset(ref p0, stride3)));
                        DecodeOctahedralBlock4(bits, ref dstRef, i * 3);
                    }
                }

                for (; i < count; i++, byteOffset += stride1)
                {
                    int bits = Unsafe.ReadUnaligned<int>(ref Unsafe.AddByteOffset(ref baseRef, byteOffset));
                    DecodeSinglePackedOctahedralNormal10_10_10_2(bits, out float nx, out float ny, out float nz);
                    nuint outOff = i * 3;
                    Unsafe.Add(ref dstRef, outOff) = nx;
                    Unsafe.Add(ref dstRef, outOff + 1) = ny;
                    Unsafe.Add(ref dstRef, outOff + 2) = nz;
                }
            }
            else
            {
                if (Vector256.IsHardwareAccelerated)
                {
                    for (; i + 8 <= count; i += 8, byteOffset += stride8)
                    {
                        ref byte p0 = ref Unsafe.AddByteOffset(ref baseRef, byteOffset);
                        ref byte p4 = ref Unsafe.AddByteOffset(ref p0, stride4);
                        Vector128<int> lo = Vector128.Create(
                            Unsafe.ReadUnaligned<int>(ref p0),
                            Unsafe.ReadUnaligned<int>(ref Unsafe.AddByteOffset(ref p0, stride1)),
                            Unsafe.ReadUnaligned<int>(ref Unsafe.AddByteOffset(ref p0, stride2)),
                            Unsafe.ReadUnaligned<int>(ref Unsafe.AddByteOffset(ref p0, stride3)));
                        Vector128<int> hi = Vector128.Create(
                            Unsafe.ReadUnaligned<int>(ref p4),
                            Unsafe.ReadUnaligned<int>(ref Unsafe.AddByteOffset(ref p4, stride1)),
                            Unsafe.ReadUnaligned<int>(ref Unsafe.AddByteOffset(ref p4, stride2)),
                            Unsafe.ReadUnaligned<int>(ref Unsafe.AddByteOffset(ref p4, stride3)));
                        DecodeOctahedralBlock8(ReverseEndianness256(Vector256.Create(lo, hi)), ref dstRef, i * 3);
                    }
                }

                if (Vector128.IsHardwareAccelerated)
                {
                    for (; i + 4 <= count; i += 4, byteOffset += stride4)
                    {
                        ref byte p0 = ref Unsafe.AddByteOffset(ref baseRef, byteOffset);
                        Vector128<int> bits = Vector128.Create(
                            Unsafe.ReadUnaligned<int>(ref p0),
                            Unsafe.ReadUnaligned<int>(ref Unsafe.AddByteOffset(ref p0, stride1)),
                            Unsafe.ReadUnaligned<int>(ref Unsafe.AddByteOffset(ref p0, stride2)),
                            Unsafe.ReadUnaligned<int>(ref Unsafe.AddByteOffset(ref p0, stride3)));
                        DecodeOctahedralBlock4(ReverseEndianness128(bits), ref dstRef, i * 3);
                    }
                }

                for (; i < count; i++, byteOffset += stride1)
                {
                    int bits = BinaryPrimitives.ReverseEndianness(
                        Unsafe.ReadUnaligned<int>(ref Unsafe.AddByteOffset(ref baseRef, byteOffset)));
                    DecodeSinglePackedOctahedralNormal10_10_10_2(bits, out float nx, out float ny, out float nz);
                    nuint outOff = i * 3;
                    Unsafe.Add(ref dstRef, outOff) = nx;
                    Unsafe.Add(ref dstRef, outOff + 1) = ny;
                    Unsafe.Add(ref dstRef, outOff + 2) = nz;
                }
            }
        }

        /// <summary>
        /// Decodes signed 10-10-10-2 packed octahedral normals (bits 0..9 = X, bits 10..19 = Y)
        /// into unit-length 3-component float vectors <c>(nx, ny, nz)</c> with zero heap allocations.
        /// </summary>
        public static void DecodePackedOctahedralNormals10_10_10_2(ReadOnlySpan<int> packed, Span<float> destination)
        {
            int required = checked(packed.Length * 3);
            if (destination.Length < required)
            {
                throw new ArgumentException($"Destination span length ({destination.Length}) must be at least {required}.", nameof(destination));
            }

            if (packed.IsEmpty)
            {
                return;
            }

            ref int srcRef = ref MemoryMarshal.GetReference(packed);
            ref float dstRef = ref MemoryMarshal.GetReference(destination);
            nuint count = (nuint)packed.Length;
            nuint i = 0;

            if (Vector256.IsHardwareAccelerated)
            {
                for (; i + 8 <= count; i += 8)
                {
                    Vector256<int> bits = Vector256.LoadUnsafe(ref srcRef, i);
                    DecodeOctahedralBlock8(bits, ref dstRef, i * 3);
                }
            }

            if (Vector128.IsHardwareAccelerated)
            {
                for (; i + 4 <= count; i += 4)
                {
                    Vector128<int> bits = Vector128.LoadUnsafe(ref srcRef, i);
                    DecodeOctahedralBlock4(bits, ref dstRef, i * 3);
                }
            }

            for (; i < count; i++)
            {
                DecodeSinglePackedOctahedralNormal10_10_10_2(Unsafe.Add(ref srcRef, i), out float nx, out float ny, out float nz);
                nuint outOff = i * 3;
                Unsafe.Add(ref dstRef, outOff) = nx;
                Unsafe.Add(ref dstRef, outOff + 1) = ny;
                Unsafe.Add(ref dstRef, outOff + 2) = nz;
            }
        }

        /// <summary>
        /// Reads strided 32-bit packed 10-10-10-2 octahedral normals directly from a vertex buffer
        /// and decodes them into a flat <c>float[vertexCount * 3]</c> unit-normal array.
        /// </summary>
        public static float[] ReadStridedPackedOctahedralNormals10_10_10_2(
            byte[] data,
            int vertexCount,
            int baseOffset,
            int streamStride,
            bool bigEndian)
        {
            ValidateStridedReadParameters(data, vertexCount, baseOffset, streamStride, dimension: 1, componentByteSize: 4, out int packedCount);
            if (packedCount == 0)
            {
                return Array.Empty<float>();
            }

            var result = new float[checked(vertexCount * 3)];
            bool needsByteSwap = bigEndian == BitConverter.IsLittleEndian;

            if (streamStride == 4)
            {
                ReadOnlySpan<int> packed = MemoryMarshal.Cast<byte, int>(data.AsSpan(baseOffset, checked(vertexCount * 4)));
                if (needsByteSwap)
                {
                    DecodePackedOctahedralNormals10_10_10_2ByteSwapped(packed, result);
                }
                else
                {
                    DecodePackedOctahedralNormals10_10_10_2(packed, result);
                }
                return result;
            }

            DecodeStridedPackedOctahedralNormals10_10_10_2(data, vertexCount, baseOffset, streamStride, needsByteSwap, result);
            return result;
        }

        public static float[] ReadStridedFloatArray(
            byte[] data,
            int vertexCount,
            int baseOffset,
            int streamStride,
            int dimension,
            VertexFormat format,
            bool bigEndian)
        {
            int componentByteSize = (int)GetFormatSize(format);
            ValidateStridedReadParameters(data, vertexCount, baseOffset, streamStride, dimension, componentByteSize, out int outputLength);
            if (outputLength == 0)
            {
                return Array.Empty<float>();
            }

            var result = new float[outputLength];
            GeometrySimdKernels.ReadStridedFloatArray(data, vertexCount, baseOffset, streamStride, dimension, format, bigEndian, result);
            return result;
        }

        public static int[] ReadStridedIntArray(
            byte[] data,
            int vertexCount,
            int baseOffset,
            int streamStride,
            int dimension,
            VertexFormat format,
            bool bigEndian)
        {
            int componentByteSize = (int)GetFormatSize(format);
            ValidateStridedReadParameters(data, vertexCount, baseOffset, streamStride, dimension, componentByteSize, out int outputLength);
            if (outputLength == 0)
            {
                return Array.Empty<int>();
            }

            var result = new int[outputLength];
            GeometrySimdKernels.ReadStridedIntArray(data, vertexCount, baseOffset, streamStride, dimension, format, bigEndian, result);
            return result;
        }

        public static float[] BytesToFloatArray(byte[] inputBytes, VertexFormat format)
        {
            ArgumentNullException.ThrowIfNull(inputBytes);
            int size = (int)GetFormatSize(format);
            int len = inputBytes.Length / size;
            if (len == 0)
            {
                return Array.Empty<float>();
            }

            var result = new float[len];
            GeometrySimdKernels.ReadStridedFloatArray(
                inputBytes,
                len,
                0,
                size,
                1,
                format,
                bigEndian: !BitConverter.IsLittleEndian,
                result);
            return result;
        }

        public static int[] BytesToIntArray(byte[] inputBytes, VertexFormat format)
        {
            ArgumentNullException.ThrowIfNull(inputBytes);
            int size = (int)GetFormatSize(format);
            int len = inputBytes.Length / size;
            if (len == 0)
            {
                return Array.Empty<int>();
            }

            var result = new int[len];
            GeometrySimdKernels.ReadStridedIntArray(
                inputBytes,
                len,
                0,
                size,
                1,
                format,
                bigEndian: !BitConverter.IsLittleEndian,
                result);
            return result;
        }
    }
}
