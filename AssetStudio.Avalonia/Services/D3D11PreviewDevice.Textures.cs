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
        PreviewTextureFormat effectiveFormat = desc.BgraOrder && desc.Format == PreviewTextureFormat.Rgba8Unorm
            ? PreviewTextureFormat.Bgra8Unorm
            : desc.Format;
        if (PreviewTextureFormatInfo.IsEtc2OrEac(effectiveFormat) || PreviewTextureFormatInfo.IsAstcLdr(effectiveFormat))
        {
            return CreateCpuDecodedTexture(desc, effectiveFormat, initialData, subresources);
        }
        int dxgiFormat = depth32Stencil8 ? DxgiR32G8X24Typeless : ToDxgiFormat(effectiveFormat, desc.Srgb);
        bool generateMips = desc.GenerateMips
            && desc.Dimension == ShaderPreviewTextureDimension.Texture2D
            && desc.SampleCount <= 1
            && desc.ArraySize == 1
            && !desc.SharedKeyedMutex
            && desc.MipLevels <= 1
            && (desc.Width > 1 || desc.Height > 1)
            && (desc.Usage & PreviewTextureUsage.ShaderResource) != 0
            && (desc.Usage & (PreviewTextureUsage.DepthStencil | PreviewTextureUsage.UnorderedAccess)) == 0
            && effectiveFormat is PreviewTextureFormat.Rgba8Unorm or PreviewTextureFormat.Bgra8Unorm
                or PreviewTextureFormat.Rgba16Float or PreviewTextureFormat.Rgba32Float;
        int effectiveMipLevels = generateMips
            ? PreviewTextureFormatInfo.ComputeFullMipCount(desc.Width, desc.Height)
            : desc.MipLevels;
        PreviewTextureDesc effectiveDesc = generateMips
            ? desc with { MipLevels = effectiveMipLevels }
            : desc;

        uint bindFlags = 0;
        if ((desc.Usage & PreviewTextureUsage.ShaderResource) != 0) bindFlags |= BindShaderResource;
        if ((desc.Usage & PreviewTextureUsage.RenderTarget) != 0 || generateMips) bindFlags |= BindRenderTarget;
        if ((desc.Usage & PreviewTextureUsage.DepthStencil) != 0) bindFlags |= BindDepthStencil;
        if ((desc.Usage & PreviewTextureUsage.UnorderedAccess) != 0) bindFlags |= BindUnorderedAccess;

        bool canBeImmutable = !generateMips && !desc.Mutable && !desc.SharedKeyedMutex && !initialData.IsEmpty &&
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
                if (desc.Format == PreviewTextureFormat.Depth32Float)
                {
                    srvFormat = depth32Stencil8 ? DxgiR32FloatX8X24Typeless : DxgiR32Float;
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
                ReadOnlySpan<byte> mip0Data;
                uint mip0RowPitch;
                if (!subresources.IsEmpty)
                {
                    var sub0 = subresources[0];
                    mip0Data = initialData.Slice(sub0.Offset, sub0.Length);
                    mip0RowPitch = checked((uint)sub0.RowPitch);
                }
                else
                {
                    mip0Data = initialData;
                    mip0RowPitch = checked((uint)(desc.Width * PreviewTextureFormatInfo.GetBytesPerBlock(effectiveFormat)));
                }
                fixed (byte* mip0Ptr = mip0Data)
                {
                    UpdateResource(image, mip0Ptr, mip0RowPitch, subresource: 0);
                }
                GenerateMipsRaw(shaderView);
            }

            renderView = (desc.Usage & PreviewTextureUsage.RenderTarget) != 0 ? CreateRenderView(image) : 0;
            if ((desc.Usage & PreviewTextureUsage.DepthStencil) != 0)
            {
                depthView = depth32Stencil8
                    ? CreateDepth32Stencil8View(image, checked((uint)desc.SampleCount))
                    : desc.Format == PreviewTextureFormat.Depth32Float
                        ? CreateDepth32View(image, checked((uint)desc.SampleCount))
                        : CreateDepthView(image);
            }
            unorderedView = (desc.Usage & PreviewTextureUsage.UnorderedAccess) != 0 ? CreateUnorderedTextureView(image) : 0;

            estimatedBytes = PreviewMemoryMetrics.EstimateTextureBytes(effectiveDesc);
            id = _textures.Add(new TextureResource(image, shaderView, renderView, depthView, unorderedView, effectiveDesc, dxgiFormat, sharedHandle, keyedMutex, estimatedBytes, srvKind, supportsSampleCmp));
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
        _lifetime.TrackTexture(estimatedBytes);
        return new GpuTextureHandle(id);
    }

    private GpuTextureHandle CreateCpuDecodedTexture(
        PreviewTextureDesc desc,
        PreviewTextureFormat sourceFormat,
        ReadOnlySpan<byte> initialData,
        ReadOnlySpan<PreviewTextureSubresource> subresources)
    {
        bool targetSrgb = desc.Srgb && !PreviewTextureFormatInfo.IsEac(sourceFormat);
        var targetDesc = desc with
        {
            Format = PreviewTextureFormat.Bgra8Unorm,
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
                totalBytesLong = checked(totalBytesLong + (long)w * h * d * 4L);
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

                    int rowPitch = checked(w * 4);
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
                            PreviewTextureFormatInfo.DecodeCompressedSliceToBgra8(
                                sourceFormat,
                                srcSlice.Slice(z * srcSliceBytes, srcSliceBytes),
                                w,
                                h,
                                dstSpan.Slice(z * slicePitch, slicePitch));
                        }
                    }
                    else
                    {
                        PreviewTextureFormatInfo.DecodeCompressedSliceToBgra8(sourceFormat, srcSlice, w, h, dstSpan);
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
                BindFlags = bindFlags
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

    private void UpdateResource(nint resource, void* data, uint rowPitch, uint subresource = 0) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, void*, void*, uint, uint, void>)Slot(_context, 48))(
            _context, resource, subresource, null, data, rowPitch, 0);

    private void GenerateMipsRaw(nint shaderView) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, void>)Slot(_context, 54))(_context, shaderView);

    private nint CreateTexture2DRaw(TextureDesc desc, SubresourceData* initialData = null)
    {
        nint texture = 0;
        var create = (delegate* unmanaged[Stdcall]<nint, TextureDesc*, SubresourceData*, nint*, int>)Slot(_device, 5);
        return Keep(create(_device, &desc, initialData, &texture), texture, "create a texture");
    }

    private nint CreateTexture3DRaw(Texture3DDesc desc, SubresourceData* initialData)
    {
        nint texture = 0;
        var create = (delegate* unmanaged[Stdcall]<nint, Texture3DDesc*, SubresourceData*, nint*, int>)Slot(_device, 6);
        return Keep(create(_device, &desc, initialData, &texture), texture, "create a 3D texture");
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
                        _lifetime.ReleaseTracked(mipSrv);
                    }
                }
                resource.PerMipShaderViews.Clear();
            }
            if (resource.PerMipUnorderedViews != null)
            {
                foreach (nint mipUav in resource.PerMipUnorderedViews.Values)
                {
                    if (mipUav != 0)
                    {
                        UnbindBoundCsUavByView(mipUav);
                        _lifetime.ReleaseTracked(mipUav);
                    }
                }
                resource.PerMipUnorderedViews.Clear();
            }
            if (resource.SubresourceRenderViews != null)
            {
                foreach (nint subRtv in resource.SubresourceRenderViews.Values)
                {
                    _lifetime.ReleaseTracked(subRtv);
                }
                resource.SubresourceRenderViews.Clear();
            }
            _lifetime.ReleaseTracked(resource.KeyedMutex);
            _lifetime.ReleaseTracked(resource.UnorderedView);
            _lifetime.ReleaseTracked(resource.DepthView);
            _lifetime.ReleaseTracked(resource.RenderView);
            _lifetime.ReleaseTracked(resource.ShaderView);
            _lifetime.ReleaseTracked(resource.Image);
            _lifetime.UntrackTexture(resource.EstimatedBytes);
        }
    }

    private void UnbindBoundSrvByView(nint view)
    {
        if (view == 0)
        {
            return;
        }
        for (int stage = 0; stage < StageCount; stage++)
        {
            ulong mask = _boundSrvStageMask[stage];
            if (mask == 0)
            {
                continue;
            }
            int stageBase = stage * ShaderResourceSlots;
            int method = GetShaderResourceMethodSlot((ShaderPreviewProgramKind)stage);
            while (mask != 0)
            {
                int slot = BitOperations.TrailingZeroCount(mask);
                ulong bit = 1UL << slot;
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

    private sealed class TextureResource(nint image, nint shaderView, nint renderView, nint depthView,
        nint unorderedView, PreviewTextureDesc desc, int dxgiFormat, nint sharedHandle, nint keyedMutex, long estimatedBytes,
        D3D11SrvKind srvKind, bool supportsSampleCmp)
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
        public Dictionary<(int ArraySlice, int MipSlice), nint>? SubresourceRenderViews { get; set; }
        public Dictionary<int, nint>? PerMipShaderViews { get; set; }
        public Dictionary<int, nint>? PerMipUnorderedViews { get; set; }
    }
}
