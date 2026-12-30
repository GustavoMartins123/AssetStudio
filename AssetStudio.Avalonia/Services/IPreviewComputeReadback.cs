using System;

namespace AssetStudio.Avalonia.Services;

// Only devices with a synchronized, complete transfer implement this contract.
internal interface IPreviewComputeReadback
{
    void ValidateComputeRange(uint groups, uint threads, int byteSize);
    void WriteComputeBuffer(GpuComputeBufferHandle handle, ReadOnlySpan<byte> data);
    byte[] ReadComputeBuffer(GpuComputeBufferHandle handle);
}
