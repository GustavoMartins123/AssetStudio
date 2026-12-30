using System;
using System.IO;

namespace AssetStudio.Avalonia.Services.OpenGl;

// OpenGL reads client memory synchronously. Keep the source span borrowed until the
// call returns and rent only the mip that needs repacking.
internal readonly ref struct OpenGlUpload
{
    private readonly byte[]? _packed;
    internal ReadOnlySpan<byte> Data { get; }
    internal int UnpackRowLength { get; }
    internal int UsefulBytes { get; }

    internal static OpenGlUpload Subresource(ReadOnlySpan<byte> source,
        ReadOnlySpan<PreviewTextureSubresource> levels, int index, PreviewTextureDesc desc,
        int width, int height, int depth = 1)
    {
        if (source.IsEmpty) return default;
        if (levels.IsEmpty)
        {
            if (index != 0) return default;
            return new OpenGlUpload(source, desc, width, height, depth);
        }
        if ((uint)index >= (uint)levels.Length)
            throw new InvalidDataException($"Missing subresource descriptor at index {index}.");
        var level = levels[index];
        if ((uint)level.Offset > (uint)source.Length || (uint)level.Length > (uint)(source.Length - level.Offset))
            throw new InvalidDataException($"OpenGL texture subresource {index} lies outside the supplied data.");
        return new OpenGlUpload(source.Slice(level.Offset, level.Length), desc,
            width, height, depth, level.RowPitch, level.SlicePitch);
    }

    internal OpenGlUpload(ReadOnlySpan<byte> source, PreviewTextureDesc desc, int width, int height, int depth,
        int rowPitch = 0, int slicePitch = 0, bool allowRowLength = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(depth);
        int blockWidth = PreviewTextureFormatInfo.GetBlockWidth(desc.Format);
        int blockHeight = PreviewTextureFormatInfo.GetBlockHeight(desc.Format);
        int bytes = desc.Format == PreviewTextureFormat.Depth32Float && desc.IncludeStencil
            ? 8 : PreviewTextureFormatInfo.GetBytesPerBlock(desc.Format);
        int rows = 1 + (height - 1) / blockHeight;
        int rowBytes = checked((1 + (width - 1) / blockWidth) * bytes);
        if (rowPitch == 0) rowPitch = rowBytes;
        if (rowPitch < rowBytes)
            throw new InvalidDataException($"Texture row pitch {rowPitch} is smaller than {rowBytes} bytes.");
        int lastRowEnd = checked((rows - 1) * rowPitch + rowBytes);
        if (slicePitch == 0) slicePitch = depth == 1 ? lastRowEnd : checked(rows * rowPitch);
        if (slicePitch < lastRowEnd || checked((depth - 1) * slicePitch + lastRowEnd) > source.Length)
            throw new InvalidDataException($"Incomplete {width}x{height}x{depth} texture upload with row pitch {rowPitch} and slice pitch {slicePitch}.");

        int sliceBytes = checked(rowBytes * rows);
        UsefulBytes = checked(sliceBytes * depth);
        if ((rows == 1 || rowPitch == rowBytes) && (depth == 1 || slicePitch == sliceBytes))
        {
            Data = source[..UsefulBytes];
            return;
        }
        if (allowRowLength && depth == 1 && blockWidth == 1 && rowPitch % bytes == 0)
        {
            UnpackRowLength = rowPitch / bytes;
            Data = source[..lastRowEnd];
            return;
        }

        _packed = BigArrayPool<byte>.Shared.Rent(UsefulBytes);
        for (int z = 0; z < depth; z++)
        {
            for (int y = 0; y < rows; y++)
            {
                source.Slice(z * slicePitch + y * rowPitch, rowBytes)
                    .CopyTo(_packed.AsSpan(z * sliceBytes + y * rowBytes, rowBytes));
            }
        }
        Data = _packed.AsSpan(0, UsefulBytes);
    }

    public void Dispose()
    {
        if (_packed != null) BigArrayPool<byte>.Shared.Return(_packed);
    }
}
