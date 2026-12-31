using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Vulkan;

namespace AssetStudio.Avalonia.Services;

internal sealed record GraphicsProbeResult(ShaderPreviewBackendKind Backend, string Adapter, string Api,
    string Profile, PreviewDeviceCapabilities Capabilities, byte[] Pixels, int Size)
{
    internal OpenGlDesktopProfile? OpenGl { get; init; }
    internal string? Direct3D12 { get; init; }
    internal long? AdapterLuid { get; init; }
}

internal static class GraphicsConfigurationProbe
{
    private const int Size = 8;

    internal static GraphicsProbeResult Test(GraphicsRoute route, CancellationToken cancellation)
    {
        using var scope = GraphicsRouting.Push(route with { Token = cancellation });
        cancellation.ThrowIfCancellationRequested();
        var factory = ShaderPreviewRendererFactory.Default;
        var decision = route.Decide(false, available: route.Backend ?? factory.PreferredBackend).EnsureSupported();
        var backend = decision.Backend ?? throw new PlatformNotSupportedException("No compatible preview device.");
        using var selected = GraphicsRouting.Push(GraphicsRouting.Current with { Backend = backend });
        using var device = factory.CreateDevice();
        return Draw(device, backend, decision.Translate, cancellation);
    }

    internal static GraphicsProbeResult TestMetal(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        using var device = new MetalPreviewDevice();
        return Draw(device, ShaderPreviewBackendKind.Metal, true, cancellation);
    }

    private static GraphicsProbeResult Draw(IShaderPreviewDevice device, ShaderPreviewBackendKind backend, bool translate, CancellationToken cancellation)
    {
        if (device.BackendKind != backend)
            throw new InvalidOperationException($"Expected {backend}, received {device.BackendKind}.");
        using var context = device.EnterContextScope();
        string adapter = device switch
        {
            OpenGlPreviewDevice gl => gl.ContextCapabilities.Renderer,
            VulkanPreviewDevice vk => vk.AdapterName,
            D3D11PreviewDevice d3d => d3d.AdapterName,
            D3D12PreviewDevice d3d12 => d3d12.AdapterName,
            _ => device.BackendName
        };
        if (translate && !device.TranslatesSpirvGraphics)
            throw new NotSupportedException(device is OpenGlPreviewDevice
                ? $"{device.BackendName} requires OpenGL 4.5, GLSL 4.50 and zero-to-one clip control for generated graphics."
                : $"{device.BackendName} cannot execute translated graphics.");
        var desc = Program(backend, translate, out var profile);
        cancellation.ThrowIfCancellationRequested();
        var pipeline = device.CreateGraphicsPipeline(desc);
        ReadOnlySpan<float> positions = [-1, -1, 0, 1, 3, -1, 0, 1, -1, 3, 0, 1];
        var vertices = device.CreateBuffer(MemoryMarshal.AsBytes(positions), PreviewBufferKind.Vertex);
        var target = device.CreateTexture(new(Size, Size, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        device.ClearColor(target, System.Numerics.Vector4.Zero);
        device.SetRenderPass(new(target, default, pipeline, 0, 0, Size, Size));
        device.SetVertexStreams([new(vertices, desc.VertexStride)], default);
        device.SetTopology(PreviewPrimitiveTopology.TriangleList);
        device.DrawVertices(3);
        var pixels = device.ReadPixels(target, Size, Size, PreviewTextureFormat.Rgba8Unorm);
        cancellation.ThrowIfCancellationRequested();
        Verify(pixels);
        return new(backend, adapter, device.BackendName, profile, device.Capabilities, pixels, Size)
        {
            OpenGl = (device as OpenGlPreviewDevice)?.ContextCapabilities.Profile,
            Direct3D12 = (device as D3D12PreviewDevice)?.Diagnostics,
            AdapterLuid = device switch
            {
                D3D12PreviewDevice dx12 => dx12.AdapterLuid,
                D3D11PreviewDevice dx11 => dx11.AdapterLuid,
                VulkanPreviewDevice { ZeroCopyCapabilities.DeviceLuidValid: true } vk => vk.ZeroCopyCapabilities.DeviceLuid,
                OpenGlPreviewDevice gl when gl.ContextCapabilities.AdapterLuid != 0 => gl.ContextCapabilities.AdapterLuid,
                _ => null
            }
        };
    }

    internal static void Verify(ReadOnlySpan<byte> pixels)
    {
        if (pixels.Length != Size * Size * 4)
            throw new InvalidOperationException($"Incomplete preview readback ({pixels.Length} bytes).");
        for (int i = 0; i < pixels.Length; i += 4)
            if (BinaryPrimitives.ReadUInt32LittleEndian(pixels[i..]) != 0xff0000ffu)
                throw new InvalidOperationException($"Unexpected RGBA at ({i / 4 % Size}, {i / 4 / Size}): {Convert.ToHexString(pixels.Slice(i, 4))}.");
    }

    private static PreviewGraphicsPipelineDesc Program(ShaderPreviewBackendKind backend, bool translate, out string profile)
    {
        byte[] vertex, fragment;
        PreviewNativeShaderStage? vs = null, ps = null;
        if (translate || backend == ShaderPreviewBackendKind.Vulkan)
        {
            profile = backend switch
            {
                ShaderPreviewBackendKind.Vulkan => "SPIR-V",
                ShaderPreviewBackendKind.Metal => "SPIR-V → MSL 2.3",
                ShaderPreviewBackendKind.Direct3D11 => "SPIR-V → HLSL SM5 → DXBC",
                ShaderPreviewBackendKind.Direct3D12 => "SPIR-V → HLSL SM6 → DXIL",
                ShaderPreviewBackendKind.OpenGL => "SPIR-V → GLSL 4.50",
                _ => throw new NotSupportedException(backend.ToString())
            };
            vertex = Module(true);
            fragment = Module(false);
        }
        else if (backend is ShaderPreviewBackendKind.Direct3D11 or ShaderPreviewBackendKind.Direct3D12)
        {
            profile = "DXBC SM5";
            vertex = D3D11SourceCompiler.Compile("float4 main(float4 p:POSITION):SV_Position{return p;}", "vs_5_0");
            fragment = D3D11SourceCompiler.Compile("float4 main():SV_Target0{return float4(1,0,0,1);}", "ps_5_0");
        }
        else if (backend == ShaderPreviewBackendKind.OpenGL)
        {
            profile = "GLSL 4.10";
            vertex = "#version 410 core\nlayout(location=0) in vec4 p; void main(){gl_Position=p;}"u8.ToArray();
            fragment = "#version 410 core\nlayout(location=0) out vec4 c; void main(){c=vec4(1,0,0,1);}"u8.ToArray();
            vs = new(PreviewShaderIrFormat.GlslCore, vertex);
            ps = new(PreviewShaderIrFormat.GlslCore, fragment);
        }
        else throw new PlatformNotSupportedException(backend.ToString());
        return new(new ShaderPreviewStage(vertex, [], []) { VertexChannels = new System.Collections.Generic.Dictionary<int,int> { [0] = 0 } },
            new(fragment, [], []), new() { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Off, ZWrite = false },
            [new PreviewVertexAttribute("POSITION", 0, 0, 4) { Location = 0 }], sizeof(float) * 4,
            NativeVertex: vs, NativeFragment: ps);
    }

    // SPIR-V 1.0, Logical GLSL450. The vertex copies location 0 to Position.
    // The fragment writes opaque red at location 0. Both entry points are "main".
    internal static byte[] Module(bool vertex)
    {
        ReadOnlySpan<uint> words = vertex ?
        [
            0x07230203, 0x10000, 0, 12, 0, 0x20011, 1, 0x3000e, 0, 1,
            0x7000f, 0, 8, 0x6e69616d, 0, 6, 7, 0x40047, 6, 30, 0, 0x40047, 7, 11, 0,
            0x20013, 1, 0x30021, 2, 1, 0x30016, 3, 32, 0x40017, 4, 3, 4,
            0x40020, 5, 1, 4, 0x4003b, 5, 6, 1, 0x40020, 10, 3, 4, 0x4003b, 10, 7, 3,
            0x50036, 1, 8, 0, 2, 0x200f8, 9, 0x4003d, 4, 11, 6, 0x3003e, 7, 11, 0x100fd, 0x10038
        ] :
        [
            0x07230203, 0x10000, 0, 12, 0, 0x20011, 1, 0x3000e, 0, 1,
            0x6000f, 4, 10, 0x6e69616d, 0, 6, 0x30010, 10, 7, 0x40047, 6, 30, 0,
            0x20013, 1, 0x30021, 2, 1, 0x30016, 3, 32, 0x40017, 4, 3, 4,
            0x40020, 5, 3, 4, 0x4003b, 5, 6, 3, 0x4002b, 3, 7, 0, 0x4002b, 3, 8, 0x3f800000,
            0x7002c, 4, 9, 8, 7, 7, 8, 0x50036, 1, 10, 0, 2, 0x200f8, 11, 0x3003e, 6, 9, 0x100fd, 0x10038
        ];
        var bytes = new byte[words.Length * sizeof(uint)];
        for (int i = 0; i < words.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * sizeof(uint)), words[i]);
        return bytes;
    }
}
