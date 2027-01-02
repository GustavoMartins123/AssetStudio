#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Models;
using AssetStudio.Tests.Shaders.SpirV;
using Xunit;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

[Collection("ProjectCloseMemoryRelease")]
public sealed class OpenGlDeterministicRenderRegressionTests
{
    private static readonly PreviewVertexAttribute[] PosUvAttributes =
    [
        new("POSITION", 0, 0, 4),
        new("TEXCOORD", 0, 16, 2)
    ];

    private const int PosUvStride = 24;

    private readonly record struct PosUvVertex(float X, float Y, float Z, float W, float U, float V);

    [Fact]
    [Trait("Category", "Graphics")]
    public void MidPassPipelineCreation_PreservesActiveProgramForSubsequentDrawsOnSamePipeline()
    {
        GraphicsTestProfile.AssertBackendAvailable(ShaderPreviewBackendKind.OpenGL);
        using var device = GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.OpenGL);
        using var scope = device.EnterContextScope();

        const string vsGlsl = """
            #version 330 core
            layout(location = 0) in vec4 aPos;
            void main() { gl_Position = aPos; }
            """;
        const string psGreenGlsl = """
            #version 330 core
            layout(location = 0) out vec4 oColor;
            void main() { oColor = vec4(0.2, 0.8, 0.3, 1.0); }
            """;
        const string psRedGlsl = """
            #version 330 core
            layout(location = 0) out vec4 oColor;
            void main() { oColor = vec4(0.9, 0.1, 0.1, 1.0); }
            """;

        var state = new ShaderPreviewState
        {
            Cull = ShaderPreviewCull.Off,
            ZTest = ShaderPreviewDepth.Off,
            ZWrite = false
        };
        var dummyStage = new ShaderPreviewStage([], [], []);
        PreviewVertexAttribute[] attrs = [new("POSITION", 0, 0, 4) { Location = 0 }];

        var descGreen = new PreviewGraphicsPipelineDesc(
            dummyStage,
            dummyStage,
            state,
            attrs,
            16,
            NativeVertex: new PreviewNativeShaderStage(PreviewShaderIrFormat.GlslCore, Encoding.UTF8.GetBytes(vsGlsl), "main"),
            NativeFragment: new PreviewNativeShaderStage(PreviewShaderIrFormat.GlslCore, Encoding.UTF8.GetBytes(psGreenGlsl), "main"));
        var descRed = descGreen with
        {
            NativeFragment = new PreviewNativeShaderStage(PreviewShaderIrFormat.GlslCore, Encoding.UTF8.GetBytes(psRedGlsl), "main")
        };

        var pipeGreen = device.CreateGraphicsPipeline(descGreen);
        var target = device.CreateTexture(new PreviewTextureDesc(
            16, 16, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));

        NumericsVector4[] leftQuad =
        [
            new(-1f, -1f, 0f, 1f), new(0f, -1f, 0f, 1f),
            new(0f, 1f, 0f, 1f), new(-1f, 1f, 0f, 1f)
        ];
        NumericsVector4[] rightQuad =
        [
            new(0f, -1f, 0f, 1f), new(1f, -1f, 0f, 1f),
            new(1f, 1f, 0f, 1f), new(0f, 1f, 0f, 1f)
        ];
        var vbLeft = device.CreateBuffer<NumericsVector4>(leftQuad, PreviewBufferKind.Vertex);
        var vbRight = device.CreateBuffer<NumericsVector4>(rightQuad, PreviewBufferKind.Vertex);
        var ib = device.CreateBuffer<uint>([0, 1, 2, 0, 2, 3], PreviewBufferKind.Index);
        GpuGraphicsPipelineHandle pipeRed = default;

        try
        {
            device.ClearColor(target, new NumericsVector4(0f, 0f, 0f, 1f));
            device.SetRenderPass(new PreviewRenderPassDesc(target, default, pipeGreen, 0, 0, 16, 16));
            device.SetGeometry(vbLeft, ib, 16, PreviewPrimitiveTopology.TriangleList);
            device.DrawIndexed(6);

            // Compiling another graphics pipeline mid-pass must not leave GL_CURRENT_PROGRAM unbound for pipeGreen.
            pipeRed = device.CreateGraphicsPipeline(descRed);

            device.SetGeometry(vbRight, ib, 16, PreviewPrimitiveTopology.TriangleList);
            device.DrawIndexed(6);

            byte[] pixels = device.ReadPixels(target, 16, 16, PreviewTextureFormat.Rgba8Unorm);
            int leftOff = (8 * 16 + 4) * 4;
            int rightOff = (8 * 16 + 12) * 4;

            Assert.InRange(pixels[leftOff + 0], (byte)48, (byte)54);
            Assert.InRange(pixels[leftOff + 1], (byte)200, (byte)208);
            Assert.InRange(pixels[leftOff + 2], (byte)73, (byte)80);
            Assert.Equal(pixels[leftOff + 0], pixels[rightOff + 0]);
            Assert.Equal(pixels[leftOff + 1], pixels[rightOff + 1]);
            Assert.Equal(pixels[leftOff + 2], pixels[rightOff + 2]);
            Assert.Equal((byte)255, pixels[rightOff + 3]);
        }
        finally
        {
            if (pipeRed.IsValid) device.DestroyGraphicsPipeline(pipeRed);
            device.DestroyGraphicsPipeline(pipeGreen);
            device.DestroyBuffer(ib);
            device.DestroyBuffer(vbRight);
            device.DestroyBuffer(vbLeft);
            device.DestroyTexture(target);
        }
    }

    [Fact]
    [Trait("Category", "Graphics")]
    public void BuiltInForwardBaseAndForwardAdd_MultiDrawScene_MatchesD3D11OnOpenGl()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        GraphicsTestProfile.AssertBackendAvailable(ShaderPreviewBackendKind.Direct3D11);
        GraphicsTestProfile.AssertBackendAvailable(ShaderPreviewBackendKind.OpenGL);

        const string vsHlsl = """
            cbuffer UnityPerDraw : register(b0)
            {
                row_major float4x4 unity_ObjectToWorld;
            };
            cbuffer UnityPerFrame : register(b1)
            {
                row_major float4x4 unity_MatrixVP;
            };
            struct VSIn { float4 pos : POSITION; float3 nrm : NORMAL; };
            struct VSOut { float4 pos : SV_Position; float3 worldPos : TEXCOORD0; };
            VSOut main(VSIn i)
            {
                float4 wp = mul(float4(i.pos.xyz, 1.0), unity_ObjectToWorld);
                VSOut o;
                o.pos = mul(wp, unity_MatrixVP);
                o.worldPos = wp.xyz;
                return o;
            }
            """;
        const string basePsHlsl = """
            cbuffer UnityPerMaterial : register(b0) { float4 _Color; };
            float4 main(float4 pos : SV_Position, float3 wp : TEXCOORD0) : SV_Target0
            {
                return float4(_Color.rgb * 0.35, 1.0);
            }
            """;
        const string addPsHlsl = """
            cbuffer UnityPerMaterial : register(b0) { float4 _Color; };
            cbuffer UnityLighting : register(b1)
            {
                float4 _WorldSpaceLightPos0;
                float4 _LightColor0;
            };
            float4 main(float4 pos : SV_Position, float3 wp : TEXCOORD0) : SV_Target0
            {
                float dist = length(_WorldSpaceLightPos0.xyz - wp);
                float atten = saturate(1.0 - dist * 0.15);
                return float4(_Color.rgb * _LightColor0.rgb * atten, 1.0);
            }
            """;

        byte[] vsDxbc = D3D11SourceCompiler.Compile(vsHlsl, "vs_5_0");
        byte[] basePsDxbc = D3D11SourceCompiler.Compile(basePsHlsl, "ps_5_0");
        byte[] addPsDxbc = D3D11SourceCompiler.Compile(addPsHlsl, "ps_5_0");

        var perDrawCb = new ShaderPreviewBuffer("UnityPerDraw", 0, 64, [new("unity_ObjectToWorld", 0, 4, 4, true, 1, 0)]);
        var perFrameCb = new ShaderPreviewBuffer("UnityPerFrame", 1, 64, [new("unity_MatrixVP", 0, 4, 4, true, 1, 0)]);
        var matCb = new ShaderPreviewBuffer("UnityPerMaterial", 0, 16, [new("_Color", 0, 1, 4, false, 1, 0)]);
        var addLightCb = new ShaderPreviewBuffer("UnityLighting", 1, 32,
        [
            new("_WorldSpaceLightPos0", 0, 1, 4, false, 1, 0),
            new("_LightColor0", 0, 1, 4, false, 1, 16)
        ]);

        var vsStage = new ShaderPreviewStage(vsDxbc, [perDrawCb, perFrameCb], []);
        var basePass = new SyntheticPass("FORWARD", "FORWARDBASE", vsStage, new ShaderPreviewStage(basePsDxbc, [matCb], []))
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
        };
        var addPass = new SyntheticPass("FORWARD_DELTA", "FORWARDADD", vsStage, new ShaderPreviewStage(addPsDxbc, [matCb, addLightCb], []))
        {
            State = new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Off,
                ZTest = ShaderPreviewDepth.LEqual,
                ZWrite = false,
                Blend = true,
                Source = ShaderPreviewBlend.One,
                Destination = ShaderPreviewBlend.One
            }
        };

        var mat = ShaderPreviewService.PrepareFromReader(
            new SyntheticReader("Synthetic/BuiltInForwardAddParity",
                [new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), "", [basePass, addPass])],
                new Dictionary<string, NumericsVector4>(StringComparer.Ordinal) { ["_Color"] = new(0.8f, 0.6f, 0.4f, 1f) }),
            sceneOptions: Scene3DShaderPrepareOptions.Default);

        ShaderPreviewRenderer.Vertex[] quad =
        [
            new(new(-0.8f, -0.8f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, default, BlendWeights: NumericsVector4.UnitX),
            new(new( 0.8f, -0.8f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, default, BlendWeights: NumericsVector4.UnitX),
            new(new( 0.8f,  0.8f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, default, BlendWeights: NumericsVector4.UnitX),
            new(new(-0.8f,  0.8f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, default, BlendWeights: NumericsVector4.UnitX)
        ];

        Scene3DShaderDraw[] draws =
        [
            new(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NumericsMatrix4x4.CreateTranslation(-1.1f, 0f, 0f), ViewDepth: 5f),
            new(1, MaterialKey: 1, MeshKey: 1, WorldUnity: NumericsMatrix4x4.CreateTranslation( 1.1f, 0f, 0f), ViewDepth: 5f)
        ];

        var cam = new FreeFlyCameraState { Position = new NumericsVector3(0f, 0f, 5f), YawRadians = MathF.PI, NearPlane = 0.1f, FarPlane = 50f };
        var (view, proj, eye) = ShaderPreviewRenderer.ConvertSceneCamera(cam.ComputeViewMatrix(), cam.ComputeProjectionMatrix(1f), cam.Position);
        var env = new Scene3DEnvironmentInfo { ActiveRenderPipeline = "Built-in" };
        var pointLight = new Scene3DLightInfo("Point", LightType.Point, new NumericsVector3(0.5f, 0f, 1.5f), new NumericsVector3(0.9f, 0.7f, 0.5f), 2.0f, 10f, true);
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([pointLight], env), true, env, cam.Position);
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false, EnableFog = false };

        byte[] Render(ShaderPreviewBackendKind kind)
        {
            using var renderer = new ShaderPreviewRenderer.SceneRenderer(GraphicsTestProfile.CreateDevice(kind));
            renderer.AddMaterial(1, mat);
            renderer.AddMesh(1, quad, [0u, 1u, 2u, 0u, 2u, 3u]);
            return renderer.Render(draws, view, proj, eye, 64, 64, 0f, CancellationToken.None, opts, lighting, 0.1f, 50f).RgbaPixels.AsSpan().ToArray();
        }

        byte[] dxPixels = Render(ShaderPreviewBackendKind.Direct3D11);
        byte[] glPixels = Render(ShaderPreviewBackendKind.OpenGL);

        int maxDiff = 0;
        for (int i = 0; i < dxPixels.Length; i++)
        {
            maxDiff = Math.Max(maxDiff, Math.Abs(dxPixels[i] - glPixels[i]));
        }
        Assert.InRange(maxDiff, 0, 2);

        // Both quads must be rendered (neither missing/background).
        int leftCenter = (32 * 64 + 18) * 4;
        int rightCenter = (32 * 64 + 46) * 4;
        Assert.True(glPixels[leftCenter + 0] > 80, $"Expected left quad lit, got R={glPixels[leftCenter + 0]}.");
        Assert.True(glPixels[rightCenter + 0] > 80, $"Expected right quad lit, got R={glPixels[rightCenter + 0]}.");
    }

    [Fact]
    [Trait("Category", "Graphics")]
    public void BindCombinedSamplers_ColdFallbackTextureAndShadowMirror_PreserveEarlierUnitsAndAlphaBlend()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        GraphicsTestProfile.AssertBackendAvailable(ShaderPreviewBackendKind.Direct3D11);
        GraphicsTestProfile.AssertBackendAvailable(ShaderPreviewBackendKind.OpenGL);

        const string vsHlsl = """
            struct VSIn { float4 pos : POSITION; float2 uv : TEXCOORD0; };
            struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };
            VSOut main(VSIn i) { VSOut o; o.pos = i.pos; o.uv = i.uv; return o; }
            """;
        const string psHlsl = """
            Texture2D<float4> tColorA : register(t0);
            Texture2D<float4> tUnbound : register(t1);
            Texture2D<float4> tColorB : register(t2);
            Texture2D<float> tShadow : register(t3);
            SamplerState sLinear : register(s0);
            SamplerComparisonState sCmp : register(s1);
            float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target0
            {
                float4 a = tColorA.Sample(sLinear, uv);
                float4 u = tUnbound.Sample(sLinear, uv);
                float4 b = tColorB.Sample(sLinear, uv);
                float sh = tShadow.SampleCmpLevelZero(sCmp, uv, 0.5);
                float3 rgb = a.rgb * 0.5 + b.rgb * 0.5 * sh + u.rgb;
                return float4(rgb, a.a);
            }
            """;

        byte[] vsDxbc = D3D11SourceCompiler.Compile(vsHlsl, "vs_5_0");
        byte[] psDxbc = D3D11SourceCompiler.Compile(psHlsl, "ps_5_0");

        var state = new ShaderPreviewState
        {
            Cull = ShaderPreviewCull.Off,
            ZTest = ShaderPreviewDepth.Off,
            ZWrite = false,
            Blend = true,
            Source = ShaderPreviewBlend.SrcAlpha,
            Destination = ShaderPreviewBlend.OneMinusSrcAlpha,
            SourceAlpha = ShaderPreviewBlend.One,
            DestinationAlpha = ShaderPreviewBlend.OneMinusSrcAlpha
        };
        var desc = new PreviewGraphicsPipelineDesc(
            new ShaderPreviewStage(vsDxbc, [], []),
            new ShaderPreviewStage(psDxbc, [], []),
            state,
            PosUvAttributes,
            PosUvStride);

        byte[] RenderCold(ShaderPreviewBackendKind kind)
        {
            using var device = GraphicsTestProfile.CreateDevice(kind);
            using var scope = device.EnterContextScope();
            var pipe = device.CreateGraphicsPipeline(desc);
            var target = device.CreateTexture(new PreviewTextureDesc(
                16, 16, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));

            byte[] greenHalfAlpha = [0, 200, 0, 128];
            byte[] blueOpaque = [0, 0, 200, 255];
            byte[] shadowR32 = new byte[4 * 4 * sizeof(float)];
            MemoryMarshal.Cast<byte, float>(shadowR32.AsSpan()).Fill(0.8f);

            var texA = device.CreateTexture(
                new PreviewTextureDesc(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource),
                greenHalfAlpha, [new PreviewTextureSubresource(0, 4, 4, 4)]);
            var texB = device.CreateTexture(
                new PreviewTextureDesc(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource),
                blueOpaque, [new PreviewTextureSubresource(0, 4, 4, 4)]);
            var shadowTex = device.CreateTexture(
                new PreviewTextureDesc(4, 4, PreviewTextureFormat.R32Float, PreviewTextureUsage.ShaderResource),
                shadowR32, [new PreviewTextureSubresource(0, shadowR32.Length, 16, shadowR32.Length)]);
            var linearSampler = device.CreateSampler(new PreviewSamplerDesc(1, 1));
            var cmpSampler = device.CreateSampler(new PreviewSamplerDesc(1, 1, Comparison: true, ComparisonFunc: ShaderPreviewDepth.LEqual));

            PosUvVertex[] quad =
            [
                new(-1f, -1f, 0f, 1f, 0f, 0f),
                new( 1f, -1f, 0f, 1f, 1f, 0f),
                new( 1f,  1f, 0f, 1f, 1f, 1f),
                new(-1f,  1f, 0f, 1f, 0f, 1f)
            ];
            var vb = device.CreateBuffer<PosUvVertex>(quad, PreviewBufferKind.Vertex);
            var ib = device.CreateBuffer<uint>([0, 1, 2, 0, 2, 3], PreviewBufferKind.Index);

            try
            {
                device.ClearColor(target, new NumericsVector4(0.8f, 0.2f, 0.2f, 1.0f));
                device.SetRenderPass(new PreviewRenderPassDesc(target, default, pipe, 0, 0, 16, 16));
                device.SetGeometry(vb, ib, PosUvStride, PreviewPrimitiveTopology.TriangleList);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, texA);
                // Slot 1 intentionally left unbound to trigger cold EnsureZeroFallbackTexture allocation.
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, texB);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 3, shadowTex);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, linearSampler);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, cmpSampler);
                device.DrawIndexed(6);
                return device.ReadPixels(target, 16, 16, PreviewTextureFormat.Rgba8Unorm);
            }
            finally
            {
                device.DestroyBuffer(ib);
                device.DestroyBuffer(vb);
                device.DestroySampler(cmpSampler);
                device.DestroySampler(linearSampler);
                device.DestroyTexture(shadowTex);
                device.DestroyTexture(texB);
                device.DestroyTexture(texA);
                device.DestroyTexture(target);
                device.DestroyGraphicsPipeline(pipe);
            }
        }

        byte[] dx = RenderCold(ShaderPreviewBackendKind.Direct3D11);
        byte[] gl = RenderCold(ShaderPreviewBackendKind.OpenGL);

        int center = (8 * 16 + 8) * 4;
        // Background red must blend through (not opaque black), green from t0 and blue from t2 must both survive.
        Assert.InRange(gl[center + 0], (byte)96, (byte)108);
        Assert.InRange(gl[center + 1], (byte)70, (byte)82);
        Assert.InRange(gl[center + 2], (byte)70, (byte)82);
        for (int c = 0; c < 4; c++)
        {
            Assert.InRange(Math.Abs(dx[center + c] - gl[center + c]), 0, 2);
        }
    }

    [Fact]
    [Trait("Category", "Graphics")]
    public void HullDomainTessellation_ForkPhasePatchConstantsAndBackfaceCulling_RenderWithD3D11Parity()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        GraphicsTestProfile.AssertBackendAvailable(ShaderPreviewBackendKind.Direct3D11);
        GraphicsTestProfile.AssertBackendAvailable(ShaderPreviewBackendKind.OpenGL);

        const string vsHlsl = """
            struct VSIn { float4 pos : POSITION; float2 uv : TEXCOORD0; };
            struct VSOut { float4 pos : POSITION; float2 uv : TEXCOORD0; };
            VSOut main(VSIn i) { VSOut o; o.pos = i.pos; o.uv = i.uv; return o; }
            """;
        const string hsHlsl = """
            struct VSOut { float4 pos : POSITION; float2 uv : TEXCOORD0; };
            struct HSOut { float4 pos : POSITION; float2 uv : TEXCOORD0; };
            struct PatchOut
            {
                float edges[3] : SV_TessFactor;
                float inside : SV_InsideTessFactor;
            };
            PatchOut PatchMain(InputPatch<VSOut, 3> patch, uint pid : SV_PrimitiveID)
            {
                PatchOut o;
                o.edges[0] = 3.0;
                o.edges[1] = 3.0;
                o.edges[2] = 3.0;
                o.inside = 3.0;
                return o;
            }
            [domain("tri")]
            [partitioning("fractional_odd")]
            [outputtopology("triangle_cw")]
            [outputcontrolpoints(3)]
            [patchconstantfunc("PatchMain")]
            HSOut main(InputPatch<VSOut, 3> patch, uint id : SV_OutputControlPointID)
            {
                HSOut o;
                o.pos = patch[id].pos;
                o.uv = patch[id].uv;
                return o;
            }
            """;
        const string dsHlsl = """
            struct HSOut { float4 pos : POSITION; float2 uv : TEXCOORD0; };
            struct PatchOut
            {
                float edges[3] : SV_TessFactor;
                float inside : SV_InsideTessFactor;
            };
            struct DSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };
            [domain("tri")]
            DSOut main(PatchOut input, float3 bary : SV_DomainLocation, const OutputPatch<HSOut, 3> patch)
            {
                DSOut o;
                o.pos = patch[0].pos * bary.x + patch[1].pos * bary.y + patch[2].pos * bary.z;
                o.uv = patch[0].uv * bary.x + patch[1].uv * bary.y + patch[2].uv * bary.z;
                return o;
            }
            """;
        const string psHlsl = """
            float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target0
            {
                return float4(uv.x, uv.y, 0.5, 1.0);
            }
            """;

        byte[] vsDxbc = D3D11SourceCompiler.Compile(vsHlsl, "vs_5_0");
        byte[] hsDxbc = D3D11SourceCompiler.Compile(hsHlsl, "hs_5_0");
        byte[] dsDxbc = D3D11SourceCompiler.Compile(dsHlsl, "ds_5_0");
        byte[] psDxbc = D3D11SourceCompiler.Compile(psHlsl, "ps_5_0");

        var translated = DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(
            vsDxbc, psDxbc, GlslTargetProfile.OpenGl45Core, HullBytecode: hsDxbc, DomainBytecode: dsDxbc));
        Assert.NotNull(translated.TessControl);
        Assert.NotNull(translated.TessEvaluation);
        Assert.Contains("opc_arr[", translated.TessControl!.GlslSource, StringComparison.Ordinal);
        Assert.Contains("dxbc_phase_inst < 3u", translated.TessControl.GlslSource, StringComparison.Ordinal);
        Assert.Contains("layout(triangles, fractional_odd_spacing, ccw) in;", translated.TessEvaluation!.GlslSource, StringComparison.Ordinal);

        // Front-facing triangle under FrontCounterClockwise = true + Back culling: CCW in clip space.
        PosUvVertex[] frontPatch =
        [
            new(-0.8f, -0.8f, 0.5f, 1f, 0f, 0f),
            new( 0.8f, -0.8f, 0.5f, 1f, 1f, 0f),
            new( 0.0f,  0.8f, 0.5f, 1f, 0.5f, 1f)
        ];

        var state = new ShaderPreviewState
        {
            Cull = ShaderPreviewCull.Back,
            ZTest = ShaderPreviewDepth.Off,
            ZWrite = false
        };
        var desc = new PreviewGraphicsPipelineDesc(
            new ShaderPreviewStage(vsDxbc, [], []),
            new ShaderPreviewStage(psDxbc, [], []),
            state,
            PosUvAttributes,
            PosUvStride,
            Hull: new ShaderPreviewStage(hsDxbc, [], []),
            Domain: new ShaderPreviewStage(dsDxbc, [], []),
            FrontCounterClockwise: true);

        byte[] RenderTess(ShaderPreviewBackendKind kind)
        {
            using var device = GraphicsTestProfile.CreateDevice(kind);
            using var scope = device.EnterContextScope();
            var pipe = device.CreateGraphicsPipeline(desc);
            var target = device.CreateTexture(new PreviewTextureDesc(
                32, 32, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
            var vb = device.CreateBuffer<PosUvVertex>(frontPatch, PreviewBufferKind.Vertex);
            var ib = device.CreateBuffer<uint>([0, 1, 2], PreviewBufferKind.Index);
            try
            {
                device.ClearColor(target, new NumericsVector4(0f, 0f, 0f, 1f));
                device.SetRenderPass(new PreviewRenderPassDesc(target, default, pipe, 0, 0, 32, 32));
                device.SetGeometry(vb, ib, PosUvStride, PreviewPrimitiveTopology.TrianglePatchList);
                device.DrawIndexed(3);
                return device.ReadPixels(target, 32, 32, PreviewTextureFormat.Rgba8Unorm);
            }
            finally
            {
                device.DestroyBuffer(ib);
                device.DestroyBuffer(vb);
                device.DestroyTexture(target);
                device.DestroyGraphicsPipeline(pipe);
            }
        }

        byte[] dx = RenderTess(ShaderPreviewBackendKind.Direct3D11);
        byte[] gl = RenderTess(ShaderPreviewBackendKind.OpenGL);

        int center = (16 * 32 + 16) * 4;
        Assert.True(dx[center + 2] > 100, $"Expected D3D11 tessellated front triangle visible at center, got B={dx[center + 2]}.");
        Assert.True(gl[center + 2] > 100, $"Expected OpenGL tessellated front triangle visible at center, got B={gl[center + 2]}.");
        int maxDiff = 0;
        for (int i = 0; i < dx.Length; i++)
        {
            maxDiff = Math.Max(maxDiff, Math.Abs(dx[i] - gl[i]));
        }
        Assert.InRange(maxDiff, 0, 2);
    }

    [Fact]
    [Trait("Category", "Graphics")]
    public void ShaderTranslationPolicyPrefer_UnboundOptionalSamplerAndTexture_RendersWithoutThrowingOnOpenGl()
    {
        GraphicsTestProfile.AssertBackendAvailable(ShaderPreviewBackendKind.OpenGL);

        var route = new GraphicsRoute(ShaderPreviewBackendKind.OpenGL, ShaderTranslationPolicy.Prefer);
        using var selection = GraphicsRouting.Push(route);
        using var device = GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.OpenGL);
        using var scope = device.EnterContextScope();

        var vs = new ShaderPreviewStage(PreviewSpirvTransformTests.Transform(), [], [])
        {
            EntryPoint = "transform",
            VertexChannels = new Dictionary<int, int> { [0] = 0, [4] = 4 }
        };
        var ps = new ShaderPreviewStage(
            PreviewSpirvTransformTests.Tint(),
            [],
            [new ShaderPreviewTextureBinding("palette", 0, 0, ShaderPreviewTextureDimension.Texture2D)])
        {
            EntryPoint = "tint"
        };
        var attributes = ShaderPreviewRenderer.ExtractVertexAttributes(vs, false, false);
        attributes[1] = attributes[1] with { ByteOffset = 8 };
        var state = new ShaderPreviewState { ZWrite = false, ZTest = ShaderPreviewDepth.Off, Cull = ShaderPreviewCull.Off };
        var pipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(vs, ps, state, attributes, 16));

        var output = device.CreateTexture(new PreviewTextureDesc(
            4, 4, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        byte[] solidTeal = [0, 200, 160, 255];
        var tex = device.CreateTexture(
            new PreviewTextureDesc(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource),
            solidTeal, [new PreviewTextureSubresource(0, 4, 4, 4)]);
        NumericsVector4[] quad =
        [
            new(-2f / 7, -3f / 7, 0, 0), new(4f / 7, -1f / 7, 1, 0),
            new(2f / 7, 3f / 7, 1, 1), new(-4f / 7, 1f / 7, 0, 1)
        ];
        var vb = device.CreateBuffer<NumericsVector4>(quad, PreviewBufferKind.Vertex);
        var ib = device.CreateBuffer<uint>([0, 1, 2, 0, 2, 3], PreviewBufferKind.Index);

        try
        {
            // Bind texture without binding sampler slot 0: must use fallback sampler cleanly instead of throwing.
            device.ClearColor(output, NumericsVector4.Zero);
            device.SetRenderPass(new PreviewRenderPassDesc(output, default, pipeline, 0, 0, 4, 4));
            device.SetGeometry(vb, ib, 16, PreviewPrimitiveTopology.TriangleList);
            device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, tex);
            device.DrawIndexed(6);

            byte[] pixelsWithTexture = device.ReadPixels(output, 4, 4, PreviewTextureFormat.Rgba8Unorm);
            Assert.Equal(4 * 4 * 4, pixelsWithTexture.Length);
            Assert.InRange(pixelsWithTexture[1], (byte)45, (byte)55);
            Assert.InRange(pixelsWithTexture[2], (byte)155, (byte)165);
            Assert.Equal((byte)255, pixelsWithTexture[3]);

            // Unbind both texture and sampler slot 0: must use zero fallback texture cleanly instead of throwing.
            device.ClearBindings();
            device.ClearColor(output, NumericsVector4.One);
            device.SetRenderPass(new PreviewRenderPassDesc(output, default, pipeline, 0, 0, 4, 4));
            device.SetGeometry(vb, ib, 16, PreviewPrimitiveTopology.TriangleList);
            device.DrawIndexed(6);

            byte[] pixelsFallback = device.ReadPixels(output, 4, 4, PreviewTextureFormat.Rgba8Unorm);
            Assert.Equal((byte)0, pixelsFallback[0]);
            Assert.Equal((byte)0, pixelsFallback[1]);
            Assert.Equal((byte)0, pixelsFallback[2]);
            Assert.Equal((byte)0, pixelsFallback[3]);
        }
        finally
        {
            device.ClearBindings();
            device.DestroyBuffer(ib);
            device.DestroyBuffer(vb);
            device.DestroyTexture(tex);
            device.DestroyTexture(output);
            device.DestroyGraphicsPipeline(pipeline);
        }
    }

    private sealed record SyntheticPass(
        string PassName,
        string Mode,
        ShaderPreviewStage VertexStage,
        ShaderPreviewStage PixelStage)
        : ShaderPreviewPassDefinition(PassType.Normal, PassName, Mode, "", [0], [0])
    {
        public ShaderPreviewState State { get; init; } = new();
        public override bool HasDirect3D11 => true;
    }

    private sealed class SyntheticReader(
        string name,
        ShaderPreviewSubShader[] subShaders,
        IReadOnlyDictionary<string, NumericsVector4> values) : ShaderPreviewReader
    {
        public override string Name => name;
        public override IReadOnlyList<ShaderPreviewSubShader> SubShaders => subShaders;
        public override IReadOnlyDictionary<string, NumericsVector4> Values => values;
        public override IReadOnlyDictionary<string, string> TextureDefaults { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlyDictionary<string, string> Dependencies { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlySet<string> PropertyKeywords { get; } = new HashSet<string>(StringComparer.Ordinal);

        protected override IEnumerable<IReadOnlyList<string>> GetVariantKeywords(ShaderPreviewPassDefinition pass, ShaderPreviewProgramKind kind) =>
            [Array.Empty<string>()];

        public override LegacyShaderPreviewPass PreparePass(
            ShaderPreviewSubShader subShader,
            ShaderPreviewPassDefinition pass,
            IReadOnlySet<string> enabledKeywords,
            IReadOnlyDictionary<string, NumericsVector4> passValues)
        {
            var p = (SyntheticPass)pass;
            return new LegacyShaderPreviewPass(Name, p.PassName, p.Mode, [], p.State, p.VertexStage, p.PixelStage);
        }
    }
}
