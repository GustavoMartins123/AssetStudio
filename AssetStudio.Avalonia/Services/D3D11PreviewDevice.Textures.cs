#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using static AssetStudio.Avalonia.Services.D3D11Native;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D11PreviewDevice
{
    private readonly D3D11SlotTable<TextureResource> _textures = new(64);
    private readonly Dictionary<TexturePoolKey, Stack<PooledTextureEntry>> _renderTargetPool = new();

    private static GpuMemoryCategory ClassifyTextureDesc(PreviewTextureDesc desc, PreviewTextureFormat effectiveFormat)
    {
        if (desc.SharedKeyedMutex)
        {
            return GpuMemoryCategory.SharedResources;
        }
        if ((desc.Usage & PreviewTextureUsage.DepthStencil) != 0 || PreviewTextureFormatInfo.IsDepthFormat(effectiveFormat))
        {
            return GpuMemoryCategory.DepthBuffers;
        }
        if ((desc.Usage & PreviewTextureUsage.RenderTarget) != 0)
        {
            return GpuMemoryCategory.RenderTargets;
        }
        if ((desc.Usage & PreviewTextureUsage.UnorderedAccess) != 0)
        {
            return GpuMemoryCategory.ComputeResources;
        }
        return GpuMemoryCategory.Textures;
    }

    internal static int ToDxgiFormat(PreviewTextureFormat format) => format switch
    {
        PreviewTextureFormat.Rgba32Float => DxgiRgba32Float,
        PreviewTextureFormat.Rgba16Float => DxgiRgba16Float,
        PreviewTextureFormat.R11G11B10Float => DxgiR11G11B10Float,
        PreviewTextureFormat.Rgba8Unorm => DxgiRgba8,
        PreviewTextureFormat.Rg16Float => DxgiRg16Float,
        PreviewTextureFormat.Depth32Float => DxgiR32Typeless,
        PreviewTextureFormat.R32Float => DxgiR32Float,
        PreviewTextureFormat.Depth24Stencil8 => DxgiD24UnormS8Uint,
        PreviewTextureFormat.Rg8Unorm => DxgiRg8Unorm,
        PreviewTextureFormat.R16Float => DxgiR16Float,
        PreviewTextureFormat.R16Unorm => DxgiR16Unorm,
        PreviewTextureFormat.R8Unorm => DxgiR8Unorm,
        PreviewTextureFormat.A8Unorm => DxgiA8Unorm,
        PreviewTextureFormat.Bc1Unorm => DxgiBc1Unorm,
        PreviewTextureFormat.Bc2Unorm => DxgiBc2Unorm,
        PreviewTextureFormat.Bc3Unorm => DxgiBc3Unorm,
        PreviewTextureFormat.Bc4Unorm => DxgiBc4Unorm,
        PreviewTextureFormat.Bc5Unorm => DxgiBc5Unorm,
        PreviewTextureFormat.B5G6R5Unorm => DxgiB5G6R5Unorm,
        PreviewTextureFormat.Bgra8Unorm => DxgiBgra8Unorm,
        PreviewTextureFormat.Bc6hUf16 => DxgiBc6hUf16,
        PreviewTextureFormat.Bc7Unorm => DxgiBc7Unorm,
        PreviewTextureFormat.B4G4R4A4Unorm => DxgiB4G4R4A4Unorm,
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported Direct3D 11 texture format.")
    };

    internal static int ToDxgiFormat(PreviewTextureFormat format, bool srgb) => srgb
        ? format switch
        {
            PreviewTextureFormat.Rgba8Unorm => DxgiRgba8Srgb,
            PreviewTextureFormat.Bgra8Unorm => DxgiBgra8UnormSrgb,
            PreviewTextureFormat.Bc1Unorm => DxgiBc1UnormSrgb,
            PreviewTextureFormat.Bc2Unorm => DxgiBc2UnormSrgb,
            PreviewTextureFormat.Bc3Unorm => DxgiBc3UnormSrgb,
            PreviewTextureFormat.Bc7Unorm => DxgiBc7UnormSrgb,
            _ => ToDxgiFormat(format)
        }
        : ToDxgiFormat(format);

    public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default,
        ReadOnlySpan<PreviewTextureSubresource> subresources = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ActiveProfiler?.RecordUpload(initialData.Length);
        bool depth32Stencil8 = desc.Format == PreviewTextureFormat.Depth32Float && desc.IncludeStencil;
        bool depth24Stencil8Typeless = desc.Format == PreviewTextureFormat.Depth24Stencil8
            && (desc.Usage & PreviewTextureUsage.ShaderResource) != 0;
        PreviewTextureFormat effectiveFormat = desc.BgraOrder && desc.Format == PreviewTextureFormat.Rgba8Unorm
            ? PreviewTextureFormat.Bgra8Unorm
            : desc.Format;
        if (PreviewTextureFormatInfo.IsEtc2OrEac(effectiveFormat) || PreviewTextureFormatInfo.IsAstcLdr(effectiveFormat))
        {
            return CreateCpuDecodedTexture(desc, effectiveFormat, initialData, subresources);
        }
        int dxgiFormat = depth32Stencil8
            ? DxgiR32G8X24Typeless
            : depth24Stencil8Typeless
                ? DxgiR24G8Typeless
                : ToDxgiFormat(effectiveFormat, desc.Srgb);
        bool supportedMipDim = desc.Dimension is ShaderPreviewTextureDimension.Texture2D
            or ShaderPreviewTextureDimension.Cube
            or ShaderPreviewTextureDimension.TextureCubeArray
            or ShaderPreviewTextureDimension.Texture2DArray
            or ShaderPreviewTextureDimension.Texture3D;
        bool generateMips = desc.GenerateMips
            && supportedMipDim
            && desc.SampleCount <= 1
            && !desc.SharedKeyedMutex
            && (desc.Width > 1 || desc.Height > 1 || (desc.Dimension == ShaderPreviewTextureDimension.Texture3D && desc.Depth > 1))
            && (desc.Usage & PreviewTextureUsage.ShaderResource) != 0
            && (desc.Usage & (PreviewTextureUsage.DepthStencil | PreviewTextureUsage.UnorderedAccess)) == 0
            && effectiveFormat is PreviewTextureFormat.Rgba8Unorm or PreviewTextureFormat.Bgra8Unorm
                or PreviewTextureFormat.Rgba16Float or PreviewTextureFormat.Rgba32Float;
        int effectiveMipLevels = generateMips && desc.MipLevels <= 1
            ? (desc.Dimension == ShaderPreviewTextureDimension.Texture3D
                ? PreviewTextureFormatInfo.ComputeFullMipCount(Math.Max(desc.Width, desc.Depth), desc.Height)
                : PreviewTextureFormatInfo.ComputeFullMipCount(desc.Width, desc.Height))
            : desc.MipLevels;
        PreviewTextureDesc effectiveDesc = effectiveMipLevels != desc.MipLevels
            ? desc with { MipLevels = effectiveMipLevels }
            : desc;

        uint bindFlags = 0;
        if ((desc.Usage & PreviewTextureUsage.ShaderResource) != 0) bindFlags |= BindShaderResource;
        if ((desc.Usage & PreviewTextureUsage.RenderTarget) != 0 || generateMips) bindFlags |= BindRenderTarget;
        if ((desc.Usage & PreviewTextureUsage.DepthStencil) != 0) bindFlags |= BindDepthStencil;
        if ((desc.Usage & PreviewTextureUsage.UnorderedAccess) != 0) bindFlags |= BindUnorderedAccess;

        bool canBeImmutable = !generateMips && !desc.Mutable && !desc.SharedKeyedMutex
            && !initialData.IsEmpty && !subresources.IsEmpty &&
            (desc.Usage & (PreviewTextureUsage.RenderTarget | PreviewTextureUsage.DepthStencil |
                PreviewTextureUsage.UnorderedAccess | PreviewTextureUsage.CopyDestination)) == 0;
        uint usage = canBeImmutable ? 1u : 0u;
        bool cube = desc.Dimension == ShaderPreviewTextureDimension.Cube;
        bool cubeArray = desc.Dimension == ShaderPreviewTextureDimension.TextureCubeArray;
        if (cubeArray && (desc.ArraySize < 6 || desc.ArraySize % 6 != 0))
        {
            throw new ArgumentOutOfRangeException(nameof(desc),
                $"TextureCubeArray requires ArraySize >= 6 and divisible by 6 (got {desc.ArraySize}).");
        }
        bool isCubeResource = cube || cubeArray;
        var defaultCategory = ClassifyTextureDesc(effectiveDesc, effectiveFormat);
        bool isComputeTexture = defaultCategory == GpuMemoryCategory.ComputeResources;
        TexturePoolKey? poolKey =
            (effectiveDesc.Usage & (PreviewTextureUsage.RenderTarget | PreviewTextureUsage.DepthStencil)) != 0
            && !effectiveDesc.SharedKeyedMutex
            && initialData.IsEmpty
            && subresources.IsEmpty
            && !generateMips
                ? new TexturePoolKey(effectiveDesc, dxgiFormat)
                : null;
        if (poolKey.HasValue && TryPopPooledTexture(poolKey.Value, out var pooled))
        {
            pooled.Category = defaultCategory;
            int reusedId;
            try
            {
                reusedId = _textures.Add(pooled);
            }
            catch
            {
                _lifetime.UntrackPooledIdle(pooled.EstimatedBytes);
                _ = ReleaseTextureResourceCom(pooled, releaseImmediately: false);
                throw;
            }
            _lifetime.UntrackPooledIdle(pooled.EstimatedBytes);
            _lifetime.TrackCategory(defaultCategory, pooled.EstimatedBytes, isComputeTexture);
            return new GpuTextureHandle(reusedId);
        }

        nint image;
        bool hasKeyedMutex = false;
        if (!generateMips && !initialData.IsEmpty && !subresources.IsEmpty)
        {
            var levels = stackalloc SubresourceData[subresources.Length];
            fixed (byte* data = initialData)
            {
                for (int i = 0; i < subresources.Length; i++)
                {
                    var sub = subresources[i];
                    levels[i] = new SubresourceData
                    {
                        Data = data + sub.Offset,
                        RowPitch = checked((uint)sub.RowPitch),
                        SlicePitch = checked((uint)sub.SlicePitch)
                    };
                }
                image = CreateRawTexture(effectiveDesc, dxgiFormat, usage, bindFlags, isCubeResource, generateMips: false, levels, out hasKeyedMutex);
            }
        }
        else
        {
            image = CreateRawTexture(effectiveDesc, dxgiFormat, usage, bindFlags, isCubeResource, generateMips, null, out hasKeyedMutex);
        }

        long estimatedBytes;
        int id;
        nint keyedMutex = 0, shaderView = 0, renderView = 0, depthView = 0, unorderedView = 0;
        try
        {
            nint sharedHandle = 0;
            if (desc.SharedKeyedMutex && desc.Dimension != ShaderPreviewTextureDimension.Texture3D)
            {
                sharedHandle = QuerySharedHandle(image);
                if (hasKeyedMutex)
                {
                    keyedMutex = QueryKeyedMutex(image);
                }
            }

            D3D11SrvKind srvKind = D3D11SrvKind.None;
            bool supportsSampleCmp = false;
            if ((desc.Usage & PreviewTextureUsage.ShaderResource) != 0)
            {
                int srvFormat;
                if (desc.Format == PreviewTextureFormat.Depth32Float || desc.Format == PreviewTextureFormat.Depth24Stencil8)
                {
                    srvFormat = desc.Format == PreviewTextureFormat.Depth24Stencil8
                        ? DxgiR24UnormX8Typeless
                        : depth32Stencil8 ? DxgiR32FloatX8X24Typeless : DxgiR32Float;
                    bool is2DArray = desc.Dimension == ShaderPreviewTextureDimension.Texture2DArray && desc.SampleCount == 1;
                    shaderView = is2DArray
                        ? CreateTexture2DArrayView(image, srvFormat, effectiveDesc.MipLevels, desc.ArraySize)
                        : CreateDepthShaderView(image, srvFormat, desc.SampleCount);
                    srvKind = is2DArray
                        ? D3D11SrvKind.Texture2DArray
                        : (desc.SampleCount == 1 ? D3D11SrvKind.Texture2D : D3D11SrvKind.Texture2DMS);
                }
                else if (cube)
                {
                    srvFormat = dxgiFormat;
                    shaderView = CreateCubeView(image, dxgiFormat, effectiveDesc.MipLevels);
                    srvKind = D3D11SrvKind.TextureCube;
                }
                else if (cubeArray)
                {
                    srvFormat = dxgiFormat;
                    shaderView = CreateCubeArrayView(image, dxgiFormat, effectiveDesc.MipLevels, desc.ArraySize / 6);
                    srvKind = D3D11SrvKind.TextureCubeArray;
                }
                else if (desc.Dimension == ShaderPreviewTextureDimension.Texture2DArray)
                {
                    srvFormat = dxgiFormat;
                    shaderView = CreateTexture2DArrayView(image, dxgiFormat, effectiveDesc.MipLevels, desc.ArraySize);
                    srvKind = D3D11SrvKind.Texture2DArray;
                }
                else
                {
                    srvFormat = dxgiFormat;
                    shaderView = CreateShaderView(image);
                    srvKind = desc.Dimension == ShaderPreviewTextureDimension.Texture3D
                        ? D3D11SrvKind.Texture3D
                        : desc.ArraySize > 1
                            ? (desc.SampleCount > 1 ? D3D11SrvKind.Texture2DMSArray : D3D11SrvKind.Texture2DArray)
                            : (desc.SampleCount > 1 ? D3D11SrvKind.Texture2DMS : D3D11SrvKind.Texture2D);
                }
                supportsSampleCmp = SupportsFormatSampleCmp(srvFormat);
            }

            if (generateMips && !initialData.IsEmpty)
            {
                int sliceCount = desc.Dimension == ShaderPreviewTextureDimension.Texture3D
                    ? 1
                    : (isCubeResource ? Math.Max(6, desc.ArraySize) : Math.Max(1, desc.ArraySize));
                uint fallbackRowPitch = checked((uint)(desc.Width * PreviewTextureFormatInfo.GetBytesPerBlock(effectiveFormat)));
                uint fallbackDepthPitch = desc.Dimension == ShaderPreviewTextureDimension.Texture3D
                    ? checked(fallbackRowPitch * (uint)desc.Height)
                    : 0u;
                for (int slice = 0; slice < sliceCount; slice++)
                {
                    int srcSubIdx = subresources.Length == sliceCount ? slice : slice * Math.Max(1, desc.MipLevels);
                    ReadOnlySpan<byte> mip0Data;
                    uint mip0RowPitch;
                    uint mip0DepthPitch;
                    if (!subresources.IsEmpty)
                    {
                        if (srcSubIdx >= subresources.Length)
                            break;
                        var sub0 = subresources[srcSubIdx];
                        mip0Data = initialData.Slice(sub0.Offset, sub0.Length);
                        mip0RowPitch = checked((uint)sub0.RowPitch);
                        mip0DepthPitch = desc.Dimension == ShaderPreviewTextureDimension.Texture3D
                            ? checked((uint)sub0.SlicePitch)
                            : 0u;
                    }
                    else if (slice == 0)
                    {
                        mip0Data = initialData;
                        mip0RowPitch = fallbackRowPitch;
                        mip0DepthPitch = fallbackDepthPitch;
                    }
                    else
                    {
                        break;
                    }
                    uint dstSubresource = checked((uint)(slice * effectiveDesc.MipLevels));
                    fixed (byte* mip0Ptr = mip0Data)
                    {
                        UpdateResource(image, mip0Ptr, mip0RowPitch, dstSubresource, mip0DepthPitch);
                    }
                }
                GenerateMipsRaw(shaderView);
            }

            renderView = (desc.Usage & PreviewTextureUsage.RenderTarget) != 0 ? CreateRenderView(image) : 0;
            if ((desc.Usage & PreviewTextureUsage.DepthStencil) != 0)
            {
                depthView = depth32Stencil8
                    ? CreateDepth32Stencil8View(image, checked((uint)desc.SampleCount))
                    : depth24Stencil8Typeless
                        ? CreateDepth24Stencil8View(image, checked((uint)desc.SampleCount))
                        : desc.Format == PreviewTextureFormat.Depth32Float
                            ? CreateDepth32View(image, checked((uint)desc.SampleCount))
                            : CreateDepthView(image);
            }
            unorderedView = (desc.Usage & PreviewTextureUsage.UnorderedAccess) != 0 ? CreateUnorderedTextureView(image) : 0;

            estimatedBytes = PreviewMemoryMetrics.EstimateTextureBytes(effectiveDesc);
            id = _textures.Add(new TextureResource(image, shaderView, renderView, depthView, unorderedView, effectiveDesc, dxgiFormat, sharedHandle, keyedMutex, estimatedBytes, srvKind, supportsSampleCmp, defaultCategory, poolKey));
        }
        catch
        {
            _lifetime.ReleaseTracked(unorderedView);
            _lifetime.ReleaseTracked(depthView);
            _lifetime.ReleaseTracked(renderView);
            _lifetime.ReleaseTracked(shaderView);
            _lifetime.ReleaseTracked(keyedMutex);
            _lifetime.ReleaseTracked(image);
            throw;
        }
        _lifetime.TrackCategory(defaultCategory, estimatedBytes, isComputeTexture);
        return new GpuTextureHandle(id);
    }

    private GpuTextureHandle CreateCpuDecodedTexture(
        PreviewTextureDesc desc,
        PreviewTextureFormat sourceFormat,
        ReadOnlySpan<byte> initialData,
        ReadOnlySpan<PreviewTextureSubresource> subresources)
    {
        PreviewTextureFormat targetFormat = sourceFormat switch
        {
            PreviewTextureFormat.Bc6hUf16 => PreviewTextureFormat.Rgba16Float,
            PreviewTextureFormat.EacR11Unorm => PreviewTextureFormat.R16Unorm,
            PreviewTextureFormat.EacR11Snorm => PreviewTextureFormat.R16Float,
            PreviewTextureFormat.EacRg11Unorm or PreviewTextureFormat.EacRg11Snorm => PreviewTextureFormat.Rg16Float,
            _ => PreviewTextureFormat.Bgra8Unorm
        };
        int targetBpp = PreviewTextureFormatInfo.GetBytesPerBlock(targetFormat);
        bool targetSrgb = desc.Srgb && targetFormat == PreviewTextureFormat.Bgra8Unorm && !PreviewTextureFormatInfo.IsEac(sourceFormat);
        var targetDesc = desc with
        {
            Format = targetFormat,
            Srgb = targetSrgb,
            BgraOrder = false,
            GenerateMips = false
        };
        if (initialData.IsEmpty)
        {
            return CreateTexture(targetDesc, default, default);
        }

        int mips = Math.Max(1, desc.MipLevels);
        int layers = desc.Dimension switch
        {
            ShaderPreviewTextureDimension.Cube => 6,
            ShaderPreviewTextureDimension.TextureCubeArray or ShaderPreviewTextureDimension.Texture2DArray => Math.Max(1, desc.ArraySize),
            _ => 1
        };
        bool is3D = desc.Dimension == ShaderPreviewTextureDimension.Texture3D;
        int baseDepth = is3D ? Math.Max(1, desc.Depth) : 1;
        int subCount = checked(layers * mips);

        long totalBytesLong = 0;
        for (int layer = 0; layer < layers; layer++)
        {
            for (int mip = 0; mip < mips; mip++)
            {
                int w = Math.Max(1, desc.Width >> mip);
                int h = Math.Max(1, desc.Height >> mip);
                int d = is3D ? Math.Max(1, baseDepth >> mip) : 1;
                totalBytesLong = checked(totalBytesLong + (long)w * h * d * targetBpp);
            }
        }
        if (totalBytesLong <= 0 || totalBytesLong > Array.MaxLength)
        {
            throw new InvalidDataException($"Decoded texture buffer size exceeds supported limits ({desc.Width}x{desc.Height}).");
        }

        int totalBytes = checked((int)totalBytesLong);
        byte[] decodedBuffer = BigArrayPool<byte>.Shared.Rent(totalBytes);
        PreviewTextureSubresource[]? rentedSubs = subCount > 32
            ? ArrayPool<PreviewTextureSubresource>.Shared.Rent(subCount)
            : null;
        Span<PreviewTextureSubresource> decodedSubs = rentedSubs != null
            ? rentedSubs.AsSpan(0, subCount)
            : stackalloc PreviewTextureSubresource[subCount];

        try
        {
            int dstOffset = 0;
            for (int layer = 0; layer < layers; layer++)
            {
                for (int mip = 0; mip < mips; mip++)
                {
                    int w = Math.Max(1, desc.Width >> mip);
                    int h = Math.Max(1, desc.Height >> mip);
                    int d = is3D ? Math.Max(1, baseDepth >> mip) : 1;
                    int subIndex = layer * mips + mip;
                    ReadOnlySpan<byte> srcSlice = subresources.IsEmpty
                        ? (subIndex == 0 ? initialData : default)
                        : (uint)subIndex < (uint)subresources.Length
                            ? initialData.Slice(subresources[subIndex].Offset, subresources[subIndex].Length)
                            : throw new InvalidDataException($"Missing subresource descriptor at index {subIndex}.");

                    int rowPitch = checked(w * targetBpp);
                    int slicePitch = checked(rowPitch * h);
                    int length = checked(slicePitch * d);
                    Span<byte> dstSpan = decodedBuffer.AsSpan(dstOffset, length);
                    if (srcSlice.IsEmpty)
                    {
                        dstSpan.Clear();
                    }
                    else if (is3D)
                    {
                        int srcSliceBytes = PreviewTextureFormatInfo.ComputeCompressedSliceBytes(sourceFormat, w, h);
                        for (int z = 0; z < d; z++)
                        {
                            DecodeCpuSlicePreservingPrecision(
                                sourceFormat,
                                srcSlice.Slice(z * srcSliceBytes, srcSliceBytes),
                                w,
                                h,
                                dstSpan.Slice(z * slicePitch, slicePitch));
                        }
                    }
                    else
                    {
                        DecodeCpuSlicePreservingPrecision(sourceFormat, srcSlice, w, h, dstSpan);
                    }

                    decodedSubs[subIndex] = new PreviewTextureSubresource(dstOffset, length, rowPitch, slicePitch);
                    dstOffset += length;
                }
            }

            return CreateTexture(targetDesc, decodedBuffer.AsSpan(0, totalBytes), decodedSubs);
        }
        finally
        {
            if (rentedSubs != null)
            {
                ArrayPool<PreviewTextureSubresource>.Shared.Return(rentedSubs);
            }
            BigArrayPool<byte>.Shared.Return(decodedBuffer);
        }
    }

    private static void DecodeCpuSlicePreservingPrecision(
        PreviewTextureFormat format,
        ReadOnlySpan<byte> compressed,
        int width,
        int height,
        Span<byte> destination)
    {
        switch (format)
        {
            case PreviewTextureFormat.Bc6hUf16:
                Shaders.Textures.ShaderTextureFallbackDecoder.DecodeBc6hToRgba16Float(compressed, width, height, destination, isSigned: false);
                break;
            case PreviewTextureFormat.EacR11Unorm:
                Shaders.Textures.ShaderTextureFallbackDecoder.DecodeEacR11ToR16Unorm(compressed, width, height, destination);
                break;
            case PreviewTextureFormat.EacR11Snorm:
                Shaders.Textures.ShaderTextureFallbackDecoder.DecodeEacR11SnormToR16Float(compressed, width, height, destination);
                break;
            case PreviewTextureFormat.EacRg11Unorm:
                Shaders.Textures.ShaderTextureFallbackDecoder.DecodeEacRg11ToRg16Float(compressed, width, height, destination);
                break;
            case PreviewTextureFormat.EacRg11Snorm:
                Shaders.Textures.ShaderTextureFallbackDecoder.DecodeEacRg11SnormToRg16Float(compressed, width, height, destination);
                break;
            default:
                PreviewTextureFormatInfo.DecodeCompressedSliceToBgra8(format, compressed, width, height, destination);
                break;
        }
    }

    public void GenerateTextureMips(GpuTextureHandle texture)
    {
        var resource = GetTexture(texture);
        if (!resource.Desc.GenerateMips || resource.Desc.MipLevels <= 1 || resource.ShaderView == 0 || resource.RenderView == 0)
            throw new InvalidOperationException("The Direct3D render target has no mip chain.");
        GenerateMipsRaw(resource.ShaderView);
    }

    public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0)
    {
        ActiveProfiler?.RecordUpload(pixels.Length);
        var resource = GetTexture(texture);
        uint subresource = checked((uint)(mipLevel + arraySlice * resource.Desc.MipLevels));
        fixed (byte* bytes = pixels)
        {
            UpdateResource(resource.Image, bytes, checked((uint)rowPitch), subresource);
        }
        if (mipLevel == 0 && resource.Desc.GenerateMips && resource.ShaderView != 0 && resource.Desc.MipLevels > 1)
        {
            GenerateMipsRaw(resource.ShaderView);
        }
    }

    private nint CreateRawTexture(PreviewTextureDesc desc, int dxgiFormat, uint usage, uint bindFlags, bool cube, bool generateMips, SubresourceData* initialData, out bool hasKeyedMutex)
    {
        hasKeyedMutex = false;
        if (desc.Dimension == ShaderPreviewTextureDimension.Texture3D)
        {
            return CreateTexture3DRaw(new Texture3DDesc
            {
                Width = checked((uint)desc.Width),
                Height = checked((uint)desc.Height),
                Depth = checked((uint)Math.Max(1, desc.Depth)),
                MipLevels = checked((uint)desc.MipLevels),
                Format = dxgiFormat,
                Usage = usage,
                BindFlags = bindFlags,
                MiscFlags = generateMips ? MiscGenerateMips : 0u
            }, initialData);
        }

        uint baseMisc = (cube ? MiscTextureCube : 0u) | (generateMips ? MiscGenerateMips : 0u);
        uint arraySize = cube ? checked((uint)Math.Max(6, desc.ArraySize)) : checked((uint)desc.ArraySize);
        var texDesc = new TextureDesc
        {
            Width = checked((uint)desc.Width),
            Height = checked((uint)desc.Height),
            MipLevels = checked((uint)desc.MipLevels),
            ArraySize = arraySize,
            Format = dxgiFormat,
            SampleCount = checked((uint)Math.Max(1, desc.SampleCount)),
            Usage = usage,
            BindFlags = bindFlags,
            MiscFlags = baseMisc
        };

        if (desc.SharedKeyedMutex)
        {
            texDesc.MiscFlags = baseMisc | MiscSharedKeyedMutex;
            if (TryCreateTexture2DRaw(texDesc, initialData, out nint keyedTexture))
            {
                hasKeyedMutex = true;
                return keyedTexture;
            }
            texDesc.MiscFlags = baseMisc | MiscShared;
        }

        return CreateTexture2DRaw(texDesc, initialData);
    }

    private bool TryCreateTexture2DRaw(TextureDesc desc, SubresourceData* initialData, out nint texture)
    {
        nint created = 0;
        var create = (delegate* unmanaged[Stdcall]<nint, TextureDesc*, SubresourceData*, nint*, int>)Slot(_device, 5);
        int hr = create(_device, &desc, initialData, &created);
        if (hr >= 0 && created != 0)
        {
            _lifetime.TrackResource(created);
            texture = created;
            return true;
        }
        Release(created);
        texture = 0;
        return false;
    }

    private void UpdateResource(nint resource, void* data, uint rowPitch, uint subresource = 0, uint depthPitch = 0)
    {
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, void*, void*, uint, uint, void>)Slot(_context, 48))(
            _context, resource, subresource, null, data, rowPitch, depthPitch);
        _hasUnflushedCommands = true;
    }

    private void GenerateMipsRaw(nint shaderView)
    {
        ((delegate* unmanaged[Stdcall]<nint, nint, void>)Slot(_context, 54))(_context, shaderView);
        _hasUnflushedCommands = true;
    }

    private static long EstimateDxgiFormatBytesPerBlock(int dxgiFormat) => dxgiFormat switch
    {
        DxgiRgba32Float => 16L,
        DxgiRgba16Float or DxgiR32G8X24Typeless or DxgiD32FloatS8X24Uint or DxgiR32FloatX8X24Typeless => 8L,
        DxgiR8Unorm or DxgiA8Unorm => 1L,
        DxgiRg8Unorm or DxgiR16Float or DxgiR16Unorm or DxgiR16Uint or DxgiB5G6R5Unorm or DxgiB4G4R4A4Unorm => 2L,
        DxgiBc1Unorm or DxgiBc1UnormSrgb or DxgiBc4Unorm => 8L,
        DxgiBc2Unorm or DxgiBc2UnormSrgb or DxgiBc3Unorm or DxgiBc3UnormSrgb
            or DxgiBc5Unorm or DxgiBc6hUf16 or DxgiBc7Unorm or DxgiBc7UnormSrgb => 16L,
        _ => 4L
    };

    private static bool IsBlockCompressedDxgiFormat(int dxgiFormat) => dxgiFormat is
        DxgiBc1Unorm or DxgiBc1UnormSrgb or DxgiBc2Unorm or DxgiBc2UnormSrgb
        or DxgiBc3Unorm or DxgiBc3UnormSrgb or DxgiBc4Unorm or DxgiBc5Unorm
        or DxgiBc6hUf16 or DxgiBc7Unorm or DxgiBc7UnormSrgb;

    private static long EstimateRawTexture2DBytes(in TextureDesc desc)
    {
        long w = Math.Max(1L, desc.Width);
        long h = Math.Max(1L, desc.Height);
        long bpb = EstimateDxgiFormatBytesPerBlock(desc.Format);
        bool bc = IsBlockCompressedDxgiFormat(desc.Format);
        uint mips = Math.Max(1u, desc.MipLevels);
        long perSlice = 0L;
        for (uint mip = 0; mip < mips; mip++)
        {
            long bw = bc ? Math.Max(1L, (w + 3L) / 4L) : w;
            long bh = bc ? Math.Max(1L, (h + 3L) / 4L) : h;
            perSlice = GpuMemoryMath.SaturatingAdd(perSlice, bw * bh * bpb);
            w = Math.Max(1L, w >> 1);
            h = Math.Max(1L, h >> 1);
        }
        return perSlice * Math.Max(1L, desc.ArraySize) * Math.Max(1L, desc.SampleCount);
    }

    private static long EstimateRawTexture3DBytes(in Texture3DDesc desc)
    {
        long w = Math.Max(1L, desc.Width);
        long h = Math.Max(1L, desc.Height);
        long d = Math.Max(1L, desc.Depth);
        long bpb = EstimateDxgiFormatBytesPerBlock(desc.Format);
        bool bc = IsBlockCompressedDxgiFormat(desc.Format);
        uint mips = Math.Max(1u, desc.MipLevels);
        long total = 0L;
        for (uint mip = 0; mip < mips; mip++)
        {
            long bw = bc ? Math.Max(1L, (w + 3L) / 4L) : w;
            long bh = bc ? Math.Max(1L, (h + 3L) / 4L) : h;
            total = GpuMemoryMath.SaturatingAdd(total, bw * bh * d * bpb);
            w = Math.Max(1L, w >> 1);
            h = Math.Max(1L, h >> 1);
            d = Math.Max(1L, d >> 1);
        }
        return total;
    }

    private nint CreateTexture2DRaw(TextureDesc desc, SubresourceData* initialData = null)
    {
        long requestedBytes = EstimateRawTexture2DBytes(in desc);
        var create = (delegate* unmanaged[Stdcall]<nint, TextureDesc*, SubresourceData*, nint*, int>)Slot(_device, 5);
        nint texture = 0;
        int hr = create(_device, &desc, initialData, &texture);
        if (hr >= 0 && texture != 0)
        {
            _lifetime.TrackResource(texture);
            return texture;
        }
        Release(texture);
        if (IsOutOfMemory(hr) && TryRecoverFromOom(requestedBytes))
        {
            texture = 0;
            hr = create(_device, &desc, initialData, &texture);
            if (hr >= 0 && texture != 0)
            {
                _lifetime.TrackResource(texture);
                return texture;
            }
            Release(texture);
            return Keep(hr, 0, "create a texture", requestedBytes, recoveryAttempted: true);
        }
        return Keep(hr, 0, "create a texture", requestedBytes, recoveryAttempted: false);
    }

    private nint CreateTexture3DRaw(Texture3DDesc desc, SubresourceData* initialData)
    {
        long requestedBytes = EstimateRawTexture3DBytes(in desc);
        var create = (delegate* unmanaged[Stdcall]<nint, Texture3DDesc*, SubresourceData*, nint*, int>)Slot(_device, 6);
        nint texture = 0;
        int hr = create(_device, &desc, initialData, &texture);
        if (hr >= 0 && texture != 0)
        {
            _lifetime.TrackResource(texture);
            return texture;
        }
        Release(texture);
        if (IsOutOfMemory(hr) && TryRecoverFromOom(requestedBytes))
        {
            texture = 0;
            hr = create(_device, &desc, initialData, &texture);
            if (hr >= 0 && texture != 0)
            {
                _lifetime.TrackResource(texture);
                return texture;
            }
            Release(texture);
            return Keep(hr, 0, "create a 3D texture", requestedBytes, recoveryAttempted: true);
        }
        return Keep(hr, 0, "create a 3D texture", requestedBytes, recoveryAttempted: false);
    }

    private TextureResource GetTexture(GpuTextureHandle handle) =>
        _textures.TryGet(handle.Id, out var resource) ? resource : throw new InvalidOperationException("Invalid texture handle.");

    public void DestroyTexture(GpuTextureHandle handle)
    {
        if (handle.IsValid && _textures.Remove(handle.Id, out var resource))
        {
            bool invalidateTargets = resource.DepthView != 0 && resource.DepthView == _boundDepth;
            if (!invalidateTargets && (_hasBoundTargets || _hasBoundOmAppendUav))
            {
                for (int i = 0; i < _boundRtvCount; i++)
                {
                    nint boundRtv = _boundRtvs[i];
                    if (boundRtv == 0)
                    {
                        continue;
                    }
                    if (resource.RenderView != 0 && boundRtv == resource.RenderView)
                    {
                        invalidateTargets = true;
                        break;
                    }
                    if (resource.SubresourceRenderViews != null)
                    {
                        foreach (nint subRtv in resource.SubresourceRenderViews.Values)
                        {
                            if (subRtv != 0 && subRtv == boundRtv)
                            {
                                invalidateTargets = true;
                                break;
                            }
                        }
                        if (invalidateTargets)
                        {
                            break;
                        }
                    }
                }
            }
            if (invalidateTargets)
            {
                if (_hasBoundOmAppendUav)
                {
                    ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, uint, uint, nint*, uint*, void>)Slot(_context, 34))(
                        _context, 0, null, 0, 0, 0, null, null);
                }
                else
                {
                    ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, void>)Slot(_context, 33))(
                        _context, 0, null, 0);
                }
                _hasBoundTargets = false;
                _hasBoundOmAppendUav = false;
                _boundOmAppendResource = 0;
                _boundRtvCount = 0;
                Array.Clear(_boundRtvs);
                Array.Clear(_boundRtvResources);
                Array.Fill(_boundRtvMips, -1);
                _boundDepth = 0;
                _boundDepthResource = 0;
                _boundDepthMip = -1;
            }
            if (resource.ShaderView != 0)
            {
                UnbindBoundSrvByView(resource.ShaderView);
            }
            if (resource.UnorderedView != 0)
            {
                UnbindBoundCsUavByView(resource.UnorderedView);
            }
            if (resource.PerMipShaderViews != null)
            {
                foreach (nint mipSrv in resource.PerMipShaderViews.Values)
                {
                    if (mipSrv != 0)
                    {
                        UnbindBoundSrvByView(mipSrv);
                    }
                }
            }
            if (resource.PerMipUnorderedViews != null)
            {
                foreach (nint mipUav in resource.PerMipUnorderedViews.Values)
                {
                    if (mipUav != 0)
                    {
                        UnbindBoundCsUavByView(mipUav);
                    }
                }
            }
            _lifetime.UntrackCategory(
                resource.Category,
                resource.EstimatedBytes,
                isComputeTexture: resource.Category == GpuMemoryCategory.ComputeResources);
            if (!_disposed && resource.PoolKey.HasValue)
            {
                ReturnTextureToPool(resource);
                return;
            }
            ReleaseTextureResourceCom(resource, releaseImmediately: false);
        }
    }

    private bool ReleaseTextureResourceCom(TextureResource resource, bool releaseImmediately)
    {
        bool ReleaseOne(nint ptr, long byteWeight = 0L)
        {
            if (ptr == 0)
            {
                return false;
            }
            if (releaseImmediately || _disposed)
            {
                _lifetime.ReleaseTracked(ptr);
                return true;
            }
            return ReleaseOrDefer(ptr, byteWeight);
        }

        if (resource.PerMipShaderViews != null)
        {
            foreach (nint mipSrv in resource.PerMipShaderViews.Values)
            {
                _ = ReleaseOne(mipSrv);
            }
            resource.PerMipShaderViews.Clear();
        }
        if (resource.PerMipUnorderedViews != null)
        {
            foreach (nint mipUav in resource.PerMipUnorderedViews.Values)
            {
                _ = ReleaseOne(mipUav);
            }
            resource.PerMipUnorderedViews.Clear();
        }
        if (resource.SubresourceRenderViews != null)
        {
            foreach (nint subRtv in resource.SubresourceRenderViews.Values)
            {
                _ = ReleaseOne(subRtv);
            }
            resource.SubresourceRenderViews.Clear();
        }
        _ = ReleaseOne(resource.KeyedMutex);
        _ = ReleaseOne(resource.UnorderedView);
        _ = ReleaseOne(resource.DepthView);
        _ = ReleaseOne(resource.RenderView);
        _ = ReleaseOne(resource.ShaderView);
        return ReleaseOne(resource.Image, resource.EstimatedBytes);
    }

    private bool TryPopPooledTexture(TexturePoolKey key, out TextureResource resource)
    {
        if (_renderTargetPool.TryGetValue(key, out var stack) && stack.Count > 0)
        {
            resource = stack.Pop().Resource;
            if (stack.Count == 0)
            {
                _renderTargetPool.Remove(key);
            }
            return true;
        }
        resource = null!;
        return false;
    }

    private void ReturnTextureToPool(TextureResource resource)
    {
        var key = resource.PoolKey!.Value;
        if (!_renderTargetPool.TryGetValue(key, out var stack))
        {
            stack = new Stack<PooledTextureEntry>(2);
            _renderTargetPool.Add(key, stack);
        }
        stack.Push(new PooledTextureEntry(resource, _maintenanceEpoch));
        _lifetime.TrackPooledIdle(resource.EstimatedBytes);
    }

    private (long ReclaimedBytes, int ReleasedCount) TrimTexturePool(long maxIdleEpochs, bool releaseImmediately)
    {
        if (_renderTargetPool.Count == 0)
        {
            return (0L, 0);
        }
        long reclaimedBytes = 0L;
        int releasedCount = 0;
        List<TexturePoolKey>? emptyKeys = null;
        List<PooledTextureEntry>? survivors = null;

        foreach (var (key, stack) in _renderTargetPool)
        {
            if (maxIdleEpochs <= 0L)
            {
                while (stack.Count > 0)
                {
                    var entry = stack.Pop();
                    _lifetime.UntrackPooledIdle(entry.Resource.EstimatedBytes);
                    if (ReleaseTextureResourceCom(entry.Resource, releaseImmediately))
                    {
                        reclaimedBytes = GpuMemoryMath.SaturatingAdd(reclaimedBytes, entry.Resource.EstimatedBytes);
                    }
                    releasedCount++;
                }
                (emptyKeys ??= []).Add(key);
                continue;
            }

            survivors?.Clear();
            while (stack.Count > 0)
            {
                var entry = stack.Pop();
                if (_maintenanceEpoch - entry.IdleSinceEpoch >= maxIdleEpochs)
                {
                    _lifetime.UntrackPooledIdle(entry.Resource.EstimatedBytes);
                    if (ReleaseTextureResourceCom(entry.Resource, releaseImmediately))
                    {
                        reclaimedBytes = GpuMemoryMath.SaturatingAdd(reclaimedBytes, entry.Resource.EstimatedBytes);
                    }
                    releasedCount++;
                }
                else
                {
                    (survivors ??= []).Add(entry);
                }
            }
            if (survivors != null && survivors.Count > 0)
            {
                for (int i = survivors.Count - 1; i >= 0; i--)
                {
                    stack.Push(survivors[i]);
                }
            }
            else
            {
                (emptyKeys ??= []).Add(key);
            }
        }

        if (emptyKeys != null)
        {
            for (int i = 0; i < emptyKeys.Count; i++)
            {
                _renderTargetPool.Remove(emptyKeys[i]);
            }
        }
        return (reclaimedBytes, releasedCount);
    }

    private void GetTexturePoolStats(out long pooledBytes, out long largestEntryBytes, out int entryCount)
    {
        pooledBytes = 0L;
        largestEntryBytes = 0L;
        entryCount = 0;
        foreach (var stack in _renderTargetPool.Values)
        {
            foreach (var entry in stack)
            {
                long bytes = entry.Resource.EstimatedBytes;
                pooledBytes = GpuMemoryMath.SaturatingAdd(pooledBytes, bytes);
                if (bytes > largestEntryBytes)
                {
                    largestEntryBytes = bytes;
                }
                entryCount++;
            }
        }
    }

    private void TagTextureCategoryCore(GpuTextureHandle handle, GpuMemoryCategory category)
    {
        if (!GpuMemoryCategoryInfo.IsValid(category))
        {
            throw new ArgumentOutOfRangeException(nameof(category), category, "Unknown GPU memory category.");
        }
        if (!handle.IsValid || !_textures.TryGet(handle.Id, out var resource) || resource.Category == category)
        {
            return;
        }
        _lifetime.ReclassifyCategory(
            resource.Category,
            category,
            resource.EstimatedBytes,
            oldIsComputeTexture: resource.Category == GpuMemoryCategory.ComputeResources,
            newIsComputeTexture: category == GpuMemoryCategory.ComputeResources);
        resource.Category = category;
    }

    private void UnbindBoundSrvByView(nint view)
    {
        if (view == 0)
        {
            return;
        }
        for (int stage = 0; stage < StageCount; stage++)
        {
            UInt128 mask = _boundSrvStageMask[stage];
            if (mask == 0)
            {
                continue;
            }
            int stageBase = stage * ShaderResourceSlots;
            int method = GetShaderResourceMethodSlot((ShaderPreviewProgramKind)stage);
            while (mask != 0)
            {
                int slot = (int)UInt128.TrailingZeroCount(mask);
                UInt128 bit = UInt128.One << slot;
                mask &= ~bit;
                int idx = stageBase + slot;
                if (_boundSrvs[idx].View == view)
                {
                    _boundSrvs[idx] = default;
                    _boundSrvStageMask[stage] &= ~bit;
                    Bind(0, slot, method);
                }
            }
        }
    }

    private void UnbindBoundCsUavByView(nint view)
    {
        if (view == 0 || _boundCsUavMask == 0)
        {
            return;
        }
        ulong mask = _boundCsUavMask;
        nint nullUav = 0;
        while (mask != 0)
        {
            int slot = BitOperations.TrailingZeroCount(mask);
            mask &= mask - 1;
            if (_boundCsUavs[slot] == view)
            {
                _boundCsUavs[slot] = 0;
                _boundCsUavResources[slot] = 0;
                _boundCsUavMips[slot] = -1;
                _boundCsUavMask &= ~(1UL << slot);
                ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, void>)Slot(_context, 68))(
                    _context, (uint)slot, 1, &nullUav, null);
            }
        }
    }

    private readonly record struct TexturePoolKey(PreviewTextureDesc Desc, int DxgiFormat);
    private readonly record struct PooledTextureEntry(TextureResource Resource, long IdleSinceEpoch);

    private sealed class TextureResource(nint image, nint shaderView, nint renderView, nint depthView,
        nint unorderedView, PreviewTextureDesc desc, int dxgiFormat, nint sharedHandle, nint keyedMutex, long estimatedBytes,
        D3D11SrvKind srvKind, bool supportsSampleCmp, GpuMemoryCategory category, TexturePoolKey? poolKey)
    {
        public nint Image { get; } = image;
        public nint ShaderView { get; } = shaderView;
        public nint RenderView { get; } = renderView;
        public nint DepthView { get; } = depthView;
        public nint UnorderedView { get; } = unorderedView;
        public PreviewTextureDesc Desc { get; } = desc;
        public int DxgiFormat { get; } = dxgiFormat;
        public nint SharedHandle { get; } = sharedHandle;
        public nint KeyedMutex { get; } = keyedMutex;
        public long EstimatedBytes { get; } = estimatedBytes;
        public D3D11SrvKind SrvKind { get; } = srvKind;
        public bool SupportsSampleCmp { get; } = supportsSampleCmp;
        public GpuMemoryCategory Category { get; set; } = category;
        public TexturePoolKey? PoolKey { get; } = poolKey;
        public Dictionary<(int ArraySlice, int MipSlice), nint>? SubresourceRenderViews { get; set; }
        public Dictionary<int, nint>? PerMipShaderViews { get; set; }
        public Dictionary<int, nint>? PerMipUnorderedViews { get; set; }
    }
}
