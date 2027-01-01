using System;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services;
using Xunit;
using Xunit.Abstractions;
using Device = AssetStudio.Avalonia.Services.D3D12PreviewDevice;
using Access = AssetStudio.Avalonia.Services.D3D12PreviewDevice.EnhancedAccess;
using Layout = AssetStudio.Avalonia.Services.D3D12PreviewDevice.EnhancedLayout;
using Sync = AssetStudio.Avalonia.Services.D3D12PreviewDevice.EnhancedSync;

namespace AssetStudio.Tests;

[Collection("ProjectCloseMemoryRelease")]
public sealed class D3D12EnhancedBarrierTests(ITestOutputHelper output)
{
    [Fact]
    public void ExplicitSelectionRequiresConfirmedDeviceSupport()
    {
        Assert.True(Device.SelectEnhancedBarriers(null, true));
        Assert.False(Device.SelectEnhancedBarriers(null, true, isSoftware: true));
        Assert.False(Device.SelectEnhancedBarriers(null, false));
        Assert.False(Device.SelectEnhancedBarriers(null, null));
        Assert.False(Device.SelectEnhancedBarriers("0", true));
        Assert.True(Device.SelectEnhancedBarriers("1", true));
        Assert.True(Device.SelectEnhancedBarriers("1", true, isSoftware: true));
        Assert.Throws<NotSupportedException>(() => Device.SelectEnhancedBarriers("1", false));
        Assert.Throws<NotSupportedException>(() => Device.SelectEnhancedBarriers("1", null));
        Assert.Throws<ArgumentException>(() => Device.SelectEnhancedBarriers("yes", true));
        Assert.Equal((16, 40, 64, 16), Device.EnhancedAbi());
    }

    [Fact]
    public void DirectAccessScopesDistinguishLayoutsAndPipelineStages()
    {
        Assert.Equal(Access.VertexBuffer, Device.EnhancedState(1, true, PreviewBufferKind.Vertex).Access);
        Assert.Equal(Access.ConstantBuffer, Device.EnhancedState(1, true, PreviewBufferKind.Constant).Access);
        Assert.Equal(Sync.IndexInput, Device.EnhancedState(2, true, PreviewBufferKind.Index16).Sync);
        Assert.Equal(new Device.EnhancedUsage(Sync.None, Access.NoAccess, Layout.Undefined), Device.EnhancedState(0, true));
        Assert.Equal(new Device.EnhancedUsage(Sync.ExecuteIndirect, Access.IndirectArgument, Layout.Undefined),
            Device.EnhancedState(0x200, true));
        Assert.Equal(new Device.EnhancedUsage(Sync.AllShading | Sync.ClearUav, Access.UnorderedAccess, Layout.UnorderedAccess),
            Device.EnhancedState(8, false));
        Assert.Equal(Layout.Undefined, Device.EnhancedState(8, true).Layout);
        Assert.Equal(Layout.ShaderResource, Device.EnhancedState(0xc0, false).Layout);
        Assert.Equal(Layout.RenderTarget, Device.EnhancedState(4, false).Layout);
        Assert.Equal(Layout.DepthWrite, Device.EnhancedState(16, false).Layout);
        Assert.Equal(Layout.DepthRead, Device.EnhancedState(32, false).Layout);
        Assert.Equal(Layout.CopyDestination, Device.EnhancedState(0x400, false).Layout);
        Assert.Equal(Layout.CopySource, Device.EnhancedState(0x800, false).Layout);
        Assert.Equal(Layout.ResolveDestination, Device.EnhancedState(0x1000, false).Layout);
        Assert.Equal(Layout.ResolveSource, Device.EnhancedState(0x2000, false).Layout);
        Assert.Throws<NotSupportedException>(() => Device.EnhancedState(0x200, false));
        Assert.Throws<NotSupportedException>(() => Device.EnhancedState(16, true));
        Assert.Throws<NotSupportedException>(() => Device.EnhancedState(0x2000, true));
        Assert.Throws<NotSupportedException>(() => Device.EnhancedState(0xc8, false));
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void DirectModelsPreserveMipCopiesAndDependentIndirectDispatches(bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            output.WriteLine("The platform rejected D3D12. No native barrier calls were executed.");
        }
        else
        {
            using var route = GraphicsRouting.Push(new(ShaderPreviewBackendKind.Direct3D12, ShaderTranslationPolicy.Compatibility));
            using var baseline = new Device(forceSoftware: software, frameCount: 2);
            baseline.ConfigureEnhancedBarriers(false);
            Assert.Equal(software, baseline.IsSoftware);
            Assert.Equal(ShaderPreviewBackendKind.Direct3D12, baseline.BackendKind);
            Assert.NotEqual(0L, baseline.AdapterLuid);
            if (baseline.Hardware.EnhancedBarriers != true)
            {
                Assert.Throws<NotSupportedException>(() => baseline.ConfigureEnhancedBarriers(true));
                output.WriteLine($"{baseline.Diagnostics} did not report Enhanced Barriers. Verified explicit rejection.");
            }
            else
            {
                using var enhanced = new Device(software ? null : baseline.AdapterLuid, software, 2);
                enhanced.ConfigureEnhancedBarriers(true);
                Assert.Equal(baseline.AdapterLuid, enhanced.AdapterLuid);
                Assert.Equal(software, enhanced.IsSoftware);
                Assert.True(enhanced.EnhancedBarriersEnabled);
                Assert.False(baseline.EnhancedBarriersEnabled);
                const string hlsl = """
                    cbuffer Factors : register(b0) { uint factor; };
                    Texture2D<float4> src : register(t1);
                    RWStructuredBuffer<uint> dst : register(u0);
                    [numthreads(1,1,1)]
                    void main(uint3 id: SV_DispatchThreadID)
                    {
                        uint r = (uint)round(src.Load(int3(id.xy, 0)).r * 255);
                        dst[id.x] = dst[id.x] * factor + r;
                    }
                    """;
                var kernel = SceneRendererBuiltinShaders.CreateComputeKernel("Accumulate",
                    D3D11SourceCompiler.Compile(hlsl, "cs_5_0"), 1);
                for (int i = 0; i < 3; i++)
                    Assert.Equal(Run(baseline, kernel, i), Run(enhanced, kernel, i));
                Assert.Equal(0L, baseline.EnhancedBarrierCount);
                Assert.True(enhanced.EnhancedBarrierGroups > 0);
                Assert.True(enhanced.EnhancedBarrierCount > enhanced.EnhancedBarrierGroups);
                Assert.Throws<InvalidOperationException>(() => enhanced.ConfigureEnhancedBarriers(false));
                output.WriteLine($"{enhanced.Diagnostics}, software={software}, barriers={enhanced.EnhancedBarrierCount}, groups={enhanced.EnhancedBarrierGroups}");
            }
        }
    }

    private static byte[] Run(Device device, ShaderPreviewComputeKernel kernel, int cycle)
    {
        using var scope = device.EnterContextScope();
        var desc = new PreviewTextureDesc(5, 3, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.CopySource | PreviewTextureUsage.CopyDestination | PreviewTextureUsage.ShaderResource, MipLevels: 2);
        const int mipOffset = 5 * 3 * 4;
        byte[] image = new byte[mipOffset + 2 * 4];
        image[0] = (byte)(cycle + 11);
        image[mipOffset] = (byte)(cycle + 43);
        image[mipOffset + 4] = (byte)(cycle + 121);
        var original = device.CreateTexture(desc, image);
        var copy = device.CreateTexture(desc);
        device.CopyColor(original, copy, resolveMultisample: false);
        device.DestroyTexture(original);
        var buffer = device.CreateComputeBuffer(3, sizeof(uint));
        uint[] input = [7, 13, 0xdecafbad];
        device.WriteComputeBuffer(buffer, MemoryMarshal.AsBytes(input.AsSpan()));
        var args = device.CreateIndirectArgumentsBuffer(1);
        device.UpdateIndirectArgumentsBuffer(args, [2, 1, 1]);
        var factors = device.CreateBuffer([3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0], PreviewBufferKind.Constant);
        var program = device.CreateComputePipeline(new(kernel));
        device.BindComputePipeline(program);
        device.SetTextureMip(ShaderPreviewProgramKind.Compute, 1, copy, 1);
        device.SetConstantBuffer(ShaderPreviewProgramKind.Compute, 0, factors);
        device.SetComputeOutput(0, buffer);
        device.Dispatch(2, 1, 1);
        device.DispatchIndirect(args);
        device.ClearBindings();
        device.DestroyBuffer(factors);
        device.DestroyIndirectArgumentsBuffer(args);
        device.DestroyComputePipeline(program);
        var result = device.ReadComputeBuffer(buffer);
        var values = MemoryMarshal.Cast<byte, uint>(result.AsSpan());
        Assert.Equal(3, values.Length);
        for (int i = 0; i < 2; i++)
            Assert.Equal(9u * input[i] + 4u * image[mipOffset + 4 * i], values[i]);
        Assert.Equal(input[2], values[2]);
        Assert.Equal(image[..mipOffset], device.ReadPixels(copy, 5, 3, PreviewTextureFormat.Rgba8Unorm));
        device.DestroyTexture(copy);
        device.DestroyComputeBuffer(buffer);
        device.ValidateMessages();
        return result;
    }
}
