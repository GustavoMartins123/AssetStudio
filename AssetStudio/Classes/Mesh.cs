using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AssetStudio
{
    public class MinMaxAABB
    {
        public Vector3 m_Min;
        public Vector3 m_Max;

        public MinMaxAABB(BinaryReader reader)
        {
            m_Min = reader.ReadVector3();
            m_Max = reader.ReadVector3();
        }
    }

    public class CompressedMesh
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

    public class StreamInfo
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

    public class ChannelInfo
    {
        public byte stream;
        public byte offset;
        public byte format;
        public byte dimension;

        public ChannelInfo() { }

        public ChannelInfo(ObjectReader reader)
        {
            stream = reader.ReadByte();
            offset = reader.ReadByte();
            format = reader.ReadByte();
            dimension = (byte)(reader.ReadByte() & 0xF);
        }
    }

    public class VertexData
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
                reader.CheckArrayLength(m_ChannelsSize);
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
                    reader.CheckArrayLength(streamCount);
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
                long remainingInObject = reader.byteSize - (reader.Position - reader.byteStart);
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

        private void GetStreams(int[] version)
        {
            var streamCount = m_Channels.Length > 0 ? m_Channels.Max(x => x.stream) + 1 : 0;
            m_Streams = new StreamInfo[streamCount];
            uint offset = 0;
            for (int s = 0; s < streamCount; s++)
            {
                uint chnMask = 0;
                uint stride = 0;
                for (int chn = 0; chn < m_Channels.Length; chn++)
                {
                    var m_Channel = m_Channels[chn];
                    if (m_Channel.stream == s)
                    {
                        if (m_Channel.dimension > 0)
                        {
                            if (version[0] < 2018 && chn == 2 && m_Channel.format == 2) //kShaderChannelColor && kChannelFormatColor
                            {
                                m_Channel.dimension = 4;
                            }
                            chnMask |= 1u << chn;
                            stride += m_Channel.dimension * MeshHelper.GetFormatSize(MeshHelper.ToVertexFormat(m_Channel.format, version));
                        }
                    }
                }
                m_Streams[s] = new StreamInfo
                {
                    channelMask = chnMask,
                    offset = offset,
                    stride = stride,
                    dividerOp = 0,
                    frequency = 0
                };
                offset += m_VertexCount * stride;
                //static size_t AlignStreamSize (size_t size) { return (size + (kVertexStreamAlign-1)) & ~(kVertexStreamAlign-1); }
                offset = (offset + (16u - 1u)) & ~(16u - 1u);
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
                var channelMask = new BitArray(new[] { (int)m_Stream.channelMask });
                byte offset = 0;
                for (int i = 0; i < 6; i++)
                {
                    if (channelMask.Get(i))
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

    public class BoneWeights4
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

    public class BlendShapeVertex
    {
        public Vector3 vertex;
        public Vector3 normal;
        public Vector3 tangent;
        public uint index;

        public BlendShapeVertex(ObjectReader reader)
        {
            vertex = reader.ReadVector3();
            normal = reader.ReadVector3();
            tangent = reader.ReadVector3();
            index = reader.ReadUInt32();
        }
    }

    public class MeshBlendShape
    {
        public uint firstVertex;
        public uint vertexCount;
        public bool hasNormals;
        public bool hasTangents;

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

    public class MeshBlendShapeChannel
    {
        public string name;
        public uint nameHash;
        public int frameIndex;
        public int frameCount;

        public MeshBlendShapeChannel(ObjectReader reader)
        {
            name = reader.ReadAlignedString();
            nameHash = reader.ReadUInt32();
            frameIndex = reader.ReadInt32();
            frameCount = reader.ReadInt32();
        }
    }

    public class BlendShapeData
    {
        public BlendShapeVertex[] vertices = Array.Empty<BlendShapeVertex>();
        public MeshBlendShape[] shapes = Array.Empty<MeshBlendShape>();
        public MeshBlendShapeChannel[] channels = Array.Empty<MeshBlendShapeChannel>();
        public float[] fullWeights = Array.Empty<float>();

        public BlendShapeData(ObjectReader reader)
        {
            var version = reader.version;

            if (version[0] > 4 || (version[0] == 4 && version[1] >= 3)) //4.3 and up
            {
                int numVerts = reader.ReadInt32();
                reader.CheckArrayLength(numVerts);
                vertices = new BlendShapeVertex[numVerts];
                for (int i = 0; i < numVerts; i++)
                {
                    vertices[i] = new BlendShapeVertex(reader);
                }

                int numShapes = reader.ReadInt32();
                reader.CheckArrayLength(numShapes);
                shapes = new MeshBlendShape[numShapes];
                for (int i = 0; i < numShapes; i++)
                {
                    shapes[i] = new MeshBlendShape(reader);
                }

                int numChannels = reader.ReadInt32();
                reader.CheckArrayLength(numChannels);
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
                reader.CheckArrayLength(m_ShapesSize);
                var m_Shapes = new MeshBlendShape[m_ShapesSize];
                for (int i = 0; i < m_ShapesSize; i++)
                {
                    m_Shapes[i] = new MeshBlendShape(reader);
                }
                reader.AlignStream();
                var m_ShapeVerticesSize = reader.ReadInt32();
                reader.CheckArrayLength(m_ShapeVerticesSize);
                var m_ShapeVertices = new BlendShapeVertex[m_ShapeVerticesSize]; //MeshBlendShapeVertex
                for (int i = 0; i < m_ShapeVerticesSize; i++)
                {
                    m_ShapeVertices[i] = new BlendShapeVertex(reader);
                }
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

    public class SubMesh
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

    public sealed class Mesh : NamedObject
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
        public TuanjieVirtualGeometryData? TuanjieVirtualGeometry { get; set; }
        public TuanjieVirtualGeometryDecodedMesh? DecodedVirtualGeometry { get; private set; }
        private bool m_DataProcessed;
        private bool m_CompressedColorsAdjusted;
        private uint[]? m_OriginalSubMeshIndexCounts;
        private SubMesh[]? m_OriginalSubMeshes;
        private object? m_ProcessLock = new object();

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

        private static TuanjieVirtualGeometryData? ReadTuanjieMeshExtraData(ObjectReader reader)
        {
            // Tuanjie inserts GIFacetMesh, GISDFMesh, and SharedClusterData between m_KeepIndices and m_IndexFormat.
            // 1) GIFacetMesh: MinMaxAABB (24B) + bool m_doubleSide (aligned) + vector<GIFacetInfo> (52B each aligned)
            reader.Position += 24;
            _ = reader.ReadBoolean();
            reader.AlignStream();
            int facetCount = reader.ReadInt32();
            reader.CheckArrayLength(facetCount);
            for (int i = 0; i < facetCount; i++)
            {
                reader.Position += 48; // Matrix3x4f
                _ = reader.ReadByte(); // orientation
                reader.AlignStream();
            }

            // 2) GISDFMesh: AABB (24B) + float sdfGenBias (4B) + bool is2Sided (aligned) + vector<GISDFMeshLOD>
            reader.Position += 28;
            _ = reader.ReadBoolean();
            reader.AlignStream();
            int lodCount = reader.ReadInt32();
            reader.CheckArrayLength(lodCount);
            for (int i = 0; i < lodCount; i++)
            {
                reader.Position += 44; // 3x uint brickMappingSize + 6x float scale/bias + 2x float SDFDecodeScale/Bias
                int brickIdsCount = reader.ReadInt32();
                reader.CheckArrayLength(brickIdsCount);
                reader.Position += (long)brickIdsCount * 4;
                int brickDataCount = reader.ReadInt32();
                reader.CheckArrayLength(brickDataCount);
                reader.Position += brickDataCount;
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
            reader.CheckArrayLength(hierarchyNodeCount);
            var hierarchyNodes = hierarchyNodeCount > 0 ? new TuanjieVgHierarchyNode[hierarchyNodeCount] : Array.Empty<TuanjieVgHierarchyNode>();
            for (int i = 0; i < hierarchyNodeCount; i++)
            {
                byte[] nodeBytes = reader.ReadBytes(TuanjieVirtualGeometryDecoder.HierarchyNodeByteSize);
                hierarchyNodes[i] = TuanjieVirtualGeometryDecoder.ParseHierarchyNode(nodeBytes);
            }

            int pageStreamingInfoCount = reader.ReadInt32();
            reader.CheckArrayLength(pageStreamingInfoCount);
            var pageInfos = pageStreamingInfoCount > 0 ? new TuanjieVgPageStreamingInfo[pageStreamingInfoCount] : Array.Empty<TuanjieVgPageStreamingInfo>();
            for (int i = 0; i < pageStreamingInfoCount; i++)
            {
                byte[] infoBytes = reader.ReadBytes(TuanjieVirtualGeometryDecoder.PageStreamingInfoByteSize);
                pageInfos[i] = TuanjieVirtualGeometryDecoder.ParsePageStreamingInfo(infoBytes);
            }

            int depIndicesCount = reader.ReadInt32();
            reader.CheckArrayLength(depIndicesCount);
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

        public Mesh(ObjectReader reader) : base(reader)
        {
            m_DeferredReaderEndian = reader.Endian;
            bool canDeferInline = LazyLoadMeshData
                && assetsFile?.reader?.BaseStream != null
                && assetsFile.reader.BaseStream.CanSeek
                && reader.BaseStream.CanSeek
                && assetsFile.reader.BaseStream.Length == reader.BaseStream.Length;

            if (version[0] < 3 || (version[0] == 3 && version[1] < 5)) //3.5 down
            {
                m_Use16BitIndices = reader.ReadInt32() > 0;
            }

            if (version[0] == 2 && version[1] <= 5) //2.5 and down
            {
                int m_IndexBuffer_size = reader.ReadInt32();

                if (m_Use16BitIndices)
                {
                    m_IndexBuffer = new uint[m_IndexBuffer_size / 2];
                    for (int i = 0; i < m_IndexBuffer_size / 2; i++)
                    {
                        m_IndexBuffer[i] = reader.ReadUInt16();
                    }
                    reader.AlignStream();
                }
                else
                {
                    m_IndexBuffer = reader.ReadUInt32Array(m_IndexBuffer_size / 4);
                }
            }

            int m_SubMeshesSize = reader.ReadInt32();
            reader.CheckArrayLength(m_SubMeshesSize);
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
                m_BindPose = reader.ReadMatrixArray();
                m_BoneNameHashes = reader.ReadUInt32Array();
                var m_RootBoneNameHash = reader.ReadUInt32();
            }

            if (version[0] > 2 || (version[0] == 2 && version[1] >= 6)) //2.6.0 and up
            {
                if (version[0] >= 2019) //2019 and up
                {
                    var m_BonesAABBSize = reader.ReadInt32();
                    reader.CheckArrayLength(m_BonesAABBSize);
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
                long remainingIdxObjectBytes = reader.byteSize - (reader.Position - reader.byteStart);
                if (canDeferInline
                    && m_IndexBuffer_size >= 16384
                    && m_IndexBuffer_size <= remainingIdxObjectBytes
                    && reader.Position >= 0
                    && reader.Position + m_IndexBuffer_size <= reader.BaseStream.Length)
                {
                    m_DeferredIndexBufferOffset = reader.Position;
                    m_DeferredIndexBufferByteSize = m_IndexBuffer_size;
                    reader.Position += m_IndexBuffer_size;
                    if (m_Use16BitIndices)
                    {
                        reader.AlignStream();
                    }
                    m_IndexBuffer = Array.Empty<uint>();
                }
                else if (m_Use16BitIndices)
                {
                    m_IndexBuffer = new uint[m_IndexBuffer_size / 2];
                    for (int i = 0; i < m_IndexBuffer_size / 2; i++)
                    {
                        m_IndexBuffer[i] = reader.ReadUInt16();
                    }
                    reader.AlignStream();
                }
                else
                {
                    m_IndexBuffer = reader.ReadUInt32Array(m_IndexBuffer_size / 4);
                }
            }

            if (version[0] < 3 || (version[0] == 3 && version[1] < 5)) //3.4.2 and earlier
            {
                m_VertexCount = reader.ReadInt32();
                reader.CheckArrayLength(m_VertexCount);
                m_Vertices = reader.ReadSingleArray(m_VertexCount * 3); //Vector3

                var skinSize = reader.ReadInt32();
                reader.CheckArrayLength(skinSize);
                m_Skin = new BoneWeights4[skinSize];
                for (int s = 0; s < m_Skin.Length; s++)
                {
                    m_Skin[s] = new BoneWeights4(reader);
                }

                m_BindPose = reader.ReadMatrixArray();

                m_UV0 = reader.ReadSingleArray(reader.ReadInt32() * 2); //Vector2

                m_UV1 = reader.ReadSingleArray(reader.ReadInt32() * 2); //Vector2

                if (version[0] == 2 && version[1] <= 5) //2.5 and down
                {
                    int m_TangentSpace_size = reader.ReadInt32();
                    m_Normals = new float[m_TangentSpace_size * 3];
                    m_Tangents = new float[m_TangentSpace_size * 4];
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
                    m_Tangents = reader.ReadSingleArray(reader.ReadInt32() * 4); //Vector4

                    m_Normals = reader.ReadSingleArray(reader.ReadInt32() * 3); //Vector3
                }
            }
            else
            {
                if (version[0] < 2018 || (version[0] == 2018 && version[1] < 2)) //2018.2 down
                {
                    var skinSize = reader.ReadInt32();
                    reader.CheckArrayLength(skinSize);
                    m_Skin = new BoneWeights4[skinSize];
                    for (int s = 0; s < m_Skin.Length; s++)
                    {
                        m_Skin[s] = new BoneWeights4(reader);
                    }
                }

                if (version[0] == 3 || (version[0] == 4 && version[1] <= 2)) //4.2 and down
                {
                    m_BindPose = reader.ReadMatrixArray();
                }

                m_VertexData = new VertexData(reader, canDeferInline);
            }

            if (version[0] > 2 || (version[0] == 2 && version[1] >= 6)) //2.6.0 and later
            {
                m_CompressedMesh = new CompressedMesh(reader);
            }

            reader.Position += 24; //AABB m_LocalAABB

            if (version[0] < 3 || (version[0] == 3 && version[1] <= 4)) //3.4.2 and earlier
            {
                int m_Colors_size = reader.ReadInt32();
                m_Colors = new float[m_Colors_size * 4];
                for (int v = 0; v < m_Colors_size * 4; v++)
                {
                    m_Colors[v] = (float)reader.ReadByte() / 0xFF;
                }

                int m_CollisionTriangles_size = reader.ReadInt32();
                reader.Position += m_CollisionTriangles_size * 4; //UInt32 indices
                int m_CollisionVertexCount = reader.ReadInt32();
            }

            if (reader.m_Version != SerializedFileFormatVersion.SharedTypeTrees)
                reader.ReadInt32(); // m_MeshUsageFlags

            if (version[0] > 2022 || (version[0] == 2022 && version[1] >= 1)) //2022.1 and up
            {
                int m_CookingOptions = reader.ReadInt32();
                if (reader.m_Version == SerializedFileFormatVersion.SharedTypeTrees)
                {
                    reader.ReadBoolean(); // m_PreBakeConvexCollisionMesh
                    reader.ReadBoolean(); // m_PreBakeTriangleCollisionMesh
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

            if (version[0] > 6000 || (version[0] == 6000 && version[1] >= 2)) //6000.2 and up (m_MeshLodInfo)
            {
                var m_LodSlope = reader.ReadSingle();
                var m_LodBias = reader.ReadSingle();
                reader.AlignStream();
                var m_NumLevels = reader.ReadInt32();
                reader.AlignStream();
                var m_LodSubMeshesSize = reader.ReadInt32();
                reader.CheckArrayLength(m_LodSubMeshesSize);
                for (int i = 0; i < m_LodSubMeshesSize; i++)
                {
                    var m_LevelsSize = reader.ReadInt32();
                    reader.CheckArrayLength(m_LevelsSize);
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

        public void EnsureProcessed()
        {
            if (System.Threading.Volatile.Read(ref m_DataProcessed))
            {
                return;
            }

            var processLock = m_ProcessLock ??= new object();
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
        /// Releases decoded CPU vertex/index/skin arrays while preserving the raw serialized vertex/index
        /// metadata so a subsequent <see cref="EnsureProcessed"/> call can re-decode identically.
        /// Returns <c>true</c> if processed buffers were released.
        /// </summary>
        public bool ReleaseProcessedData()
        {
            if (!System.Threading.Volatile.Read(ref m_DataProcessed))
            {
                return false;
            }

            var processLock = m_ProcessLock ??= new object();
            lock (processLock)
            {
                if (!m_DataProcessed || !CanReleaseProcessedData)
                {
                    return false;
                }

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
                return (int)m_VertexData.m_VertexCount;
            }
            if (m_CompressedMesh?.m_Vertices?.m_NumItems > 0)
            {
                return (int)m_CompressedMesh.m_Vertices.m_NumItems / 3;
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
                        int count = m_DeferredIndexBufferByteSize / 2;
                        var indices = new uint[count];
                        byte[] raw = System.Buffers.ArrayPool<byte>.Shared.Rent(65536);
                        try
                        {
                            int idx = 0;
                            int bytesRemaining = count * 2;
                            bool littleEndian = m_DeferredReaderEndian == EndianType.LittleEndian;
                            while (bytesRemaining > 0)
                            {
                                int toRead = Math.Min(bytesRemaining, 65536) & ~1;
                                clone.BaseStream.ReadExactly(raw.AsSpan(0, toRead));
                                int pairs = toRead / 2;
                                if (littleEndian)
                                {
                                    for (int p = 0; p < pairs; p++)
                                    {
                                        indices[idx++] = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(p * 2, 2));
                                    }
                                }
                                else
                                {
                                    for (int p = 0; p < pairs; p++)
                                    {
                                        indices[idx++] = BinaryPrimitives.ReadUInt16BigEndian(raw.AsSpan(p * 2, 2));
                                    }
                                }
                                bytesRemaining -= toRead;
                            }
                        }
                        finally
                        {
                            System.Buffers.ArrayPool<byte>.Shared.Return(raw);
                        }
                        m_IndexBuffer = indices;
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

            m_VertexCount = (int)m_VertexData.m_VertexCount;
            bool hasBlendWeights = false;
            bool hasBlendIndices = false;
            int blendIndicesDim = 0;

            for (var chn = 0; chn < m_VertexData.m_Channels.Length; chn++)
            {
                var m_Channel = m_VertexData.m_Channels[chn];
                if (m_Channel.dimension > 0)
                {
                    var m_Stream = m_VertexData.m_Streams[m_Channel.stream];
                    var channelMask = new BitArray(new[] { (int)m_Stream.channelMask });
                    if (channelMask.Get(chn))
                    {
                        if (version[0] < 2018 && chn == 2 && m_Channel.format == 2) //kShaderChannelColor && kChannelFormatColor
                        {
                            m_Channel.dimension = 4;
                        }

                        var vertexFormat = MeshHelper.ToVertexFormat(m_Channel.format, version);
                        int baseOffset = (int)m_Stream.offset + m_Channel.offset;
                        int streamStride = (int)m_Stream.stride;
                        bool isBigEndian = reader.Endian == EndianType.BigEndian;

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
                                        for (int i = 0; i < m_VertexCount; i++)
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
                                        for (int i = 0; i < m_VertexCount; i++)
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

            if (hasBlendIndices && !hasBlendWeights && m_Skin != null)
            {
                if (blendIndicesDim == 2 && m_VariableBoneCountWeights != null && m_VariableBoneCountWeights.Length > 0)
                {
                    for (int i = 0; i < m_VertexCount && i < m_Skin.Length; i++)
                    {
                        uint start = (uint)m_Skin[i].boneIndex[0];
                        int count = m_Skin[i].boneIndex[1];
                        if (count <= 0)
                        {
                            continue;
                        }
                        int slotCount = Math.Max(4, count);
                        var newIndices = new int[slotCount];
                        var newWeights = new float[slotCount];
                        if ((ulong)(start + (uint)count) * 2UL <= (ulong)m_VariableBoneCountWeights.Length)
                        {
                            for (int k = 0; k < count; k++)
                            {
                                uint pairOffset = (start + (uint)k) * 2u;
                                newIndices[k] = (int)m_VariableBoneCountWeights[pairOffset];
                                newWeights[k] = BitConverter.UInt32BitsToSingle(m_VariableBoneCountWeights[pairOffset + 1u]);
                            }
                        }
                        else if ((ulong)(start + (uint)count) <= (ulong)m_VariableBoneCountWeights.Length)
                        {
                            for (int k = 0; k < count; k++)
                            {
                                uint packed = m_VariableBoneCountWeights[start + (uint)k];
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

        private void DecompressCompressedMesh()
        {
            if (m_CompressedMesh == null)
            {
                return;
            }

            //Vertex
            if (m_CompressedMesh.m_Vertices.m_NumItems > 0)
            {
                m_VertexCount = (int)m_CompressedMesh.m_Vertices.m_NumItems / 3;
                m_Vertices = m_CompressedMesh.m_Vertices.UnpackFloats(3, 3 * 4);
            }
            //UV
            if (m_CompressedMesh.m_UV.m_NumItems > 0)
            {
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
                            uvSrcOffset += uvDim * m_VertexCount;
                        }
                    }
                }
                else
                {
                    m_UV0 = m_CompressedMesh.m_UV.UnpackFloats(2, 2 * 4, 0, m_VertexCount);
                    if (m_CompressedMesh.m_UV.m_NumItems >= m_VertexCount * 4)
                    {
                        m_UV1 = m_CompressedMesh.m_UV.UnpackFloats(2, 2 * 4, m_VertexCount * 2, m_VertexCount);
                    }
                }
            }
            //BindPose
            if (version[0] < 5)
            {
                if (m_CompressedMesh.m_BindPoses?.m_NumItems > 0)
                {
                    m_BindPose = new Matrix4x4[m_CompressedMesh.m_BindPoses.m_NumItems / 16];
                    var m_BindPoses_Unpacked = m_CompressedMesh.m_BindPoses.UnpackFloats(16, 4 * 16);
                    var buffer = new float[16];
                    for (int i = 0; i < m_BindPose.Length; i++)
                    {
                        Array.Copy(m_BindPoses_Unpacked, i * 16, buffer, 0, 16);
                        m_BindPose[i] = new Matrix4x4(buffer);
                    }
                }
            }
            //Normal
            if (m_CompressedMesh.m_Normals.m_NumItems > 0)
            {
                var normalData = m_CompressedMesh.m_Normals.UnpackFloats(2, 4 * 2);
                var signs = m_CompressedMesh.m_NormalSigns.UnpackInts();
                m_Normals = new float[m_CompressedMesh.m_Normals.m_NumItems / 2 * 3];
                for (int i = 0; i < m_CompressedMesh.m_Normals.m_NumItems / 2; ++i)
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
                var tangentData = m_CompressedMesh.m_Tangents.UnpackFloats(2, 4 * 2);
                var signs = m_CompressedMesh.m_TangentSigns.UnpackInts();
                m_Tangents = new float[m_CompressedMesh.m_Tangents.m_NumItems / 2 * 4];
                for (int i = 0; i < m_CompressedMesh.m_Tangents.m_NumItems / 2; ++i)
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
                    m_Colors = m_CompressedMesh.m_FloatColors.UnpackFloats(1, 4);
                }
            }
            //Skin
            if (m_CompressedMesh.m_Weights.m_NumItems > 0)
            {
                var weights = m_CompressedMesh.m_Weights.UnpackInts();
                var boneIndices = m_CompressedMesh.m_BoneIndices.UnpackInts();

                InitMSkin();

                int bonePos = 0;
                int boneIndexPos = 0;
                int j = 0;
                int sum = 0;

                for (int i = 0; i < m_CompressedMesh.m_Weights.m_NumItems; i++)
                {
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
                m_IndexBuffer = Array.ConvertAll(m_CompressedMesh.m_Triangles.UnpackInts(), x => (uint)x);
            }
            //Color
            if (m_CompressedMesh.m_Colors?.m_NumItems > 0)
            {
                if (!m_CompressedColorsAdjusted)
                {
                    m_CompressedMesh.m_Colors.m_NumItems *= 4;
                    m_CompressedMesh.m_Colors.m_BitSize /= 4;
                    m_CompressedColorsAdjusted = true;
                }
                var tempColors = m_CompressedMesh.m_Colors.UnpackInts();
                m_Colors = new float[m_CompressedMesh.m_Colors.m_NumItems];
                for (int v = 0; v < m_CompressedMesh.m_Colors.m_NumItems; v++)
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

            foreach (var m_SubMesh in m_SubMeshes)
            {
                var firstIndex = m_SubMesh.firstByte / 2;
                if (!m_Use16BitIndices)
                {
                    firstIndex /= 2;
                }
                var indexCount = m_SubMesh.indexCount;
                var topology = m_SubMesh.topology;
                if (topology == GfxPrimitiveType.Triangles)
                {
                    for (int i = 0; i < indexCount; i += 3)
                    {
                        m_Indices.Add(m_IndexBuffer[firstIndex + i]);
                        m_Indices.Add(m_IndexBuffer[firstIndex + i + 1]);
                        m_Indices.Add(m_IndexBuffer[firstIndex + i + 2]);
                    }
                }
                else if (version[0] < 4 || topology == GfxPrimitiveType.TriangleStrip)
                {
                    // de-stripify :
                    uint triIndex = 0;
                    // 'i + 2 < indexCount' instead of 'i < indexCount - 2': indexCount is uint and
                    // would underflow to 0xFFFFFFFE for strips with fewer than 2 indices.
                    for (int i = 0; i + 2 < indexCount; i++)
                    {
                        var a = m_IndexBuffer[firstIndex + i];
                        var b = m_IndexBuffer[firstIndex + i + 1];
                        var c = m_IndexBuffer[firstIndex + i + 2];

                        // skip degenerates
                        if (a == b || a == c || b == c)
                            continue;

                        // do the winding flip-flop of strips :
                        if ((i & 1) == 1)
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
                        triIndex += 3;
                    }
                    //fix indexCount
                    m_SubMesh.indexCount = triIndex;
                }
                else if (topology == GfxPrimitiveType.Quads)
                {
                    for (int q = 0; q < indexCount; q += 4)
                    {
                        m_Indices.Add(m_IndexBuffer[firstIndex + q]);
                        m_Indices.Add(m_IndexBuffer[firstIndex + q + 1]);
                        m_Indices.Add(m_IndexBuffer[firstIndex + q + 2]);
                        m_Indices.Add(m_IndexBuffer[firstIndex + q]);
                        m_Indices.Add(m_IndexBuffer[firstIndex + q + 2]);
                        m_Indices.Add(m_IndexBuffer[firstIndex + q + 3]);
                    }
                    //fix indexCount
                    m_SubMesh.indexCount = indexCount / 2 * 3;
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
            var result = new float[checked(vertexCount * dimension)];
            ReadOnlySpan<byte> src = data;
            int outIdx = 0;

            for (int v = 0; v < vertexCount; v++)
            {
                int vOff = baseOffset + streamStride * v;
                for (int d = 0; d < dimension; d++)
                {
                    int off = vOff + componentByteSize * d;
                    result[outIdx++] = format switch
                    {
                        VertexFormat.Float => bigEndian
                            ? BinaryPrimitives.ReadSingleBigEndian(src.Slice(off, 4))
                            : BinaryPrimitives.ReadSingleLittleEndian(src.Slice(off, 4)),
                        VertexFormat.Float16 => (float)(bigEndian
                            ? BinaryPrimitives.ReadHalfBigEndian(src.Slice(off, 2))
                            : BinaryPrimitives.ReadHalfLittleEndian(src.Slice(off, 2))),
                        VertexFormat.UNorm8 => src[off] / 255f,
                        VertexFormat.SNorm8 => Math.Max((sbyte)src[off] / 127f, -1f),
                        VertexFormat.UNorm16 => (bigEndian
                            ? BinaryPrimitives.ReadUInt16BigEndian(src.Slice(off, 2))
                            : BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(off, 2))) / 65535f,
                        VertexFormat.SNorm16 => Math.Max((bigEndian
                            ? BinaryPrimitives.ReadInt16BigEndian(src.Slice(off, 2))
                            : BinaryPrimitives.ReadInt16LittleEndian(src.Slice(off, 2))) / 32767f, -1f),
                        _ => 0f
                    };
                }
            }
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
            var result = new int[checked(vertexCount * dimension)];
            ReadOnlySpan<byte> src = data;
            int outIdx = 0;

            for (int v = 0; v < vertexCount; v++)
            {
                int vOff = baseOffset + streamStride * v;
                for (int d = 0; d < dimension; d++)
                {
                    int off = vOff + componentByteSize * d;
                    result[outIdx++] = format switch
                    {
                        VertexFormat.UInt8 => src[off],
                        VertexFormat.SInt8 => (sbyte)src[off],
                        VertexFormat.UInt16 => bigEndian
                            ? BinaryPrimitives.ReadUInt16BigEndian(src.Slice(off, 2))
                            : BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(off, 2)),
                        VertexFormat.SInt16 => bigEndian
                            ? BinaryPrimitives.ReadInt16BigEndian(src.Slice(off, 2))
                            : BinaryPrimitives.ReadInt16LittleEndian(src.Slice(off, 2)),
                        VertexFormat.UInt32 => (int)(bigEndian
                            ? BinaryPrimitives.ReadUInt32BigEndian(src.Slice(off, 4))
                            : BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(off, 4))),
                        VertexFormat.SInt32 => bigEndian
                            ? BinaryPrimitives.ReadInt32BigEndian(src.Slice(off, 4))
                            : BinaryPrimitives.ReadInt32LittleEndian(src.Slice(off, 4)),
                        _ => 0
                    };
                }
            }
            return result;
        }

        public static float[] BytesToFloatArray(byte[] inputBytes, VertexFormat format)
        {
            var size = GetFormatSize(format);
            var len = inputBytes.Length / size;
            var result = new float[len];
            for (int i = 0; i < len; i++)
            {
                switch (format)
                {
                    case VertexFormat.Float:
                        result[i] = BitConverter.ToSingle(inputBytes, i * 4);
                        break;
                    case VertexFormat.Float16:
                        result[i] = (float)BitConverter.ToHalf(inputBytes, i * 2);
                        break;
                    case VertexFormat.UNorm8:
                        result[i] = inputBytes[i] / 255f;
                        break;
                    case VertexFormat.SNorm8:
                        result[i] = Math.Max((sbyte)inputBytes[i] / 127f, -1f);
                        break;
                    case VertexFormat.UNorm16:
                        result[i] = BitConverter.ToUInt16(inputBytes, i * 2) / 65535f;
                        break;
                    case VertexFormat.SNorm16:
                        result[i] = Math.Max(BitConverter.ToInt16(inputBytes, i * 2) / 32767f, -1f);
                        break;
                }
            }
            return result;
        }

        public static int[] BytesToIntArray(byte[] inputBytes, VertexFormat format)
        {
            var size = GetFormatSize(format);
            var len = inputBytes.Length / size;
            var result = new int[len];
            for (int i = 0; i < len; i++)
            {
                switch (format)
                {
                    case VertexFormat.UInt8:
                        result[i] = inputBytes[i];
                        break;
                    case VertexFormat.SInt8:
                        result[i] = (sbyte)inputBytes[i];
                        break;
                    case VertexFormat.UInt16:
                        result[i] = BitConverter.ToUInt16(inputBytes, i * 2);
                        break;
                    case VertexFormat.SInt16:
                        result[i] = BitConverter.ToInt16(inputBytes, i * 2);
                        break;
                    case VertexFormat.UInt32:
                        result[i] = (int)BitConverter.ToUInt32(inputBytes, i * 4);
                        break;
                    case VertexFormat.SInt32:
                        result[i] = BitConverter.ToInt32(inputBytes, i * 4);
                        break;
                }
            }
            return result;
        }
    }
}
