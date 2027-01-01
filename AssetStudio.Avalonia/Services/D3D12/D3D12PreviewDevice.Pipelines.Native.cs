using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice
{
    [StructLayout(LayoutKind.Sequential)]
    private struct ShaderCode
    {
        public byte* Data;
        public nuint Size;

        public ShaderCode(byte* data, byte[]? bytes)
        {
            Data = data;
            Size = (nuint)(bytes?.Length ?? 0);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StreamOutput
    {
        public nint Declarations;
        public int EntryCount;
        public nint Strides;
        public int StrideCount, RasterizedStream;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlendTarget
    {
        public int Enabled, LogicEnabled, Source, Destination, Operation;
        public int SourceAlpha, DestinationAlpha, AlphaOperation, LogicOperation;
        public byte Mask;
    }

    [InlineArray(8)]
    private struct BlendArray
    {
        private BlendTarget _first;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RasterState
    {
        public int Fill, Cull, FrontCounterClockwise, Bias;
        public float BiasClamp, SlopeScale;
        public int DepthClip, Multisample, LineAA, ForcedSamples, Conservative;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StencilFace
    {
        public int Fail, DepthFail, Pass, Function;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DepthState
    {
        public int Enable, Write, Function, StencilEnable;
        public byte ReadMask, WriteMask;
        public StencilFace Front, Back;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InputElement
    {
        public nint Semantic;
        public int Index, Format, Stream, Offset, Classification, StepRate;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LayoutDesc
    {
        public InputElement* Elements;
        public int Count;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GraphicsStateDesc
    {
        public nint Root;
        public ShaderCode Vertex, Pixel, Domain, Hull, Geometry;
        public StreamOutput Output;
        public int AlphaToCoverage, IndependentBlend;
        public BlendArray Blends;
        public uint SampleMask;
        public RasterState Raster;
        public DepthState Depth;
        public LayoutDesc Layout;
        public int StripCut, Topology, ColorCount;
        public fixed int Formats[8];
        public int DepthFormat, Samples, Quality, NodeMask;
        public ShaderCode Cached;
        public int Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ComputeStateDesc
    {
        public nint Root;
        public ShaderCode Code;
        public int NodeMask;
        public ShaderCode Cached;
        public int Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RootTable
    {
        public int Count;
        public void* Ranges;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RootConstants
    {
        public int Register, Space, Num32BitValues;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RootDescriptor
    {
        public int Register, Space, Flags;
    }

    [StructLayout(LayoutKind.Explicit, Size = 32)]
    private struct RootParameter
    {
        [FieldOffset(0)] public int Type;
        [FieldOffset(8)] public RootTable Table;
        [FieldOffset(8)] public RootConstants Constants;
        [FieldOffset(8)] public RootDescriptor Descriptor;
        [FieldOffset(24)] public int Visibility;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StaticSamplerDesc
    {
        public int Filter, U, V, W;
        public float Bias;
        public int Anisotropy, Comparison, BorderColor;
        public float MinLod, MaxLod;
        public int Register, Space, Visibility;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RootSignatureDesc
    {
        public int Count;
        public RootParameter* Parameters;
        public int Samplers;
        public StaticSamplerDesc* StaticSamplers;
        public int Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VersionedSignature
    {
        public int Version;
        public RootSignatureDesc Description;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ConstantView
    {
        public ulong Address;
        public uint Size;
    }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct ReadView
    {
        [FieldOffset(0)] public int Format;
        [FieldOffset(4)] public int Dimension;
        [FieldOffset(8)] public int Components;
        [FieldOffset(16)] public int Mip;
        [FieldOffset(20)] public int Levels;
        [FieldOffset(24)] public uint Elements;
        [FieldOffset(28)] public int Stride;
        [FieldOffset(32)] public int Raw;
        [FieldOffset(28)] public int SliceCount;
        [FieldOffset(20)] public int MultisampleSliceCount;
    }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct WriteView
    {
        [FieldOffset(0)] public int Format;
        [FieldOffset(4)] public int Dimension;
        [FieldOffset(8)] public int Mip;
        [FieldOffset(16)] public uint Elements;
        [FieldOffset(20)] public int Stride;
        [FieldOffset(32)] public int Raw;
        [FieldOffset(16)] public int SliceCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SamplerState
    {
        public int Filter, U, V, W;
        public float Bias;
        public int Anisotropy, Comparison;
        public fixed float BorderColor[4];
        public float MinLod, MaxLod;
    }

    internal static (int Graphics, int Compute, int Parameter, int Signature, int Input,
        int Read, int Write, int Sampler) PipelineAbi() =>
        (sizeof(GraphicsStateDesc), sizeof(ComputeStateDesc), sizeof(RootParameter),
        sizeof(RootSignatureDesc), sizeof(InputElement), sizeof(ReadView), sizeof(WriteView), sizeof(SamplerState));

    [DllImport("d3d12.dll", ExactSpelling = true)]
    private static extern int D3D12SerializeRootSignature(RootSignatureDesc* signature, int version, nint* blob, nint* error);

    [DllImport("d3d12.dll", ExactSpelling = true)]
    private static extern int D3D12SerializeVersionedRootSignature(VersionedSignature* signature, nint* blob, nint* error);
}
