using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Footprint
    {
        internal long Offset;
        internal int Format, Width, Height, Depth, Pitch;
    }

    [StructLayout(LayoutKind.Explicit, Size = 48)]
    internal struct CopyLocation
    {
        [FieldOffset(0)] internal nint Ptr;
        [FieldOffset(8)] internal int Type;
        [FieldOffset(16)] internal int Subresource;
        [FieldOffset(16)] internal Footprint Layout;
    }

    private static int DxFormat(PreviewTextureFormat format, bool srgb = false) => format switch
    {
        PreviewTextureFormat.Rgba32Float => 2,
        PreviewTextureFormat.Rgba16Float => 10,
        PreviewTextureFormat.Rgba8Unorm => srgb ? 29 : 28,
        PreviewTextureFormat.Bgra8Unorm => srgb ? 91 : 87,
        PreviewTextureFormat.Rg16Float => 34,
        PreviewTextureFormat.Depth32Float => 40,
        PreviewTextureFormat.Depth24Stencil8 => 45,
        PreviewTextureFormat.R32Float => 41,
        PreviewTextureFormat.Rg8Unorm => 49,
        PreviewTextureFormat.R16Float => 54,
        PreviewTextureFormat.R16Unorm => 56,
        PreviewTextureFormat.R8Unorm => 61,
        PreviewTextureFormat.A8Unorm => 65,
        PreviewTextureFormat.Bc1Unorm => srgb ? 72 : 71,
        PreviewTextureFormat.Bc2Unorm => srgb ? 75 : 74,
        PreviewTextureFormat.Bc3Unorm => srgb ? 78 : 77,
        PreviewTextureFormat.Bc4Unorm => 80,
        PreviewTextureFormat.Bc5Unorm => 83,
        PreviewTextureFormat.Bc6hUf16 => 95,
        PreviewTextureFormat.Bc7Unorm => srgb ? 99 : 98,
        PreviewTextureFormat.B5G6R5Unorm => 85,
        PreviewTextureFormat.B4G4R4A4Unorm => 115,
        PreviewTextureFormat.R11G11B10Float => 26,
        _ => throw new NotSupportedException($"No D3D12 texture format for {format}.")
    };

    private static ResourceDesc DescribeTexture(in PreviewTextureDesc desc, out int target, out int srv)
    {
        if (desc.Width <= 0 || desc.Height <= 0 || desc.Depth <= 0 || desc.ArraySize <= 0 || desc.MipLevels <= 0 ||
            desc.SampleCount <= 0 || desc.SampleCount > 1 && desc.MipLevels != 1)
            throw new ArgumentException("Invalid texture dimensions or samples.");
        if (desc.SharedKeyedMutex) throw new NotSupportedException("D3D12 does not support keyed mutex presentation.");
        bool volume = desc.Dimension == ShaderPreviewTextureDimension.Texture3D;
        bool depth = PreviewTextureFormatInfo.IsDepthFormat(desc.Format);
        target = desc.Format == PreviewTextureFormat.Depth32Float && desc.IncludeStencil ? 20 :
            DxFormat(desc.BgraOrder && desc.Format == PreviewTextureFormat.Rgba8Unorm ? PreviewTextureFormat.Bgra8Unorm : desc.Format, desc.Srgb);
        int format = target switch { 20 => 19, 40 => 39, 45 => 44, _ => target };
        srv = target switch { 20 => 21, 40 => 41, 45 => 46, _ => target };
        int flags = ((desc.Usage & PreviewTextureUsage.RenderTarget) != 0 ? 1 : 0) |
            ((desc.Usage & PreviewTextureUsage.DepthStencil) != 0 ? 2 : 0) |
            ((desc.Usage & PreviewTextureUsage.UnorderedAccess) != 0 ? 4 : 0);
        if (!depth && (flags & 2) != 0) throw new ArgumentException("Expected a depth format.");
        return new()
        {
            Dimension = volume ? 4 : 3, Width = (uint)desc.Width, Height = (uint)desc.Height,
            DepthOrArray = checked((ushort)(volume ? desc.Depth : desc.ArraySize)), Mips = checked((ushort)desc.MipLevels),
            Format = format, Samples = desc.SampleCount, Flags = flags
        };
    }

    private const string MipDownsample2dPs = """
        Texture2D<float4> srcTex : register(t0);
        SamplerState linearClamp : register(s0);
        float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target {
            return srcTex.SampleLevel(linearClamp, uv, 0);
        }
        """;

    private const string MipDownsample2dArrayPs = """
        Texture2DArray<float4> srcTex : register(t0);
        SamplerState linearClamp : register(s0);
        float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target {
            return srcTex.SampleLevel(linearClamp, float3(uv, 0), 0);
        }
        """;

    private const string MipDownsample3dPs = """
        cbuffer Mip3dSlice : register(b0) { float wCoord; float3 pad; };
        Texture3D<float4> srcTex : register(t0);
        SamplerState linearClamp : register(s0);
        float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target {
            return srcTex.SampleLevel(linearClamp, float3(uv, wCoord), 0);
        }
        """;

    private GpuGraphicsPipelineHandle _mip2dPipeline, _mip2dArrayPipeline, _mip3dPipeline;
    private nuint[] _mipRtvScratch = [];

    private bool SupportsMipRenderTargetFormat(int targetFormat, bool volume)
    {
        int* query = stackalloc int[] { targetFormat, 0, 0 };
        int hr = Feature(3, query, 12);
        if (hr == unchecked((int)0x80004005)) return false;
        Check(hr, "FORMAT_SUPPORT for mip generation");
        int required = volume ? 0x5240 : 0x5200;
        return (query[1] & required) == required;
    }

    private ResourceDesc DescribeNormalizedTexture(in PreviewTextureDesc desc, out PreviewTextureDesc effectiveDesc,
        out int target, out int srv, out bool expandedMips)
    {
        ResourceDesc info = DescribeTexture(desc, out target, out srv);
        effectiveDesc = desc;
        expandedMips = false;
        if (!desc.GenerateMips || desc.SampleCount > 1 ||
            PreviewTextureFormatInfo.IsBlockCompressed(desc.Format) ||
            PreviewTextureFormatInfo.IsDepthFormat(desc.Format))
            return info;

        bool isRenderTarget = (desc.Usage & PreviewTextureUsage.RenderTarget) != 0;
        if (!isRenderTarget && (desc.Usage & PreviewTextureUsage.UnorderedAccess) != 0)
            return info;

        bool volume = desc.Dimension == ShaderPreviewTextureDimension.Texture3D;
        bool hasMultipleTexels = desc.Width > 1 || desc.Height > 1 || (volume && desc.Depth > 1);
        if (!hasMultipleTexels) return info;

        if (!SupportsMipRenderTargetFormat(target, volume))
        {
            if (isRenderTarget)
                throw new NotSupportedException($"Direct3D 12 cannot filter render target mipmaps for {desc.Format}.");
            return info;
        }

        int effectiveMips = desc.MipLevels <= 1
            ? (volume
                ? PreviewTextureFormatInfo.ComputeFullMipCount(Math.Max(desc.Width, desc.Depth), desc.Height)
                : PreviewTextureFormatInfo.ComputeFullMipCount(desc.Width, desc.Height))
            : desc.MipLevels;
        expandedMips = effectiveMips != desc.MipLevels;
        effectiveDesc = expandedMips ? desc with { MipLevels = effectiveMips } : desc;
        info.Mips = checked((ushort)effectiveMips);
        info.Flags |= 1; // D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET for GPU mip generation
        return info;
    }

    public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default,
        ReadOnlySpan<PreviewTextureSubresource> subresources = default)
    {
        if (desc.SampleCount > 1 && !initialData.IsEmpty)
            throw new ArgumentException("Multisampled textures cannot be initialized with an upload.");
        ResourceDesc info = DescribeNormalizedTexture(desc, out var effectiveDesc, out int target, out int srv, out bool expandedMips);
        var r = new Resource { Texture = effectiveDesc, Desc = info, Format = srv, TargetFormat = target, Mutable = effectiveDesc.Mutable,
            Size = PreviewMemoryMetrics.EstimateTextureBytes(effectiveDesc) };
        _beforeOperation?.Invoke(Operation.CreateTexture);
        long aliasingBefore = AliasingBarriersIssued;
        r.Ptr = Allocate(r);
        bool aliasingQueuedOnDirect = AliasingBarriersIssued != aliasingBefore;
        try
        {
            if (!initialData.IsEmpty)
            {
                int slices = info.Dimension == 4 ? 1 : effectiveDesc.ArraySize;
                bool canAutoGenerate = effectiveDesc.GenerateMips && r.Desc.Mips > 1 && (r.Desc.Flags & 1) != 0;
                bool mip0OnlyUpload = expandedMips;
                if (!mip0OnlyUpload && canAutoGenerate)
                {
                    if (!subresources.IsEmpty)
                        mip0OnlyUpload = subresources.Length == slices;
                    else
                    {
                        long mip0SliceBytes = (long)PreviewTextureFormatInfo.ComputeCompressedSliceBytes(
                            effectiveDesc.Format, effectiveDesc.Width, effectiveDesc.Height) *
                            (info.Dimension == 4 ? effectiveDesc.Depth : 1);
                        mip0OnlyUpload = initialData.Length == checked(slices * mip0SliceBytes);
                    }
                }
                bool willGenerateMips = mip0OnlyUpload && canAutoGenerate;
                bool useCopyQueue = CanRouteInitialTextureToCopyQueue(r, willGenerateMips, aliasingQueuedOnDirect);
                int uploadMips = mip0OnlyUpload ? 1 : effectiveDesc.MipLevels;
                int count = checked(slices * uploadMips);
                if (subresources.Length > count) throw new ArgumentException("Too many texture subresources.");
                int offset = 0;
                int supplied = subresources.IsEmpty ? count : subresources.Length;
                for (int i = 0; i < supplied; ++i)
                {
                    int slice = i / uploadMips;
                    int mip = i % uploadMips;
                    int subresourceIndex = Subresource(r, slice, mip);
                    if (subresources.IsEmpty)
                    {
                        offset += useCopyQueue
                            ? UploadTextureSubresourceOnCopyQueue(r, subresourceIndex, initialData[offset..], 0, 0)
                            : UploadTexture(r, subresourceIndex, initialData[offset..], 0, 0);
                    }
                    else
                    {
                        var data = subresources[i];
                        var srcSlice = initialData.Slice(data.Offset, data.Length);
                        if (useCopyQueue)
                            UploadTextureSubresourceOnCopyQueue(r, subresourceIndex, srcSlice, data.RowPitch, data.SlicePitch);
                        else
                            UploadTexture(r, subresourceIndex, srcSlice, data.RowPitch, data.SlicePitch);
                    }
                }
                if (willGenerateMips)
                    GenerateMipsCore(r);
            }
            return new(Register(r));
        }
        catch { Destroy(r); throw; }
    }

    private static int Subresource(Resource resource, int slice, int mip)
    {
        if ((uint)slice >= (resource.Desc.Dimension == 4 ? 1u : resource.Desc.DepthOrArray) ||
            (uint)mip >= resource.Desc.Mips) throw new ArgumentOutOfRangeException(nameof(slice));
        return slice * resource.Desc.Mips + mip;
    }

    public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0)
    {
        var r = Get(texture.Id);
        UploadTexture(r, Subresource(r, arraySlice, mipLevel), pixels, rowPitch, 0);
        if (mipLevel == 0 && r.Texture.GenerateMips && r.Desc.Mips > 1 && (r.Desc.Flags & 1) != 0)
            GenerateMipsCore(r, singleSlice: r.Desc.Dimension == 4 ? -1 : arraySlice);
    }

    public void GenerateTextureMips(GpuTextureHandle texture)
    {
        var r = Get(texture.Id);
        if (!r.Texture.GenerateMips || r.Desc.Samples > 1 ||
            PreviewTextureFormatInfo.IsBlockCompressed(r.Texture.Format) ||
            PreviewTextureFormatInfo.IsDepthFormat(r.Texture.Format) ||
            (r.Desc.Flags & 1) == 0)
            throw new InvalidOperationException("The Direct3D 12 texture cannot generate mipmaps.");
        if (r.Desc.Mips <= 1)
        {
            if (r.Texture.Width == 1 && r.Texture.Height == 1 && (r.Desc.Dimension != 4 || r.Texture.Depth == 1))
                return;
            throw new InvalidOperationException("The Direct3D 12 render target has no mip chain.");
        }
        GenerateMipsCore(r);
    }

    private static StaticSamplerDesc LinearClampPixelStaticSampler() => new()
    {
        Filter = 0x14,
        U = 3,
        V = 3,
        W = 3,
        Bias = 0f,
        Anisotropy = 1,
        Comparison = 1,
        BorderColor = 0,
        MinLod = 0f,
        MaxLod = float.MaxValue,
        Register = 0,
        Space = 0,
        Visibility = 5
    };

    private GraphicsProgram EnsureMipProgram(ref GpuGraphicsPipelineHandle slot, string psSource)
    {
        if (!slot.IsValid)
        {
            var desc = new PreviewGraphicsPipelineDesc(
                new(SceneRendererBuiltinShaders.FullscreenVs, [], []),
                new(D3D11SourceCompiler.Compile(psSource, "ps_5_0"), [], []),
                new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Off },
                [], 0);
            StaticSamplerDesc staticSampler = LinearClampPixelStaticSampler();
            slot = CreateNativeGraphics(desc, MemoryMarshal.CreateReadOnlySpan(ref staticSampler, 1));
        }
        return _graphicsPrograms[slot.Id];
    }

    private void GenerateMipsCore(Resource r, int singleSlice = -1)
    {
        bool volume = r.Desc.Dimension == 4;
        bool array = !volume && r.Texture.ArraySize > 1;
        GraphicsProgram program = volume
            ? EnsureMipProgram(ref _mip3dPipeline, MipDownsample3dPs)
            : array
                ? EnsureMipProgram(ref _mip2dArrayPipeline, MipDownsample2dArrayPs)
                : EnsureMipProgram(ref _mip2dPipeline, MipDownsample2dPs);

        var attachments = new AttachmentKey((ulong)checked((byte)r.TargetFormat), 1, 0, 1, 3);
        var pso = ResolveGraphicsPso(program, attachments);
        var layout = program.Layout;
        var frame = Current;
        var pages = frame.Pages ??= new();
        nint list = frame.ActiveCommands;

        int srvRootIndex = -1;
        int cbvTableRootIndex = -1;
        for (int t = 0; t < layout.Tables.Length; t++)
        {
            if (layout.Tables[t].Kind == TableKind.Srv) srvRootIndex = layout.Tables[t].RootIndex;
            else if (layout.Tables[t].Kind == TableKind.Cbv) cbvTableRootIndex = layout.Tables[t].RootIndex;
        }
        int cbvRootIndex = layout.RootCbvs.Length > 0 ? layout.RootCbvs[0].RootIndex : -1;
        int descriptorsPerDraw = volume && cbvTableRootIndex >= 0 ? 2 : 1;
        ReserveTransientViews(frame, pages, descriptorsPerDraw);

        EnsureDescriptorHeapsBound(list, pages, needViews: true, needSamplers: false);
        if (pages.GraphicsRoot != layout.Signature)
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, void>)V(list)[30])(list, layout.Signature);
            pages.GraphicsRoot = layout.Signature;
            pages.GraphicsRootDirectIndexed = false;
            RootChanges++;
        }
        if (pages.Pipeline != pso.Pointer)
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, void>)V(list)[25])(list, pso.Pointer);
            pages.Pipeline = pso.Pointer;
            PsoCalls++;
        }
        else PsoReuses++;
        pages.BoundGraphicsRootMask = 0;
        pages.HasBoundGraphicsPush = false;
        if (_boundTopology != 4)
        {
            ((delegate* unmanaged[Stdcall]<nint, int, void>)V(list)[20])(list, 4);
            _boundTopology = 4;
            PassStateCalls++;
        }

        int firstSlice = singleSlice >= 0 ? singleSlice : 0;
        int sliceCount = volume ? 1 : (singleSlice >= 0 ? 1 : r.Texture.ArraySize);
        if (!volume && _mipRtvScratch.Length < sliceCount)
            _mipRtvScratch = new nuint[sliceCount];

        float* viewport = stackalloc float[] { 0, 0, 0, 0, 0, 1 };
        int* rect = stackalloc int[] { 0, 0, 0, 0 };

        _boundTargetCount = -1;
        _boundDepth = 0;
        _boundViewport = default;
        _passStateGeneration++;

        try
        {
            for (int mip = 1; mip < r.Desc.Mips; mip++)
            {
                int dstW = Math.Max(1, r.Texture.Width >> mip);
                int dstH = Math.Max(1, r.Texture.Height >> mip);
                viewport[2] = dstW;
                viewport[3] = dstH;
                rect[2] = dstW;
                rect[3] = dstH;
                ((delegate* unmanaged[Stdcall]<nint, int, float*, void>)V(list)[21])(list, 1, viewport);
                ((delegate* unmanaged[Stdcall]<nint, int, int*, void>)V(list)[22])(list, 1, rect);
                PassStateCalls += 2;

                if (volume)
                {
                    int dstD = Math.Max(1, r.Texture.Depth >> mip);
                    Transition(r, 0x80, Subresource(r, 0, mip - 1));
                    Transition(r, 4, Subresource(r, 0, mip));
                    FlushBarriers(commitPromotions: false);

                    for (int z = 0; z < dstD; z++)
                    {
                        nuint rtv = Target(r, z, mip);
                        ReserveTransientViews(frame, pages, descriptorsPerDraw);
                        EnsureDescriptorHeapsBound(list, pages, needViews: true, needSamplers: false);
                        var cbUpload = Upload(256, 256);
                        float* cbData = (float*)cbUpload.Map;
                        cbData[0] = (z + 0.5f) / dstD;
                        cbData[1] = 0;
                        cbData[2] = 0;
                        cbData[3] = 0;

                        int baseSlot = FrameTransientBase(frame) + pages.TransientUsed;
                        ulong offset = (ulong)baseSlot * _viewIncrement;
                        ulong srvGpu = _globalViewHeap.Gpu + offset;
                        nuint srvCpu = _globalViewHeap.Cpu + (nuint)offset;

                        var srvDesc = new ReadView
                        {
                            Format = r.Format,
                            Dimension = 8,
                            Components = 5768,
                            Mip = mip - 1,
                            Levels = 1
                        };
                        ((delegate* unmanaged[Stdcall]<nint, nint, ReadView*, nuint, void>)V(_device)[18])
                            (_device, r.Ptr, &srvDesc, srvCpu);

                        ((delegate* unmanaged[Stdcall]<nint, int, nuint*, int, nuint*, void>)V(list)[46])(list, 1, &rtv, 0, null);
                        ((delegate* unmanaged[Stdcall]<nint, int, ulong, void>)V(list)[32])(list, srvRootIndex, srvGpu);
                        TablesBound++;

                        if (cbvRootIndex >= 0)
                        {
                            pages.TransientUsed += 1;
                            DescriptorWrites += 1;
                            DescriptorsCreated += 1;
                            ((delegate* unmanaged[Stdcall]<nint, int, ulong, void>)V(list)[38])(list, cbvRootIndex, cbUpload.Address);
                            RootCbvCalls++;
                        }
                        else
                        {
                            nuint cbvCpu = srvCpu + _viewIncrement;
                            ulong cbvGpu = srvGpu + _viewIncrement;
                            var cbvDesc = new ConstantView { Address = cbUpload.Address, Size = 256 };
                            ((delegate* unmanaged[Stdcall]<nint, ConstantView*, nuint, void>)V(_device)[17])
                                (_device, &cbvDesc, cbvCpu);
                            pages.TransientUsed += 2;
                            DescriptorWrites += 2;
                            DescriptorsCreated += 2;
                            ((delegate* unmanaged[Stdcall]<nint, int, ulong, void>)V(list)[32])(list, cbvTableRootIndex, cbvGpu);
                            TablesBound++;
                        }
                        ((delegate* unmanaged[Stdcall]<nint, int, int, int, int, void>)V(list)[12])(list, 3, 1, 0, 0);
                    }
                }
                else
                {
                    for (int s = 0; s < sliceCount; s++)
                    {
                        int slice = firstSlice + s;
                        Transition(r, 0x80, Subresource(r, slice, mip - 1));
                        _mipRtvScratch[s] = Target(r, slice, mip);
                    }
                    FlushBarriers(commitPromotions: false);

                    for (int s = 0; s < sliceCount; s++)
                    {
                        int slice = firstSlice + s;
                        ReserveTransientViews(frame, pages, 1);
                        EnsureDescriptorHeapsBound(list, pages, needViews: true, needSamplers: false);
                        int baseSlot = FrameTransientBase(frame) + pages.TransientUsed;
                        ulong offset = (ulong)baseSlot * _viewIncrement;
                        ulong tableGpu = _globalViewHeap.Gpu + offset;
                        nuint srvCpu = _globalViewHeap.Cpu + (nuint)offset;

                        var srvDesc = new ReadView
                        {
                            Format = r.Format,
                            Dimension = array ? 5 : 4,
                            Components = 5768,
                            Mip = mip - 1,
                            Levels = 1,
                            Elements = array ? (uint)slice : 0u,
                            SliceCount = array ? 1 : 0
                        };
                        ((delegate* unmanaged[Stdcall]<nint, nint, ReadView*, nuint, void>)V(_device)[18])
                            (_device, r.Ptr, &srvDesc, srvCpu);
                        pages.TransientUsed++;
                        DescriptorWrites++;
                        DescriptorsCreated++;

                        nuint rtv = _mipRtvScratch[s];
                        ((delegate* unmanaged[Stdcall]<nint, int, nuint*, int, nuint*, void>)V(list)[46])(list, 1, &rtv, 0, null);
                        ((delegate* unmanaged[Stdcall]<nint, int, ulong, void>)V(list)[32])(list, srvRootIndex, tableGpu);
                        TablesBound++;
                        ((delegate* unmanaged[Stdcall]<nint, int, int, int, int, void>)V(list)[12])(list, 3, 1, 0, 0);
                    }
                }
            }

            int finalMip = r.Desc.Mips - 1;
            if (volume)
            {
                Transition(r, 0x80, Subresource(r, 0, finalMip));
            }
            else
            {
                for (int s = 0; s < sliceCount; s++)
                    Transition(r, 0x80, Subresource(r, firstSlice + s, finalMip));
            }
        }
        finally
        {
            pages.BoundGraphicsRootMask = 0;
            pages.HasBoundGraphicsPush = false;
            _boundTargetCount = -1;
            _boundDepth = 0;
            _boundViewport = default;
            _passStateGeneration++;
        }
    }

    private Footprint Layout(Resource r, int index, out int rows, out int rowBytes, out long length)
    {
        ResourceDesc desc = r.Desc;
        Footprint layout;
        int height;
        long bytes, size;
        ((delegate* unmanaged[Stdcall]<nint, ResourceDesc*, int, int, ulong, Footprint*, int*, long*, long*, void>)V(_device)[38])
            (_device, &desc, index, 1, 0, &layout, &height, &bytes, &size);
        if (size <= 0 || height <= 0 || bytes <= 0 || bytes > layout.Pitch)
            throw new InvalidOperationException("Invalid D3D12 copy footprint.");
        rowBytes = checked((int)bytes);
        rows = height;
        length = size;
        return layout;
    }

    private int UploadTexture(Resource r, int index, ReadOnlySpan<byte> source, int rowPitch, int slicePitch)
    {
        if (r.Desc.Samples != 1) throw new ArgumentException("D3D12 cannot upload a linear buffer into a multisampled texture.");
        var layout = Layout(r, index, out int rows, out int bytes, out long size);
        int pitch = rowPitch == 0 ? bytes : rowPitch;
        int slice = slicePitch == 0 ? checked(rows * pitch) : slicePitch;
        int required = checked((rows - 1) * pitch + bytes);
        if (pitch < bytes || slice < required || source.Length < checked((layout.Depth - 1) * slice + required))
            throw new ArgumentException($"Invalid source for D3D12 subresource {index}, expected {rows} rows of {bytes} bytes.");
        var upload = Upload(size, 512);
        layout.Offset = upload.Offset;
        for (int z = 0; z < layout.Depth; ++z)
            for (int y = 0; y < rows; ++y)
                source.Slice(z * slice + y * pitch, bytes).CopyTo(
                    new Span<byte>((byte*)upload.Map + ((long)z * rows + y) * layout.Pitch, bytes));
        Transition(r, CopyDestination, index);
        CopyTexture(new() { Ptr = r.Ptr, Subresource = index }, new() { Ptr = upload.Ptr, Type = 1, Layout = layout });
        int copied = checked(layout.Depth * rows * bytes);
        ActiveProfiler?.RecordUpload(copied);
        return copied;
    }

    internal long ReadbackDirectCopies { get; private set; }
    internal long ReadbackRowCopies { get; private set; }

    private void CopyTexture(CopyLocation dst, CopyLocation src)
    {
        FlushBarriers(commitPromotions: false);
        nint list = List;
        ((delegate* unmanaged[Stdcall]<nint, CopyLocation*, uint, uint, uint, CopyLocation*, void*, void>)V(list)[16])
            (list, &dst, 0, 0, 0, &src, null);
    }

    private static int CopyFormatFamily(int dxgiFormat) => dxgiFormat switch
    {
        28 or 29 => 27, // R8G8B8A8_UNORM / SRGB
        87 or 91 => 90, // B8G8R8A8_UNORM / SRGB
        71 or 72 => 70, // BC1_UNORM / SRGB
        74 or 75 => 73, // BC2_UNORM / SRGB
        77 or 78 => 76, // BC3_UNORM / SRGB
        98 or 99 => 97, // BC7_UNORM / SRGB
        _ => dxgiFormat
    };

    public void CopyColor(GpuTextureHandle source, GpuTextureHandle destination, bool resolveMultisample)
    {
        var src = Get(source.Id);
        var dst = Get(destination.Id);
        bool compatibleFormat = resolveMultisample
            ? src.Desc.Format == dst.Desc.Format
            : CopyFormatFamily(src.Desc.Format) == CopyFormatFamily(dst.Desc.Format);
        if (src == dst || src.Desc.Dimension != dst.Desc.Dimension || src.Desc.Width != dst.Desc.Width || src.Desc.Height != dst.Desc.Height ||
            src.Desc.DepthOrArray != dst.Desc.DepthOrArray || !compatibleFormat)
            throw new ArgumentException("D3D12 copy requires distinct compatible textures.");
        if (resolveMultisample)
        {
            if (src.Desc.Samples <= 1 || dst.Desc.Samples != 1) throw new ArgumentException("Invalid resolve samples.");
            Transition(src, 0x2000);
            Transition(dst, 0x1000);
            FlushBarriers(commitPromotions: false);
            nint list = List;
            for (int i = 0; i < src.Desc.DepthOrArray; ++i)
                ((delegate* unmanaged[Stdcall]<nint, nint, int, nint, int, int, void>)V(list)[19])
                    (list, dst.Ptr, i * dst.Desc.Mips, src.Ptr, i, dst.TargetFormat);
        }
        else
        {
            if (src.Desc.Samples != dst.Desc.Samples) throw new ArgumentException("Different sample counts.");
            if (src.Desc.Mips != dst.Desc.Mips)
            {
                for (int i = 0; i < src.Texture.ArraySize; ++i) CopySubresource(source, 0, i, destination, 0, i);
                return;
            }
            Transition(src, CopySource);
            Transition(dst, CopyDestination);
            FlushBarriers(commitPromotions: false);
            nint list = List;
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)V(list)[17])(list, dst.Ptr, src.Ptr);
        }
    }

    public void CopySubresource(GpuTextureHandle source, int sourceMip, int sourceSlice,
        GpuTextureHandle destination, int destinationMip, int destinationSlice)
    {
        var src = Get(source.Id);
        var dst = Get(destination.Id);
        int from = Subresource(src, sourceSlice, sourceMip);
        int to = Subresource(dst, destinationSlice, destinationMip);
        if (src == dst && from == to || CopyFormatFamily(src.Desc.Format) != CopyFormatFamily(dst.Desc.Format) ||
            src.Desc.Samples != dst.Desc.Samples || src.Desc.Dimension != dst.Desc.Dimension ||
            Math.Max(1, src.Texture.Depth >> sourceMip) != Math.Max(1, dst.Texture.Depth >> destinationMip) ||
            Math.Max(1, src.Texture.Width >> sourceMip) != Math.Max(1, dst.Texture.Width >> destinationMip) ||
            Math.Max(1, src.Texture.Height >> sourceMip) != Math.Max(1, dst.Texture.Height >> destinationMip))
            throw new ArgumentException("Incompatible D3D12 subresource copy.");
        Transition(src, CopySource, from);
        Transition(dst, CopyDestination, to);
        bool twoPlanes = src.Desc.Format is 19 or 44;
        int srcPlane2 = from + src.Desc.Mips * src.Desc.DepthOrArray;
        int dstPlane2 = to + dst.Desc.Mips * dst.Desc.DepthOrArray;
        if (twoPlanes)
        {
            Transition(src, CopySource, srcPlane2);
            Transition(dst, CopyDestination, dstPlane2);
        }
        CopyTexture(new() { Ptr = dst.Ptr, Subresource = to }, new() { Ptr = src.Ptr, Subresource = from });
        if (twoPlanes)
            CopyTexture(new() { Ptr = dst.Ptr, Subresource = dstPlane2 }, new() { Ptr = src.Ptr, Subresource = srcPlane2 });
    }

    private nint Readback(long size)
    {
        _beforeOperation?.Invoke(Operation.Readback);
        Frame frame = Current;
        if (frame.Readback == 0 || frame.ReadbackSize < size)
        {
            nint ptr = Committed(BufferDesc(size), 3, CopyDestination);
            nint map;
            try { map = Map(ptr, size); }
            catch { Release(ptr); throw; }
            if (frame.Readback != 0)
            {
                UnmapRead(frame.Readback);
                Retire(frame.Readback);
            }
            _stagingBytes += size - frame.ReadbackSize;
            frame.ReadbackSize = size;
            frame.Readback = ptr;
            frame.ReadbackMap = map;
        }
        return frame.Readback;
    }

    public void ReleaseReadback()
    {
        foreach (var frame in _frames)
        {
            if (frame == null || frame.Readback == 0) continue;
            UnmapRead(frame.Readback);
            Retire(frame.Readback);
            _stagingBytes -= frame.ReadbackSize;
            frame.Readback = 0;
            frame.ReadbackSize = 0;
            frame.ReadbackMap = 0;
        }
    }

    public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format)
    {
        byte[] result = GC.AllocateUninitializedArray<byte>(PreviewTextureFormatInfo.ComputeCompressedSliceBytes(format, width, height));
        ReadPixelsInto(source, width, height, format, result);
        return result;
    }

    public void ReadPixelsInto(GpuTextureHandle source, int width, int height, PreviewTextureFormat format, Span<byte> destination)
    {
        var r = Get(source.Id);
        bool packed = r.Texture.Format == PreviewTextureFormat.Depth24Stencil8 && format == PreviewTextureFormat.Depth32Float;
        bool bgra = r.TargetFormat is 87 or 91 && format == PreviewTextureFormat.Rgba8Unorm;
        if (r.Texture.Width != width || r.Texture.Height != height || r.Texture.SampleCount != 1 ||
            (!packed && !bgra && r.Texture.Format != format)) throw new ArgumentException("Readback size, samples or format mismatch.");
        var layout = Layout(r, 0, out int rows, out int bytes, out long size);
        int stride = PreviewTextureFormatInfo.ComputeCompressedSliceBytes(format, width, 1);
        int payload = PreviewTextureFormatInfo.ComputeCompressedSliceBytes(format, width, height);
        if (stride > bytes || payload != checked(rows * stride) || destination.Length < payload)
            throw new ArgumentException("Readback storage does not match the texture.");
        var profiler = ActiveProfiler is { IsFinalCopy: true } p ? p : null;
        profiler?.BeginTransfer(payload);
        var readFrame = Current;
        nint buffer = Readback(size);
        nint map = readFrame.ReadbackMap;
        int copySubresource = r.Desc.Mips == 1 && r.Desc.DepthOrArray == 1 && r.Desc.Format is not (19 or 44) ? -1 : 0;
        Transition(r, CopySource, copySubresource);
        CopyTexture(new() { Ptr = buffer, Type = 1, Layout = layout }, new() { Ptr = r.Ptr });
        profiler?.EndTransfer();
        Wait(Submit(), D3D12CpuWaitReason.SynchronousReadback);
        long start = Stopwatch.GetTimestamp();
        bool twoPlaneDepth = r.Desc.Format == 19 && bytes == 8 * width;
        if (!packed && !bgra && !twoPlaneDepth && layout.Pitch == stride)
        {
            fixed (byte* dstPtr = destination)
                Buffer.MemoryCopy((void*)map, dstPtr, destination.Length, payload);
            ReadbackDirectCopies++;
        }
        else
        {
            for (int y = 0; y < rows; y++)
            {
                byte* row = (byte*)map + (long)y * layout.Pitch;
                var dst = destination.Slice(y * stride, stride);
                if (packed)
                {
                    var values = MemoryMarshal.Cast<byte, float>(dst);
                    for (int x = 0; x < width; ++x) values[x] = (((uint*)row)[x] & 0xffffff) / 16777215f;
                }
                else if (twoPlaneDepth)
                {
                    var values = MemoryMarshal.Cast<byte, float>(dst);
                    for (int x = 0; x < width; ++x) values[x] = ((float*)row)[2 * x];
                }
                else
                {
                    new ReadOnlySpan<byte>(row, stride).CopyTo(dst);
                    if (bgra) for (int x = 0; x < stride; x += 4) (dst[x], dst[x + 2]) = (dst[x + 2], dst[x]);
                }
            }
            ReadbackRowCopies++;
        }
        if (profiler != null) profiler.CpuCopyMilliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }
}
