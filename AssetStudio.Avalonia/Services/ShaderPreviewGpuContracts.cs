using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Texture2DDecoder;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

public enum ShaderPreviewBackendKind
{
    Direct3D11,
    OpenGL,
    Vulkan,
    Direct3D12,
    Metal
}

internal enum PreviewShaderIrFormat
{
    Dxbc,
    Dxil,
    SpirV,
    GlslCore,
    GlslEs,
    MetalSource,
    MetalAir
}

internal enum PreviewSpecializationConstantType : byte
{
    Bool = 0,
    Int32 = 1,
    UInt32 = 2,
    Float32 = 3,
    Int64 = 4,
    UInt64 = 5,
    Float64 = 6
}

internal readonly record struct PreviewSpecializationConstantMetadata(
    uint ConstantId,
    PreviewSpecializationConstantType Type,
    uint ByteSize,
    ulong DefaultRawBits,
    string Name = "");

[Union]
internal readonly struct PreviewSpecializationConstantValue : IUnion, IEquatable<PreviewSpecializationConstantValue>
{
    private const byte TagNone = 0;
    private const byte TagBool = (byte)PreviewSpecializationConstantType.Bool + 1;
    private const byte TagInt32 = (byte)PreviewSpecializationConstantType.Int32 + 1;
    private const byte TagUInt32 = (byte)PreviewSpecializationConstantType.UInt32 + 1;
    private const byte TagFloat32 = (byte)PreviewSpecializationConstantType.Float32 + 1;
    private const byte TagInt64 = (byte)PreviewSpecializationConstantType.Int64 + 1;
    private const byte TagUInt64 = (byte)PreviewSpecializationConstantType.UInt64 + 1;
    private const byte TagFloat64 = (byte)PreviewSpecializationConstantType.Float64 + 1;

    private readonly ulong _rawBits;
    private readonly byte _type;

    public PreviewSpecializationConstantValue(bool value)
    {
        _type = TagBool;
        _rawBits = value ? 1UL : 0UL;
    }

    public PreviewSpecializationConstantValue(int value)
    {
        _type = TagInt32;
        _rawBits = unchecked((uint)value);
    }

    public PreviewSpecializationConstantValue(uint value)
    {
        _type = TagUInt32;
        _rawBits = value;
    }

    public PreviewSpecializationConstantValue(float value)
    {
        _type = TagFloat32;
        _rawBits = BitConverter.SingleToUInt32Bits(value);
    }

    public PreviewSpecializationConstantValue(long value)
    {
        _type = TagInt64;
        _rawBits = unchecked((ulong)value);
    }

    public PreviewSpecializationConstantValue(ulong value)
    {
        _type = TagUInt64;
        _rawBits = value;
    }

    public PreviewSpecializationConstantValue(double value)
    {
        _type = TagFloat64;
        _rawBits = BitConverter.DoubleToUInt64Bits(value);
    }

    public bool HasValue => _type != TagNone;

    public object? Value => _type switch
    {
        TagBool => _rawBits != 0,
        TagInt32 => unchecked((int)(uint)_rawBits),
        TagUInt32 => unchecked((uint)_rawBits),
        TagFloat32 => BitConverter.UInt32BitsToSingle(unchecked((uint)_rawBits)),
        TagInt64 => unchecked((long)_rawBits),
        TagUInt64 => _rawBits,
        TagFloat64 => BitConverter.UInt64BitsToDouble(_rawBits),
        _ => null
    };

    public PreviewSpecializationConstantType Type =>
        _type == TagNone ? PreviewSpecializationConstantType.Bool : (PreviewSpecializationConstantType)(_type - 1);

    public ulong RawBits => _rawBits;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetValue(out bool value)
    {
        if (_type == TagBool)
        {
            value = _rawBits != 0;
            return true;
        }
        value = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetValue(out int value)
    {
        if (_type == TagInt32)
        {
            value = unchecked((int)(uint)_rawBits);
            return true;
        }
        value = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetValue(out uint value)
    {
        if (_type == TagUInt32)
        {
            value = unchecked((uint)_rawBits);
            return true;
        }
        value = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetValue(out float value)
    {
        if (_type == TagFloat32)
        {
            value = BitConverter.UInt32BitsToSingle(unchecked((uint)_rawBits));
            return true;
        }
        value = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetValue(out long value)
    {
        if (_type == TagInt64)
        {
            value = unchecked((long)_rawBits);
            return true;
        }
        value = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetValue(out ulong value)
    {
        if (_type == TagUInt64)
        {
            value = _rawBits;
            return true;
        }
        value = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetValue(out double value)
    {
        if (_type == TagFloat64)
        {
            value = BitConverter.UInt64BitsToDouble(_rawBits);
            return true;
        }
        value = default;
        return false;
    }

    internal static PreviewSpecializationConstantValue FromRaw(PreviewSpecializationConstantType type, ulong rawBits) => type switch
    {
        PreviewSpecializationConstantType.Bool => new(rawBits != 0),
        PreviewSpecializationConstantType.Int32 => new(unchecked((int)(uint)rawBits)),
        PreviewSpecializationConstantType.UInt32 => new(unchecked((uint)rawBits)),
        PreviewSpecializationConstantType.Float32 => new(BitConverter.UInt32BitsToSingle(unchecked((uint)rawBits))),
        PreviewSpecializationConstantType.Int64 => new(unchecked((long)rawBits)),
        PreviewSpecializationConstantType.UInt64 => new(rawBits),
        PreviewSpecializationConstantType.Float64 => new(BitConverter.UInt64BitsToDouble(rawBits)),
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unsupported specialization constant type.")
    };

    public bool Equals(PreviewSpecializationConstantValue other) =>
        _type == other._type && _rawBits == other._rawBits;

    public override bool Equals(object? obj) =>
        obj is PreviewSpecializationConstantValue other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(_type, _rawBits);

    public override string ToString() => _type switch
    {
        TagBool => (_rawBits != 0).ToString(),
        TagInt32 => unchecked((int)(uint)_rawBits).ToString(CultureInfo.InvariantCulture),
        TagUInt32 => unchecked((uint)_rawBits).ToString(CultureInfo.InvariantCulture),
        TagFloat32 => BitConverter.UInt32BitsToSingle(unchecked((uint)_rawBits)).ToString(CultureInfo.InvariantCulture),
        TagInt64 => unchecked((long)_rawBits).ToString(CultureInfo.InvariantCulture),
        TagUInt64 => _rawBits.ToString(CultureInfo.InvariantCulture),
        TagFloat64 => BitConverter.UInt64BitsToDouble(_rawBits).ToString(CultureInfo.InvariantCulture),
        _ => string.Empty
    };

    public static bool operator ==(PreviewSpecializationConstantValue left, PreviewSpecializationConstantValue right) =>
        left.Equals(right);

    public static bool operator !=(PreviewSpecializationConstantValue left, PreviewSpecializationConstantValue right) =>
        !left.Equals(right);
}

internal readonly record struct PreviewSpecializationConstantOverride
{
    public PreviewSpecializationConstantOverride(
        uint ConstantId,
        PreviewSpecializationConstantValue OverrideValue)
    {
        this.ConstantId = ConstantId;
        this.OverrideValue = OverrideValue;
    }

    public PreviewSpecializationConstantOverride(
        uint ConstantId,
        PreviewSpecializationConstantType Type,
        ulong RawBits)
    {
        this.ConstantId = ConstantId;
        OverrideValue = PreviewSpecializationConstantValue.FromRaw(Type, RawBits);
    }

    public uint ConstantId { get; init; }
    public PreviewSpecializationConstantValue OverrideValue { get; init; }
    public PreviewSpecializationConstantType Type => OverrideValue.Type;
    public ulong RawBits => OverrideValue.RawBits;

    public void Deconstruct(
        out uint ConstantId,
        out PreviewSpecializationConstantType Type,
        out ulong RawBits)
    {
        ConstantId = this.ConstantId;
        Type = this.Type;
        RawBits = this.RawBits;
    }

    internal static PreviewSpecializationConstantOverride FromBool(uint constantId, bool value) =>
        new(constantId, new PreviewSpecializationConstantValue(value));

    internal static PreviewSpecializationConstantOverride FromInt32(uint constantId, int value) =>
        new(constantId, new PreviewSpecializationConstantValue(value));

    internal static PreviewSpecializationConstantOverride FromUInt32(uint constantId, uint value) =>
        new(constantId, new PreviewSpecializationConstantValue(value));

    internal static PreviewSpecializationConstantOverride FromFloat(uint constantId, float value) =>
        new(constantId, new PreviewSpecializationConstantValue(value));

    internal static PreviewSpecializationConstantOverride FromInt64(uint constantId, long value) =>
        new(constantId, new PreviewSpecializationConstantValue(value));

    internal static PreviewSpecializationConstantOverride FromUInt64(uint constantId, ulong value) =>
        new(constantId, new PreviewSpecializationConstantValue(value));

    internal static PreviewSpecializationConstantOverride FromDouble(uint constantId, double value) =>
        new(constantId, new PreviewSpecializationConstantValue(value));
}

internal sealed record PreviewNativeShaderStage(
    PreviewShaderIrFormat IrFormat,
    byte[] Bytecode,
    string EntryPoint = "main",
    int RuntimeTextureCount = 0,
    IReadOnlyList<PreviewSpecializationConstantOverride>? SpecializationConstants = null)
{
    public bool IsEngineInternal { get; init; }
}

internal enum PreviewVertexAttributeFormat
{
    Float,
    UInt32,
    Unorm8
}

internal enum PreviewVertexLayoutKind
{
    Monolithic240 = 0,
    SplitCompact64 = 1,
    SplitExtended240 = 2,
    SplitDepth20 = 3
}

internal readonly record struct GpuVertexStreamBinding(
    GpuBufferHandle Buffer,
    int Stride,
    int Offset = 0);

internal enum PreviewTextureFormat
{
    Rgba32Float,
    Rgba16Float,
    Rgba8Unorm,
    Rg16Float,
    Depth32Float,
    R32Float,
    Depth24Stencil8,
    Rg8Unorm,
    R16Float,
    R16Unorm,
    R8Unorm,
    A8Unorm,
    Bc1Unorm,
    Bc3Unorm,
    Bc4Unorm,
    Bc5Unorm,
    B5G6R5Unorm,
    Bgra8Unorm,
    Bc6hUf16,
    Bc7Unorm,
    B4G4R4A4Unorm,
    R11G11B10Float,
    Bc2Unorm,
    Etc2Rgb8Unorm,
    Etc2Rgb8A1Unorm,
    Etc2Rgba8Unorm,
    EacR11Unorm,
    EacR11Snorm,
    EacRg11Unorm,
    EacRg11Snorm,
    Astc4x4Unorm,
    Astc5x5Unorm,
    Astc6x6Unorm,
    Astc8x8Unorm,
    Astc10x10Unorm,
    Astc12x12Unorm
}

internal static class PreviewTextureFormatInfo
{
    internal static bool IsUncompressedHighPrecisionFormat(PreviewTextureFormat format) =>
        format is PreviewTextureFormat.Rgba32Float
            or PreviewTextureFormat.R32Float
            or PreviewTextureFormat.Rgba16Float
            or PreviewTextureFormat.Rg16Float
            or PreviewTextureFormat.R16Float
            or PreviewTextureFormat.R16Unorm
            or PreviewTextureFormat.R11G11B10Float;

    internal static int GetBytesPerBlock(PreviewTextureFormat format) => format switch
    {
        PreviewTextureFormat.Rgba32Float => 16,
        PreviewTextureFormat.Rgba16Float => 8,
        PreviewTextureFormat.R11G11B10Float => 4,
        PreviewTextureFormat.Rgba8Unorm => 4,
        PreviewTextureFormat.Rg16Float => 4,
        PreviewTextureFormat.Depth32Float => 4,
        PreviewTextureFormat.R32Float => 4,
        PreviewTextureFormat.Depth24Stencil8 => 4,
        PreviewTextureFormat.Rg8Unorm => 2,
        PreviewTextureFormat.R16Float => 2,
        PreviewTextureFormat.R16Unorm => 2,
        PreviewTextureFormat.R8Unorm => 1,
        PreviewTextureFormat.A8Unorm => 1,
        PreviewTextureFormat.Bc1Unorm => 8,
        PreviewTextureFormat.Bc2Unorm => 16,
        PreviewTextureFormat.Bc3Unorm => 16,
        PreviewTextureFormat.Bc4Unorm => 8,
        PreviewTextureFormat.Bc5Unorm => 16,
        PreviewTextureFormat.B5G6R5Unorm => 2,
        PreviewTextureFormat.Bgra8Unorm => 4,
        PreviewTextureFormat.Bc6hUf16 => 16,
        PreviewTextureFormat.Bc7Unorm => 16,
        PreviewTextureFormat.B4G4R4A4Unorm => 2,
        PreviewTextureFormat.Etc2Rgb8Unorm => 8,
        PreviewTextureFormat.Etc2Rgb8A1Unorm => 8,
        PreviewTextureFormat.Etc2Rgba8Unorm => 16,
        PreviewTextureFormat.EacR11Unorm => 8,
        PreviewTextureFormat.EacR11Snorm => 8,
        PreviewTextureFormat.EacRg11Unorm => 16,
        PreviewTextureFormat.EacRg11Snorm => 16,
        PreviewTextureFormat.Astc4x4Unorm => 16,
        PreviewTextureFormat.Astc5x5Unorm => 16,
        PreviewTextureFormat.Astc6x6Unorm => 16,
        PreviewTextureFormat.Astc8x8Unorm => 16,
        PreviewTextureFormat.Astc10x10Unorm => 16,
        PreviewTextureFormat.Astc12x12Unorm => 16,
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unknown preview texture format.")
    };

    internal static int GetBlockWidth(PreviewTextureFormat format) => format switch
    {
        PreviewTextureFormat.Astc5x5Unorm => 5,
        PreviewTextureFormat.Astc6x6Unorm => 6,
        PreviewTextureFormat.Astc8x8Unorm => 8,
        PreviewTextureFormat.Astc10x10Unorm => 10,
        PreviewTextureFormat.Astc12x12Unorm => 12,
        _ => IsBlockCompressed(format) ? 4 : 1
    };

    internal static int GetBlockHeight(PreviewTextureFormat format) => GetBlockWidth(format);

    internal static int ComputeCompressedSliceBytes(PreviewTextureFormat format, int width, int height)
    {
        int bw = GetBlockWidth(format);
        int bh = GetBlockHeight(format);
        int cols = (width + bw - 1) / bw;
        int rows = (height + bh - 1) / bh;
        return checked(cols * rows * GetBytesPerBlock(format));
    }

    internal static bool IsBlockCompressed(PreviewTextureFormat format) => format is
        PreviewTextureFormat.Bc1Unorm or
        PreviewTextureFormat.Bc2Unorm or
        PreviewTextureFormat.Bc3Unorm or
        PreviewTextureFormat.Bc4Unorm or
        PreviewTextureFormat.Bc5Unorm or
        PreviewTextureFormat.Bc6hUf16 or
        PreviewTextureFormat.Bc7Unorm or
        PreviewTextureFormat.Etc2Rgb8Unorm or
        PreviewTextureFormat.Etc2Rgb8A1Unorm or
        PreviewTextureFormat.Etc2Rgba8Unorm or
        PreviewTextureFormat.EacR11Unorm or
        PreviewTextureFormat.EacR11Snorm or
        PreviewTextureFormat.EacRg11Unorm or
        PreviewTextureFormat.EacRg11Snorm or
        PreviewTextureFormat.Astc4x4Unorm or
        PreviewTextureFormat.Astc5x5Unorm or
        PreviewTextureFormat.Astc6x6Unorm or
        PreviewTextureFormat.Astc8x8Unorm or
        PreviewTextureFormat.Astc10x10Unorm or
        PreviewTextureFormat.Astc12x12Unorm;

    internal static bool IsEtc2OrEac(PreviewTextureFormat format) => format is
        PreviewTextureFormat.Etc2Rgb8Unorm or
        PreviewTextureFormat.Etc2Rgb8A1Unorm or
        PreviewTextureFormat.Etc2Rgba8Unorm or
        PreviewTextureFormat.EacR11Unorm or
        PreviewTextureFormat.EacR11Snorm or
        PreviewTextureFormat.EacRg11Unorm or
        PreviewTextureFormat.EacRg11Snorm;

    internal static bool IsEac(PreviewTextureFormat format) => format is
        PreviewTextureFormat.EacR11Unorm or
        PreviewTextureFormat.EacR11Snorm or
        PreviewTextureFormat.EacRg11Unorm or
        PreviewTextureFormat.EacRg11Snorm;

    internal static bool IsAstcLdr(PreviewTextureFormat format) => format is
        PreviewTextureFormat.Astc4x4Unorm or
        PreviewTextureFormat.Astc5x5Unorm or
        PreviewTextureFormat.Astc6x6Unorm or
        PreviewTextureFormat.Astc8x8Unorm or
        PreviewTextureFormat.Astc10x10Unorm or
        PreviewTextureFormat.Astc12x12Unorm;

    internal static void DecodeCompressedSliceToBgra8(
        PreviewTextureFormat format,
        ReadOnlySpan<byte> compressed,
        int width,
        int height,
        Span<byte> bgraOut)
    {
        bool ok = format switch
        {
            PreviewTextureFormat.Bc1Unorm => TextureDecoder.DecodeDXT1(compressed, width, height, bgraOut),
            PreviewTextureFormat.Bc2Unorm => TextureDecoder.DecodeDXT3(compressed, width, height, bgraOut),
            PreviewTextureFormat.Bc3Unorm => TextureDecoder.DecodeDXT5(compressed, width, height, bgraOut),
            PreviewTextureFormat.Bc4Unorm => TextureDecoder.DecodeBC4(compressed, width, height, bgraOut),
            PreviewTextureFormat.Bc5Unorm => TextureDecoder.DecodeBC5(compressed, width, height, bgraOut),
            PreviewTextureFormat.Bc6hUf16 => TextureDecoder.DecodeBC6(compressed, width, height, bgraOut),
            PreviewTextureFormat.Bc7Unorm => TextureDecoder.DecodeBC7(compressed, width, height, bgraOut),
            PreviewTextureFormat.Etc2Rgb8Unorm => TextureDecoder.DecodeETC2(compressed, width, height, bgraOut),
            PreviewTextureFormat.Etc2Rgb8A1Unorm => TextureDecoder.DecodeETC2A1(compressed, width, height, bgraOut),
            PreviewTextureFormat.Etc2Rgba8Unorm => TextureDecoder.DecodeETC2A8(compressed, width, height, bgraOut),
            PreviewTextureFormat.EacR11Unorm => TextureDecoder.DecodeEACR(compressed, width, height, bgraOut),
            PreviewTextureFormat.EacR11Snorm => TextureDecoder.DecodeEACRSigned(compressed, width, height, bgraOut),
            PreviewTextureFormat.EacRg11Unorm => TextureDecoder.DecodeEACRG(compressed, width, height, bgraOut),
            PreviewTextureFormat.EacRg11Snorm => TextureDecoder.DecodeEACRGSigned(compressed, width, height, bgraOut),
            PreviewTextureFormat.Astc4x4Unorm => TextureDecoder.DecodeASTC(compressed, width, height, 4, 4, bgraOut),
            PreviewTextureFormat.Astc5x5Unorm => TextureDecoder.DecodeASTC(compressed, width, height, 5, 5, bgraOut),
            PreviewTextureFormat.Astc6x6Unorm => TextureDecoder.DecodeASTC(compressed, width, height, 6, 6, bgraOut),
            PreviewTextureFormat.Astc8x8Unorm => TextureDecoder.DecodeASTC(compressed, width, height, 8, 8, bgraOut),
            PreviewTextureFormat.Astc10x10Unorm => TextureDecoder.DecodeASTC(compressed, width, height, 10, 10, bgraOut),
            PreviewTextureFormat.Astc12x12Unorm => TextureDecoder.DecodeASTC(compressed, width, height, 12, 12, bgraOut),
            _ => throw new NotSupportedException($"CPU fallback decode is not implemented for {format}.")
        };
        if (!ok)
        {
            throw new System.IO.InvalidDataException($"Texture2DDecoder failed to decode {format} ({width}x{height}).");
        }
    }

    internal static bool IsDepthFormat(PreviewTextureFormat format) => format is
        PreviewTextureFormat.Depth32Float or
        PreviewTextureFormat.Depth24Stencil8;

    internal static int ComputeFullMipCount(int width, int height)
    {
        int mips = 1;
        int maxDim = Math.Max(width, height);
        while (maxDim > 1)
        {
            maxDim >>= 1;
            mips++;
        }
        return mips;
    }
}

internal enum PreviewPrimitiveTopology
{
    TriangleList,
    TrianglePatchList,
    PointList
}

internal enum PreviewBufferKind
{
    Vertex,
    Index,
    Constant,
    StructuredShaderResource,
    Index16
}

[Flags]
internal enum PreviewTextureUsage
{
    None = 0,
    ShaderResource = 1 << 0,
    RenderTarget = 1 << 1,
    DepthStencil = 1 << 2,
    UnorderedAccess = 1 << 3,
    CopySource = 1 << 4,
    CopyDestination = 1 << 5
}

internal enum PreviewZeroCopyHandleType
{
    None = 0,
    D3D11SharedHandle = 1,
    VulkanOpaqueFd = 2,
    VulkanOpaqueWin32 = 3,
    VulkanDmaBufFd = 4
}

internal readonly record struct PreviewZeroCopyExportInfo(
    PreviewZeroCopyHandleType HandleType,
    nint MemoryHandle,
    ulong AllocationSize,
    int Width,
    int Height,
    PreviewTextureFormat Format,
    bool DedicatedAllocation,
    bool LinearTiling,
    bool HasReadySemaphore = false,
    nint ReadySemaphoreHandle = 0,
    bool HasCompleteSemaphore = false,
    nint CompleteSemaphoreHandle = 0,
    ulong MemoryOffset = 0,
    uint RowPitchBytes = 0,
    ulong DrmFormatModifier = 0,
    bool HandleOwnershipTransfersOnGlImport = false,
    long GenerationId = 0)
{
    internal bool HasValidMemoryHandle => HandleType switch
    {
        PreviewZeroCopyHandleType.None => false,
        PreviewZeroCopyHandleType.VulkanOpaqueFd or PreviewZeroCopyHandleType.VulkanDmaBufFd => MemoryHandle >= 0,
        _ => MemoryHandle != 0 && MemoryHandle != -1
    };

    internal bool IsValid => HasValidMemoryHandle && AllocationSize > 0 && Width > 0 && Height > 0;
}

internal sealed record PreviewDeviceCapabilities(
    bool SupportsCompute,
    bool SupportsAppendBuffer,
    bool SupportsVertexRenderTargetArrayIndex,
    bool SupportsClipControlZeroToOne,
    bool SupportsS3tc,
    bool SupportsRgtc,
    bool SupportsBptc,
    int MaxMsaaSamples,
    bool IsSoftwareRenderer,
    bool SupportsNativeSpirV = false,
    bool SupportsNativeDxil = false,
    bool SupportsSeparateSamplers = false,
    int MaxColorAttachments = 8,
    bool SupportsConstantBufferRange = false,
    int ConstantBufferOffsetAlignment = 256,
    bool SupportsMapNoOverwriteCb = false,
    bool SupportsInstancedDrawing = false,
    bool SupportsIndirectDrawing = false,
    bool SupportsIndex16 = false,
    bool SupportsIndexBufferOffset = false,
    uint MaxMultiDrawIndirectCount = 0,
    int MaxBindlessTextures = 0,
    bool SupportsIndirectCount = false,
    bool SupportsAsyncCompute = false,
    bool SupportsParallelRecording = false,
    bool SupportsPartiallyBoundDescriptors = false,
    bool SupportsUpdateAfterBindDescriptors = false,
    bool SupportsVariableDescriptorCount = false,
    bool SupportsZeroCopyPresentation = false,
    PreviewZeroCopyHandleType ZeroCopyHandleType = PreviewZeroCopyHandleType.None,
    bool SupportsZeroCopyExternalSemaphores = false,
    bool SupportsEtc2 = false,
    bool SupportsAstcLdr = false,
    int MaxTexture2DDimension = 0)
{
    public bool SupportsMultiDrawIndirect => MaxMultiDrawIndirectCount > 1;
    public bool SupportsBindlessTextures => MaxBindlessTextures > 0;
    public bool SupportsDrawIndirectFirstInstance { get; init; }
    public bool SupportsNativeTexelBuffers { get; init; }
    public bool SupportsPushConstants { get; init; }
    public bool SupportsGlobalBindlessHeap { get; init; }
    public bool SupportsDynamicRendering { get; init; }
    public bool SupportsSynchronization2 { get; init; }
    public bool SupportsTimelineSemaphore { get; init; }
    public bool SupportsDedicatedAsyncCompute { get; init; }
    public bool SupportsDedicatedTransferQueue { get; init; }
    public bool SupportsExtendedDynamicState { get; init; }
    public bool SupportsBufferRangeUpdate { get; init; }
}

internal readonly record struct GpuBufferHandle(int Id)
{
    internal bool IsValid => Id != 0;
}

internal readonly record struct GpuTextureHandle(int Id)
{
    internal bool IsValid => Id != 0;
}

internal readonly record struct GpuSamplerHandle(int Id)
{
    internal bool IsValid => Id != 0;
}

internal readonly record struct GpuGraphicsPipelineHandle(int Id)
{
    internal bool IsValid => Id != 0;
}

internal readonly record struct GpuComputePipelineHandle(int Id)
{
    internal bool IsValid => Id != 0;
}

internal readonly record struct GpuComputeBufferHandle(int Id)
{
    internal bool IsValid => Id != 0;
}

internal readonly record struct GpuAppendBufferHandle(int Id)
{
    internal bool IsValid => Id != 0;
}

public readonly record struct GpuIndirectBufferHandle(int Id)
{
    public bool IsValid => Id != 0;
}

/// <summary>
/// Describes a GPU preview texture resource.
/// <paramref name="ArraySize"/> is the total number of 2D array slices:
/// <c>6</c> for <see cref="ShaderPreviewTextureDimension.Cube"/>, and
/// <c>6 * numCubes</c> (a positive multiple of 6) for <see cref="ShaderPreviewTextureDimension.TextureCubeArray"/>.
/// </summary>
internal readonly record struct PreviewTextureDesc(
    int Width,
    int Height,
    PreviewTextureFormat Format,
    PreviewTextureUsage Usage,
    ShaderPreviewTextureDimension Dimension = ShaderPreviewTextureDimension.Texture2D,
    int MipLevels = 1,
    int ArraySize = 1,
    int Depth = 1,
    int SampleCount = 1,
    bool Mutable = false,
    bool Srgb = false,
    bool IncludeStencil = false,
    bool SharedKeyedMutex = false,
    bool BgraOrder = false,
    bool GenerateMips = false)
{
    internal NumericsVector4? OptimizedClearColor { get; init; }
    internal float? OptimizedClearDepth { get; init; }
    internal byte OptimizedClearStencil { get; init; }
}

internal readonly record struct PreviewTextureSubresource(
    int Offset,
    int Length,
    int RowPitch,
    int SlicePitch);

internal readonly record struct PreviewSamplerDesc(
    int FilterMode,
    int WrapMode,
    int Anisotropy = 1,
    float MipBias = 0f,
    bool Comparison = false,
    ShaderPreviewDepth ComparisonFunc = ShaderPreviewDepth.LEqual,
    bool BorderZero = false,
    int WrapV = -1,
    int WrapW = -1)
{
    internal int EffectiveWrapU => WrapMode;
    internal int EffectiveWrapV => WrapV >= 0 ? WrapV : WrapMode;
    internal int EffectiveWrapW => WrapW >= 0 ? WrapW : WrapMode;
}

internal readonly record struct PreviewVertexAttribute(
    string SemanticName,
    int SemanticIndex,
    int ByteOffset,
    int ComponentCount,
    PreviewVertexAttributeFormat Format = PreviewVertexAttributeFormat.Float,
    int InputSlot = 0)
{
    internal int? Location { get; init; }
    internal bool Signed { get; init; }
    internal int InstanceStepRate { get; init; }
}

internal sealed record PreviewGraphicsPipelineDesc(
    ShaderPreviewStage Vertex,
    ShaderPreviewStage? Fragment,
    ShaderPreviewState State,
    IReadOnlyList<PreviewVertexAttribute> VertexAttributes,
    int VertexStride,
    ShaderPreviewStage? Geometry = null,
    ShaderPreviewStage? Hull = null,
    ShaderPreviewStage? Domain = null,
    bool Multisampled = false,
    bool DepthOnly = false,
    int OutputArraySize = 1,
    bool HasSecondaryColorTarget = false,
    bool IsBokehCollect = false,
    bool IsDepthBlit = false,
    int DepthBlitSamples = 0,
    int ColorTargetCount = 1,
    IReadOnlyList<PreviewTextureFormat>? ColorTargetFormats = null,
    IReadOnlyList<PreviewRenderTargetBlendDesc>? ColorTargetBlends = null,
    PreviewNativeShaderStage? NativeVertex = null,
    PreviewNativeShaderStage? NativeFragment = null,
    PreviewNativeShaderStage? NativeGeometry = null,
    PreviewNativeShaderStage? NativeHull = null,
    PreviewNativeShaderStage? NativeDomain = null,
    bool FrontCounterClockwise = true,
    PreviewVertexLayoutKind VertexLayout = PreviewVertexLayoutKind.Monolithic240,
    IReadOnlyList<PreviewSpecializationConstantOverride>? SpecializationConstants = null)
{
    internal int EffectiveColorTargetCount => DepthOnly
        ? 0
        : Math.Max(ColorTargetCount, HasSecondaryColorTarget ? 2 : 1);
}

internal sealed record PreviewComputePipelineDesc(
    ShaderPreviewComputeKernel Kernel,
    PreviewNativeShaderStage? NativeCompute = null,
    IReadOnlyList<PreviewSpecializationConstantOverride>? SpecializationConstants = null);

internal enum ComputeCounterInitialMode : byte
{
    Preserve = 0,
    Reset = 1
}

internal readonly record struct ComputeDispatchIndirectRequest(
    GpuIndirectBufferHandle ArgsBuffer,
    int ByteOffset = 0)
{
    internal const int IndirectDispatchArgsByteSize = 12;
    internal const int IndirectDrawIndexedArgsByteSize = 20;

    internal bool IsValid => ArgsBuffer.IsValid && ByteOffset >= 0 && (ByteOffset & 3) == 0;
}

internal readonly record struct ComputeCounterCopyRequest(
    GpuAppendBufferHandle SourceAppendBuffer,
    GpuComputeBufferHandle SourceCounterBuffer,
    GpuIndirectBufferHandle DestinationIndirectBuffer,
    int DestinationByteOffset = 0,
    bool SourceIsAppendBuffer = true)
{
    internal bool IsValid =>
        DestinationIndirectBuffer.IsValid
        && DestinationByteOffset >= 0
        && (DestinationByteOffset & 3) == 0
        && (SourceIsAppendBuffer ? SourceAppendBuffer.IsValid : SourceCounterBuffer.IsValid);

    internal static ComputeCounterCopyRequest FromAppendBuffer(
        GpuAppendBufferHandle source,
        GpuIndirectBufferHandle destination,
        int destinationByteOffset = 0) =>
        new(source, default, destination, destinationByteOffset, SourceIsAppendBuffer: true);

    internal static ComputeCounterCopyRequest FromCounterBuffer(
        GpuComputeBufferHandle source,
        GpuIndirectBufferHandle destination,
        int destinationByteOffset = 0) =>
        new(default, source, destination, destinationByteOffset, SourceIsAppendBuffer: false);
}

internal readonly record struct GpuBarrierTransition(
    bool IsBuffer,
    int LogicalResourceIndex,
    int MipLevel,
    uint SrcStageMask,
    uint DstStageMask,
    uint SrcAccessMask,
    uint DstAccessMask,
    uint OldLayout,
    uint NewLayout,
    uint SrcQueueFamilyIndex,
    uint DstQueueFamilyIndex,
    bool RequiresD3D11UavUnbind,
    bool RequiresD3D11SrvUnbind,
    bool IsExecutionOnly)
{
    internal int PhysicalResourceId { get; init; }
    internal Scene3DRenderGraphAccess Intent { get; init; }
}

internal readonly record struct PreviewRenderPassDesc(
    GpuTextureHandle ColorTarget,
    GpuTextureHandle DepthTarget,
    GpuGraphicsPipelineHandle Pipeline,
    int ViewportX,
    int ViewportY,
    int ViewportWidth,
    int ViewportHeight,
    byte StencilReference = 0,
    GpuTextureHandle SecondaryColorTarget = default,
    GpuAppendBufferHandle AppendTarget = default,
    IReadOnlyList<GpuTextureHandle>? AdditionalColorTargets = null,
    int RenderTargetArraySlice = -1,
    int RenderTargetMipSlice = 0)
{
    /// <summary>
    /// Copies active color targets in attachment order into <paramref name="destination"/>:
    /// RT0 = <see cref="ColorTarget"/>, RT1 = <see cref="SecondaryColorTarget"/> (when valid),
    /// followed by any valid entries in <see cref="AdditionalColorTargets"/>.
    /// </summary>
    internal int CopyColorTargets(Span<GpuTextureHandle> destination)
    {
        int count = 0;
        if (ColorTarget.IsValid && count < destination.Length)
        {
            destination[count++] = ColorTarget;
        }
        if (SecondaryColorTarget.IsValid && count < destination.Length)
        {
            destination[count++] = SecondaryColorTarget;
        }
        if (AdditionalColorTargets != null)
        {
            for (int i = 0; i < AdditionalColorTargets.Count && count < destination.Length; i++)
            {
                var target = AdditionalColorTargets[i];
                if (target.IsValid)
                {
                    destination[count++] = target;
                }
            }
        }
        return count;
    }
}

internal interface IPreviewBufferRangeWriter
{
    bool CanRewindConstantBuffer(GpuBufferHandle buffer);
    (int Bytes, int Ranges) UpdateStructuredElements(GpuBufferHandle buffer, ReadOnlySpan<byte> source,
        int stride, ReadOnlySpan<int> slots);
    void RecordMappedWrite(GpuBufferHandle buffer, int offset, int length);
}

internal interface IPreviewSurfaceRecorder
{
    void BeginSurfaceRecording(int workers);
    void EndSurfaceRecording();
}

internal interface IShaderPreviewDevice : IDisposable
{
    string BackendName { get; }
    ShaderPreviewBackendKind BackendKind { get; }
    PreviewDeviceCapabilities Capabilities { get; }
    IPreviewBufferRangeWriter? BufferRangeWriter => null;
    bool TranslatesSpirvGraphics => false;
    bool TranslatesSpirvCompute => false;

    IDisposable EnterContextScope();

    GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind kind, bool mutable = false, int structureStride = 0);
    GpuBufferHandle CreateDeviceLocalStructuredBuffer(ReadOnlySpan<byte> initialData, int structureStride) =>
        CreateBuffer(initialData, PreviewBufferKind.StructuredShaderResource, mutable: true, structureStride: structureStride);
    GpuBufferHandle CreateGpuWritableConstantBuffer(int byteSize) =>
        throw new NotSupportedException($"{BackendName} does not support GPU-writable constant buffers.");
    void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data);
    void UpdateBufferRange(GpuBufferHandle buffer, int byteOffset, ReadOnlySpan<byte> data)
    {
        if (byteOffset == 0)
        {
            UpdateBuffer(buffer, data);
            return;
        }
        throw new NotSupportedException($"{BackendName} does not support partial buffer range updates.");
    }
    void DestroyBuffer(GpuBufferHandle buffer) { }
    nint MapDynamicBuffer(GpuBufferHandle buffer, bool noOverwrite = false) =>
        throw new NotSupportedException($"{BackendName} does not support mapping dynamic buffers.");
    void UnmapDynamicBuffer(GpuBufferHandle buffer) =>
        throw new NotSupportedException($"{BackendName} does not support unmapping dynamic buffers.");
    void UnmapDynamicBuffer(GpuBufferHandle buffer, int writtenBytes) =>
        UnmapDynamicBuffer(buffer);

    GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride);
    void DestroyComputeBuffer(GpuComputeBufferHandle buffer) { }
    GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride);
    void DestroyAppendBuffer(GpuAppendBufferHandle buffer) { }
    GpuIndirectBufferHandle CreateIndirectArgumentsBuffer(int drawCount) =>
        throw new NotSupportedException($"{BackendName} does not support indirect draw argument buffers.");
    void UpdateIndirectArgumentsBuffer(GpuIndirectBufferHandle argsBuffer, ReadOnlySpan<uint> data) =>
        throw new NotSupportedException($"{BackendName} does not support updating indirect draw argument buffers.");
    void DestroyIndirectArgumentsBuffer(GpuIndirectBufferHandle handle) { }

    GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default,
        ReadOnlySpan<PreviewTextureSubresource> subresources = default);
    void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0);
    void GenerateTextureMips(GpuTextureHandle texture) =>
        throw new NotSupportedException($"{BackendName} cannot generate render target mipmaps.");
    void DestroyTexture(GpuTextureHandle texture) { }

    GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc);
    void DestroySampler(GpuSamplerHandle sampler) { }

    GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc);
    void DestroyGraphicsPipeline(GpuGraphicsPipelineHandle pipeline) { }
    GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc);
    void DestroyComputePipeline(GpuComputePipelineHandle pipeline) { }

    void ClearBindings();
    void ClearFrame(GpuTextureHandle colorTarget, GpuTextureHandle depthTarget, int size, bool showBackgroundPattern,
        float background = 0.18f, float depthValue = 1f);
    void ClearColor(GpuTextureHandle colorTarget, NumericsVector4 color);
    void ClearColor(GpuTextureHandle colorTarget, NumericsVector4 color, int arraySlice, int mipLevel = 0) =>
        ClearColor(colorTarget, color);
    void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false);
    void ClearComputeOutput(GpuComputeBufferHandle buffer);
    void ClearComputeOutput(GpuTextureHandle texture);

    nint GetTextureSharedHandle(GpuTextureHandle handle) => 0;
    bool AcquireSharedTexture(GpuTextureHandle handle, uint timeoutMs = 100) => true;
    void ReleaseSharedTexture(GpuTextureHandle handle) { }
    bool TryExportTextureZeroCopy(GpuTextureHandle handle, out PreviewZeroCopyExportInfo exportInfo)
    {
        exportInfo = default;
        return false;
    }
    void PrepareSharedTextureForPresent(GpuTextureHandle handle) { }
    void CompleteSharedTexturePresent(GpuTextureHandle handle) { }
    void CompleteSharedTexturePresent(GpuTextureHandle handle, bool consumerSignaledExternalSemaphore) =>
        CompleteSharedTexturePresent(handle);
    void FlushSharedTextureForFenceConsumer(GpuTextureHandle handle) => Flush();
    void Flush() { }

    void SetRenderPass(PreviewRenderPassDesc pass);
    void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology);
    void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology, int indexByteOffset)
    {
        if (indexByteOffset == 0)
        {
            SetGeometry(vertexBuffer, indexBuffer, vertexStride, topology);
            return;
        }
        throw new NotSupportedException($"{BackendName} does not support index buffer byte offsets.");
    }
    void SetVertexStreams(ReadOnlySpan<GpuVertexStreamBinding> streams, GpuBufferHandle indexBuffer)
    {
        if (streams.Length == 1 && streams[0].Offset == 0)
        {
            SetGeometry(streams[0].Buffer, indexBuffer, streams[0].Stride, PreviewPrimitiveTopology.TriangleList);
            return;
        }
        throw new NotSupportedException($"{BackendName} does not support multi-stream vertex bindings.");
    }
    void SetVertexStreams(ReadOnlySpan<GpuVertexStreamBinding> streams, GpuBufferHandle indexBuffer, int indexByteOffset)
    {
        if (indexByteOffset == 0)
        {
            SetVertexStreams(streams, indexBuffer);
            return;
        }
        throw new NotSupportedException($"{BackendName} does not support index buffer byte offsets.");
    }
    void SetTopology(PreviewPrimitiveTopology topology);
    void BindComputePipeline(GpuComputePipelineHandle pipeline);

    void SetConstantBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer);
    void SetConstantBufferRange(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer, int byteOffset, int byteSize)
    {
        if (byteOffset == 0)
        {
            SetConstantBuffer(stage, slot, buffer);
            return;
        }
        throw new NotSupportedException($"{BackendName} does not support constant buffer range offsets.");
    }
    void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture);
    void SetTextureMip(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture, int mipLevel) =>
        throw new NotSupportedException($"{BackendName} does not support per-mip texture bindings.");
    void SetTextures(ShaderPreviewProgramKind stage, int startSlot, ReadOnlySpan<GpuTextureHandle> textures)
    {
        for (int i = 0; i < textures.Length; i++)
        {
            SetTexture(stage, startSlot + i, textures[i]);
        }
    }
    void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler);
    void SetSamplers(ShaderPreviewProgramKind stage, int startSlot, ReadOnlySpan<GpuSamplerHandle> samplers)
    {
        for (int i = 0; i < samplers.Length; i++)
        {
            SetSampler(stage, startSlot + i, samplers[i]);
        }
    }
    void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer);
    void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer);
    void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer);
    void SetIndirectArgumentsBuffer(ShaderPreviewProgramKind stage, int slot, GpuIndirectBufferHandle argsBuffer) =>
        throw new NotSupportedException($"{BackendName} does not support indirect argument shader resource bindings.");
    void SetComputeOutput(int slot, GpuComputeBufferHandle buffer);
    void SetComputeOutput(int slot, GpuTextureHandle texture);
    void SetComputeOutputMip(int slot, GpuTextureHandle texture, int mipLevel) =>
        throw new NotSupportedException($"{BackendName} does not support per-mip compute output bindings.");
    void SetComputeOutputIndirect(int slot, GpuIndirectBufferHandle argsBuffer) =>
        throw new NotSupportedException($"{BackendName} does not support indirect argument compute output bindings.");
    void SetComputeOutputWithCounter(int slot, GpuComputeBufferHandle buffer, int initialCounterValue = -1) =>
        SetComputeOutput(slot, buffer);
    void SetComputeOutputAppend(int slot, GpuAppendBufferHandle buffer, int initialCounterValue = -1) =>
        throw new NotSupportedException($"{BackendName} does not support append/consume compute UAV bindings.");

    void DrawIndexed(int indexCount, int startIndex = 0);
    void DrawIndexedInstanced(int indexCount, int instanceCount, int startIndex = 0, int baseVertex = 0, int startInstance = 0)
    {
        if (instanceCount <= 0)
        {
            return;
        }
        if (instanceCount == 1 && baseVertex == 0 && startInstance == 0)
        {
            DrawIndexed(indexCount, startIndex);
            return;
        }
        throw new NotSupportedException($"{BackendName} does not support instanced indexed drawing.");
    }
    void MultiDrawIndexedIndirect(GpuIndirectBufferHandle argsBuffer, int byteOffset, int drawCount) =>
        throw new NotSupportedException("Multi-draw indexed indirect is unavailable.");
    void DrawIndexedInstancedIndirect(GpuIndirectBufferHandle argsBuffer, int byteOffset) =>
        throw new NotSupportedException($"{BackendName} does not support indirect indexed drawing.");
    void DrawVertices(int vertexCount);
    void DrawAppendPoints(GpuAppendBufferHandle appendBuffer);
    void MultiDrawIndexedIndirectCount(GpuIndirectBufferHandle argsBuffer, int byteOffset,
        GpuComputeBufferHandle counter, int counterOffset, int maxDrawCount) =>
        throw new NotSupportedException("GPU draw counts are unavailable.");
    void DrawIndexedIndirectParallel(GpuIndirectBufferHandle argsBuffer, int byteOffset, int drawCount, int workers) =>
        throw new NotSupportedException("Parallel command recording is unavailable.");
    void DispatchAsync(uint groupsX, uint groupsY, uint groupsZ) =>
        throw new NotSupportedException("Asynchronous compute is unavailable.");
    void WaitForCompute() => throw new NotSupportedException("Asynchronous compute is unavailable.");
    void Dispatch(uint groupsX, uint groupsY, uint groupsZ);
    void DispatchIndirect(GpuIndirectBufferHandle argsBuffer, int byteOffset = 0) =>
        throw new NotSupportedException($"{BackendName} does not support indirect compute dispatch.");
    void CopyStructureCount(GpuAppendBufferHandle source, GpuIndirectBufferHandle destination, int destinationByteOffset = 0) =>
        throw new NotSupportedException($"{BackendName} does not support copying append/consume structure counts.");
    void CopyStructureCount(GpuComputeBufferHandle source, GpuIndirectBufferHandle destination, int destinationByteOffset = 0) =>
        throw new NotSupportedException($"{BackendName} does not support copying compute counter structure counts.");
    void SubmitPipelineBarriers(ReadOnlySpan<GpuBarrierTransition> transitions) { }

    void CopyColor(GpuTextureHandle source, GpuTextureHandle destination, bool resolveMultisample);
    void CopySubresource(GpuTextureHandle source, int sourceMip, int sourceSlice,
        GpuTextureHandle destination, int destinationMip, int destinationSlice);
    void CopyBufferRegion(GpuComputeBufferHandle srcBuffer, int srcByteOffset, GpuBufferHandle dstBuffer, int dstByteOffset, int byteCount) =>
        throw new NotSupportedException($"{BackendName} does not support GPU buffer region copies.");

    void RequireMultisampling(PreviewTextureFormat format, int sampleCount);
    void RequireVertexRenderTargetArrayIndex();

    /// <summary>
    /// Reads tightly packed top-down pixels from <paramref name="source"/> (row 0 = top).
    /// Returns <c>width * height * 4</c> bytes for <see cref="PreviewTextureFormat.Rgba8Unorm"/>,
    /// <see cref="PreviewTextureFormat.R32Float"/>, or <see cref="PreviewTextureFormat.Depth32Float"/>.
    /// </summary>
    byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format);

    /// <summary>Writes the requested pixels directly into storage owned by the caller.</summary>
    void ReadPixelsInto(GpuTextureHandle source, int width, int height, PreviewTextureFormat format, Span<byte> destination)
    {
        var pixels = ReadPixels(source, width, height, format);
        if (destination.Length < pixels.Length)
            throw new ArgumentException($"Destination span ({destination.Length} bytes) is smaller than readback payload ({pixels.Length} bytes).", nameof(destination));
        pixels.AsSpan().CopyTo(destination);
    }

    GpuMemoryBudgetInfo QueryMemoryBudget() =>
        GpuMemoryBudgetInfo.Unavailable(BackendName, PreviewMemoryMetrics.MapGpuBackendKind(BackendKind));
    GpuMemoryCategoryBreakdown CaptureDetailedMemoryMetrics() => default;
    PreviewMemoryMetrics CaptureMemoryMetrics() =>
        CaptureDetailedMemoryMetrics().ToPreviewMemoryMetrics();
    GpuFragmentationMetrics QueryFragmentationMetrics() => default;
    GpuMemoryTrimResult TrimUnusedMemory(GpuMemoryTrimLevel level = GpuMemoryTrimLevel.Idle) => default;
    void TagBufferCategory(GpuBufferHandle buffer, GpuMemoryCategory category) { }
    void TagTextureCategory(GpuTextureHandle texture, GpuMemoryCategory category) { }
    void RegisterOomEvictionCallback(Func<long, long>? callback) { }
    void PollDeferredDestructions() { }
    void SubmitOffscreenFrame() { }
    void ReleaseReadback() { }
    long QueryAllocatedDeviceBytes() => CaptureDetailedMemoryMetrics().TotalTrackedDeviceBytes;
    void UpdateIndirectArgumentsBufferRange(GpuIndirectBufferHandle argsBuffer, int commandOffset, ReadOnlySpan<uint> data, bool noOverwrite) =>
        throw new NotSupportedException($"{BackendName} does not support indirect argument range updates.");
    void MarkIndirectArgumentsWritten(GpuIndirectBufferHandle argsBuffer, int commandCount) { }
    GpuGraphicsPipelineHandle CreatePretranslatedGraphicsPipeline(
        PreviewGraphicsPipelineDesc desc,
        byte[] vertexSpirV,
        byte[] pixelSpirV,
        int runtimeTextureCount = 0) =>
        throw new NotSupportedException($"{BackendName} does not support pretranslated SPIR-V pipelines.");
    void SetPushConstants(ReadOnlySpan<byte> data, int byteOffset = 0) { }
    uint AllocateGlobalBindlessTextureIndex(GpuTextureHandle texture) =>
        throw new NotSupportedException($"{BackendName} does not support global bindless texture indices.");
    void FreeGlobalBindlessTextureIndex(GpuTextureHandle texture) { }
    uint AllocateGlobalBindlessSamplerIndex(GpuSamplerHandle sampler) =>
        throw new NotSupportedException($"{BackendName} does not support global bindless sampler indices.");
    void FreeGlobalBindlessSamplerIndex(GpuSamplerHandle sampler) { }
    uint AllocateGlobalBindlessBufferIndex(GpuBufferHandle buffer) =>
        throw new NotSupportedException($"{BackendName} does not support global bindless buffer indices.");
    void FreeGlobalBindlessBufferIndex(GpuBufferHandle buffer) { }
}

internal interface IZeroCopyPresentDevice
{
    GpuTextureHandle CreateExportablePresentTexture(
        int width,
        int height,
        PreviewTextureFormat format = PreviewTextureFormat.Rgba8Unorm,
        PreviewZeroCopyHandleType? handleTypeOverride = null);
    void SetSharedTextureExternalSemaphoreSync(GpuTextureHandle handle, bool enabled);
    void WaitForSharedTextureConsumer(GpuTextureHandle handle);
}

internal readonly record struct PreviewComputeQueueTopology(
    uint GraphicsQueueFamilyIndex,
    uint? DedicatedComputeQueueFamilyIndex,
    bool HasAsyncComputeQueueOnDevice,
    uint TotalQueueFamilies,
    uint ComputeCapableQueueCount)
{
    internal bool HasIndependentComputeFamily => DedicatedComputeQueueFamilyIndex.HasValue;
    internal bool HasDedicatedComputeQueue => HasIndependentComputeFamily || HasAsyncComputeQueueOnDevice;
    internal bool CanUseAsyncComputeSubmission => HasAsyncComputeQueueOnDevice;
    internal uint EffectiveComputeQueueFamilyIndex => DedicatedComputeQueueFamilyIndex ?? GraphicsQueueFamilyIndex;
    internal bool RequiresQueueFamilyOwnershipTransfer =>
        HasIndependentComputeFamily
        && DedicatedComputeQueueFamilyIndex!.Value != GraphicsQueueFamilyIndex
        && CanUseAsyncComputeSubmission;
}

internal readonly record struct PreviewPlannedQueueBarrier(
    int ProducerPassIndex,
    int ConsumerPassIndex,
    bool IsBuffer,
    int ResourceIndex,
    int MipLevel,
    uint SrcStageMask,
    uint DstStageMask,
    uint SrcAccessMask,
    uint DstAccessMask,
    uint OldLayout,
    uint NewLayout,
    uint SrcQueueFamilyIndex,
    uint DstQueueFamilyIndex,
    bool IsExecutionOnly,
    bool IsQueueOwnershipRelease,
    bool IsQueueOwnershipAcquire);

internal readonly record struct PreviewPlannedSemaphoreHandoff(
    int SignalPassIndex,
    int WaitPassIndex,
    Scene3DGraphSyncPointKind Kind,
    uint SignalQueueFamily,
    uint WaitQueueFamily,
    uint WaitDstStageMask,
    int SemaphoreId);

internal readonly record struct PreviewPlannedSemaphoreWait(
    int SemaphoreId,
    uint WaitDstStageMask);

internal readonly record struct PreviewPlannedQueueBatch(
    int BatchIndex,
    bool IsAsyncComputeQueue,
    uint QueueFamilyIndex,
    int FirstPassIndex,
    int LastPassIndex,
    int PassCount,
    int WaitSemaphoreId,
    uint WaitDstStageMask,
    int SignalSemaphoreId,
    int WaitSemaphoreStart = 0,
    int WaitSemaphoreCount = 0,
    int SignalSemaphoreStart = 0,
    int SignalSemaphoreCount = 0);

internal sealed record PreviewAsyncComputeSubmissionPlan(
    PreviewComputeQueueTopology Topology,
    bool UsesAsyncComputeQueue,
    bool UsesQueueFamilyOwnershipTransfer,
    bool FellBackToSingleQueue,
    IReadOnlyList<PreviewPlannedQueueBarrier> Barriers,
    IReadOnlyList<PreviewPlannedSemaphoreHandoff> SemaphoreHandoffs,
    IReadOnlyList<PreviewPlannedQueueBatch> QueueBatches,
    IReadOnlyList<PreviewPlannedSemaphoreWait> BatchWaitSemaphores,
    IReadOnlyList<int> BatchSignalSemaphores);

internal interface IAsyncComputePlanDevice
{
    PreviewComputeQueueTopology QueryComputeQueueTopology();
    void SubmitComputePlan(PreviewAsyncComputeSubmissionPlan plan) =>
        throw new NotSupportedException("Planned async compute submission is not supported by this backend.");
}

internal static class ShaderPreviewDeviceExtensions
{
    internal static GpuBufferHandle CreateBuffer<T>(this IShaderPreviewDevice device, ReadOnlySpan<T> data,
        PreviewBufferKind kind, bool mutable = false, bool structured = false) where T : unmanaged =>
        device.CreateBuffer(MemoryMarshal.AsBytes(data), kind, mutable, structured ? Marshal.SizeOf<T>() : 0);

    internal static void UpdateBuffer<T>(this IShaderPreviewDevice device, GpuBufferHandle buffer,
        ReadOnlySpan<T> data) where T : unmanaged =>
        device.UpdateBuffer(buffer, MemoryMarshal.AsBytes(data));
}

internal interface IShaderPreviewRenderer : IDisposable
{
    string BackendName { get; }
    ShaderPreviewBackendKind BackendKind { get; }

    ShaderPreviewFrame Render(ShaderPreviewCamera camera, CancellationToken token, float time = 0,
        float deltaTime = 0, bool resetMotionHistory = false);
}

internal interface IShaderPreviewRendererFactory
{
    bool IsAvailable { get; }
    ShaderPreviewBackendKind? PreferredBackend { get; }
    string? PreferredBackendName { get; }

    IShaderPreviewRenderer Create(ShaderPreviewScene scene);
}

internal enum ShaderPreviewBackendSupport
{
    Unavailable,
    Software,
    OffscreenOnly,
    HardwarePresentation
}

internal sealed record ShaderPreviewBackendRegistration(
    ShaderPreviewBackendKind Kind,
    string DisplayName,
    Func<ShaderPreviewBackendSupport> Probe,
    Func<IShaderPreviewDevice> CreateDevice)
{
    internal bool AutomaticSelection { get; init; } = true;
}

internal sealed partial class ShaderPreviewRendererFactory
{
    private static readonly object BackendRegistryLock = new();
    private static readonly List<ShaderPreviewBackendRegistration> RegisteredBackends = new();
    private static bool _builtInBackendsRegistered;

    static partial void RegisterBuiltInBackends();
    static partial void RegisterVulkanBackend();
    static partial void RegisterDirect3D12Backend();
    static partial void RegisterMetalBackend();

    internal static void RegisterBackend(ShaderPreviewBackendRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        lock (BackendRegistryLock)
        {
            int existing = RegisteredBackends.FindIndex(item => item.Kind == registration.Kind);
            if (existing >= 0)
            {
                RegisteredBackends[existing] = registration;
            }
            else
            {
                RegisteredBackends.Add(registration);
            }
        }
    }

    internal static IReadOnlyList<ShaderPreviewBackendRegistration> GetRegisteredBackends()
    {
        lock (BackendRegistryLock)
        {
            if (!_builtInBackendsRegistered)
            {
                _builtInBackendsRegistered = true;
                RegisterBuiltInBackends();
                RegisterVulkanBackend();
                RegisterDirect3D12Backend();
                RegisterMetalBackend();
            }
            return RegisteredBackends.ToArray();
        }
    }
}
