#nullable enable
using System;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services;
using Xunit;

namespace AssetStudio.Tests;

using Vector4 = System.Numerics.Vector4;

public sealed class D3D11BackendOptimizationTests
{
    private static bool IsD3D11Available() =>
        OperatingSystem.IsWindows() && D3D11PreviewDevice.IsSupportedOnCurrentHost();

    [Fact]
    public void ClearBindings_PreservesPipelineSamplersAndUnrelatedSrvs_WhileClearingOmAndUavHazards()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        using var device = new D3D11PreviewDevice();
        byte[] vsCode = CompileHlsl("""
            struct VSIn { float3 pos : POSITION; float2 uv : TEXCOORD0; };
            struct VSOut { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };
            VSOut main(VSIn i) { VSOut o; o.pos = float4(i.pos, 1.0); o.uv = i.uv; return o; }
            """, "main", "vs_5_0");
        byte[] psCode = CompileHlsl("""
            Texture2D tex0 : register(t0);
            SamplerState smp0 : register(s0);
            struct PSIn { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };
            float4 main(PSIn i) : SV_Target { return tex0.Sample(smp0, i.uv); }
            """, "main", "ps_5_0");

        var attrs = ShaderPreviewRenderer.ExtractVertexAttributes(vsCode, usesSecondaryUv: false, uiElements: false);
        var pipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
            Vertex: new ShaderPreviewStage(vsCode, [], []),
            Fragment: new ShaderPreviewStage(psCode, [], []),
            State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Always },
            VertexAttributes: attrs,
            VertexStride: ShaderPreviewRenderer.VertexStride));

        var rtA = device.CreateTexture(new PreviewTextureDesc(16, 16, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource));
        var rtB = device.CreateTexture(new PreviewTextureDesc(16, 16, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource));
        var solidPixels = new byte[4 * 4 * 4];
        for (int i = 0; i < solidPixels.Length; i += 4)
        {
            solidPixels[i + 0] = 64;
            solidPixels[i + 1] = 192;
            solidPixels[i + 2] = 32;
            solidPixels[i + 3] = 255;
        }
        var tex = device.CreateTexture(
            new PreviewTextureDesc(4, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource),
            solidPixels,
            [new PreviewTextureSubresource(0, solidPixels.Length, 16, solidPixels.Length)]);
        var smp = device.CreateSampler(new PreviewSamplerDesc(1, 1));
        var vb = device.CreateBuffer<ShaderPreviewRenderer.Vertex>(CreateFullscreenQuadVertices(), PreviewBufferKind.Vertex);
        var ib = device.CreateBuffer<uint>([0, 1, 2, 0, 2, 3], PreviewBufferKind.Index);

        // Pass 1: Render tex into rtA.
        device.ClearColor(rtA, Vector4.Zero);
        device.ClearColor(rtB, Vector4.Zero);
        device.ResetShadowStats();

        device.SetRenderPass(new PreviewRenderPassDesc(rtA, default, pipeline, 0, 0, 16, 16));
        device.SetGeometry(vb, ib, ShaderPreviewRenderer.VertexStride, PreviewPrimitiveTopology.TriangleList);
        device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, tex);
        device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, smp);
        device.DrawIndexed(6);

        var statsAfterPass1 = device.ShadowStats;
        Assert.Equal(1, statsAfterPass1.IaSetInputLayoutCalls);
        Assert.Equal(2, statsAfterPass1.SetShaderCalls);
        Assert.Equal(1, statsAfterPass1.OmSetBlendStateCalls);
        Assert.Equal(1, statsAfterPass1.OmSetDepthStencilStateCalls);
        Assert.Equal(1, statsAfterPass1.RsSetStateCalls);
        Assert.Equal(1, statsAfterPass1.SetSamplerCalls);

        // ClearBindings unbinds rtA from OM so rtA can be sampled in Pass 2, WITHOUT tearing down shaders/states/samplers!
        device.ClearBindings();

        device.SetRenderPass(new PreviewRenderPassDesc(rtB, default, pipeline, 0, 0, 16, 16));
        device.SetGeometry(vb, ib, ShaderPreviewRenderer.VertexStride, PreviewPrimitiveTopology.TriangleList);
        device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, rtA);
        device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, smp);
        device.DrawIndexed(6);

        var statsAfterPass2 = device.ShadowStats;
        Assert.Equal(statsAfterPass1.IaSetInputLayoutCalls, statsAfterPass2.IaSetInputLayoutCalls);
        Assert.Equal(statsAfterPass1.SetShaderCalls, statsAfterPass2.SetShaderCalls);
        Assert.Equal(statsAfterPass1.OmSetBlendStateCalls, statsAfterPass2.OmSetBlendStateCalls);
        Assert.Equal(statsAfterPass1.OmSetDepthStencilStateCalls, statsAfterPass2.OmSetDepthStencilStateCalls);
        Assert.Equal(statsAfterPass1.RsSetStateCalls, statsAfterPass2.RsSetStateCalls);
        Assert.Equal(statsAfterPass1.RsSetViewportsCalls, statsAfterPass2.RsSetViewportsCalls);
        Assert.Equal(statsAfterPass1.IaSetVertexBuffersCalls, statsAfterPass2.IaSetVertexBuffersCalls);
        Assert.Equal(statsAfterPass1.IaSetIndexBufferCalls, statsAfterPass2.IaSetIndexBufferCalls);
        Assert.Equal(statsAfterPass1.IaSetTopologyCalls, statsAfterPass2.IaSetTopologyCalls);
        Assert.Equal(statsAfterPass1.SetSamplerCalls, statsAfterPass2.SetSamplerCalls);

        // Verify rtB actually sampled rtA cleanly (no RTV/SRV hazard corruption).
        byte[] pixels = device.ReadPixels(rtB, 16, 16, PreviewTextureFormat.Rgba8Unorm);
        int center = (8 * 16 + 8) * 4;
        Assert.Equal(64, pixels[center + 0]);
        Assert.Equal(192, pixels[center + 1]);
        Assert.Equal(32, pixels[center + 2]);
        Assert.Equal(255, pixels[center + 3]);
    }

    [Fact]
    public void ShaderAndInputLayoutDeduplication_SharesComPointersAndRefCountsCleanly()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        using var device = new D3D11PreviewDevice();
        byte[] vsCode = CompileHlsl("""
            struct VSIn { float3 pos : POSITION; };
            struct VSOut { float4 pos : SV_POSITION; };
            VSOut main(VSIn i) { VSOut o; o.pos = float4(i.pos, 1.0); return o; }
            """, "main", "vs_5_0");
        byte[] psCodeA = CompileHlsl("""
            float4 main(float4 pos : SV_POSITION) : SV_Target { return float4(1, 0, 0, 1); }
            """, "main", "ps_5_0");
        byte[] psCodeB = CompileHlsl("""
            float4 main(float4 pos : SV_POSITION) : SV_Target { return float4(0, 1, 0, 1); }
            """, "main", "ps_5_0");

        var attrs = ShaderPreviewRenderer.ExtractVertexAttributes(vsCode, usesSecondaryUv: false, uiElements: false);
        var stateBack = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Always };
        var stateFront = new ShaderPreviewState { Cull = ShaderPreviewCull.Front, ZWrite = false, ZTest = ShaderPreviewDepth.Always };

        var pipe1 = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
            new ShaderPreviewStage(vsCode, [], []),
            new ShaderPreviewStage(psCodeA, [], []),
            stateBack, attrs, ShaderPreviewRenderer.VertexStride));
        var pipe2 = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
            new ShaderPreviewStage(vsCode, [], []),
            new ShaderPreviewStage(psCodeA, [], []),
            stateFront, attrs, ShaderPreviewRenderer.VertexStride));
        var pipe3 = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
            new ShaderPreviewStage(vsCode, [], []),
            new ShaderPreviewStage(psCodeB, [], []),
            stateBack, attrs, ShaderPreviewRenderer.VertexStride));

        // 1 unique VS + 2 unique PS = 3 cached shaders; 1 unique InputLayout.
        Assert.Equal(3, device.CachedShaderCount);
        Assert.Equal(1, device.CachedInputLayoutCount);

        var rt = device.CreateTexture(new PreviewTextureDesc(16, 16, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        var vb = device.CreateBuffer<ShaderPreviewRenderer.Vertex>(CreateFullscreenQuadVertices(), PreviewBufferKind.Vertex);
        var ib = device.CreateBuffer<uint>([0, 1, 2, 0, 2, 3], PreviewBufferKind.Index);

        device.ResetShadowStats();
        device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipe1, 0, 0, 16, 16));
        Assert.Equal(1, device.ShadowStats.IaSetInputLayoutCalls);
        Assert.Equal(2, device.ShadowStats.SetShaderCalls);

        // Switching pipe1 -> pipe2 (different cull, SAME VS + PS + InputLayout) skips VS, PS, AND InputLayout!
        device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipe2, 0, 0, 16, 16));
        Assert.Equal(1, device.ShadowStats.IaSetInputLayoutCalls);
        Assert.Equal(2, device.ShadowStats.SetShaderCalls);
        Assert.Equal(2, device.ShadowStats.RsSetStateCalls);

        // Switching pipe2 -> pipe3 (SAME VS + InputLayout, different PS) binds ONLY PS!
        device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipe3, 0, 0, 16, 16));
        Assert.Equal(1, device.ShadowStats.IaSetInputLayoutCalls);
        Assert.Equal(3, device.ShadowStats.SetShaderCalls);

        // Destroying pipe1 must keep shared VS/PS/InputLayout alive for pipe2 & pipe3.
        device.DestroyGraphicsPipeline(pipe1);
        Assert.Equal(3, device.CachedShaderCount);
        Assert.Equal(1, device.CachedInputLayoutCount);

        device.ClearColor(rt, Vector4.Zero);
        device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipe3, 0, 0, 16, 16));
        device.SetGeometry(vb, ib, ShaderPreviewRenderer.VertexStride, PreviewPrimitiveTopology.TriangleList);
        device.DrawIndexed(6);
        byte[] greenPixels = device.ReadPixels(rt, 16, 16, PreviewTextureFormat.Rgba8Unorm);
        int c = (8 * 16 + 8) * 4;
        Assert.Equal(0, greenPixels[c + 0]);
        Assert.Equal(255, greenPixels[c + 1]);
        Assert.Equal(0, greenPixels[c + 2]);

        // Destroying remaining pipelines evicts cache entries cleanly to 0.
        device.DestroyGraphicsPipeline(pipe2);
        Assert.Equal(2, device.CachedShaderCount); // psCodeA evicted, vsCode + psCodeB remain
        device.DestroyGraphicsPipeline(pipe3);
        Assert.Equal(0, device.CachedShaderCount);
        Assert.Equal(0, device.CachedInputLayoutCount);
    }

    [Fact]
    public void SetSamplers_BatchesContiguousSpanIntoSingleComCall_AndSkipsUnchanged()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        using var device = new D3D11PreviewDevice();
        var s0 = device.CreateSampler(new PreviewSamplerDesc(0, 0));
        var s1 = device.CreateSampler(new PreviewSamplerDesc(1, 1));
        var s2 = device.CreateSampler(new PreviewSamplerDesc(2, 0));
        var s3 = device.CreateSampler(new PreviewSamplerDesc(1, 0));

        device.ResetShadowStats();

        ReadOnlySpan<GpuSamplerHandle> batch = [s0, s1, s2, s3];
        device.SetSamplers(ShaderPreviewProgramKind.Pixel, 0, batch);
        Assert.Equal(1, device.ShadowStats.SetSamplerCalls);

        // Identical span must be completely shadowed (0 additional calls).
        device.SetSamplers(ShaderPreviewProgramKind.Pixel, 0, batch);
        Assert.Equal(1, device.ShadowStats.SetSamplerCalls);

        // Changing a single middle element triggers exactly 1 call (only the dirty subrange).
        ReadOnlySpan<GpuSamplerHandle> updated = [s0, s3, s2, s3];
        device.SetSamplers(ShaderPreviewProgramKind.Pixel, 0, updated);
        Assert.Equal(2, device.ShadowStats.SetSamplerCalls);

        // Subsequent SetSampler on unchanged slot 2 is shadowed.
        device.SetSampler(ShaderPreviewProgramKind.Pixel, 2, s2);
        Assert.Equal(2, device.ShadowStats.SetSamplerCalls);
    }

    [Fact]
    public void TargetedSrvHazardTracking_InvalidatesOnlyConflictingUavResourceAndMip()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        using var device = new D3D11PreviewDevice();
        var texA = device.CreateTexture(new PreviewTextureDesc(16, 16, PreviewTextureFormat.R32Float,
            PreviewTextureUsage.ShaderResource | PreviewTextureUsage.UnorderedAccess, MipLevels: 3));
        var texB = device.CreateTexture(new PreviewTextureDesc(16, 16, PreviewTextureFormat.R32Float,
            PreviewTextureUsage.ShaderResource | PreviewTextureUsage.UnorderedAccess, MipLevels: 1));

        device.ResetShadowStats();

        // Bind texA mip 0 on slot 0 and texB on slot 1.
        device.SetTextureMip(ShaderPreviewProgramKind.Compute, 0, texA, 0);
        device.SetTexture(ShaderPreviewProgramKind.Compute, 1, texB);
        Assert.Equal(2, device.ShadowStats.SetShaderResourceCalls);

        // Bind texA mip 1 as UAV -> different mip of texA; neither slot 0 (mip 0) nor slot 1 (texB) conflicts!
        device.SetComputeOutputMip(0, texA, 1);
        device.SetTextureMip(ShaderPreviewProgramKind.Compute, 0, texA, 0);
        device.SetTexture(ShaderPreviewProgramKind.Compute, 1, texB);
        Assert.Equal(2, device.ShadowStats.SetShaderResourceCalls);

        // Now bind texA mip 0 as UAV -> MUST invalidate slot 0 (texA mip 0), while keeping slot 1 (texB) cached!
        device.SetComputeOutputMip(0, texA, 0);
        device.SetTexture(ShaderPreviewProgramKind.Compute, 1, texB);
        Assert.Equal(2, device.ShadowStats.SetShaderResourceCalls);

        device.SetTextureMip(ShaderPreviewProgramKind.Compute, 0, texA, 0);
        Assert.Equal(3, device.ShadowStats.SetShaderResourceCalls);
    }

    [Fact]
    public void IndirectArgumentsUpload_UsesDynamicStagingCopy_AndRendersExactFullAndRangeUpdates()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        using var device = new D3D11PreviewDevice();
        byte[] vsCode = CompileHlsl("""
            struct VSIn { float3 pos : POSITION; };
            struct VSOut { float4 pos : SV_POSITION; };
            VSOut main(VSIn i) { VSOut o; o.pos = float4(i.pos, 1.0); return o; }
            """, "main", "vs_5_0");
        byte[] psCode = CompileHlsl("""
            float4 main(float4 pos : SV_POSITION) : SV_Target { return float4(0.25, 0.5, 1.0, 1.0); }
            """, "main", "ps_5_0");

        var attrs = ShaderPreviewRenderer.ExtractVertexAttributes(vsCode, usesSecondaryUv: false, uiElements: false);
        var pipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
            new ShaderPreviewStage(vsCode, [], []),
            new ShaderPreviewStage(psCode, [], []),
            new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Always },
            attrs, ShaderPreviewRenderer.VertexStride));

        var rt = device.CreateTexture(new PreviewTextureDesc(32, 16, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        var vb = device.CreateBuffer<ShaderPreviewRenderer.Vertex>(CreateFullscreenQuadVertices(), PreviewBufferKind.Vertex);
        var ib = device.CreateBuffer<uint>([0, 1, 2, 0, 2, 3], PreviewBufferKind.Index);
        var indirectArgs = device.CreateIndirectArgumentsBuffer(drawCount: 2);

        device.ResetShadowStats();

        // Command 0: draw 1 quad; Command 1: 0 instances (skipped).
        device.UpdateIndirectArgumentsBuffer(indirectArgs, [6u, 1u, 0u, 0u, 0u, 6u, 0u, 0u, 0u, 0u]);
        Assert.Equal(1, device.ShadowStats.IndirectStagingCopies);

        // Update only command 1 via range update to enable drawing 1 instance.
        device.UpdateIndirectArgumentsBufferRange(indirectArgs, commandOffset: 1, [6u, 1u, 0u, 0u, 0u]);
        Assert.Equal(2, device.ShadowStats.IndirectStagingCopies);

        device.ClearColor(rt, Vector4.Zero);
        device.SetGeometry(vb, ib, ShaderPreviewRenderer.VertexStride, PreviewPrimitiveTopology.TriangleList);

        // Left half uses command 0 (byte offset 0), right half uses command 1 (byte offset 20).
        device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipeline, 0, 0, 16, 16));
        device.DrawIndexedInstancedIndirect(indirectArgs, byteOffset: 0);
        device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipeline, 16, 0, 16, 16));
        device.DrawIndexedInstancedIndirect(indirectArgs, byteOffset: 20);

        byte[] pixels = device.ReadPixels(rt, 32, 16, PreviewTextureFormat.Rgba8Unorm);
        int left = (8 * 32 + 8) * 4;
        int right = (8 * 32 + 24) * 4;
        Assert.Equal(64, pixels[left + 0]);
        Assert.Equal(128, pixels[left + 1]);
        Assert.Equal(255, pixels[left + 2]);
        Assert.Equal(64, pixels[right + 0]);
        Assert.Equal(128, pixels[right + 1]);
        Assert.Equal(255, pixels[right + 2]);

        // Destroying all indirect buffers releases the internal upload ring and returns tracked GPU bytes cleanly.
        device.DestroyIndirectArgumentsBuffer(indirectArgs);
        device.DestroyBuffer(vb);
        device.DestroyBuffer(ib);
        device.DestroyTexture(rt);
        device.DestroyGraphicsPipeline(pipeline);
        device.ReleaseReadback();
        Assert.Equal(0L, device.TrackedGpuMemoryBytes);
    }

    [Fact]
    public void SingleThreadedOptIn_CreatesWorkingDeviceAndPreservesDefaultFalse()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        using var defaultDevice = new D3D11PreviewDevice();
        Assert.False(defaultDevice.IsSingleThreaded);

        using var stDevice = new D3D11PreviewDevice(preferredAdapterLuid: null, singleThreaded: true);
        Assert.True(stDevice.IsSingleThreaded);

        var rt = stDevice.CreateTexture(new PreviewTextureDesc(16, 16, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        stDevice.ClearColor(rt, new Vector4(0.5f, 0.25f, 0.75f, 1f));
        byte[] pixels = stDevice.ReadPixels(rt, 16, 16, PreviewTextureFormat.Rgba8Unorm);
        Assert.InRange(pixels[0], 127, 128);
        Assert.InRange(pixels[1], 63, 64);
        Assert.InRange(pixels[2], 191, 192);
        Assert.Equal(255, pixels[3]);
    }

    [Fact]
    public void SplitStagingReadback_PreservesExactPixelParityForLargeTarget()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        // 512x512 RGBA8 = 1 MB -> exercises the split-copy path in ReadPixelsInto.
        const int width = 512;
        const int height = 512;
        using var device = new D3D11PreviewDevice();
        var rt = device.CreateTexture(new PreviewTextureDesc(width, height, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        device.ClearColor(rt, new Vector4(0.2f, 0.4f, 0.8f, 1f));

        byte[] allocated = device.ReadPixels(rt, width, height, PreviewTextureFormat.Rgba8Unorm);
        byte[] into = new byte[width * height * 4];
        device.ReadPixelsInto(rt, width, height, PreviewTextureFormat.Rgba8Unorm, into);

        Assert.Equal(allocated, into);
    }

    [Fact]
    public void ClearBindings_UnbindsIncompatibleStaleSrvsAndAcceptsDepthSampleCmp_OnWarp()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        long? warpLuid = TryFindWarpAdapterLuid();
        using var device = warpLuid.HasValue
            ? new D3D11PreviewDevice(warpLuid.Value)
            : new D3D11PreviewDevice();

        byte[] vsCode = CompileHlsl("""
            struct VSIn { float3 pos : POSITION; float2 uv : TEXCOORD0; };
            struct VSOut { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };
            VSOut main(VSIn i) { VSOut o; o.pos = float4(i.pos, 1.0); o.uv = i.uv; return o; }
            """, "main", "vs_5_0");
        byte[] psPass1Code = CompileHlsl("""
            TextureCube cube5 : register(t5);
            Texture2D tex6 : register(t6);
            Texture2D hdr9 : register(t9);
            Texture3D vol16 : register(t16);
            TextureCube cube37 : register(t37);
            SamplerState smp0 : register(s0);
            struct PSIn { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };
            float4 main(PSIn i) : SV_Target
            {
                return cube5.SampleLevel(smp0, float3(0, 0, 1), 0)
                    + tex6.SampleLevel(smp0, i.uv, 0)
                    + hdr9.SampleLevel(smp0, i.uv, 0)
                    + vol16.SampleLevel(smp0, float3(i.uv, 0.5), 0)
                    + cube37.SampleLevel(smp0, float3(0, 0, 1), 0);
            }
            """, "main", "ps_5_0");
        byte[] psPass2Code = CompileHlsl("""
            cbuffer Params : register(b0) { uint4 flags; };
            Texture2D tex5 : register(t5);
            StructuredBuffer<float4> buf6 : register(t6);
            Texture2D shadow9 : register(t9);
            StructuredBuffer<float4> buf16 : register(t16);
            Texture2D tex37 : register(t37);
            SamplerState smp0 : register(s0);
            SamplerComparisonState cmpSmp : register(s1);
            struct PSIn { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };
            float4 main(PSIn i) : SV_Target
            {
                if (flags.x != 0)
                {
                    float r = tex5.SampleLevel(smp0, i.uv, 0).r * tex37.SampleLevel(smp0, i.uv, 0).r;
                    float g = shadow9.SampleCmpLevelZero(cmpSmp, i.uv, 0.5);
                    float b = buf6[0].z;
                    float a = buf16[0].w;
                    return float4(r, g, b, a);
                }
                return float4(0.25, 0.75, 0.5, 1.0);
            }
            """, "main", "ps_5_0");

        var attrs = ShaderPreviewRenderer.ExtractVertexAttributes(vsCode, usesSecondaryUv: false, uiElements: false);
        var state = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Always };
        var pipe1 = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
            new ShaderPreviewStage(vsCode, [], []),
            new ShaderPreviewStage(psPass1Code, [], []),
            state, attrs, ShaderPreviewRenderer.VertexStride));
        var pipe2 = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
            new ShaderPreviewStage(vsCode, [], []),
            new ShaderPreviewStage(psPass2Code, [], []),
            state, attrs, ShaderPreviewRenderer.VertexStride));

        var rt = device.CreateTexture(new PreviewTextureDesc(16, 16, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        byte[] cubePixels = new byte[6 * 4];
        PreviewTextureSubresource[] cubeSubs =
        [
            new(0, 4, 4, 4), new(4, 4, 4, 4), new(8, 4, 4, 4),
            new(12, 4, 4, 4), new(16, 4, 4, 4), new(20, 4, 4, 4)
        ];
        var cubeTex = device.CreateTexture(
            new PreviewTextureDesc(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource,
                Dimension: ShaderPreviewTextureDimension.Cube, MipLevels: 1, ArraySize: 6),
            cubePixels, cubeSubs);
        byte[] redPixel = [255, 0, 0, 255];
        var tex2d = device.CreateTexture(
            new PreviewTextureDesc(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource),
            redPixel, [new PreviewTextureSubresource(0, 4, 4, 4)]);
        byte[] hdrPixels = new byte[2 * 2 * 8];
        var hdr2d = device.CreateTexture(
            new PreviewTextureDesc(2, 2, PreviewTextureFormat.Rgba16Float, PreviewTextureUsage.ShaderResource),
            hdrPixels, [new PreviewTextureSubresource(0, hdrPixels.Length, 16, hdrPixels.Length)]);
        byte[] volPixels = new byte[2 * 2 * 2 * 4];
        var vol3d = device.CreateTexture(
            new PreviewTextureDesc(2, 2, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource,
                Dimension: ShaderPreviewTextureDimension.Texture3D, Depth: 2),
            volPixels, [new PreviewTextureSubresource(0, volPixels.Length, 8, 16)]);
        var depthStencil = device.CreateTexture(
            new PreviewTextureDesc(4, 4, PreviewTextureFormat.Depth32Float,
                PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource,
                IncludeStencil: true));
        device.ClearDepth(depthStencil, 1f, clearStencil: true);

        var sb = device.CreateBuffer<Vector4>([new(0.1f, 0.2f, 1f, 1f)],
            PreviewBufferKind.StructuredShaderResource, structured: true);
        var cb = device.CreateBuffer<uint>([0u, 0u, 0u, 0u], PreviewBufferKind.Constant, mutable: true);
        var smp = device.CreateSampler(new PreviewSamplerDesc(1, 1));
        var cmpSmp = device.CreateSampler(new PreviewSamplerDesc(1, 1, Comparison: true, ComparisonFunc: ShaderPreviewDepth.LEqual));
        var vb = device.CreateBuffer<ShaderPreviewRenderer.Vertex>(CreateFullscreenQuadVertices(), PreviewBufferKind.Vertex);
        var ib = device.CreateBuffer<uint>([0, 1, 2, 0, 2, 3], PreviewBufferKind.Index);

        device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipe1, 0, 0, 16, 16));
        device.SetGeometry(vb, ib, ShaderPreviewRenderer.VertexStride, PreviewPrimitiveTopology.TriangleList);
        device.SetTexture(ShaderPreviewProgramKind.Pixel, 5, cubeTex);
        device.SetTexture(ShaderPreviewProgramKind.Pixel, 6, tex2d);
        device.SetTexture(ShaderPreviewProgramKind.Pixel, 9, hdr2d);
        device.SetTexture(ShaderPreviewProgramKind.Pixel, 16, vol3d);
        device.SetTexture(ShaderPreviewProgramKind.Pixel, 37, cubeTex);
        device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, smp);
        device.DrawIndexed(6);

        device.ClearBindings();
        device.ClearColor(rt, Vector4.Zero);
        device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipe2, 0, 0, 16, 16));
        device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, cb);
        device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, cmpSmp);
        device.DrawIndexed(6);

        byte[] pass2Pixels = device.ReadPixels(rt, 16, 16, PreviewTextureFormat.Rgba8Unorm);
        int center = (8 * 16 + 8) * 4;
        Assert.InRange(pass2Pixels[center + 0], 62, 66);
        Assert.InRange(pass2Pixels[center + 1], 189, 193);
        Assert.InRange(pass2Pixels[center + 2], 126, 130);
        Assert.Equal(255, pass2Pixels[center + 3]);

        var probe = device.CreateBuffer<Vector4>([Vector4.One], PreviewBufferKind.Constant);
        Assert.True(probe.IsValid);
        device.DestroyBuffer(probe);

        device.ClearBindings();
        device.UpdateBuffer<uint>(cb, [1u, 0u, 0u, 0u]);
        device.ClearColor(rt, Vector4.Zero);
        device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipe2, 0, 0, 16, 16));
        device.SetTexture(ShaderPreviewProgramKind.Pixel, 5, tex2d);
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, 6, sb);
        device.SetTexture(ShaderPreviewProgramKind.Pixel, 9, depthStencil);
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, 16, sb);
        device.SetTexture(ShaderPreviewProgramKind.Pixel, 37, tex2d);
        device.DrawIndexed(6);

        byte[] pass3Pixels = device.ReadPixels(rt, 16, 16, PreviewTextureFormat.Rgba8Unorm);
        Assert.InRange(pass3Pixels[center + 0], 250, 255);
        Assert.InRange(pass3Pixels[center + 1], 250, 255);
        Assert.InRange(pass3Pixels[center + 2], 250, 255);
        Assert.InRange(pass3Pixels[center + 3], 250, 255);

        var postPass3Probe = device.CreateBuffer<Vector4>([Vector4.One], PreviewBufferKind.Constant);
        Assert.True(postPass3Probe.IsValid);
        device.DestroyBuffer(postPass3Probe);
    }

    private static long? TryFindWarpAdapterLuid()
    {
        const int dxgiErrorNotFound = unchecked((int)0x887A0002);
        Guid factoryIid = new("770aae78-f26f-4dba-a829-253c83d1b387");
        if (CreateDXGIFactory1(in factoryIid, out nint factory) < 0 || factory == 0)
        {
            if (factory != 0) Marshal.Release(factory);
            return null;
        }

        nint descBuffer = Marshal.AllocHGlobal(512);
        try
        {
            nint factoryVtable = Marshal.ReadIntPtr(factory);
            var enumAdapters1 = Marshal.GetDelegateForFunctionPointer<EnumAdapters1Delegate>(Marshal.ReadIntPtr(factoryVtable, 12 * nint.Size));
            for (uint index = 0; ; index++)
            {
                int hr = enumAdapters1(factory, index, out nint adapter);
                if (hr == dxgiErrorNotFound || hr < 0 || adapter == 0)
                {
                    if (adapter != 0) Marshal.Release(adapter);
                    break;
                }
                try
                {
                    nint adapterVtable = Marshal.ReadIntPtr(adapter);
                    var getDesc1 = Marshal.GetDelegateForFunctionPointer<GetDesc1Delegate>(Marshal.ReadIntPtr(adapterVtable, 10 * nint.Size));
                    if (getDesc1(adapter, descBuffer) >= 0)
                    {
                        uint vendorId = (uint)Marshal.ReadInt32(descBuffer, 256);
                        uint deviceId = (uint)Marshal.ReadInt32(descBuffer, 260);
                        if (vendorId == 0x1414u && deviceId == 0x008Cu)
                        {
                            int luidOffset = 272 + 3 * nint.Size;
                            uint luidLow = (uint)Marshal.ReadInt32(descBuffer, luidOffset);
                            int luidHigh = Marshal.ReadInt32(descBuffer, luidOffset + 4);
                            return ((long)luidHigh << 32) | luidLow;
                        }
                    }
                }
                finally
                {
                    Marshal.Release(adapter);
                }
            }
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(descBuffer);
            Marshal.Release(factory);
        }
    }

    private static ShaderPreviewRenderer.Vertex[] CreateFullscreenQuadVertices() =>
    [
        new(new(-1f, -1f, 0.5f, 1f), new(0f, 0f, -1f, 0f), new(1f, 0f, 0f, 1f), Vector4.One, new(0f, 1f, 0f, 0f)),
        new(new(-1f,  1f, 0.5f, 1f), new(0f, 0f, -1f, 0f), new(1f, 0f, 0f, 1f), Vector4.One, new(0f, 0f, 0f, 0f)),
        new(new( 1f,  1f, 0.5f, 1f), new(0f, 0f, -1f, 0f), new(1f, 0f, 0f, 1f), Vector4.One, new(1f, 0f, 0f, 0f)),
        new(new( 1f, -1f, 0.5f, 1f), new(0f, 0f, -1f, 0f), new(1f, 0f, 0f, 1f), Vector4.One, new(1f, 1f, 0f, 0f))
    ];

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint BlobGetBufferPointerDelegate(nint blob);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nuint BlobGetBufferSizeDelegate(nint blob);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapters1Delegate(nint factory, uint index, out nint adapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDesc1Delegate(nint adapter, nint descPtr);

    [DllImport("dxgi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int CreateDXGIFactory1(in Guid riid, out nint factory);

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
        byte[] srcBytes = System.Text.Encoding.UTF8.GetBytes(source);
        nint codeBlob = 0;
        nint errorBlob = 0;
        try
        {
            int hr = D3DCompile(srcBytes, (nuint)srcBytes.Length, "d3d11_backend_opt_test.hlsl", 0, 0,
                entryPoint, target, 1u << 15, 0, out codeBlob, out errorBlob);
            if (hr < 0 || codeBlob == 0)
            {
                string err = errorBlob != 0 ? System.Text.Encoding.UTF8.GetString(ReadBlobBytes(errorBlob)) : $"HRESULT 0x{hr:X8}";
                throw new InvalidOperationException($"D3DCompile({target}) failed (0x{hr:X8}): {err}");
            }
            return ReadBlobBytes(codeBlob);
        }
        finally
        {
            if (errorBlob != 0) Marshal.Release(errorBlob);
            if (codeBlob != 0) Marshal.Release(codeBlob);
        }
    }

    private static byte[] ReadBlobBytes(nint blob)
    {
        nint vtable = Marshal.ReadIntPtr(blob);
        var getPtr = Marshal.GetDelegateForFunctionPointer<BlobGetBufferPointerDelegate>(Marshal.ReadIntPtr(vtable, 3 * nint.Size));
        var getSize = Marshal.GetDelegateForFunctionPointer<BlobGetBufferSizeDelegate>(Marshal.ReadIntPtr(vtable, 4 * nint.Size));
        nint ptr = getPtr(blob);
        int size = checked((int)getSize(blob));
        byte[] result = new byte[size];
        Marshal.Copy(ptr, result, 0, size);
        return result;
    }
}
