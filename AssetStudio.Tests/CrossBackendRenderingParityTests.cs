#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.SpirV;
using AssetStudio.Avalonia.Services.VisualComparison;
using AssetStudio.Avalonia.Services.Vulkan;
using Xunit;
using Xunit.Abstractions;
using Mat4 = System.Numerics.Matrix4x4;
using Vec2 = System.Numerics.Vector2;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

[Collection("ProjectCloseMemoryRelease")]
public sealed class CrossBackendRenderingParityTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    private readonly record struct BackendChoice(ShaderPreviewBackendKind Kind, bool ForceSoftware);

    [StructLayout(LayoutKind.Sequential)]
    private struct ParityVertex
    {
        public Vec3 Position;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NumericInputsCb
    {
        public Vec4 FloatsA;
        public uint UDivNum;
        public uint UDivDen;
        public uint BitVal;
        public uint Pad0;
    }

    private static BackendChoice[] GetRequiredBackends()
    {
        var choices = new List<BackendChoice>(3);
        if (OperatingSystem.IsWindows())
        {
            Assert.True(
                Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Direct3D11),
                "Direct3D11 backend must be available on Windows.");
            choices.Add(new(ShaderPreviewBackendKind.Direct3D11, false));
        }

        if (Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Vulkan, forceSoftware: false))
        {
            choices.Add(new(ShaderPreviewBackendKind.Vulkan, false));
        }
        else if (Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Vulkan, forceSoftware: true))
        {
            choices.Add(new(ShaderPreviewBackendKind.Vulkan, true));
        }
        else
        {
            Assert.Fail("Vulkan backend must be available (hardware or software).");
        }

        if (Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.OpenGL, forceSoftware: false))
        {
            choices.Add(new(ShaderPreviewBackendKind.OpenGL, false));
        }
        else if (Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.OpenGL, forceSoftware: true))
        {
            choices.Add(new(ShaderPreviewBackendKind.OpenGL, true));
        }
        else
        {
            Assert.Fail("OpenGL backend must be available (hardware or software).");
        }

        return choices.ToArray();
    }

    private static IShaderPreviewDevice CreateDevice(BackendChoice backend) =>
        Scene3DVisualCaptureService.CreateHeadlessDevice(backend.Kind, backend.ForceSoftware);

    private static void ValidateSpirV(byte[] spirv, string label, string targetEnv = "vulkan1.1")
    {
        bool ok = SpirVExternalValidator.TryValidateWithSpirVVal(spirv, targetEnv, out string? diagnostics, out bool toolAvailable);
        Assert.True(toolAvailable, "spirv-val must be installed and available on this host.");
        Assert.True(ok, $"{label}: spirv-val failed: {diagnostics}");
    }

    private static float MeanAbsDiffRgba8(byte[] a, byte[] b)
    {
        Assert.Equal(a.Length, b.Length);
        double sum = 0;
        int pixels = a.Length / 4;
        for (int i = 0; i < a.Length; i += 4)
        {
            sum += Math.Abs(a[i] - b[i])
                 + Math.Abs(a[i + 1] - b[i + 1])
                 + Math.Abs(a[i + 2] - b[i + 2]);
        }
        return (float)(sum / (pixels * 3.0));
    }

    private static GpuGraphicsPipelineHandle CreateSimpleQuadPipeline(
        IShaderPreviewDevice device,
        byte[] vsDxbc,
        byte[] psDxbc,
        PreviewTextureFormat colorFormat = PreviewTextureFormat.Rgba8Unorm,
        bool depthWrite = false,
        ShaderPreviewDepth zTest = ShaderPreviewDepth.Always)
    {
        return device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
            Vertex: new ShaderPreviewStage(vsDxbc, [], []),
            Fragment: new ShaderPreviewStage(psDxbc, [], []),
            State: new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Off,
                ZTest = zTest,
                ZWrite = depthWrite,
                Blend = false
            },
            VertexAttributes: [new PreviewVertexAttribute("POSITION", 0, 0, 3, PreviewVertexAttributeFormat.Float)],
            VertexStride: Marshal.SizeOf<ParityVertex>(),
            ColorTargetFormats: [colorFormat]));
    }

    private static byte[] RenderFullscreen(
        IShaderPreviewDevice device,
        byte[] vsDxbc,
        byte[] psDxbc,
        int width,
        int height,
        PreviewTextureFormat rtFormat,
        Action<IShaderPreviewDevice>? bindExtras = null)
    {
        ParityVertex[] quad =
        [
            new() { Position = new Vec3(-1f, -1f, 0.5f) },
            new() { Position = new Vec3( 3f, -1f, 0.5f) },
            new() { Position = new Vec3(-1f,  3f, 0.5f) }
        ];
        uint[] indices = [0u, 1u, 2u];
        var vb = device.CreateBuffer<ParityVertex>(quad, PreviewBufferKind.Vertex);
        var ib = device.CreateBuffer<uint>(indices, PreviewBufferKind.Index);
        var rt = device.CreateTexture(new PreviewTextureDesc(width, height, rtFormat,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        var pipe = CreateSimpleQuadPipeline(device, vsDxbc, psDxbc, rtFormat);
        try
        {
            device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipe, 0, 0, width, height));
            device.SetGeometry(vb, ib, Marshal.SizeOf<ParityVertex>(), PreviewPrimitiveTopology.TriangleList);
            bindExtras?.Invoke(device);
            device.DrawIndexed(3, 0);
            device.ClearBindings();
            return device.ReadPixels(rt, width, height, rtFormat);
        }
        finally
        {
            device.DestroyGraphicsPipeline(pipe);
            device.DestroyTexture(rt);
            device.DestroyBuffer(ib);
            device.DestroyBuffer(vb);
        }
    }

    private static void AssertChannelNear(byte actual, float expected01, string label, int tolerance = 3)
    {
        int expectedByte = (int)MathF.Round(Math.Clamp(expected01, 0f, 1f) * 255f);
        Assert.True(
            Math.Abs(actual - expectedByte) <= tolerance,
            $"{label}: expected ~{expectedByte} ({expected01:F3}), got {actual}.");
    }

    [Fact]
    public void CrossBackendSceneParity_HdrpAndSyntheticReferenceScenes_MatchPairwiseAcrossAllThreeBackends()
    {
        const int w = 192;
        const int h = 108;
        var service = new Scene3DVisualCaptureService();
        var backends = GetRequiredBackends();

        var scenes = new (string Name, SyntheticVisualReferenceScene Scene)[]
        {
            ("HdrpExterior", HdrpVisualReferenceBuilder.BuildReferenceScene(HdrpReferenceSceneKind.Exterior, w, h)),
            ("HdrpInterior", HdrpVisualReferenceBuilder.BuildReferenceScene(HdrpReferenceSceneKind.Interior, w, h)),
            ("SyntheticAllProbes", SyntheticVisualReferenceBuilder.BuildReferenceScene(w, h, animationTimeSeconds: 0.25f, particleSimulationTimeSeconds: 0.25f))
        };

        foreach (var (sceneName, scene) in scenes)
        {
            var captures = new Dictionary<ShaderPreviewBackendKind, VisualCaptureResult>();
            foreach (var backend in backends)
            {
                var cap = service.CaptureSyntheticScene(scene, new VisualCaptureRequest(
                    Backend: backend.Kind,
                    ForceSoftware: backend.ForceSoftware,
                    Width: w,
                    Height: h,
                    EnableShadows: true,
                    EnableSkybox: true,
                    EnableFog: true,
                    CaptureHdrPixels: true));
                Assert.True(cap.RenderedDrawCount > 0, $"{sceneName}/{backend.Kind}: expected rendered draws.");
                Assert.Equal(w * h * 4, cap.Image.Rgba8.Length);
                double meanLuma = 0;
                for (int i = 0; i < cap.Image.Rgba8.Length; i += 4)
                {
                    meanLuma += 0.2126 * cap.Image.Rgba8[i] + 0.7152 * cap.Image.Rgba8[i + 1] + 0.0722 * cap.Image.Rgba8[i + 2];
                }
                meanLuma /= w * h;
                Assert.True(meanLuma > 1.0 && meanLuma < 254.0, $"{sceneName}/{backend.Kind}: unexpected mean luminance {meanLuma:F2}.");
                captures[backend.Kind] = cap;
            }

            for (int i = 0; i < backends.Length; i++)
            {
                for (int j = i + 1; j < backends.Length; j++)
                {
                    var a = backends[i].Kind;
                    var b = backends[j].Kind;
                    float mad = MeanAbsDiffRgba8(captures[a].Image.Rgba8, captures[b].Image.Rgba8);
                    _output.WriteLine($"{sceneName}: {a} vs {b} meanAbsDiff={mad:F2}");
                    Assert.True(mad < 8.0f, $"{sceneName}: {a} vs {b} diverged (meanAbsDiff={mad:F2}).");
                }
            }
        }
    }

    [Fact]
    public void ShaderNumericParity_SampleCBroadcastSaturationDiv0BitfieldNanResinfoCullDistAndTypedStride_AcrossBackends()
    {
        const string fsVsHlsl = """
            struct VsIn { float3 pos : POSITION; };
            float4 main(VsIn input) : SV_Position { return float4(input.pos, 1.0); }
            """;
        byte[] fsVsDxbc = CompileHlslDxbc(fsVsHlsl, "main", "vs_5_0");

        // Verify sample_c_lz broadcast across all four channels (.y, .z, .w == .x).
        const string sampleCPsHlsl = """
            Texture2D<float> gShadow : register(t0);
            SamplerComparisonState gCmp : register(s0);
            float4 main(float4 pos : SV_Position) : SV_Target0
            {
                float4 s = gShadow.SampleCmpLevelZero(gCmp, float2(0.5, 0.5), 0.5);
                return float4(s.x, s.y, s.z, s.w);
            }
            """;
        byte[] sampleCPsDxbc = CompileHlslDxbc(sampleCPsHlsl, "main", "ps_5_0");
        byte[] sampleCSpv = VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(sampleCPsDxbc), VulkanShaderTargetProfile.DefaultVulkan11);
        ValidateSpirV(sampleCSpv, "SampleCBroadcastPs");
        var sampleCGlsl = DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(fsVsDxbc, sampleCPsDxbc, GlslTargetProfile.OpenGl45Core));
        Assert.Contains("vec4(texture", sampleCGlsl.Fragment!.GlslSource, StringComparison.Ordinal);

        // Verify ftoi/ftou boundary saturation, udiv by zero, bitfield extraction, min/max/saturate NaN handling, and structured buffer stride on real GPUs.
        const string numericPsHlsl = """
            cbuffer NumCb : register(b0)
            {
                float4 uA;
                uint uNum;
                uint uDen;
                uint uBit;
                uint uPad0;
            };
            StructuredBuffer<float2> gTyped2 : register(t0);
            float4 main(float4 pos : SV_Position) : SV_Target0
            {
                int siMax = (int)uA.x;
                int siMin = (int)uA.y;
                int siNan = (int)uA.z;
                uint uiInf = (uint)uA.w;
                uint q = uNum / uDen;
                uint bfeU = (uBit >> 30) & 0xFFu;
                float nMin = min(uA.z, 0.4);
                float nMax = max(uA.z, 0.6);
                float nSat = saturate(uA.z);
                uint structCount = 0;
                uint structStride = 0;
                gTyped2.GetDimensions(structCount, structStride);
                float2 t1 = gTyped2[1];
                bool intOk = (siMax == 2147483647) && (siMin == -2147483648) && (siNan == 0) && (uiInf == 4294967295u);
                bool divAndMetaOk = (q == 4294967295u) && (structCount == 2u) && (structStride == 8u) && (bfeU == 3u);
                float r = intOk ? 1.0 : 0.0;
                float g = divAndMetaOk ? 1.0 : 0.0;
                float b = saturate(nMin + nMax + nSat - 1.0 + t1.y);
                return float4(r, g, b, 1.0);
            }
            """;
        byte[] numericPsDxbc = CompileHlslDxbc(numericPsHlsl, "main", "ps_5_0");
        ValidateSpirV(VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(numericPsDxbc), VulkanShaderTargetProfile.DefaultVulkan11), "NumericEdgeCasesPs");

        // Validate RawBuffer resinfo byte length and typed Buffer<float2> stride via both SPIR-V and GLSL translators.
        const string resinfoCsHlsl = """
            ByteAddressBuffer gRaw : register(t0);
            Buffer<float2> gBuf2 : register(t1);
            RWStructuredBuffer<uint> gOut : register(u0);
            [numthreads(1, 1, 1)]
            void main(uint3 id : SV_DispatchThreadID)
            {
                uint byteLen = 0;
                gRaw.GetDimensions(byteLen);
                uint elemCount = 0;
                gBuf2.GetDimensions(elemCount);
                gOut[0] = byteLen + elemCount + (uint)(gBuf2.Load(1).y * 100.0);
            }
            """;
        byte[] resinfoCsDxbc = CompileHlslDxbc(resinfoCsHlsl, "main", "cs_5_0");
        ValidateSpirV(VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(resinfoCsDxbc), VulkanShaderTargetProfile.DefaultVulkan11), "RawResinfoAndTypedBufCs");
        var resinfoGlsl = DxbcToGlslTranslator.TranslateCompute(new DxbcComputeTranslationRequest(resinfoCsDxbc, GlslTargetProfile.OpenGl45Core));
        Assert.Contains(".data.length()) * 4u", resinfoGlsl.Compute.GlslSource, StringComparison.Ordinal);

        // Validate cull distance and hull multi-component tess factors via both SPIR-V and GLSL translators.
        const string cullVsHlsl = """
            struct VsOut { float4 pos : SV_Position; float cull0 : SV_CullDistance0; };
            VsOut main(float3 pos : POSITION)
            {
                VsOut o;
                o.pos = float4(pos, 1.0);
                o.cull0 = pos.x + 0.5;
                return o;
            }
            """;
        byte[] cullVsDxbc = CompileHlslDxbc(cullVsHlsl, "main", "vs_5_0");
        var cullProfile = VulkanShaderTargetProfile.DefaultVulkan11 with { SupportsCullDistance = true };
        ValidateSpirV(VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(cullVsDxbc), cullProfile), "CullDistanceVs");
        var cullGlsl = DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(cullVsDxbc, sampleCPsDxbc, GlslTargetProfile.OpenGl45Core));
        Assert.Contains("gl_CullDistance", cullGlsl.Vertex.GlslSource, StringComparison.Ordinal);

        const string hsHlsl = """
            struct Cp { float3 pos : POSITION; };
            struct HsConst { float edges[3] : SV_TessFactor; float inside : SV_InsideTessFactor; };
            HsConst PatchConst(InputPatch<Cp, 3> p)
            {
                HsConst o;
                o.edges[0] = 2.0; o.edges[1] = 3.0; o.edges[2] = 4.0; o.inside = 2.0;
                return o;
            }
            [domain("tri")]
            [partitioning("integer")]
            [outputtopology("triangle_cw")]
            [outputcontrolpoints(3)]
            [patchconstantfunc("PatchConst")]
            Cp main(InputPatch<Cp, 3> p, uint id : SV_OutputControlPointID) { return p[id]; }
            """;
        byte[] hsDxbc = CompileHlslDxbc(hsHlsl, "main", "hs_5_0");
        ValidateSpirV(VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(hsDxbc), VulkanShaderTargetProfile.DefaultVulkan11 with { SupportsTessellationShader = true }), "MultiTessFactorHs");

        byte[] passDepthData = new byte[4 * 4];
        MemoryMarshal.Cast<byte, float>(passDepthData.AsSpan()).Fill(1.0f);
        byte[] failDepthData = new byte[4 * 4];
        MemoryMarshal.Cast<byte, float>(failDepthData.AsSpan()).Fill(0.0f);
        Vec2[] typed2Data = [new(0.1f, 0.2f), new(0.3f, 0.75f)];

        var cbData = new NumericInputsCb
        {
            FloatsA = new Vec4(2147483648.0f, -2147483648.0f, float.NaN, 4294967296.0f),
            UDivNum = 7u,
            UDivDen = 0u,
            BitVal = 0xC000_0000u,
            Pad0 = 0u
        };

        foreach (var backend in GetRequiredBackends())
        {
            using var device = CreateDevice(backend);
            using (device.EnterContextScope())
            {
                var cmpSamp = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 0, WrapMode: 1, Comparison: true, ComparisonFunc: ShaderPreviewDepth.LEqual));
                var passDepthTex = device.CreateTexture(
                    new PreviewTextureDesc(2, 2, PreviewTextureFormat.R32Float, PreviewTextureUsage.ShaderResource),
                    passDepthData,
                    [new PreviewTextureSubresource(0, passDepthData.Length, 8, passDepthData.Length)]);
                var failDepthTex = device.CreateTexture(
                    new PreviewTextureDesc(2, 2, PreviewTextureFormat.R32Float, PreviewTextureUsage.ShaderResource),
                    failDepthData,
                    [new PreviewTextureSubresource(0, failDepthData.Length, 8, failDepthData.Length)]);
                var typed2Buf = device.CreateBuffer<Vec2>(typed2Data, PreviewBufferKind.StructuredShaderResource, mutable: false, structured: true);
                var cbBuf = device.CreateBuffer<NumericInputsCb>([cbData], PreviewBufferKind.Constant, mutable: false);

                try
                {
                    int mid = (4 * 8 + 4) * 4;
                    byte[] passCmpPx = RenderFullscreen(device, fsVsDxbc, sampleCPsDxbc, 8, 8, PreviewTextureFormat.Rgba8Unorm, d =>
                    {
                        d.SetTexture(ShaderPreviewProgramKind.Pixel, 0, passDepthTex);
                        d.SetSampler(ShaderPreviewProgramKind.Pixel, 0, cmpSamp);
                    });
                    Assert.Equal(255, passCmpPx[mid + 0]);
                    Assert.Equal(255, passCmpPx[mid + 1]);
                    Assert.Equal(255, passCmpPx[mid + 2]);
                    Assert.Equal(255, passCmpPx[mid + 3]);

                    byte[] failCmpPx = RenderFullscreen(device, fsVsDxbc, sampleCPsDxbc, 8, 8, PreviewTextureFormat.Rgba8Unorm, d =>
                    {
                        d.SetTexture(ShaderPreviewProgramKind.Pixel, 0, failDepthTex);
                        d.SetSampler(ShaderPreviewProgramKind.Pixel, 0, cmpSamp);
                    });
                    Assert.Equal(0, failCmpPx[mid + 0]);
                    Assert.Equal(0, failCmpPx[mid + 1]);
                    Assert.Equal(0, failCmpPx[mid + 2]);
                    Assert.Equal(0, failCmpPx[mid + 3]);

                    byte[] numPx = RenderFullscreen(device, fsVsDxbc, numericPsDxbc, 8, 8, PreviewTextureFormat.Rgba8Unorm, d =>
                    {
                        d.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, cbBuf);
                        d.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, 0, typed2Buf);
                    });
                    AssertChannelNear(numPx[mid + 0], 1.0f, $"{backend.Kind} ftoi/ftou saturation");
                    AssertChannelNear(numPx[mid + 1], 1.0f, $"{backend.Kind} udiv0/dimensions/bitfield");
                    AssertChannelNear(numPx[mid + 2], 0.75f, $"{backend.Kind} min/max/saturate NaN + structured stride");
                }
                finally
                {
                    device.DestroyBuffer(cbBuf);
                    device.DestroyBuffer(typed2Buf);
                    device.DestroyTexture(failDepthTex);
                    device.DestroyTexture(passDepthTex);
                    device.DestroySampler(cmpSamp);
                }
            }
            _output.WriteLine($"{backend.Kind}: shader numeric parity verified.");
        }
    }

    [Fact]
    public void SrgbCopyCubeAttachmentsTexture3DAndA8Fallback_ParityAcrossBackends()
    {
        const string fsVsHlsl = """
            struct VsIn { float3 pos : POSITION; };
            float4 main(VsIn input) : SV_Position { return float4(input.pos, 1.0); }
            """;
        const string sampleA8PsHlsl = """
            Texture2D<float4> gTex : register(t0);
            SamplerState gSamp : register(s0);
            float4 main(float4 pos : SV_Position) : SV_Target0
            {
                return gTex.SampleLevel(gSamp, float2(0.5, 0.5), 0.0);
            }
            """;
        byte[] vsDxbc = CompileHlslDxbc(fsVsHlsl, "main", "vs_5_0");
        byte[] psDxbc = CompileHlslDxbc(sampleA8PsHlsl, "main", "ps_5_0");

        byte[] srgbSrcBytes = new byte[4 * 4 * 4];
        for (int i = 0; i < 16; i++)
        {
            srgbSrcBytes[i * 4 + 0] = 64;
            srgbSrcBytes[i * 4 + 1] = 128;
            srgbSrcBytes[i * 4 + 2] = 192;
            srgbSrcBytes[i * 4 + 3] = 255;
        }
        byte[] a8Bytes = [200, 200, 200, 200];

        // Verify MoltenVK ExpandA8ToRgba8 fallback when image view format swizzle is unavailable.
        var noSwizzleCaps = new VulkanContextCapabilities(
            1, 2, 0, "PortabilityStub", 0, 0, 0, false,
            SupportsCompute: true, SupportsGeometryShader: false, SupportsTessellationShader: false,
            SupportsDepthClamp: true, SupportsAnisotropy: false, MaxAnisotropy: 1f,
            SupportsTextureCompressionBc: false, DrawIndirectCount: false, AsyncCompute: false,
            BindlessTextures: false, MultiDrawIndirect: false, DrawIndirectFirstInstance: false,
            SupportsIndependentBlend: true, SupportsFragmentStoresAndAtomics: false, SupportsMirrorClampToEdge: false,
            MaxColorAttachments: 4, MaxMsaaSamples: 1, SupportsD24UnormS8Uint: false, SupportsD32SfloatS8Uint: true,
            SupportsD32Sfloat: true, SupportsR5G6B5: false, SupportsB4G4R4A4: false, SupportsR4G4B4A4: false,
            IsPortabilitySubset: true, SupportsImageViewFormatSwizzle: false);
        var vkFormats = new VulkanTextureFormats(noSwizzleCaps);
        var resolvedA8 = vkFormats.ResolveTextureFormat(PreviewTextureFormat.A8Unorm);
        Assert.Equal(CpuUploadTransform.ExpandA8ToRgba8, resolvedA8.UploadTransform);
        byte[] expanded = new byte[4 * 4];
        VulkanTextureFormats.PrepareUploadBytes2DInto(PreviewTextureFormat.A8Unorm, resolvedA8, a8Bytes, 2, 2, expanded);
        for (int i = 0; i < 4; i++)
        {
            Assert.Equal(0, expanded[i * 4 + 0]);
            Assert.Equal(0, expanded[i * 4 + 1]);
            Assert.Equal(0, expanded[i * 4 + 2]);
            Assert.Equal(200, expanded[i * 4 + 3]);
        }

        foreach (var backend in GetRequiredBackends())
        {
            using var device = CreateDevice(backend);
            using (device.EnterContextScope())
            {
                var srgbTex = device.CreateTexture(
                    new PreviewTextureDesc(4, 4, PreviewTextureFormat.Rgba8Unorm,
                        PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource | PreviewTextureUsage.CopyDestination,
                        Srgb: true),
                    srgbSrcBytes,
                    [new PreviewTextureSubresource(0, srgbSrcBytes.Length, 16, srgbSrcBytes.Length)]);
                var unormTex = device.CreateTexture(
                    new PreviewTextureDesc(4, 4, PreviewTextureFormat.Rgba8Unorm,
                        PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource | PreviewTextureUsage.CopyDestination,
                        Srgb: false));
                var srgbDst = device.CreateTexture(
                    new PreviewTextureDesc(4, 4, PreviewTextureFormat.Rgba8Unorm,
                        PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource | PreviewTextureUsage.CopyDestination,
                        Srgb: true));

                var cube = device.CreateTexture(new PreviewTextureDesc(4, 4, PreviewTextureFormat.Rgba8Unorm,
                    PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource,
                    ShaderPreviewTextureDimension.Cube, MipLevels: 2, ArraySize: 6, GenerateMips: true));

                byte[] volData = new byte[4 * 4 * 4 * 4];
                for (int z = 0; z < 4; z++)
                {
                    byte vr = (byte)(30 + z * 60);
                    byte vg = (byte)(150 - z * 30);
                    byte vb = (byte)(220 - z * 50);
                    for (int yx = 0; yx < 16; yx++)
                    {
                        int o = (z * 16 + yx) * 4;
                        volData[o + 0] = vr;
                        volData[o + 1] = vg;
                        volData[o + 2] = vb;
                        volData[o + 3] = 255;
                    }
                }
                var tex3DSrc = device.CreateTexture(
                    new PreviewTextureDesc(4, 4, PreviewTextureFormat.Rgba8Unorm,
                        PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource,
                        ShaderPreviewTextureDimension.Texture3D, MipLevels: 1, ArraySize: 1, Depth: 4),
                    volData,
                    [new PreviewTextureSubresource(0, volData.Length, 16, 64)]);
                var tex3DDst = device.CreateTexture(
                    new PreviewTextureDesc(4, 4, PreviewTextureFormat.Rgba8Unorm,
                        PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopyDestination,
                        ShaderPreviewTextureDimension.Texture3D, MipLevels: 2, ArraySize: 1, Depth: 4, GenerateMips: true));

                var a8Tex = device.CreateTexture(
                    new PreviewTextureDesc(2, 2, PreviewTextureFormat.A8Unorm, PreviewTextureUsage.ShaderResource),
                    a8Bytes,
                    [new PreviewTextureSubresource(0, a8Bytes.Length, 2, a8Bytes.Length)]);
                var pointSamp = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 0, WrapMode: 1));

                try
                {
                    // Raw sRGB readback and same-size sRGB <-> UNORM copies stay byte-exact.
                    byte[] rawSrgb = device.ReadPixels(srgbTex, 4, 4, PreviewTextureFormat.Rgba8Unorm);
                    Assert.Equal(srgbSrcBytes, rawSrgb);

                    device.CopySubresource(srgbTex, 0, 0, unormTex, 0, 0);
                    byte[] rawUnorm = device.ReadPixels(unormTex, 4, 4, PreviewTextureFormat.Rgba8Unorm);
                    Assert.Equal(srgbSrcBytes, rawUnorm);

                    device.CopySubresource(unormTex, 0, 0, srgbDst, 0, 0);
                    byte[] rawRoundTrip = device.ReadPixels(srgbDst, 4, 4, PreviewTextureFormat.Rgba8Unorm);
                    Assert.Equal(srgbSrcBytes, rawRoundTrip);

                    // Cube (MipLevels > 1) face rendering to all 6 slices and sampling every face at mip 0 and mip 1.
                    for (int face = 0; face < 6; face++)
                    {
                        device.ClearColor(cube, new Vec4(face / 5f, 0.25f, 1f - face / 5f, 1f), arraySlice: face, mipLevel: 0);
                    }
                    device.GenerateTextureMips(cube);

                    const string cubeSamplePsHlsl = """
                        TextureCube<float4> gCube : register(t0);
                        SamplerState gSamp : register(s0);
                        float4 main(float4 pos : SV_Position) : SV_Target0
                        {
                            int face = clamp((int)pos.x, 0, 5);
                            float mip = pos.y >= 1.0 ? 1.0 : 0.0;
                            float3 dir = float3(1.0, 0.0, 0.0);
                            if (face == 1) dir = float3(-1.0, 0.0, 0.0);
                            else if (face == 2) dir = float3(0.0, 1.0, 0.0);
                            else if (face == 3) dir = float3(0.0, -1.0, 0.0);
                            else if (face == 4) dir = float3(0.0, 0.0, 1.0);
                            else if (face == 5) dir = float3(0.0, 0.0, -1.0);
                            return gCube.SampleLevel(gSamp, dir, mip);
                        }
                        """;
                    byte[] cubeSamplePsDxbc = CompileHlslDxbc(cubeSamplePsHlsl, "main", "ps_5_0");
                    byte[] cubePx = RenderFullscreen(device, vsDxbc, cubeSamplePsDxbc, 6, 2, PreviewTextureFormat.Rgba8Unorm, d =>
                    {
                        d.SetTexture(ShaderPreviewProgramKind.Pixel, 0, cube);
                        d.SetSampler(ShaderPreviewProgramKind.Pixel, 0, pointSamp);
                    });
                    for (int mip = 0; mip < 2; mip++)
                    {
                        for (int face = 0; face < 6; face++)
                        {
                            int o = (mip * 6 + face) * 4;
                            AssertChannelNear(cubePx[o + 0], face / 5f, $"{backend.Kind} Cube face {face} mip {mip} R", tolerance: 4);
                            AssertChannelNear(cubePx[o + 1], 0.25f, $"{backend.Kind} Cube face {face} mip {mip} G", tolerance: 4);
                            AssertChannelNear(cubePx[o + 2], 1f - face / 5f, $"{backend.Kind} Cube face {face} mip {mip} B", tolerance: 4);
                        }
                    }

                    // Texture3D copy and mip generation readback from distinct slice z=3 at mip 0 and mip-1 slice 1.
                    device.CopySubresource(tex3DSrc, 0, 0, tex3DDst, 0, 0);
                    device.GenerateTextureMips(tex3DDst);
                    const string tex3DSamplePsHlsl = """
                        Texture3D<float4> gVol : register(t0);
                        SamplerState gSamp : register(s0);
                        float4 main(float4 pos : SV_Position) : SV_Target0
                        {
                            float mip = pos.y >= 1.0 ? 1.0 : 0.0;
                            return gVol.SampleLevel(gSamp, float3(0.5, 0.5, 0.875), mip);
                        }
                        """;
                    byte[] tex3DSamplePsDxbc = CompileHlslDxbc(tex3DSamplePsHlsl, "main", "ps_5_0");
                    byte[] volPx = RenderFullscreen(device, vsDxbc, tex3DSamplePsDxbc, 2, 2, PreviewTextureFormat.Rgba8Unorm, d =>
                    {
                        d.SetTexture(ShaderPreviewProgramKind.Pixel, 0, tex3DDst);
                        d.SetSampler(ShaderPreviewProgramKind.Pixel, 0, pointSamp);
                    });
                    AssertChannelNear(volPx[0], 210f / 255f, $"{backend.Kind} Tex3D mip 0 slice 3 R", tolerance: 4);
                    AssertChannelNear(volPx[1], 60f / 255f, $"{backend.Kind} Tex3D mip 0 slice 3 G", tolerance: 4);
                    AssertChannelNear(volPx[2], 70f / 255f, $"{backend.Kind} Tex3D mip 0 slice 3 B", tolerance: 4);
                    int mip1Off = 2 * 4;
                    AssertChannelNear(volPx[mip1Off + 0], 180f / 255f, $"{backend.Kind} Tex3D mip 1 slice 1 R", tolerance: 6);
                    AssertChannelNear(volPx[mip1Off + 1], 75f / 255f, $"{backend.Kind} Tex3D mip 1 slice 1 G", tolerance: 6);
                    AssertChannelNear(volPx[mip1Off + 2], 95f / 255f, $"{backend.Kind} Tex3D mip 1 slice 1 B", tolerance: 6);

                    // A8Unorm swizzle yields (0, 0, 0, 200/255).
                    byte[] a8Out = RenderFullscreen(device, vsDxbc, psDxbc, 4, 4, PreviewTextureFormat.Rgba8Unorm, d =>
                    {
                        d.SetTexture(ShaderPreviewProgramKind.Pixel, 0, a8Tex);
                        d.SetSampler(ShaderPreviewProgramKind.Pixel, 0, pointSamp);
                    });
                    int mid = (2 * 4 + 2) * 4;
                    AssertChannelNear(a8Out[mid + 0], 0f, $"{backend.Kind} A8.r");
                    AssertChannelNear(a8Out[mid + 1], 0f, $"{backend.Kind} A8.g");
                    AssertChannelNear(a8Out[mid + 2], 0f, $"{backend.Kind} A8.b");
                    AssertChannelNear(a8Out[mid + 3], 200f / 255f, $"{backend.Kind} A8.a");
                }
                finally
                {
                    device.DestroySampler(pointSamp);
                    device.DestroyTexture(a8Tex);
                    device.DestroyTexture(tex3DDst);
                    device.DestroyTexture(tex3DSrc);
                    device.DestroyTexture(cube);
                    device.DestroyTexture(srgbDst);
                    device.DestroyTexture(unormTex);
                    device.DestroyTexture(srgbTex);
                }
            }
            _output.WriteLine($"{backend.Kind}: sRGB byte-exact copy, Cube mip>1, Texture3D copy/mipgen, and A8 swizzle verified.");
        }
    }

    [Fact]
    public void MoltenVkPortability_NegativeViewportFlipDigestSeparationAndOpenGlTextureArrays_Verified()
    {
        const string vsHlsl = """
            struct VsIn { float3 pos : POSITION; };
            float4 main(VsIn input) : SV_Position { return float4(input.pos, 1.0); }
            """;
        const string gsHlsl = """
            struct GsIn { float4 pos : SV_Position; };
            [maxvertexcount(3)]
            void main(triangle GsIn input[3], inout TriangleStream<GsIn> tri)
            {
                tri.Append(input[0]);
                tri.Append(input[1]);
                tri.Append(input[2]);
            }
            """;
        byte[] vsDxbc = CompileHlslDxbc(vsHlsl, "main", "vs_5_0");
        byte[] gsDxbc = CompileHlslDxbc(gsHlsl, "main", "gs_5_0");

        var baseProfile = VulkanShaderTargetProfile.DefaultVulkan11 with
        {
            SupportsGeometryShader = true,
            SupportsNegativeViewportHeight = false
        };
        var flippedProfile = baseProfile with { FlipPositionY = true };
        var unflippedProfile = baseProfile with { FlipPositionY = false };

        var vsFlipped = VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(vsDxbc), flippedProfile);
        var vsUnflipped = VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(vsDxbc), unflippedProfile);
        var gsFlipped = VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(gsDxbc), flippedProfile);
        ValidateSpirV(vsFlipped, "VsFlipY");
        ValidateSpirV(vsUnflipped, "VsNoFlipY");
        ValidateSpirV(gsFlipped, "GsFlipY");
        Assert.False(vsFlipped.AsSpan().SequenceEqual(vsUnflipped));

        var digestNoFlip = VulkanShaderArtifactCache.ComputeVulkanCapabilityDigest(unflippedProfile);
        var digestFlip = VulkanShaderArtifactCache.ComputeVulkanCapabilityDigest(flippedProfile);
        Assert.NotEqual(digestNoFlip, digestFlip);

        bool forceSw = !Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.OpenGL, forceSoftware: false);
        using var glDevice = new OpenGlPreviewDevice(forceSoftware: forceSw);
        Assert.True(glDevice.ContextCapabilities.MajorVersion >= 3);
        Assert.True(glDevice.ContextCapabilities.SupportsTextureArrays);

        // Shadow depth mirror comparison test for 2D, 2DArray, and Cube across all 3 backends.
        const string shadowAllPsHlsl = """
            Texture2D<float> gS2d : register(t0);
            Texture2DArray<float> gS2dArr : register(t1);
            TextureCube<float> gSCube : register(t2);
            SamplerComparisonState gCmp : register(s0);
            float4 main(float4 pos : SV_Position) : SV_Target0
            {
                float a = gS2d.SampleCmpLevelZero(gCmp, float2(0.5, 0.5), 0.5);
                float b = gS2dArr.SampleCmpLevelZero(gCmp, float3(0.5, 0.5, 0.0), 0.5);
                float c = gSCube.SampleCmpLevelZero(gCmp, float3(1.0, 0.0, 0.0), 0.5);
                return float4(a, b, c, 1.0);
            }
            """;
        byte[] shadowAllPsDxbc = CompileHlslDxbc(shadowAllPsHlsl, "main", "ps_5_0");
        ValidateSpirV(VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(shadowAllPsDxbc), VulkanShaderTargetProfile.DefaultVulkan11), "ShadowAllDimsPs");

        byte[] depthPass1 = new byte[4 * 4];
        MemoryMarshal.Cast<byte, float>(depthPass1.AsSpan()).Fill(0.8f);
        byte[] depthPass2 = new byte[depthPass1.Length * 2];
        depthPass1.CopyTo(depthPass2, 0);
        depthPass1.CopyTo(depthPass2, depthPass1.Length);
        byte[] depthPass6 = new byte[depthPass1.Length * 6];
        var cubeSubs = new PreviewTextureSubresource[6];
        for (int f = 0; f < 6; f++)
        {
            depthPass1.CopyTo(depthPass6, f * depthPass1.Length);
            cubeSubs[f] = new PreviewTextureSubresource(f * depthPass1.Length, depthPass1.Length, 8, depthPass1.Length);
        }

        byte[] depthFail1 = new byte[4 * 4];
        MemoryMarshal.Cast<byte, float>(depthFail1.AsSpan()).Fill(0.1f);
        byte[] depthFail2 = new byte[depthFail1.Length * 2];
        depthFail1.CopyTo(depthFail2, 0);
        depthFail1.CopyTo(depthFail2, depthFail1.Length);
        byte[] depthFail6 = new byte[depthFail1.Length * 6];
        for (int f = 0; f < 6; f++)
        {
            depthFail1.CopyTo(depthFail6, f * depthFail1.Length);
        }

        foreach (var backend in GetRequiredBackends())
        {
            using var device = CreateDevice(backend);
            using (device.EnterContextScope())
            {
                var cmpSamp = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 0, WrapMode: 1, Comparison: true, ComparisonFunc: ShaderPreviewDepth.LEqual));
                var t2dPass = device.CreateTexture(new PreviewTextureDesc(2, 2, PreviewTextureFormat.R32Float, PreviewTextureUsage.ShaderResource),
                    depthPass1, [new PreviewTextureSubresource(0, depthPass1.Length, 8, depthPass1.Length)]);
                var tArrPass = device.CreateTexture(new PreviewTextureDesc(2, 2, PreviewTextureFormat.R32Float, PreviewTextureUsage.ShaderResource, ShaderPreviewTextureDimension.Texture2DArray, MipLevels: 1, ArraySize: 2),
                    depthPass2,
                    [new PreviewTextureSubresource(0, depthPass1.Length, 8, depthPass1.Length), new PreviewTextureSubresource(depthPass1.Length, depthPass1.Length, 8, depthPass1.Length)]);
                var tCubePass = device.CreateTexture(new PreviewTextureDesc(2, 2, PreviewTextureFormat.R32Float, PreviewTextureUsage.ShaderResource, ShaderPreviewTextureDimension.Cube, MipLevels: 1, ArraySize: 6),
                    depthPass6, cubeSubs);

                var t2dFail = device.CreateTexture(new PreviewTextureDesc(2, 2, PreviewTextureFormat.R32Float, PreviewTextureUsage.ShaderResource),
                    depthFail1, [new PreviewTextureSubresource(0, depthFail1.Length, 8, depthFail1.Length)]);
                var tArrFail = device.CreateTexture(new PreviewTextureDesc(2, 2, PreviewTextureFormat.R32Float, PreviewTextureUsage.ShaderResource, ShaderPreviewTextureDimension.Texture2DArray, MipLevels: 1, ArraySize: 2),
                    depthFail2,
                    [new PreviewTextureSubresource(0, depthFail1.Length, 8, depthFail1.Length), new PreviewTextureSubresource(depthFail1.Length, depthFail1.Length, 8, depthFail1.Length)]);
                var tCubeFail = device.CreateTexture(new PreviewTextureDesc(2, 2, PreviewTextureFormat.R32Float, PreviewTextureUsage.ShaderResource, ShaderPreviewTextureDimension.Cube, MipLevels: 1, ArraySize: 6),
                    depthFail6, cubeSubs);
                try
                {
                    int mid = (2 * 4 + 2) * 4;
                    byte[] passPx = RenderFullscreen(device, vsDxbc, shadowAllPsDxbc, 4, 4, PreviewTextureFormat.Rgba8Unorm, d =>
                    {
                        d.SetTexture(ShaderPreviewProgramKind.Pixel, 0, t2dPass);
                        d.SetTexture(ShaderPreviewProgramKind.Pixel, 1, tArrPass);
                        d.SetTexture(ShaderPreviewProgramKind.Pixel, 2, tCubePass);
                        d.SetSampler(ShaderPreviewProgramKind.Pixel, 0, cmpSamp);
                    });
                    AssertChannelNear(passPx[mid + 0], 1f, $"{backend.Kind} 2D shadow mirror pass");
                    AssertChannelNear(passPx[mid + 1], 1f, $"{backend.Kind} 2DArray shadow mirror pass");
                    AssertChannelNear(passPx[mid + 2], 1f, $"{backend.Kind} Cube shadow mirror pass");

                    byte[] failPx = RenderFullscreen(device, vsDxbc, shadowAllPsDxbc, 4, 4, PreviewTextureFormat.Rgba8Unorm, d =>
                    {
                        d.SetTexture(ShaderPreviewProgramKind.Pixel, 0, t2dFail);
                        d.SetTexture(ShaderPreviewProgramKind.Pixel, 1, tArrFail);
                        d.SetTexture(ShaderPreviewProgramKind.Pixel, 2, tCubeFail);
                        d.SetSampler(ShaderPreviewProgramKind.Pixel, 0, cmpSamp);
                    });
                    AssertChannelNear(failPx[mid + 0], 0f, $"{backend.Kind} 2D shadow mirror fail");
                    AssertChannelNear(failPx[mid + 1], 0f, $"{backend.Kind} 2DArray shadow mirror fail");
                    AssertChannelNear(failPx[mid + 2], 0f, $"{backend.Kind} Cube shadow mirror fail");
                }
                finally
                {
                    device.DestroyTexture(tCubeFail);
                    device.DestroyTexture(tArrFail);
                    device.DestroyTexture(t2dFail);
                    device.DestroyTexture(tCubePass);
                    device.DestroyTexture(tArrPass);
                    device.DestroyTexture(t2dPass);
                    device.DestroySampler(cmpSamp);
                }
            }
            _output.WriteLine($"{backend.Kind}: shadow mirror comparison parity verified.");
        }
    }

    [Fact]
    public void ComputeToGraphicsBarrierClearDepthStencilPreservationAndVramMetrics_AcrossBackends()
    {
        const string writeCsHlsl = """
            RWStructuredBuffer<float4> gOut : register(u0);
            [numthreads(1, 1, 1)]
            void main(uint3 id : SV_DispatchThreadID)
            {
                gOut[0] = float4(0.25, 0.75, 0.5, 1.0);
            }
            """;
        const string vsHlsl = """
            struct VsIn { float3 pos : POSITION; };
            float4 main(VsIn input) : SV_Position { return float4(input.pos, 1.0); }
            """;
        const string readPsHlsl = """
            StructuredBuffer<float4> gIn : register(t0);
            float4 main(float4 pos : SV_Position) : SV_Target0 { return gIn[0]; }
            """;

        byte[] csDxbc = CompileHlslDxbc(writeCsHlsl, "main", "cs_5_0");
        byte[] vsDxbc = CompileHlslDxbc(vsHlsl, "main", "vs_5_0");
        byte[] psDxbc = CompileHlslDxbc(readPsHlsl, "main", "ps_5_0");
        ValidateSpirV(VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(csDxbc), VulkanShaderTargetProfile.DefaultVulkan11), "ComputeWriteCs");
        ValidateSpirV(VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(psDxbc), VulkanShaderTargetProfile.DefaultVulkan11), "GraphicsReadPs");

        const string greenPsHlsl = """
            float4 main(float4 pos : SV_Position) : SV_Target0 { return float4(0.0, 1.0, 0.0, 1.0); }
            """;
        const string redPsHlsl = """
            float4 main(float4 pos : SV_Position) : SV_Target0 { return float4(1.0, 0.0, 0.0, 1.0); }
            """;
        byte[] greenPsDxbc = CompileHlslDxbc(greenPsHlsl, "main", "ps_5_0");
        byte[] redPsDxbc = CompileHlslDxbc(redPsHlsl, "main", "ps_5_0");

        foreach (var backend in GetRequiredBackends())
        {
            using var device = CreateDevice(backend);
            using (device.EnterContextScope())
            {
                var computePipe = device.CreateComputePipeline(new PreviewComputePipelineDesc(
                    SceneRendererBuiltinShaders.CreateComputeKernel("WriteParity", csDxbc, 1, 1, 1)));
                var buf = device.CreateComputeBuffer(1, 16);
                var ds = device.CreateTexture(new PreviewTextureDesc(8, 8, PreviewTextureFormat.Depth24Stencil8,
                    PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource, IncludeStencil: true));
                var colorRt = device.CreateTexture(new PreviewTextureDesc(8, 8, PreviewTextureFormat.Rgba8Unorm,
                    PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
                var srvTex = device.CreateTexture(
                    new PreviewTextureDesc(2, 2, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource),
                    new byte[16],
                    [new PreviewTextureSubresource(0, 16, 8, 16)]);
                ParityVertex[] quad =
                [
                    new() { Position = new Vec3(-1f, -1f, 0.5f) },
                    new() { Position = new Vec3( 3f, -1f, 0.5f) },
                    new() { Position = new Vec3(-1f,  3f, 0.5f) }
                ];
                var vb = device.CreateBuffer<ParityVertex>(quad, PreviewBufferKind.Vertex);
                var ib = device.CreateBuffer<uint>([0u, 1u, 2u], PreviewBufferKind.Index);
                var replaceFace = new ShaderPreviewStencilFace(ShaderPreviewDepth.Always, ShaderPreviewStencilOp.Replace, ShaderPreviewStencilOp.Keep, ShaderPreviewStencilOp.Keep);
                var testFace = new ShaderPreviewStencilFace(ShaderPreviewDepth.Equal, ShaderPreviewStencilOp.Keep, ShaderPreviewStencilOp.Keep, ShaderPreviewStencilOp.Keep);
                var stencilWritePipe = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: new ShaderPreviewStage(vsDxbc, [], []),
                    Fragment: new ShaderPreviewStage(greenPsDxbc, [], []),
                    State: new ShaderPreviewState
                    {
                        Cull = ShaderPreviewCull.Off,
                        ZTest = ShaderPreviewDepth.Always,
                        ZWrite = false,
                        Blend = false,
                        Stencil = new ShaderPreviewStencil(Reference: 0x5A, ReadMask: 0xFF, WriteMask: 0xFF, replaceFace, replaceFace)
                    },
                    VertexAttributes: [new PreviewVertexAttribute("POSITION", 0, 0, 3, PreviewVertexAttributeFormat.Float)],
                    VertexStride: Marshal.SizeOf<ParityVertex>(),
                    ColorTargetFormats: [PreviewTextureFormat.Rgba8Unorm]));
                var stencilTestPipe = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: new ShaderPreviewStage(vsDxbc, [], []),
                    Fragment: new ShaderPreviewStage(redPsDxbc, [], []),
                    State: new ShaderPreviewState
                    {
                        Cull = ShaderPreviewCull.Off,
                        ZTest = ShaderPreviewDepth.Always,
                        ZWrite = false,
                        Blend = false,
                        Stencil = new ShaderPreviewStencil(Reference: 0x5A, ReadMask: 0xFF, WriteMask: 0x00, testFace, testFace)
                    },
                    VertexAttributes: [new PreviewVertexAttribute("POSITION", 0, 0, 3, PreviewVertexAttributeFormat.Float)],
                    VertexStride: Marshal.SizeOf<ParityVertex>(),
                    ColorTargetFormats: [PreviewTextureFormat.Rgba8Unorm]));
                var depthEqPipe = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: new ShaderPreviewStage(vsDxbc, [], []),
                    Fragment: new ShaderPreviewStage(greenPsDxbc, [], []),
                    State: new ShaderPreviewState
                    {
                        Cull = ShaderPreviewCull.Off,
                        ZTest = ShaderPreviewDepth.LEqual,
                        ZWrite = false,
                        Blend = false
                    },
                    VertexAttributes: [new PreviewVertexAttribute("POSITION", 0, 0, 3, PreviewVertexAttributeFormat.Float)],
                    VertexStride: Marshal.SizeOf<ParityVertex>(),
                    ColorTargetFormats: [PreviewTextureFormat.Rgba8Unorm]));

                try
                {
                    device.BindComputePipeline(computePipe);
                    device.SetComputeOutput(0, buf);
                    device.Dispatch(1, 1, 1);
                    device.SetComputeOutput(0, default(GpuComputeBufferHandle));
                    device.ClearBindings();

                    byte[] px = RenderFullscreen(device, vsDxbc, psDxbc, 8, 8, PreviewTextureFormat.Rgba8Unorm, d =>
                    {
                        d.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, 0, buf);
                    });
                    int mid = (4 * 8 + 4) * 4;
                    AssertChannelNear(px[mid + 0], 0.25f, $"{backend.Kind} cs->ps R");
                    AssertChannelNear(px[mid + 1], 0.75f, $"{backend.Kind} cs->ps G");
                    AssertChannelNear(px[mid + 2], 0.50f, $"{backend.Kind} cs->ps B");

                    // ClearDepth with clearStencil=false alone must preserve stencil 0x5A.
                    device.ClearDepth(ds, 1f, clearStencil: true);
                    device.ClearColor(colorRt, Vec4.Zero);
                    device.SetRenderPass(new PreviewRenderPassDesc(colorRt, ds, stencilWritePipe, 0, 0, 8, 8, StencilReference: 0x5A));
                    device.SetGeometry(vb, ib, Marshal.SizeOf<ParityVertex>(), PreviewPrimitiveTopology.TriangleList);
                    device.DrawIndexed(3, 0);
                    device.ClearBindings();

                    device.ClearDepth(ds, 0f, clearStencil: false);
                    device.ClearColor(colorRt, Vec4.Zero);
                    device.SetRenderPass(new PreviewRenderPassDesc(colorRt, ds, stencilTestPipe, 0, 0, 8, 8, StencilReference: 0x5A));
                    device.SetGeometry(vb, ib, Marshal.SizeOf<ParityVertex>(), PreviewPrimitiveTopology.TriangleList);
                    device.DrawIndexed(3, 0);
                    device.ClearBindings();
                    byte[] keptStencilPx = device.ReadPixels(colorRt, 8, 8, PreviewTextureFormat.Rgba8Unorm);
                    Assert.True(keptStencilPx[mid + 0] == 255, $"{backend.Kind}: standalone ClearDepth(clearStencil: false) must preserve stencil 0x5A (got R={keptStencilPx[mid + 0]}).");

                    // ClearDepth(clearStencil=true) followed immediately by ClearDepth(clearStencil=false) must preserve the pending stencil clear to 0 while setting depth to 0.
                    device.ClearDepth(ds, 1f, clearStencil: true);
                    device.ClearDepth(ds, 0f, clearStencil: false);
                    device.ClearColor(colorRt, Vec4.Zero);
                    device.SetRenderPass(new PreviewRenderPassDesc(colorRt, ds, stencilTestPipe, 0, 0, 8, 8, StencilReference: 0x5A));
                    device.SetGeometry(vb, ib, Marshal.SizeOf<ParityVertex>(), PreviewPrimitiveTopology.TriangleList);
                    device.DrawIndexed(3, 0);
                    device.ClearBindings();
                    byte[] clearedStencilPx = device.ReadPixels(colorRt, 8, 8, PreviewTextureFormat.Rgba8Unorm);
                    Assert.True(clearedStencilPx[mid + 0] == 0, $"{backend.Kind}: pending stencil clear must be preserved across ClearDepth(clearStencil: false) (got R={clearedStencilPx[mid + 0]}).");

                    // Quad at z=0.5 fails LessEqual against depth cleared to 0.0.
                    device.ClearColor(colorRt, Vec4.Zero);
                    device.SetRenderPass(new PreviewRenderPassDesc(colorRt, ds, depthEqPipe, 0, 0, 8, 8));
                    device.SetGeometry(vb, ib, Marshal.SizeOf<ParityVertex>(), PreviewPrimitiveTopology.TriangleList);
                    device.DrawIndexed(3, 0);
                    device.ClearBindings();
                    byte[] depthFailPx = device.ReadPixels(colorRt, 8, 8, PreviewTextureFormat.Rgba8Unorm);
                    Assert.True(depthFailPx[mid + 1] == 0, $"{backend.Kind}: quad at z=0.5 must fail LEqual against depth cleared to 0.0 (got G={depthFailPx[mid + 1]}).");

                    var metrics = device.CaptureDetailedMemoryMetrics();
                    Assert.True(metrics.TexturesBytes > 0, $"{backend.Kind}: expected TexturesBytes > 0.");
                    Assert.True(metrics.DepthBuffersBytes > 0, $"{backend.Kind}: expected DepthBuffersBytes > 0.");
                    Assert.True(metrics.ComputeResourcesBytes > 0, $"{backend.Kind}: expected ComputeResourcesBytes > 0.");
                }
                finally
                {
                    device.DestroyGraphicsPipeline(depthEqPipe);
                    device.DestroyGraphicsPipeline(stencilTestPipe);
                    device.DestroyGraphicsPipeline(stencilWritePipe);
                    device.DestroyBuffer(ib);
                    device.DestroyBuffer(vb);
                    device.DestroyTexture(srvTex);
                    device.DestroyTexture(colorRt);
                    device.DestroyTexture(ds);
                    device.DestroyComputeBuffer(buf);
                    device.DestroyComputePipeline(computePipe);
                }
            }
            _output.WriteLine($"{backend.Kind}: compute->graphics barrier, depth/stencil clear preservation, and VRAM metrics verified.");
        }
    }

    [DllImport("d3dcompiler_47.dll", CallingConvention = CallingConvention.Winapi)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int D3DCompile(
        byte[] srcData, nuint srcDataSize, nint sourceName, nint defines, nint include,
        [MarshalAs(UnmanagedType.LPStr)] string entrypoint, [MarshalAs(UnmanagedType.LPStr)] string target,
        uint flags1, uint flags2, out nint code, out nint errorMsgs);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint BlobGetBufferPointerProc(nint blob);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nuint BlobGetBufferSizeProc(nint blob);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ComReleaseProc(nint obj);

    private static byte[] CompileHlslDxbc(string hlsl, string entry, string target)
    {
        byte[] src = Encoding.UTF8.GetBytes(hlsl);
        int hr = D3DCompile(src, (nuint)src.Length, 0, 0, 0, entry, target, 0, 0, out nint code, out nint err);
        try
        {
            if (hr < 0 || code == 0)
            {
                string msg = err != 0 ? Encoding.UTF8.GetString(ReadComBlob(err)) : $"0x{hr:X8}";
                throw new InvalidOperationException($"D3DCompile({target}) failed: {msg}");
            }
            return ReadComBlob(code);
        }
        finally
        {
            ReleaseCom(err);
            ReleaseCom(code);
        }
    }

    private static byte[] ReadComBlob(nint blob)
    {
        nint vtbl = Marshal.ReadIntPtr(blob);
        var getPtr = Marshal.GetDelegateForFunctionPointer<BlobGetBufferPointerProc>(Marshal.ReadIntPtr(vtbl, 3 * IntPtr.Size));
        var getSize = Marshal.GetDelegateForFunctionPointer<BlobGetBufferSizeProc>(Marshal.ReadIntPtr(vtbl, 4 * IntPtr.Size));
        nint ptr = getPtr(blob);
        int len = checked((int)getSize(blob));
        if (ptr == 0 || len == 0) return [];
        byte[] data = new byte[len];
        Marshal.Copy(ptr, data, 0, len);
        return data;
    }

    private static void ReleaseCom(nint obj)
    {
        if (obj == 0) return;
        nint vtbl = Marshal.ReadIntPtr(obj);
        var release = Marshal.GetDelegateForFunctionPointer<ComReleaseProc>(Marshal.ReadIntPtr(vtbl, 2 * IntPtr.Size));
        _ = release(obj);
    }
}
