using System;
using System.IO;
using static AssetStudio.Avalonia.Services.D3D11Native;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D11PreviewDevice : IPreviewComputeReadback
{
    void IPreviewComputeReadback.ValidateComputeRange(uint groups, uint threads, int byteSize)
    {
        // Direct3D 11 CS_DISPATCH_MAX_THREAD_GROUPS_PER_DIMENSION, CS_THREAD_GROUP_MAX_X and
        // REQ_BUFFER_RESOURCE_TEXEL_COUNT_2_TO_N for a 32-bit structured buffer.
        if (groups is 0 or > 65535 || threads is 0 or > 1024 || byteSize <= 0 || byteSize > (1 << 27) * sizeof(uint))
            throw new NotSupportedException($"D3D11 compute limits exceeded ({groups} × {threads}, {byteSize} bytes).");
    }

    void IPreviewComputeReadback.WriteComputeBuffer(GpuComputeBufferHandle handle, ReadOnlySpan<byte> data)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var resource = GetComputeBuffer(handle);
        if (data.Length != resource.ByteWidth)
            throw new ArgumentException("Compute upload size must match the complete buffer.", nameof(data));
        fixed (byte* source = data)
            UpdateResource(resource.Buffer, source, 0);
    }

    byte[] IPreviewComputeReadback.ReadComputeBuffer(GpuComputeBufferHandle handle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var source = GetComputeBuffer(handle);
        int size = checked((int)source.ByteWidth);
        var staging = CreateRawBuffer(new BufferDesc
        {
            ByteWidth = (uint)size,
            Usage = 3, // D3D11_USAGE_STAGING
            CpuAccess = 0x20000 // D3D11_CPU_ACCESS_READ
        });
        _lifetime.TrackCategory(GpuMemoryCategory.StagingBuffers, size);
        try
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)Slot(_context, 47))(_context, staging, source.Buffer);
            _hasUnflushedCommands = true;
            MappedResource mapped = default;
            int result = ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, MappedResource*, int>)Slot(_context, 14))(
                _context, staging, 0, MapRead, 0, &mapped);
            Check(result, "read the compute buffer");
            try
            {
                if (mapped.Data == null) throw new InvalidDataException("The mapped compute buffer is null.");
                return new ReadOnlySpan<byte>(mapped.Data, size).ToArray();
            }
            finally
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Slot(_context, 15))(_context, staging, 0);
            }
        }
        finally
        {
            _lifetime.UntrackCategory(GpuMemoryCategory.StagingBuffers, size);
            _lifetime.ReleaseTracked(staging);
        }
    }
}
