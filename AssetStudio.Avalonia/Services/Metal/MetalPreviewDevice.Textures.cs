using System;
using System.IO;
using NumericsVector4 = System.Numerics.Vector4;
using static AssetStudio.Avalonia.Services.MetalNative;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class MetalPreviewDevice
{
    public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default,
        ReadOnlySpan<PreviewTextureSubresource> subresources = default)
    {
        using var pool = EnterContextScope();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(desc.Width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(desc.Height);
        if (desc.Dimension != ShaderPreviewTextureDimension.Texture2D || desc.SampleCount != 1 || desc.MipLevels != 1 ||
            desc.ArraySize != 1 || desc.Depth != 1 || desc.BgraOrder || desc.GenerateMips || desc.IncludeStencil ||
            desc.SharedKeyedMutex || !subresources.IsEmpty || (desc.Usage & PreviewTextureUsage.UnorderedAccess) != 0)
            throw Unsupported("this texture dimension, layout or usage");
        int format = desc.Format switch
        {
            PreviewTextureFormat.Rgba8Unorm => desc.Srgb ? 71 : 70,
            PreviewTextureFormat.Depth32Float when !desc.Srgb => 252,
            _ => throw Unsupported(desc.Format.ToString())
        };
        int usage = (desc.Usage & PreviewTextureUsage.ShaderResource) != 0 ? 1 : 0;
        if ((desc.Usage & (PreviewTextureUsage.RenderTarget | PreviewTextureUsage.DepthStencil)) != 0) usage |= 4;
        var descriptor = Descriptor("MTLTextureDescriptor");
        Set(descriptor, "setTextureType:", 2);
        Set(descriptor, "setPixelFormat:", format);
        Set(descriptor, "setWidth:", desc.Width);
        Set(descriptor, "setHeight:", desc.Height);
        Set(descriptor, "setStorageMode:", 2);
        Set(descriptor, "setUsage:", usage);
        var handle = new GpuTextureHandle(Save(new(Required(Get(device, "newTextureWithDescriptor:", descriptor),
            "MTLTexture"), Texture: desc)));
        try
        {
            if (!initialData.IsEmpty) UpdateTexture2D(handle, initialData, checked(desc.Width * 4));
            return handle;
        }
        catch { DestroyTexture(handle); throw; }
    }

    public void DestroyTexture(GpuTextureHandle texture) => Destroy(texture.Id);
    public void DestroySampler(GpuSamplerHandle sampler) => Destroy(sampler.Id);

    public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc)
    {
        using var pool = EnterContextScope();
        if (desc.Anisotropy != 1 || desc.Comparison || desc.BorderZero || desc.MipBias != 0 || desc.FilterMode is not (0 or 1))
            throw Unsupported("comparison, anisotropic or mipmapped sampling");
        static int Address(int wrap) => wrap switch { 0 => 2, 1 => 0, 2 => 3, _ => throw Unsupported("sampler address mode") };
        var d = Descriptor("MTLSamplerDescriptor");
        Set(d, "setMinFilter:", desc.FilterMode);
        Set(d, "setMagFilter:", desc.FilterMode);
        Set(d, "setSAddressMode:", Address(desc.EffectiveWrapU));
        Set(d, "setTAddressMode:", Address(desc.EffectiveWrapV));
        return new(Save(new(Required(Get(device, "newSamplerStateWithDescriptor:", d), "MTLSamplerState"))));
    }

    private void Transfer(Resource texture, ReadOnlySpan<byte> upload, int rowPitch, Span<byte> output)
    {
        using var pool = EnterContextScope();
        int width = texture.Texture.Width, height = texture.Texture.Height;
        int row = checked(width * 4);
        // Metal on macOS requires a 256-byte row alignment for buffer/texture blits.
        int pitch = checked((row + 255) & ~255);
        int length = checked(pitch * height);
        if (rowPitch < row || (output.IsEmpty ? upload.Length : output.Length) < checked(rowPitch * (height - 1) + row))
            throw new InvalidDataException("Incomplete Metal texture data.");
        var staging = new Resource(NewBuffer(length), length);
        try
        {
            var bytes = Memory(staging);
            var size = new Size((nuint)width, (nuint)height, 1);
            var commands = Commands();
            var encoder = Required(Get(commands, "blitCommandEncoder"), "blit encoder");
            if (output.IsEmpty)
            {
                for (int y = 0; y < height; y++) upload.Slice(y * rowPitch, row).CopyTo(bytes[(y * pitch)..]);
                UploadTexture(encoder, Sel("copyFromBuffer:sourceOffset:sourceBytesPerRow:sourceBytesPerImage:sourceSize:toTexture:destinationSlice:destinationLevel:destinationOrigin:"),
                    staging.Object, 0, (nuint)pitch, (nuint)length, size, texture.Object, 0, 0, default);
            }
            else
                CopyTexture(encoder, Sel("copyFromTexture:sourceSlice:sourceLevel:sourceOrigin:sourceSize:toBuffer:destinationOffset:destinationBytesPerRow:destinationBytesPerImage:"),
                    texture.Object, 0, 0, default, size, staging.Object, 0, (nuint)pitch, (nuint)length);
            Complete(commands, encoder);
            if (!output.IsEmpty)
                for (int y = 0; y < height; y++) bytes.Slice(y * pitch, row).CopyTo(output[(y * rowPitch)..]);
        }
        finally { Release(staging.Object); }
    }

    public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0)
    {
        if (arraySlice != 0 || mipLevel != 0 || objects[texture.Id].Texture.Format != PreviewTextureFormat.Rgba8Unorm)
            throw Unsupported("texture subresource upload");
        Transfer(objects[texture.Id], pixels, rowPitch, default);
    }

    public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format)
    {
        var desc = objects[source.Id].Texture;
        if (desc.Width != width || desc.Height != height || desc.Format != format)
            throw new InvalidDataException("Metal texture readback must match its size and format.");
        var result = GC.AllocateUninitializedArray<byte>(checked(width * height * 4));
        Transfer(objects[source.Id], default, width * 4, result);
        return result;
    }

    internal ShaderPreviewFrame ReadFrame(GpuTextureHandle source)
    {
        var descriptor = objects[source.Id].Texture;
        return new(descriptor.Width, descriptor.Height,
            ReadPixels(source, descriptor.Width, descriptor.Height, PreviewTextureFormat.Rgba8Unorm));
    }

    private static void Attach(nint attachment, nint texture, bool clear)
    {
        Set(attachment, "setTexture:", texture);
        Set(attachment, "setLoadAction:", clear ? 2 : 1);
        Set(attachment, "setStoreAction:", 1);
    }

    public void ClearFrame(GpuTextureHandle colorTarget, GpuTextureHandle depthTarget, int size, bool showBackgroundPattern,
        float background = 0.18f, float depthValue = 1f)
    {
        if (showBackgroundPattern) throw Unsupported("patterned clears");
        if (colorTarget.IsValid) ClearColor(colorTarget, new(background, background, background, 1));
        if (depthTarget.IsValid) ClearDepth(depthTarget, depthValue);
    }

    public void ClearColor(GpuTextureHandle colorTarget, NumericsVector4 color)
    {
        using var pool = EnterContextScope();
        var d = Descriptor("MTLRenderPassDescriptor");
        var item = Item(d, "colorAttachments", 0);
        Attach(item, objects[colorTarget.Id].Object, true);
        SetClearColor(item, Sel("setClearColor:"), new(color.X, color.Y, color.Z, color.W));
        Clear(d);
    }

    public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false)
    {
        if (clearStencil) throw Unsupported("stencil clears");
        using var pool = EnterContextScope();
        var d = Descriptor("MTLRenderPassDescriptor");
        var item = Get(d, "depthAttachment");
        Attach(item, objects[depthTarget.Id].Object, true);
        SetClearDepth(item, Sel("setClearDepth:"), value);
        Clear(d);
    }

    private void Clear(nint descriptor)
    {
        var commands = Commands();
        Complete(commands, Required(Get(commands, "renderCommandEncoderWithDescriptor:", descriptor), "clear encoder"));
    }
}
