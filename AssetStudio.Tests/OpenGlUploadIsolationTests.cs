using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.OpenGl;
using Xunit;

namespace AssetStudio.Tests;

public sealed class OpenGlUploadIsolationTests
{
    private const int Width = 5;
    private const int Height = 3;
    private const int RowBytes = Width * 4;
    private static readonly PreviewTextureDesc Color = new(Width, Height, PreviewTextureFormat.Rgba8Unorm,
        PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource | PreviewTextureUsage.CopyDestination);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_gl")]
    private static extern ref GlDispatchTable Dispatch(OpenGlPreviewDevice device);

    // The caller uses a PBO, subrectangles, padded rows and a non-native byte order.
    // Keep that state in place for all assertions, including the recovery upload.
    private static unsafe void WithUnpackState(Action<OpenGlPreviewDevice, Action> test)
    {
        using var device = new OpenGlPreviewDevice();
        using var scope = device.EnterContextScope();
        var api = Dispatch(device);
        uint buffer = api.GenBuffer();
        try
        {
            api.BindBuffer(GlDispatchTable.GL_PIXEL_UNPACK_BUFFER, buffer);
            api.BufferData(GlDispatchTable.GL_PIXEL_UNPACK_BUFFER, 256, null, GlDispatchTable.GL_STATIC_DRAW);
            api.PixelStorei(GlDispatchTable.GL_UNPACK_ALIGNMENT, 8);
            api.PixelStorei(GlDispatchTable.GL_UNPACK_ROW_LENGTH, 13);
            api.PixelStorei(GlDispatchTable.GL_UNPACK_IMAGE_HEIGHT, 9);
            api.PixelStorei(GlDispatchTable.GL_UNPACK_SKIP_ROWS, 2);
            api.PixelStorei(GlDispatchTable.GL_UNPACK_SKIP_PIXELS, 3);
            api.PixelStorei(GlDispatchTable.GL_UNPACK_SKIP_IMAGES, 1);
            api.PixelStorei(GlDispatchTable.GL_UNPACK_SWAP_BYTES, 1);
            void VerifyState()
            {
                Assert.Equal(buffer, unchecked((uint)api.GetInteger(GlDispatchTable.GL_PIXEL_UNPACK_BUFFER_BINDING)));
                Assert.Equal(8, api.GetInteger(GlDispatchTable.GL_UNPACK_ALIGNMENT));
                Assert.Equal(13, api.GetInteger(GlDispatchTable.GL_UNPACK_ROW_LENGTH));
                Assert.Equal(9, api.GetInteger(GlDispatchTable.GL_UNPACK_IMAGE_HEIGHT));
                Assert.Equal(2, api.GetInteger(GlDispatchTable.GL_UNPACK_SKIP_ROWS));
                Assert.Equal(3, api.GetInteger(GlDispatchTable.GL_UNPACK_SKIP_PIXELS));
                Assert.Equal(1, api.GetInteger(GlDispatchTable.GL_UNPACK_SKIP_IMAGES));
                Assert.Equal(1, api.GetInteger(GlDispatchTable.GL_UNPACK_SWAP_BYTES));
                Assert.Equal(GlDispatchTable.GL_NO_ERROR, api.GetError());
            }
            VerifyState();
            test(device, VerifyState);
            VerifyState();
        }
        finally
        {
            api.BindBuffer(GlDispatchTable.GL_PIXEL_UNPACK_BUFFER, 0);
            api.DeleteBuffer(buffer);
        }
    }

    [Theory]
    [InlineData(20)]
    [InlineData(23)]
    [InlineData(24)]
    [Trait("Category", "Graphics")]
    public void ClientRowsIgnoreThePreviousPboAndPreserveItsState(int pitch)
    {
        WithUnpackState((device, verifyState) =>
        {
            byte[] expected = new byte[RowBytes * Height];
            for (int i = 0; i < expected.Length; i++) expected[i] = (byte)(i * 3 + 1);
            Assert.Throws<InvalidDataException>(() => device.CreateTexture(Color, new byte[1]));
            verifyState();
            var texture = device.CreateTexture(Color, expected);
            verifyState();
            Assert.Equal(expected, device.ReadPixels(texture, Width, Height, Color.Format));
            byte[] padded = new byte[(Height - 1) * pitch + RowBytes];
            Array.Reverse(expected);
            for (int row = 0; row < Height; row++)
                expected.AsSpan(row * RowBytes, RowBytes).CopyTo(padded.AsSpan(row * pitch));
            device.UpdateTexture2D(texture, padded, pitch);
            verifyState();
            Assert.Equal(expected, device.ReadPixels(texture, Width, Height, Color.Format));
        });
    }

    [Fact]
    [Trait("Category", "Graphics")]
    public void VolumeSlicesUseNativeFloatOrderAndTheSuppliedHeight()
    {
        WithUnpackState((device, verifyState) =>
        {
            var plane = Color with { Format = PreviewTextureFormat.R32Float };
            var volume = plane with { Dimension = ShaderPreviewTextureDimension.Texture3D, Depth = 2 };
            float[] values = new float[Width * Height * volume.Depth];
            for (int i = 0; i < values.Length; i++) values[i] = (i + 1) / 32f;
            var source = device.CreateTexture(volume, MemoryMarshal.AsBytes(values.AsSpan()));
            verifyState();
            var target = device.CreateTexture(plane);
            for (int slice = 0; slice < volume.Depth; slice++)
            {
                device.CopySubresource(source, 0, slice, target, 0, 0);
                var expected = values.AsSpan(slice * Width * Height, Width * Height);
                Assert.Equal(MemoryMarshal.AsBytes(expected).ToArray(), device.ReadPixels(target, Width, Height, plane.Format));
            }
        });
    }
}
