using System;
using System.Collections.Generic;
using static AssetStudio.Avalonia.Services.D3D11Native;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D11PreviewDevice
{
    private nint GetRenderTargetView(TextureResource resource, int arraySlice, int mipSlice)
    {
        if (arraySlice < 0 && mipSlice == 0)
        {
            return resource.RenderView;
        }
        if ((resource.Desc.Usage & PreviewTextureUsage.RenderTarget) == 0)
        {
            throw new InvalidOperationException("Texture was not created with RenderTarget usage.");
        }
        if (mipSlice < 0 || mipSlice >= resource.Desc.MipLevels)
        {
            throw new ArgumentOutOfRangeException(nameof(mipSlice), mipSlice,
                $"Mip slice {mipSlice} is outside the texture mip range [0, {resource.Desc.MipLevels - 1}].");
        }

        int effectiveArraySize = resource.Desc.Dimension is ShaderPreviewTextureDimension.Cube or ShaderPreviewTextureDimension.TextureCubeArray
            ? Math.Max(6, resource.Desc.ArraySize)
            : Math.Max(1, resource.Desc.ArraySize);
        if (arraySlice >= effectiveArraySize)
        {
            throw new ArgumentOutOfRangeException(nameof(arraySlice), arraySlice,
                $"Array slice {arraySlice} is outside the texture array range [0, {effectiveArraySize - 1}].");
        }

        var key = (arraySlice, mipSlice);
        if (resource.SubresourceRenderViews != null && resource.SubresourceRenderViews.TryGetValue(key, out nint cached))
        {
            return cached;
        }

        bool isArray = effectiveArraySize > 1 ||
            resource.Desc.Dimension is ShaderPreviewTextureDimension.Cube
                or ShaderPreviewTextureDimension.Texture2DArray
                or ShaderPreviewTextureDimension.TextureCubeArray;
        RenderTargetViewDesc rtvDesc;
        if (isArray)
        {
            rtvDesc = new RenderTargetViewDesc
            {
                Format = resource.DxgiFormat,
                ViewDimension = RtvDimensionTexture2DArray,
                MipSlice = checked((uint)mipSlice),
                FirstArraySlice = arraySlice >= 0 ? checked((uint)arraySlice) : 0u,
                ArraySize = arraySlice >= 0 ? 1u : checked((uint)effectiveArraySize)
            };
        }
        else
        {
            rtvDesc = new RenderTargetViewDesc
            {
                Format = resource.DxgiFormat,
                ViewDimension = RtvDimensionTexture2D,
                MipSlice = checked((uint)mipSlice)
            };
        }

        nint view = CreateView(9, resource.Image, "create a subresource render target view", &rtvDesc);
        resource.SubresourceRenderViews ??= new Dictionary<(int ArraySlice, int MipSlice), nint>();
        resource.SubresourceRenderViews[key] = view;
        return view;
    }

    private nint GetPerMipShaderView(TextureResource resource, int mipLevel)
    {
        if ((resource.Desc.Usage & PreviewTextureUsage.ShaderResource) == 0)
        {
            throw new InvalidOperationException("Texture was not created with ShaderResource usage.");
        }
        if (mipLevel < 0 || mipLevel >= resource.Desc.MipLevels)
        {
            throw new ArgumentOutOfRangeException(nameof(mipLevel), mipLevel,
                $"Mip level {mipLevel} is outside the texture mip range [0, {resource.Desc.MipLevels - 1}].");
        }
        if (resource.Desc.MipLevels == 1 && mipLevel == 0 && resource.ShaderView != 0)
        {
            return resource.ShaderView;
        }
        if (resource.PerMipShaderViews != null && resource.PerMipShaderViews.TryGetValue(mipLevel, out nint cached))
        {
            return cached;
        }
        int viewFormat = resource.Desc.Format switch
        {
            PreviewTextureFormat.Depth32Float => resource.Desc.IncludeStencil ? DxgiR32FloatX8X24Typeless : DxgiR32Float,
            PreviewTextureFormat.Depth24Stencil8 => DxgiR24UnormX8Typeless,
            _ => resource.DxgiFormat
        };
        var srvDesc = new ShaderViewDesc
        {
            Format = viewFormat,
            Dimension = 4, // D3D11_SRV_DIMENSION_TEXTURE2D
            MostDetailedMip = checked((uint)mipLevel),
            MipLevels = 1u
        };
        nint view = CreateView(7, resource.Image, "create a per-mip shader resource view", &srvDesc);
        resource.PerMipShaderViews ??= new Dictionary<int, nint>();
        resource.PerMipShaderViews[mipLevel] = view;
        return view;
    }

    private nint GetPerMipUnorderedView(TextureResource resource, int mipLevel)
    {
        if ((resource.Desc.Usage & PreviewTextureUsage.UnorderedAccess) == 0)
        {
            throw new InvalidOperationException("Texture was not created with UnorderedAccess usage.");
        }
        if (mipLevel < 0 || mipLevel >= resource.Desc.MipLevels)
        {
            throw new ArgumentOutOfRangeException(nameof(mipLevel), mipLevel,
                $"Mip level {mipLevel} is outside the texture mip range [0, {resource.Desc.MipLevels - 1}].");
        }
        if (resource.Desc.MipLevels == 1 && mipLevel == 0 && resource.UnorderedView != 0)
        {
            return resource.UnorderedView;
        }
        if (resource.PerMipUnorderedViews != null && resource.PerMipUnorderedViews.TryGetValue(mipLevel, out nint cached))
        {
            return cached;
        }
        var uavDesc = new BufferUavDesc
        {
            Format = resource.DxgiFormat,
            Dimension = 4, // D3D11_UAV_DIMENSION_TEXTURE2D
            First = checked((uint)mipLevel) // Texture2D.MipSlice
        };
        nint view = CreateView(8, resource.Image, "create a per-mip unordered access view", &uavDesc);
        resource.PerMipUnorderedViews ??= new Dictionary<int, nint>();
        resource.PerMipUnorderedViews[mipLevel] = view;
        return view;
    }

    private nint CreateShaderView(nint texture) => CreateView(7, texture, "create a shader resource view");
    private nint CreateCubeView(nint texture, int format, int mips)
    {
        var desc = new ShaderViewDesc { Format = format, Dimension = 9, MipLevels = (uint)mips }; // D3D11_SRV_DIMENSION_TEXTURECUBE
        return CreateView(7, texture, "create a cubemap shader resource view", &desc);
    }
    private nint CreateCubeArrayView(nint texture, int format, int mips, int numCubes)
    {
        // D3D11_SRV_DIMENSION_TEXTURECUBEARRAY = 10; Reserved0 = First2DArrayFace, Reserved1 = NumCubes.
        var desc = new ShaderViewDesc
        {
            Format = format,
            Dimension = 10,
            MostDetailedMip = 0,
            MipLevels = (uint)Math.Max(1, mips),
            Reserved0 = 0,
            Reserved1 = checked((uint)Math.Max(1, numCubes))
        };
        return CreateView(7, texture, "create a cubemap array shader resource view", &desc);
    }
    private nint CreateTexture2DArrayView(nint texture, int format, int mips, int arraySize)
    {
        // D3D11_SRV_DIMENSION_TEXTURE2DARRAY = 5; Reserved0 = FirstArraySlice, Reserved1 = ArraySize.
        var desc = new ShaderViewDesc
        {
            Format = format,
            Dimension = 5,
            MostDetailedMip = 0,
            MipLevels = (uint)Math.Max(1, mips),
            Reserved0 = 0,
            Reserved1 = (uint)Math.Max(1, arraySize)
        };
        return CreateView(7, texture, "create a 2D array shader resource view", &desc);
    }
    private nint CreateRenderView(nint texture) => CreateView(9, texture, "create the render target view");
    private nint CreateDepthView(nint texture) => CreateView(10, texture, "create the depth view");
    private nint CreateUnorderedTextureView(nint texture) => CreateView(8, texture, "create the unordered texture view");

    private nint CreateDepth32View(nint texture, uint samples)
    {
        var desc = new DepthViewDesc { Format = DxgiD32Float, Dimension = samples == 1 ? 3 : 5 }; // TEXTURE2D or TEXTURE2DMS
        return CreateView(10, texture, "create the 32-bit depth view", &desc);
    }

    private nint CreateDepth32Stencil8View(nint texture, uint samples)
    {
        var desc = new DepthViewDesc { Format = DxgiD32FloatS8X24Uint, Dimension = samples == 1 ? 3 : 5 }; // TEXTURE2D or TEXTURE2DMS
        return CreateView(10, texture, "create the 32-bit depth-stencil view", &desc);
    }

    private nint CreateDepth24Stencil8View(nint texture, uint samples)
    {
        var desc = new DepthViewDesc { Format = DxgiD24UnormS8Uint, Dimension = samples == 1 ? 3 : 5 }; // TEXTURE2D or TEXTURE2DMS
        return CreateView(10, texture, "create the 24-bit depth-stencil view", &desc);
    }

    private nint CreateDepthShaderView(nint texture, int format, int samples)
    {
        var desc = new ShaderViewDesc
        {
            Format = format,
            Dimension = samples == 1 ? 4 : 6,
            MipLevels = samples == 1 ? 1u : 0u
        }; // TEXTURE2D or TEXTURE2DMS
        return CreateView(7, texture, "create the depth shader resource view", &desc);
    }

    private nint CreateView(int slot, nint texture, string operation, void* desc = null)
    {
        nint view = 0;
        var create = (delegate* unmanaged[Stdcall]<nint, nint, void*, nint*, int>)Slot(_device, slot);
        return Keep(create(_device, texture, desc, &view), view, operation);
    }
}
