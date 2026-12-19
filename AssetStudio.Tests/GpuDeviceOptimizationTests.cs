using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using AssetStudio.Avalonia.Services;
using K4os.Compression.LZ4;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests;

using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

public sealed class GpuDeviceOptimizationTests
{
    private readonly ITestOutputHelper _output;

    public GpuDeviceOptimizationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void SplitVertexStreams_StructSizesAndPackSplitStreams_ClassifyCompactVsExtendedLosslessly()
    {
        Assert.Equal(20, Unsafe.SizeOf<ShaderPreviewRenderer.PositionUv0Vertex>());
        Assert.Equal(44, Unsafe.SizeOf<ShaderPreviewRenderer.ShadingVertex>());
        Assert.Equal(16, Unsafe.SizeOf<ShaderPreviewRenderer.UInt4>());
        Assert.Equal(176, Unsafe.SizeOf<ShaderPreviewRenderer.ExtendedVertex>());
        Assert.Equal(240, Unsafe.SizeOf<ShaderPreviewRenderer.Vertex>());
        Assert.Equal(48, ShaderPreviewRenderer.DefaultVertexStreamVectors.Length * Unsafe.SizeOf<Vector4>());

        // Compact static mesh: 8-bit exact colors, 2D UV0/UV1, default BlendWeights.UnitX -> SplitCompact64 (isExtended == false).
        var compactVerts = new[]
        {
            new ShaderPreviewRenderer.Vertex(
                Position: new Vector4(1f, 2f, 3f, 1f),
                Normal: new Vector4(0f, 1f, 0f, 0f),
                Tangent: new Vector4(1f, 0f, 0f, -1f),
                Color: new Vector4(64f / 255f, 128f / 255f, 192f / 255f, 1f),
                Uv: new Vector4(0.25f, 0.75f, 0f, 0f),
                Uv1: new Vector4(0.1f, 0.9f, 0f, 0f),
                BlendWeights: Vector4.UnitX)
        };

        ShaderPreviewRenderer.PackSplitStreams(compactVerts, out var s0, out var s1, out var s2, out bool isExtended);
        Assert.False(isExtended);
        Assert.Null(s2);
        Assert.Single(s0);
        Assert.Single(s1);
        Assert.Equal(new Vector3(1f, 2f, 3f), s0[0].Position);
        Assert.Equal(new Vector2(0.25f, 0.75f), s0[0].Uv0);
        Assert.Equal(new Vector3(0f, 1f, 0f), s1[0].Normal);
        Assert.Equal(new Vector4(1f, 0f, 0f, -1f), s1[0].Tangent);
        Assert.Equal(0xFFC08040u, s1[0].ColorRgba8);
        Assert.Equal(new Vector2(0.1f, 0.9f), s1[0].Uv1);

        // HDR color -> promotes to extended.
        var hdrVerts = new[] { compactVerts[0] with { Color = new Vector4(1.5f, 0.5f, 0.25f, 1f) } };
        ShaderPreviewRenderer.PackSplitStreams(hdrVerts, out _, out _, out var hdrExt, out bool hdrFlag);
        Assert.True(hdrFlag);
        Assert.NotNull(hdrExt);
        Assert.Equal(new Vector4(1.5f, 0.5f, 0.25f, 1f), hdrExt![0].ColorHdr);

        // Non-8-bit exact fractional color (0.5f = 127.5/255) -> promotes to extended to remain 100% lossless.
        var fracVerts = new[] { compactVerts[0] with { Color = new Vector4(0.5f, 0.5f, 0.5f, 1f) } };
        ShaderPreviewRenderer.PackSplitStreams(fracVerts, out _, out _, out var fracExt, out bool fracFlag);
        Assert.True(fracFlag);
        Assert.NotNull(fracExt);

        // UV2 present -> promotes to extended.
        var uv2Verts = new[] { compactVerts[0] with { Uv2 = new Vector4(0.3f, 0.7f, 0f, 0f) } };
        ShaderPreviewRenderer.PackSplitStreams(uv2Verts, out _, out _, out var uv2Ext, out bool uv2Flag);
        Assert.True(uv2Flag);
        Assert.NotNull(uv2Ext);
        Assert.Equal(new Vector4(0.3f, 0.7f, 0f, 0f), uv2Ext![0].Uv2);

        // 3D UV0 -> promotes to extended.
        var uv3dVerts = new[] { compactVerts[0] with { Uv = new Vector4(0.25f, 0.75f, 0.5f, 0f) } };
        ShaderPreviewRenderer.PackSplitStreams(uv3dVerts, out _, out _, out var uv3dExt, out bool uv3dFlag);
        Assert.True(uv3dFlag);
        Assert.NotNull(uv3dExt);
        Assert.Equal(new Vector4(0.25f, 0.75f, 0.5f, 0f), uv3dExt![0].Uv0Ext);

        // Skinning -> promotes to extended and preserves uint4 bone indices bit-for-bit.
        var skinnedVerts = new[]
        {
            compactVerts[0] with
            {
                BlendWeights = new Vector4(0.75f, 0.25f, 0f, 0f),
                BlendIndices = new Vector4(
                    BitConverter.Int32BitsToSingle(5),
                    BitConverter.Int32BitsToSingle(12),
                    0f,
                    0f)
            }
        };
        ShaderPreviewRenderer.PackSplitStreams(skinnedVerts, out _, out _, out var skinExt, out bool skinFlag);
        Assert.True(skinFlag);
        Assert.NotNull(skinExt);
        Assert.Equal(new Vector4(0.75f, 0.25f, 0f, 0f), skinExt![0].BoneWeights);
        Assert.Equal(new ShaderPreviewRenderer.UInt4(5u, 12u, 0u, 0u), skinExt[0].BoneIndices);

        // SplitDepth20 eligibility check.
        Assert.True(ShaderPreviewRenderer.CanUseSplitDepth20([
            new PreviewVertexAttribute("POSITION", 0, 0, 3),
            new PreviewVertexAttribute("TEXCOORD", 0, 64, 2)
        ]));
        Assert.False(ShaderPreviewRenderer.CanUseSplitDepth20([
            new PreviewVertexAttribute("POSITION", 0, 0, 3),
            new PreviewVertexAttribute("NORMAL", 0, 16, 3)
        ]));
    }

    [Fact]
    public void D3D11StateShadowing_SkipsRedundantMrtPipelineResourceBinds_AndInvalidatesOnHazardsAndDestroy()
    {
        if (!OperatingSystem.IsWindows() || !D3D11PreviewDevice.IsSupportedOnCurrentHost())
        {
            return;
        }

        using var device = new D3D11PreviewDevice();
        byte[] vsCode = CompileHlsl("""
            cbuffer Cb0 : register(b0) { float4 uColor; };
            struct VSIn { float3 pos : POSITION; float2 uv : TEXCOORD0; };
            struct VSOut { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };
            VSOut main(VSIn i) { VSOut o; o.pos = float4(i.pos, 1.0); o.uv = i.uv; return o; }
            """, "main", "vs_5_0");
        byte[] psCodeA = CompileHlsl("""
            cbuffer Cb0 : register(b0) { float4 uColor; };
            Texture2D tex0 : register(t0);
            SamplerState smp0 : register(s0);
            struct PSIn { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };
            struct PSOut { float4 rt0 : SV_Target0; float4 rt1 : SV_Target1; float4 rt2 : SV_Target2; float4 rt3 : SV_Target3; };
            PSOut main(PSIn i) {
                PSOut o;
                float4 s = tex0.Sample(smp0, i.uv) * uColor;
                o.rt0 = s; o.rt1 = s; o.rt2 = s; o.rt3 = s;
                return o;
            }
            """, "main", "ps_5_0");
        byte[] psCodeB = CompileHlsl("""
            struct PSIn { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };
            struct PSOut { float4 rt0 : SV_Target0; float4 rt1 : SV_Target1; float4 rt2 : SV_Target2; float4 rt3 : SV_Target3; };
            PSOut main(PSIn i) {
                PSOut o;
                o.rt0 = float4(1, 0, 0, 1); o.rt1 = o.rt0; o.rt2 = o.rt0; o.rt3 = o.rt0;
                return o;
            }
            """, "main", "ps_5_0");

        var attrs = ShaderPreviewRenderer.ExtractVertexAttributes(vsCode, usesSecondaryUv: true, uiElements: false);
        var state = new ShaderPreviewState();
        var pipeA = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
            Vertex: new ShaderPreviewStage(vsCode, [], []),
            Fragment: new ShaderPreviewStage(psCodeA, [], []),
            State: state,
            VertexAttributes: attrs,
            VertexStride: ShaderPreviewRenderer.VertexStride,
            ColorTargetCount: 4));
        var pipeB = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
            Vertex: new ShaderPreviewStage(vsCode, [], []),
            Fragment: new ShaderPreviewStage(psCodeB, [], []),
            State: state,
            VertexAttributes: attrs,
            VertexStride: ShaderPreviewRenderer.VertexStride,
            ColorTargetCount: 4));

        var rtDesc = new PreviewTextureDesc(16, 16, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource);
        var rt0 = device.CreateTexture(rtDesc);
        var rt1 = device.CreateTexture(rtDesc);
        var rt2 = device.CreateTexture(rtDesc);
        var rt3 = device.CreateTexture(rtDesc);
        var altRt = device.CreateTexture(rtDesc);
        var depth = device.CreateTexture(new PreviewTextureDesc(16, 16, PreviewTextureFormat.Depth32Float,
            PreviewTextureUsage.DepthStencil));

        var texSub = new[] { new PreviewTextureSubresource(0, 4 * 4 * 4, 4 * 4, 4 * 4 * 4) };
        var texA = device.CreateTexture(new PreviewTextureDesc(4, 4, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.ShaderResource), new byte[4 * 4 * 4], texSub);
        var texB = device.CreateTexture(new PreviewTextureDesc(4, 4, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.ShaderResource), new byte[4 * 4 * 4], texSub);
        var smp = device.CreateSampler(new PreviewSamplerDesc(1, 1));
        var cb = device.CreateBuffer(new byte[256], PreviewBufferKind.Constant, mutable: true);
        var vb = device.CreateBuffer<ShaderPreviewRenderer.Vertex>(CreateFullscreenQuadVertices(), PreviewBufferKind.Vertex);
        var ib = device.CreateBuffer<uint>([0, 1, 2, 0, 2, 3], PreviewBufferKind.Index);

        var mrtPassA = new PreviewRenderPassDesc(rt0, depth, pipeA, 0, 0, 16, 16,
            SecondaryColorTarget: rt1, AdditionalColorTargets: [rt2, rt3]);
        var mrtPassB = mrtPassA with { Pipeline = pipeB };

        device.ClearBindings();
        device.ResetShadowStats();

        // 1) Bind 4-RT MRT pass twice -> second call must be 100% shadowed (0 extra COM calls).
        device.SetRenderPass(mrtPassA);
        device.SetRenderPass(mrtPassA);
        var stats = device.ShadowStats;
        Assert.Equal(1, stats.OmSetRenderTargetsCalls);
        Assert.Equal(1, stats.OmSetBlendStateCalls);
        Assert.Equal(1, stats.OmSetDepthStencilStateCalls);
        Assert.Equal(1, stats.RsSetStateCalls);
        Assert.Equal(1, stats.RsSetViewportsCalls);
        Assert.Equal(1, stats.IaSetInputLayoutCalls);
        Assert.Equal(2, stats.SetShaderCalls); // VS + PS

        // 2) Switch to pipeB on the SAME 4-RT MRT target -> OMSetRenderTargets must NOT rebind,
        //    and deduplicated Blend/Depth/Rasterizer/InputLayout/VS COM objects must also be skipped!
        device.SetRenderPass(mrtPassB);
        stats = device.ShadowStats;
        Assert.Equal(1, stats.OmSetRenderTargetsCalls);
        Assert.Equal(1, stats.OmSetBlendStateCalls);
        Assert.Equal(1, stats.OmSetDepthStencilStateCalls);
        Assert.Equal(1, stats.RsSetStateCalls);
        Assert.Equal(1, stats.RsSetViewportsCalls);
        Assert.Equal(1, stats.IaSetInputLayoutCalls);
        Assert.Equal(3, stats.SetShaderCalls); // Only PS changed; deduplicated VS stayed cached

        // 3) Resource binding shadowing (VB/IB/Topology/CB/SRV/Sampler + batch SetTextures).
        device.SetGeometry(vb, ib, ShaderPreviewRenderer.VertexStride, PreviewPrimitiveTopology.TriangleList);
        device.SetGeometry(vb, ib, ShaderPreviewRenderer.VertexStride, PreviewPrimitiveTopology.TriangleList);
        Assert.Equal(1, device.ShadowStats.IaSetVertexBuffersCalls);
        Assert.Equal(1, device.ShadowStats.IaSetIndexBufferCalls);
        Assert.Equal(1, device.ShadowStats.IaSetTopologyCalls);

        device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, cb);
        device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, cb);
        Assert.Equal(1, device.ShadowStats.SetConstantBufferCalls);

        device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, texA);
        device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, texA);
        Assert.Equal(1, device.ShadowStats.SetShaderResourceCalls);

        device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, smp);
        device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, smp);
        Assert.Equal(1, device.ShadowStats.SetSamplerCalls);

        ReadOnlySpan<GpuTextureHandle> batch = [texA, texB];
        device.SetTextures(ShaderPreviewProgramKind.Pixel, 1, batch);
        int srvCallsAfterBatch = device.ShadowStats.SetShaderResourceCalls;
        Assert.Equal(2, srvCallsAfterBatch);
        device.SetTextures(ShaderPreviewProgramKind.Pixel, 1, batch);
        Assert.Equal(srvCallsAfterBatch, device.ShadowStats.SetShaderResourceCalls);

        // 4) Targeted RTV/SRV hazard safety: changing OM target to altRt MUST invalidate an SRV
        //    slot bound to altRt, while keeping unrelated SRV texA cached.
        device.SetTexture(ShaderPreviewProgramKind.Pixel, 3, altRt);
        int srvCallsAfterAltBind = device.ShadowStats.SetShaderResourceCalls;
        Assert.Equal(srvCallsAfterBatch + 1, srvCallsAfterAltBind);

        device.SetRenderPass(new PreviewRenderPassDesc(altRt, depth, pipeA, 0, 0, 16, 16));
        Assert.Equal(2, device.ShadowStats.OmSetRenderTargetsCalls);

        // Unrelated texA at slot 0 remains cached (0 extra COM calls).
        device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, texA);
        Assert.Equal(srvCallsAfterAltBind, device.ShadowStats.SetShaderResourceCalls);

        // Conflicting altRt at slot 3 was invalidated by OM bind, so rebinding it issues a real call.
        device.SetTexture(ShaderPreviewProgramKind.Pixel, 3, altRt);
        Assert.Equal(srvCallsAfterAltBind + 1, device.ShadowStats.SetShaderResourceCalls);

        // 5) Destroy invalidation + ABA generation safety on dense slot reuse.
        var oldCb = cb;
        device.DestroyBuffer(oldCb);
        Assert.Throws<InvalidOperationException>(() => device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, oldCb));
        var recycledCb = device.CreateBuffer(new byte[256], PreviewBufferKind.Constant, mutable: true);
        Assert.NotEqual(oldCb.Id, recycledCb.Id);
        device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, recycledCb);
        Assert.Equal(2, device.ShadowStats.SetConstantBufferCalls);

        device.DestroySampler(smp);
        Assert.Throws<InvalidOperationException>(() => device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, smp));

        device.DestroyTexture(altRt);
        Assert.Throws<InvalidOperationException>(() => device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, altRt));

        device.DestroyGraphicsPipeline(pipeA);
        Assert.Throws<InvalidOperationException>(() => device.SetRenderPass(mrtPassA));
    }

    [Fact]
    public void D3D11ConstantBufferRingBuffer_MapAndSetConstantBufferRange_RendersDistinctPixelsAt256ByteOffsets()
    {
        if (!OperatingSystem.IsWindows() || !D3D11PreviewDevice.IsSupportedOnCurrentHost())
        {
            return;
        }

        using var device = new D3D11PreviewDevice();
        Assert.True(device.Capabilities.SupportsConstantBufferRange);
        Assert.Equal(256, device.Capabilities.ConstantBufferOffsetAlignment);

        byte[] vsCode = CompileHlsl("""
            struct VSIn { float3 pos : POSITION; };
            struct VSOut { float4 pos : SV_POSITION; };
            VSOut main(VSIn i) { VSOut o; o.pos = float4(i.pos, 1.0); return o; }
            """, "main", "vs_5_0");
        byte[] psCode = CompileHlsl("""
            cbuffer SliceCb : register(b0) { float4 uColor; };
            struct PSIn { float4 pos : SV_POSITION; };
            float4 main(PSIn i) : SV_Target { return uColor; }
            """, "main", "ps_5_0");

        var attrs = ShaderPreviewRenderer.ExtractVertexAttributes(vsCode, usesSecondaryUv: false, uiElements: false);
        var pipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
            Vertex: new ShaderPreviewStage(vsCode, [], []),
            Fragment: new ShaderPreviewStage(psCode, [], []),
            State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Always },
            VertexAttributes: attrs,
            VertexStride: ShaderPreviewRenderer.VertexStride));

        const int width = 96;
        const int height = 32;
        var rt = device.CreateTexture(new PreviewTextureDesc(width, height, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        var vb = device.CreateBuffer<ShaderPreviewRenderer.Vertex>(CreateFullscreenQuadVertices(), PreviewBufferKind.Vertex);
        var ib = device.CreateBuffer<uint>([0, 1, 2, 0, 2, 3], PreviewBufferKind.Index);
        var ringCb = device.CreateBuffer(new byte[768], PreviewBufferKind.Constant, mutable: true);

        // Write slice 0 (Red) at byte offset 0 and slice 1 (Green) at byte offset 256 in a single Map(DISCARD).
        nint mapped = device.MapDynamicBuffer(ringCb, noOverwrite: false);
        try
        {
            Marshal.Copy(new float[] { 1f, 0f, 0f, 1f }, 0, mapped + 0, 4);
            Marshal.Copy(new float[] { 0f, 1f, 0f, 1f }, 0, mapped + 256, 4);
        }
        finally
        {
            device.UnmapDynamicBuffer(ringCb);
        }

        device.ClearBindings();
        device.ClearColor(rt, Vector4.Zero);
        device.SetGeometry(vb, ib, ShaderPreviewRenderer.VertexStride, PreviewPrimitiveTopology.TriangleList);

        // Draw 1: left third = Red (offset 0)
        device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipeline, 0, 0, 32, height));
        device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, 0, ringCb, byteOffset: 0, byteSize: 256);
        device.DrawIndexed(6);

        // Draw 2: middle third = Green (offset 256)
        device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipeline, 32, 0, 32, height));
        device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, 0, ringCb, byteOffset: 256, byteSize: 256);
        device.DrawIndexed(6);

        // Write slice 2 (Blue) at byte offset 512 using NO_OVERWRITE while GPU may still read slices 0 & 1!
        nint mapped2 = device.MapDynamicBuffer(ringCb, noOverwrite: true);
        try
        {
            Marshal.Copy(new float[] { 0f, 0f, 1f, 1f }, 0, mapped2 + 512, 4);
        }
        finally
        {
            device.UnmapDynamicBuffer(ringCb);
        }

        // Draw 3: right third = Blue (offset 512)
        device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipeline, 64, 0, 32, height));
        device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, 0, ringCb, byteOffset: 512, byteSize: 256);
        device.DrawIndexed(6);

        byte[] pixels = device.ReadPixels(rt, width, height, PreviewTextureFormat.Rgba8Unorm);
        AssertPixel(pixels, width, 16, 16, 255, 0, 0, 255);
        AssertPixel(pixels, width, 48, 16, 0, 255, 0, 255);
        AssertPixel(pixels, width, 80, 16, 0, 0, 255, 255);
    }

    [Fact]
    public void D3D11DrawIndexedInstanced_RendersFourDistinctColoredQuadsInOneDrawCall()
    {
        if (!OperatingSystem.IsWindows() || !D3D11PreviewDevice.IsSupportedOnCurrentHost())
        {
            return;
        }

        using var device = new D3D11PreviewDevice();
        Assert.True(device.Capabilities.SupportsInstancedDrawing);

        byte[] vsCode = CompileHlsl("""
            cbuffer Instances : register(b0) {
                float4 uOffsets[4];
                float4 uColors[4];
            };
            struct VSIn { float3 pos : POSITION; uint instId : SV_InstanceID; };
            struct VSOut { float4 pos : SV_POSITION; float4 col : COLOR0; };
            VSOut main(VSIn i) {
                VSOut o;
                float2 p = i.pos.xy * 0.5 + uOffsets[i.instId].xy;
                o.pos = float4(p, 0.0, 1.0);
                o.col = uColors[i.instId];
                return o;
            }
            """, "main", "vs_5_0");
        byte[] psCode = CompileHlsl("""
            struct PSIn { float4 pos : SV_POSITION; float4 col : COLOR0; };
            float4 main(PSIn i) : SV_Target { return i.col; }
            """, "main", "ps_5_0");

        var attrs = ShaderPreviewRenderer.ExtractVertexAttributes(vsCode, usesSecondaryUv: false, uiElements: false);
        var pipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
            Vertex: new ShaderPreviewStage(vsCode, [], []),
            Fragment: new ShaderPreviewStage(psCode, [], []),
            State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Always },
            VertexAttributes: attrs,
            VertexStride: ShaderPreviewRenderer.VertexStride));

        const int size = 64;
        var rt = device.CreateTexture(new PreviewTextureDesc(size, size, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        var vb = device.CreateBuffer<ShaderPreviewRenderer.Vertex>(CreateFullscreenQuadVertices(), PreviewBufferKind.Vertex);
        var ib = device.CreateBuffer<uint>([0, 1, 2, 0, 2, 3], PreviewBufferKind.Index);

        var cbData = new Vector4[]
        {
            // NDC offsets (top-left, top-right, bottom-left, bottom-right)
            new(-0.5f,  0.5f, 0f, 0f),
            new( 0.5f,  0.5f, 0f, 0f),
            new(-0.5f, -0.5f, 0f, 0f),
            new( 0.5f, -0.5f, 0f, 0f),
            // Instance colors
            new(1f, 0f, 0f, 1f), // 0: Red (top-left)
            new(0f, 1f, 0f, 1f), // 1: Green (top-right)
            new(0f, 0f, 1f, 1f), // 2: Blue (bottom-left)
            new(1f, 1f, 0f, 1f)  // 3: Yellow (bottom-right)
        };
        var cb = device.CreateBuffer<Vector4>(cbData, PreviewBufferKind.Constant, mutable: true);

        device.ClearBindings();
        device.ResetShadowStats();
        device.ClearColor(rt, Vector4.Zero);
        device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipeline, 0, 0, size, size));
        device.SetGeometry(vb, ib, ShaderPreviewRenderer.VertexStride, PreviewPrimitiveTopology.TriangleList);
        device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, 0, cb);
        device.DrawIndexedInstanced(indexCount: 6, instanceCount: 4);

        Assert.Equal(1, device.ShadowStats.DrawIndexedInstancedCalls);

        byte[] pixels = device.ReadPixels(rt, size, size, PreviewTextureFormat.Rgba8Unorm);
        AssertPixel(pixels, size, 16, 16, 255, 0, 0, 255);   // top-left -> Red
        AssertPixel(pixels, size, 48, 16, 0, 255, 0, 255);   // top-right -> Green
        AssertPixel(pixels, size, 16, 48, 0, 0, 255, 255);   // bottom-left -> Blue
        AssertPixel(pixels, size, 48, 48, 255, 255, 0, 255); // bottom-right -> Yellow
    }

    [Fact]
    public void D3D11SplitVertexStreams_Compact64Depth20AndExtended240_ProduceZeroPixelDiffAgainstMonolithic240()
    {
        if (!OperatingSystem.IsWindows() || !D3D11PreviewDevice.IsSupportedOnCurrentHost())
        {
            return;
        }

        using var device = new D3D11PreviewDevice();
        const int size = 64;
        var rtMono = device.CreateTexture(new PreviewTextureDesc(size, size, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        var rtSplit = device.CreateTexture(new PreviewTextureDesc(size, size, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        var defaultBuf = ShaderPreviewRenderer.CreateDefaultVertexStreamBuffer(device);
        var ib = device.CreateBuffer<uint>([0, 1, 2, 0, 2, 3], PreviewBufferKind.Index);
        var state = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Always };

        // 1) SplitCompact64 vs Monolithic240 (exercises Position, Normal, Tangent, ColorRgba8, UV0, UV1, plus Stride=0 defaults for UV2 & BLENDWEIGHT).
        {
            byte[] vs = CompileHlsl("""
                struct VSIn {
                    float4 pos : POSITION;
                    float3 nrm : NORMAL;
                    float4 tan : TANGENT;
                    float4 col : COLOR0;
                    float2 uv0 : TEXCOORD0;
                    float2 uv1 : TEXCOORD1;
                    float4 uv2 : TEXCOORD2;
                    float4 bw  : BLENDWEIGHT;
                };
                struct VSOut { float4 pos : SV_POSITION; float4 outCol : COLOR0; };
                VSOut main(VSIn i) {
                    VSOut o;
                    o.pos = float4(i.pos.xyz * i.bw.x, i.pos.w);
                    float3 n = i.nrm * 0.5 + 0.5;
                    float t = i.tan.w * 0.25 + 0.5;
                    o.outCol = float4(
                        saturate(i.col.r * 0.5 + i.uv0.x * 0.25 + n.x * 0.25 + i.uv2.x),
                        saturate(i.col.g * 0.5 + i.uv1.y * 0.25 + n.y * 0.25 + i.uv2.y),
                        saturate(i.col.b * 0.5 + t * 0.25 + i.uv0.y * 0.25 + i.uv2.z),
                        i.col.a);
                    return o;
                }
                """, "main", "vs_5_0");
            byte[] ps = CompileHlsl("""
                struct PSIn { float4 pos : SV_POSITION; float4 outCol : COLOR0; };
                float4 main(PSIn i) : SV_Target { return i.outCol; }
                """, "main", "ps_5_0");

            var verts = new ShaderPreviewRenderer.Vertex[]
            {
                new(new(-1f, -1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f,  1f), new(255f / 255f,  32f / 255f,  64f / 255f, 1f), new(0f, 0f, 0f, 0f), new(0.2f, 0.1f, 0f, 0f), BlendWeights: Vector4.UnitX),
                new(new( 1f, -1f, 0f, 1f), new(1f, 0f, 0f, 0f), new(0f, 1f, 0f, -1f), new( 64f / 255f, 224f / 255f,  96f / 255f, 1f), new(1f, 0f, 0f, 0f), new(0.8f, 0.3f, 0f, 0f), BlendWeights: Vector4.UnitX),
                new(new( 1f,  1f, 0f, 1f), new(0f, 1f, 0f, 0f), new(0f, 0f, 1f,  1f), new( 32f / 255f,  96f / 255f, 240f / 255f, 1f), new(1f, 1f, 0f, 0f), new(0.6f, 0.9f, 0f, 0f), BlendWeights: Vector4.UnitX),
                new(new(-1f,  1f, 0f, 1f), new(0.5f, 0.5f, 0.7071f, 0f), new(1f, 0f, 0f, -1f), new(200f / 255f, 180f / 255f, 40f / 255f, 1f), new(0f, 1f, 0f, 0f), new(0.1f, 0.7f, 0f, 0f), BlendWeights: Vector4.UnitX)
            };
            ShaderPreviewRenderer.PackSplitStreams(verts, out var s0, out var s1, out var s2, out bool isExt);
            Assert.False(isExt);
            Assert.Null(s2);

            var attrs = ShaderPreviewRenderer.ExtractVertexAttributes(vs, usesSecondaryUv: true, uiElements: false);
            var pipeMono = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                new ShaderPreviewStage(vs, [], []), new ShaderPreviewStage(ps, [], []), state, attrs, ShaderPreviewRenderer.VertexStride,
                VertexLayout: PreviewVertexLayoutKind.Monolithic240));
            var pipeSplit = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                new ShaderPreviewStage(vs, [], []), new ShaderPreviewStage(ps, [], []), state, attrs, ShaderPreviewRenderer.VertexStride,
                VertexLayout: PreviewVertexLayoutKind.SplitCompact64));

            var vbMono = device.CreateBuffer<ShaderPreviewRenderer.Vertex>(verts, PreviewBufferKind.Vertex);
            var vb0 = device.CreateBuffer<ShaderPreviewRenderer.PositionUv0Vertex>(s0, PreviewBufferKind.Vertex);
            var vb1 = device.CreateBuffer<ShaderPreviewRenderer.ShadingVertex>(s1, PreviewBufferKind.Vertex);

            device.ClearBindings();
            device.ClearColor(rtMono, Vector4.Zero);
            device.SetRenderPass(new PreviewRenderPassDesc(rtMono, default, pipeMono, 0, 0, size, size));
            device.SetGeometry(vbMono, ib, ShaderPreviewRenderer.VertexStride, PreviewPrimitiveTopology.TriangleList);
            device.DrawIndexed(6);

            device.ClearBindings();
            device.ClearColor(rtSplit, Vector4.Zero);
            device.SetRenderPass(new PreviewRenderPassDesc(rtSplit, default, pipeSplit, 0, 0, size, size));
            device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            device.SetVertexStreams([
                new GpuVertexStreamBinding(vb0, ShaderPreviewRenderer.PositionUv0VertexStride),
                new GpuVertexStreamBinding(vb1, ShaderPreviewRenderer.ShadingVertexStride),
                new GpuVertexStreamBinding(defaultBuf, 0)
            ], ib);
            device.DrawIndexed(6);

            byte[] pxMono = device.ReadPixels(rtMono, size, size, PreviewTextureFormat.Rgba8Unorm);
            byte[] pxSplit = device.ReadPixels(rtSplit, size, size, PreviewTextureFormat.Rgba8Unorm);
            Assert.Equal(0, CountDifferentPixels(pxMono, pxSplit));
            Assert.Contains(pxSplit, b => b > 10 && b < 250);
        }

        // 2) SplitDepth20 vs Monolithic240 (Position + UV0 + Stride=0 COLOR default (1,1,1,1)).
        {
            byte[] vs = CompileHlsl("""
                struct VSIn { float4 pos : POSITION; float2 uv0 : TEXCOORD0; float4 col : COLOR0; };
                struct VSOut { float4 pos : SV_POSITION; float4 outCol : COLOR0; };
                VSOut main(VSIn i) {
                    VSOut o;
                    o.pos = i.pos;
                    o.outCol = float4(i.uv0.x * i.col.r, i.uv0.y * i.col.g, 0.5 * i.col.b, i.col.a);
                    return o;
                }
                """, "main", "vs_5_0");
            byte[] ps = CompileHlsl("""
                struct PSIn { float4 pos : SV_POSITION; float4 outCol : COLOR0; };
                float4 main(PSIn i) : SV_Target { return i.outCol; }
                """, "main", "ps_5_0");

            var verts = CreateFullscreenQuadVertices();
            ShaderPreviewRenderer.PackSplitStreams(verts, out var s0, out _, out _, out bool isExt);
            Assert.False(isExt);

            var attrs = ShaderPreviewRenderer.ExtractVertexAttributes(vs, usesSecondaryUv: true, uiElements: false);
            var pipeMono = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                new ShaderPreviewStage(vs, [], []), new ShaderPreviewStage(ps, [], []), state, attrs, ShaderPreviewRenderer.VertexStride,
                VertexLayout: PreviewVertexLayoutKind.Monolithic240));
            var pipeDepth = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                new ShaderPreviewStage(vs, [], []), new ShaderPreviewStage(ps, [], []), state, attrs, ShaderPreviewRenderer.VertexStride,
                VertexLayout: PreviewVertexLayoutKind.SplitDepth20));

            var vbMono = device.CreateBuffer<ShaderPreviewRenderer.Vertex>(verts, PreviewBufferKind.Vertex);
            var vb0 = device.CreateBuffer<ShaderPreviewRenderer.PositionUv0Vertex>(s0, PreviewBufferKind.Vertex);

            device.ClearBindings();
            device.ClearColor(rtMono, Vector4.Zero);
            device.SetRenderPass(new PreviewRenderPassDesc(rtMono, default, pipeMono, 0, 0, size, size));
            device.SetGeometry(vbMono, ib, ShaderPreviewRenderer.VertexStride, PreviewPrimitiveTopology.TriangleList);
            device.DrawIndexed(6);

            device.ClearBindings();
            device.ClearColor(rtSplit, Vector4.Zero);
            device.SetRenderPass(new PreviewRenderPassDesc(rtSplit, default, pipeDepth, 0, 0, size, size));
            device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            device.SetVertexStreams([
                new GpuVertexStreamBinding(vb0, ShaderPreviewRenderer.PositionUv0VertexStride),
                new GpuVertexStreamBinding(defaultBuf, 0)
            ], ib);
            device.DrawIndexed(6);

            byte[] pxMono = device.ReadPixels(rtMono, size, size, PreviewTextureFormat.Rgba8Unorm);
            byte[] pxSplit = device.ReadPixels(rtSplit, size, size, PreviewTextureFormat.Rgba8Unorm);
            Assert.Equal(0, CountDifferentPixels(pxMono, pxSplit));
        }

        // 3) SplitExtended240 vs Monolithic240 (HDR Color, 4D UV0, UV2, UV7, Skinning Weights + uint4 BoneIndices).
        {
            byte[] vs = CompileHlsl("""
                struct VSIn {
                    float4 pos : POSITION;
                    float3 nrm : NORMAL;
                    float4 tan : TANGENT;
                    float4 col : COLOR0;
                    float4 uv0 : TEXCOORD0;
                    float4 uv2 : TEXCOORD2;
                    float4 uv7 : TEXCOORD7;
                    float4 bw  : BLENDWEIGHT;
                    uint4  bi  : BLENDINDICES;
                };
                struct VSOut { float4 pos : SV_POSITION; float4 outCol : COLOR0; };
                VSOut main(VSIn i) {
                    VSOut o;
                    o.pos = i.pos;
                    float boneTerm = (float)(i.bi.x + i.bi.y) / 16.0;
                    o.outCol = float4(
                        saturate(i.col.r * 0.4 + i.uv0.z * 0.25 + i.uv2.x * 0.2 + i.bw.x * 0.15),
                        saturate(i.col.g * 0.4 + i.uv0.w * 0.25 + i.uv2.y * 0.2 + i.bw.y * 0.15),
                        saturate(i.col.b * 0.4 + i.uv7.x * 0.25 + boneTerm * 0.35),
                        1.0);
                    return o;
                }
                """, "main", "vs_5_0");
            byte[] ps = CompileHlsl("""
                struct PSIn { float4 pos : SV_POSITION; float4 outCol : COLOR0; };
                float4 main(PSIn i) : SV_Target { return i.outCol; }
                """, "main", "ps_5_0");

            var bi0 = new Vector4(BitConverter.Int32BitsToSingle(3), BitConverter.Int32BitsToSingle(1), 0f, 0f);
            var bi1 = new Vector4(BitConverter.Int32BitsToSingle(2), BitConverter.Int32BitsToSingle(5), 0f, 0f);
            var verts = new ShaderPreviewRenderer.Vertex[]
            {
                new(new(-1f, -1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), new(1.6f, 0.25f, 0.5f, 1f),
                    new(0f, 0f, 0.4f, 0.2f), Uv2: new(0.9f, 0.1f, 0f, 0f), Uv7: new(0.6f, 0f, 0f, 0f),
                    BlendWeights: new(0.6f, 0.4f, 0f, 0f), BlendIndices: bi0),
                new(new( 1f, -1f, 0f, 1f), new(0f, 1f, 0f, 0f), new(0f, 1f, 0f, 1f), new(0.3f, 1.4f, 0.7f, 1f),
                    new(1f, 0f, 0.8f, 0.6f), Uv2: new(0.2f, 0.8f, 0f, 0f), Uv7: new(0.2f, 0f, 0f, 0f),
                    BlendWeights: new(0.25f, 0.75f, 0f, 0f), BlendIndices: bi1),
                new(new( 1f,  1f, 0f, 1f), new(1f, 0f, 0f, 0f), new(0f, 0f, 1f, 1f), new(0.5f, 0.5f, 1.8f, 1f),
                    new(1f, 1f, 0.1f, 0.9f), Uv2: new(0.5f, 0.5f, 0f, 0f), Uv7: new(0.9f, 0f, 0f, 0f),
                    BlendWeights: new(0.5f, 0.5f, 0f, 0f), BlendIndices: bi0),
                new(new(-1f,  1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), new(1.1f, 0.9f, 0.2f, 1f),
                    new(0f, 1f, 0.7f, 0.3f), Uv2: new(0.7f, 0.3f, 0f, 0f), Uv7: new(0.4f, 0f, 0f, 0f),
                    BlendWeights: new(0.8f, 0.2f, 0f, 0f), BlendIndices: bi1)
            };
            ShaderPreviewRenderer.PackSplitStreams(verts, out var s0, out var s1, out var s2, out bool isExt);
            Assert.True(isExt);
            Assert.NotNull(s2);

            var attrs = ShaderPreviewRenderer.ExtractVertexAttributes(vs, usesSecondaryUv: true, uiElements: false);
            var pipeMono = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                new ShaderPreviewStage(vs, [], []), new ShaderPreviewStage(ps, [], []), state, attrs, ShaderPreviewRenderer.VertexStride,
                VertexLayout: PreviewVertexLayoutKind.Monolithic240));
            var pipeExt = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                new ShaderPreviewStage(vs, [], []), new ShaderPreviewStage(ps, [], []), state, attrs, ShaderPreviewRenderer.VertexStride,
                VertexLayout: PreviewVertexLayoutKind.SplitExtended240));

            var vbMono = device.CreateBuffer<ShaderPreviewRenderer.Vertex>(verts, PreviewBufferKind.Vertex);
            var vb0 = device.CreateBuffer<ShaderPreviewRenderer.PositionUv0Vertex>(s0, PreviewBufferKind.Vertex);
            var vb1 = device.CreateBuffer<ShaderPreviewRenderer.ShadingVertex>(s1, PreviewBufferKind.Vertex);
            var vb2 = device.CreateBuffer<ShaderPreviewRenderer.ExtendedVertex>(s2!, PreviewBufferKind.Vertex);

            device.ClearBindings();
            device.ClearColor(rtMono, Vector4.Zero);
            device.SetRenderPass(new PreviewRenderPassDesc(rtMono, default, pipeMono, 0, 0, size, size));
            device.SetGeometry(vbMono, ib, ShaderPreviewRenderer.VertexStride, PreviewPrimitiveTopology.TriangleList);
            device.DrawIndexed(6);

            device.ClearBindings();
            device.ClearColor(rtSplit, Vector4.Zero);
            device.SetRenderPass(new PreviewRenderPassDesc(rtSplit, default, pipeExt, 0, 0, size, size));
            device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            device.SetVertexStreams([
                new GpuVertexStreamBinding(vb0, ShaderPreviewRenderer.PositionUv0VertexStride),
                new GpuVertexStreamBinding(vb1, ShaderPreviewRenderer.ShadingVertexStride),
                new GpuVertexStreamBinding(vb2, ShaderPreviewRenderer.ExtendedVertexStride),
                new GpuVertexStreamBinding(defaultBuf, 0)
            ], ib);
            device.DrawIndexed(6);

            byte[] pxMono = device.ReadPixels(rtMono, size, size, PreviewTextureFormat.Rgba8Unorm);
            byte[] pxSplit = device.ReadPixels(rtSplit, size, size, PreviewTextureFormat.Rgba8Unorm);
            Assert.Equal(0, CountDifferentPixels(pxMono, pxSplit));
        }
    }

    [Fact]
    public void SerializedShaderPreview_InstancedStructAndPlainArrays_StayCompactAndExposeExactLayout()
    {
        // 1) Synthetic PlayerParamFormat2020 blob containing:
        //    - SRP struct instanced CB: UnityInstancing_PerDraw0 -> unity_Builtins0Array[511] (144 B/instance)
        //    - Built-in plain array instanced CB: UnityInstancing_BuiltIn -> unity_ObjectToWorldArray[250], unity_WorldToObjectArray[250], unity_LightmapSTArray[250]
        //    - Regular non-instanced CB: $Globals with small non-instanced struct _Spotlight[2]
        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            bw.Write(SerializedShaderPreview.PlayerParamFormat2020);
            bw.Write(3); // groupCount

            // CB 0: UnityInstancing_PerDraw0 (struct array N=511)
            WriteAlignedString(bw, "UnityInstancing_PerDraw0");
            bw.Write(65536); // size
            bw.Write(0);     // paramCount
            bw.Write(1);     // structCount
            WriteAlignedString(bw, "unity_Builtins0Array");
            bw.Write(0);     // structIndex
            bw.Write(511);   // structArraySize
            bw.Write(144);   // structSize
            bw.Write(4);     // memberCount
            // ReadProgramParameter order: Name, Type, Rows, Columns, IsMatrix, ArraySize, Offset.
            // Member 0: unity_ObjectToWorldArray (4x4 matrix @ 0)
            WriteAlignedString(bw, "unity_ObjectToWorldArray");
            bw.Write(0); bw.Write(4); bw.Write(4); bw.Write(1); bw.Write(0); bw.Write(0);
            // Member 1: unity_WorldToObjectArray (4x4 matrix @ 64)
            WriteAlignedString(bw, "unity_WorldToObjectArray");
            bw.Write(0); bw.Write(4); bw.Write(4); bw.Write(1); bw.Write(0); bw.Write(64);
            // Member 2: unity_LODFadeArray (vec4 @ 128)
            WriteAlignedString(bw, "unity_LODFadeArray");
            bw.Write(0); bw.Write(1); bw.Write(4); bw.Write(0); bw.Write(0); bw.Write(128);
            // Member 3: unity_RenderingLayerArray (uint2 @ 136)
            WriteAlignedString(bw, "unity_RenderingLayerArray");
            bw.Write(1); bw.Write(1); bw.Write(2); bw.Write(0); bw.Write(0); bw.Write(136);

            // CB 1: UnityInstancing_BuiltIn (plain matrix & vector arrays N=250)
            WriteAlignedString(bw, "UnityInstancing_BuiltIn");
            bw.Write(36000); // size
            bw.Write(3);     // paramCount
            WriteAlignedString(bw, "unity_ObjectToWorldArray");
            bw.Write(0); bw.Write(4); bw.Write(4); bw.Write(1); bw.Write(250); bw.Write(0);
            WriteAlignedString(bw, "unity_WorldToObjectArray");
            bw.Write(0); bw.Write(4); bw.Write(4); bw.Write(1); bw.Write(250); bw.Write(16000);
            WriteAlignedString(bw, "unity_LightmapSTArray");
            bw.Write(0); bw.Write(1); bw.Write(4); bw.Write(0); bw.Write(250); bw.Write(32000);
            bw.Write(0);     // structCount

            // CB 2: $Globals (non-instanced CB with small 2-element struct)
            WriteAlignedString(bw, "$Globals");
            bw.Write(128);
            bw.Write(0);
            bw.Write(1);
            WriteAlignedString(bw, "_Spotlight");
            bw.Write(16);
            bw.Write(2);
            bw.Write(32);
            bw.Write(1);
            WriteAlignedString(bw, "pos");
            bw.Write(0); bw.Write(1); bw.Write(4); bw.Write(0); bw.Write(0); bw.Write(0);

            // Resource bindings: 3 CBs
            bw.Write(3);
            WriteAlignedString(bw, "UnityInstancing_PerDraw0"); bw.Write(1); bw.Write(0); bw.Write(0);
            WriteAlignedString(bw, "UnityInstancing_BuiltIn"); bw.Write(1); bw.Write(1); bw.Write(0);
            WriteAlignedString(bw, "$Globals"); bw.Write(1); bw.Write(2); bw.Write(0);
        }

        ms.Position = 0;
        using var br = new BinaryReader(ms);
        var parsed = MultiIrShaderExtractor.ParsePlayerParameterBlob(br);

        Assert.Equal(3, parsed.Buffers.Length);

        // Verify SRP struct instancing CB: ONLY 4 params (element [0]), NOT 511 * 4 = 2044!
        var srpCb = parsed.Buffers.Single(b => b.Name == "UnityInstancing_PerDraw0");
        Assert.Equal(4, srpCb.Parameters.Length);
        Assert.Contains(srpCb.Parameters, p => p.Name == "unity_Builtins0Array[0].unity_ObjectToWorldArray" && p.Offset == 0 && p.IsMatrix);
        Assert.Contains(srpCb.Parameters, p => p.Name == "unity_Builtins0Array[0].unity_WorldToObjectArray" && p.Offset == 64 && p.IsMatrix);
        Assert.Contains(srpCb.Parameters, p => p.Name == "unity_Builtins0Array[0].unity_LODFadeArray" && p.Offset == 128);
        Assert.Contains(srpCb.Parameters, p => p.Name == "unity_Builtins0Array[0].unity_RenderingLayerArray" && p.Offset == 136);
        var srpInst = Assert.Single(srpCb.InstancedArrays);
        Assert.Equal("unity_Builtins0Array", srpInst.Name);
        Assert.Equal(0, srpInst.BaseOffset);
        Assert.Equal(144, srpInst.ElementStride);
        Assert.Equal(511, srpInst.MaxInstances);
        Assert.Equal(4, srpInst.Members.Length);
        Assert.Equal("unity_ObjectToWorldArray", srpInst.Members[0].Name);
        Assert.Equal(0, srpInst.Members[0].RelativeOffset);
        Assert.True(srpInst.Members[0].IsMatrix);
        Assert.Equal("unity_WorldToObjectArray", srpInst.Members[1].Name);
        Assert.Equal(64, srpInst.Members[1].RelativeOffset);
        Assert.Equal("unity_LODFadeArray", srpInst.Members[2].Name);
        Assert.Equal(128, srpInst.Members[2].RelativeOffset);
        Assert.Equal("unity_RenderingLayerArray", srpInst.Members[3].Name);
        Assert.Equal(136, srpInst.Members[3].RelativeOffset);

        // Verify Built-in plain array CB: 3 compact entries in InstancedArrays with exact strides 64, 64, 16.
        var builtInCb = parsed.Buffers.Single(b => b.Name == "UnityInstancing_BuiltIn");
        Assert.Equal(3, builtInCb.Parameters.Length);
        Assert.Equal(3, builtInCb.InstancedArrays.Length);
        var o2w = builtInCb.InstancedArrays.Single(a => a.Name == "unity_ObjectToWorldArray");
        Assert.Equal(0, o2w.BaseOffset);
        Assert.Equal(64, o2w.ElementStride);
        Assert.Equal(250, o2w.MaxInstances);
        Assert.Single(o2w.Members);
        var w2o = builtInCb.InstancedArrays.Single(a => a.Name == "unity_WorldToObjectArray");
        Assert.Equal(16000, w2o.BaseOffset);
        Assert.Equal(64, w2o.ElementStride);
        Assert.Equal(250, w2o.MaxInstances);
        var lmSt = builtInCb.InstancedArrays.Single(a => a.Name == "unity_LightmapSTArray");
        Assert.Equal(32000, lmSt.BaseOffset);
        Assert.Equal(16, lmSt.ElementStride);
        Assert.Equal(250, lmSt.MaxInstances);

        // Verify non-instanced CB keeps small struct unfolded and InstancedArrays empty.
        var globalsCb = parsed.Buffers.Single(b => b.Name == "$Globals");
        Assert.Empty(globalsCb.InstancedArrays);
        Assert.Equal(2, globalsCb.Parameters.Length);
        Assert.Equal("_Spotlight[0].pos", globalsCb.Parameters[0].Name);
        Assert.Equal("_Spotlight[1].pos", globalsCb.Parameters[1].Name);

        // Also verify ConstantBufferLayout directly via SerializedShaderPreview.ReadConstantBufferLayout (legacy m_StructParams path).
        var directCb = BuildSyntheticInstancedConstantBuffer(arraySize: 511, structSize: 144);
        var nameTable = new Dictionary<int, string>
        {
            [1] = "UnityInstancing_PerDraw0",
            [2] = "unity_Builtins0Array",
            [3] = "unity_ObjectToWorldArray",
            [4] = "unity_WorldToObjectArray",
            [5] = "unity_LODFadeArray"
        };
        var directLayout = SerializedShaderPreview.ReadConstantBufferLayout(directCb, id => nameTable[id]);
        Assert.Equal(3, directLayout.Parameters.Length); // Only element [0] unfolded, NOT 511 * 3 = 1533!
        var directInst = Assert.Single(directLayout.InstancedArrays!);
        Assert.Equal("unity_Builtins0Array", directInst.Name);
        Assert.Equal(0, directInst.BaseOffset);
        Assert.Equal(144, directInst.ElementStride);
        Assert.Equal(511, directInst.MaxInstances);
        Assert.Equal(3, directInst.Members.Length);
    }

    private static ConstantBuffer BuildSyntheticInstancedConstantBuffer(int arraySize, int structSize)
    {
        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            bw.Write(2);          // m_NameIndex -> unity_Builtins0Array
            bw.Write(0);          // m_Index
            bw.Write(arraySize);  // m_ArraySize
            bw.Write(structSize); // m_StructSize
            bw.Write(1);          // m_VectorParams count
            // VectorParameter: m_NameIndex(5), m_Index(128), m_ArraySize(0), m_Type(0), m_Dim(4), pad(2)
            bw.Write(5); bw.Write(128); bw.Write(0); bw.Write((sbyte)0); bw.Write((sbyte)4); bw.Write((short)0);
            bw.Write(2);          // m_MatrixParams count
            // MatrixParameter: m_NameIndex(3), m_Index(0), m_ArraySize(0), m_Type(0), m_RowCount(4), pad(2)
            bw.Write(3); bw.Write(0); bw.Write(0); bw.Write((sbyte)0); bw.Write((sbyte)4); bw.Write((short)0);
            bw.Write(4); bw.Write(64); bw.Write(0); bw.Write((sbyte)0); bw.Write((sbyte)4); bw.Write((short)0);
        }
        ms.Position = 0;
        using var br = new BinaryReader(ms);
        var structParam = new StructParameter(br);

        var cb = (ConstantBuffer)RuntimeHelpers.GetUninitializedObject(typeof(ConstantBuffer));
        cb.m_NameIndex = 1;
        cb.m_MatrixParams = [];
        cb.m_VectorParams = [];
        cb.m_StructParams = [structParam];
        cb.m_Size = 65536;
        cb.m_IsPartialCB = false;
        return cb;
    }

    [Fact]
    public void SerializedShaderPreview_RealAndSerializedInstancingShader_ProducesCompactInstancedArrayLayout()
    {
        // 1) End-to-end SerializedShaderPreview.Read -> PreparePass on an INSTANCING_ON shader with
        //    real compiled SM5 DXBC + UnityInstancing_PerDraw0 (unity_Builtins0Array[450], 144 B/instance).
        if (OperatingSystem.IsWindows())
        {
            byte[] instancedVs = CompileHlsl("""
                struct BuiltinInst {
                    float4x4 unity_ObjectToWorldArray;
                    float4x4 unity_WorldToObjectArray;
                    float2   unity_LODFadeArray;
                    uint2    unity_RenderingLayerArray;
                };
                cbuffer UnityInstancing_PerDraw0 : register(b0) {
                    BuiltinInst unity_Builtins0Array[450];
                };
                struct VSIn { float3 pos : POSITION; uint instId : SV_InstanceID; };
                struct VSOut { float4 pos : SV_POSITION; };
                VSOut main(VSIn i) {
                    VSOut o;
                    o.pos = mul(unity_Builtins0Array[i.instId].unity_ObjectToWorldArray, float4(i.pos, 1.0));
                    return o;
                }
                """, "main", "vs_5_0");
            byte[] instancedPs = CompileHlsl("""
                struct PSIn { float4 pos : SV_POSITION; };
                float4 main(PSIn i) : SV_Target { return float4(1, 1, 1, 1); }
                """, "main", "ps_5_0");

            Shader instancedShader = BuildSerializedInstancingShader(instancedVs, instancedPs, arraySize: 450, structSize: 144);
            var instReader = ShaderPreviewReader.Read(instancedShader);
            var instPass = instReader.PreparePass(
                instReader.SubShaders[0],
                instReader.SubShaders[0].Passes[0],
                new HashSet<string>(["INSTANCING_ON"], StringComparer.Ordinal),
                instReader.Values);

            Assert.Contains("INSTANCING_ON", instPass.Keywords);
            var instCb = Assert.Single(instPass.Vertex.Buffers);
            Assert.Equal("UnityInstancing_PerDraw0", instCb.Name);
            Assert.Equal(0, instCb.Slot);
            Assert.Equal(3, instCb.Parameters.Length); // Only element [0] unfolded (3 members), NOT 450 * 3 = 1350!
            Assert.Contains(instCb.Parameters, p => p.Name == "unity_Builtins0Array[0].unity_ObjectToWorldArray" && p.Offset == 0 && p.IsMatrix);
            Assert.Contains(instCb.Parameters, p => p.Name == "unity_Builtins0Array[0].unity_WorldToObjectArray" && p.Offset == 64 && p.IsMatrix);
            Assert.Contains(instCb.Parameters, p => p.Name == "unity_Builtins0Array[0].unity_LODFadeArray" && p.Offset == 128);

            var instArr = Assert.Single(instCb.InstancedArrays);
            Assert.Equal("unity_Builtins0Array", instArr.Name);
            Assert.Equal(0, instArr.BaseOffset);
            Assert.Equal(144, instArr.ElementStride);
            Assert.Equal(450, instArr.MaxInstances);
            Assert.Equal(3, instArr.Members.Length);
        }

        // 2) Scan real Unity test fixtures across engine versions; verify any real INSTANCING_ON pass
        //    produces compact element-[0] Parameters and populated InstancedArrays.
        string[] candidateFixtures =
        [
            "6000.5/fixture/StandaloneWindows64/lz4/fixture",
            "6000.5/player-mono/sharedassets0.assets",
            "6000.3/fixture/StandaloneWindows64/lz4/fixture",
            "6000.0/fixture/StandaloneWindows64/lz4/fixture",
            "6000.0/StandaloneWindows64/hdr-terrain",
            "2022.3/fixture/StandaloneWindows64/lz4/fixture",
            "2022.3/player-mono/sharedassets0.assets",
            "2022.3/StandaloneWindows64/hdr-terrain",
            "2021.3/fixture/StandaloneWindows64/lz4/fixture",
            "2021.3/StandaloneWindows64/hdr-terrain",
            "2020.3/fixture/StandaloneWindows64/lz4/fixture",
            "2019.4/fixture/StandaloneWindows64/lz4/fixture",
            "2019.4/StandaloneWindows64/hdr-terrain",
            "2018.4/fixture/StandaloneWindows64/lz4/fixture",
            "2017.4/fixture/StandaloneWindows64/lz4/fixture",
            "7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture"
        ];

        int inspectedShaders = 0;
        int inspectedInstancedPasses = 0;
        int inspectedInstancedCbs = 0;

        foreach (string rel in candidateFixtures)
        {
            string fullPath = UnityFixtureCorpus.File(rel);
            if (!File.Exists(fullPath))
            {
                continue;
            }

            var manager = new AssetsManager();
            try
            {
                manager.LoadFiles(fullPath);
                foreach (var shader in manager.assetsFileList.SelectMany(f => f.Objects).OfType<Shader>())
                {
                    if (shader.m_ParsedForm == null || !shader.platforms.Contains(ShaderCompilerPlatform.D3D11))
                    {
                        continue;
                    }
                    inspectedShaders++;
                    ShaderPreviewReader reader;
                    try
                    {
                        reader = ShaderPreviewReader.Read(shader);
                    }
                    catch
                    {
                        continue;
                    }

                    var parsedSubShaders = shader.m_ParsedForm.m_SubShaders;
                    for (int sIdx = 0; sIdx < reader.SubShaders.Count && sIdx < parsedSubShaders.Length; sIdx++)
                    {
                        var sub = reader.SubShaders[sIdx];
                        var rawPasses = parsedSubShaders[sIdx].m_Passes;
                        for (int pIdx = 0; pIdx < sub.Passes.Count && pIdx < rawPasses.Length; pIdx++)
                        {
                            var passDef = sub.Passes[pIdx];
                            if (!passDef.HasDirect3D11)
                            {
                                continue;
                            }
                            var rawPass = rawPasses[pIdx];
                            var names = rawPass.m_NameIndices.ToDictionary(pair => pair.Value, pair => pair.Key);
                            string ResolveKw(ushort ki) => shader.m_ParsedForm.m_KeywordNames.Length > 0
                                ? shader.m_ParsedForm.m_KeywordNames[ki]
                                : names[ki];

                            // Collect exact keyword combinations from D3D11 vertex variants that contain INSTANCING_ON.
                            var vertexVariants = new List<string[]>();
                            foreach (var sp in rawPass.progVertex.m_SubPrograms)
                            {
                                var kws = sp.m_KeywordIndices.Select(ResolveKw).ToArray();
                                if (kws.Contains("INSTANCING_ON", StringComparer.Ordinal))
                                {
                                    vertexVariants.Add(kws);
                                }
                            }
                            if (rawPass.progVertex.m_PlayerSubPrograms != null)
                            {
                                foreach (var tier in rawPass.progVertex.m_PlayerSubPrograms)
                                {
                                    foreach (var sp in tier)
                                    {
                                        var kws = sp.m_KeywordIndices.Select(ResolveKw).ToArray();
                                        if (kws.Contains("INSTANCING_ON", StringComparer.Ordinal))
                                        {
                                            vertexVariants.Add(kws);
                                        }
                                    }
                                }
                            }

                            foreach (var kws in vertexVariants.Take(2))
                            {
                                LegacyShaderPreviewPass prepared;
                                try
                                {
                                    prepared = reader.PreparePass(sub, passDef,
                                        new HashSet<string>(kws, StringComparer.Ordinal), reader.Values);
                                }
                                catch
                                {
                                    continue;
                                }

                                if (!prepared.Keywords.Contains("INSTANCING_ON"))
                                {
                                    continue;
                                }
                                inspectedInstancedPasses++;

                                foreach (var stage in prepared.Stages)
                                {
                                    foreach (var cb in stage.Buffers)
                                    {
                                        if (!cb.Name.StartsWith("UnityInstancing_", StringComparison.OrdinalIgnoreCase))
                                        {
                                            continue;
                                        }
                                        inspectedInstancedCbs++;
                                        Assert.NotEmpty(cb.InstancedArrays);
                                        Assert.True(cb.Parameters.Length <= 64,
                                            $"Expected compact element-[0] parameters for '{cb.Name}', got {cb.Parameters.Length}.");
                                        foreach (var arr in cb.InstancedArrays)
                                        {
                                            Assert.True(arr.MaxInstances > 1, $"Expected MaxInstances > 1 for '{arr.Name}'.");
                                            Assert.True(arr.ElementStride > 0, $"Expected ElementStride > 0 for '{arr.Name}'.");
                                            Assert.NotEmpty(arr.Members);
                                        }
                                    }
                                }
                                break;
                            }
                        }
                    }
                }
            }
            finally
            {
                manager.Clear();
            }
        }

        _output.WriteLine($"Inspected {inspectedShaders} fixture shaders, {inspectedInstancedPasses} real INSTANCING_ON passes, {inspectedInstancedCbs} UnityInstancing_* CBs.");
        Assert.True(inspectedShaders > 0, "Expected Unity fixture corpus shaders to be scanned.");
    }

    private static Shader BuildSerializedInstancingShader(byte[] vsDxbc, byte[] psDxbc, int arraySize, int structSize)
    {
        byte[] BuildSubProgramEntry(ShaderGpuProgramType gpuType, byte[] dxbc)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            bw.Write(SerializedShaderPreview.PlayerParamFormat2020);
            bw.Write((int)gpuType);
            bw.Write(0); bw.Write(0); bw.Write(0);
            bw.Write(0);
            bw.Write(0);
            var programCode = new byte[6 + dxbc.Length];
            programCode[0] = 1;
            dxbc.CopyTo(programCode.AsSpan(6));
            bw.Write(programCode.Length);
            bw.Write(programCode);
            while ((ms.Position & 3) != 0) bw.Write((byte)0);
            return ms.ToArray();
        }

        byte[] vsEntry = BuildSubProgramEntry(ShaderGpuProgramType.DX11VertexSM50, vsDxbc);
        byte[] psEntry = BuildSubProgramEntry(ShaderGpuProgramType.DX11PixelSM50, psDxbc);

        byte[] rawSegment;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            bw.Write(2); // 2 entries
            int headerBytes = 4 + 2 * 12;
            bw.Write(headerBytes); bw.Write(vsEntry.Length); bw.Write(0);
            bw.Write(headerBytes + vsEntry.Length); bw.Write(psEntry.Length); bw.Write(0);
            bw.Write(vsEntry);
            bw.Write(psEntry);
            rawSegment = ms.ToArray();
        }

        var compressedBuf = new byte[LZ4Codec.MaximumOutputSize(rawSegment.Length)];
        int compressedLen = LZ4Codec.Encode(rawSegment, 0, rawSegment.Length, compressedBuf, 0, compressedBuf.Length);
        byte[] compressed = compressedBuf[..compressedLen];

        var instCb = BuildSyntheticInstancedConstantBuffer(arraySize, structSize);
        var cbBinding = (BufferBinding)RuntimeHelpers.GetUninitializedObject(typeof(BufferBinding));
        cbBinding.m_NameIndex = 1;
        cbBinding.m_Index = 0;

        SerializedSubProgram MakeSub(uint blobIdx, ShaderGpuProgramType gpuType, ConstantBuffer[] cbs, BufferBinding[] bindings)
        {
            var sp = (SerializedSubProgram)RuntimeHelpers.GetUninitializedObject(typeof(SerializedSubProgram));
            sp.m_BlobIndex = blobIdx;
            sp.m_GpuProgramType = gpuType;
            sp.m_ShaderHardwareTier = 0;
            sp.m_KeywordIndices = [0]; // INSTANCING_ON
            sp.m_Parameters = null;
            sp.m_ConstantBuffers = cbs;
            sp.m_ConstantBufferBindings = bindings;
            sp.m_VectorParams = [];
            sp.m_MatrixParams = [];
            sp.m_TextureParams = [];
            sp.m_BufferParams = [];
            sp.m_UAVParams = [];
            sp.m_Samplers = [];
            return sp;
        }

        SerializedProgram MakeProg(SerializedSubProgram[] subs)
        {
            var prog = (SerializedProgram)RuntimeHelpers.GetUninitializedObject(typeof(SerializedProgram));
            prog.m_SubPrograms = subs;
            prog.m_PlayerSubPrograms = [];
            prog.m_ParameterBlobIndices = [];
            prog.m_CommonParameters = null;
            return prog;
        }

        static SerializedShaderFloatValue MakeFloatVal(float v)
        {
            var fv = (SerializedShaderFloatValue)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShaderFloatValue));
            fv.val = v;
            fv.name = string.Empty;
            return fv;
        }

        var rtBlend = (SerializedShaderRTBlendState)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShaderRTBlendState));
        rtBlend.srcBlend = MakeFloatVal(1f);
        rtBlend.destBlend = MakeFloatVal(0f);
        rtBlend.srcBlendAlpha = MakeFloatVal(1f);
        rtBlend.destBlendAlpha = MakeFloatVal(0f);
        rtBlend.blendOp = MakeFloatVal(0f);
        rtBlend.blendOpAlpha = MakeFloatVal(0f);
        rtBlend.colMask = MakeFloatVal(15f);

        var passState = (SerializedShaderState)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShaderState));
        passState.m_Name = "InstancedForward";
        passState.rtBlend = [rtBlend];
        passState.rtSeparateBlend = false;
        passState.zClip = MakeFloatVal(1f);
        passState.zTest = MakeFloatVal(4f);
        passState.zWrite = MakeFloatVal(1f);
        passState.culling = MakeFloatVal(2f);
        passState.offsetFactor = MakeFloatVal(0f);
        passState.offsetUnits = MakeFloatVal(0f);
        passState.alphaToMask = MakeFloatVal(0f);
        passState.stencilRef = MakeFloatVal(0f);
        passState.stencilReadMask = MakeFloatVal(255f);
        passState.stencilWriteMask = MakeFloatVal(255f);
        var stencilOp = (SerializedStencilOp)RuntimeHelpers.GetUninitializedObject(typeof(SerializedStencilOp));
        stencilOp.pass = MakeFloatVal(0f);
        stencilOp.fail = MakeFloatVal(0f);
        stencilOp.zFail = MakeFloatVal(0f);
        stencilOp.comp = MakeFloatVal(8f);
        passState.stencilOp = stencilOp;
        passState.stencilOpFront = stencilOp;
        passState.stencilOpBack = stencilOp;
        passState.m_Tags = (SerializedTagMap)RuntimeHelpers.GetUninitializedObject(typeof(SerializedTagMap));
        passState.m_Tags.tags = [new KeyValuePair<string, string>("LightMode", "ForwardBase")];

        var emptyProg = MakeProg([]);
        var pass = (SerializedPass)RuntimeHelpers.GetUninitializedObject(typeof(SerializedPass));
        pass.m_Type = PassType.Normal;
        pass.m_State = passState;
        pass.m_Tags = passState.m_Tags;
        pass.m_NameIndices =
        [
            new KeyValuePair<string, int>("UnityInstancing_PerDraw0", 1),
            new KeyValuePair<string, int>("unity_Builtins0Array", 2),
            new KeyValuePair<string, int>("unity_ObjectToWorldArray", 3),
            new KeyValuePair<string, int>("unity_WorldToObjectArray", 4),
            new KeyValuePair<string, int>("unity_LODFadeArray", 5)
        ];
        pass.progVertex = MakeProg([MakeSub(0, ShaderGpuProgramType.DX11VertexSM50, [instCb], [cbBinding])]);
        pass.progFragment = MakeProg([MakeSub(1, ShaderGpuProgramType.DX11PixelSM50, [], [])]);
        pass.progGeometry = emptyProg;
        pass.progHull = emptyProg;
        pass.progDomain = emptyProg;

        var subShader = (SerializedSubShader)RuntimeHelpers.GetUninitializedObject(typeof(SerializedSubShader));
        subShader.m_Tags = (SerializedTagMap)RuntimeHelpers.GetUninitializedObject(typeof(SerializedTagMap));
        subShader.m_Tags.tags = [];
        subShader.m_Passes = [pass];

        var form = (SerializedShader)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShader));
        form.m_Name = "Synthetic/InstancedLit";
        form.m_PropInfo = (SerializedProperties)RuntimeHelpers.GetUninitializedObject(typeof(SerializedProperties));
        form.m_PropInfo.m_Props = [];
        form.m_SubShaders = [subShader];
        form.m_KeywordNames = ["INSTANCING_ON"];
        form.m_Dependencies = [];
        form.m_FallbackName = string.Empty;

        var shader = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
        shader.version = [2022, 3, 0, 1];
        shader.m_ParsedForm = form;
        shader.platforms = [ShaderCompilerPlatform.D3D11];
        shader.offsets = [[0u]];
        shader.compressedLengths = [[(uint)compressed.Length]];
        shader.decompressedLengths = [[(uint)rawSegment.Length]];
        shader.compressedBlob = compressed;
        return shader;
    }

    private static ShaderPreviewRenderer.Vertex[] CreateFullscreenQuadVertices() =>
    [
        new(new(-1f, -1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), Vector4.One, new(0f, 0f, 0f, 0f), BlendWeights: Vector4.UnitX),
        new(new( 1f, -1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), Vector4.One, new(1f, 0f, 0f, 0f), BlendWeights: Vector4.UnitX),
        new(new( 1f,  1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), Vector4.One, new(1f, 1f, 0f, 0f), BlendWeights: Vector4.UnitX),
        new(new(-1f,  1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), Vector4.One, new(0f, 1f, 0f, 0f), BlendWeights: Vector4.UnitX)
    ];

    private static int CountDifferentPixels(byte[] a, byte[] b)
    {
        Assert.Equal(a.Length, b.Length);
        int diff = 0;
        for (int i = 0; i < a.Length; i += 4)
        {
            if (a[i] != b[i] || a[i + 1] != b[i + 1] || a[i + 2] != b[i + 2] || a[i + 3] != b[i + 3])
            {
                diff++;
            }
        }
        return diff;
    }

    private static void AssertPixel(byte[] pixels, int width, int x, int y, byte r, byte g, byte b, byte a)
    {
        int idx = (y * width + x) * 4;
        Assert.Equal(r, pixels[idx + 0]);
        Assert.Equal(g, pixels[idx + 1]);
        Assert.Equal(b, pixels[idx + 2]);
        Assert.Equal(a, pixels[idx + 3]);
    }

    private static void WriteAlignedString(BinaryWriter bw, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        bw.Write(bytes.Length);
        bw.Write(bytes);
        int pad = (4 - (bytes.Length & 3)) & 3;
        for (int i = 0; i < pad; i++)
        {
            bw.Write((byte)0);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint BlobGetBufferPointerDelegate(nint blob);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nuint BlobGetBufferSizeDelegate(nint blob);

    [DllImport("d3dcompiler_47.dll", CallingConvention = CallingConvention.Winapi)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int D3DCompile(
        byte[] pSrcData,
        nuint srcDataSize,
        [MarshalAs(UnmanagedType.LPStr)] string? pSourceName,
        nint pDefines,
        nint pInclude,
        [MarshalAs(UnmanagedType.LPStr)] string pEntrypoint,
        [MarshalAs(UnmanagedType.LPStr)] string pTarget,
        uint flags1,
        uint flags2,
        out nint ppCode,
        out nint ppErrorMsgs);

    private static byte[] CompileHlsl(string source, string entryPoint, string target)
    {
        byte[] srcBytes = Encoding.UTF8.GetBytes(source);
        nint codeBlob = 0;
        nint errBlob = 0;
        try
        {
            int hr = D3DCompile(srcBytes, (nuint)srcBytes.Length, "gpu_opt_test.hlsl", 0, 0, entryPoint, target, 1u << 15, 0, out codeBlob, out errBlob);
            if (hr < 0 || codeBlob == 0)
            {
                string err = errBlob != 0 ? Encoding.UTF8.GetString(ReadBlobBytes(errBlob)) : $"HRESULT 0x{hr:X8}";
                throw new InvalidOperationException($"HLSL compile failed ({target}/{entryPoint}): {err}");
            }
            return ReadBlobBytes(codeBlob);
        }
        finally
        {
            if (errBlob != 0) Marshal.Release(errBlob);
            if (codeBlob != 0) Marshal.Release(codeBlob);
        }
    }

    private static byte[] ReadBlobBytes(nint blob)
    {
        nint vtbl = Marshal.ReadIntPtr(blob);
        var getPtr = Marshal.GetDelegateForFunctionPointer<BlobGetBufferPointerDelegate>(Marshal.ReadIntPtr(vtbl, 3 * nint.Size));
        var getSize = Marshal.GetDelegateForFunctionPointer<BlobGetBufferSizeDelegate>(Marshal.ReadIntPtr(vtbl, 4 * nint.Size));
        nint data = getPtr(blob);
        int len = checked((int)getSize(blob));
        var result = new byte[len];
        Marshal.Copy(data, result, 0, len);
        return result;
    }
}
