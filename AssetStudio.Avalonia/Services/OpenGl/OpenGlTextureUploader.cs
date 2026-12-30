using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Dxbc;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.OpenGl;

// A bound unpack buffer turns even a null client pointer into a byte offset.
// Scope state once per upload, outside the loops over mips and array layers.
internal readonly ref struct OpenGlPixelUnpack
{
    private readonly GlDispatchTable _gl;
    private readonly int _buffer, _alignment, _requestedRowLength, _rowLength, _imageHeight;
    private readonly int _skipRows, _skipPixels, _skipImages, _swap;

    internal unsafe OpenGlPixelUnpack(GlDispatchTable gl, int rowLength = 0)
    {
        _gl = gl;
        _requestedRowLength = rowLength;
        _buffer = gl.GetInteger(GlDispatchTable.GL_PIXEL_UNPACK_BUFFER_BINDING);
        if (_buffer != 0) gl.BindBuffer(GlDispatchTable.GL_PIXEL_UNPACK_BUFFER, 0);
        _alignment = Set(gl, GlDispatchTable.GL_UNPACK_ALIGNMENT, 1);
        _rowLength = Set(gl, GlDispatchTable.GL_UNPACK_ROW_LENGTH, rowLength);
        _imageHeight = Set(gl, GlDispatchTable.GL_UNPACK_IMAGE_HEIGHT, 0);
        _skipRows = Set(gl, GlDispatchTable.GL_UNPACK_SKIP_ROWS, 0);
        _skipPixels = Set(gl, GlDispatchTable.GL_UNPACK_SKIP_PIXELS, 0);
        _skipImages = Set(gl, GlDispatchTable.GL_UNPACK_SKIP_IMAGES, 0);
        _swap = Set(gl, GlDispatchTable.GL_UNPACK_SWAP_BYTES, 0);
    }

    private static unsafe int Set(GlDispatchTable gl, uint name, int value)
    {
        int previous = gl.GetInteger(name);
        if (previous != value) gl.PixelStorei(name, value);
        return previous;
    }

    public unsafe void Dispose()
    {
        if (_swap != 0) _gl.PixelStorei(GlDispatchTable.GL_UNPACK_SWAP_BYTES, _swap);
        if (_skipImages != 0) _gl.PixelStorei(GlDispatchTable.GL_UNPACK_SKIP_IMAGES, _skipImages);
        if (_skipPixels != 0) _gl.PixelStorei(GlDispatchTable.GL_UNPACK_SKIP_PIXELS, _skipPixels);
        if (_skipRows != 0) _gl.PixelStorei(GlDispatchTable.GL_UNPACK_SKIP_ROWS, _skipRows);
        if (_imageHeight != 0) _gl.PixelStorei(GlDispatchTable.GL_UNPACK_IMAGE_HEIGHT, _imageHeight);
        if (_rowLength != _requestedRowLength) _gl.PixelStorei(GlDispatchTable.GL_UNPACK_ROW_LENGTH, _rowLength);
        if (_alignment != 1) _gl.PixelStorei(GlDispatchTable.GL_UNPACK_ALIGNMENT, _alignment);
        if (_buffer != 0) _gl.BindBuffer(GlDispatchTable.GL_PIXEL_UNPACK_BUFFER, unchecked((uint)_buffer));
    }
}

internal sealed unsafe class OpenGlTextureUploader(
    OpenGlOffscreenContext _context, GlDispatchTable _gl, OpenGlContextCapabilities _caps, OpenGlResourceTable resources)
{
    internal long UploadBytes { get; private set; }

    private void RecordUpload(int bytes)
    {
        UploadBytes += bytes;
        resources.Profiler?.RecordUpload(bytes);
    }

    private const uint GL_CLAMP_TO_BORDER = 0x812D;
    private const uint GL_TEXTURE_BORDER_COLOR = 0x1004;
    private const uint GL_DEPTH32F_STENCIL8 = 0x8CAD;
    private const uint GL_FLOAT_32_UNSIGNED_INT_24_8_REV = 0x8DAD;

    private readonly delegate* unmanaged<uint, int, uint, int, int, void> _glTexStorage2D =
        _context != null ? (delegate* unmanaged<uint, int, uint, int, int, void>)_context.GetProcAddress("glTexStorage2D") : null;
    private readonly delegate* unmanaged<uint, int, uint, int, int, int, void> _glTexStorage3D =
        _context != null ? (delegate* unmanaged<uint, int, uint, int, int, int, void>)_context.GetProcAddress("glTexStorage3D") : null;
    private readonly delegate* unmanaged<uint, int, uint, int, int, byte, void> _glTexStorage2DMultisample =
        _context != null ? (delegate* unmanaged<uint, int, uint, int, int, byte, void>)_context.GetProcAddress("glTexStorage2DMultisample") : null;
    private readonly delegate* unmanaged<uint, byte> _glIsEnabled =
        _context != null ? (delegate* unmanaged<uint, byte>)_context.GetProcAddress("glIsEnabled") : null;

    private uint _shadowMirrorFbo;
    private uint _shadowMirrorVao;
    private uint _shadowMirrorSampler;
    private uint _shadowMirrorProgram2D;
    private int _shadowMirror2DSrcLoc = -1;
    private uint _shadowMirrorProgram2DArray;
    private int _shadowMirror2DArraySrcLoc = -1;
    private int _shadowMirror2DArrayLayerLoc = -1;
    private uint _shadowMirrorProgramCube;
    private int _shadowMirrorCubeSrcLoc = -1;
    private int _shadowMirrorCubeFaceLoc = -1;
    private uint _shadowMirrorProgramCubeArray;
    private int _shadowMirrorCubeArraySrcLoc = -1;
    private int _shadowMirrorCubeArrayFaceLoc = -1;
    private int _shadowMirrorCubeArrayCubeLoc = -1;

    internal bool CanUploadLayerArray(ShaderPreviewTexture map)
    {
        if (!_caps.SupportsTextureArrays) return false;
        ResolveTextureFormat(map.Format, map.Srgb, out bool needsCpuDecode);
        return !needsCpuDecode;
    }

    internal GpuTextureHandle UploadLayerArray(IReadOnlyList<ShaderPreviewTexture> layers)
    {
        var first = layers[0];
        var desc = new PreviewTextureDesc(first.Width, first.Height, first.Format,
            PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource,
            ShaderPreviewTextureDimension.Texture2DArray, first.MipCount, layers.Count, Srgb: first.Srgb);
        var fmt = ResolveTextureFormat(desc.Format, desc.Srgb, out bool needsCpuDecode);
        var storage = (delegate* unmanaged<uint, int, uint, int, int, int, void>)_context.GetProcAddress("glTexStorage3D");
        if (!_caps.SupportsTextureArrays || needsCpuDecode || storage == null)
            throw new NotSupportedException("Terrain texture arrays require native immutable storage.");

        const uint target = GlDispatchTable.GL_TEXTURE_2D_ARRAY;
        long estimatedBytes = PreviewMemoryMetrics.EstimateTextureBytes(desc);
        uint texture = resources.ExecuteWithOomRecovery(estimatedBytes, () =>
        {
            uint tex = _gl.GenTexture();
            try
            {
                _gl.BindTexture(target, tex);
                using var unpack = new OpenGlPixelUnpack(_gl);
                storage(target, desc.MipLevels, fmt.InternalFormat, desc.Width, desc.Height, layers.Count);
                int offset = 0;
                for (int mip = 0; mip < desc.MipLevels; mip++)
                {
                    int width = Math.Max(1, desc.Width >> mip);
                    int height = Math.Max(1, desc.Height >> mip);
                    int bytes = fmt.IsCompressed ? CompressedSliceBytes(desc.Format, width, height)
                        : checked(width * height * PreviewTextureFormatInfo.GetBytesPerBlock(desc.Format));
                    for (int layer = 0; layer < layers.Count; layer++)
                    {
                        var data = layers[layer].Pixels.AsSpan(offset, bytes);
                        Upload2DArraySlice(target, mip, layer, width, height, desc.Format, fmt, false, data);
                        RecordUpload(bytes);
                    }
                    offset = checked(offset + bytes);
                }
                foreach (var layer in layers)
                    if (layer.Pixels.Length != offset)
                        throw new InvalidDataException("Incorrect mip layout in the terrain texture array.");
                _gl.CheckError("UploadLayerArray", estimatedBytes);
                return tex;
            }
            catch
            {
                if (tex != 0) _gl.DeleteTexture(tex);
                throw;
            }
            finally
            {
                _gl.BindTexture(target, 0);
            }
        });
        int id = resources.NextId();
        resources.Add(id, new GlTextureResource(texture, target, desc, fmt) { IsImmutableStorage = true });
        return new GpuTextureHandle(id);
    }

    internal GpuTextureHandle CreateLayerView(GpuTextureHandle array, int layer)
    {
        var source = resources.GetTexture(array);
        var view = (delegate* unmanaged<uint, uint, uint, uint, uint, uint, uint, uint, void>)_context.GetProcAddress("glTextureView");
        if (view == null) throw new NotSupportedException("OpenGL texture views are unavailable.");
        uint texture = _gl.GenTexture();
        try
        {
            view(texture, GlDispatchTable.GL_TEXTURE_2D, source.GlTexture, source.Format.InternalFormat,
                0, (uint)source.Desc.MipLevels, (uint)layer, 1);
            _gl.CheckError("CreateLayerView");
            int id = resources.NextId();
            var desc = source.Desc with { Dimension = ShaderPreviewTextureDimension.Texture2D, ArraySize = 1 };
            resources.Add(id, new GlTextureResource(texture, GlDispatchTable.GL_TEXTURE_2D, desc, source.Format) { IsLayerView = true, IsImmutableStorage = true });
            return new GpuTextureHandle(id);
        }
        catch
        {
            _gl.DeleteTexture(texture);
            throw;
        }
    }

    public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default,
        ReadOnlySpan<PreviewTextureSubresource> subresources = default)
    {
        if (desc.Width <= 0 || desc.Height <= 0 || desc.MipLevels <= 0 || desc.ArraySize <= 0 || desc.Depth <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(desc), "Invalid texture dimensions.");
        }
        if (desc.SampleCount > 1 && (!initialData.IsEmpty || desc.Dimension != ShaderPreviewTextureDimension.Texture2D || desc.ArraySize != 1 || desc.MipLevels != 1))
            throw new NotSupportedException("The OpenGL multisample target requires a single 2D image without an initial upload.");
        if (desc.Dimension == ShaderPreviewTextureDimension.TextureCubeArray && (desc.ArraySize < 6 || desc.ArraySize % 6 != 0))
        {
            throw new ArgumentOutOfRangeException(nameof(desc),
                $"TextureCubeArray requires ArraySize >= 6 and divisible by 6 (got {desc.ArraySize}).");
        }

        GlTextureFormatInfo fmt = ResolveTextureFormat(desc.Format, desc.Srgb, out bool needsCpuDecode, desc.Dimension, desc.IncludeStencil);
        uint target = ResolveTextureTarget(desc);
        bool generateMips = desc.GenerateMips
            && target is GlDispatchTable.GL_TEXTURE_2D
                or GlDispatchTable.GL_TEXTURE_CUBE_MAP
                or GlDispatchTable.GL_TEXTURE_CUBE_MAP_ARRAY
                or GlDispatchTable.GL_TEXTURE_2D_ARRAY
                or GlDispatchTable.GL_TEXTURE_3D
            && !fmt.IsCompressed
            && !PreviewTextureFormatInfo.IsDepthFormat(desc.Format)
            && desc.SampleCount <= 1
            && desc.MipLevels <= 1
            && (desc.Width > 1 || desc.Height > 1 || (target == GlDispatchTable.GL_TEXTURE_3D && desc.Depth > 1));
        int effectiveMipLevels = generateMips
            ? (target == GlDispatchTable.GL_TEXTURE_3D
                ? PreviewTextureFormatInfo.ComputeFullMipCount(Math.Max(desc.Width, desc.Depth), desc.Height)
                : PreviewTextureFormatInfo.ComputeFullMipCount(desc.Width, desc.Height))
            : desc.MipLevels;
        PreviewTextureDesc effectiveDesc = generateMips
            ? desc with { MipLevels = effectiveMipLevels }
            : desc;

        if (initialData.IsEmpty && subresources.IsEmpty && !generateMips && resources.TryRentTexture(effectiveDesc, out var rented))
        {
            int rentedId = resources.NextId();
            resources.Add(rentedId, new GlTextureResource(rented.GlTexture, rented.Target, effectiveDesc, rented.Format)
            {
                IsImmutableStorage = rented.Immutable
            });
            return new GpuTextureHandle(rentedId);
        }

        long estimatedBytes = PreviewMemoryMetrics.EstimateTextureBytes(effectiveDesc);
        bool recoveryAttempted = false;
        while (true)
        {
            try
            {
                return AllocateTexture(initialData, subresources);
            }
            catch (GpuMemoryAllocationException ex) when (recoveryAttempted)
            {
                throw OpenGlResourceTable.CreateRetryExhaustedException(ex, estimatedBytes);
            }
            catch (GpuMemoryAllocationException ex) when (ex.FailureKind == GpuAllocationFailureKind.OutOfDeviceMemory && !ex.RecoveryAttempted)
            {
                if (!resources.TryRecoverFromOutOfMemory(estimatedBytes)) throw;
                recoveryAttempted = true;
            }
        }

        GpuTextureHandle AllocateTexture(ReadOnlySpan<byte> dataSpan, ReadOnlySpan<PreviewTextureSubresource> subSpan)
        {
            uint tex = _gl.GenTexture();
            _gl.BindTexture(target, tex);
            try
            {
                bool immutable = false;
                if (target == GlDispatchTable.GL_TEXTURE_2D_MULTISAMPLE)
                {
                    if (_glTexStorage2DMultisample != null)
                    {
                        _glTexStorage2DMultisample(target, desc.SampleCount, fmt.InternalFormat, desc.Width, desc.Height, 1);
                        immutable = true;
                    }
                    else
                    {
                        _gl.TexImage2DMultisample(target, desc.SampleCount, fmt.InternalFormat, desc.Width, desc.Height, 1);
                    }
                }
                else
                {
                    _gl.TexParameteri(target, GlDispatchTable.GL_TEXTURE_BASE_LEVEL, 0);
                    _gl.TexParameteri(target, GlDispatchTable.GL_TEXTURE_MAX_LEVEL, Math.Max(0, effectiveMipLevels - 1));
                    _gl.TexParameteri(target, GlDispatchTable.GL_TEXTURE_MIN_FILTER, (int)GlDispatchTable.GL_NEAREST);
                    _gl.TexParameteri(target, GlDispatchTable.GL_TEXTURE_MAG_FILTER, (int)GlDispatchTable.GL_NEAREST);
                    _gl.TexParameteri(target, GlDispatchTable.GL_TEXTURE_WRAP_S, (int)GlDispatchTable.GL_CLAMP_TO_EDGE);
                    _gl.TexParameteri(target, GlDispatchTable.GL_TEXTURE_WRAP_T, (int)GlDispatchTable.GL_CLAMP_TO_EDGE);
                    if (target is GlDispatchTable.GL_TEXTURE_3D or GlDispatchTable.GL_TEXTURE_CUBE_MAP or GlDispatchTable.GL_TEXTURE_CUBE_MAP_ARRAY)
                    {
                        _gl.TexParameteri(target, GlDispatchTable.GL_TEXTURE_WRAP_R, (int)GlDispatchTable.GL_CLAMP_TO_EDGE);
                    }

                    if (desc.Format == PreviewTextureFormat.A8Unorm)
                    {
                        int* swizzle = stackalloc int[]
                        {
                            (int)GlDispatchTable.GL_ZERO, (int)GlDispatchTable.GL_ZERO,
                            (int)GlDispatchTable.GL_ZERO, (int)GlDispatchTable.GL_RED
                        };
                        _gl.TexParameteriv(target, GlDispatchTable.GL_TEXTURE_SWIZZLE_RGBA, swizzle);
                    }

                    if (target is GlDispatchTable.GL_TEXTURE_2D or GlDispatchTable.GL_TEXTURE_CUBE_MAP && _glTexStorage2D != null)
                    {
                        _glTexStorage2D(target, effectiveMipLevels, fmt.InternalFormat, desc.Width, desc.Height);
                        immutable = true;
                    }
                    else if (target is GlDispatchTable.GL_TEXTURE_2D_ARRAY or GlDispatchTable.GL_TEXTURE_CUBE_MAP_ARRAY && _glTexStorage3D != null)
                    {
                        _glTexStorage3D(target, effectiveMipLevels, fmt.InternalFormat, desc.Width, desc.Height, desc.ArraySize);
                        immutable = true;
                    }
                    else if (target == GlDispatchTable.GL_TEXTURE_3D && _glTexStorage3D != null)
                    {
                        _glTexStorage3D(target, effectiveMipLevels, fmt.InternalFormat, desc.Width, desc.Height, desc.Depth);
                        immutable = true;
                    }

                    if (!immutable || !dataSpan.IsEmpty)
                    {
                        using var unpack = new OpenGlPixelUnpack(_gl);
                        UploadTextureData(desc, target, fmt, needsCpuDecode, immutable, dataSpan, subSpan);
                    }
                    if (generateMips && !dataSpan.IsEmpty)
                    {
                        _gl.GenerateMipmap(target);
                    }
                }

                _gl.BindTexture(target, 0);
                _gl.CheckError($"CreateTexture({desc.Format}, {desc.Dimension}, {desc.Width}x{desc.Height})", estimatedBytes);
                int id = resources.NextId();
                resources.Add(id, new GlTextureResource(tex, target, effectiveDesc, fmt) { IsImmutableStorage = immutable });
                return new GpuTextureHandle(id);
            }
            catch
            {
                _gl.BindTexture(target, 0);
                if (tex != 0) _gl.DeleteTexture(tex);
                throw;
            }
        }
    }

    private void UploadTextureData(PreviewTextureDesc desc, uint target, GlTextureFormatInfo fmt, bool needsCpuDecode,
        bool isImmutable, ReadOnlySpan<byte> initialData, ReadOnlySpan<PreviewTextureSubresource> subresources)
    {
        bool hasData = !initialData.IsEmpty;
        int mips = desc.MipLevels;
        int slices = desc.ArraySize;

        if (target == GlDispatchTable.GL_TEXTURE_2D)
        {
            for (int mip = 0; mip < mips; mip++)
            {
                int w = Math.Max(1, desc.Width >> mip);
                int h = Math.Max(1, desc.Height >> mip);
                using var upload = OpenGlUpload.Subresource(initialData, subresources, mip, desc, w, h);
                var sliceData = upload.Data;
                RecordUpload(upload.UsefulBytes);
                if (isImmutable && sliceData.IsEmpty)
                {
                    continue;
                }
                Upload2DLevel(GlDispatchTable.GL_TEXTURE_2D, mip, w, h, desc.Format, fmt, needsCpuDecode, isImmutable, sliceData);
            }
        }
        else if (target == GlDispatchTable.GL_TEXTURE_CUBE_MAP)
        {
            for (int face = 0; face < 6; face++)
            {
                uint faceTarget = GlDispatchTable.GL_TEXTURE_CUBE_MAP_POSITIVE_X + (uint)face;
                for (int mip = 0; mip < mips; mip++)
                {
                    int w = Math.Max(1, desc.Width >> mip);
                    int h = Math.Max(1, desc.Height >> mip);
                    int subIndex = face * mips + mip;
                    using var upload = OpenGlUpload.Subresource(initialData, subresources, subIndex, desc, w, h);
                    var sliceData = upload.Data;
                    RecordUpload(upload.UsefulBytes);
                    if (isImmutable && sliceData.IsEmpty)
                    {
                        continue;
                    }
                    Upload2DLevel(faceTarget, mip, w, h, desc.Format, fmt, needsCpuDecode, isImmutable, sliceData);
                }
            }
        }
        else if (target is GlDispatchTable.GL_TEXTURE_2D_ARRAY or GlDispatchTable.GL_TEXTURE_CUBE_MAP_ARRAY)
        {
            for (int mip = 0; mip < mips; mip++)
            {
                int w = Math.Max(1, desc.Width >> mip);
                int h = Math.Max(1, desc.Height >> mip);
                if (!isImmutable)
                {
                    if (fmt.IsCompressed && !needsCpuDecode)
                    {
                        int sliceSize = CompressedSliceBytes(desc.Format, w, h);
                        _gl.CompressedTexImage3D(target, mip, fmt.InternalFormat, w, h, slices, 0,
                            checked(sliceSize * slices), null);
                    }
                    else
                    {
                        _gl.TexImage3D(target, mip, (int)fmt.InternalFormat, w, h, slices, 0,
                            fmt.PixelFormat, fmt.PixelType, null);
                    }
                }

                if (hasData)
                {
                    for (int slice = 0; slice < slices; slice++)
                    {
                        int subIndex = slice * mips + mip;
                        using var upload = OpenGlUpload.Subresource(initialData, subresources, subIndex, desc, w, h);
                        var sliceData = upload.Data;
                        RecordUpload(upload.UsefulBytes);
                        Upload2DArraySlice(target, mip, slice, w, h, desc.Format, fmt, needsCpuDecode, sliceData);
                    }
                }
            }
        }
        else if (target == GlDispatchTable.GL_TEXTURE_3D)
        {
            for (int mip = 0; mip < mips; mip++)
            {
                int w = Math.Max(1, desc.Width >> mip);
                int h = Math.Max(1, desc.Height >> mip);
                int d = Math.Max(1, desc.Depth >> mip);
                using var upload = OpenGlUpload.Subresource(initialData, subresources, mip, desc, w, h, d);
                var mipData = upload.Data;
                RecordUpload(upload.UsefulBytes);
                if (isImmutable && mipData.IsEmpty)
                {
                    continue;
                }
                if (fmt.IsCompressed && !needsCpuDecode)
                {
                    int size = hasData ? mipData.Length : checked(CompressedSliceBytes(desc.Format, w, h) * d);
                    fixed (byte* ptr = mipData)
                    {
                        if (isImmutable)
                        {
                            _gl.CompressedTexSubImage3D(GlDispatchTable.GL_TEXTURE_3D, mip, 0, 0, 0, w, h, d, fmt.InternalFormat, size, ptr);
                        }
                        else
                        {
                            _gl.CompressedTexImage3D(GlDispatchTable.GL_TEXTURE_3D, mip, fmt.InternalFormat, w, h, d, 0, size,
                                hasData ? ptr : null);
                        }
                    }
                }
                else if (needsCpuDecode && hasData)
                {
                    int sliceBytes = CompressedSliceBytes(desc.Format, w, h);
                    int dstSliceBytes = checked(w * h * GetCpuDecodedBytesPerPixel(desc.Format));
                    int totalDecodedBytes = checked(dstSliceBytes * d);
                    byte[] decoded = BigArrayPool<byte>.Shared.Rent(totalDecodedBytes);
                    try
                    {
                        for (int z = 0; z < d; z++)
                        {
                            DecodeCompressedBlockSlice(desc.Format, mipData.Slice(z * sliceBytes, sliceBytes), w, h,
                                decoded.AsSpan(z * dstSliceBytes, dstSliceBytes));
                        }
                        fixed (byte* ptr = decoded)
                        {
                            if (isImmutable)
                            {
                                _gl.TexSubImage3D(GlDispatchTable.GL_TEXTURE_3D, mip, 0, 0, 0, w, h, d,
                                    fmt.PixelFormat, fmt.PixelType, ptr);
                            }
                            else
                            {
                                _gl.TexImage3D(GlDispatchTable.GL_TEXTURE_3D, mip, (int)fmt.InternalFormat, w, h, d, 0,
                                    fmt.PixelFormat, fmt.PixelType, ptr);
                            }
                        }
                    }
                    finally
                    {
                        BigArrayPool<byte>.Shared.Return(decoded);
                    }
                }
                else
                {
                    fixed (byte* ptr = mipData)
                    {
                        if (isImmutable)
                        {
                            _gl.TexSubImage3D(GlDispatchTable.GL_TEXTURE_3D, mip, 0, 0, 0, w, h, d,
                                fmt.PixelFormat, fmt.PixelType, ptr);
                        }
                        else
                        {
                            _gl.TexImage3D(GlDispatchTable.GL_TEXTURE_3D, mip, (int)fmt.InternalFormat, w, h, d, 0,
                                fmt.PixelFormat, fmt.PixelType, hasData ? ptr : null);
                        }
                    }
                }
            }
        }
    }

    private void Upload2DLevel(uint faceOr2DTarget, int mip, int w, int h, PreviewTextureFormat format,
        GlTextureFormatInfo fmt, bool needsCpuDecode, bool isImmutable, ReadOnlySpan<byte> data)
    {
        if (isImmutable && data.IsEmpty)
        {
            return;
        }
        if (fmt.IsCompressed && !needsCpuDecode)
        {
            int size = data.IsEmpty ? CompressedSliceBytes(format, w, h) : data.Length;
            fixed (byte* ptr = data)
            {
                if (isImmutable)
                {
                    _gl.CompressedTexSubImage2D(faceOr2DTarget, mip, 0, 0, w, h, fmt.InternalFormat, size, ptr);
                }
                else
                {
                    _gl.CompressedTexImage2D(faceOr2DTarget, mip, fmt.InternalFormat, w, h, 0, size, data.IsEmpty ? null : ptr);
                }
            }
        }
        else if (needsCpuDecode && !data.IsEmpty)
        {
            int decodedBytes = checked(w * h * GetCpuDecodedBytesPerPixel(format));
            byte[] decoded = BigArrayPool<byte>.Shared.Rent(decodedBytes);
            try
            {
                DecodeCompressedBlockSlice(format, data, w, h, decoded.AsSpan(0, decodedBytes));
                fixed (byte* ptr = decoded)
                {
                    if (isImmutable)
                    {
                        _gl.TexSubImage2D(faceOr2DTarget, mip, 0, 0, w, h, fmt.PixelFormat, fmt.PixelType, ptr);
                    }
                    else
                    {
                        _gl.TexImage2D(faceOr2DTarget, mip, (int)fmt.InternalFormat, w, h, 0, fmt.PixelFormat, fmt.PixelType, ptr);
                    }
                }
            }
            finally
            {
                BigArrayPool<byte>.Shared.Return(decoded);
            }
        }
        else
        {
            fixed (byte* ptr = data)
            {
                if (isImmutable)
                {
                    _gl.TexSubImage2D(faceOr2DTarget, mip, 0, 0, w, h, fmt.PixelFormat, fmt.PixelType, ptr);
                }
                else
                {
                    _gl.TexImage2D(faceOr2DTarget, mip, (int)fmt.InternalFormat, w, h, 0, fmt.PixelFormat, fmt.PixelType,
                        data.IsEmpty ? null : ptr);
                }
            }
        }
    }

    private void Upload2DArraySlice(uint target, int mip, int slice, int w, int h, PreviewTextureFormat format,
        GlTextureFormatInfo fmt, bool needsCpuDecode, ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return;
        }
        if (fmt.IsCompressed && !needsCpuDecode)
        {
            fixed (byte* ptr = data)
            {
                _gl.CompressedTexSubImage3D(target, mip, 0, 0, slice, w, h, 1,
                    fmt.InternalFormat, data.Length, ptr);
            }
        }
        else if (needsCpuDecode)
        {
            int decodedBytes = checked(w * h * GetCpuDecodedBytesPerPixel(format));
            byte[] decoded = BigArrayPool<byte>.Shared.Rent(decodedBytes);
            try
            {
                DecodeCompressedBlockSlice(format, data, w, h, decoded.AsSpan(0, decodedBytes));
                fixed (byte* ptr = decoded)
                {
                    _gl.TexSubImage3D(target, mip, 0, 0, slice, w, h, 1,
                        fmt.PixelFormat, fmt.PixelType, ptr);
                }
            }
            finally
            {
                BigArrayPool<byte>.Shared.Return(decoded);
            }
        }
        else
        {
            fixed (byte* ptr = data)
            {
                _gl.TexSubImage3D(target, mip, 0, 0, slice, w, h, 1,
                    fmt.PixelFormat, fmt.PixelType, ptr);
            }
        }
    }

    private static int CompressedSliceBytes(PreviewTextureFormat format, int w, int h) =>
        PreviewTextureFormatInfo.ComputeCompressedSliceBytes(format, w, h);

    private static int GetCpuDecodedBytesPerPixel(PreviewTextureFormat format) => format switch
    {
        PreviewTextureFormat.Bc6hUf16 => 8,
        PreviewTextureFormat.EacR11Unorm or PreviewTextureFormat.EacR11Snorm => 2,
        _ => 4
    };

    private static void DecodeCompressedBlockSlice(PreviewTextureFormat format, ReadOnlySpan<byte> compressed,
        int width, int height, Span<byte> destination)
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
        var tex = resources.GetTexture(texture);
        bool supportedTarget = tex.Target is GlDispatchTable.GL_TEXTURE_2D
            or GlDispatchTable.GL_TEXTURE_CUBE_MAP
            or GlDispatchTable.GL_TEXTURE_CUBE_MAP_ARRAY
            or GlDispatchTable.GL_TEXTURE_2D_ARRAY
            or GlDispatchTable.GL_TEXTURE_3D;
        if (!tex.Desc.GenerateMips || tex.Desc.MipLevels <= 1 || !supportedTarget ||
            tex.Format.IsCompressed || PreviewTextureFormatInfo.IsDepthFormat(tex.Desc.Format) ||
            tex.Desc.SampleCount > 1 || (tex.Desc.Usage & PreviewTextureUsage.RenderTarget) == 0)
            throw new InvalidOperationException("The OpenGL render target has no mip chain.");
        _gl.BindTexture(tex.Target, tex.GlTexture);
        _gl.GenerateMipmap(tex.Target);
        _gl.BindTexture(tex.Target, 0);
        _gl.CheckError("GenerateTextureMips");
    }

    public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0)
    {
        var tex = resources.GetTexture(texture);
        var desc = tex.Desc;
        if ((uint)mipLevel >= (uint)desc.MipLevels)
            throw new ArgumentOutOfRangeException(nameof(mipLevel));
        if (desc.SampleCount > 1)
            throw new NotSupportedException("OpenGL multisample images cannot be updated with client pixels.");
        int w = Math.Max(1, desc.Width >> mipLevel);
        int h = Math.Max(1, desc.Height >> mipLevel);
        int layers = tex.Target switch
        {
            GlDispatchTable.GL_TEXTURE_3D => Math.Max(1, desc.Depth >> mipLevel),
            GlDispatchTable.GL_TEXTURE_CUBE_MAP => 6,
            GlDispatchTable.GL_TEXTURE_CUBE_MAP_ARRAY or GlDispatchTable.GL_TEXTURE_2D_ARRAY => desc.ArraySize,
            _ => 1
        };
        if ((uint)arraySlice >= (uint)layers)
            throw new ArgumentOutOfRangeException(nameof(arraySlice));

        using var upload = new OpenGlUpload(pixels, desc, w, h, 1, rowPitch, allowRowLength: true);
        using var unpack = new OpenGlPixelUnpack(_gl, upload.UnpackRowLength);
        _gl.BindTexture(tex.Target, tex.GlTexture);
        try
        {
            bool decode = PreviewTextureFormatInfo.IsBlockCompressed(desc.Format) && !tex.Format.IsCompressed;
            if (tex.Target is GlDispatchTable.GL_TEXTURE_2D_ARRAY or GlDispatchTable.GL_TEXTURE_CUBE_MAP_ARRAY or GlDispatchTable.GL_TEXTURE_3D)
                Upload2DArraySlice(tex.Target, mipLevel, arraySlice, w, h, desc.Format, tex.Format, decode, upload.Data);
            else
            {
                uint face = tex.Target == GlDispatchTable.GL_TEXTURE_CUBE_MAP
                    ? GlDispatchTable.GL_TEXTURE_CUBE_MAP_POSITIVE_X + (uint)arraySlice : tex.Target;
                Upload2DLevel(face, mipLevel, w, h, desc.Format, tex.Format, decode, isImmutable: true, upload.Data);
            }
            if (mipLevel == 0 && desc.GenerateMips && !tex.Format.IsCompressed && desc.MipLevels > 1)
                _gl.GenerateMipmap(tex.Target);
        }
        finally
        {
            _gl.BindTexture(tex.Target, 0);
            tex.ShadowDepthMirrorDirty = true;
        }
        _gl.CheckError("UpdateTexture2D", upload.UsefulBytes);
        RecordUpload(upload.UsefulBytes);
    }

    // Samplers

    public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc)
    {
        uint MapWrap(int wrapMode) => desc.BorderZero
            ? GL_CLAMP_TO_BORDER
            : wrapMode switch
            {
                0 => GlDispatchTable.GL_REPEAT,
                1 => GlDispatchTable.GL_CLAMP_TO_EDGE,
                2 => GlDispatchTable.GL_MIRRORED_REPEAT,
                3 => _caps.SupportsMirrorClampToEdge ? GlDispatchTable.GL_MIRROR_CLAMP_TO_EDGE : GlDispatchTable.GL_CLAMP_TO_EDGE,
                _ => throw new InvalidDataException($"Invalid sampler wrap mode {wrapMode}.")
            };

        uint wrapU = MapWrap(desc.EffectiveWrapU);
        uint wrapV = MapWrap(desc.EffectiveWrapV);
        uint wrapW = MapWrap(desc.EffectiveWrapW);

        bool useAniso = desc.FilterMode > 0 && desc.Anisotropy > 1 && _caps.SupportsAnisotropy;
        uint minFilter;
        uint magFilter;
        if (useAniso)
        {
            magFilter = GlDispatchTable.GL_LINEAR;
            minFilter = GlDispatchTable.GL_LINEAR_MIPMAP_LINEAR;
        }
        else
        {
            (magFilter, minFilter) = desc.FilterMode switch
            {
                0 => (GlDispatchTable.GL_NEAREST, GlDispatchTable.GL_NEAREST_MIPMAP_NEAREST),
                1 => (GlDispatchTable.GL_LINEAR, GlDispatchTable.GL_LINEAR_MIPMAP_NEAREST),
                2 => (GlDispatchTable.GL_LINEAR, GlDispatchTable.GL_LINEAR_MIPMAP_LINEAR),
                _ => throw new InvalidDataException($"Invalid sampler filter mode {desc.FilterMode}.")
            };
        }

        uint sampler = _gl.GenSampler();
        try
        {
            _gl.SamplerParameteri(sampler, GlDispatchTable.GL_TEXTURE_WRAP_S, (int)wrapU);
            _gl.SamplerParameteri(sampler, GlDispatchTable.GL_TEXTURE_WRAP_T, (int)wrapV);
            _gl.SamplerParameteri(sampler, GlDispatchTable.GL_TEXTURE_WRAP_R, (int)wrapW);
            if (desc.BorderZero)
            {
                float* border = stackalloc float[] { 0f, 0f, 0f, 0f };
                _gl.SamplerParameterfv(sampler, GL_TEXTURE_BORDER_COLOR, border);
            }
            _gl.SamplerParameteri(sampler, GlDispatchTable.GL_TEXTURE_MAG_FILTER, (int)magFilter);
            _gl.SamplerParameteri(sampler, GlDispatchTable.GL_TEXTURE_MIN_FILTER, (int)minFilter);
            _gl.SamplerParameterf(sampler, GlDispatchTable.GL_TEXTURE_LOD_BIAS, desc.MipBias);
            if (useAniso && _caps.SupportsAnisotropy)
            {
                _gl.SamplerParameterf(sampler, GlDispatchTable.GL_TEXTURE_MAX_ANISOTROPY,
                    Math.Clamp(desc.Anisotropy, 1f, _caps.MaxAnisotropy));
            }
            if (desc.Comparison)
            {
                _gl.SamplerParameteri(sampler, GlDispatchTable.GL_TEXTURE_COMPARE_MODE, (int)GlDispatchTable.GL_COMPARE_REF_TO_TEXTURE);
                _gl.SamplerParameteri(sampler, GlDispatchTable.GL_TEXTURE_COMPARE_FUNC, (int)OpenGlConversions.MapDepthFunc(desc.ComparisonFunc));
            }
            _gl.CheckError("CreateSampler");

            int id = resources.NextId();
            resources.Add(id, new GlSamplerResource(sampler, desc));
            return new GpuSamplerHandle(id);
        }
        catch
        {
            _gl.DeleteSampler(sampler);
            throw;
        }
    }

    internal GlTextureFormatInfo ResolveTextureFormat(
        PreviewTextureFormat format,
        bool srgb,
        out bool needsCpuDecode,
        ShaderPreviewTextureDimension dimension = ShaderPreviewTextureDimension.Texture2D,
        bool includeStencil = false)
    {
        needsCpuDecode = false;
        if (dimension == ShaderPreviewTextureDimension.Texture3D
            && (PreviewTextureFormatInfo.IsEtc2OrEac(format) || PreviewTextureFormatInfo.IsAstcLdr(format)))
        {
            needsCpuDecode = true;
            return format switch
            {
                PreviewTextureFormat.EacR11Unorm => new(GlDispatchTable.GL_R16, GlDispatchTable.GL_RED, GlDispatchTable.GL_UNSIGNED_SHORT, false),
                PreviewTextureFormat.EacR11Snorm => new(GlDispatchTable.GL_R16F, GlDispatchTable.GL_RED, GlDispatchTable.GL_HALF_FLOAT, false),
                PreviewTextureFormat.EacRg11Unorm => new(GlDispatchTable.GL_RG16F, GlDispatchTable.GL_RG, GlDispatchTable.GL_HALF_FLOAT, false),
                PreviewTextureFormat.EacRg11Snorm => new(GlDispatchTable.GL_RG16F, GlDispatchTable.GL_RG, GlDispatchTable.GL_HALF_FLOAT, false),
                _ => new(srgb ? GlDispatchTable.GL_SRGB8_ALPHA8 : GlDispatchTable.GL_RGBA8, GlDispatchTable.GL_BGRA, GlDispatchTable.GL_UNSIGNED_BYTE, false)
            };
        }
        switch (format)
        {
            case PreviewTextureFormat.Rgba32Float:
                return new(GlDispatchTable.GL_RGBA32F, GlDispatchTable.GL_RGBA, GlDispatchTable.GL_FLOAT, false);
            case PreviewTextureFormat.Rgba16Float:
                return new(GlDispatchTable.GL_RGBA16F, GlDispatchTable.GL_RGBA, GlDispatchTable.GL_HALF_FLOAT, false);
            case PreviewTextureFormat.R11G11B10Float:
                return new(GlDispatchTable.GL_R11F_G11F_B10F, GlDispatchTable.GL_RGB, GlDispatchTable.GL_UNSIGNED_INT_10F_11F_11F_REV, false);
            case PreviewTextureFormat.Rgba8Unorm:
                return new(srgb ? GlDispatchTable.GL_SRGB8_ALPHA8 : GlDispatchTable.GL_RGBA8, GlDispatchTable.GL_RGBA, GlDispatchTable.GL_UNSIGNED_BYTE, false);
            case PreviewTextureFormat.Rg16Float:
                return new(GlDispatchTable.GL_RG16F, GlDispatchTable.GL_RG, GlDispatchTable.GL_HALF_FLOAT, false);
            case PreviewTextureFormat.Depth32Float:
                return includeStencil
                    ? new(GL_DEPTH32F_STENCIL8, GlDispatchTable.GL_DEPTH_STENCIL, GL_FLOAT_32_UNSIGNED_INT_24_8_REV, false)
                    : new(GlDispatchTable.GL_DEPTH_COMPONENT32F, GlDispatchTable.GL_DEPTH_COMPONENT, GlDispatchTable.GL_FLOAT, false);
            case PreviewTextureFormat.R32Float:
                return new(GlDispatchTable.GL_R32F, GlDispatchTable.GL_RED, GlDispatchTable.GL_FLOAT, false);
            case PreviewTextureFormat.Depth24Stencil8:
                return new(GlDispatchTable.GL_DEPTH24_STENCIL8, GlDispatchTable.GL_DEPTH_STENCIL, GlDispatchTable.GL_UNSIGNED_INT_24_8, false);
            case PreviewTextureFormat.Rg8Unorm:
                return new(GlDispatchTable.GL_RG8, GlDispatchTable.GL_RG, GlDispatchTable.GL_UNSIGNED_BYTE, false);
            case PreviewTextureFormat.R16Float:
                return new(GlDispatchTable.GL_R16F, GlDispatchTable.GL_RED, GlDispatchTable.GL_HALF_FLOAT, false);
            case PreviewTextureFormat.R16Unorm:
                return new(GlDispatchTable.GL_R16, GlDispatchTable.GL_RED, GlDispatchTable.GL_UNSIGNED_SHORT, false);
            case PreviewTextureFormat.R8Unorm:
                return new(GlDispatchTable.GL_R8, GlDispatchTable.GL_RED, GlDispatchTable.GL_UNSIGNED_BYTE, false);
            case PreviewTextureFormat.A8Unorm:
                return new(GlDispatchTable.GL_R8, GlDispatchTable.GL_RED, GlDispatchTable.GL_UNSIGNED_BYTE, false);
            case PreviewTextureFormat.B5G6R5Unorm:
                return new(GlDispatchTable.GL_RGB565, GlDispatchTable.GL_RGB, GlDispatchTable.GL_UNSIGNED_SHORT_5_6_5, false);
            case PreviewTextureFormat.Bgra8Unorm:
                return new(srgb ? GlDispatchTable.GL_SRGB8_ALPHA8 : GlDispatchTable.GL_RGBA8, GlDispatchTable.GL_BGRA, GlDispatchTable.GL_UNSIGNED_BYTE, false);
            case PreviewTextureFormat.B4G4R4A4Unorm:
                return new(GlDispatchTable.GL_RGBA4, GlDispatchTable.GL_BGRA, GlDispatchTable.GL_UNSIGNED_SHORT_4_4_4_4_REV, false);
            case PreviewTextureFormat.Bc1Unorm:
                if (_caps.SupportsS3tc) return new(srgb ? GlDispatchTable.GL_COMPRESSED_SRGB_ALPHA_S3TC_DXT1_EXT : GlDispatchTable.GL_COMPRESSED_RGBA_S3TC_DXT1_EXT, 0, 0, true);
                needsCpuDecode = true;
                return new(srgb ? GlDispatchTable.GL_SRGB8_ALPHA8 : GlDispatchTable.GL_RGBA8, GlDispatchTable.GL_BGRA, GlDispatchTable.GL_UNSIGNED_BYTE, false);
            case PreviewTextureFormat.Bc2Unorm:
                if (_caps.SupportsS3tc) return new(srgb ? GlDispatchTable.GL_COMPRESSED_SRGB_ALPHA_S3TC_DXT3_EXT : GlDispatchTable.GL_COMPRESSED_RGBA_S3TC_DXT3_EXT, 0, 0, true);
                needsCpuDecode = true;
                return new(srgb ? GlDispatchTable.GL_SRGB8_ALPHA8 : GlDispatchTable.GL_RGBA8, GlDispatchTable.GL_BGRA, GlDispatchTable.GL_UNSIGNED_BYTE, false);
            case PreviewTextureFormat.Bc3Unorm:
                if (_caps.SupportsS3tc) return new(srgb ? GlDispatchTable.GL_COMPRESSED_SRGB_ALPHA_S3TC_DXT5_EXT : GlDispatchTable.GL_COMPRESSED_RGBA_S3TC_DXT5_EXT, 0, 0, true);
                needsCpuDecode = true;
                return new(srgb ? GlDispatchTable.GL_SRGB8_ALPHA8 : GlDispatchTable.GL_RGBA8, GlDispatchTable.GL_BGRA, GlDispatchTable.GL_UNSIGNED_BYTE, false);
            case PreviewTextureFormat.Bc4Unorm:
                if (_caps.SupportsRgtc) return new(GlDispatchTable.GL_COMPRESSED_RED_RGTC1, 0, 0, true);
                needsCpuDecode = true;
                return new(GlDispatchTable.GL_RGBA8, GlDispatchTable.GL_BGRA, GlDispatchTable.GL_UNSIGNED_BYTE, false);
            case PreviewTextureFormat.Bc5Unorm:
                if (_caps.SupportsRgtc) return new(GlDispatchTable.GL_COMPRESSED_RG_RGTC2, 0, 0, true);
                needsCpuDecode = true;
                return new(GlDispatchTable.GL_RGBA8, GlDispatchTable.GL_BGRA, GlDispatchTable.GL_UNSIGNED_BYTE, false);
            case PreviewTextureFormat.Bc6hUf16:
                if (_caps.SupportsBptc) return new(GlDispatchTable.GL_COMPRESSED_RGB_BPTC_UNSIGNED_FLOAT, 0, 0, true);
                needsCpuDecode = true;
                return new(GlDispatchTable.GL_RGBA16F, GlDispatchTable.GL_RGBA, GlDispatchTable.GL_HALF_FLOAT, false);
            case PreviewTextureFormat.Bc7Unorm:
                if (_caps.SupportsBptc) return new(srgb ? GlDispatchTable.GL_COMPRESSED_SRGB_ALPHA_BPTC_UNORM : GlDispatchTable.GL_COMPRESSED_RGBA_BPTC_UNORM, 0, 0, true);
                needsCpuDecode = true;
                return new(srgb ? GlDispatchTable.GL_SRGB8_ALPHA8 : GlDispatchTable.GL_RGBA8, GlDispatchTable.GL_BGRA, GlDispatchTable.GL_UNSIGNED_BYTE, false);
            case PreviewTextureFormat.Etc2Rgb8Unorm:
                if (_caps.SupportsEtc2) return new(srgb ? GlDispatchTable.GL_COMPRESSED_SRGB8_ETC2 : GlDispatchTable.GL_COMPRESSED_RGB8_ETC2, 0, 0, true);
                needsCpuDecode = true;
                return new(srgb ? GlDispatchTable.GL_SRGB8_ALPHA8 : GlDispatchTable.GL_RGBA8, GlDispatchTable.GL_BGRA, GlDispatchTable.GL_UNSIGNED_BYTE, false);
            case PreviewTextureFormat.Etc2Rgb8A1Unorm:
                if (_caps.SupportsEtc2) return new(srgb ? GlDispatchTable.GL_COMPRESSED_SRGB8_PUNCHTHROUGH_ALPHA1_ETC2 : GlDispatchTable.GL_COMPRESSED_RGB8_PUNCHTHROUGH_ALPHA1_ETC2, 0, 0, true);
                needsCpuDecode = true;
                return new(srgb ? GlDispatchTable.GL_SRGB8_ALPHA8 : GlDispatchTable.GL_RGBA8, GlDispatchTable.GL_BGRA, GlDispatchTable.GL_UNSIGNED_BYTE, false);
            case PreviewTextureFormat.Etc2Rgba8Unorm:
                if (_caps.SupportsEtc2) return new(srgb ? GlDispatchTable.GL_COMPRESSED_SRGB8_ALPHA8_ETC2_EAC : GlDispatchTable.GL_COMPRESSED_RGBA8_ETC2_EAC, 0, 0, true);
                needsCpuDecode = true;
                return new(srgb ? GlDispatchTable.GL_SRGB8_ALPHA8 : GlDispatchTable.GL_RGBA8, GlDispatchTable.GL_BGRA, GlDispatchTable.GL_UNSIGNED_BYTE, false);
            case PreviewTextureFormat.EacR11Unorm:
                if (_caps.SupportsEtc2) return new(GlDispatchTable.GL_COMPRESSED_R11_EAC, 0, 0, true);
                needsCpuDecode = true;
                return new(GlDispatchTable.GL_R16, GlDispatchTable.GL_RED, GlDispatchTable.GL_UNSIGNED_SHORT, false);
            case PreviewTextureFormat.EacR11Snorm:
                if (_caps.SupportsEtc2) return new(GlDispatchTable.GL_COMPRESSED_SIGNED_R11_EAC, 0, 0, true);
                needsCpuDecode = true;
                return new(GlDispatchTable.GL_R16F, GlDispatchTable.GL_RED, GlDispatchTable.GL_HALF_FLOAT, false);
            case PreviewTextureFormat.EacRg11Unorm:
                if (_caps.SupportsEtc2) return new(GlDispatchTable.GL_COMPRESSED_RG11_EAC, 0, 0, true);
                needsCpuDecode = true;
                return new(GlDispatchTable.GL_RG16F, GlDispatchTable.GL_RG, GlDispatchTable.GL_HALF_FLOAT, false);
            case PreviewTextureFormat.EacRg11Snorm:
                if (_caps.SupportsEtc2) return new(GlDispatchTable.GL_COMPRESSED_SIGNED_RG11_EAC, 0, 0, true);
                needsCpuDecode = true;
                return new(GlDispatchTable.GL_RG16F, GlDispatchTable.GL_RG, GlDispatchTable.GL_HALF_FLOAT, false);
            case PreviewTextureFormat.Astc4x4Unorm:
                if (_caps.SupportsAstcLdr) return new(srgb ? GlDispatchTable.GL_COMPRESSED_SRGB8_ALPHA8_ASTC_4x4_KHR : GlDispatchTable.GL_COMPRESSED_RGBA_ASTC_4x4_KHR, 0, 0, true);
                needsCpuDecode = true;
                return new(srgb ? GlDispatchTable.GL_SRGB8_ALPHA8 : GlDispatchTable.GL_RGBA8, GlDispatchTable.GL_BGRA, GlDispatchTable.GL_UNSIGNED_BYTE, false);
            case PreviewTextureFormat.Astc5x5Unorm:
                if (_caps.SupportsAstcLdr) return new(srgb ? GlDispatchTable.GL_COMPRESSED_SRGB8_ALPHA8_ASTC_5x5_KHR : GlDispatchTable.GL_COMPRESSED_RGBA_ASTC_5x5_KHR, 0, 0, true);
                needsCpuDecode = true;
                return new(srgb ? GlDispatchTable.GL_SRGB8_ALPHA8 : GlDispatchTable.GL_RGBA8, GlDispatchTable.GL_BGRA, GlDispatchTable.GL_UNSIGNED_BYTE, false);
            case PreviewTextureFormat.Astc6x6Unorm:
                if (_caps.SupportsAstcLdr) return new(srgb ? GlDispatchTable.GL_COMPRESSED_SRGB8_ALPHA8_ASTC_6x6_KHR : GlDispatchTable.GL_COMPRESSED_RGBA_ASTC_6x6_KHR, 0, 0, true);
                needsCpuDecode = true;
                return new(srgb ? GlDispatchTable.GL_SRGB8_ALPHA8 : GlDispatchTable.GL_RGBA8, GlDispatchTable.GL_BGRA, GlDispatchTable.GL_UNSIGNED_BYTE, false);
            case PreviewTextureFormat.Astc8x8Unorm:
                if (_caps.SupportsAstcLdr) return new(srgb ? GlDispatchTable.GL_COMPRESSED_SRGB8_ALPHA8_ASTC_8x8_KHR : GlDispatchTable.GL_COMPRESSED_RGBA_ASTC_8x8_KHR, 0, 0, true);
                needsCpuDecode = true;
                return new(srgb ? GlDispatchTable.GL_SRGB8_ALPHA8 : GlDispatchTable.GL_RGBA8, GlDispatchTable.GL_BGRA, GlDispatchTable.GL_UNSIGNED_BYTE, false);
            case PreviewTextureFormat.Astc10x10Unorm:
                if (_caps.SupportsAstcLdr) return new(srgb ? GlDispatchTable.GL_COMPRESSED_SRGB8_ALPHA8_ASTC_10x10_KHR : GlDispatchTable.GL_COMPRESSED_RGBA_ASTC_10x10_KHR, 0, 0, true);
                needsCpuDecode = true;
                return new(srgb ? GlDispatchTable.GL_SRGB8_ALPHA8 : GlDispatchTable.GL_RGBA8, GlDispatchTable.GL_BGRA, GlDispatchTable.GL_UNSIGNED_BYTE, false);
            case PreviewTextureFormat.Astc12x12Unorm:
                if (_caps.SupportsAstcLdr) return new(srgb ? GlDispatchTable.GL_COMPRESSED_SRGB8_ALPHA8_ASTC_12x12_KHR : GlDispatchTable.GL_COMPRESSED_RGBA_ASTC_12x12_KHR, 0, 0, true);
                needsCpuDecode = true;
                return new(srgb ? GlDispatchTable.GL_SRGB8_ALPHA8 : GlDispatchTable.GL_RGBA8, GlDispatchTable.GL_BGRA, GlDispatchTable.GL_UNSIGNED_BYTE, false);
            default:
                throw new NotSupportedException($"Unsupported preview texture format {format}.");
        }
    }

    private static uint ResolveTextureTarget(PreviewTextureDesc desc)
    {
        if (desc.SampleCount > 1)
        {
            return GlDispatchTable.GL_TEXTURE_2D_MULTISAMPLE;
        }
        return desc.Dimension switch
        {
            ShaderPreviewTextureDimension.Texture2D => GlDispatchTable.GL_TEXTURE_2D,
            ShaderPreviewTextureDimension.Texture3D => GlDispatchTable.GL_TEXTURE_3D,
            ShaderPreviewTextureDimension.Cube => GlDispatchTable.GL_TEXTURE_CUBE_MAP,
            ShaderPreviewTextureDimension.Texture2DArray => GlDispatchTable.GL_TEXTURE_2D_ARRAY,
            ShaderPreviewTextureDimension.TextureCubeArray => GlDispatchTable.GL_TEXTURE_CUBE_MAP_ARRAY,
            _ => throw new ArgumentOutOfRangeException(nameof(desc.Dimension))
        };
    }

    internal uint EnsureShadowDepthMirror(GlTextureResource tex)
    {
        const uint GL_DRAW_FRAMEBUFFER_BINDING = 0x8CA6;
        const uint GL_CURRENT_PROGRAM = 0x8B8D;
        const uint GL_VERTEX_ARRAY_BINDING = 0x85B5;
        const uint GL_ACTIVE_TEXTURE = 0x84E0;
        const uint GL_SAMPLER_BINDING = 0x8919;
        const uint GL_VIEWPORT = 0x0BA2;
        const uint GL_COLOR_WRITEMASK = 0x0C23;
        const uint GL_DEPTH_WRITEMASK = 0x0B72;
        const uint GL_DEPTH_FUNC = 0x0B74;

        uint target = tex.Target;
        bool isArray = target == GlDispatchTable.GL_TEXTURE_2D_ARRAY;
        bool isCube = target == GlDispatchTable.GL_TEXTURE_CUBE_MAP;
        bool isCubeArray = target == GlDispatchTable.GL_TEXTURE_CUBE_MAP_ARRAY;
        if (target != GlDispatchTable.GL_TEXTURE_2D && !isArray && !isCube && !isCubeArray)
        {
            throw new NotSupportedException($"R32Float shadow depth mirror is not supported for OpenGL target 0x{target:X}.");
        }

        int width = tex.Desc.Width;
        int height = tex.Desc.Height;
        int layers = isCube ? 6 : isCubeArray ? Math.Max(6, tex.Desc.ArraySize) : isArray ? Math.Max(1, tex.Desc.ArraySize) : 1;

        if (tex.ShadowDepthMirror == 0)
        {
            long mirrorBytes = checked((long)width * height * layers * sizeof(float));
            uint mirror = 0;
            try
            {
                resources.ExecuteWithOomRecovery(mirrorBytes, () =>
                {
                    mirror = _gl.GenTexture();
                    _gl.BindTexture(target, mirror);
                    _gl.TexParameteri(target, GlDispatchTable.GL_TEXTURE_BASE_LEVEL, 0);
                    _gl.TexParameteri(target, GlDispatchTable.GL_TEXTURE_MAX_LEVEL, 0);
                    _gl.TexParameteri(target, GlDispatchTable.GL_TEXTURE_MIN_FILTER, (int)GlDispatchTable.GL_LINEAR);
                    _gl.TexParameteri(target, GlDispatchTable.GL_TEXTURE_MAG_FILTER, (int)GlDispatchTable.GL_LINEAR);
                    _gl.TexParameteri(target, GlDispatchTable.GL_TEXTURE_WRAP_S, (int)GlDispatchTable.GL_CLAMP_TO_EDGE);
                    _gl.TexParameteri(target, GlDispatchTable.GL_TEXTURE_WRAP_T, (int)GlDispatchTable.GL_CLAMP_TO_EDGE);
                    if (isCube || isCubeArray || isArray)
                    {
                        _gl.TexParameteri(target, GlDispatchTable.GL_TEXTURE_WRAP_R, (int)GlDispatchTable.GL_CLAMP_TO_EDGE);
                    }
                    using var unpack = new OpenGlPixelUnpack(_gl);
                    if (isArray || isCubeArray)
                    {
                        _gl.TexImage3D(target, 0, (int)GlDispatchTable.GL_DEPTH_COMPONENT32F,
                            width, height, layers, 0, GlDispatchTable.GL_DEPTH_COMPONENT, GlDispatchTable.GL_FLOAT, null);
                    }
                    else if (isCube)
                    {
                        for (uint face = 0; face < 6; face++)
                        {
                            _gl.TexImage2D(GlDispatchTable.GL_TEXTURE_CUBE_MAP_POSITIVE_X + face, 0,
                                (int)GlDispatchTable.GL_DEPTH_COMPONENT32F, width, height, 0,
                                GlDispatchTable.GL_DEPTH_COMPONENT, GlDispatchTable.GL_FLOAT, null);
                        }
                    }
                    else
                    {
                        _gl.TexImage2D(GlDispatchTable.GL_TEXTURE_2D, 0, (int)GlDispatchTable.GL_DEPTH_COMPONENT32F,
                            width, height, 0, GlDispatchTable.GL_DEPTH_COMPONENT, GlDispatchTable.GL_FLOAT, null);
                    }
                    _gl.CheckError("AllocateShadowDepthMirror", mirrorBytes);
                });
                tex.ShadowDepthMirror = mirror;
                tex.ShadowDepthMirrorBytes = mirrorBytes;
                tex.ShadowDepthMirrorDirty = true;
                mirror = 0;
            }
            finally
            {
                if (mirror != 0) _gl.DeleteTexture(mirror);
                _gl.BindTexture(target, 0);
            }
        }

        if (!tex.ShadowDepthMirrorDirty)
        {
            return tex.ShadowDepthMirror;
        }

        int savedDrawFbo = _gl.GetInteger(GL_DRAW_FRAMEBUFFER_BINDING);
        int savedProgram = _gl.GetInteger(GL_CURRENT_PROGRAM);
        int savedVao = _gl.GetInteger(GL_VERTEX_ARRAY_BINDING);
        int savedActiveTex = _gl.GetInteger(GL_ACTIVE_TEXTURE);
        _gl.ActiveTexture(GlDispatchTable.GL_TEXTURE0);
        int savedSampler0 = _gl.GetInteger(GL_SAMPLER_BINDING);
        uint texBindingPname = target switch
        {
            GlDispatchTable.GL_TEXTURE_2D_ARRAY => 0x8C1Du,
            GlDispatchTable.GL_TEXTURE_CUBE_MAP => 0x8514u,
            GlDispatchTable.GL_TEXTURE_CUBE_MAP_ARRAY => 0x900Au,
            _ => 0x8069u
        };
        int savedTex0 = _gl.GetInteger(texBindingPname);
        int* savedViewport = stackalloc int[4];
        _gl.GetIntegerv(GL_VIEWPORT, savedViewport);
        int* savedColorMask = stackalloc int[4];
        _gl.GetIntegerv(GL_COLOR_WRITEMASK, savedColorMask);
        int savedDepthMask = _gl.GetInteger(GL_DEPTH_WRITEMASK);
        int savedDepthFunc = _gl.GetInteger(GL_DEPTH_FUNC);
        bool savedDepthTest = _glIsEnabled != null && _glIsEnabled(GlDispatchTable.GL_DEPTH_TEST) != 0;
        bool savedCull = _glIsEnabled != null && _glIsEnabled(GlDispatchTable.GL_CULL_FACE) != 0;
        bool savedBlend = _glIsEnabled != null && _glIsEnabled(GlDispatchTable.GL_BLEND) != 0;
        bool savedScissor = _glIsEnabled != null && _glIsEnabled(GlDispatchTable.GL_SCISSOR_TEST) != 0;
        bool savedStencil = _glIsEnabled != null && _glIsEnabled(GlDispatchTable.GL_STENCIL_TEST) != 0;
        bool savedSrgb = _glIsEnabled != null && _glIsEnabled(GlDispatchTable.GL_FRAMEBUFFER_SRGB) != 0;

        try
        {
            EnsureShadowMirrorPipeline(target);
            _gl.BindFramebuffer(GlDispatchTable.GL_DRAW_FRAMEBUFFER, _shadowMirrorFbo);
            _gl.DrawBuffer(GlDispatchTable.GL_NONE);
            _gl.Viewport(0, 0, width, height);
            _gl.ColorMask(0, 0, 0, 0);
            _gl.DepthMask(1);
            _gl.Enable(GlDispatchTable.GL_DEPTH_TEST);
            _gl.DepthFunc(GlDispatchTable.GL_ALWAYS);
            _gl.Disable(GlDispatchTable.GL_CULL_FACE);
            _gl.Disable(GlDispatchTable.GL_BLEND);
            _gl.Disable(GlDispatchTable.GL_SCISSOR_TEST);
            _gl.Disable(GlDispatchTable.GL_STENCIL_TEST);
            _gl.Disable(GlDispatchTable.GL_FRAMEBUFFER_SRGB);

            _gl.BindVertexArray(_shadowMirrorVao);
            _gl.ActiveTexture(GlDispatchTable.GL_TEXTURE0);
            _gl.BindTexture(target, tex.GlTexture);
            _gl.BindSampler(0, _shadowMirrorSampler);

            if (isCubeArray)
            {
                _gl.UseProgram(_shadowMirrorProgramCubeArray);
                if (_shadowMirrorCubeArraySrcLoc >= 0) _gl.Uniform1i(_shadowMirrorCubeArraySrcLoc, 0);
                for (int layer = 0; layer < layers; layer++)
                {
                    _gl.FramebufferTextureLayer(GlDispatchTable.GL_DRAW_FRAMEBUFFER, GlDispatchTable.GL_DEPTH_ATTACHMENT,
                        tex.ShadowDepthMirror, 0, layer);
                    if (_shadowMirrorCubeArrayCubeLoc >= 0) _gl.Uniform1i(_shadowMirrorCubeArrayCubeLoc, layer / 6);
                    if (_shadowMirrorCubeArrayFaceLoc >= 0) _gl.Uniform1i(_shadowMirrorCubeArrayFaceLoc, layer % 6);
                    _gl.DrawArrays(GlDispatchTable.GL_TRIANGLES, 0, 3);
                }
            }
            else if (isCube)
            {
                _gl.UseProgram(_shadowMirrorProgramCube);
                if (_shadowMirrorCubeSrcLoc >= 0) _gl.Uniform1i(_shadowMirrorCubeSrcLoc, 0);
                for (int face = 0; face < 6; face++)
                {
                    _gl.FramebufferTexture2D(GlDispatchTable.GL_DRAW_FRAMEBUFFER, GlDispatchTable.GL_DEPTH_ATTACHMENT,
                        GlDispatchTable.GL_TEXTURE_CUBE_MAP_POSITIVE_X + (uint)face, tex.ShadowDepthMirror, 0);
                    if (_shadowMirrorCubeFaceLoc >= 0) _gl.Uniform1i(_shadowMirrorCubeFaceLoc, face);
                    _gl.DrawArrays(GlDispatchTable.GL_TRIANGLES, 0, 3);
                }
            }
            else if (isArray)
            {
                _gl.UseProgram(_shadowMirrorProgram2DArray);
                if (_shadowMirror2DArraySrcLoc >= 0) _gl.Uniform1i(_shadowMirror2DArraySrcLoc, 0);
                for (int layer = 0; layer < layers; layer++)
                {
                    _gl.FramebufferTextureLayer(GlDispatchTable.GL_DRAW_FRAMEBUFFER, GlDispatchTable.GL_DEPTH_ATTACHMENT,
                        tex.ShadowDepthMirror, 0, layer);
                    if (_shadowMirror2DArrayLayerLoc >= 0) _gl.Uniform1i(_shadowMirror2DArrayLayerLoc, layer);
                    _gl.DrawArrays(GlDispatchTable.GL_TRIANGLES, 0, 3);
                }
            }
            else
            {
                _gl.FramebufferTexture2D(GlDispatchTable.GL_DRAW_FRAMEBUFFER, GlDispatchTable.GL_DEPTH_ATTACHMENT,
                    GlDispatchTable.GL_TEXTURE_2D, tex.ShadowDepthMirror, 0);
                _gl.UseProgram(_shadowMirrorProgram2D);
                if (_shadowMirror2DSrcLoc >= 0) _gl.Uniform1i(_shadowMirror2DSrcLoc, 0);
                _gl.DrawArrays(GlDispatchTable.GL_TRIANGLES, 0, 3);
            }

            if (_gl.MemoryBarrier != null)
            {
                _gl.MemoryBarrier(GlDispatchTable.GL_TEXTURE_FETCH_BARRIER_BIT | GlDispatchTable.GL_FRAMEBUFFER_BARRIER_BIT);
            }
            _gl.CheckError("EnsureShadowDepthMirror");
            tex.ShadowDepthMirrorDirty = false;
            return tex.ShadowDepthMirror;
        }
        catch
        {
            if (tex.ShadowDepthMirror != 0)
            {
                _gl.DeleteTexture(tex.ShadowDepthMirror);
                tex.ShadowDepthMirror = 0;
                tex.ShadowDepthMirrorBytes = 0L;
            }
            throw;
        }
        finally
        {
            _gl.FramebufferTexture2D(GlDispatchTable.GL_DRAW_FRAMEBUFFER, GlDispatchTable.GL_DEPTH_ATTACHMENT, GlDispatchTable.GL_TEXTURE_2D, 0, 0);
            _gl.BindFramebuffer(GlDispatchTable.GL_DRAW_FRAMEBUFFER, (uint)savedDrawFbo);
            _gl.UseProgram((uint)savedProgram);
            _gl.BindVertexArray((uint)savedVao);
            _gl.ActiveTexture(GlDispatchTable.GL_TEXTURE0);
            _gl.BindSampler(0, (uint)savedSampler0);
            _gl.BindTexture(target, (uint)savedTex0);
            _gl.ActiveTexture((uint)savedActiveTex);
            _gl.Viewport(savedViewport[0], savedViewport[1], savedViewport[2], savedViewport[3]);
            _gl.ColorMask(
                savedColorMask[0] != 0 ? (byte)1 : (byte)0,
                savedColorMask[1] != 0 ? (byte)1 : (byte)0,
                savedColorMask[2] != 0 ? (byte)1 : (byte)0,
                savedColorMask[3] != 0 ? (byte)1 : (byte)0);
            _gl.DepthMask(savedDepthMask != 0 ? (byte)1 : (byte)0);
            _gl.DepthFunc((uint)savedDepthFunc);
            if (savedDepthTest) _gl.Enable(GlDispatchTable.GL_DEPTH_TEST); else _gl.Disable(GlDispatchTable.GL_DEPTH_TEST);
            if (savedCull) _gl.Enable(GlDispatchTable.GL_CULL_FACE); else _gl.Disable(GlDispatchTable.GL_CULL_FACE);
            if (savedBlend) _gl.Enable(GlDispatchTable.GL_BLEND); else _gl.Disable(GlDispatchTable.GL_BLEND);
            if (savedScissor) _gl.Enable(GlDispatchTable.GL_SCISSOR_TEST); else _gl.Disable(GlDispatchTable.GL_SCISSOR_TEST);
            if (savedStencil) _gl.Enable(GlDispatchTable.GL_STENCIL_TEST); else _gl.Disable(GlDispatchTable.GL_STENCIL_TEST);
            if (savedSrgb) _gl.Enable(GlDispatchTable.GL_FRAMEBUFFER_SRGB); else _gl.Disable(GlDispatchTable.GL_FRAMEBUFFER_SRGB);
        }
    }

    private void EnsureShadowMirrorPipeline(uint target)
    {
        if (_shadowMirrorFbo == 0)
        {
            _shadowMirrorFbo = _gl.GenFramebuffer();
        }
        if (_shadowMirrorVao == 0)
        {
            _shadowMirrorVao = _gl.GenVertexArray();
        }
        if (_shadowMirrorSampler == 0)
        {
            _shadowMirrorSampler = _gl.GenSampler();
            _gl.SamplerParameteri(_shadowMirrorSampler, GlDispatchTable.GL_TEXTURE_MIN_FILTER, (int)GlDispatchTable.GL_NEAREST);
            _gl.SamplerParameteri(_shadowMirrorSampler, GlDispatchTable.GL_TEXTURE_MAG_FILTER, (int)GlDispatchTable.GL_NEAREST);
            _gl.SamplerParameteri(_shadowMirrorSampler, GlDispatchTable.GL_TEXTURE_WRAP_S, (int)GlDispatchTable.GL_CLAMP_TO_EDGE);
            _gl.SamplerParameteri(_shadowMirrorSampler, GlDispatchTable.GL_TEXTURE_WRAP_T, (int)GlDispatchTable.GL_CLAMP_TO_EDGE);
            _gl.SamplerParameteri(_shadowMirrorSampler, GlDispatchTable.GL_TEXTURE_WRAP_R, (int)GlDispatchTable.GL_CLAMP_TO_EDGE);
        }

        const string vsSrc = "#version 330 core\nvoid main() { vec2 p = vec2((gl_VertexID == 1) ? 3.0 : -1.0, (gl_VertexID == 2) ? 3.0 : -1.0); gl_Position = vec4(p, 0.0, 1.0); }\n";

        if (target == GlDispatchTable.GL_TEXTURE_2D && _shadowMirrorProgram2D == 0)
        {
            const string fs = "#version 330 core\nuniform sampler2D uSrc;\nvoid main() { gl_FragDepth = texelFetch(uSrc, ivec2(gl_FragCoord.xy), 0).r; }\n";
            _shadowMirrorProgram2D = LinkShadowMirrorProgram(vsSrc, fs);
            _shadowMirror2DSrcLoc = _gl.GetUniformLocationUtf8(_shadowMirrorProgram2D, "uSrc");
        }
        else if (target == GlDispatchTable.GL_TEXTURE_2D_ARRAY && _shadowMirrorProgram2DArray == 0)
        {
            const string fs = "#version 330 core\nuniform sampler2DArray uSrc;\nuniform int uLayer;\nvoid main() { gl_FragDepth = texelFetch(uSrc, ivec3(ivec2(gl_FragCoord.xy), uLayer), 0).r; }\n";
            _shadowMirrorProgram2DArray = LinkShadowMirrorProgram(vsSrc, fs);
            _shadowMirror2DArraySrcLoc = _gl.GetUniformLocationUtf8(_shadowMirrorProgram2DArray, "uSrc");
            _shadowMirror2DArrayLayerLoc = _gl.GetUniformLocationUtf8(_shadowMirrorProgram2DArray, "uLayer");
        }
        else if (target == GlDispatchTable.GL_TEXTURE_CUBE_MAP && _shadowMirrorProgramCube == 0)
        {
            const string fs = """
                #version 330 core
                uniform samplerCube uSrc;
                uniform int uFace;
                vec3 faceDir(int face, vec2 uv) {
                    vec2 st = uv * 2.0 - 1.0;
                    if (face == 0) return vec3(1.0, -st.y, -st.x);
                    if (face == 1) return vec3(-1.0, -st.y, st.x);
                    if (face == 2) return vec3(st.x, 1.0, st.y);
                    if (face == 3) return vec3(st.x, -1.0, -st.y);
                    if (face == 4) return vec3(st.x, -st.y, 1.0);
                    return vec3(-st.x, -st.y, -1.0);
                }
                void main() {
                    vec2 uv = gl_FragCoord.xy / vec2(textureSize(uSrc, 0));
                    gl_FragDepth = textureLod(uSrc, faceDir(uFace, uv), 0.0).r;
                }
                """;
            _shadowMirrorProgramCube = LinkShadowMirrorProgram(vsSrc, fs);
            _shadowMirrorCubeSrcLoc = _gl.GetUniformLocationUtf8(_shadowMirrorProgramCube, "uSrc");
            _shadowMirrorCubeFaceLoc = _gl.GetUniformLocationUtf8(_shadowMirrorProgramCube, "uFace");
        }
        else if (target == GlDispatchTable.GL_TEXTURE_CUBE_MAP_ARRAY && _shadowMirrorProgramCubeArray == 0)
        {
            const string fs = """
                #version 400 core
                uniform samplerCubeArray uSrc;
                uniform int uFace;
                uniform int uCube;
                vec3 faceDir(int face, vec2 uv) {
                    vec2 st = uv * 2.0 - 1.0;
                    if (face == 0) return vec3(1.0, -st.y, -st.x);
                    if (face == 1) return vec3(-1.0, -st.y, st.x);
                    if (face == 2) return vec3(st.x, 1.0, st.y);
                    if (face == 3) return vec3(st.x, -1.0, -st.y);
                    if (face == 4) return vec3(st.x, -st.y, 1.0);
                    return vec3(-st.x, -st.y, -1.0);
                }
                void main() {
                    vec2 uv = gl_FragCoord.xy / vec2(textureSize(uSrc, 0).xy);
                    gl_FragDepth = textureLod(uSrc, vec4(faceDir(uFace, uv), float(uCube)), 0.0).r;
                }
                """;
            _shadowMirrorProgramCubeArray = LinkShadowMirrorProgram(vsSrc, fs);
            _shadowMirrorCubeArraySrcLoc = _gl.GetUniformLocationUtf8(_shadowMirrorProgramCubeArray, "uSrc");
            _shadowMirrorCubeArrayFaceLoc = _gl.GetUniformLocationUtf8(_shadowMirrorProgramCubeArray, "uFace");
            _shadowMirrorCubeArrayCubeLoc = _gl.GetUniformLocationUtf8(_shadowMirrorProgramCubeArray, "uCube");
        }
    }

    private uint LinkShadowMirrorProgram(string vsSrc, string fsSrc)
    {
        uint vs = _gl.CompileShaderStage(GlDispatchTable.GL_VERTEX_SHADER, vsSrc);
        uint fs = 0;
        try
        {
            fs = _gl.CompileShaderStage(GlDispatchTable.GL_FRAGMENT_SHADER, fsSrc);
            Span<uint> stages = [vs, fs];
            return _gl.LinkProgramStages(stages, retrievableBinary: false);
        }
        finally
        {
            if (vs != 0) _gl.DeleteShader(vs);
            if (fs != 0) _gl.DeleteShader(fs);
        }
    }

    internal void DisposeShadowMirrorResources()
    {
        if (_shadowMirrorProgram2D != 0) { _gl.DeleteProgram(_shadowMirrorProgram2D); _shadowMirrorProgram2D = 0; }
        if (_shadowMirrorProgram2DArray != 0) { _gl.DeleteProgram(_shadowMirrorProgram2DArray); _shadowMirrorProgram2DArray = 0; }
        if (_shadowMirrorProgramCube != 0) { _gl.DeleteProgram(_shadowMirrorProgramCube); _shadowMirrorProgramCube = 0; }
        if (_shadowMirrorProgramCubeArray != 0) { _gl.DeleteProgram(_shadowMirrorProgramCubeArray); _shadowMirrorProgramCubeArray = 0; }
        if (_shadowMirrorSampler != 0) { _gl.DeleteSampler(_shadowMirrorSampler); _shadowMirrorSampler = 0; }
        if (_shadowMirrorVao != 0) { _gl.DeleteVertexArray(_shadowMirrorVao); _shadowMirrorVao = 0; }
        if (_shadowMirrorFbo != 0) { _gl.DeleteFramebuffer(_shadowMirrorFbo); _shadowMirrorFbo = 0; }
    }

}
