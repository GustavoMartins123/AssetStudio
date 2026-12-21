using System;
using System.Collections.Generic;

namespace AssetStudio.Avalonia.Services.Dxbc;

internal sealed class DxbcComputeTextureData
{
    public DxbcComputeTextureData(
        int width,
        int height,
        int arraySize,
        DxbcImageFormat format,
        byte[] pixels,
        int mipCount = 1)
    {
        Width = width;
        Height = height;
        ArraySize = arraySize;
        Format = format;
        Pixels = pixels ?? throw new ArgumentNullException(nameof(pixels));
        MipCount = mipCount;
    }

    public int Width { get; }
    public int Height { get; }
    public int ArraySize { get; }
    public int MipCount { get; }
    public DxbcImageFormat Format { get; }
    public byte[] Pixels { get; }
}

internal sealed class DxbcComputeBufferData
{
    public DxbcComputeBufferData(int count, int stride, byte[] data)
    {
        Count = count;
        Stride = stride;
        Data = data ?? throw new ArgumentNullException(nameof(data));
    }

    public int Count { get; }
    public int Stride { get; }
    public byte[] Data { get; }
}

internal readonly record struct DxbcComputeSamplerState(int FilterMode, int WrapMode);

internal sealed class DxbcComputeResourceBindings
{
    public IReadOnlyDictionary<int, byte[]> ConstantBuffers { get; init; } = new Dictionary<int, byte[]>();
    public IReadOnlyDictionary<int, DxbcComputeTextureData> InputTextures { get; init; } = new Dictionary<int, DxbcComputeTextureData>();
    public IReadOnlyDictionary<int, DxbcComputeSamplerState> Samplers { get; init; } = new Dictionary<int, DxbcComputeSamplerState>();
    public IReadOnlyDictionary<int, DxbcComputeBufferData> InputBuffers { get; init; } = new Dictionary<int, DxbcComputeBufferData>();
    public IReadOnlyDictionary<int, DxbcComputeTextureData> OutputTextures { get; init; } = new Dictionary<int, DxbcComputeTextureData>();
    public IReadOnlyDictionary<int, DxbcComputeBufferData> OutputBuffers { get; init; } = new Dictionary<int, DxbcComputeBufferData>();
}
