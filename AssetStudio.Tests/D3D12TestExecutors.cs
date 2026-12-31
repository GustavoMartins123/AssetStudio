using System;
using System.Buffers.Binary;
using AssetStudio.Avalonia.Services;
using Xunit;
using Device = AssetStudio.Avalonia.Services.D3D12PreviewDevice;

namespace AssetStudio.Tests;

public static class D3D12TestExecutors
{
    private static ReadOnlySpan<bool> Modes =>
        GraphicsTestProfile.Software ? [true] : [false, true];

    public static TheoryData<bool> Executors
    {
        get
        {
            var cases = new TheoryData<bool>();
            foreach (bool software in Modes)
                cases.Add(software);
            return cases;
        }
    }

    public static TheoryData<bool, int> FrameContexts
    {
        get
        {
            var cases = new TheoryData<bool, int>();
            foreach (bool software in Modes)
            {
                cases.Add(software, 2);
                cases.Add(software, 3);
            }
            return cases;
        }
    }

    internal static void VerifyWarpReadback(Device device, GpuTextureHandle texture, ViewportTransferId id, uint expected)
    {
        Assert.Equal(ShaderPreviewBackendKind.Direct3D12, device.BackendKind);
        Assert.True(device.IsSoftware);
        Assert.NotEqual(0, device.AdapterLuid);
        long copies = device.QueuedCopies;
        long bytes = device.PresentedBytes;
        var rejection = Assert.Throws<NotSupportedException>(() => device.ComposeViewport(texture, id));
        Assert.Equal("Composition requires a hardware adapter.", rejection.Message);
        Assert.Equal(copies, device.QueuedCopies);
        Assert.Equal(bytes, device.PresentedBytes);

        device.QueueViewport(texture, id);
        Assert.Equal(copies + 1, device.QueuedCopies);
        // The direct read waits for its own fence, after the queued viewport copy.
        byte[] direct = device.ReadPixels(texture, id.Width, id.Height, PreviewTextureFormat.Rgba8Unorm);
        byte[] viewport = new byte[checked(id.Width * id.Height * 4)];
        Assert.True(device.CollectViewport(id, viewport, discard: false));
        Assert.Equal(bytes + viewport.Length, device.PresentedBytes);
        Assert.Equal(direct, viewport);
        for (int offset = 0; offset < viewport.Length; offset += 4)
            Assert.Equal(expected, BinaryPrimitives.ReadUInt32LittleEndian(viewport.AsSpan(offset)));
        device.ValidateMessages();
    }
}
