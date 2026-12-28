using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

public sealed class GpuOcclusionCullingCoherenceTests
{
    private readonly ITestOutputHelper _output;

    public GpuOcclusionCullingCoherenceTests(ITestOutputHelper output)
    {
        _output = output;
    }

    // -------------------------------------------------------------------------
    // 1. Post-upload CPU ShaderPreviewTexture.Pixels detachment + _TexelSize
    // -------------------------------------------------------------------------

    [Fact]
    public void PostUploadTexturePixels_AreGcCollectibleAfterAddMaterialAndSkybox_WhilePreservingTexelSizeMetadata()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int width = 64;
        const int height = 64;
        using var device = new D3D11PreviewDevice();
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);

        AddUnitQuadMesh(renderer, meshKey: 1);
        var (matPixelsWeak, matTexWeak, skyPixelsWeak) = UploadMaterialAndSkyboxReturningWeakRefs(renderer);

        // Force full GC twice to reclaim LOH pixel buffers detached after GPU upload.
        for (int g = 0; g < 3; g++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }

        Assert.False(matPixelsWeak.IsAlive, "Uploaded material texture byte[] Pixels remained rooted in CPU RAM after AddMaterial.");
        Assert.False(matTexWeak.IsAlive, "Uploaded material ShaderPreviewTexture remained rooted in CPU RAM after AddMaterial.");
        Assert.False(skyPixelsWeak.IsAlive, "Uploaded skybox texture byte[] Pixels remained rooted in CPU RAM after SetSkyboxMaterial.");

        // Render with the uploaded material and verify both uploaded GPU texels AND _MainTex_TexelSize (512x512).
        var camera = CreateCamera(new Vector3(0f, 0f, 2.2f), pitchRad: 0f, yawRad: MathF.PI);
        var (view, proj, eye) = ConvertCamera(camera, (float)width / height);
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false };
        var draws = new[]
        {
            new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1, WorldUnity: Matrix4x4.CreateScale(2f, 2f, 1f), ViewDepth: 2.2f, CastShadows: 0, ReceiveShadows: 0)
        };

        var frame = renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, null, camera.NearPlane, camera.FarPlane);
        int center = ((height / 2) * width + (width / 2)) * 4;
        byte r = frame.RgbaPixels[center];
        byte gVal = frame.RgbaPixels[center + 1];
        byte b = frame.RgbaPixels[center + 2];

        _output.WriteLine($"Post-strip texture render center RGBA=({r},{gVal},{b},{frame.RgbaPixels[center + 3]})");
        // Shader outputs: R = texture.r (~0.80), G = _MainTex_TexelSize.z / 512.0 (1.0), B = _MainTex_TexelSize.w / 256.0 (1.0).
        // Unified mode applies ACES tonemapping + sRGB encoding to linear output (linear 1.0 -> ~232).
        int expectedOne = (int)MathF.Round(D3D11ShaderPreviewRenderer.LinearToSrgbChannel(D3D11ShaderPreviewRenderer.AcesToneMap(1.0f)) * 255f);
        Assert.InRange(r, 180, 230);
        Assert.InRange(gVal, expectedOne - 4, expectedOne + 4);
        Assert.InRange(b, expectedOne - 4, expectedOne + 4);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference MatPixels, WeakReference MatTexture, WeakReference SkyPixels) UploadMaterialAndSkyboxReturningWeakRefs(
        D3D11ShaderPreviewRenderer.SceneRenderer renderer)
    {
        const int texW = 512;
        const int texH = 256;
        byte[] matPixels = new byte[texW * texH * 4];
        for (int i = 0; i < matPixels.Length; i += 4)
        {
            matPixels[i] = 204;
            matPixels[i + 1] = 32;
            matPixels[i + 2] = 64;
            matPixels[i + 3] = 255;
        }
        var matTex = new ShaderPreviewTexture(
            texW, texH, MipCount: 1, PreviewTextureFormat.Rgba8Unorm, BytesPerBlock: 4,
            BlockCompressed: false, matPixels, Filter: 1, Wrap: 1, Anisotropy: 1, MipBias: 0f);
        var matScene = PrepareTexelSizeProbeMaterial(matTex);
        renderer.AddMaterial(1, matScene);

        const int skyW = 256;
        const int skyH = 256;
        byte[] skyPixels = new byte[skyW * skyH * 4];
        for (int i = 0; i < skyPixels.Length; i += 4)
        {
            skyPixels[i] = 40;
            skyPixels[i + 1] = 90;
            skyPixels[i + 2] = 200;
            skyPixels[i + 3] = 255;
        }
        var skyTex = new ShaderPreviewTexture(
            skyW, skyH, MipCount: 1, PreviewTextureFormat.Rgba8Unorm, BytesPerBlock: 4,
            BlockCompressed: false, skyPixels, Filter: 1, Wrap: 1, Anisotropy: 1, MipBias: 0f);
        var skyScene = PrepareSimpleSkyboxMaterial(skyTex);
        renderer.SetSkyboxMaterial(skyScene);

        return (new WeakReference(matPixels), new WeakReference(matTex), new WeakReference(skyPixels));
    }

    // -------------------------------------------------------------------------
    // 2. D3D11PreviewDevice IDXGIDevice3::Trim + GC.AddMemoryPressure balance
    // -------------------------------------------------------------------------

    [Fact]
    public void D3D11PreviewDevice_TracksGpuMemoryPressureAndCallsDxgiTrimOnDispose_WithZeroLeakAcrossCycles()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        for (int cycle = 0; cycle < 5; cycle++)
        {
            var device = new D3D11PreviewDevice();
            try
            {
                Assert.True(device.Capabilities.SupportsIndirectDrawing);
                Assert.Equal(0L, device.TrackedGpuMemoryBytes);
                Assert.Equal(0L, device.ReportedMemoryPressureBytes);

                var cb = device.CreateBuffer(new byte[4096], PreviewBufferKind.Constant, mutable: true);
                var gpuCb = device.CreateGpuWritableConstantBuffer(65536);
                var uavBuf = device.CreateComputeBuffer(4096, sizeof(uint));
                var indirectBuf = device.CreateIndirectArgumentsBuffer(128);
                int mipCount = PreviewTextureFormatInfo.ComputeFullMipCount(256, 256);
                var tex = device.CreateTexture(new PreviewTextureDesc(
                    256, 256, PreviewTextureFormat.R32Float,
                    PreviewTextureUsage.ShaderResource | PreviewTextureUsage.UnorderedAccess,
                    MipLevels: mipCount));

                long peakTracked = device.TrackedGpuMemoryBytes;
                long peakReported = device.ReportedMemoryPressureBytes;
                Assert.True(peakTracked >= 256 * 256 * 4 + 65536 + 16384, $"Expected substantial tracked GPU bytes, got {peakTracked}.");
                Assert.True(peakReported > 0, $"Expected positive GC memory pressure reporting, got {peakReported}.");

                device.DestroyTexture(tex);
                long afterTexDestroy = device.TrackedGpuMemoryBytes;
                Assert.True(afterTexDestroy < peakTracked, "Expected TrackedGpuMemoryBytes to drop after DestroyTexture.");

                device.DestroyBuffer(gpuCb);
                device.DestroyComputeBuffer(uavBuf);
                device.DestroyIndirectArgumentsBuffer(indirectBuf);
                device.DestroyBuffer(cb);
                Assert.Equal(0L, device.TrackedGpuMemoryBytes);
                Assert.Equal(0L, device.ReportedMemoryPressureBytes);

                // Re-allocate one resource left for Dispose() to release and verify Dispose balances pressure + trims DXGI.
                _ = device.CreateTexture(new PreviewTextureDesc(
                    128, 128, PreviewTextureFormat.Rgba8Unorm,
                    PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
                Assert.True(device.TrackedGpuMemoryBytes >= 128 * 128 * 4);
            }
            finally
            {
                device.Dispose();
            }

            Assert.Equal(0L, device.TrackedGpuMemoryBytes);
            Assert.Equal(0L, device.ReportedMemoryPressureBytes);
            Assert.True(device.LastDisposeTrimmedDxgi, $"Cycle {cycle}: expected IDXGIDevice3::Trim() to succeed during Dispose().");
        }
    }

    // -------------------------------------------------------------------------
    // 3. AddPrepackedMesh 0-px-diff parity vs AddMesh
    // -------------------------------------------------------------------------

    [Fact]
    public void AddPrepackedMesh_MatchesAddMeshWithZeroPixelDiff_ForCompactAndExtendedStreams()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int width = 96;
        const int height = 96;
        BuildUnitBox(out var compactVerts, out var compactIndices, extended: false);
        BuildUnitBox(out var extendedVerts, out var extendedIndices, extended: true);

        ShaderPreviewRenderer.PackSplitStreams(compactVerts, out var cs0, out var cs1, out var cs2, out bool cExt);
        ShaderPreviewRenderer.PackSplitStreams(extendedVerts, out var es0, out var es1, out var es2, out bool eExt);
        Assert.False(cExt);
        Assert.Null(cs2);
        Assert.True(eExt);
        Assert.NotNull(es2);

        ComputeBounds(compactVerts, out var cMin, out var cMax);
        ComputeBounds(extendedVerts, out var eMin, out var eMax);

        var mat = PrepareUrpVertexAttrMaterial();
        var fallbackMat = new FallbackPbrMaterialData(
            BaseColorLinear: new Vector4(0.35f, 0.72f, 0.88f, 1f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 0.2f,
            Smoothness: 0.6f,
            IsDoubleSided: false);

        var camera = CreateCamera(new Vector3(0f, 1.4f, 4.8f), pitchRad: -0.24f, yawRad: MathF.PI);
        var (view, proj, eye) = ConvertCamera(camera, (float)width / height);
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false };

        Scene3DShaderDraw[] draws =
        [
            new(0, MaterialKey: 1, MeshKey: 1, WorldUnity: Matrix4x4.CreateTranslation(-1.1f, 0f, 0f), ViewDepth: 4.8f, CastShadows: 0, ReceiveShadows: 0),
            new(1, MaterialKey: 1, MeshKey: 2, WorldUnity: Matrix4x4.CreateTranslation(1.1f, 0f, 0f), ViewDepth: 4.8f, CastShadows: 0, ReceiveShadows: 0),
            new(2, MaterialKey: -1, MeshKey: 1, WorldUnity: Matrix4x4.CreateTranslation(0f, -0.8f, 0.6f), ViewDepth: 4.2f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 0)
        ];

        byte[] addMeshPixels;
        using (var dev = new D3D11PreviewDevice())
        using (var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(dev))
        {
            renderer.AddMaterial(1, mat);
            renderer.SetFallbackMaterial(-1, fallbackMat);
            renderer.AddMesh(1, compactVerts, compactIndices);
            renderer.AddMesh(2, extendedVerts, extendedIndices);
            addMeshPixels = renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, null, camera.NearPlane, camera.FarPlane).RgbaPixels;
        }

        byte[] prepackedPixels;
        using (var dev = new D3D11PreviewDevice())
        using (var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(dev))
        {
            renderer.AddMaterial(1, mat);
            renderer.SetFallbackMaterial(-1, fallbackMat);
            renderer.AddPrepackedMesh(1, cs0, cs1, cs2, compactIndices, cMin, cMax);
            renderer.AddPrepackedMesh(2, es0, es1, es2, extendedIndices, eMin, eMax);
            prepackedPixels = renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, null, camera.NearPlane, camera.FarPlane).RgbaPixels;
        }

        int lit = CountLitPixels(prepackedPixels);
        int diff = CountDifferentPixels(addMeshPixels, prepackedPixels, out int maxDelta);
        _output.WriteLine($"AddPrepackedMesh parity: lit={lit}, diff={diff}, maxDelta={maxDelta}");
        Assert.True(lit > 500, $"Expected > 500 lit pixels, got {lit}.");
        Assert.Equal(0, diff);
    }

    // -------------------------------------------------------------------------
    // 4. Hardware D3D11 Hi-Z NPOT odd-dimension conservativeness (Min-Z & Max-Z)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(1279, 719, true)]
    [InlineData(1279, 719, false)]
    [InlineData(255, 143, true)]
    [InlineData(255, 143, false)]
    public void HardwareHiZPyramid_NpotOddDimensions_ConservativelyPropagatesSingleBorderHoleToTopMip(
        int fullWidth, int fullHeight, bool reversedZ)
    {
        if (!IsD3D11Available())
        {
            return;
        }

        using var device = new D3D11PreviewDevice();
        var hiZPipeline = device.CreateComputePipeline(new PreviewComputePipelineDesc(
            SceneRendererBuiltinShaders.CreateComputeKernel("CSBuildHiZ", SceneRendererBuiltinShaders.HiZBuildCs, 8, 8, 1)));
        var hiZCb = device.CreateBuffer<HiZBuildCb>([default], PreviewBufferKind.Constant, mutable: true);

        float solidDepth = reversedZ ? 0.9f : 0.1f;
        float holeDepth = reversedZ ? 0.0f : 1.0f;

        // Place a single background hole at the odd rightmost/bottommost corner (W-1, H-1).
        var srcDepthData = new float[fullWidth * fullHeight];
        Array.Fill(srcDepthData, solidDepth);
        srcDepthData[(fullHeight - 1) * fullWidth + (fullWidth - 1)] = holeDepth;

        byte[] srcBytes = MemoryMarshal.AsBytes(srcDepthData.AsSpan()).ToArray();
        var sub = new[] { new PreviewTextureSubresource(0, srcBytes.Length, fullWidth * sizeof(float), srcBytes.Length) };
        var srcDepthTex = device.CreateTexture(
            new PreviewTextureDesc(fullWidth, fullHeight, PreviewTextureFormat.R32Float, PreviewTextureUsage.ShaderResource),
            srcBytes, sub);

        int mip0W = Math.Max(1, fullWidth >> 1);
        int mip0H = Math.Max(1, fullHeight >> 1);
        int mipCount = PreviewTextureFormatInfo.ComputeFullMipCount(mip0W, mip0H);
        var hiZTex = device.CreateTexture(new PreviewTextureDesc(
            mip0W, mip0H, PreviewTextureFormat.R32Float,
            PreviewTextureUsage.ShaderResource | PreviewTextureUsage.UnorderedAccess,
            MipLevels: mipCount));

        device.ClearBindings();
        device.BindComputePipeline(hiZPipeline);
        for (int mip = 0; mip < mipCount; mip++)
        {
            int srcW = mip == 0 ? fullWidth : Math.Max(1, mip0W >> (mip - 1));
            int srcH = mip == 0 ? fullHeight : Math.Max(1, mip0H >> (mip - 1));
            int dstW = Math.Max(1, mip0W >> mip);
            int dstH = Math.Max(1, mip0H >> mip);

            device.UpdateBuffer<HiZBuildCb>(hiZCb, [new HiZBuildCb
            {
                SrcWidth = (uint)srcW,
                SrcHeight = (uint)srcH,
                DstWidth = (uint)dstW,
                DstHeight = (uint)dstH,
                IsReversedZ = reversedZ ? 1u : 0u
            }]);
            device.SetConstantBuffer(ShaderPreviewProgramKind.Compute, HiZBuildCb.Slot, hiZCb);
            device.SetComputeOutput(0, default(GpuTextureHandle));
            if (mip == 0)
            {
                device.SetTexture(ShaderPreviewProgramKind.Compute, 0, srcDepthTex);
            }
            else
            {
                device.SetTextureMip(ShaderPreviewProgramKind.Compute, 0, hiZTex, mip - 1);
            }
            device.SetComputeOutputMip(0, hiZTex, mip);
            device.Dispatch((uint)((dstW + 7) >> 3), (uint)((dstH + 7) >> 3), 1u);
        }
        device.ClearBindings();

        byte[] topBytes = device.ReadPixelsMip(hiZTex, mipCount - 1, 1, 1, PreviewTextureFormat.R32Float);
        float topDepth = BitConverter.ToSingle(topBytes, 0);
        _output.WriteLine($"NPOT Hi-Z {fullWidth}x{fullHeight} (mips={mipCount}, reversedZ={reversedZ}): top 1x1 depth = {topDepth:F5} (expected {holeDepth:F5})");
        Assert.InRange(MathF.Abs(topDepth - holeDepth), 0f, 1e-5f);
    }

    // -------------------------------------------------------------------------
    // 5. Hardware DrawIndexedInstancedIndirect (slot 39) + CopyBufferRegion (UAV -> DEFAULT CB 256B offset)
    // -------------------------------------------------------------------------

    [Fact]
    public void HardwareIndirectDrawAndCopyBufferRegion_ExecutesZeroNoOpPositiveDrawAnd256ByteDefaultCbSlice()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int size = 16;
        using var device = new D3D11PreviewDevice();

        // Compute shader writes a distinct color (0.25, 0.75, 0.50, 1.0) into a 256-byte region of a UAV structured buffer.
        byte[] fillCs = CompileHlsl("""
            RWStructuredBuffer<uint> OutWords : register(u0);
            [numthreads(1, 1, 1)]
            void main() {
                OutWords[0] = asuint(0.25f);
                OutWords[1] = asuint(0.75f);
                OutWords[2] = asuint(0.50f);
                OutWords[3] = asuint(1.00f);
            }
            """, "main", "cs_5_0");
        byte[] vs = CompileHlsl("""
            struct VsIn { float4 pos : POSITION; };
            float4 main(VsIn i) : SV_POSITION { return float4(i.pos.xyz, 1.0); }
            """, "main", "vs_5_0");
        byte[] ps = CompileHlsl("""
            cbuffer ColorCb : register(b0) { float4 uColor; };
            float4 main(float4 p : SV_POSITION) : SV_Target0 { return uColor; }
            """, "main", "ps_5_0");

        var fillPipe = device.CreateComputePipeline(new PreviewComputePipelineDesc(
            SceneRendererBuiltinShaders.CreateComputeKernel("FillColor", fillCs, 1, 1, 1)));
        var drawPipe = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
            Vertex: new ShaderPreviewStage(vs, [], []),
            Fragment: new ShaderPreviewStage(ps, [], []),
            State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Always, ZWrite = false },
            VertexAttributes: [new PreviewVertexAttribute("POSITION", 0, 0, 4)],
            VertexStride: ShaderPreviewRenderer.VertexStride));

        var uavBuf = device.CreateComputeBuffer(64, sizeof(uint)); // 256 B
        var defaultCb = device.CreateGpuWritableConstantBuffer(512); // two 256 B slices
        var indirectArgs = device.CreateIndirectArgumentsBuffer(2);  // slot 0: count=0, slot 1: count=1
        device.UpdateIndirectArgumentsBuffer(indirectArgs,
        [
            6u, 0u, 0u, 0u, 0u, // draw 0: InstanceCount == 0 (GPU no-op)
            6u, 1u, 0u, 0u, 0u  // draw 1: InstanceCount == 1
        ]);

        // Dispatch fill CS and copy 256 bytes from UAV offset 0 into DEFAULT CB offset 256.
        device.ClearBindings();
        device.BindComputePipeline(fillPipe);
        device.SetComputeOutput(0, uavBuf);
        device.Dispatch(1, 1, 1);
        device.ClearBindings();
        device.CopyBufferRegion(uavBuf, 0, defaultCb, 256, 256);

        var rt = device.CreateTexture(new PreviewTextureDesc(
            size, size, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
        var depth = device.CreateTexture(new PreviewTextureDesc(
            size, size, PreviewTextureFormat.Depth32Float,
            PreviewTextureUsage.DepthStencil));

        var quadVerts = new ShaderPreviewRenderer.Vertex[]
        {
            new(new(-1f, -1f, 0.5f, 1f), Vector4.Zero, Vector4.Zero, Vector4.One, Vector4.Zero, BlendWeights: Vector4.UnitX),
            new(new( 1f, -1f, 0.5f, 1f), Vector4.Zero, Vector4.Zero, Vector4.One, Vector4.Zero, BlendWeights: Vector4.UnitX),
            new(new( 1f,  1f, 0.5f, 1f), Vector4.Zero, Vector4.Zero, Vector4.One, Vector4.Zero, BlendWeights: Vector4.UnitX),
            new(new(-1f,  1f, 0.5f, 1f), Vector4.Zero, Vector4.Zero, Vector4.One, Vector4.Zero, BlendWeights: Vector4.UnitX)
        };
        var vb = device.CreateBuffer<ShaderPreviewRenderer.Vertex>(quadVerts, PreviewBufferKind.Vertex);
        var ib = device.CreateBuffer<uint>([0, 1, 2, 0, 2, 3], PreviewBufferKind.Index);

        // Part A: InstanceCount == 0 must be a GPU no-op leaving clear color untouched.
        device.ClearColor(rt, new Vector4(0.1f, 0.2f, 0.3f, 1.0f));
        device.ResetShadowStats();
        device.SetRenderPass(new PreviewRenderPassDesc(rt, depth, drawPipe, 0, 0, size, size));
        device.SetGeometry(vb, ib, ShaderPreviewRenderer.VertexStride, PreviewPrimitiveTopology.TriangleList);
        device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, 0, defaultCb, 256, 256);
        device.DrawIndexedInstancedIndirect(indirectArgs, byteOffset: 0);
        Assert.Equal(1, device.ShadowStats.DrawIndexedInstancedIndirectCalls);

        byte[] noopPixels = device.ReadPixels(rt, size, size, PreviewTextureFormat.Rgba8Unorm);
        int center = ((size / 2) * size + (size / 2)) * 4;
        Assert.InRange(noopPixels[center], 20, 32);
        Assert.InRange(noopPixels[center + 1], 46, 56);
        Assert.InRange(noopPixels[center + 2], 70, 82);

        // Part B: InstanceCount == 1 must render exact color copied from UAV -> DEFAULT CB @ 256B.
        device.DrawIndexedInstancedIndirect(indirectArgs, byteOffset: 20);
        Assert.Equal(2, device.ShadowStats.DrawIndexedInstancedIndirectCalls);

        byte[] drawnPixels = device.ReadPixels(rt, size, size, PreviewTextureFormat.Rgba8Unorm);
        _output.WriteLine($"Indirect draw + CopyBufferRegion center RGBA=({drawnPixels[center]},{drawnPixels[center + 1]},{drawnPixels[center + 2]},{drawnPixels[center + 3]})");
        Assert.InRange(drawnPixels[center], 60, 68);     // 0.25 * 255 = 63.75
        Assert.InRange(drawnPixels[center + 1], 188, 195); // 0.75 * 255 = 191.25
        Assert.InRange(drawnPixels[center + 2], 124, 132); // 0.50 * 255 = 127.5
        Assert.Equal(255, drawnPixels[center + 3]);
    }

    // -------------------------------------------------------------------------
    // 6. Direct Hardware Proof: CSFrustumHiZCull Occludes Hidden Objects Behind Wall & Rescues Disoccluded
    // -------------------------------------------------------------------------

    [Fact]
    public void HardwareFrustumHiZCull_OccludesHiddenInstancesBehindWall_AndRescuesOnDisocclusion()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int width = 128;
        const int height = 128;
        using var device = new D3D11PreviewDevice();

        var hiZPipe = device.CreateComputePipeline(new PreviewComputePipelineDesc(
            SceneRendererBuiltinShaders.CreateComputeKernel("CSBuildHiZ", SceneRendererBuiltinShaders.HiZBuildCs, 8, 8, 1)));
        var cullPipe = device.CreateComputePipeline(new PreviewComputePipelineDesc(
            SceneRendererBuiltinShaders.CreateComputeKernel("CSFrustumHiZCull", SceneRendererBuiltinShaders.FrustumHiZCullCs, 64, 1, 1)));

        var camera = CreateCamera(new Vector3(0f, 0f, 6f), pitchRad: 0f, yawRad: MathF.PI);
        var (view, proj, _) = ConvertCamera(camera, (float)width / height);
        var viewProj = view * proj;
        bool reversedZ = IsReversedZProjection(in proj);

        // Build a synthetic full-res depth buffer containing an occluder wall covering the center of the screen at z = 3.0.
        var wallClip = Vector4.Transform(new Vector4(0f, 0f, 3f, 1f), viewProj);
        float wallNdcZ = wallClip.Z / wallClip.W;
        float clearDepth = reversedZ ? 0f : 1f;

        var wallDepth = new float[width * height];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                bool insideWall = x >= 24 && x < 104 && y >= 24 && y < 104;
                wallDepth[y * width + x] = insideWall ? wallNdcZ : clearDepth;
            }
        }
        var emptyDepth = new float[width * height];
        Array.Fill(emptyDepth, clearDepth);

        var wallHiZ = BuildHiZFromDepthArray(device, hiZPipe, wallDepth, width, height, reversedZ, out int mip0W, out int mip0H, out int mipCount);
        var emptyHiZ = BuildHiZFromDepthArray(device, hiZPipe, emptyDepth, width, height, reversedZ, out _, out _, out _);

        // 8 test instances in batch 0:
        // [0] Visible foreground box in front of wall (z = 4.2) -> state 1
        // [1] Visible side box outside wall (x = -2.0, z = 1.5) -> state 1
        // [2..5] Four hidden boxes completely behind center wall (z = -0.5..-1.5) -> state 2 (occluded!)
        // [6..7] Two frustum-culled boxes behind the camera (z = 12.0) -> state 0 (frustum culled!)
        GpuCullInstanceInput[] instances =
        [
            MakeCullInstance(new(-0.25f, -0.25f, 3.95f), new(0.25f, 0.25f, 4.45f), 0),
            MakeCullInstance(new(-2.1f, -0.25f, 1.25f), new(-1.6f, 0.25f, 1.75f), 1),
            MakeCullInstance(new(-0.3f, -0.3f, -1.0f), new(0.3f, 0.3f, -0.4f), 2),
            MakeCullInstance(new(-0.2f, 0.1f, -1.4f), new(0.2f, 0.5f, -0.8f), 3),
            MakeCullInstance(new(0.05f, -0.4f, -1.6f), new(0.45f, 0.0f, -1.0f), 4),
            MakeCullInstance(new(-0.45f, -0.45f, -1.8f), new(-0.05f, -0.05f, -1.2f), 5),
            MakeCullInstance(new(-0.3f, -0.3f, 11.5f), new(0.3f, 0.3f, 12.5f), 6),
            MakeCullInstance(new(0.5f, 0.5f, 14.0f), new(1.0f, 1.0f, 15.0f), 7)
        ];
        GpuCullBatchDesc[] batches =
        [
            new GpuCullBatchDesc { IndirectArgUIntOffset = 0u, OutputPayloadBase = 0u, MaxBatchInstances = 8u, Flags = GpuCullBatchDesc.FlagFallbackInstanced }
        ];

        var instBuf = device.CreateBuffer(MemoryMarshal.AsBytes(instances.AsSpan()), PreviewBufferKind.StructuredShaderResource, mutable: true, structureStride: GpuCullInstanceInput.SizeInBytes);
        var batchBuf = device.CreateBuffer(MemoryMarshal.AsBytes(batches.AsSpan()), PreviewBufferKind.StructuredShaderResource, mutable: true, structureStride: GpuCullBatchDesc.SizeInBytes);
        var indirectArgs = device.CreateIndirectArgumentsBuffer(2); // slot 0 = Pass 0, slot 1 = Pass 1
        var visState = device.CreateComputeBuffer(8, sizeof(uint));
        var visIndices = device.CreateComputeBuffer(8, sizeof(uint));
        var cullCb = device.CreateBuffer<GpuCullConstants>([default], PreviewBufferKind.Constant, mutable: true);

        device.UpdateIndirectArgumentsBuffer(indirectArgs, [36u, 0u, 0u, 0u, 0u, 36u, 0u, 0u, 0u, 0u]);

        Span<Vector4> planes = stackalloc Vector4[6];
        ExtractFrustumPlanes(in viewProj, reversedZ, planes);

        // Pass 0 against wallHiZ: expect 2 visible, 4 occluded (state 2), 2 frustum-culled (state 0).
        var cbPass0 = new GpuCullConstants
        {
            CurrViewProj = viewProj,
            HiZViewProj = viewProj,
            FrustumPlane0 = planes[0],
            FrustumPlane1 = planes[1],
            FrustumPlane2 = planes[2],
            FrustumPlane3 = planes[3],
            FrustumPlane4 = planes[4],
            FrustumPlane5 = planes[5],
            InstanceCount = 8u,
            PassMode = 0u,
            UseHiZ = 1u,
            IsReversedZ = reversedZ ? 1u : 0u,
            HiZMip0Width = (uint)mip0W,
            HiZMip0Height = (uint)mip0H,
            HiZMipCount = (uint)mipCount,
            DepthBias = 1e-4f,
            FullResWidth = width,
            FullResHeight = height,
            IndirectArgBaseUInt = 0u
        };
        device.ClearBindings();
        device.UpdateBuffer<GpuCullConstants>(cullCb, [cbPass0]);
        device.BindComputePipeline(cullPipe);
        device.SetConstantBuffer(ShaderPreviewProgramKind.Compute, GpuCullConstants.Slot, cullCb);
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 0, instBuf);
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 1, batchBuf);
        device.SetTexture(ShaderPreviewProgramKind.Compute, 2, wallHiZ);
        device.SetComputeOutputIndirect(0, indirectArgs);
        device.SetComputeOutput(1, visState);
        device.SetComputeOutput(2, visIndices);
        device.Dispatch(1, 1, 1);
        device.ClearBindings();

        var (pass0Count, _, statesAfterPass0) = ReadCullCountersViaPixelShader(device, indirectArgs, visState);
        _output.WriteLine($"Pass 0 behind wall: InstanceCount={pass0Count}, states=[{string.Join(",", statesAfterPass0)}]");
        Assert.Equal(2, pass0Count);
        Assert.Equal(1, statesAfterPass0[0]);
        Assert.Equal(1, statesAfterPass0[1]);
        Assert.Equal(2, statesAfterPass0[2]);
        Assert.Equal(2, statesAfterPass0[3]);
        Assert.Equal(2, statesAfterPass0[4]);
        Assert.Equal(2, statesAfterPass0[5]);
        Assert.Equal(0, statesAfterPass0[6]);
        Assert.Equal(0, statesAfterPass0[7]);

        // Pass 1 (disocclusion rescue) against emptyHiZ (wall uncovered): all 4 previously occluded instances rescue to state 3!
        var cbPass1 = cbPass0 with { PassMode = 1u, IndirectArgBaseUInt = 5u };
        device.ClearBindings();
        device.UpdateBuffer<GpuCullConstants>(cullCb, [cbPass1]);
        device.BindComputePipeline(cullPipe);
        device.SetConstantBuffer(ShaderPreviewProgramKind.Compute, GpuCullConstants.Slot, cullCb);
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 0, instBuf);
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 1, batchBuf);
        device.SetTexture(ShaderPreviewProgramKind.Compute, 2, emptyHiZ);
        device.SetComputeOutputIndirect(0, indirectArgs);
        device.SetComputeOutput(1, visState);
        device.SetComputeOutput(2, visIndices);
        device.Dispatch(1, 1, 1);
        device.ClearBindings();

        var (_, pass1Count, statesAfterPass1) = ReadCullCountersViaPixelShader(device, indirectArgs, visState);
        _output.WriteLine($"Pass 1 disocclusion rescue: InstanceCount={pass1Count}, states=[{string.Join(",", statesAfterPass1)}]");
        Assert.Equal(4, pass1Count);
        Assert.Equal(1, statesAfterPass1[0]);
        Assert.Equal(1, statesAfterPass1[1]);
        Assert.Equal(3, statesAfterPass1[2]);
        Assert.Equal(3, statesAfterPass1[3]);
        Assert.Equal(3, statesAfterPass1[4]);
        Assert.Equal(3, statesAfterPass1[5]);
        Assert.Equal(0, statesAfterPass1[6]);
        Assert.Equal(0, statesAfterPass1[7]);
    }

    // -------------------------------------------------------------------------
    // 7. Two-Pass Disocclusion Rescue on Real SceneRenderer (0 px diff on Frame 2!)
    // -------------------------------------------------------------------------

    [Fact]
    public void GpuOcclusionCulling_TwoPassDisocclusionRescue_ZeroPixelDiffOnFirstUncoveredFrame()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int width = 128;
        const int height = 128;

        var wallMat = new FallbackPbrMaterialData(
            BaseColorLinear: new Vector4(0.22f, 0.24f, 0.28f, 1f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 0.0f,
            Smoothness: 0.25f,
            IsDoubleSided: true);
        var redTargetMat = new FallbackPbrMaterialData(
            BaseColorLinear: new Vector4(1.0f, 0.0f, 0.0f, 1f),
            EmissionColorLinear: new Vector4(1.5f, 0.0f, 0.0f, 1f),
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 0.0f,
            Smoothness: 0.0f,
            IsDoubleSided: false);
        var greenSideMat = new FallbackPbrMaterialData(
            BaseColorLinear: new Vector4(0.10f, 0.85f, 0.15f, 1f),
            EmissionColorLinear: new Vector4(0.05f, 0.45f, 0.05f, 1f),
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 0.0f,
            Smoothness: 0.4f,
            IsDoubleSided: false);

        Scene3DShaderDraw[] draws =
        [
            // Large occluder wall at z = 2.0 (x in [-1.3, 1.3], y in [-1.0, 1.0])
            new(0, MaterialKey: -1, MeshKey: 1, WorldUnity: Matrix4x4.CreateScale(2.6f, 2.0f, 0.15f) * Matrix4x4.CreateTranslation(0f, 0f, 2.0f), ViewDepth: 3.5f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 0),
            // Bright red boxes hidden behind the wall at z = -0.5..-0.8 (instanced batch)
            new(1, MaterialKey: -2, MeshKey: 1, WorldUnity: Matrix4x4.CreateScale(0.9f, 0.9f, 0.9f) * Matrix4x4.CreateTranslation(0.25f, 0f, -0.5f), ViewDepth: 6.0f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 0),
            new(2, MaterialKey: -2, MeshKey: 1, WorldUnity: Matrix4x4.CreateScale(0.75f, 0.75f, 0.75f) * Matrix4x4.CreateTranslation(-0.35f, 0.15f, -0.8f), ViewDepth: 6.3f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 0),
            // Visible green box to the side
            new(3, MaterialKey: -3, MeshKey: 1, WorldUnity: Matrix4x4.CreateScale(0.8f, 0.8f, 0.8f) * Matrix4x4.CreateTranslation(-2.3f, 0f, 1.6f), ViewDepth: 3.9f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 0)
        ];

        // Frame 0 & 1: Camera directly behind the wall looking at (0,0,0) -> red boxes completely occluded.
        // Frame 2: Fast vertical pan + pitch down (Dot(prevFwd, currFwd) = cos(0.52) = 0.87 >= 0.25 so prev Hi-Z stays active!),
        //          uncovering the red boxes cleanly over the top of the wall on Frame 2!
        FreeFlyCameraState[] cameras =
        [
            CreateCamera(new Vector3(0f, 0f, 5.5f), pitchRad: 0f, yawRad: MathF.PI),
            CreateCamera(new Vector3(0f, 0f, 5.5f), pitchRad: 0f, yawRad: MathF.PI),
            CreateCamera(new Vector3(0f, 3.2f, 4.2f), pitchRad: -0.52f, yawRad: MathF.PI)
        ];

        var env = new Scene3DEnvironmentInfo { ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal };
        var sun = new Scene3DLightInfo("Sun", LightType.Directional, Vector3.Normalize(new Vector3(0.3f, -0.8f, -0.5f)), Vector3.One, 1.8f, 0f, true);
        var optsRef = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false, EnableGpuOcclusionCulling = false };
        var optsCull = optsRef with { EnableGpuOcclusionCulling = true };

        using var devRef = new D3D11PreviewDevice();
        using var renRef = new D3D11ShaderPreviewRenderer.SceneRenderer(devRef);
        using var devCull = new D3D11PreviewDevice();
        using var renCull = new D3D11ShaderPreviewRenderer.SceneRenderer(devCull);

        foreach (var r in new[] { renRef, renCull })
        {
            r.SetFallbackMaterial(-1, wallMat);
            r.SetFallbackMaterial(-2, redTargetMat);
            r.SetFallbackMaterial(-3, greenSideMat);
            AddCompactBoxMesh(r, meshKey: 1);
        }

        for (int f = 0; f < cameras.Length; f++)
        {
            var cam = cameras[f];
            var (view, proj, eye) = ConvertCamera(cam, (float)width / height);
            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
                Scene3DSceneBuilder.FinalizeSceneLights([sun], env), true, env, cam.Position);

            var refFrame = renRef.Render(draws, view, proj, eye, width, height, f * 0.016f, CancellationToken.None, optsRef, lighting, cam.NearPlane, cam.FarPlane);
            var cullFrame = renCull.Render(draws, view, proj, eye, width, height, f * 0.016f, CancellationToken.None, optsCull, lighting, cam.NearPlane, cam.FarPlane);

            int diff = CountDifferentPixels(refFrame.RgbaPixels, cullFrame.RgbaPixels, out int maxDelta);
            int redPx = CountRedDominantPixels(cullFrame.RgbaPixels);
            _output.WriteLine($"Disocclusion Frame {f}: redPx={redPx}, diff={diff}, maxDelta={maxDelta}, hiZ={renCull.LastGpuHiZBuildActive}, rescue={renCull.LastGpuPhase2RescueDispatched}, indirect={renCull.LastIndirectDrawCount}");

            Assert.True(renCull.LastGpuHiZBuildActive, $"Frame {f}: expected Hi-Z build active.");
            Assert.True(renCull.LastIndirectDrawCount > 0, $"Frame {f}: expected indirect draws > 0.");
            if (f == 0)
            {
                Assert.Equal(0, redPx);
            }
            else if (f == 1)
            {
                Assert.False(renCull.LastGpuPhase2RescueDispatched, "Frame 1: static camera with static meshes should skip two-pass rescue even when Time advances.");
                Assert.Equal(0, redPx);
            }
            else if (f == 2)
            {
                Assert.True(renCull.LastGpuPhase2RescueDispatched, "Frame 2: expected two-pass disocclusion rescue dispatch.");
                Assert.True(redPx > 150, $"Frame 2: expected newly uncovered red box to render > 150 red pixels on the very first disoccluded frame, got {redPx}.");
            }
            Assert.Equal(0, diff);
        }
    }

    // -------------------------------------------------------------------------
    // 8. 0 px Diff Coherence Across ALL 4 Pipelines (Built-in, URP, HDRP, Fallback PBR)
    // -------------------------------------------------------------------------

    [Fact]
    public void GpuOcclusionCulling_ZeroPixelDiffCoherence_AcrossBuiltinUrpHdrpAndFallbackPbr()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        VerifyBuiltinPipelineCoherence();
        VerifyUrpForwardAndDeferredCoherence();
        VerifyHdrpSinglePassAndPrepassCoherence();
        VerifyFallbackPbrInstancedAndSingleCoherence();
    }

    private void VerifyBuiltinPipelineCoherence()
    {
        const int width = 128;
        const int height = 128;

        var instMat = PrepareBuiltinInstancedMaterial();
        var singleMat = PrepareBuiltinSolidMaterial(new Vector4(0.18f, 0.20f, 0.25f, 1f));
        var transparentMat = PrepareBuiltinTransparentMaterial(new Vector4(0.15f, 0.65f, 0.95f, 0.45f));

        var draws = new List<Scene3DShaderDraw>
        {
            // Occluder wall (Built-in singleton)
            new(0, MaterialKey: 2, MeshKey: 1, WorldUnity: Matrix4x4.CreateScale(3.0f, 2.4f, 0.2f) * Matrix4x4.CreateTranslation(0f, 0f, 2.2f), ViewDepth: 3.8f, CastShadows: 0, ReceiveShadows: 0)
        };
        int idx = 1;
        // Visible instanced row in front/sides + hidden instanced row behind wall (Built-in INSTANCING_ON)
        for (int i = 0; i < 6; i++)
        {
            float x = -2.4f + i * 0.96f;
            float z = (i == 0 || i == 5) ? 1.8f : -0.8f; // middle 4 are occluded behind wall!
            draws.Add(new(idx++, MaterialKey: 1, MeshKey: 1,
                WorldUnity: Matrix4x4.CreateScale(0.55f, 0.55f, 0.55f) * Matrix4x4.CreateTranslation(x, 0f, z),
                ViewDepth: 6f - z, CastShadows: 0, ReceiveShadows: 0));
        }
        // Transparent overlay in front of the wall (must NEVER be Hi-Z occluded!)
        draws.Add(new(idx++, MaterialKey: 3, MeshKey: 2,
            WorldUnity: Matrix4x4.CreateScale(0.9f, 0.9f, 1f) * Matrix4x4.CreateTranslation(0f, 0f, 2.8f),
            ViewDepth: 3.2f, CastShadows: 0, ReceiveShadows: 0));

        var env = new Scene3DEnvironmentInfo();
        var sun = new Scene3DLightInfo("Sun", LightType.Directional, Vector3.Normalize(new Vector3(0.35f, -0.8f, -0.45f)), Vector3.One, 1.8f, 0f, true);
        var optsRef = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false, EnableGpuOcclusionCulling = false };
        var optsCull = optsRef with { EnableGpuOcclusionCulling = true };

        using var devRef = new D3D11PreviewDevice();
        using var renRef = new D3D11ShaderPreviewRenderer.SceneRenderer(devRef);
        using var devCull = new D3D11PreviewDevice();
        using var renCull = new D3D11ShaderPreviewRenderer.SceneRenderer(devCull);

        foreach (var r in new[] { renRef, renCull })
        {
            r.AddMaterial(1, instMat);
            r.AddMaterial(2, singleMat);
            r.AddMaterial(3, transparentMat);
            AddCompactBoxMesh(r, meshKey: 1);
            AddUnitQuadMesh(r, meshKey: 2);
        }

        RunThreeFrameCoherenceSequence("Built-in (Instanced + Single + Transparent)", renRef, renCull, draws, env, sun, optsRef, optsCull, width, height);
    }

    private void VerifyUrpForwardAndDeferredCoherence()
    {
        const int width = 128;
        const int height = 128;

        var urpInstMat = PrepareUrpInstancedMaterial();
        var urpDeferredMat = PrepareUrpDeferredGBufferMaterial();
        var urpWallMat = PrepareUrpSolidMaterial(new Vector4(0.24f, 0.22f, 0.20f, 1f));
        var skyTex = CreateSolidTexture2D(32, 32, 60, 120, 210);
        var skyboxMat = PrepareSimpleSkyboxMaterial(skyTex);

        var draws = new List<Scene3DShaderDraw>
        {
            // URP Forward occluder wall
            new(0, MaterialKey: 3, MeshKey: 1, WorldUnity: Matrix4x4.CreateScale(2.8f, 2.4f, 0.2f) * Matrix4x4.CreateTranslation(0f, 0f, 2.1f), ViewDepth: 3.9f, CastShadows: 0, ReceiveShadows: 0),
            // URP Deferred GBuffer visible side box + hidden box behind wall
            new(1, MaterialKey: 2, MeshKey: 1, WorldUnity: Matrix4x4.CreateScale(0.75f, 0.75f, 0.75f) * Matrix4x4.CreateTranslation(2.2f, 0.1f, 1.5f), ViewDepth: 4.5f, CastShadows: 0, ReceiveShadows: 0),
            new(2, MaterialKey: 2, MeshKey: 1, WorldUnity: Matrix4x4.CreateScale(0.65f, 0.65f, 0.65f) * Matrix4x4.CreateTranslation(0.0f, 0.0f, -0.7f), ViewDepth: 6.7f, CastShadows: 0, ReceiveShadows: 0)
        };
        int idx = 3;
        // URP Forward INSTANCING_ON cubes (2 visible sides + 4 hidden behind wall)
        for (int i = 0; i < 6; i++)
        {
            float x = -2.3f + i * 0.92f;
            float z = (i == 0 || i == 5) ? 1.7f : -1.0f;
            draws.Add(new(idx++, MaterialKey: 1, MeshKey: 1,
                WorldUnity: Matrix4x4.CreateScale(0.55f, 0.55f, 0.55f) * Matrix4x4.CreateTranslation(x, -0.25f, z),
                ViewDepth: 6f - z, CastShadows: 0, ReceiveShadows: 0));
        }

        var env = new Scene3DEnvironmentInfo { ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal };
        var sun = new Scene3DLightInfo("Sun", LightType.Directional, Vector3.Normalize(new Vector3(0.35f, -0.8f, -0.45f)), Vector3.One, 2.0f, 0f, true);
        var optsRef = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = true, EnableGpuOcclusionCulling = false };
        var optsCull = optsRef with { EnableGpuOcclusionCulling = true };

        using var devRef = new D3D11PreviewDevice();
        using var renRef = new D3D11ShaderPreviewRenderer.SceneRenderer(devRef);
        using var devCull = new D3D11PreviewDevice();
        using var renCull = new D3D11ShaderPreviewRenderer.SceneRenderer(devCull);

        foreach (var r in new[] { renRef, renCull })
        {
            r.AddMaterial(1, urpInstMat);
            r.AddMaterial(2, urpDeferredMat);
            r.AddMaterial(3, urpWallMat);
            r.SetSkyboxMaterial(skyboxMat);
            AddCompactBoxMesh(r, meshKey: 1);
        }

        RunThreeFrameCoherenceSequence("URP (Forward Instanced + Deferred GBuffer + Skybox)", renRef, renCull, draws, env, sun, optsRef, optsCull, width, height);
    }

    private void VerifyHdrpSinglePassAndPrepassCoherence()
    {
        const int width = 128;
        const int height = 128;
        var prepOpts = Scene3DShaderPrepareOptions.Default with { ScenePipeline = RenderPipelineKind.Hdrp };

        var hdrpInstMat = PrepareHdrpInstancedGBufferMaterial(prepOpts);
        var hdrpSingleMat = PrepareHdrpSolidGBufferMaterial(prepOpts);

        var draws = new List<Scene3DShaderDraw>
        {
            // HDRP GBuffer occluder wall
            new(0, MaterialKey: 2, MeshKey: 1, WorldUnity: Matrix4x4.CreateScale(2.8f, 2.4f, 0.2f) * Matrix4x4.CreateTranslation(0f, 0f, 2.1f), ViewDepth: 3.9f, CastShadows: 0, ReceiveShadows: 0)
        };
        int idx = 1;
        for (int i = 0; i < 6; i++)
        {
            float x = -2.3f + i * 0.92f;
            float z = (i == 0 || i == 5) ? 1.6f : -0.9f;
            draws.Add(new(idx++, MaterialKey: 1, MeshKey: 1,
                WorldUnity: Matrix4x4.CreateScale(0.55f, 0.55f, 0.55f) * Matrix4x4.CreateTranslation(x, 0f, z),
                ViewDepth: 6f - z, CastShadows: 0, ReceiveShadows: 0, RenderingLayerMask: (i & 1) == 0 ? 1u : 2u));
        }

        var env = CreateHdrpEnvironment();
        var sun = new Scene3DLightInfo("Sun", LightType.Directional, Vector3.Normalize(new Vector3(0.35f, -0.8f, -0.45f)), Vector3.One, 2.2f, 0f, true);
        var optsRef = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false, EnableGpuOcclusionCulling = false };
        var optsCull = optsRef with { EnableGpuOcclusionCulling = true };

        // A) HDRP Single-Pass GBuffer (DepthPrepass skipped)
        using (var devRef = new D3D11PreviewDevice())
        using (var renRef = new D3D11ShaderPreviewRenderer.SceneRenderer(devRef))
        using (var devCull = new D3D11PreviewDevice())
        using (var renCull = new D3D11ShaderPreviewRenderer.SceneRenderer(devCull))
        {
            foreach (var r in new[] { renRef, renCull })
            {
                r.AddMaterial(1, hdrpInstMat);
                r.AddMaterial(2, hdrpSingleMat);
                AddCompactBoxMesh(r, meshKey: 1);
            }
            RunThreeFrameCoherenceSequence("HDRP (Single-Pass GBuffer + Instanced)", renRef, renCull, draws, env, sun, optsRef, optsCull, width, height);
        }

        // B) HDRP DepthPrepass + GBuffer (ForceHdrpDepthPrepass = true)
        using (var devRef = new D3D11PreviewDevice())
        using (var renRef = new D3D11ShaderPreviewRenderer.SceneRenderer(devRef) { ForceHdrpDepthPrepass = true })
        using (var devCull = new D3D11PreviewDevice())
        using (var renCull = new D3D11ShaderPreviewRenderer.SceneRenderer(devCull) { ForceHdrpDepthPrepass = true })
        {
            foreach (var r in new[] { renRef, renCull })
            {
                r.AddMaterial(1, hdrpInstMat);
                r.AddMaterial(2, hdrpSingleMat);
                AddCompactBoxMesh(r, meshKey: 1);
            }
            RunThreeFrameCoherenceSequence("HDRP (DepthPrepass + GBuffer + Instanced)", renRef, renCull, draws, env, sun, optsRef, optsCull, width, height, expectStaticFrame1RescueSkip: false);
        }
    }

    private void VerifyFallbackPbrInstancedAndSingleCoherence()
    {
        const int width = 128;
        const int height = 128;

        var wallMat = new FallbackPbrMaterialData(
            BaseColorLinear: new Vector4(0.30f, 0.32f, 0.36f, 1f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 0.1f,
            Smoothness: 0.4f,
            IsDoubleSided: true);
        var instMat = new FallbackPbrMaterialData(
            BaseColorLinear: new Vector4(0.86f, 0.44f, 0.18f, 1f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 0.25f,
            Smoothness: 0.65f,
            IsDoubleSided: false);

        var draws = new List<Scene3DShaderDraw>
        {
            // Singleton occluder wall
            new(0, MaterialKey: -1, MeshKey: 1, WorldUnity: Matrix4x4.CreateScale(3.0f, 2.5f, 0.2f) * Matrix4x4.CreateTranslation(0f, 0f, 2.1f), ViewDepth: 3.9f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 0)
        };
        int idx = 1;
        // 18 instanced Fallback PBR boxes (6 visible in front/sides + 12 hidden behind wall)
        for (int i = 0; i < 6; i++)
        {
            float x = -2.5f + i * 1.0f;
            float y = (i % 2 == 0) ? 0.6f : -0.6f;
            float z = (i == 0 || i == 5) ? 1.5f : 2.6f; // foreground & side visible
            draws.Add(new(idx++, MaterialKey: -2, MeshKey: 1,
                WorldUnity: Matrix4x4.CreateScale(0.45f, 0.45f, 0.45f) * Matrix4x4.CreateTranslation(x, y, z),
                ViewDepth: 6f - z, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 0));
        }
        for (int r = 0; r < 3; r++)
        {
            for (int c = 0; c < 4; c++)
            {
                float x = -0.9f + c * 0.6f;
                float y = -0.6f + r * 0.6f;
                float z = -0.7f - r * 0.35f;
                draws.Add(new(idx++, MaterialKey: -2, MeshKey: 1,
                    WorldUnity: Matrix4x4.CreateScale(0.42f, 0.42f, 0.42f) * Matrix4x4.CreateTranslation(x, y, z),
                    ViewDepth: 6f - z, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 0));
            }
        }

        var env = new Scene3DEnvironmentInfo { ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal };
        var sun = new Scene3DLightInfo("Sun", LightType.Directional, Vector3.Normalize(new Vector3(0.35f, -0.8f, -0.45f)), Vector3.One, 2.0f, 0f, true);
        var optsRef = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false, EnableGpuOcclusionCulling = false };
        var optsCull = optsRef with { EnableGpuOcclusionCulling = true };

        using var devRef = new D3D11PreviewDevice();
        using var renRef = new D3D11ShaderPreviewRenderer.SceneRenderer(devRef);
        using var devCull = new D3D11PreviewDevice();
        using var renCull = new D3D11ShaderPreviewRenderer.SceneRenderer(devCull);

        foreach (var r in new[] { renRef, renCull })
        {
            r.SetFallbackMaterial(-1, wallMat);
            r.SetFallbackMaterial(-2, instMat);
            AddCompactBoxMesh(r, meshKey: 1);
        }

        RunThreeFrameCoherenceSequence("Fallback PBR (StructuredBuffer Indirect Instanced + Single)", renRef, renCull, draws, env, sun, optsRef, optsCull, width, height);
    }

    private void RunThreeFrameCoherenceSequence(
        string label,
        D3D11ShaderPreviewRenderer.SceneRenderer renRef,
        D3D11ShaderPreviewRenderer.SceneRenderer renCull,
        IReadOnlyList<Scene3DShaderDraw> draws,
        Scene3DEnvironmentInfo env,
        Scene3DLightInfo sun,
        Scene3DShaderRenderOptions optsRef,
        Scene3DShaderRenderOptions optsCull,
        int width,
        int height,
        bool expectStaticFrame1RescueSkip = true)
    {
        FreeFlyCameraState[] cameras =
        [
            CreateCamera(new Vector3(0f, 0.25f, 6.0f), pitchRad: -0.04f, yawRad: MathF.PI),
            CreateCamera(new Vector3(0f, 0.25f, 6.0f), pitchRad: -0.04f, yawRad: MathF.PI),
            CreateCamera(new Vector3(2.4f, 0.35f, 5.5f), pitchRad: -0.06f, yawRad: MathF.PI + 0.34f)
        ];

        for (int f = 0; f < cameras.Length; f++)
        {
            var cam = cameras[f];
            var (view, proj, eye) = ConvertCamera(cam, (float)width / height);
            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
                Scene3DSceneBuilder.FinalizeSceneLights([sun], env), true, env, cam.Position);

            var refFrame = renRef.Render(draws, view, proj, eye, width, height, f * 0.016f, CancellationToken.None, optsRef, lighting, cam.NearPlane, cam.FarPlane);
            var cullFrame = renCull.Render(draws, view, proj, eye, width, height, f * 0.016f, CancellationToken.None, optsCull, lighting, cam.NearPlane, cam.FarPlane);

            int lit = CountLitPixels(cullFrame.RgbaPixels);
            int diff = CountDifferentPixels(refFrame.RgbaPixels, cullFrame.RgbaPixels, out int maxDelta);
            _output.WriteLine($"{label} Frame {f}: lit={lit}, diff={diff}, maxDelta={maxDelta}, hiZ={renCull.LastGpuHiZBuildActive}, rescue={renCull.LastGpuPhase2RescueDispatched}, indirect={renCull.LastIndirectDrawCount}");

            Assert.True(lit > 500, $"{label} Frame {f}: expected > 500 lit pixels, got {lit}.");
            Assert.True(renCull.LastGpuHiZBuildActive, $"{label} Frame {f}: expected LastGpuHiZBuildActive == true.");
            Assert.True(renCull.LastIndirectDrawCount > 0, $"{label} Frame {f}: expected LastIndirectDrawCount > 0.");
            if (f == 1 && expectStaticFrame1RescueSkip)
            {
                Assert.False(renCull.LastGpuPhase2RescueDispatched, $"{label} Frame {f}: static camera with static meshes should skip two-pass rescue even when Time advances.");
            }
            else if (f == 1 || f >= 2)
            {
                Assert.True(renCull.LastGpuPhase2RescueDispatched, $"{label} Frame {f}: expected LastGpuPhase2RescueDispatched == true.");
            }
            Assert.Equal(0, diff);
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static bool IsD3D11Available()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var dev = new D3D11PreviewDevice();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static FreeFlyCameraState CreateCamera(Vector3 pos, float pitchRad, float yawRad) => new()
    {
        Position = pos,
        PitchRadians = pitchRad,
        YawRadians = yawRad,
        NearPlane = 0.2f,
        FarPlane = 200f
    };

    private static (Matrix4x4 View, Matrix4x4 Projection, Vector3 Eye) ConvertCamera(FreeFlyCameraState cam, float aspect) =>
        D3D11ShaderPreviewRenderer.ConvertSceneCamera(cam.ComputeViewMatrix(), cam.ComputeProjectionMatrix(aspect), cam.Position);

    private static bool IsReversedZProjection(in Matrix4x4 proj) =>
        MathF.Abs(proj.M33) < 0.5f && proj.M43 > 0f;

    private static void ExtractFrustumPlanes(in Matrix4x4 vp, bool reversedZ, Span<Vector4> planes)
    {
        var c0 = new Vector4(vp.M11, vp.M21, vp.M31, vp.M41);
        var c1 = new Vector4(vp.M12, vp.M22, vp.M32, vp.M42);
        var c2 = new Vector4(vp.M13, vp.M23, vp.M33, vp.M43);
        var c3 = new Vector4(vp.M14, vp.M24, vp.M34, vp.M44);
        planes[0] = c3 + c0;
        planes[1] = c3 - c0;
        planes[2] = c3 + c1;
        planes[3] = c3 - c1;
        planes[4] = reversedZ ? c3 - c2 : c2;
        planes[5] = reversedZ ? c2 : c3 - c2;
    }

    private static GpuCullInstanceInput MakeCullInstance(Vector3 minW, Vector3 maxW, uint index) => new()
    {
        AabbMin = minW,
        BatchIndex = 0u,
        AabbMax = maxW,
        LocalIndex = index,
        GlobalPayloadIndex = index,
        Flags = 0u
    };

    private static GpuTextureHandle BuildHiZFromDepthArray(
        D3D11PreviewDevice device,
        GpuComputePipelineHandle hiZPipe,
        float[] depthValues,
        int width,
        int height,
        bool reversedZ,
        out int mip0W,
        out int mip0H,
        out int mipCount)
    {
        byte[] bytes = MemoryMarshal.AsBytes(depthValues.AsSpan()).ToArray();
        var sub = new[] { new PreviewTextureSubresource(0, bytes.Length, width * sizeof(float), bytes.Length) };
        var srcTex = device.CreateTexture(
            new PreviewTextureDesc(width, height, PreviewTextureFormat.R32Float, PreviewTextureUsage.ShaderResource),
            bytes, sub);

        mip0W = Math.Max(1, width >> 1);
        mip0H = Math.Max(1, height >> 1);
        mipCount = PreviewTextureFormatInfo.ComputeFullMipCount(mip0W, mip0H);
        var hiZTex = device.CreateTexture(new PreviewTextureDesc(
            mip0W, mip0H, PreviewTextureFormat.R32Float,
            PreviewTextureUsage.ShaderResource | PreviewTextureUsage.UnorderedAccess,
            MipLevels: mipCount));
        var cb = device.CreateBuffer<HiZBuildCb>([default], PreviewBufferKind.Constant, mutable: true);

        device.ClearBindings();
        device.BindComputePipeline(hiZPipe);
        for (int mip = 0; mip < mipCount; mip++)
        {
            int srcW = mip == 0 ? width : Math.Max(1, mip0W >> (mip - 1));
            int srcH = mip == 0 ? height : Math.Max(1, mip0H >> (mip - 1));
            int dstW = Math.Max(1, mip0W >> mip);
            int dstH = Math.Max(1, mip0H >> mip);
            device.UpdateBuffer<HiZBuildCb>(cb, [new HiZBuildCb
            {
                SrcWidth = (uint)srcW,
                SrcHeight = (uint)srcH,
                DstWidth = (uint)dstW,
                DstHeight = (uint)dstH,
                IsReversedZ = reversedZ ? 1u : 0u
            }]);
            device.SetConstantBuffer(ShaderPreviewProgramKind.Compute, HiZBuildCb.Slot, cb);
            device.SetComputeOutput(0, default(GpuTextureHandle));
            if (mip == 0) device.SetTexture(ShaderPreviewProgramKind.Compute, 0, srcTex);
            else device.SetTextureMip(ShaderPreviewProgramKind.Compute, 0, hiZTex, mip - 1);
            device.SetComputeOutputMip(0, hiZTex, mip);
            device.Dispatch((uint)((dstW + 7) >> 3), (uint)((dstH + 7) >> 3), 1u);
        }
        device.ClearBindings();
        device.DestroyBuffer(cb);
        device.DestroyTexture(srcTex);
        return hiZTex;
    }

    private static (int Pass0Count, int Pass1Count, int[] States) ReadCullCountersViaPixelShader(
        D3D11PreviewDevice device,
        GpuIndirectBufferHandle indirectArgs,
        GpuComputeBufferHandle visState)
    {
        byte[] vs = CompileHlsl("""
            struct VsIn { float4 pos : POSITION; };
            float4 main(VsIn i) : SV_POSITION { return float4(i.pos.xyz, 1.0); }
            """, "main", "vs_5_0");
        byte[] ps = CompileHlsl("""
            Buffer<uint> IndirectArgs : register(t0);
            StructuredBuffer<uint> VisState : register(t1);
            float4 main(float4 pos : SV_POSITION) : SV_Target0 {
                uint x = (uint)pos.x;
                uint val = 0u;
                if (x == 0u) val = IndirectArgs[1];
                else if (x == 1u) val = IndirectArgs[6];
                else if (x >= 2u && x < 10u) val = VisState[x - 2u];
                return float4((float)val / 255.0, 0.0, 0.0, 1.0);
            }
            """, "main", "ps_5_0");

        var pipe = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
            Vertex: new ShaderPreviewStage(vs, [], []),
            Fragment: new ShaderPreviewStage(ps, [], []),
            State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Always, ZWrite = false },
            VertexAttributes: [new PreviewVertexAttribute("POSITION", 0, 0, 4)],
            VertexStride: ShaderPreviewRenderer.VertexStride));
        var rt = device.CreateTexture(new PreviewTextureDesc(16, 1, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
        var depth = device.CreateTexture(new PreviewTextureDesc(16, 1, PreviewTextureFormat.Depth32Float,
            PreviewTextureUsage.DepthStencil));

        var quadVerts = new ShaderPreviewRenderer.Vertex[]
        {
            new(new(-1f, -1f, 0.5f, 1f), Vector4.Zero, Vector4.Zero, Vector4.One, Vector4.Zero, BlendWeights: Vector4.UnitX),
            new(new( 1f, -1f, 0.5f, 1f), Vector4.Zero, Vector4.Zero, Vector4.One, Vector4.Zero, BlendWeights: Vector4.UnitX),
            new(new( 1f,  1f, 0.5f, 1f), Vector4.Zero, Vector4.Zero, Vector4.One, Vector4.Zero, BlendWeights: Vector4.UnitX),
            new(new(-1f,  1f, 0.5f, 1f), Vector4.Zero, Vector4.Zero, Vector4.One, Vector4.Zero, BlendWeights: Vector4.UnitX)
        };
        var vb = device.CreateBuffer<ShaderPreviewRenderer.Vertex>(quadVerts, PreviewBufferKind.Vertex);
        var ib = device.CreateBuffer<uint>([0, 1, 2, 0, 2, 3], PreviewBufferKind.Index);

        device.ClearBindings();
        device.SetRenderPass(new PreviewRenderPassDesc(rt, depth, pipe, 0, 0, 16, 1));
        device.SetGeometry(vb, ib, ShaderPreviewRenderer.VertexStride, PreviewPrimitiveTopology.TriangleList);
        device.SetIndirectArgumentsBuffer(ShaderPreviewProgramKind.Pixel, 0, indirectArgs);
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, 1, visState);
        device.DrawIndexed(6);
        device.ClearBindings();

        byte[] px = device.ReadPixels(rt, 16, 1, PreviewTextureFormat.Rgba8Unorm);
        int pass0Count = px[0];
        int pass1Count = px[4];
        var states = new int[8];
        for (int i = 0; i < 8; i++)
        {
            states[i] = px[(2 + i) * 4];
        }

        device.DestroyGraphicsPipeline(pipe);
        device.DestroyTexture(rt);
        device.DestroyTexture(depth);
        device.DestroyBuffer(vb);
        device.DestroyBuffer(ib);
        return (pass0Count, pass1Count, states);
    }

    private static Scene3DEnvironmentInfo CreateHdrpEnvironment() => new()
    {
        ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
        HdrpSettings = new Scene3DHdrpFrameSettings(
            LightLayers: false,
            Decals: false,
            DecalBufferCount: 0,
            DecalLayers: false,
            DecalDrawDistance: 100f),
        HdrpVolumes = new Scene3DHdrpVolumeStack(
            DefaultProfile: null,
            Volumes:
            [
                new Scene3DHdrpVolume(
                    IsGlobal: true,
                    Priority: 0f,
                    Weight: 1f,
                    BlendDistance: 0f,
                    Layer: 0,
                    VisualEnvironment: new(Scene3DHdrpSkyType.None),
                    Exposure: new(Mode: Scene3DHdrpExposureMode.Fixed, FixedExposure: 0f),
                    Tonemapping: new(Scene3DHdrpTonemappingMode.None),
                    ShadowSettings: new(
                        MaxShadowDistance: 60f,
                        CascadeShadowSplitCount: 4,
                        CascadeShadowSplit0: 0.08f,
                        CascadeShadowSplit1: 0.20f,
                        CascadeShadowSplit2: 0.45f),
                    AmbientOcclusion: null)
            ])
    };

    private static void ComputeBounds(ShaderPreviewRenderer.Vertex[] verts, out Vector3 min, out Vector3 max)
    {
        min = new Vector3(float.PositiveInfinity);
        max = new Vector3(float.NegativeInfinity);
        for (int i = 0; i < verts.Length; i++)
        {
            var p = new Vector3(verts[i].Position.X, verts[i].Position.Y, verts[i].Position.Z);
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
        }
    }

    private static void AddUnitQuadMesh(D3D11ShaderPreviewRenderer.SceneRenderer renderer, int meshKey)
    {
        var verts = new ShaderPreviewRenderer.Vertex[]
        {
            new(new(-1f, -1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), Vector4.One, new(0f, 0f, 0f, 0f), BlendWeights: Vector4.UnitX),
            new(new( 1f, -1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), Vector4.One, new(1f, 0f, 0f, 0f), BlendWeights: Vector4.UnitX),
            new(new( 1f,  1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), Vector4.One, new(1f, 1f, 0f, 0f), BlendWeights: Vector4.UnitX),
            new(new(-1f,  1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), Vector4.One, new(0f, 1f, 0f, 0f), BlendWeights: Vector4.UnitX)
        };
        uint[] indices = [0, 1, 2, 0, 2, 3];
        renderer.AddMesh(meshKey, verts, indices);
    }

    private static void AddCompactBoxMesh(D3D11ShaderPreviewRenderer.SceneRenderer renderer, int meshKey)
    {
        BuildUnitBox(out var verts, out var indices, extended: false);
        renderer.AddMesh(meshKey, verts, indices);
    }

    private static void BuildUnitBox(out ShaderPreviewRenderer.Vertex[] vertices, out uint[] indices, bool extended)
    {
        const float h = 0.5f;
        var vList = new List<ShaderPreviewRenderer.Vertex>(24);
        var iList = new List<uint>(36);

        void AddFace(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, Vector3 n, Vector4 color)
        {
            uint b = (uint)vList.Count;
            Vector4 uv0Base = extended ? new(0f, 0f, 0.35f, 0f) : Vector4.Zero;
            Vector4 uv2 = extended ? new(0.25f, 0.65f, 0f, 0f) : Vector4.Zero;
            vList.Add(new(new(p0, 1f), new(n, 0f), new(1f, 0f, 0f, 1f), color, uv0Base + new Vector4(0f, 0f, 0f, 0f), Uv1: new(0f, 0f, 0f, 0f), Uv2: uv2, BlendWeights: Vector4.UnitX));
            vList.Add(new(new(p1, 1f), new(n, 0f), new(1f, 0f, 0f, 1f), color, uv0Base + new Vector4(1f, 0f, 0f, 0f), Uv1: new(1f, 0f, 0f, 0f), Uv2: uv2, BlendWeights: Vector4.UnitX));
            vList.Add(new(new(p2, 1f), new(n, 0f), new(1f, 0f, 0f, 1f), color, uv0Base + new Vector4(1f, 1f, 0f, 0f), Uv1: new(1f, 1f, 0f, 0f), Uv2: uv2, BlendWeights: Vector4.UnitX));
            vList.Add(new(new(p3, 1f), new(n, 0f), new(1f, 0f, 0f, 1f), color, uv0Base + new Vector4(0f, 1f, 0f, 0f), Uv1: new(0f, 1f, 0f, 0f), Uv2: uv2, BlendWeights: Vector4.UnitX));
            iList.AddRange([b, b + 1, b + 2, b, b + 2, b + 3]);
        }

        Vector4 cA = extended ? new(1.25f, 0.45f, 0.20f, 1f) : new(64f / 255f, 192f / 255f, 128f / 255f, 1f);
        Vector4 cB = extended ? new(0.35f, 1.15f, 0.80f, 1f) : new(192f / 255f, 128f / 255f, 64f / 255f, 1f);
        AddFace(new(-h, -h,  h), new( h, -h,  h), new( h,  h,  h), new(-h,  h,  h), new(0, 0, 1), cA);
        AddFace(new( h, -h, -h), new(-h, -h, -h), new(-h,  h, -h), new( h,  h, -h), new(0, 0, -1), cB);
        AddFace(new(-h,  h,  h), new( h,  h,  h), new( h,  h, -h), new(-h,  h, -h), new(0, 1, 0), cA);
        AddFace(new(-h, -h, -h), new( h, -h, -h), new( h, -h,  h), new(-h, -h,  h), new(0, -1, 0), cB);
        AddFace(new( h, -h,  h), new( h, -h, -h), new( h,  h, -h), new( h,  h,  h), new(1, 0, 0), cA);
        AddFace(new(-h, -h, -h), new(-h, -h,  h), new(-h,  h,  h), new(-h,  h, -h), new(-1, 0, 0), cB);

        vertices = vList.ToArray();
        indices = iList.ToArray();
    }

    private static ShaderPreviewTexture CreateSolidTexture2D(int w, int h, byte r, byte g, byte b)
    {
        byte[] px = new byte[w * h * 4];
        for (int i = 0; i < px.Length; i += 4)
        {
            px[i] = r;
            px[i + 1] = g;
            px[i + 2] = b;
            px[i + 3] = 255;
        }
        return new ShaderPreviewTexture(w, h, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, px, 1, 1, 1, 0f);
    }

    private static ShaderPreviewScene PrepareTexelSizeProbeMaterial(ShaderPreviewTexture mainTex)
    {
        const string vsHlsl = """
            cbuffer UnityPerDraw : register(b0) { float4x4 unity_ObjectToWorld; };
            cbuffer UnityPerFrame : register(b1) { float4x4 unity_MatrixVP; };
            struct VsIn { float4 pos : POSITION; float2 uv : TEXCOORD0; };
            struct VsOut { float4 svPos : SV_POSITION; float2 uv : TEXCOORD0; };
            VsOut main(VsIn v) {
                VsOut o;
                o.svPos = mul(unity_MatrixVP, mul(unity_ObjectToWorld, float4(v.pos.xyz, 1.0)));
                o.uv = v.uv;
                return o;
            }
            """;
        const string psHlsl = """
            cbuffer UnityPerMaterial : register(b0) { float4 _MainTex_TexelSize; };
            Texture2D _MainTex : register(t0);
            SamplerState sampler_MainTex : register(s0);
            struct PsIn { float4 svPos : SV_POSITION; float2 uv : TEXCOORD0; };
            float4 main(PsIn i) : SV_Target0 {
                float4 tex = _MainTex.Sample(sampler_MainTex, i.uv);
                return float4(tex.r, saturate(_MainTex_TexelSize.z / 512.0), saturate(_MainTex_TexelSize.w / 256.0), 1.0);
            }
            """;
        var vsStage = new ShaderPreviewStage(CompileHlsl(vsHlsl, "main", "vs_5_0"),
            [
                new ShaderPreviewBuffer("UnityPerDraw", 0, 64, [new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0)]),
                new ShaderPreviewBuffer("UnityPerFrame", 1, 64, [new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0)])
            ], []);
        var psStage = new ShaderPreviewStage(CompileHlsl(psHlsl, "main", "ps_5_0"),
            [new ShaderPreviewBuffer("UnityPerMaterial", 0, 16, [new ShaderPreviewParameter("_MainTex_TexelSize", 0, 1, 4, false, 1, 0)])],
            [new ShaderPreviewTextureBinding("_MainTex", 0, 0, ShaderPreviewTextureDimension.Texture2D)]);
        var pass = new SyntheticPassDef("ForwardBase", "ForwardBase", [([], vsStage)], [([], psStage)])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
        };
        var sub = new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), "", [pass]);
        var texDefaults = new Dictionary<string, string>(StringComparer.Ordinal) { ["_MainTex"] = "white" };
        var scene = ShaderPreviewService.PrepareFromReader(
            new SyntheticShaderPreviewReader("Synthetic/TexelSizeProbe", [sub], texDefaults: texDefaults),
            sceneOptions: Scene3DShaderPrepareOptions.Default with { ProjectLinearColorSpace = true });
        var textures = new Dictionary<string, ShaderPreviewTexture>(scene.Textures, StringComparer.Ordinal) { ["_MainTex"] = mainTex };
        return scene with { Textures = textures };
    }

    private static ShaderPreviewScene PrepareSimpleSkyboxMaterial(ShaderPreviewTexture tex)
    {
        const string vsHlsl = """
            cbuffer UnityPerDraw : register(b0) { float4x4 unity_ObjectToWorld; };
            cbuffer UnityPerFrame : register(b1) { float4x4 unity_MatrixVP; };
            struct VsIn { float4 pos : POSITION; float2 uv : TEXCOORD0; };
            struct VsOut { float4 svPos : SV_POSITION; float2 uv : TEXCOORD0; };
            VsOut main(VsIn v) {
                VsOut o;
                o.svPos = mul(unity_MatrixVP, mul(unity_ObjectToWorld, float4(v.pos.xyz, 1.0)));
                o.uv = v.uv;
                return o;
            }
            """;
        const string psHlsl = """
            Texture2D _MainTex : register(t0);
            SamplerState sampler_MainTex : register(s0);
            struct PsIn { float4 svPos : SV_POSITION; float2 uv : TEXCOORD0; };
            float4 main(PsIn i) : SV_Target0 { return float4(_MainTex.Sample(sampler_MainTex, i.uv).rgb, 1.0); }
            """;
        var vsStage = new ShaderPreviewStage(CompileHlsl(vsHlsl, "main", "vs_5_0"),
            [
                new ShaderPreviewBuffer("UnityPerDraw", 0, 64, [new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0)]),
                new ShaderPreviewBuffer("UnityPerFrame", 1, 64, [new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0)])
            ], []);
        var psStage = new ShaderPreviewStage(CompileHlsl(psHlsl, "main", "ps_5_0"), [],
            [new ShaderPreviewTextureBinding("_MainTex", 0, 0, ShaderPreviewTextureDimension.Texture2D)]);
        var pass = new LegacyShaderPreviewPass(
            "Skybox/Simple", "Skybox", "", [],
            new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = false },
            vsStage, psStage);
        var light = new ShaderPreviewLight(Vector3.Normalize(new Vector3(0.4f, 0.8f, 0.4f)), Vector3.One);
        return new ShaderPreviewScene(
            ShaderName: "Skybox/Simple",
            Geometry: ShaderPreviewGeometry.Skybox,
            IsAnimated: false,
            Operations: [new ShaderPreviewDraw(pass, light, -1)],
            AmbientLinear: new Vector3(0.2f),
            Lights: [light],
            Values: new Dictionary<string, Vector4>(StringComparer.Ordinal),
            Textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal) { ["_MainTex"] = tex },
            UnusedMaterialKeywords: [],
            LightingPass: BuiltInLightingPass.None,
            ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal))
        {
            RenderQueue = 1000
        };
    }

    private static ShaderPreviewScene PrepareUrpVertexAttrMaterial()
    {
        const string vsHlsl = """
            cbuffer UnityPerDraw : register(b0) { float4x4 unity_ObjectToWorld; };
            cbuffer UnityPerFrame : register(b1) { float4x4 unity_MatrixVP; };
            struct VsIn { float4 pos : POSITION; float3 norm : NORMAL; float4 col : COLOR; float4 uv0 : TEXCOORD0; float2 uv2 : TEXCOORD2; };
            struct VsOut { float4 svPos : SV_POSITION; float4 color : COLOR0; };
            VsOut main(VsIn v) {
                VsOut o;
                o.svPos = mul(unity_MatrixVP, mul(unity_ObjectToWorld, float4(v.pos.xyz, 1.0)));
                float3 wn = normalize(mul((float3x3)unity_ObjectToWorld, v.norm));
                float ndl = saturate(dot(wn, normalize(float3(0.3, 0.85, 0.45)))) * 0.65 + 0.35;
                float3 c = saturate(v.col.rgb * 0.55 + float3(v.uv0.x * 0.25, v.uv0.y * 0.25, v.uv0.z * 0.5 + v.uv2.x * 0.5));
                o.color = float4(c * ndl, 1.0);
                return o;
            }
            """;
        var vsStage = new ShaderPreviewStage(CompileHlsl(vsHlsl, "main", "vs_5_0"),
            [
                new ShaderPreviewBuffer("UnityPerDraw", 0, 64, [new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0)]),
                new ShaderPreviewBuffer("UnityPerFrame", 1, 64, [new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0)])
            ], []);
        var psStage = BuildVertexColorPsStage();
        var fwdPass = new SyntheticPassDef("UniversalForward", "UniversalForward", [([], vsStage)], [([], psStage)])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Back, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
        };
        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "", [fwdPass]);
        return ShaderPreviewService.PrepareFromReader(new SyntheticShaderPreviewReader("Synthetic/UrpVertexAttr", [sub]),
            sceneOptions: Scene3DShaderPrepareOptions.Default with { ScenePipeline = RenderPipelineKind.Urp });
    }

    private static ShaderPreviewScene PrepareBuiltinSolidMaterial(Vector4 color) =>
        PrepareSolidColorMaterial("Synthetic/BuiltinSolid", "ForwardBase", "ForwardBase", null, RenderPipelineKind.BuiltIn, color, transparent: false);

    private static ShaderPreviewScene PrepareBuiltinTransparentMaterial(Vector4 color) =>
        PrepareSolidColorMaterial("Synthetic/BuiltinTransparent", "ForwardBase", "ForwardBase", null, RenderPipelineKind.BuiltIn, color, transparent: true);

    private static ShaderPreviewScene PrepareUrpSolidMaterial(Vector4 color) =>
        PrepareSolidColorMaterial("Synthetic/UrpSolid", "UniversalForward", "UniversalForward", "UniversalPipeline", RenderPipelineKind.Urp, color, transparent: false);

    private static ShaderPreviewScene PrepareSolidColorMaterial(
        string name, string passName, string lightMode, string? pipelineTag, RenderPipelineKind pipelineKind, Vector4 color, bool transparent)
    {
        const string vsHlsl = """
            cbuffer UnityPerDraw : register(b0) { float4x4 unity_ObjectToWorld; };
            cbuffer UnityPerFrame : register(b1) { float4x4 unity_MatrixVP; };
            struct VsIn { float4 pos : POSITION; float3 norm : NORMAL; };
            struct VsOut { float4 svPos : SV_POSITION; float3 wn : TEXCOORD0; };
            VsOut main(VsIn v) {
                VsOut o;
                o.svPos = mul(unity_MatrixVP, mul(unity_ObjectToWorld, float4(v.pos.xyz, 1.0)));
                o.wn = normalize(mul((float3x3)unity_ObjectToWorld, v.norm));
                return o;
            }
            """;
        const string psHlsl = """
            cbuffer UnityPerMaterial : register(b0) { float4 _BaseColor; };
            struct PsIn { float4 svPos : SV_POSITION; float3 wn : TEXCOORD0; };
            float4 main(PsIn i) : SV_Target0 {
                float ndl = saturate(dot(normalize(i.wn), normalize(float3(0.35, 0.80, 0.45)))) * 0.55 + 0.45;
                return float4(_BaseColor.rgb * ndl, _BaseColor.a);
            }
            """;
        var vsStage = new ShaderPreviewStage(CompileHlsl(vsHlsl, "main", "vs_5_0"),
            [
                new ShaderPreviewBuffer("UnityPerDraw", 0, 64, [new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0)]),
                new ShaderPreviewBuffer("UnityPerFrame", 1, 64, [new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0)])
            ], []);
        var psStage = new ShaderPreviewStage(CompileHlsl(psHlsl, "main", "ps_5_0"),
            [new ShaderPreviewBuffer("UnityPerMaterial", 0, 16, [new ShaderPreviewParameter("_BaseColor", 0, 1, 4, false, 1, 0)])], []);
        var state = transparent
            ? new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Off,
                ZTest = ShaderPreviewDepth.LEqual,
                ZWrite = false,
                Blend = true,
                Source = ShaderPreviewBlend.SrcAlpha,
                Destination = ShaderPreviewBlend.OneMinusSrcAlpha
            }
            : new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true };
        var pass = new SyntheticPassDef(passName, lightMode, [([], vsStage)], [([], psStage)]) { State = state };
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (pipelineTag != null) tags["RenderPipeline"] = pipelineTag;
        if (transparent)
        {
            tags["Queue"] = "Transparent";
            tags["RenderType"] = "Transparent";
        }
        var sub = new ShaderPreviewSubShader(tags, "", [pass]);
        var values = new Dictionary<string, Vector4>(StringComparer.Ordinal) { ["_BaseColor"] = color };
        return ShaderPreviewService.PrepareFromReader(new SyntheticShaderPreviewReader(name, [sub], values: values),
            sceneOptions: Scene3DShaderPrepareOptions.Default with { ScenePipeline = pipelineKind });
    }

    private static ShaderPreviewScene PrepareBuiltinInstancedMaterial()
    {
        const int maxInst = 64;
        const string nonInstVsHlsl = """
            cbuffer UnityPerDraw : register(b0) { float4x4 unity_ObjectToWorld; float4x4 unity_WorldToObject; };
            cbuffer UnityPerFrame : register(b1) { float4x4 unity_MatrixVP; };
            struct VsIn { float4 pos : POSITION; float3 norm : NORMAL; };
            struct VsOut { float4 svPos : SV_POSITION; float4 color : COLOR0; };
            VsOut main(VsIn v) {
                VsOut o;
                o.svPos = mul(unity_MatrixVP, mul(unity_ObjectToWorld, float4(v.pos.xyz, 1.0)));
                float3 wn = normalize(mul(v.norm, (float3x3)unity_WorldToObject));
                float ndl = saturate(dot(wn, normalize(float3(0.4, 0.82, 0.4)))) * 0.7 + 0.3;
                o.color = float4((wn * 0.35 + 0.55) * ndl, 1.0);
                return o;
            }
            """;
        const string instVsHlsl = """
            cbuffer UnityInstancing_PerDraw0 : register(b0) {
                float4x4 unity_ObjectToWorldArray[64];
                float4x4 unity_WorldToObjectArray[64];
            };
            cbuffer UnityPerFrame : register(b1) { float4x4 unity_MatrixVP; };
            cbuffer UnityDrawCallInfo : register(b2) { uint unity_BaseInstanceID; uint unity_InstanceCount; uint2 _pad; };
            struct VsIn { float4 pos : POSITION; float3 norm : NORMAL; uint instId : SV_InstanceID; };
            struct VsOut { float4 svPos : SV_POSITION; float4 color : COLOR0; };
            VsOut main(VsIn v) {
                VsOut o;
                uint id = v.instId + unity_BaseInstanceID;
                o.svPos = mul(unity_MatrixVP, mul(unity_ObjectToWorldArray[id], float4(v.pos.xyz, 1.0)));
                float3 wn = normalize(mul(v.norm, (float3x3)unity_WorldToObjectArray[id]));
                float ndl = saturate(dot(wn, normalize(float3(0.4, 0.82, 0.4)))) * 0.7 + 0.3;
                o.color = float4((wn * 0.35 + 0.55) * ndl, 1.0);
                return o;
            }
            """;

        var frameCb = new ShaderPreviewBuffer("UnityPerFrame", 1, 64, [new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0)]);
        var drawInfoCb = new ShaderPreviewBuffer("UnityDrawCallInfo", 2, 16,
            [
                new ShaderPreviewParameter("unity_BaseInstanceID", 5, 1, 1, false, 1, 0),
                new ShaderPreviewParameter("unity_InstanceCount", 5, 1, 1, false, 1, 4)
            ]);
        var nonInstPerDraw = new ShaderPreviewBuffer("UnityPerDraw", 0, 128,
            [
                new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
                new ShaderPreviewParameter("unity_WorldToObject", 0, 4, 4, true, 1, 64)
            ]);
        var instPerDraw = new ShaderPreviewBuffer("UnityInstancing_PerDraw0", 0, maxInst * 128,
            [
                new ShaderPreviewParameter("unity_ObjectToWorldArray", 0, 4, 4, true, maxInst, 0),
                new ShaderPreviewParameter("unity_WorldToObjectArray", 0, 4, 4, true, maxInst, maxInst * 64)
            ])
        {
            InstancedArrays =
            [
                new ShaderPreviewInstancedArray("unity_ObjectToWorldArray", 0, 64, maxInst,
                    [new ShaderPreviewInstancedMember("unity_ObjectToWorldArray", 0, 4, 4, true, 1, 0)]),
                new ShaderPreviewInstancedArray("unity_WorldToObjectArray", maxInst * 64, 64, maxInst,
                    [new ShaderPreviewInstancedMember("unity_WorldToObjectArray", 0, 4, 4, true, 1, 0)])
            ]
        };

        var nonInstVs = new ShaderPreviewStage(CompileHlsl(nonInstVsHlsl, "main", "vs_5_0"), [nonInstPerDraw, frameCb], []);
        var instVs = new ShaderPreviewStage(CompileHlsl(instVsHlsl, "main", "vs_5_0"), [instPerDraw, frameCb, drawInfoCb], []);
        var ps = BuildVertexColorPsStage();
        var pass = new SyntheticPassDef("ForwardBase", "ForwardBase",
            [([], nonInstVs), (["INSTANCING_ON"], instVs)],
            [([], ps), (["INSTANCING_ON"], ps)])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Back, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
        };
        var sub = new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), "", [pass]);
        return ShaderPreviewService.PrepareFromReader(new SyntheticShaderPreviewReader("Synthetic/BuiltinInstanced", [sub]),
            sceneOptions: Scene3DShaderPrepareOptions.Default);
    }

    private static ShaderPreviewScene PrepareUrpInstancedMaterial()
    {
        const int maxInst = 64;
        const string nonInstVsHlsl = """
            cbuffer UnityPerDraw : register(b0) { float4x4 unity_ObjectToWorld; float4x4 unity_WorldToObject; };
            cbuffer UnityPerFrame : register(b1) { float4x4 unity_MatrixVP; };
            cbuffer UnityPerMaterial : register(b2) { float4 _BaseColor; };
            struct VsIn { float4 pos : POSITION; float3 norm : NORMAL; };
            struct VsOut { float4 svPos : SV_POSITION; float4 color : COLOR0; };
            VsOut main(VsIn v) {
                VsOut o;
                o.svPos = mul(unity_MatrixVP, mul(unity_ObjectToWorld, float4(v.pos.xyz, 1.0)));
                float3 wn = normalize(mul(v.norm, (float3x3)unity_WorldToObject));
                float ndl = saturate(dot(wn, normalize(float3(0.4, 0.82, 0.4)))) * 0.65 + 0.35;
                o.color = float4(_BaseColor.rgb * ndl, 1.0);
                return o;
            }
            """;
        const string instVsHlsl = """
            struct PerDrawInst { float4x4 unity_ObjectToWorld; float4x4 unity_WorldToObject; };
            cbuffer UnityInstancing_PerDraw0 : register(b0) { PerDrawInst unity_Builtins0Array[64]; };
            cbuffer UnityPerFrame : register(b1) { float4x4 unity_MatrixVP; };
            cbuffer UnityInstancing_Props : register(b2) { float4 _BaseColorArray[64]; };
            cbuffer UnityDrawCallInfo : register(b3) { uint unity_BaseInstanceID; uint unity_InstanceCount; uint2 _pad; };
            struct VsIn { float4 pos : POSITION; float3 norm : NORMAL; uint instId : SV_InstanceID; };
            struct VsOut { float4 svPos : SV_POSITION; float4 color : COLOR0; };
            VsOut main(VsIn v) {
                VsOut o;
                uint id = v.instId + unity_BaseInstanceID;
                o.svPos = mul(unity_MatrixVP, mul(unity_Builtins0Array[id].unity_ObjectToWorld, float4(v.pos.xyz, 1.0)));
                float3 wn = normalize(mul(v.norm, (float3x3)unity_Builtins0Array[id].unity_WorldToObject));
                float ndl = saturate(dot(wn, normalize(float3(0.4, 0.82, 0.4)))) * 0.65 + 0.35;
                o.color = float4(_BaseColorArray[id].rgb * ndl, 1.0);
                return o;
            }
            """;

        var frameCb = new ShaderPreviewBuffer("UnityPerFrame", 1, 64, [new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0)]);
        var drawInfoCb = new ShaderPreviewBuffer("UnityDrawCallInfo", 3, 16,
            [
                new ShaderPreviewParameter("unity_BaseInstanceID", 5, 1, 1, false, 1, 0),
                new ShaderPreviewParameter("unity_InstanceCount", 5, 1, 1, false, 1, 4)
            ]);
        var nonInstPerDraw = new ShaderPreviewBuffer("UnityPerDraw", 0, 128,
            [
                new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
                new ShaderPreviewParameter("unity_WorldToObject", 0, 4, 4, true, 1, 64)
            ]);
        var nonInstMat = new ShaderPreviewBuffer("UnityPerMaterial", 2, 16,
            [new ShaderPreviewParameter("_BaseColor", 0, 1, 4, false, 1, 0)]);
        var instPerDraw = new ShaderPreviewBuffer("UnityInstancing_PerDraw0", 0, maxInst * 128,
            [
                new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
                new ShaderPreviewParameter("unity_WorldToObject", 0, 4, 4, true, 1, 64)
            ])
        {
            InstancedArrays =
            [
                new ShaderPreviewInstancedArray("unity_Builtins0Array", 0, 128, maxInst,
                [
                    new ShaderPreviewInstancedMember("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
                    new ShaderPreviewInstancedMember("unity_WorldToObject", 0, 4, 4, true, 1, 64)
                ])
            ]
        };
        var instProps = new ShaderPreviewBuffer("UnityInstancing_Props", 2, maxInst * 16,
            [new ShaderPreviewParameter("_BaseColorArray", 0, 1, 4, false, maxInst, 0)])
        {
            InstancedArrays =
            [
                new ShaderPreviewInstancedArray("_BaseColorArray", 0, 16, maxInst,
                    [new ShaderPreviewInstancedMember("_BaseColorArray", 0, 1, 4, false, 1, 0)])
            ]
        };

        var nonInstVs = new ShaderPreviewStage(CompileHlsl(nonInstVsHlsl, "main", "vs_5_0"), [nonInstPerDraw, frameCb, nonInstMat], []);
        var instVs = new ShaderPreviewStage(CompileHlsl(instVsHlsl, "main", "vs_5_0"), [instPerDraw, frameCb, instProps, drawInfoCb], []);
        var ps = BuildVertexColorPsStage();
        var pass = new SyntheticPassDef("UniversalForward", "UniversalForward",
            [([], nonInstVs), (["INSTANCING_ON"], instVs)],
            [([], ps), (["INSTANCING_ON"], ps)])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Back, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
        };
        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "", [pass]);
        var values = new Dictionary<string, Vector4>(StringComparer.Ordinal) { ["_BaseColor"] = new Vector4(0.92f, 0.72f, 0.25f, 1f) };
        return ShaderPreviewService.PrepareFromReader(new SyntheticShaderPreviewReader("Synthetic/UrpInstanced", [sub], values: values),
            sceneOptions: Scene3DShaderPrepareOptions.Default with { ScenePipeline = RenderPipelineKind.Urp });
    }

    private static ShaderPreviewScene PrepareUrpDeferredGBufferMaterial()
    {
        const string vsHlsl = """
            cbuffer UnityPerDraw : register(b0) { float4x4 unity_ObjectToWorld; };
            cbuffer UnityPerFrame : register(b1) { float4x4 unity_MatrixVP; };
            struct VsIn { float4 pos : POSITION; float3 norm : NORMAL; };
            struct VsOut { float4 svPos : SV_POSITION; float3 wn : TEXCOORD0; };
            VsOut main(VsIn v) {
                VsOut o;
                o.svPos = mul(unity_MatrixVP, mul(unity_ObjectToWorld, float4(v.pos.xyz, 1.0)));
                o.wn = normalize(mul((float3x3)unity_ObjectToWorld, v.norm));
                return o;
            }
            """;
        const string psHlsl = """
            struct PsIn { float4 svPos : SV_POSITION; float3 wn : TEXCOORD0; };
            struct GBufferOut { float4 rt0 : SV_Target0; float4 rt1 : SV_Target1; float4 rt2 : SV_Target2; float4 rt3 : SV_Target3; };
            GBufferOut main(PsIn i) {
                GBufferOut o;
                o.rt0 = float4(0.12, 0.85, 0.28, 1.0);
                o.rt1 = float4(0.0, 0.0, 0.0, 1.0);
                o.rt2 = float4(normalize(i.wn), 0.5);
                o.rt3 = float4(0.04, 0.04, 0.04, 1.0);
                return o;
            }
            """;
        var vs = new ShaderPreviewStage(CompileHlsl(vsHlsl, "main", "vs_5_0"),
            [
                new ShaderPreviewBuffer("UnityPerDraw", 0, 64, [new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0)]),
                new ShaderPreviewBuffer("UnityPerFrame", 1, 64, [new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0)])
            ], []);
        var ps = new ShaderPreviewStage(CompileHlsl(psHlsl, "main", "ps_5_0"), [], []);
        var pass = new SyntheticPassDef("GBuffer", "UniversalGBuffer", [([], vs)], [([], ps)])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Back, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
        };
        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "", [pass]);
        return ShaderPreviewService.PrepareFromReader(new SyntheticShaderPreviewReader("Synthetic/UrpDeferred", [sub]),
            sceneOptions: Scene3DShaderPrepareOptions.Default with { ScenePipeline = RenderPipelineKind.Urp });
    }

    private static ShaderPreviewScene PrepareHdrpSolidGBufferMaterial(Scene3DShaderPrepareOptions options)
    {
        const string gbufVsHlsl = """
            cbuffer UnityPerDraw : register(b0) { float4x4 unity_ObjectToWorld; };
            cbuffer ShaderVariablesGlobal : register(b1) { float4x4 _ViewProjMatrix; float4 _WorldSpaceCameraPos_Internal; };
            struct VsIn { float4 pos : POSITION; float3 norm : NORMAL; };
            struct VsOut { float4 svPos : SV_POSITION; float4 color : COLOR0; };
            VsOut main(VsIn v) {
                VsOut o;
                float4 wp = mul(unity_ObjectToWorld, float4(v.pos.xyz, 1.0));
                wp.xyz -= _WorldSpaceCameraPos_Internal.xyz;
                o.svPos = mul(_ViewProjMatrix, wp);
                o.color = float4(0.26, 0.28, 0.34, 1.0);
                return o;
            }
            """;
        var perDraw = new ShaderPreviewBuffer("UnityPerDraw", 0, 64, [new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0)]);
        var globalCb = new ShaderPreviewBuffer("ShaderVariablesGlobal", 1, 80,
            [
                new ShaderPreviewParameter("_ViewProjMatrix", 0, 4, 4, true, 1, 0),
                new ShaderPreviewParameter("_WorldSpaceCameraPos_Internal", 0, 1, 4, false, 1, 64)
            ]);
        var vs = new ShaderPreviewStage(CompileHlsl(gbufVsHlsl, "main", "vs_5_0"), [perDraw, globalCb], []);
        var gbufPs = BuildHdrpGBufferPsStage();
        var depthPs = BuildEmptyDepthPsStage();
        var passes = new List<ShaderPreviewPassDefinition>
        {
            new SyntheticPassDef("GBuffer", "GBuffer", [([], vs)], [([], gbufPs)])
            {
                State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Equal, ZWrite = true }
            },
            new SyntheticPassDef("DepthOnly", "DepthOnly", [([], vs)], [([], depthPs)])
            {
                State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
            }
        };
        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
            "", passes);
        return ShaderPreviewService.PrepareFromReader(new SyntheticShaderPreviewReader("Synthetic/HdrpSolidGBuffer", [sub]), sceneOptions: options);
    }

    private static ShaderPreviewScene PrepareHdrpInstancedGBufferMaterial(Scene3DShaderPrepareOptions options)
    {
        const int maxInst = 64;
        const string nonInstVsHlsl = """
            cbuffer UnityPerDraw : register(b0) { float4x4 unity_ObjectToWorld; float4x4 unity_WorldToObject; uint4 unity_RenderingLayer; };
            cbuffer ShaderVariablesGlobal : register(b1) { float4x4 _ViewProjMatrix; float4 _WorldSpaceCameraPos_Internal; };
            struct VsIn { float4 pos : POSITION; float3 norm : NORMAL; };
            struct VsOut { float4 svPos : SV_POSITION; float4 color : COLOR0; };
            VsOut main(VsIn v) {
                VsOut o;
                float4 wp = mul(unity_ObjectToWorld, float4(v.pos.xyz, 1.0));
                wp.xyz -= _WorldSpaceCameraPos_Internal.xyz;
                o.svPos = mul(_ViewProjMatrix, wp);
                float3 wn = normalize(mul(v.norm, (float3x3)unity_WorldToObject));
                float tint = (unity_RenderingLayer.x > 1u) ? 0.9 : 0.4;
                o.color = float4(saturate(wn * 0.35 + 0.5) * float3(1.0, tint, 0.8), 1.0);
                return o;
            }
            """;
        const string instVsHlsl = """
            struct PerDrawInst { float4x4 unity_ObjectToWorld; float4x4 unity_WorldToObject; uint4 unity_RenderingLayer; };
            cbuffer UnityInstancing_PerDraw0 : register(b0) { PerDrawInst unity_Builtins0Array[64]; };
            cbuffer ShaderVariablesGlobal : register(b1) { float4x4 _ViewProjMatrix; float4 _WorldSpaceCameraPos_Internal; };
            cbuffer UnityDrawCallInfo : register(b2) { uint unity_BaseInstanceID; uint unity_InstanceCount; uint2 _pad; };
            struct VsIn { float4 pos : POSITION; float3 norm : NORMAL; uint instId : SV_InstanceID; };
            struct VsOut { float4 svPos : SV_POSITION; float4 color : COLOR0; };
            VsOut main(VsIn v) {
                VsOut o;
                uint id = v.instId + unity_BaseInstanceID;
                float4 wp = mul(unity_Builtins0Array[id].unity_ObjectToWorld, float4(v.pos.xyz, 1.0));
                wp.xyz -= _WorldSpaceCameraPos_Internal.xyz;
                o.svPos = mul(_ViewProjMatrix, wp);
                float3 wn = normalize(mul(v.norm, (float3x3)unity_Builtins0Array[id].unity_WorldToObject));
                float tint = (unity_Builtins0Array[id].unity_RenderingLayer.x > 1u) ? 0.9 : 0.4;
                o.color = float4(saturate(wn * 0.35 + 0.5) * float3(1.0, tint, 0.8), 1.0);
                return o;
            }
            """;

        var globalCb = new ShaderPreviewBuffer("ShaderVariablesGlobal", 1, 80,
            [
                new ShaderPreviewParameter("_ViewProjMatrix", 0, 4, 4, true, 1, 0),
                new ShaderPreviewParameter("_WorldSpaceCameraPos_Internal", 0, 1, 4, false, 1, 64)
            ]);
        var drawInfoCb = new ShaderPreviewBuffer("UnityDrawCallInfo", 2, 16,
            [
                new ShaderPreviewParameter("unity_BaseInstanceID", 5, 1, 1, false, 1, 0),
                new ShaderPreviewParameter("unity_InstanceCount", 5, 1, 1, false, 1, 4)
            ]);
        var nonInstPerDraw = new ShaderPreviewBuffer("UnityPerDraw", 0, 144,
            [
                new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
                new ShaderPreviewParameter("unity_WorldToObject", 0, 4, 4, true, 1, 64),
                new ShaderPreviewParameter("unity_RenderingLayer", 5, 1, 4, false, 1, 128)
            ]);
        var instPerDraw = new ShaderPreviewBuffer("UnityInstancing_PerDraw0", 0, maxInst * 144,
            [
                new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
                new ShaderPreviewParameter("unity_WorldToObject", 0, 4, 4, true, 1, 64),
                new ShaderPreviewParameter("unity_RenderingLayer", 5, 1, 4, false, 1, 128)
            ])
        {
            InstancedArrays =
            [
                new ShaderPreviewInstancedArray("unity_Builtins0Array", 0, 144, maxInst,
                [
                    new ShaderPreviewInstancedMember("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
                    new ShaderPreviewInstancedMember("unity_WorldToObject", 0, 4, 4, true, 1, 64),
                    new ShaderPreviewInstancedMember("unity_RenderingLayer", 5, 1, 4, false, 1, 128)
                ])
            ]
        };

        var nonInstVs = new ShaderPreviewStage(CompileHlsl(nonInstVsHlsl, "main", "vs_5_0"), [nonInstPerDraw, globalCb], []);
        var instVs = new ShaderPreviewStage(CompileHlsl(instVsHlsl, "main", "vs_5_0"), [instPerDraw, globalCb, drawInfoCb], []);
        var gbufPs = BuildHdrpGBufferPsStage();
        var depthPs = BuildEmptyDepthPsStage();
        var passes = new List<ShaderPreviewPassDefinition>
        {
            new SyntheticPassDef("GBuffer", "GBuffer",
                [([], nonInstVs), (["INSTANCING_ON"], instVs)],
                [([], gbufPs), (["INSTANCING_ON"], gbufPs)])
            {
                State = new ShaderPreviewState { Cull = ShaderPreviewCull.Back, ZTest = ShaderPreviewDepth.Equal, ZWrite = true }
            },
            new SyntheticPassDef("DepthOnly", "DepthOnly",
                [([], nonInstVs), (["INSTANCING_ON"], instVs)],
                [([], depthPs), (["INSTANCING_ON"], depthPs)])
            {
                State = new ShaderPreviewState { Cull = ShaderPreviewCull.Back, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
            }
        };
        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
            "", passes);
        return ShaderPreviewService.PrepareFromReader(new SyntheticShaderPreviewReader("Synthetic/HdrpInstancedGBuffer", [sub]), sceneOptions: options);
    }

    private static ShaderPreviewStage BuildVertexColorPsStage() =>
        new(CompileHlsl("""
            struct PsIn { float4 svPos : SV_POSITION; float4 color : COLOR0; };
            float4 main(PsIn i) : SV_Target0 { return i.color; }
            """, "main", "ps_5_0"), [], []);

    private static ShaderPreviewStage BuildEmptyDepthPsStage() =>
        new(CompileHlsl("void main(float4 p : SV_POSITION) { }", "main", "ps_5_0"), [], []);

    private static ShaderPreviewStage BuildHdrpGBufferPsStage() =>
        new(CompileHlsl("""
            struct PsIn { float4 svPos : SV_POSITION; float4 color : COLOR0; };
            struct GBufferOut { float4 rt0 : SV_Target0; float4 rt1 : SV_Target1; float4 rt2 : SV_Target2; float4 rt3 : SV_Target3; };
            GBufferOut main(PsIn i) {
                GBufferOut o;
                o.rt0 = float4(i.color.rgb, 1.0);
                o.rt1 = float4(0.0, 0.0, 136.0 / 255.0, 0.55);
                o.rt2 = float4(0.0, 0.0, 0.0, 0.0);
                o.rt3 = float4(2048.0, 1.0, 1024.0, 0.0);
                return o;
            }
            """, "main", "ps_5_0"), [], []);

    private static int CountLitPixels(byte[] pixels)
    {
        int lit = 0;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            if (pixels[i] > 5 || pixels[i + 1] > 5 || pixels[i + 2] > 5) lit++;
        }
        return lit;
    }

    private static int CountRedDominantPixels(byte[] pixels)
    {
        int count = 0;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            if (pixels[i] > 160 && pixels[i] > pixels[i + 1] + 90 && pixels[i] > pixels[i + 2] + 90) count++;
        }
        return count;
    }

    private static int CountDifferentPixels(byte[] a, byte[] b, out int maxChannelDelta)
    {
        Assert.Equal(a.Length, b.Length);
        int diff = 0;
        int maxDelta = 0;
        for (int i = 0; i < a.Length; i += 4)
        {
            int localMax = Math.Max(
                Math.Max(Math.Abs(a[i] - b[i]), Math.Abs(a[i + 1] - b[i + 1])),
                Math.Max(Math.Abs(a[i + 2] - b[i + 2]), Math.Abs(a[i + 3] - b[i + 3])));
            if (localMax > 0)
            {
                diff++;
                if (localMax > maxDelta) maxDelta = localMax;
            }
        }
        maxChannelDelta = maxDelta;
        return diff;
    }

    private sealed record SyntheticPassDef(
        string passName,
        string mode,
        (string[] Keywords, ShaderPreviewStage Stage)[] vertexVariants,
        (string[] Keywords, ShaderPreviewStage Stage)[] pixelVariants)
        : ShaderPreviewPassDefinition(PassType.Normal, passName, mode, "", [0], [0])
    {
        public string Mode { get; } = mode;
        public (string[] Keywords, ShaderPreviewStage Stage)[] VertexVariants { get; } = vertexVariants;
        public (string[] Keywords, ShaderPreviewStage Stage)[] PixelVariants { get; } = pixelVariants;
        public ShaderPreviewState State { get; init; } = new();
    }

    private sealed class SyntheticShaderPreviewReader : ShaderPreviewReader
    {
        private readonly Dictionary<string, Vector4> _values;
        private readonly Dictionary<string, string> _texDefaults;

        internal SyntheticShaderPreviewReader(
            string name,
            IReadOnlyList<ShaderPreviewSubShader> subShaders,
            Dictionary<string, Vector4>? values = null,
            Dictionary<string, string>? texDefaults = null)
        {
            Name = name;
            SubShaders = subShaders;
            _values = values ?? new Dictionary<string, Vector4>(StringComparer.Ordinal);
            _texDefaults = texDefaults ?? new Dictionary<string, string>(StringComparer.Ordinal);
        }

        public override string Name { get; }
        public override IReadOnlyDictionary<string, Vector4> Values => _values;
        public override IReadOnlyDictionary<string, string> TextureDefaults => _texDefaults;
        public override IReadOnlyDictionary<string, string> Dependencies { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlySet<string> PropertyKeywords { get; } = new HashSet<string>(StringComparer.Ordinal);
        public override IReadOnlyList<ShaderPreviewSubShader> SubShaders { get; }

        protected override IEnumerable<IReadOnlyList<string>> GetVariantKeywords(ShaderPreviewPassDefinition pass, ShaderPreviewProgramKind kind)
        {
            if (pass is not SyntheticPassDef def) return [];
            return kind switch
            {
                ShaderPreviewProgramKind.Vertex => def.VertexVariants.Select(static v => (IReadOnlyList<string>)v.Keywords),
                ShaderPreviewProgramKind.Pixel => def.PixelVariants.Select(static p => (IReadOnlyList<string>)p.Keywords),
                _ => []
            };
        }

        public override LegacyShaderPreviewPass PreparePass(
            ShaderPreviewSubShader subShader,
            ShaderPreviewPassDefinition pass,
            IReadOnlySet<string> enabledKeywords,
            IReadOnlyDictionary<string, Vector4> values)
        {
            var def = (SyntheticPassDef)pass;
            var vMatch = MatchVariants(def.VertexVariants, static v => v.Keywords, enabledKeywords, pass, ShaderPreviewProgramKind.Vertex)[0];
            var pMatch = MatchVariants(def.PixelVariants, static p => p.Keywords, enabledKeywords, pass, ShaderPreviewProgramKind.Pixel)[0];
            var merged = vMatch.Keywords.Concat(pMatch.Keywords).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            return new LegacyShaderPreviewPass(Name, def.Name, def.Mode, merged, def.State, vMatch.Stage, pMatch.Stage);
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
            int hr = D3DCompile(srcBytes, (nuint)srcBytes.Length, "gpu_occlusion_tests.hlsl", 0, 0, entryPoint, target, 1u << 15, 0, out codeBlob, out errBlob);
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
