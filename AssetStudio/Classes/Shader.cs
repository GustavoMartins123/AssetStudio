using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AssetStudio
{
    public sealed class Hash128
    {
        public byte[] bytes;

        public Hash128(BinaryReader reader)
        {
            bytes = reader.ReadBytes(16);
        }
    }

    public sealed class StructParameter
    {
        public int m_NameIndex;
        public int m_Index;
        public int m_ArraySize;
        public int m_StructSize;
        public int m_IndexInCB;
        public MatrixParameter[] m_MatrixParams = Array.Empty<MatrixParameter>();
        public VectorParameter[] m_VectorParams = Array.Empty<VectorParameter>();

        internal StructParameter() { }

        public StructParameter(BinaryReader reader)
        {
            m_NameIndex = reader.ReadInt32();
            m_Index = reader.ReadInt32();
            m_ArraySize = reader.ReadInt32();
            m_StructSize = reader.ReadInt32();
            if (reader is ObjectReader { IsTuanjie: true })
            {
                m_IndexInCB = reader.ReadInt32();
            }

            int numVectorParams = reader.ReadInt32();
            reader.CheckArrayLength(numVectorParams);
            m_VectorParams = new VectorParameter[numVectorParams];
            for (int i = 0; i < numVectorParams; i++)
            {
                m_VectorParams[i] = new VectorParameter(reader);
            }

            int numMatrixParams = reader.ReadInt32();
            reader.CheckArrayLength(numMatrixParams);
            m_MatrixParams = new MatrixParameter[numMatrixParams];
            for (int i = 0; i < numMatrixParams; i++)
            {
                m_MatrixParams[i] = new MatrixParameter(reader);
            }
        }
    }

    public readonly record struct ShaderResourceBinding(uint EncodedData, uint Slot, uint ExtraData)
    {
        internal static ShaderResourceBinding Read(BinaryReader reader) =>
            reader switch
            {
                ObjectReader { m_Version: SerializedFileFormatVersion.SharedTypeTrees } => new(reader.ReadUInt32(), reader.ReadUInt32(), reader.ReadUInt32()),
                ObjectReader { m_Version: (SerializedFileFormatVersion)26 } => new(reader.ReadUInt32(), reader.ReadUInt32(), 0),
                _ => new(0, reader.ReadUInt32(), 0)
            };
    }

    public sealed class SamplerParameter
    {
        public uint sampler;
        public int bindPoint;
        public ShaderResourceBinding m_Binding;

        internal SamplerParameter() { }

        public SamplerParameter(BinaryReader reader)
        {
            sampler = reader.ReadUInt32();
            m_Binding = ShaderResourceBinding.Read(reader);
            bindPoint = unchecked((int)m_Binding.Slot);
        }
    }
    public enum TextureDimension
    {
        Unknown = -1,
        None = 0,
        Any = 1,
        Tex2D = 2,
        Tex3D = 3,
        Cube = 4,
        Tex2DArray = 5,
        CubeArray = 6
    };

    public sealed class SerializedTextureProperty
    {
        public string m_DefaultName = string.Empty;
        public TextureDimension m_TexDim;

        internal SerializedTextureProperty() { }

        public SerializedTextureProperty(BinaryReader reader)
        {
            m_DefaultName = reader.ReadAlignedStringInterned(SessionStringCategory.AssetName);
            m_TexDim = (TextureDimension)reader.ReadInt32();
        }
    }

    public enum SerializedPropertyType
    {
        Color = 0,
        Vector = 1,
        Float = 2,
        Range = 3,
        Texture = 4,
        Int = 5
    };

    public sealed class SerializedProperty
    {
        public string m_Name = string.Empty;
        public string m_Description = string.Empty;
        public string[] m_Attributes = Array.Empty<string>();
        public SerializedPropertyType m_Type;
        public uint m_Flags;
        public float[] m_DefValue = new float[4];
        public SerializedTextureProperty m_DefTexture = new SerializedTextureProperty();

        internal SerializedProperty() { }

        public SerializedProperty(BinaryReader reader)
        {
            m_Name = reader.ReadAlignedStringInterned(SessionStringCategory.PropertyName);
            m_Description = reader.ReadAlignedStringInterned(SessionStringCategory.PropertyName);
            m_Attributes = reader.ReadInternedStringArray(SessionStringCategory.Keyword);
            m_Type = (SerializedPropertyType)reader.ReadInt32();
            m_Flags = reader.ReadUInt32();
            m_DefValue = reader.ReadSingleArray(4);
            m_DefTexture = new SerializedTextureProperty(reader);
        }
    }

    public sealed class SerializedProperties
    {
        public SerializedProperty[] m_Props = Array.Empty<SerializedProperty>();

        internal SerializedProperties() { }

        public SerializedProperties(BinaryReader reader)
        {
            int numProps = reader.ReadInt32();
            reader.CheckArrayLength(numProps);
            m_Props = new SerializedProperty[numProps];
            for (int i = 0; i < numProps; i++)
            {
                m_Props[i] = new SerializedProperty(reader);
            }
        }
    }

    public sealed class SerializedShaderFloatValue
    {
        public float val;
        public string name = string.Empty;

        internal SerializedShaderFloatValue() { }

        public SerializedShaderFloatValue(BinaryReader reader)
        {
            val = reader.ReadSingle();
            name = reader.ReadAlignedStringInterned(SessionStringCategory.PropertyName);
        }
    }

    public sealed class SerializedShaderRTBlendState
    {
        public SerializedShaderFloatValue srcBlend = new();
        public SerializedShaderFloatValue destBlend = new();
        public SerializedShaderFloatValue srcBlendAlpha = new();
        public SerializedShaderFloatValue destBlendAlpha = new();
        public SerializedShaderFloatValue blendOp = new();
        public SerializedShaderFloatValue blendOpAlpha = new();
        public SerializedShaderFloatValue colMask = new();

        internal SerializedShaderRTBlendState() { }

        public SerializedShaderRTBlendState(BinaryReader reader)
        {
            srcBlend = new SerializedShaderFloatValue(reader);
            destBlend = new SerializedShaderFloatValue(reader);
            srcBlendAlpha = new SerializedShaderFloatValue(reader);
            destBlendAlpha = new SerializedShaderFloatValue(reader);
            blendOp = new SerializedShaderFloatValue(reader);
            blendOpAlpha = new SerializedShaderFloatValue(reader);
            colMask = new SerializedShaderFloatValue(reader);
        }
    }

    public sealed class SerializedStencilOp
    {
        public SerializedShaderFloatValue pass = new();
        public SerializedShaderFloatValue fail = new();
        public SerializedShaderFloatValue zFail = new();
        public SerializedShaderFloatValue comp = new();

        internal SerializedStencilOp() { }

        public SerializedStencilOp(BinaryReader reader)
        {
            pass = new SerializedShaderFloatValue(reader);
            fail = new SerializedShaderFloatValue(reader);
            zFail = new SerializedShaderFloatValue(reader);
            comp = new SerializedShaderFloatValue(reader);
        }
    }

    public sealed class SerializedShaderVectorValue
    {
        public SerializedShaderFloatValue x = new();
        public SerializedShaderFloatValue y = new();
        public SerializedShaderFloatValue z = new();
        public SerializedShaderFloatValue w = new();
        public string name = string.Empty;

        internal SerializedShaderVectorValue() { }

        public SerializedShaderVectorValue(BinaryReader reader)
        {
            x = new SerializedShaderFloatValue(reader);
            y = new SerializedShaderFloatValue(reader);
            z = new SerializedShaderFloatValue(reader);
            w = new SerializedShaderFloatValue(reader);
            name = reader.ReadAlignedStringInterned(SessionStringCategory.PropertyName);
        }
    }

    public enum FogMode
    {
        Unknown = -1,
        Disabled = 0,
        Linear = 1,
        Exp = 2,
        Exp2 = 3
    };

    public sealed class SerializedShaderState
    {
        public string m_Name = string.Empty;
        public SerializedShaderRTBlendState[] rtBlend = new SerializedShaderRTBlendState[8];
        public bool rtSeparateBlend;
        public SerializedShaderFloatValue? zClip;
        public SerializedShaderFloatValue zTest = new();
        public SerializedShaderFloatValue zWrite = new();
        public SerializedShaderFloatValue culling = new();
        public SerializedShaderFloatValue? conservative;
        public SerializedShaderFloatValue offsetFactor = new();
        public SerializedShaderFloatValue offsetUnits = new();
        public SerializedShaderFloatValue alphaToMask = new();
        public SerializedStencilOp stencilOp = new();
        public SerializedStencilOp stencilOpFront = new();
        public SerializedStencilOp stencilOpBack = new();
        public SerializedShaderFloatValue stencilReadMask = new();
        public SerializedShaderFloatValue stencilWriteMask = new();
        public SerializedShaderFloatValue stencilRef = new();
        public SerializedShaderFloatValue fogStart = new();
        public SerializedShaderFloatValue fogEnd = new();
        public SerializedShaderFloatValue fogDensity = new();
        public SerializedShaderVectorValue fogColor = new();
        public FogMode fogMode;
        public int gpuProgramID;
        public SerializedTagMap m_Tags = new();
        public int m_LOD;
        public bool lighting;

        internal SerializedShaderState()
        {
            for (int i = 0; i < 8; i++)
            {
                rtBlend[i] = new SerializedShaderRTBlendState();
            }
        }

        public SerializedShaderState(ObjectReader reader)
        {
            var version = reader.version;

            m_Name = reader.ReadAlignedStringInterned(SessionStringCategory.ShaderName);
            rtBlend = new SerializedShaderRTBlendState[8];
            for (int i = 0; i < 8; i++)
            {
                rtBlend[i] = new SerializedShaderRTBlendState(reader);
            }
            rtSeparateBlend = reader.ReadBoolean();
            reader.AlignStream();
            if (version[0] > 2017 || (version[0] == 2017 && version[1] >= 2)) //2017.2 and up
            {
                zClip = new SerializedShaderFloatValue(reader);
            }
            zTest = new SerializedShaderFloatValue(reader);
            zWrite = new SerializedShaderFloatValue(reader);
            culling = new SerializedShaderFloatValue(reader);
            if (version[0] >= 2020) //2020.1 and up
            {
                conservative = new SerializedShaderFloatValue(reader);
            }
            offsetFactor = new SerializedShaderFloatValue(reader);
            offsetUnits = new SerializedShaderFloatValue(reader);
            alphaToMask = new SerializedShaderFloatValue(reader);
            stencilOp = new SerializedStencilOp(reader);
            stencilOpFront = new SerializedStencilOp(reader);
            stencilOpBack = new SerializedStencilOp(reader);
            stencilReadMask = new SerializedShaderFloatValue(reader);
            stencilWriteMask = new SerializedShaderFloatValue(reader);
            stencilRef = new SerializedShaderFloatValue(reader);
            fogStart = new SerializedShaderFloatValue(reader);
            fogEnd = new SerializedShaderFloatValue(reader);
            fogDensity = new SerializedShaderFloatValue(reader);
            fogColor = new SerializedShaderVectorValue(reader);
            fogMode = (FogMode)reader.ReadInt32();
            gpuProgramID = reader.ReadInt32();
            m_Tags = new SerializedTagMap(reader);
            m_LOD = reader.ReadInt32();
            lighting = reader.ReadBoolean();
            reader.AlignStream();
        }
    }

    public sealed class ShaderBindChannel
    {
        public sbyte source;
        public sbyte target;

        internal ShaderBindChannel() { }

        public ShaderBindChannel(BinaryReader reader)
        {
            source = reader.ReadSByte();
            target = reader.ReadSByte();
        }
    }

    public sealed class ParserBindChannels
    {
        public ShaderBindChannel[] m_Channels = Array.Empty<ShaderBindChannel>();
        public uint m_SourceMap;

        internal ParserBindChannels() { }

        public ParserBindChannels(BinaryReader reader)
        {
            int numChannels = reader.ReadInt32();
            reader.CheckArrayLength(numChannels);
            m_Channels = new ShaderBindChannel[numChannels];
            for (int i = 0; i < numChannels; i++)
            {
                m_Channels[i] = new ShaderBindChannel(reader);
            }
            reader.AlignStream();

            m_SourceMap = reader.ReadUInt32();
        }
    }

    public sealed class VectorParameter
    {
        public int m_NameIndex;
        public int m_Index;
        public int m_ArraySize;
        public int m_IndexInCB;
        public sbyte m_Type;
        public sbyte m_Dim;

        internal VectorParameter() { }

        public VectorParameter(BinaryReader reader)
        {
            m_NameIndex = reader.ReadInt32();
            m_Index = reader.ReadInt32();
            m_ArraySize = reader.ReadInt32();
            if (reader is ObjectReader { IsTuanjie: true })
            {
                m_IndexInCB = reader.ReadInt32();
            }
            m_Type = reader.ReadSByte();
            m_Dim = reader.ReadSByte();
            reader.AlignStream();
        }
    }

    public sealed class MatrixParameter
    {
        public int m_NameIndex;
        public int m_Index;
        public int m_ArraySize;
        public int m_IndexInCB;
        public sbyte m_Type;
        public sbyte m_RowCount;

        internal MatrixParameter() { }

        public MatrixParameter(BinaryReader reader)
        {
            m_NameIndex = reader.ReadInt32();
            m_Index = reader.ReadInt32();
            m_ArraySize = reader.ReadInt32();
            if (reader is ObjectReader { IsTuanjie: true })
            {
                m_IndexInCB = reader.ReadInt32();
            }
            m_Type = reader.ReadSByte();
            m_RowCount = reader.ReadSByte();
            reader.AlignStream();
        }
    }

    public sealed class TextureParameter
    {
        public int m_NameIndex;
        public int m_Index;
        public int m_SamplerIndex;
        public ShaderResourceBinding m_Binding, m_SamplerBinding;
        public bool m_MultiSampled;
        public sbyte m_Dim;

        internal TextureParameter() { }

        public TextureParameter(ObjectReader reader)
        {
            var version = reader.version;

            m_NameIndex = reader.ReadInt32();
            m_Binding = ShaderResourceBinding.Read(reader);
            m_SamplerBinding = ShaderResourceBinding.Read(reader);
            m_Index = unchecked((int)m_Binding.Slot);
            m_SamplerIndex = unchecked((int)m_SamplerBinding.Slot);
            if (version[0] > 2017 || (version[0] == 2017 && version[1] >= 3)) //2017.3 and up
            {
                m_MultiSampled = reader.ReadBoolean();
            }
            m_Dim = reader.ReadSByte();
            reader.AlignStream();
        }
    }

    public sealed class BufferBinding
    {
        public int m_NameIndex;
        public int m_Index;
        public int m_ArraySize;
        public int m_ResourceType;
        public ShaderResourceBinding m_Binding;

        internal BufferBinding() { }

        public BufferBinding(ObjectReader reader)
        {
            var version = reader.version;

            m_NameIndex = reader.ReadInt32();
            m_Binding = ShaderResourceBinding.Read(reader);
            m_Index = unchecked((int)m_Binding.Slot);
            if (version[0] >= 2020) //2020.1 and up
            {
                m_ArraySize = reader.ReadInt32();
            }
            if (reader.m_Version == (SerializedFileFormatVersion)26)
            {
                m_ResourceType = reader.ReadInt32();
            }
        }
    }

    public sealed class ConstantBuffer
    {
        public int m_NameIndex;
        public MatrixParameter[] m_MatrixParams = Array.Empty<MatrixParameter>();
        public VectorParameter[] m_VectorParams = Array.Empty<VectorParameter>();
        public StructParameter[] m_StructParams = Array.Empty<StructParameter>();
        public int m_Size;
        public int m_TotalParameterCount;
        public bool m_IsPartialCB;

        internal ConstantBuffer() { }

        public ConstantBuffer(ObjectReader reader)
        {
            var version = reader.version;

            m_NameIndex = reader.ReadInt32();

            int numMatrixParams = reader.ReadInt32();
            reader.CheckArrayLength(numMatrixParams);
            m_MatrixParams = new MatrixParameter[numMatrixParams];
            for (int i = 0; i < numMatrixParams; i++)
            {
                m_MatrixParams[i] = new MatrixParameter(reader);
            }

            int numVectorParams = reader.ReadInt32();
            reader.CheckArrayLength(numVectorParams);
            m_VectorParams = new VectorParameter[numVectorParams];
            for (int i = 0; i < numVectorParams; i++)
            {
                m_VectorParams[i] = new VectorParameter(reader);
            }
            if (version[0] > 2017 || (version[0] == 2017 && version[1] >= 3)) //2017.3 and up
            {
                int numStructParams = reader.ReadInt32();
                reader.CheckArrayLength(numStructParams);
                m_StructParams = new StructParameter[numStructParams];
                for (int i = 0; i < numStructParams; i++)
                {
                    m_StructParams[i] = new StructParameter(reader);
                }
            }
            m_Size = reader.ReadInt32();
            if (reader.IsTuanjie)
            {
                m_TotalParameterCount = reader.ReadInt32();
            }

            if ((version[0] == 2020 && version[1] > 3) ||
               (version[0] == 2020 && version[1] == 3 && version[2] >= 2) || //2020.3.2f1 and up
               (version[0] > 2021) ||
               (version[0] == 2021 && version[1] > 1) ||
               (version[0] == 2021 && version[1] == 1 && version[2] >= 4)) //2021.1.4f1 and up
            {
                m_IsPartialCB = reader.ReadBoolean();
                reader.AlignStream();
            }
        }
    }

    public sealed class UAVParameter
    {
        public int m_NameIndex;
        public int m_Index;
        public int m_OriginalIndex;
        public ShaderResourceBinding m_Binding, m_OriginalBinding;

        internal UAVParameter() { }

        public UAVParameter(BinaryReader reader)
        {
            m_NameIndex = reader.ReadInt32();
            m_Binding = ShaderResourceBinding.Read(reader);
            m_OriginalBinding = ShaderResourceBinding.Read(reader);
            m_Index = unchecked((int)m_Binding.Slot);
            m_OriginalIndex = unchecked((int)m_OriginalBinding.Slot);
        }
    }

    public enum ShaderGpuProgramType
    {
        Unknown = 0,
        GLLegacy = 1,
        GLES31AEP = 2,
        GLES31 = 3,
        GLES3 = 4,
        GLES = 5,
        GLCore32 = 6,
        GLCore41 = 7,
        GLCore43 = 8,
        DX9VertexSM20 = 9,
        DX9VertexSM30 = 10,
        DX9PixelSM20 = 11,
        DX9PixelSM30 = 12,
        DX10Level9Vertex = 13,
        DX10Level9Pixel = 14,
        DX11VertexSM40 = 15,
        DX11VertexSM50 = 16,
        DX11PixelSM40 = 17,
        DX11PixelSM50 = 18,
        DX11GeometrySM40 = 19,
        DX11GeometrySM50 = 20,
        DX11HullSM50 = 21,
        DX11DomainSM50 = 22,
        MetalVS = 23,
        MetalFS = 24,
        SPIRV = 25,
        ConsoleVS = 26,
        ConsoleFS = 27,
        ConsoleHS = 28,
        ConsoleDS = 29,
        ConsoleGS = 30,
        RayTracing = 31,
        PS5NGGC = 32,
        WebGPU = 33,
        DX12VertexSM40 = 34,
        DX12VertexSM50 = 35,
        DX12VertexSM60 = 36,
        DX12PixelSM40 = 37,
        DX12PixelSM50 = 38,
        DX12PixelSM60 = 39,
        DX12GeometrySM40 = 40,
        DX12GeometrySM50 = 41,
        DX12GeometrySM60 = 42,
        DX12HullSM50 = 43,
        DX12HullSM60 = 44,
        DX12DomainSM50 = 45,
        DX12DomainSM60 = 46
    };

    public sealed class SerializedProgramParameters
    {
        public (int NameIndex, ShaderResourceBinding Binding)[] m_SpecializationConstantParams = [];
        public VectorParameter[] m_VectorParams = Array.Empty<VectorParameter>();
        public MatrixParameter[] m_MatrixParams = Array.Empty<MatrixParameter>();
        public TextureParameter[] m_TextureParams = Array.Empty<TextureParameter>();
        public BufferBinding[] m_BufferParams = Array.Empty<BufferBinding>();
        public ConstantBuffer[] m_ConstantBuffers = Array.Empty<ConstantBuffer>();
        public BufferBinding[] m_ConstantBufferBindings = Array.Empty<BufferBinding>();
        public UAVParameter[] m_UAVParams = Array.Empty<UAVParameter>();
        public SamplerParameter[] m_Samplers = Array.Empty<SamplerParameter>();

        internal SerializedProgramParameters() { }

        public SerializedProgramParameters(ObjectReader reader)
        {
            if (reader.m_Version is (SerializedFileFormatVersion)26 or SerializedFileFormatVersion.SharedTypeTrees)
            {
                int count = reader.ReadInt32();
                reader.CheckArrayLength(count);
                m_SpecializationConstantParams = new (int, ShaderResourceBinding)[count];
                for (int i = 0; i < count; i++)
                    m_SpecializationConstantParams[i] = (reader.ReadInt32(), ShaderResourceBinding.Read(reader));
                m_VectorParams = [];
                m_MatrixParams = [];
            }
            else
            {
                int numVectorParams = reader.ReadInt32();
                reader.CheckArrayLength(numVectorParams);
                m_VectorParams = new VectorParameter[numVectorParams];
                for (int i = 0; i < numVectorParams; i++)
                    m_VectorParams[i] = new VectorParameter(reader);
                int numMatrixParams = reader.ReadInt32();
                reader.CheckArrayLength(numMatrixParams);
                m_MatrixParams = new MatrixParameter[numMatrixParams];
                for (int i = 0; i < numMatrixParams; i++)
                    m_MatrixParams[i] = new MatrixParameter(reader);
            }

            int numTextureParams = reader.ReadInt32();
            reader.CheckArrayLength(numTextureParams);
            m_TextureParams = new TextureParameter[numTextureParams];
            for (int i = 0; i < numTextureParams; i++)
            {
                m_TextureParams[i] = new TextureParameter(reader);
            }

            int numBufferParams = reader.ReadInt32();
            reader.CheckArrayLength(numBufferParams);
            m_BufferParams = new BufferBinding[numBufferParams];
            for (int i = 0; i < numBufferParams; i++)
            {
                m_BufferParams[i] = new BufferBinding(reader);
            }

            int numConstantBuffers = reader.ReadInt32();
            reader.CheckArrayLength(numConstantBuffers);
            m_ConstantBuffers = new ConstantBuffer[numConstantBuffers];
            for (int i = 0; i < numConstantBuffers; i++)
            {
                m_ConstantBuffers[i] = new ConstantBuffer(reader);
            }

            int numConstantBufferBindings = reader.ReadInt32();
            reader.CheckArrayLength(numConstantBufferBindings);
            m_ConstantBufferBindings = new BufferBinding[numConstantBufferBindings];
            for (int i = 0; i < numConstantBufferBindings; i++)
            {
                m_ConstantBufferBindings[i] = new BufferBinding(reader);
            }

            int numUAVParams = reader.ReadInt32();
            reader.CheckArrayLength(numUAVParams);
            m_UAVParams = new UAVParameter[numUAVParams];
            for (int i = 0; i < numUAVParams; i++)
            {
                m_UAVParams[i] = new UAVParameter(reader);
            }

            int numSamplers = reader.ReadInt32();
            reader.CheckArrayLength(numSamplers);
            m_Samplers = new SamplerParameter[numSamplers];
            for (int i = 0; i < numSamplers; i++)
            {
                m_Samplers[i] = new SamplerParameter(reader);
            }
        }
    }

    public sealed class SerializedSubProgram
    {
        public uint m_BlobIndex;
        public ParserBindChannels m_Channels = new();
        public ushort[] m_KeywordIndices = Array.Empty<ushort>();
        public ushort[] m_GlobalKeywordIndices = Array.Empty<ushort>();
        public ushort[] m_LocalKeywordIndices = Array.Empty<ushort>();
        public sbyte m_ShaderHardwareTier;
        public ShaderGpuProgramType m_GpuProgramType;
        public SerializedProgramParameters? m_Parameters;
        public VectorParameter[] m_VectorParams = Array.Empty<VectorParameter>();
        public MatrixParameter[] m_MatrixParams = Array.Empty<MatrixParameter>();
        public TextureParameter[] m_TextureParams = Array.Empty<TextureParameter>();
        public BufferBinding[] m_BufferParams = Array.Empty<BufferBinding>();
        public ConstantBuffer[] m_ConstantBuffers = Array.Empty<ConstantBuffer>();
        public BufferBinding[] m_ConstantBufferBindings = Array.Empty<BufferBinding>();
        public UAVParameter[] m_UAVParams = Array.Empty<UAVParameter>();
        public SamplerParameter[] m_Samplers = Array.Empty<SamplerParameter>();
        public long m_ShaderRequirements;

        internal SerializedSubProgram() { }

        public SerializedSubProgram(ObjectReader reader)
        {
            var version = reader.version;

            m_BlobIndex = reader.ReadUInt32();
            m_Channels = new ParserBindChannels(reader);

            if ((version[0] >= 2019 && version[0] < 2021) || (version[0] == 2021 && version[1] < 2)) //2019 ~2021.1
            {
                var globalKeywordIndices = reader.ReadUInt16Array();
                reader.AlignStream();
                var localKeywordIndices = reader.ReadUInt16Array();
                reader.AlignStream();
                m_GlobalKeywordIndices = globalKeywordIndices;
                m_LocalKeywordIndices = localKeywordIndices;
                m_KeywordIndices = [.. globalKeywordIndices, .. localKeywordIndices];
            }
            else
            {
                m_KeywordIndices = reader.ReadUInt16Array();
                if (version[0] >= 2017) //2017 and up
                {
                    reader.AlignStream();
                }
            }

            m_ShaderHardwareTier = reader.ReadSByte();
            m_GpuProgramType = (ShaderGpuProgramType)reader.ReadSByte();
            reader.AlignStream();

            if ((version[0] == 2020 && version[1] > 3) ||
               (version[0] == 2020 && version[1] == 3 && version[2] >= 2) || //2020.3.2f1 and up
               (version[0] > 2021) ||
               (version[0] == 2021 && version[1] > 1) ||
               (version[0] == 2021 && version[1] == 1 && version[2] >= 1)) //2021.1.1f1 and up
            {
                m_Parameters = new SerializedProgramParameters(reader);
            }
            else
            {
                int numVectorParams = reader.ReadInt32();
                reader.CheckArrayLength(numVectorParams);
                m_VectorParams = new VectorParameter[numVectorParams];
                for (int i = 0; i < numVectorParams; i++)
                {
                    m_VectorParams[i] = new VectorParameter(reader);
                }

                int numMatrixParams = reader.ReadInt32();
                reader.CheckArrayLength(numMatrixParams);
                m_MatrixParams = new MatrixParameter[numMatrixParams];
                for (int i = 0; i < numMatrixParams; i++)
                {
                    m_MatrixParams[i] = new MatrixParameter(reader);
                }

                int numTextureParams = reader.ReadInt32();
                reader.CheckArrayLength(numTextureParams);
                m_TextureParams = new TextureParameter[numTextureParams];
                for (int i = 0; i < numTextureParams; i++)
                {
                    m_TextureParams[i] = new TextureParameter(reader);
                }

                int numBufferParams = reader.ReadInt32();
                reader.CheckArrayLength(numBufferParams);
                m_BufferParams = new BufferBinding[numBufferParams];
                for (int i = 0; i < numBufferParams; i++)
                {
                    m_BufferParams[i] = new BufferBinding(reader);
                }

                int numConstantBuffers = reader.ReadInt32();
                reader.CheckArrayLength(numConstantBuffers);
                m_ConstantBuffers = new ConstantBuffer[numConstantBuffers];
                for (int i = 0; i < numConstantBuffers; i++)
                {
                    m_ConstantBuffers[i] = new ConstantBuffer(reader);
                }

                int numConstantBufferBindings = reader.ReadInt32();
                reader.CheckArrayLength(numConstantBufferBindings);
                m_ConstantBufferBindings = new BufferBinding[numConstantBufferBindings];
                for (int i = 0; i < numConstantBufferBindings; i++)
                {
                    m_ConstantBufferBindings[i] = new BufferBinding(reader);
                }

                int numUAVParams = reader.ReadInt32();
                reader.CheckArrayLength(numUAVParams);
                m_UAVParams = new UAVParameter[numUAVParams];
                for (int i = 0; i < numUAVParams; i++)
                {
                    m_UAVParams[i] = new UAVParameter(reader);
                }

                if (version[0] >= 2017) //2017 and up
                {
                    int numSamplers = reader.ReadInt32();
                    reader.CheckArrayLength(numSamplers);
                    m_Samplers = new SamplerParameter[numSamplers];
                    for (int i = 0; i < numSamplers; i++)
                    {
                        m_Samplers[i] = new SamplerParameter(reader);
                    }
                }
            }

            if (version[0] > 2017 || (version[0] == 2017 && version[1] >= 2)) //2017.2 and up
            {
                if (version[0] >= 2021) //2021.1 and up
                {
                    m_ShaderRequirements = reader.ReadInt64();
                }
                else
                {
                    m_ShaderRequirements = reader.ReadInt32();
                }
            }
        }
    }

    public sealed class SerializedPlayerSubProgram
    {
        public uint m_BlobIndex;
        public ushort[] m_KeywordIndices = Array.Empty<ushort>();
        public long m_ShaderRequirements;
        public ShaderGpuProgramType m_GpuProgramType;

        internal SerializedPlayerSubProgram() { }

        public SerializedPlayerSubProgram(BinaryReader reader)
        {
            m_BlobIndex = reader.ReadUInt32();
            m_KeywordIndices = reader.ReadUInt16Array();
            reader.AlignStream();
            m_ShaderRequirements = reader.ReadInt64();
            m_GpuProgramType = (ShaderGpuProgramType)reader.ReadSByte();
            reader.AlignStream();
        }
    }

    public sealed class SerializedProgram
    {
        public SerializedSubProgram[] m_SubPrograms = Array.Empty<SerializedSubProgram>();
        public SerializedPlayerSubProgram[][] m_PlayerSubPrograms = Array.Empty<SerializedPlayerSubProgram[]>();
        public uint[][] m_ParameterBlobIndices = Array.Empty<uint[]>();
        public SerializedProgramParameters? m_CommonParameters;
        public ushort[] m_SerializedKeywordStateMask = Array.Empty<ushort>();

        internal SerializedProgram() { }

        public SerializedProgram(ObjectReader reader)
        {
            var version = reader.version;

            int numSubPrograms = reader.ReadInt32();
            reader.CheckArrayLength(numSubPrograms);
            m_SubPrograms = new SerializedSubProgram[numSubPrograms];
            for (int i = 0; i < numSubPrograms; i++)
            {
                m_SubPrograms[i] = new SerializedSubProgram(reader);
            }

            if ((version[0] == 2021 && version[1] > 3) ||
                (version[0] == 2021 && version[1] == 3 && version[2] >= 10) ||
                version[0] >= 2022) //2021.3.10f1 and up
            {
                int playerSubProgramsCount = reader.ReadInt32();
                reader.CheckArrayLength(playerSubProgramsCount);
                m_PlayerSubPrograms = new SerializedPlayerSubProgram[playerSubProgramsCount][];
                for (int i = 0; i < playerSubProgramsCount; i++)
                {
                    int innerCount = reader.ReadInt32();
                    reader.CheckArrayLength(innerCount);
                    m_PlayerSubPrograms[i] = new SerializedPlayerSubProgram[innerCount];
                    for (int j = 0; j < innerCount; j++)
                    {
                        m_PlayerSubPrograms[i][j] = new SerializedPlayerSubProgram(reader);
                    }
                }

                m_ParameterBlobIndices = reader.ReadUInt32ArrayArray();
            }

            if ((version[0] == 2020 && version[1] > 3) ||
               (version[0] == 2020 && version[1] == 3 && version[2] >= 2) || //2020.3.2f1 and up
               (version[0] > 2021) ||
               (version[0] == 2021 && version[1] > 1) ||
               (version[0] == 2021 && version[1] == 1 && version[2] >= 1)) //2021.1.1f1 and up
            {
                m_CommonParameters = new SerializedProgramParameters(reader);
            }

            if (version[0] > 2022 || (version[0] == 2022 && version[1] >= 1)) //2022.1 and up
            {
                m_SerializedKeywordStateMask = reader.ReadUInt16Array();
                reader.AlignStream();
            }
        }
    }

    public enum PassType
    {
        Normal = 0,
        Use = 1,
        Grab = 2
    };

    public sealed class SerializedPass
    {
        public ushort[] m_SerializedDynamicBranchKeywordMask = [];
        public Hash128[] m_EditorDataHash = Array.Empty<Hash128>();
        public byte[] m_Platforms = Array.Empty<byte>();
        public ushort[] m_LocalKeywordMask = Array.Empty<ushort>();
        public ushort[] m_GlobalKeywordMask = Array.Empty<ushort>();
        public KeyValuePair<string, int>[] m_NameIndices = Array.Empty<KeyValuePair<string, int>>();
        public PassType m_Type;
        public SerializedShaderState m_State = new();
        public uint m_ProgramMask;
        public SerializedProgram progVertex = new();
        public SerializedProgram progFragment = new();
        public SerializedProgram progGeometry = new();
        public SerializedProgram progHull = new();
        public SerializedProgram progDomain = new();
        public SerializedProgram? progRayTracing;
        public bool m_HasInstancingVariant;
        public bool m_HasProceduralInstancingVariant;
        public string m_UseName = string.Empty;
        public string m_Name = string.Empty;
        public string m_TextureName = string.Empty;
        public SerializedTagMap m_Tags = new();
        public ushort[] m_SerializedKeywordStateMask = Array.Empty<ushort>();
        public SerializedPackageRequirements? m_PackageRequirements;

        internal SerializedPass() { }

        public SerializedPass(ObjectReader reader)
        {
            var version = reader.version;

            if ((version[0] > 2020 || (version[0] == 2020 && version[1] >= 2)) && version[0] < 2023) //2020.2 ~ 2022.x
            {
                int numEditorDataHash = reader.ReadInt32();
                reader.CheckArrayLength(numEditorDataHash);
                m_EditorDataHash = new Hash128[numEditorDataHash];
                for (int i = 0; i < numEditorDataHash; i++)
                {
                    m_EditorDataHash[i] = new Hash128(reader);
                }
                reader.AlignStream();
                m_Platforms = reader.ReadUInt8Array();
                reader.AlignStream();
                if (version[0] < 2021 || (version[0] == 2021 && version[1] < 2)) //2021.1 and down
                {
                    m_LocalKeywordMask = reader.ReadUInt16Array();
                    reader.AlignStream();
                    m_GlobalKeywordMask = reader.ReadUInt16Array();
                    reader.AlignStream();
                }
            }

            int numIndices = reader.ReadInt32();
            reader.CheckArrayLength(numIndices);
            m_NameIndices = new KeyValuePair<string, int>[numIndices];
            for (int i = 0; i < numIndices; i++)
            {
                m_NameIndices[i] = new KeyValuePair<string, int>(reader.ReadAlignedStringInterned(SessionStringCategory.PropertyName), reader.ReadInt32());
            }

            m_Type = (PassType)reader.ReadInt32();
            m_State = new SerializedShaderState(reader);
            m_ProgramMask = reader.ReadUInt32();
            progVertex = new SerializedProgram(reader);
            progFragment = new SerializedProgram(reader);
            progGeometry = new SerializedProgram(reader);
            progHull = new SerializedProgram(reader);
            progDomain = new SerializedProgram(reader);
            if (version[0] > 2019 || (version[0] == 2019 && version[1] >= 3)) //2019.3 and up
            {
                progRayTracing = new SerializedProgram(reader);
            }
            m_HasInstancingVariant = reader.ReadBoolean();
            if (version[0] >= 2018) //2018 and up
            {
                m_HasProceduralInstancingVariant = reader.ReadBoolean();
            }
            reader.AlignStream();
            m_UseName = reader.ReadAlignedStringInterned(SessionStringCategory.ShaderName);
            m_Name = reader.ReadAlignedStringInterned(SessionStringCategory.ShaderName);
            m_TextureName = reader.ReadAlignedStringInterned(SessionStringCategory.PropertyName);
            m_Tags = new SerializedTagMap(reader);
            if (reader.m_Version is (SerializedFileFormatVersion)26 or SerializedFileFormatVersion.SharedTypeTrees)
            {
                m_SerializedDynamicBranchKeywordMask = reader.ReadUInt16Array();
                reader.AlignStream();
            }
            if (version[0] == 2021 && version[1] >= 2) //2021.2 ~2021.x
            {
                m_SerializedKeywordStateMask = reader.ReadUInt16Array();
                reader.AlignStream();
            }
        }
    }

    public sealed class SerializedTagMap
    {
        public KeyValuePair<string, string>[] tags = Array.Empty<KeyValuePair<string, string>>();

        internal SerializedTagMap() { }

        public SerializedTagMap(BinaryReader reader)
        {
            int numTags = reader.ReadInt32();
            reader.CheckArrayLength(numTags);
            tags = new KeyValuePair<string, string>[numTags];
            for (int i = 0; i < numTags; i++)
            {
                tags[i] = new KeyValuePair<string, string>(
                    reader.ReadAlignedStringInterned(SessionStringCategory.PropertyName),
                    reader.ReadAlignedStringInterned(SessionStringCategory.PropertyName));
            }
        }
    }

    public sealed class SerializedSubShader
    {
        public uint version;
        public SerializedPass[] m_Passes = Array.Empty<SerializedPass>();
        public SerializedTagMap m_Tags = new();
        public int m_LOD;

        internal SerializedSubShader() { }

        public SerializedSubShader(ObjectReader reader)
        {
            int numPasses = reader.ReadInt32();
            reader.CheckArrayLength(numPasses);
            m_Passes = new SerializedPass[numPasses];
            for (int i = 0; i < numPasses; i++)
            {
                m_Passes[i] = new SerializedPass(reader);
            }

            m_Tags = new SerializedTagMap(reader);
            m_LOD = reader.ReadInt32();
            if (reader.m_Version == SerializedFileFormatVersion.SharedTypeTrees)
                version = reader.ReadUInt32();
        }
    }

    public sealed class SerializedShaderDependency
    {
        public string from = string.Empty;
        public string to = string.Empty;

        internal SerializedShaderDependency() { }

        public SerializedShaderDependency(BinaryReader reader)
        {
            from = reader.ReadAlignedStringInterned(SessionStringCategory.ShaderName);
            to = reader.ReadAlignedStringInterned(SessionStringCategory.ShaderName);
        }
    }

    public sealed class SerializedCustomEditorForRenderPipeline
    {
        public string customEditorName = string.Empty;
        public string renderPipelineType = string.Empty;

        internal SerializedCustomEditorForRenderPipeline() { }

        public SerializedCustomEditorForRenderPipeline(BinaryReader reader)
        {
            customEditorName = reader.ReadAlignedStringInterned(SessionStringCategory.ClassName);
            renderPipelineType = reader.ReadAlignedStringInterned(SessionStringCategory.ClassName);
        }
    }

    public sealed class SerializedShader
    {
        public SerializedProperties m_PropInfo = new();
        public SerializedSubShader[] m_SubShaders = Array.Empty<SerializedSubShader>();
        public string[] m_KeywordNames = Array.Empty<string>();
        public byte[] m_KeywordFlags = Array.Empty<byte>();
        public string m_Name = string.Empty;
        public string m_CustomEditorName = string.Empty;
        public string m_FallbackName = string.Empty;
        public SerializedShaderDependency[] m_Dependencies = Array.Empty<SerializedShaderDependency>();
        public SerializedCustomEditorForRenderPipeline[] m_CustomEditorForRenderPipelines = Array.Empty<SerializedCustomEditorForRenderPipeline>();
        public bool m_DisableNoSubshadersMessage;

        internal SerializedShader() { }

        public SerializedShader(ObjectReader reader)
        {
            var version = reader.version;

            m_PropInfo = new SerializedProperties(reader);

            int numSubShaders = reader.ReadInt32();
            reader.CheckArrayLength(numSubShaders);
            m_SubShaders = new SerializedSubShader[numSubShaders];
            for (int i = 0; i < numSubShaders; i++)
            {
                m_SubShaders[i] = new SerializedSubShader(reader);
            }

            if (version[0] > 2021 || (version[0] == 2021 && version[1] >= 2)) //2021.2 and up
            {
                m_KeywordNames = reader.ReadInternedStringArray(SessionStringCategory.Keyword);
                m_KeywordFlags = reader.ReadUInt8Array();
                reader.AlignStream();
            }

            m_Name = reader.ReadAlignedStringInterned(SessionStringCategory.ShaderName);
            m_CustomEditorName = reader.ReadAlignedStringInterned(SessionStringCategory.ShaderName);
            m_FallbackName = reader.ReadAlignedStringInterned(SessionStringCategory.ShaderName);

            int numDependencies = reader.ReadInt32();
            reader.CheckArrayLength(numDependencies);
            m_Dependencies = new SerializedShaderDependency[numDependencies];
            for (int i = 0; i < numDependencies; i++)
            {
                m_Dependencies[i] = new SerializedShaderDependency(reader);
            }

            if (version[0] >= 2021) //2021.1 and up
            {
                int m_CustomEditorForRenderPipelinesSize = reader.ReadInt32();
                reader.CheckArrayLength(m_CustomEditorForRenderPipelinesSize);
                m_CustomEditorForRenderPipelines = new SerializedCustomEditorForRenderPipeline[m_CustomEditorForRenderPipelinesSize];
                for (int i = 0; i < m_CustomEditorForRenderPipelinesSize; i++)
                {
                    m_CustomEditorForRenderPipelines[i] = new SerializedCustomEditorForRenderPipeline(reader);
                }
            }

            m_DisableNoSubshadersMessage = reader.ReadBoolean();
            reader.AlignStream();
        }
    }

    public enum ShaderCompilerPlatform
    {
        None = -1,
        GL = 0,
        D3D9 = 1,
        Xbox360 = 2,
        PS3 = 3,
        D3D11 = 4,
        GLES20 = 5,
        NaCl = 6,
        Flash = 7,
        D3D11_9x = 8,
        GLES3Plus = 9,
        PSP2 = 10,
        PS4 = 11,
        XboxOne = 12,
        PSM = 13,
        Metal = 14,
        OpenGLCore = 15,
        N3DS = 16,
        WiiU = 17,
        Vulkan = 18,
        Switch = 19,
        XboxOneD3D12 = 20,
        GameCoreXboxOne = 21,
        GameCoreScarlett = 22,
        PS5 = 23,
        PS5NGGC = 24,
        Reserved25 = 25,
        WebGPU = 26,
        Reserved26 = 26,
        Reserved27 = 27,
        D3D12 = 28
    };

    public sealed class Shader : NamedObject
    {
        public byte[]? m_Script;
        //5.3 - 5.4
        public uint decompressedSize;
        public byte[]? m_SubProgramBlob;
        //5.5 and up
        public SerializedShader? m_ParsedForm;
        public ShaderCompilerPlatform[] platforms = Array.Empty<ShaderCompilerPlatform>();
        public uint[][] offsets = Array.Empty<uint[]>();
        public uint[][] compressedLengths = Array.Empty<uint[]>();
        public uint[][] decompressedLengths = Array.Empty<uint[]>();
        public byte[]? compressedBlob;
        public uint[] stageCounts = Array.Empty<uint>();
        public PPtr<Shader>[] m_Dependencies = Array.Empty<PPtr<Shader>>();
        public KeyValuePair<string, PPtr<Texture>>[] m_NonModifiableTextures = Array.Empty<KeyValuePair<string, PPtr<Texture>>>();
        public bool m_ShaderIsBaked;
        public Hash128? m_AssetGUID;
        public long m_AssetLocalIdentifierInFile;

        public string DisplayName => !string.IsNullOrWhiteSpace(m_ParsedForm?.m_Name) ? m_ParsedForm.m_Name : m_Name;

        public static string ReadDisplayName(ObjectReader reader) => new Shader(reader, readPrograms: false).DisplayName;

        public Shader(ObjectReader reader) : this(reader, readPrograms: true)
        {
        }

        private Shader(ObjectReader reader, bool readPrograms) : base(reader)
        {
            var resolvedTypeTree = TypeTreeLayoutHelper.ResolveTypeTree(reader);
            if (TypeTreeLayoutHelper.HasCustomShaderLayout(resolvedTypeTree))
            {
                ReadFromTypeTree(reader, resolvedTypeTree!, readPrograms);
                return;
            }

            if (version[0] == 5 && version[1] >= 5 || version[0] > 5) //5.5 and up
            {
                m_ParsedForm = new SerializedShader(reader);
                if (!readPrograms)
                {
                    return;
                }

                platforms = reader.ReadUInt32Array().Select(x => (ShaderCompilerPlatform)x).ToArray();
                if (version[0] > 2019 || (version[0] == 2019 && version[1] >= 3)) //2019.3 and up
                {
                    offsets = reader.ReadUInt32ArrayArray();
                    compressedLengths = reader.ReadUInt32ArrayArray();
                    decompressedLengths = reader.ReadUInt32ArrayArray();
                }
                else
                {
                    offsets = reader.ReadUInt32Array().Select(x => new[] { x }).ToArray();
                    compressedLengths = reader.ReadUInt32Array().Select(x => new[] { x }).ToArray();
                    decompressedLengths = reader.ReadUInt32Array().Select(x => new[] { x }).ToArray();
                }
                compressedBlob = reader.ReadUInt8Array();
                reader.AlignStream();

                if ((version[0] == 2021 && version[1] > 3) ||
                    (version[0] == 2021 && version[1] == 3 && version[2] >= 12) ||
                    version[0] >= 2022) //2021.3.12f1 and up
                {
                    stageCounts = reader.ReadUInt32Array();
                }

                var m_DependenciesCount = reader.ReadInt32();
                reader.CheckArrayLength(m_DependenciesCount);
                m_Dependencies = new PPtr<Shader>[m_DependenciesCount];
                for (int i = 0; i < m_DependenciesCount; i++)
                {
                    m_Dependencies[i] = new PPtr<Shader>(reader);
                }

                if (version[0] >= 2018)
                {
                    var m_NonModifiableTexturesCount = reader.ReadInt32();
                    reader.CheckArrayLength(m_NonModifiableTexturesCount);
                    m_NonModifiableTextures = new KeyValuePair<string, PPtr<Texture>>[m_NonModifiableTexturesCount];
                    for (int i = 0; i < m_NonModifiableTexturesCount; i++)
                    {
                        var first = reader.ReadAlignedStringInterned(SessionStringCategory.PropertyName);
                        m_NonModifiableTextures[i] = new KeyValuePair<string, PPtr<Texture>>(first, new PPtr<Texture>(reader));
                    }
                }

                m_ShaderIsBaked = reader.ReadBoolean();
                reader.AlignStream();

                if (version[0] >= 6000)
                {
                    if (reader.byteSize - (reader.Position - reader.byteStart) >= 16)
                    {
                        m_AssetGUID = new Hash128(reader);
                    }
                    if (reader.byteSize - (reader.Position - reader.byteStart) >= 8)
                    {
                        m_AssetLocalIdentifierInFile = reader.ReadInt64();
                    }
                }
            }
            else if (readPrograms)
            {
                m_Script = reader.ReadUInt8Array();
                reader.AlignStream();
                var m_PathName = reader.ReadAlignedString();
                if (version[0] == 5 && version[1] >= 3) //5.3 - 5.4
                {
                    decompressedSize = reader.ReadUInt32();
                    m_SubProgramBlob = reader.ReadUInt8Array();
                    reader.AlignStream();
                }
                if (version[0] >= 3) //3.0 and up
                {
                    var m_DependenciesCount = reader.ReadInt32();
                    reader.CheckArrayLength(m_DependenciesCount);
                    m_Dependencies = new PPtr<Shader>[m_DependenciesCount];
                    for (int i = 0; i < m_DependenciesCount; i++)
                    {
                        m_Dependencies[i] = new PPtr<Shader>(reader);
                    }
                }
                if (version[0] >= 4) //4.0 and up
                {
                    m_ShaderIsBaked = reader.ReadBoolean();
                    reader.AlignStream();
                }
            }
        }

        private void ReadFromTypeTree(ObjectReader reader, TypeTree typeTree, bool readPrograms)
        {
            reader.Reset();
            var nodes = typeTree.m_Nodes;
            var nextSibling = TypeTreeLayoutHelper.GetNextSiblingTable(nodes);

            for (int i = 1; i < nodes.Count; i++)
            {
                switch (nodes[i].m_Name)
                {
                    case "m_Name":
                        m_Name = TypeTreeLayoutHelper.ReadString(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_ParsedForm":
                        m_ParsedForm = ReadSerializedShaderFromTypeTree(nodes, nextSibling, reader, ref i, readPrograms);
                        if (!readPrograms)
                        {
                            return;
                        }
                        break;
                    case "subShaderBlobs":
                        if (!readPrograms)
                        {
                            return;
                        }
                        SkipSubShaderBlobsFromTypeTree(nodes, nextSibling, reader, ref i);
                        break;
                    case "platforms":
                        if (!readPrograms)
                        {
                            return;
                        }
                        {
                            var raw = TypeTreeLayoutHelper.ReadUInt32Array(nodes, nextSibling, reader, ref i);
                            platforms = new ShaderCompilerPlatform[raw.Length];
                            for (int p = 0; p < raw.Length; p++)
                            {
                                platforms[p] = (ShaderCompilerPlatform)raw[p];
                            }
                        }
                        break;
                    case "offsets":
                        offsets = ReadUInt32OrNestedArray(nodes, nextSibling, reader, ref i);
                        break;
                    case "compressedLengths":
                        compressedLengths = ReadUInt32OrNestedArray(nodes, nextSibling, reader, ref i);
                        break;
                    case "decompressedLengths":
                        decompressedLengths = ReadUInt32OrNestedArray(nodes, nextSibling, reader, ref i);
                        break;
                    case "compressedBlob":
                        compressedBlob = TypeTreeLayoutHelper.ReadByteArray(nodes, nextSibling, reader, ref i);
                        break;
                    case "stageCounts":
                        stageCounts = TypeTreeLayoutHelper.ReadUInt32Array(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_Dependencies":
                        m_Dependencies = TypeTreeLayoutHelper.ReadPPtrArray<Shader>(nodes, nextSibling, reader, ref i, assetsFile);
                        break;
                    case "m_NonModifiableTextures":
                        m_NonModifiableTextures = TypeTreeLayoutHelper.ReadArray(
                            nodes,
                            nextSibling,
                            reader,
                            ref i,
                            pairIdx =>
                            {
                                bool pairAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[pairIdx]);
                                int pStart = pairIdx + 1;
                                int pEnd = nextSibling[pairIdx];
                                string key = string.Empty;
                                PPtr<Texture>? tex = null;
                                for (int p = pStart; p < pEnd; p++)
                                {
                                    switch (nodes[p].m_Name)
                                    {
                                        case "first": key = TypeTreeLayoutHelper.ReadString(nodes, nextSibling, reader, ref p, depth: 2); break;
                                        case "second": tex = TypeTreeLayoutHelper.ReadPPtr<Texture>(nodes, nextSibling, reader, ref p, assetsFile, depth: 2); break;
                                        default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref p, depth: 2); break;
                                    }
                                }
                                if (pairAlign) reader.AlignStream();
                                return new KeyValuePair<string, PPtr<Texture>>(key, tex ?? new PPtr<Texture>(0, 0, assetsFile));
                            },
                            minElementBytes: 12);
                        break;
                    case "m_ShaderIsBaked":
                        m_ShaderIsBaked = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_AssetGUID":
                        m_AssetGUID = TypeTreeLayoutHelper.ReadHash128(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_AssetLocalIdentifierInFile":
                        m_AssetLocalIdentifierInFile = TypeTreeLayoutHelper.ReadInt64(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_Script":
                        m_Script = TypeTreeLayoutHelper.ReadByteArray(nodes, nextSibling, reader, ref i);
                        break;
                    case "decompressedSize":
                        decompressedSize = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_SubProgramBlob":
                        m_SubProgramBlob = TypeTreeLayoutHelper.ReadByteArray(nodes, nextSibling, reader, ref i);
                        break;
                    default:
                        TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref i);
                        break;
                }
            }
        }

        private static void SkipSubShaderBlobsFromTypeTree(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            if (!TypeTreeLayoutHelper.TryGetArrayElementNode(nodes, nextSibling, index, out int arrayIdx, out int elemIdx)
                || TypeTreeLayoutHelper.FindDirectChild(nodes, nextSibling, elemIdx, "m_CompressedBlob") < 0)
            {
                TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref index);
                return;
            }

            bool arrayAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[arrayIdx]);
            index = nextSibling[index] - 1;

            int blobCount = reader.ReadInt32();
            reader.CheckArrayLength(blobCount, 4);

            bool elemAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]);
            int childStart = elemIdx + 1;
            int childEnd = nextSibling[elemIdx];

            for (int b = 0; b < blobCount; b++)
            {
                int compressedBlobLen = 0;
                int offsetsOuterCount = 0;
                long compressedLengthsSum = 0;

                for (int c = childStart; c < childEnd; c++)
                {
                    switch (nodes[c].m_Name)
                    {
                        case "m_CompressedBlob":
                        {
                            var blob = TypeTreeLayoutHelper.ReadByteArray(nodes, nextSibling, reader, ref c, depth: 2);
                            compressedBlobLen = blob.Length;
                            break;
                        }
                        case "m_Offsets":
                        {
                            var offArr = ReadUInt32OrNestedArray(nodes, nextSibling, reader, ref c);
                            offsetsOuterCount = offArr.Length;
                            break;
                        }
                        case "m_CompressedLengths":
                        {
                            var lenArr = ReadUInt32OrNestedArray(nodes, nextSibling, reader, ref c);
                            for (int oi = 0; oi < lenArr.Length; oi++)
                            {
                                var inner = lenArr[oi];
                                for (int ii = 0; ii < inner.Length; ii++)
                                {
                                    compressedLengthsSum += inner[ii];
                                }
                            }
                            break;
                        }
                        default:
                            TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 2);
                            break;
                    }
                }

                if (elemAlign) reader.AlignStream();

                // Some custom Unity builds with shader LOD streaming store an 8-byte sentinel in
                // m_CompressedBlob followed by an unmodeled external-blob chunk table + StreamingInfo
                // directly after m_DecompressedLengths inside each SubShaderBlob element.
                if (compressedBlobLen == 8 && offsetsOuterCount > 0)
                {
                    TrySkipExternalSubShaderStreamingSuffix(reader, offsetsOuterCount, compressedLengthsSum);
                }
            }

            if (arrayAlign || outerAlign) reader.AlignStream();
        }

        private static bool TrySkipExternalSubShaderStreamingSuffix(
            ObjectReader reader,
            int expectedOuterCount,
            long expectedTotalCompressedBytes)
        {
            long savedPos = reader.Position;
            try
            {
                // Need at least: outerCount (4B) + StreamingInfo minimum (8B offset + 4B size + 4B pathLen = 16B).
                if (reader.RemainingBytes < 20)
                {
                    return false;
                }

                int tableCount = reader.ReadInt32();
                if (tableCount != expectedOuterCount)
                {
                    reader.Position = savedPos;
                    return false;
                }

                for (int i = 0; i < tableCount; i++)
                {
                    if (reader.RemainingBytes < 4)
                    {
                        reader.Position = savedPos;
                        return false;
                    }

                    int chunkBytes = reader.ReadInt32();
                    if (chunkBytes < 0 || chunkBytes > reader.RemainingBytes)
                    {
                        reader.Position = savedPos;
                        return false;
                    }

                    reader.Position += chunkBytes;
                    reader.AlignStream();
                }

                // Trailing StreamingInfo: UInt64 offset, UInt32 size, aligned UTF-8 path string.
                if (reader.RemainingBytes < 16)
                {
                    reader.Position = savedPos;
                    return false;
                }

                _ = reader.ReadUInt64();
                uint streamSize = reader.ReadUInt32();
                int pathLen = reader.ReadInt32();
                if (pathLen < 0 || pathLen > reader.RemainingBytes)
                {
                    reader.Position = savedPos;
                    return false;
                }

                // Validate that either the streaming size matches the sum of compressed lengths
                // or the path looks like a valid printable streaming resource path.
                byte[] pathBytes = pathLen > 0 ? reader.ReadBytes(pathLen) : Array.Empty<byte>();
                reader.AlignStream();

                bool printablePath = true;
                for (int p = 0; p < pathBytes.Length; p++)
                {
                    byte ch = pathBytes[p];
                    if (ch < 0x20 || ch > 0x7E)
                    {
                        printablePath = false;
                        break;
                    }
                }

                bool sizeMatches = expectedTotalCompressedBytes > 0 && streamSize == (uint)expectedTotalCompressedBytes;
                if (!printablePath || (!sizeMatches && pathBytes.Length == 0))
                {
                    reader.Position = savedPos;
                    return false;
                }

                return true;
            }
            catch
            {
                reader.Position = savedPos;
                return false;
            }
        }

        private static uint[][] ReadUInt32OrNestedArray(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index)
        {
            if (TypeTreeLayoutHelper.TryGetArrayElementNode(nodes, nextSibling, index, out _, out int elemIdx)
                && (nodes[elemIdx].m_Type is "vector" or "Array"
                    || (elemIdx + 1 < nextSibling[elemIdx] && nodes[elemIdx + 1].m_Type == "Array")))
            {
                return TypeTreeLayoutHelper.ReadUInt32ArrayArray(nodes, nextSibling, reader, ref index);
            }

            var flat = TypeTreeLayoutHelper.ReadUInt32Array(nodes, nextSibling, reader, ref index);
            var wrapped = new uint[flat.Length][];
            for (int k = 0; k < flat.Length; k++)
            {
                wrapped[k] = [flat[k]];
            }
            return wrapped;
        }

        private static SerializedShader ReadSerializedShaderFromTypeTree(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            bool readPrograms)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            var s = new SerializedShader();
            for (int i = childStart; i < childEnd; i++)
            {
                string field = nodes[i].m_Name;
                if (!readPrograms)
                {
                    if (field == "m_Name")
                    {
                        s.m_Name = TypeTreeLayoutHelper.ReadString(nodes, nextSibling, reader, ref i, depth: 2);
                        return s;
                    }
                    TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref i, depth: 2);
                    continue;
                }

                switch (field)
                {
                    case "m_PropInfo":
                        s.m_PropInfo = ReadSerializedPropertiesFromTypeTree(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_SubShaders":
                        s.m_SubShaders = TypeTreeLayoutHelper.ReadArray(
                            nodes,
                            nextSibling,
                            reader,
                            ref i,
                            elemIdx =>
                            {
                                int idx = elemIdx;
                                return ReadSerializedSubShaderFromTypeTree(nodes, nextSibling, reader, ref idx);
                            },
                            minElementBytes: 8,
                            depth: 2);
                        break;
                    case "m_KeywordNames":
                        s.m_KeywordNames = TypeTreeLayoutHelper.ReadStringArray(nodes, nextSibling, reader, ref i, depth: 2);
                        break;
                    case "m_KeywordFlags":
                        s.m_KeywordFlags = TypeTreeLayoutHelper.ReadByteArray(nodes, nextSibling, reader, ref i, depth: 2);
                        break;
                    case "m_Name":
                        s.m_Name = TypeTreeLayoutHelper.ReadString(nodes, nextSibling, reader, ref i, depth: 2);
                        break;
                    case "m_CustomEditorName":
                        s.m_CustomEditorName = TypeTreeLayoutHelper.ReadString(nodes, nextSibling, reader, ref i, depth: 2);
                        break;
                    case "m_FallbackName":
                        s.m_FallbackName = TypeTreeLayoutHelper.ReadString(nodes, nextSibling, reader, ref i, depth: 2);
                        break;
                    case "m_Dependencies":
                        s.m_Dependencies = TypeTreeLayoutHelper.ReadArray(
                            nodes,
                            nextSibling,
                            reader,
                            ref i,
                            elemIdx =>
                            {
                                bool eAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]);
                                int cStart = elemIdx + 1;
                                int cEnd = nextSibling[elemIdx];
                                var dep = new SerializedShaderDependency();
                                for (int c = cStart; c < cEnd; c++)
                                {
                                    switch (nodes[c].m_Name)
                                    {
                                        case "from": dep.from = TypeTreeLayoutHelper.ReadString(nodes, nextSibling, reader, ref c, depth: 4); break;
                                        case "to": dep.to = TypeTreeLayoutHelper.ReadString(nodes, nextSibling, reader, ref c, depth: 4); break;
                                        default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 4); break;
                                    }
                                }
                                if (eAlign) reader.AlignStream();
                                return dep;
                            },
                            minElementBytes: 8,
                            depth: 2);
                        break;
                    case "m_CustomEditorForRenderPipelines":
                        s.m_CustomEditorForRenderPipelines = TypeTreeLayoutHelper.ReadArray(
                            nodes,
                            nextSibling,
                            reader,
                            ref i,
                            elemIdx =>
                            {
                                bool eAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]);
                                int cStart = elemIdx + 1;
                                int cEnd = nextSibling[elemIdx];
                                var ed = new SerializedCustomEditorForRenderPipeline();
                                for (int c = cStart; c < cEnd; c++)
                                {
                                    switch (nodes[c].m_Name)
                                    {
                                        case "customEditorName": ed.customEditorName = TypeTreeLayoutHelper.ReadString(nodes, nextSibling, reader, ref c, depth: 4); break;
                                        case "renderPipelineType": ed.renderPipelineType = TypeTreeLayoutHelper.ReadString(nodes, nextSibling, reader, ref c, depth: 4); break;
                                        default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 4); break;
                                    }
                                }
                                if (eAlign) reader.AlignStream();
                                return ed;
                            },
                            minElementBytes: 8,
                            depth: 2);
                        break;
                    case "m_DisableNoSubshadersMessage":
                        s.m_DisableNoSubshadersMessage = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref i, depth: 2);
                        break;
                    default:
                        TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref i, depth: 2);
                        break;
                }
            }

            if (outerAlign) reader.AlignStream();
            return s;
        }

        private static SerializedProperties ReadSerializedPropertiesFromTypeTree(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            var props = new SerializedProperties();
            for (int i = childStart; i < childEnd; i++)
            {
                if (nodes[i].m_Name == "m_Props")
                {
                    props.m_Props = TypeTreeLayoutHelper.ReadArray(
                        nodes,
                        nextSibling,
                        reader,
                        ref i,
                        elemIdx =>
                        {
                            bool eAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]);
                            int cStart = elemIdx + 1;
                            int cEnd = nextSibling[elemIdx];
                            var p = new SerializedProperty();
                            for (int c = cStart; c < cEnd; c++)
                            {
                                switch (nodes[c].m_Name)
                                {
                                    case "m_Name": p.m_Name = TypeTreeLayoutHelper.ReadString(nodes, nextSibling, reader, ref c, depth: 5); break;
                                    case "m_Description": p.m_Description = TypeTreeLayoutHelper.ReadString(nodes, nextSibling, reader, ref c, depth: 5); break;
                                    case "m_Attributes": p.m_Attributes = TypeTreeLayoutHelper.ReadStringArray(nodes, nextSibling, reader, ref c, depth: 5); break;
                                    case "m_Type": p.m_Type = (SerializedPropertyType)TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth: 5); break;
                                    case "m_Flags": p.m_Flags = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 5); break;
                                    case "m_DefValue[0]": p.m_DefValue[0] = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref c, depth: 5); break;
                                    case "m_DefValue[1]": p.m_DefValue[1] = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref c, depth: 5); break;
                                    case "m_DefValue[2]": p.m_DefValue[2] = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref c, depth: 5); break;
                                    case "m_DefValue[3]": p.m_DefValue[3] = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref c, depth: 5); break;
                                    case "m_DefValue":
                                    {
                                        bool dvAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[c]);
                                        int dvStart = c + 1;
                                        int dvEnd = nextSibling[c];
                                        c = dvEnd - 1;
                                        int k = 0;
                                        for (int dv = dvStart; dv < dvEnd; dv++)
                                        {
                                            if (k < 4 && nodes[dv].m_Type == "float")
                                                p.m_DefValue[k++] = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref dv, depth: 6);
                                            else
                                                TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref dv, depth: 6);
                                        }
                                        if (dvAlign) reader.AlignStream();
                                        break;
                                    }
                                    case "m_DefTexture":
                                    {
                                        bool tAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[c]);
                                        int tStart = c + 1;
                                        int tEnd = nextSibling[c];
                                        c = tEnd - 1;
                                        var tex = new SerializedTextureProperty();
                                        for (int t = tStart; t < tEnd; t++)
                                        {
                                            switch (nodes[t].m_Name)
                                            {
                                                case "m_DefaultName": tex.m_DefaultName = TypeTreeLayoutHelper.ReadString(nodes, nextSibling, reader, ref t, depth: 6); break;
                                                case "m_TexDim": tex.m_TexDim = (TextureDimension)TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref t, depth: 6); break;
                                                default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref t, depth: 6); break;
                                            }
                                        }
                                        if (tAlign) reader.AlignStream();
                                        p.m_DefTexture = tex;
                                        break;
                                    }
                                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 5); break;
                                }
                            }
                            if (eAlign) reader.AlignStream();
                            return p;
                        },
                        minElementBytes: 32,
                        depth: 3);
                }
                else
                {
                    TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref i, depth: 3);
                }
            }

            if (outerAlign) reader.AlignStream();
            return props;
        }

        private static SerializedTagMap ReadSerializedTagMapFromTypeTree(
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

            var map = new SerializedTagMap();
            for (int i = childStart; i < childEnd; i++)
            {
                if (nodes[i].m_Name == "tags")
                {
                    map.tags = TypeTreeLayoutHelper.ReadStringPairArray(nodes, nextSibling, reader, ref i, depth + 1);
                }
                else
                {
                    TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref i, depth + 1);
                }
            }

            if (outerAlign) reader.AlignStream();
            return map;
        }

        private static SerializedSubShader ReadSerializedSubShaderFromTypeTree(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            var sub = new SerializedSubShader();
            for (int i = childStart; i < childEnd; i++)
            {
                switch (nodes[i].m_Name)
                {
                    case "m_Passes":
                        sub.m_Passes = TypeTreeLayoutHelper.ReadArray(
                            nodes,
                            nextSibling,
                            reader,
                            ref i,
                            elemIdx =>
                            {
                                int idx = elemIdx;
                                return ReadSerializedPassFromTypeTree(nodes, nextSibling, reader, ref idx);
                            },
                            minElementBytes: 16,
                            depth: 4);
                        break;
                    case "m_Tags":
                        sub.m_Tags = ReadSerializedTagMapFromTypeTree(nodes, nextSibling, reader, ref i, depth: 4);
                        break;
                    case "m_LOD":
                        sub.m_LOD = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref i, depth: 4);
                        break;
                    case "version":
                        sub.version = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref i, depth: 4);
                        break;
                    default:
                        TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref i, depth: 4);
                        break;
                }
            }

            if (outerAlign) reader.AlignStream();
            return sub;
        }

        private static SerializedPass ReadSerializedPassFromTypeTree(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            var pass = new SerializedPass();
            for (int i = childStart; i < childEnd; i++)
            {
                switch (nodes[i].m_Name)
                {
                    case "m_EditorDataHash":
                        pass.m_EditorDataHash = TypeTreeLayoutHelper.ReadArray(
                            nodes,
                            nextSibling,
                            reader,
                            ref i,
                            elemIdx =>
                            {
                                int idx = elemIdx;
                                return TypeTreeLayoutHelper.ReadHash128(nodes, nextSibling, reader, ref idx, depth: 6);
                            },
                            minElementBytes: 16,
                            depth: 5);
                        break;
                    case "m_Platforms":
                        pass.m_Platforms = TypeTreeLayoutHelper.ReadByteArray(nodes, nextSibling, reader, ref i, depth: 5);
                        break;
                    case "m_LocalKeywordMask":
                        pass.m_LocalKeywordMask = TypeTreeLayoutHelper.ReadUInt16Array(nodes, nextSibling, reader, ref i, depth: 5);
                        break;
                    case "m_GlobalKeywordMask":
                        pass.m_GlobalKeywordMask = TypeTreeLayoutHelper.ReadUInt16Array(nodes, nextSibling, reader, ref i, depth: 5);
                        break;
                    case "m_NameIndices":
                        pass.m_NameIndices = TypeTreeLayoutHelper.ReadStringIntPairArray(nodes, nextSibling, reader, ref i, depth: 5);
                        break;
                    case "m_Type":
                        pass.m_Type = (PassType)TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref i, depth: 5);
                        break;
                    case "m_State":
                        pass.m_State = ReadSerializedShaderStateFromTypeTree(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_ProgramMask":
                        pass.m_ProgramMask = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref i, depth: 5);
                        break;
                    case "progVertex":
                        pass.progVertex = ReadSerializedProgramFromTypeTree(nodes, nextSibling, reader, ref i);
                        break;
                    case "progFragment":
                        pass.progFragment = ReadSerializedProgramFromTypeTree(nodes, nextSibling, reader, ref i);
                        break;
                    case "progGeometry":
                        pass.progGeometry = ReadSerializedProgramFromTypeTree(nodes, nextSibling, reader, ref i);
                        break;
                    case "progHull":
                        pass.progHull = ReadSerializedProgramFromTypeTree(nodes, nextSibling, reader, ref i);
                        break;
                    case "progDomain":
                        pass.progDomain = ReadSerializedProgramFromTypeTree(nodes, nextSibling, reader, ref i);
                        break;
                    case "progRayTracing":
                        pass.progRayTracing = ReadSerializedProgramFromTypeTree(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_HasInstancingVariant":
                        pass.m_HasInstancingVariant = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref i, depth: 5);
                        break;
                    case "m_HasProceduralInstancingVariant":
                        pass.m_HasProceduralInstancingVariant = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref i, depth: 5);
                        break;
                    case "m_UseName":
                        pass.m_UseName = TypeTreeLayoutHelper.ReadString(nodes, nextSibling, reader, ref i, depth: 5);
                        break;
                    case "m_Name":
                        pass.m_Name = TypeTreeLayoutHelper.ReadString(nodes, nextSibling, reader, ref i, depth: 5);
                        break;
                    case "m_TextureName":
                        pass.m_TextureName = TypeTreeLayoutHelper.ReadString(nodes, nextSibling, reader, ref i, depth: 5);
                        break;
                    case "m_Tags":
                        pass.m_Tags = ReadSerializedTagMapFromTypeTree(nodes, nextSibling, reader, ref i, depth: 5);
                        break;
                    case "m_SerializedDynamicBranchKeywordMask":
                        pass.m_SerializedDynamicBranchKeywordMask = TypeTreeLayoutHelper.ReadUInt16Array(nodes, nextSibling, reader, ref i, depth: 5);
                        break;
                    case "m_SerializedKeywordStateMask":
                        pass.m_SerializedKeywordStateMask = TypeTreeLayoutHelper.ReadUInt16Array(nodes, nextSibling, reader, ref i, depth: 5);
                        break;
                    default:
                        TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref i, depth: 5);
                        break;
                }
            }

            if (outerAlign) reader.AlignStream();
            return pass;
        }

        private static SerializedShaderFloatValue ReadShaderFloatValueFromTypeTree(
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

            var fv = new SerializedShaderFloatValue();
            for (int i = childStart; i < childEnd; i++)
            {
                switch (nodes[i].m_Name)
                {
                    case "val": fv.val = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "name": fv.name = TypeTreeLayoutHelper.ReadString(nodes, nextSibling, reader, ref i, depth + 1); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref i, depth + 1); break;
                }
            }
            if (outerAlign) reader.AlignStream();
            return fv;
        }

        private static SerializedShaderRTBlendState ReadRTBlendStateFromTypeTree(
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

            var b = new SerializedShaderRTBlendState();
            for (int i = childStart; i < childEnd; i++)
            {
                switch (nodes[i].m_Name)
                {
                    case "srcBlend": b.srcBlend = ReadShaderFloatValueFromTypeTree(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "destBlend": b.destBlend = ReadShaderFloatValueFromTypeTree(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "srcBlendAlpha": b.srcBlendAlpha = ReadShaderFloatValueFromTypeTree(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "destBlendAlpha": b.destBlendAlpha = ReadShaderFloatValueFromTypeTree(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "blendOp": b.blendOp = ReadShaderFloatValueFromTypeTree(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "blendOpAlpha": b.blendOpAlpha = ReadShaderFloatValueFromTypeTree(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "colMask": b.colMask = ReadShaderFloatValueFromTypeTree(nodes, nextSibling, reader, ref i, depth + 1); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref i, depth + 1); break;
                }
            }
            if (outerAlign) reader.AlignStream();
            return b;
        }

        private static SerializedStencilOp ReadStencilOpFromTypeTree(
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

            var s = new SerializedStencilOp();
            for (int i = childStart; i < childEnd; i++)
            {
                switch (nodes[i].m_Name)
                {
                    case "pass": s.pass = ReadShaderFloatValueFromTypeTree(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "fail": s.fail = ReadShaderFloatValueFromTypeTree(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "zFail": s.zFail = ReadShaderFloatValueFromTypeTree(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "comp": s.comp = ReadShaderFloatValueFromTypeTree(nodes, nextSibling, reader, ref i, depth + 1); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref i, depth + 1); break;
                }
            }
            if (outerAlign) reader.AlignStream();
            return s;
        }

        private static SerializedShaderVectorValue ReadShaderVectorValueFromTypeTree(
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

            var v = new SerializedShaderVectorValue();
            for (int i = childStart; i < childEnd; i++)
            {
                switch (nodes[i].m_Name)
                {
                    case "x": v.x = ReadShaderFloatValueFromTypeTree(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "y": v.y = ReadShaderFloatValueFromTypeTree(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "z": v.z = ReadShaderFloatValueFromTypeTree(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "w": v.w = ReadShaderFloatValueFromTypeTree(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "name": v.name = TypeTreeLayoutHelper.ReadString(nodes, nextSibling, reader, ref i, depth + 1); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref i, depth + 1); break;
                }
            }
            if (outerAlign) reader.AlignStream();
            return v;
        }

        private static SerializedShaderState ReadSerializedShaderStateFromTypeTree(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            var st = new SerializedShaderState();
            for (int i = childStart; i < childEnd; i++)
            {
                switch (nodes[i].m_Name)
                {
                    case "m_Name": st.m_Name = TypeTreeLayoutHelper.ReadString(nodes, nextSibling, reader, ref i, depth: 6); break;
                    case "rtBlend0": st.rtBlend[0] = ReadRTBlendStateFromTypeTree(nodes, nextSibling, reader, ref i, depth: 6); break;
                    case "rtBlend1": st.rtBlend[1] = ReadRTBlendStateFromTypeTree(nodes, nextSibling, reader, ref i, depth: 6); break;
                    case "rtBlend2": st.rtBlend[2] = ReadRTBlendStateFromTypeTree(nodes, nextSibling, reader, ref i, depth: 6); break;
                    case "rtBlend3": st.rtBlend[3] = ReadRTBlendStateFromTypeTree(nodes, nextSibling, reader, ref i, depth: 6); break;
                    case "rtBlend4": st.rtBlend[4] = ReadRTBlendStateFromTypeTree(nodes, nextSibling, reader, ref i, depth: 6); break;
                    case "rtBlend5": st.rtBlend[5] = ReadRTBlendStateFromTypeTree(nodes, nextSibling, reader, ref i, depth: 6); break;
                    case "rtBlend6": st.rtBlend[6] = ReadRTBlendStateFromTypeTree(nodes, nextSibling, reader, ref i, depth: 6); break;
                    case "rtBlend7": st.rtBlend[7] = ReadRTBlendStateFromTypeTree(nodes, nextSibling, reader, ref i, depth: 6); break;
                    case "rtSeparateBlend": st.rtSeparateBlend = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref i, depth: 6); break;
                    case "zClip": st.zClip = ReadShaderFloatValueFromTypeTree(nodes, nextSibling, reader, ref i, depth: 6); break;
                    case "zTest": st.zTest = ReadShaderFloatValueFromTypeTree(nodes, nextSibling, reader, ref i, depth: 6); break;
                    case "zWrite": st.zWrite = ReadShaderFloatValueFromTypeTree(nodes, nextSibling, reader, ref i, depth: 6); break;
                    case "culling": st.culling = ReadShaderFloatValueFromTypeTree(nodes, nextSibling, reader, ref i, depth: 6); break;
                    case "conservative": st.conservative = ReadShaderFloatValueFromTypeTree(nodes, nextSibling, reader, ref i, depth: 6); break;
                    case "offsetFactor": st.offsetFactor = ReadShaderFloatValueFromTypeTree(nodes, nextSibling, reader, ref i, depth: 6); break;
                    case "offsetUnits": st.offsetUnits = ReadShaderFloatValueFromTypeTree(nodes, nextSibling, reader, ref i, depth: 6); break;
                    case "alphaToMask": st.alphaToMask = ReadShaderFloatValueFromTypeTree(nodes, nextSibling, reader, ref i, depth: 6); break;
                    case "stencilOp": st.stencilOp = ReadStencilOpFromTypeTree(nodes, nextSibling, reader, ref i, depth: 6); break;
                    case "stencilOpFront": st.stencilOpFront = ReadStencilOpFromTypeTree(nodes, nextSibling, reader, ref i, depth: 6); break;
                    case "stencilOpBack": st.stencilOpBack = ReadStencilOpFromTypeTree(nodes, nextSibling, reader, ref i, depth: 6); break;
                    case "stencilReadMask": st.stencilReadMask = ReadShaderFloatValueFromTypeTree(nodes, nextSibling, reader, ref i, depth: 6); break;
                    case "stencilWriteMask": st.stencilWriteMask = ReadShaderFloatValueFromTypeTree(nodes, nextSibling, reader, ref i, depth: 6); break;
                    case "stencilRef": st.stencilRef = ReadShaderFloatValueFromTypeTree(nodes, nextSibling, reader, ref i, depth: 6); break;
                    case "fogStart": st.fogStart = ReadShaderFloatValueFromTypeTree(nodes, nextSibling, reader, ref i, depth: 6); break;
                    case "fogEnd": st.fogEnd = ReadShaderFloatValueFromTypeTree(nodes, nextSibling, reader, ref i, depth: 6); break;
                    case "fogDensity": st.fogDensity = ReadShaderFloatValueFromTypeTree(nodes, nextSibling, reader, ref i, depth: 6); break;
                    case "fogColor": st.fogColor = ReadShaderVectorValueFromTypeTree(nodes, nextSibling, reader, ref i, depth: 6); break;
                    case "fogMode": st.fogMode = (FogMode)TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref i, depth: 6); break;
                    case "gpuProgramID": st.gpuProgramID = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref i, depth: 6); break;
                    case "m_Tags": st.m_Tags = ReadSerializedTagMapFromTypeTree(nodes, nextSibling, reader, ref i, depth: 6); break;
                    case "m_LOD": st.m_LOD = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref i, depth: 6); break;
                    case "lighting": st.lighting = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref i, depth: 6); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref i, depth: 6); break;
                }
            }
            if (outerAlign) reader.AlignStream();
            return st;
        }

        private static SerializedProgram ReadSerializedProgramFromTypeTree(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            var prog = new SerializedProgram();
            for (int i = childStart; i < childEnd; i++)
            {
                switch (nodes[i].m_Name)
                {
                    case "m_SubPrograms":
                        prog.m_SubPrograms = TypeTreeLayoutHelper.ReadArray(
                            nodes,
                            nextSibling,
                            reader,
                            ref i,
                            elemIdx =>
                            {
                                int idx = elemIdx;
                                return ReadSerializedSubProgramFromTypeTree(nodes, nextSibling, reader, ref idx);
                            },
                            minElementBytes: 12,
                            depth: 6);
                        break;
                    case "m_PlayerSubPrograms":
                        prog.m_PlayerSubPrograms = TypeTreeLayoutHelper.ReadNestedArray(
                            nodes,
                            nextSibling,
                            reader,
                            ref i,
                            elemIdx =>
                            {
                                int idx = elemIdx;
                                return ReadSerializedPlayerSubProgramFromTypeTree(nodes, nextSibling, reader, ref idx);
                            },
                            minLeafBytes: 12,
                            depth: 6);
                        break;
                    case "m_ParameterBlobIndices":
                        prog.m_ParameterBlobIndices = TypeTreeLayoutHelper.ReadUInt32ArrayArray(nodes, nextSibling, reader, ref i, depth: 6);
                        break;
                    case "m_CommonParameters":
                        prog.m_CommonParameters = ReadSerializedProgramParametersFromTypeTree(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_SerializedKeywordStateMask":
                        prog.m_SerializedKeywordStateMask = TypeTreeLayoutHelper.ReadUInt16Array(nodes, nextSibling, reader, ref i, depth: 6);
                        break;
                    default:
                        TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref i, depth: 6);
                        break;
                }
            }
            if (outerAlign) reader.AlignStream();
            return prog;
        }

        private static SerializedSubProgram ReadSerializedSubProgramFromTypeTree(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            var sub = new SerializedSubProgram();
            ushort[]? globalKw = null;
            ushort[]? localKw = null;
            for (int i = childStart; i < childEnd; i++)
            {
                switch (nodes[i].m_Name)
                {
                    case "m_BlobIndex": sub.m_BlobIndex = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref i, depth: 7); break;
                    case "m_Channels": sub.m_Channels = ReadParserBindChannelsFromTypeTree(nodes, nextSibling, reader, ref i); break;
                    case "m_KeywordIndices": sub.m_KeywordIndices = TypeTreeLayoutHelper.ReadUInt16Array(nodes, nextSibling, reader, ref i, depth: 7); break;
                    case "m_GlobalKeywordIndices": globalKw = TypeTreeLayoutHelper.ReadUInt16Array(nodes, nextSibling, reader, ref i, depth: 7); break;
                    case "m_LocalKeywordIndices": localKw = TypeTreeLayoutHelper.ReadUInt16Array(nodes, nextSibling, reader, ref i, depth: 7); break;
                    case "m_ShaderHardwareTier": sub.m_ShaderHardwareTier = TypeTreeLayoutHelper.ReadSByte(nodes, nextSibling, reader, ref i, depth: 7); break;
                    case "m_GpuProgramType": sub.m_GpuProgramType = (ShaderGpuProgramType)TypeTreeLayoutHelper.ReadSByte(nodes, nextSibling, reader, ref i, depth: 7); break;
                    case "m_Parameters": sub.m_Parameters = ReadSerializedProgramParametersFromTypeTree(nodes, nextSibling, reader, ref i); break;
                    case "m_VectorParams": sub.m_VectorParams = ReadVectorParametersFromTypeTree(nodes, nextSibling, reader, ref i); break;
                    case "m_MatrixParams": sub.m_MatrixParams = ReadMatrixParametersFromTypeTree(nodes, nextSibling, reader, ref i); break;
                    case "m_TextureParams": sub.m_TextureParams = ReadTextureParametersFromTypeTree(nodes, nextSibling, reader, ref i); break;
                    case "m_BufferParams": sub.m_BufferParams = ReadBufferBindingsFromTypeTree(nodes, nextSibling, reader, ref i); break;
                    case "m_ConstantBuffers": sub.m_ConstantBuffers = ReadConstantBuffersFromTypeTree(nodes, nextSibling, reader, ref i); break;
                    case "m_ConstantBufferBindings": sub.m_ConstantBufferBindings = ReadBufferBindingsFromTypeTree(nodes, nextSibling, reader, ref i); break;
                    case "m_UAVParams": sub.m_UAVParams = ReadUAVParametersFromTypeTree(nodes, nextSibling, reader, ref i); break;
                    case "m_Samplers": sub.m_Samplers = ReadSamplerParametersFromTypeTree(nodes, nextSibling, reader, ref i); break;
                    case "m_ShaderRequirements": sub.m_ShaderRequirements = TypeTreeLayoutHelper.ReadInt64(nodes, nextSibling, reader, ref i, depth: 7); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref i, depth: 7); break;
                }
            }
            if (globalKw != null || localKw != null)
            {
                sub.m_GlobalKeywordIndices = globalKw ?? Array.Empty<ushort>();
                sub.m_LocalKeywordIndices = localKw ?? Array.Empty<ushort>();
                sub.m_KeywordIndices = [.. sub.m_GlobalKeywordIndices, .. sub.m_LocalKeywordIndices];
            }
            if (outerAlign) reader.AlignStream();
            return sub;
        }

        private static SerializedPlayerSubProgram ReadSerializedPlayerSubProgramFromTypeTree(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            var psp = new SerializedPlayerSubProgram();
            for (int i = childStart; i < childEnd; i++)
            {
                switch (nodes[i].m_Name)
                {
                    case "m_BlobIndex": psp.m_BlobIndex = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref i, depth: 8); break;
                    case "m_KeywordIndices": psp.m_KeywordIndices = TypeTreeLayoutHelper.ReadUInt16Array(nodes, nextSibling, reader, ref i, depth: 8); break;
                    case "m_ShaderRequirements": psp.m_ShaderRequirements = TypeTreeLayoutHelper.ReadInt64(nodes, nextSibling, reader, ref i, depth: 8); break;
                    case "m_GpuProgramType": psp.m_GpuProgramType = (ShaderGpuProgramType)TypeTreeLayoutHelper.ReadSByte(nodes, nextSibling, reader, ref i, depth: 8); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref i, depth: 8); break;
                }
            }
            if (outerAlign) reader.AlignStream();
            return psp;
        }

        private static SerializedProgramParameters ReadSerializedProgramParametersFromTypeTree(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            var pp = new SerializedProgramParameters();
            for (int i = childStart; i < childEnd; i++)
            {
                switch (nodes[i].m_Name)
                {
                    case "m_SpecializationConstantParams": pp.m_SpecializationConstantParams = ReadSpecializationConstantParamsFromTypeTree(nodes, nextSibling, reader, ref i); break;
                    case "m_VectorParams": pp.m_VectorParams = ReadVectorParametersFromTypeTree(nodes, nextSibling, reader, ref i); break;
                    case "m_MatrixParams": pp.m_MatrixParams = ReadMatrixParametersFromTypeTree(nodes, nextSibling, reader, ref i); break;
                    case "m_TextureParams": pp.m_TextureParams = ReadTextureParametersFromTypeTree(nodes, nextSibling, reader, ref i); break;
                    case "m_BufferParams": pp.m_BufferParams = ReadBufferBindingsFromTypeTree(nodes, nextSibling, reader, ref i); break;
                    case "m_ConstantBuffers": pp.m_ConstantBuffers = ReadConstantBuffersFromTypeTree(nodes, nextSibling, reader, ref i); break;
                    case "m_ConstantBufferBindings": pp.m_ConstantBufferBindings = ReadBufferBindingsFromTypeTree(nodes, nextSibling, reader, ref i); break;
                    case "m_UAVParams": pp.m_UAVParams = ReadUAVParametersFromTypeTree(nodes, nextSibling, reader, ref i); break;
                    case "m_Samplers": pp.m_Samplers = ReadSamplerParametersFromTypeTree(nodes, nextSibling, reader, ref i); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref i, depth: 8); break;
                }
            }
            if (outerAlign) reader.AlignStream();
            return pp;
        }

        private static (int NameIndex, ShaderResourceBinding Binding)[] ReadSpecializationConstantParamsFromTypeTree(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index) =>
            TypeTreeLayoutHelper.ReadArray(
                nodes,
                nextSibling,
                reader,
                ref index,
                elemIdx =>
                {
                    bool eAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]);
                    int cStart = elemIdx + 1;
                    int cEnd = nextSibling[elemIdx];
                    int nameIndex = 0;
                    ShaderResourceBinding binding = default;
                    for (int c = cStart; c < cEnd; c++)
                    {
                        switch (nodes[c].m_Name)
                        {
                            case "first":
                            case "m_NameIndex":
                                nameIndex = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth: 9);
                                break;
                            case "second":
                            case "m_Binding":
                            case "m_Index":
                                binding = ReadShaderResourceBindingFromTypeTree(nodes, nextSibling, reader, ref c, depth: 9);
                                break;
                            default:
                                TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 9);
                                break;
                        }
                    }
                    if (eAlign) reader.AlignStream();
                    return (nameIndex, binding);
                },
                minElementBytes: 8,
                depth: 8);

        private static ParserBindChannels ReadParserBindChannelsFromTypeTree(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            var pbc = new ParserBindChannels();
            for (int i = childStart; i < childEnd; i++)
            {
                switch (nodes[i].m_Name)
                {
                    case "m_Channels":
                        pbc.m_Channels = TypeTreeLayoutHelper.ReadArray(
                            nodes,
                            nextSibling,
                            reader,
                            ref i,
                            elemIdx =>
                            {
                                bool eAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]);
                                int cStart = elemIdx + 1;
                                int cEnd = nextSibling[elemIdx];
                                var ch = new ShaderBindChannel();
                                for (int c = cStart; c < cEnd; c++)
                                {
                                    switch (nodes[c].m_Name)
                                    {
                                        case "source": ch.source = TypeTreeLayoutHelper.ReadSByte(nodes, nextSibling, reader, ref c, depth: 9); break;
                                        case "target": ch.target = TypeTreeLayoutHelper.ReadSByte(nodes, nextSibling, reader, ref c, depth: 9); break;
                                        default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 9); break;
                                    }
                                }
                                if (eAlign) reader.AlignStream();
                                return ch;
                            },
                            minElementBytes: 2,
                            depth: 8);
                        break;
                    case "m_SourceMap":
                        pbc.m_SourceMap = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref i, depth: 8);
                        break;
                    default:
                        TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref i, depth: 8);
                        break;
                }
            }
            if (outerAlign) reader.AlignStream();
            return pbc;
        }

        private static VectorParameter[] ReadVectorParametersFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index) =>
            TypeTreeLayoutHelper.ReadArray(
                nodes,
                nextSibling,
                reader,
                ref index,
                elemIdx =>
                {
                    bool eAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]);
                    int cStart = elemIdx + 1;
                    int cEnd = nextSibling[elemIdx];
                    var vp = new VectorParameter();
                    for (int c = cStart; c < cEnd; c++)
                    {
                        switch (nodes[c].m_Name)
                        {
                            case "m_NameIndex": vp.m_NameIndex = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth: 9); break;
                            case "m_Index": vp.m_Index = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth: 9); break;
                            case "m_ArraySize": vp.m_ArraySize = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth: 9); break;
                            case "m_IndexInCB": vp.m_IndexInCB = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth: 9); break;
                            case "m_Type": vp.m_Type = TypeTreeLayoutHelper.ReadSByte(nodes, nextSibling, reader, ref c, depth: 9); break;
                            case "m_Dim": vp.m_Dim = TypeTreeLayoutHelper.ReadSByte(nodes, nextSibling, reader, ref c, depth: 9); break;
                            default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 9); break;
                        }
                    }
                    if (eAlign) reader.AlignStream();
                    return vp;
                },
                minElementBytes: 12,
                depth: 8);

        private static MatrixParameter[] ReadMatrixParametersFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index) =>
            TypeTreeLayoutHelper.ReadArray(
                nodes,
                nextSibling,
                reader,
                ref index,
                elemIdx =>
                {
                    bool eAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]);
                    int cStart = elemIdx + 1;
                    int cEnd = nextSibling[elemIdx];
                    var mp = new MatrixParameter();
                    for (int c = cStart; c < cEnd; c++)
                    {
                        switch (nodes[c].m_Name)
                        {
                            case "m_NameIndex": mp.m_NameIndex = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth: 9); break;
                            case "m_Index": mp.m_Index = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth: 9); break;
                            case "m_ArraySize": mp.m_ArraySize = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth: 9); break;
                            case "m_IndexInCB": mp.m_IndexInCB = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth: 9); break;
                            case "m_Type": mp.m_Type = TypeTreeLayoutHelper.ReadSByte(nodes, nextSibling, reader, ref c, depth: 9); break;
                            case "m_RowCount": mp.m_RowCount = TypeTreeLayoutHelper.ReadSByte(nodes, nextSibling, reader, ref c, depth: 9); break;
                            default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 9); break;
                        }
                    }
                    if (eAlign) reader.AlignStream();
                    return mp;
                },
                minElementBytes: 12,
                depth: 8);

        private static StructParameter[] ReadStructParametersFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index) =>
            TypeTreeLayoutHelper.ReadArray(
                nodes,
                nextSibling,
                reader,
                ref index,
                elemIdx =>
                {
                    bool eAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]);
                    int cStart = elemIdx + 1;
                    int cEnd = nextSibling[elemIdx];
                    var sp = new StructParameter();
                    for (int c = cStart; c < cEnd; c++)
                    {
                        switch (nodes[c].m_Name)
                        {
                            case "m_NameIndex": sp.m_NameIndex = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth: 10); break;
                            case "m_Index": sp.m_Index = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth: 10); break;
                            case "m_ArraySize": sp.m_ArraySize = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth: 10); break;
                            case "m_StructSize": sp.m_StructSize = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth: 10); break;
                            case "m_IndexInCB": sp.m_IndexInCB = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth: 10); break;
                            case "m_VectorParams": sp.m_VectorParams = ReadVectorParametersFromTypeTree(nodes, nextSibling, reader, ref c); break;
                            case "m_MatrixParams": sp.m_MatrixParams = ReadMatrixParametersFromTypeTree(nodes, nextSibling, reader, ref c); break;
                            default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 10); break;
                        }
                    }
                    if (eAlign) reader.AlignStream();
                    return sp;
                },
                minElementBytes: 16,
                depth: 9);

        private static ShaderResourceBinding ReadShaderResourceBindingFromTypeTree(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            int depth)
        {
            if (!TypeTreeHelper.IsClassNode(nodes, index))
            {
                uint slot = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref index, depth);
                return new ShaderResourceBinding(0, slot, 0);
            }

            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            uint encoded = 0, slotVal = 0, extra = 0;
            int ord = 0;
            for (int i = childStart; i < childEnd; i++)
            {
                uint v = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref i, depth + 1);
                if (ord == 0) encoded = v;
                else if (ord == 1) slotVal = v;
                else if (ord == 2) extra = v;
                ord++;
            }
            if (outerAlign) reader.AlignStream();
            return new ShaderResourceBinding(encoded, slotVal, extra);
        }

        private static TextureParameter[] ReadTextureParametersFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index) =>
            TypeTreeLayoutHelper.ReadArray(
                nodes,
                nextSibling,
                reader,
                ref index,
                elemIdx =>
                {
                    bool eAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]);
                    int cStart = elemIdx + 1;
                    int cEnd = nextSibling[elemIdx];
                    var tp = new TextureParameter();
                    for (int c = cStart; c < cEnd; c++)
                    {
                        switch (nodes[c].m_Name)
                        {
                            case "m_NameIndex": tp.m_NameIndex = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth: 9); break;
                            case "m_Index":
                                tp.m_Binding = ReadShaderResourceBindingFromTypeTree(nodes, nextSibling, reader, ref c, depth: 9);
                                tp.m_Index = unchecked((int)tp.m_Binding.Slot);
                                break;
                            case "m_SamplerIndex":
                                tp.m_SamplerBinding = ReadShaderResourceBindingFromTypeTree(nodes, nextSibling, reader, ref c, depth: 9);
                                tp.m_SamplerIndex = unchecked((int)tp.m_SamplerBinding.Slot);
                                break;
                            case "m_MultiSampled": tp.m_MultiSampled = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref c, depth: 9); break;
                            case "m_Dim": tp.m_Dim = TypeTreeLayoutHelper.ReadSByte(nodes, nextSibling, reader, ref c, depth: 9); break;
                            default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 9); break;
                        }
                    }
                    if (eAlign) reader.AlignStream();
                    return tp;
                },
                minElementBytes: 12,
                depth: 8);

        private static BufferBinding[] ReadBufferBindingsFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index) =>
            TypeTreeLayoutHelper.ReadArray(
                nodes,
                nextSibling,
                reader,
                ref index,
                elemIdx =>
                {
                    bool eAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]);
                    int cStart = elemIdx + 1;
                    int cEnd = nextSibling[elemIdx];
                    var bb = new BufferBinding();
                    for (int c = cStart; c < cEnd; c++)
                    {
                        switch (nodes[c].m_Name)
                        {
                            case "m_NameIndex": bb.m_NameIndex = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth: 9); break;
                            case "m_Index":
                                bb.m_Binding = ReadShaderResourceBindingFromTypeTree(nodes, nextSibling, reader, ref c, depth: 9);
                                bb.m_Index = unchecked((int)bb.m_Binding.Slot);
                                break;
                            case "m_ArraySize": bb.m_ArraySize = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth: 9); break;
                            case "m_ResourceType": bb.m_ResourceType = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth: 9); break;
                            default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 9); break;
                        }
                    }
                    if (eAlign) reader.AlignStream();
                    return bb;
                },
                minElementBytes: 8,
                depth: 8);

        private static ConstantBuffer[] ReadConstantBuffersFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index) =>
            TypeTreeLayoutHelper.ReadArray(
                nodes,
                nextSibling,
                reader,
                ref index,
                elemIdx =>
                {
                    bool eAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]);
                    int cStart = elemIdx + 1;
                    int cEnd = nextSibling[elemIdx];
                    var cb = new ConstantBuffer();
                    for (int c = cStart; c < cEnd; c++)
                    {
                        switch (nodes[c].m_Name)
                        {
                            case "m_NameIndex": cb.m_NameIndex = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth: 9); break;
                            case "m_MatrixParams": cb.m_MatrixParams = ReadMatrixParametersFromTypeTree(nodes, nextSibling, reader, ref c); break;
                            case "m_VectorParams": cb.m_VectorParams = ReadVectorParametersFromTypeTree(nodes, nextSibling, reader, ref c); break;
                            case "m_StructParams": cb.m_StructParams = ReadStructParametersFromTypeTree(nodes, nextSibling, reader, ref c); break;
                            case "m_Size": cb.m_Size = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth: 9); break;
                            case "m_TotalParameterCount": cb.m_TotalParameterCount = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth: 9); break;
                            case "m_IsPartialCB": cb.m_IsPartialCB = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref c, depth: 9); break;
                            default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 9); break;
                        }
                    }
                    if (eAlign) reader.AlignStream();
                    return cb;
                },
                minElementBytes: 16,
                depth: 8);

        private static UAVParameter[] ReadUAVParametersFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index) =>
            TypeTreeLayoutHelper.ReadArray(
                nodes,
                nextSibling,
                reader,
                ref index,
                elemIdx =>
                {
                    bool eAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]);
                    int cStart = elemIdx + 1;
                    int cEnd = nextSibling[elemIdx];
                    var uav = new UAVParameter();
                    for (int c = cStart; c < cEnd; c++)
                    {
                        switch (nodes[c].m_Name)
                        {
                            case "m_NameIndex": uav.m_NameIndex = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth: 9); break;
                            case "m_Index":
                                uav.m_Binding = ReadShaderResourceBindingFromTypeTree(nodes, nextSibling, reader, ref c, depth: 9);
                                uav.m_Index = unchecked((int)uav.m_Binding.Slot);
                                break;
                            case "m_OriginalIndex":
                                uav.m_OriginalBinding = ReadShaderResourceBindingFromTypeTree(nodes, nextSibling, reader, ref c, depth: 9);
                                uav.m_OriginalIndex = unchecked((int)uav.m_OriginalBinding.Slot);
                                break;
                            default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 9); break;
                        }
                    }
                    if (eAlign) reader.AlignStream();
                    return uav;
                },
                minElementBytes: 12,
                depth: 8);

        private static SamplerParameter[] ReadSamplerParametersFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index) =>
            TypeTreeLayoutHelper.ReadArray(
                nodes,
                nextSibling,
                reader,
                ref index,
                elemIdx =>
                {
                    bool eAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]);
                    int cStart = elemIdx + 1;
                    int cEnd = nextSibling[elemIdx];
                    var sp = new SamplerParameter();
                    for (int c = cStart; c < cEnd; c++)
                    {
                        switch (nodes[c].m_Name)
                        {
                            case "sampler": sp.sampler = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 9); break;
                            case "bindPoint":
                                sp.m_Binding = ReadShaderResourceBindingFromTypeTree(nodes, nextSibling, reader, ref c, depth: 9);
                                sp.bindPoint = unchecked((int)sp.m_Binding.Slot);
                                break;
                            default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 9); break;
                        }
                    }
                    if (eAlign) reader.AlignStream();
                    return sp;
                },
                minElementBytes: 8,
                depth: 8);
    }

    public sealed class SerializedPackageRequirement
    {
        public string name;
        public string version;
        public sbyte status;

        public SerializedPackageRequirement(BinaryReader reader)
        {
            name = reader.ReadAlignedStringInterned(SessionStringCategory.General);
            version = reader.ReadAlignedStringInterned(SessionStringCategory.General);
            status = reader.ReadSByte();
            reader.AlignStream();
        }
    }

    public sealed class SerializedPackageRequirements
    {
        public SerializedPackageRequirement[] m_Requirements;
        public string m_StatusMessage;
        public sbyte m_CombinedStatus;

        public SerializedPackageRequirements(BinaryReader reader)
        {
            int numRequirements = reader.ReadInt32();
            reader.CheckArrayLength(numRequirements);
            m_Requirements = new SerializedPackageRequirement[numRequirements];
            for (int i = 0; i < numRequirements; i++)
            {
                m_Requirements[i] = new SerializedPackageRequirement(reader);
            }
            m_StatusMessage = reader.ReadAlignedStringInterned(SessionStringCategory.General);
            m_CombinedStatus = reader.ReadSByte();
            reader.AlignStream();
        }
    }
}

