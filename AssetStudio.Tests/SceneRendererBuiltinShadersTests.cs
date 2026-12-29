#nullable enable
using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Pipelines;
using Xunit;
using Xunit.Abstractions;
using NMatrix = System.Numerics.Matrix4x4;
using NVector3 = System.Numerics.Vector3;
using NVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class SceneRendererBuiltinShadersTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    private static bool IsLiveD3D11Available() =>
        OperatingSystem.IsWindows() && D3D11PreviewDevice.IsSupportedOnCurrentHost();

    [Fact]
    public void BuiltinShadersFile_IsPureCSharpWithZeroAvaloniaImportsAndZeroLocalPaths()
    {
        var repoRoot = SyntheticSerializedFile.LocateRepositoryRoot();
        var path = Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "SceneRendererBuiltinShaders.cs");
        Assert.True(File.Exists(path), $"Expected {path} to exist.");

        string src = File.ReadAllText(path);
        Assert.DoesNotContain("using Avalonia", src, StringComparison.Ordinal);
        Assert.DoesNotContain("C:\\", src, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("d3dcompiler_47", src, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("#nullable enable", src, StringComparison.Ordinal);
    }

    [Fact]
    public void ConstantBufferStructs_MatchExactHlslSizesAndFieldOffsets()
    {
        // Vector4Array16
        Assert.Equal(Vector4Array16.SizeInBytes, Marshal.SizeOf<Vector4Array16>());
        Assert.Equal(Vector4Array16.SizeInBytes, Unsafe.SizeOf<Vector4Array16>());
        var arr = default(Vector4Array16);
        for (int i = 0; i < Vector4Array16.Length; i++)
        {
            arr[i] = new NVector4(i + 1f, i + 2f, i + 3f, i + 4f);
        }
        for (int i = 0; i < Vector4Array16.Length; i++)
        {
            Assert.Equal(new NVector4(i + 1f, i + 2f, i + 3f, i + 4f), arr[i]);
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = arr[-1]);
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = arr[16]);

        // SceneFrameCb (cb0, 1408B = 88 float4s)
        Assert.Equal(SceneFrameCb.SizeInBytes, Marshal.SizeOf<SceneFrameCb>());
        Assert.Equal(SceneFrameCb.SizeInBytes, Unsafe.SizeOf<SceneFrameCb>());
        Assert.Equal(0, (int)Marshal.OffsetOf<SceneFrameCb>(nameof(SceneFrameCb.ViewProj)));
        Assert.Equal(64, (int)Marshal.OffsetOf<SceneFrameCb>(nameof(SceneFrameCb.CameraPos)));
        Assert.Equal(80, (int)Marshal.OffsetOf<SceneFrameCb>(nameof(SceneFrameCb.MainLightDir)));
        Assert.Equal(96, (int)Marshal.OffsetOf<SceneFrameCb>(nameof(SceneFrameCb.MainLightColor)));
        Assert.Equal(112, (int)Marshal.OffsetOf<SceneFrameCb>(nameof(SceneFrameCb.MainLightShadowParams)));
        Assert.Equal(128, (int)Marshal.OffsetOf<SceneFrameCb>(nameof(SceneFrameCb.MainLightWorldToShadow)));
        Assert.Equal(192, (int)Marshal.OffsetOf<SceneFrameCb>(nameof(SceneFrameCb.MainLightShadowmapSize)));
        Assert.Equal(208, (int)Marshal.OffsetOf<SceneFrameCb>(nameof(SceneFrameCb.FogParams)));
        Assert.Equal(224, (int)Marshal.OffsetOf<SceneFrameCb>(nameof(SceneFrameCb.FogColor)));
        Assert.Equal(240, (int)Marshal.OffsetOf<SceneFrameCb>(nameof(SceneFrameCb.SHAr)));
        Assert.Equal(256, (int)Marshal.OffsetOf<SceneFrameCb>(nameof(SceneFrameCb.SHAg)));
        Assert.Equal(272, (int)Marshal.OffsetOf<SceneFrameCb>(nameof(SceneFrameCb.SHAb)));
        Assert.Equal(288, (int)Marshal.OffsetOf<SceneFrameCb>(nameof(SceneFrameCb.SHBr)));
        Assert.Equal(304, (int)Marshal.OffsetOf<SceneFrameCb>(nameof(SceneFrameCb.SHBg)));
        Assert.Equal(320, (int)Marshal.OffsetOf<SceneFrameCb>(nameof(SceneFrameCb.SHBb)));
        Assert.Equal(336, (int)Marshal.OffsetOf<SceneFrameCb>(nameof(SceneFrameCb.SHC)));
        Assert.Equal(352, (int)Marshal.OffsetOf<SceneFrameCb>(nameof(SceneFrameCb.SpecCubeHdr)));
        Assert.Equal(368, (int)Marshal.OffsetOf<SceneFrameCb>(nameof(SceneFrameCb.AdditionalLightCount)));
        Assert.Equal(384, (int)Marshal.OffsetOf<SceneFrameCb>(nameof(SceneFrameCb.AdditionalLightPos)));
        Assert.Equal(640, (int)Marshal.OffsetOf<SceneFrameCb>(nameof(SceneFrameCb.AdditionalLightColor)));
        Assert.Equal(896, (int)Marshal.OffsetOf<SceneFrameCb>(nameof(SceneFrameCb.AdditionalLightAtten)));
        Assert.Equal(1152, (int)Marshal.OffsetOf<SceneFrameCb>(nameof(SceneFrameCb.AdditionalLightSpotDir)));

        // FallbackObjectCb (cb1, 240B = 15 float4s)
        Assert.Equal(FallbackObjectCb.SizeInBytes, Marshal.SizeOf<FallbackObjectCb>());
        Assert.Equal(FallbackObjectCb.SizeInBytes, Unsafe.SizeOf<FallbackObjectCb>());
        Assert.Equal(0, (int)Marshal.OffsetOf<FallbackObjectCb>(nameof(FallbackObjectCb.ObjectToWorld)));
        Assert.Equal(64, (int)Marshal.OffsetOf<FallbackObjectCb>(nameof(FallbackObjectCb.WorldToObject)));
        Assert.Equal(128, (int)Marshal.OffsetOf<FallbackObjectCb>(nameof(FallbackObjectCb.WorldTransformParams)));
        Assert.Equal(144, (int)Marshal.OffsetOf<FallbackObjectCb>(nameof(FallbackObjectCb.LightmapST)));
        Assert.Equal(160, (int)Marshal.OffsetOf<FallbackObjectCb>(nameof(FallbackObjectCb.BaseColor)));
        Assert.Equal(176, (int)Marshal.OffsetOf<FallbackObjectCb>(nameof(FallbackObjectCb.EmissionColor)));
        Assert.Equal(192, (int)Marshal.OffsetOf<FallbackObjectCb>(nameof(FallbackObjectCb.UvScaleOffset)));
        Assert.Equal(208, (int)Marshal.OffsetOf<FallbackObjectCb>(nameof(FallbackObjectCb.PbrParams)));
        Assert.Equal(224, (int)Marshal.OffsetOf<FallbackObjectCb>(nameof(FallbackObjectCb.AlphaCutoff)));
        Assert.Equal(228, (int)Marshal.OffsetOf<FallbackObjectCb>(nameof(FallbackObjectCb.MaskMode)));
        Assert.Equal(232, (int)Marshal.OffsetOf<FallbackObjectCb>(nameof(FallbackObjectCb.SurfaceFlags)));
        Assert.Equal(236, (int)Marshal.OffsetOf<FallbackObjectCb>(nameof(FallbackObjectCb.LightmapHdrScale)));

        // ShadowCasterCb (cb0, 192B = 12 float4s)
        Assert.Equal(ShadowCasterCb.SizeInBytes, Marshal.SizeOf<ShadowCasterCb>());
        Assert.Equal(ShadowCasterCb.SizeInBytes, Unsafe.SizeOf<ShadowCasterCb>());
        Assert.Equal(0, (int)Marshal.OffsetOf<ShadowCasterCb>(nameof(ShadowCasterCb.LightViewProj)));
        Assert.Equal(64, (int)Marshal.OffsetOf<ShadowCasterCb>(nameof(ShadowCasterCb.ObjectToWorld)));
        Assert.Equal(128, (int)Marshal.OffsetOf<ShadowCasterCb>(nameof(ShadowCasterCb.ShadowBias)));
        Assert.Equal(144, (int)Marshal.OffsetOf<ShadowCasterCb>(nameof(ShadowCasterCb.LightDir)));
        Assert.Equal(160, (int)Marshal.OffsetOf<ShadowCasterCb>(nameof(ShadowCasterCb.UvScaleOffset)));
        Assert.Equal(176, (int)Marshal.OffsetOf<ShadowCasterCb>(nameof(ShadowCasterCb.Cutoff)));

        // ScreenSpaceShadowCb (cb0, 480B = 30 float4s)
        Assert.Equal(ScreenSpaceShadowCb.SizeInBytes, Marshal.SizeOf<ScreenSpaceShadowCb>());
        Assert.Equal(ScreenSpaceShadowCb.SizeInBytes, Unsafe.SizeOf<ScreenSpaceShadowCb>());
        Assert.Equal(0, (int)Marshal.OffsetOf<ScreenSpaceShadowCb>(nameof(ScreenSpaceShadowCb.InvViewProj)));
        Assert.Equal(64, (int)Marshal.OffsetOf<ScreenSpaceShadowCb>(nameof(ScreenSpaceShadowCb.MainLightWorldToShadow)));
        Assert.Equal(128, (int)Marshal.OffsetOf<ScreenSpaceShadowCb>(nameof(ScreenSpaceShadowCb.CascadeWorldToShadow1)));
        Assert.Equal(192, (int)Marshal.OffsetOf<ScreenSpaceShadowCb>(nameof(ScreenSpaceShadowCb.CascadeWorldToShadow2)));
        Assert.Equal(256, (int)Marshal.OffsetOf<ScreenSpaceShadowCb>(nameof(ScreenSpaceShadowCb.CascadeWorldToShadow3)));
        Assert.Equal(320, (int)Marshal.OffsetOf<ScreenSpaceShadowCb>(nameof(ScreenSpaceShadowCb.SplitSphere0)));
        Assert.Equal(336, (int)Marshal.OffsetOf<ScreenSpaceShadowCb>(nameof(ScreenSpaceShadowCb.SplitSphere1)));
        Assert.Equal(352, (int)Marshal.OffsetOf<ScreenSpaceShadowCb>(nameof(ScreenSpaceShadowCb.SplitSphere2)));
        Assert.Equal(368, (int)Marshal.OffsetOf<ScreenSpaceShadowCb>(nameof(ScreenSpaceShadowCb.SplitSphere3)));
        Assert.Equal(384, (int)Marshal.OffsetOf<ScreenSpaceShadowCb>(nameof(ScreenSpaceShadowCb.SplitSqRadii)));
        Assert.Equal(400, (int)Marshal.OffsetOf<ScreenSpaceShadowCb>(nameof(ScreenSpaceShadowCb.CascadeBorders)));
        Assert.Equal(416, (int)Marshal.OffsetOf<ScreenSpaceShadowCb>(nameof(ScreenSpaceShadowCb.CameraPos)));
        Assert.Equal(432, (int)Marshal.OffsetOf<ScreenSpaceShadowCb>(nameof(ScreenSpaceShadowCb.MainLightShadowParams)));
        Assert.Equal(448, (int)Marshal.OffsetOf<ScreenSpaceShadowCb>(nameof(ScreenSpaceShadowCb.MainLightShadowmapSize)));
        Assert.Equal(464, (int)Marshal.OffsetOf<ScreenSpaceShadowCb>(nameof(ScreenSpaceShadowCb.CascadeParams)));

        // CubemapPrefilterCb (cb0, 16B = 1 float4)
        Assert.Equal(CubemapPrefilterCb.SizeInBytes, Marshal.SizeOf<CubemapPrefilterCb>());
        Assert.Equal(CubemapPrefilterCb.SizeInBytes, Unsafe.SizeOf<CubemapPrefilterCb>());
        Assert.Equal(0, (int)Marshal.OffsetOf<CubemapPrefilterCb>(nameof(CubemapPrefilterCb.FaceIndex)));
        Assert.Equal(4, (int)Marshal.OffsetOf<CubemapPrefilterCb>(nameof(CubemapPrefilterCb.Roughness)));
        Assert.Equal(8, (int)Marshal.OffsetOf<CubemapPrefilterCb>(nameof(CubemapPrefilterCb.SourceSize)));
        Assert.Equal(12, (int)Marshal.OffsetOf<CubemapPrefilterCb>(nameof(CubemapPrefilterCb.SampleCount)));
    }

    [Fact]
    public void AllEmbeddedDxbcBlobs_HaveValidMagicChecksumsAndParseCleanly()
    {
        Assert.Equal(13, SceneRendererBuiltinShaders.AllShaders.Count);

        Span<byte> expectedDigest = stackalloc byte[16];
        foreach (var shader in SceneRendererBuiltinShaders.AllShaders)
        {
            byte[] bytes = shader.Bytecode;
            Assert.True(bytes.Length >= 32, $"{shader.Name}: DXBC container is too small ({bytes.Length} bytes).");
            Assert.Equal((byte)'D', bytes[0]);
            Assert.Equal((byte)'X', bytes[1]);
            Assert.Equal((byte)'B', bytes[2]);
            Assert.Equal((byte)'C', bytes[3]);

            uint declaredSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(24, 4));
            Assert.Equal((uint)bytes.Length, declaredSize);

            UrpRenderPipelineProvider.ComputeDxbcChecksum(bytes, expectedDigest);
            Assert.True(
                bytes.AsSpan(4, 16).SequenceEqual(expectedDigest),
                $"{shader.Name}: embedded 16-byte DXBC MD5 checksum does not match UrpRenderPipelineProvider.ComputeDxbcChecksum.");

            var parsed = DxbcParser.Parse(bytes);
            var expectedStage = shader.Stage == ShaderPreviewProgramKind.Vertex
                ? DxbcShaderStage.Vertex
                : DxbcShaderStage.Pixel;
            Assert.Equal(expectedStage, parsed.Stage);
            int expectedMajor = shader.Name == nameof(SceneRendererBuiltinShaders.FallbackPbrPs) ? 5 : 4;
            Assert.Equal(expectedMajor, parsed.MajorVersion);
            Assert.Equal(0, parsed.MinorVersion);
            Assert.NotEmpty(parsed.Instructions);
            _output.WriteLine($"{shader.Name}: {bytes.Length}B, SM {parsed.MajorVersion}.{parsed.MinorVersion}, {parsed.Instructions.Count} inst, {parsed.ConstantBuffers.Count} CBs, {parsed.Resources.Count} SRVs");
        }
    }

    [Fact]
    public void AllBuiltinPipelines_TranspileCleanlyToGlsl450AndGlsl410()
    {
        Assert.Equal(9, SceneRendererBuiltinShaders.AllPipelines.Count);

        foreach (var pipe in SceneRendererBuiltinShaders.AllPipelines)
        {
            foreach (var profile in new[] { GlslTargetProfile.OpenGl45Core, GlslTargetProfile.OpenGl41Core })
            {
                var translated = DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(
                    pipe.VertexBytecode,
                    pipe.FragmentBytecode,
                    profile));

                Assert.StartsWith($"#version {profile.GlslVersion} core", translated.Vertex.GlslSource, StringComparison.Ordinal);
                Assert.NotNull(translated.Fragment);
                Assert.StartsWith($"#version {profile.GlslVersion} core", translated.Fragment!.GlslSource, StringComparison.Ordinal);
                Assert.Contains("gl_Position", translated.Vertex.GlslSource, StringComparison.Ordinal);
                Assert.Contains("void main()", translated.Fragment.GlslSource, StringComparison.Ordinal);

                if (pipe.Name == "FallbackPbr")
                {
                    Assert.Contains(translated.UniformBuffers, u => u.Stage == DxbcShaderStage.Pixel && u.DxbcSlot == SceneFrameCb.Slot && u.Vec4Count == 88);
                    Assert.Contains(translated.UniformBuffers, u => u.Stage == DxbcShaderStage.Pixel && u.DxbcSlot == FallbackObjectCb.Slot && u.Vec4Count == 15);
                    Assert.Contains(translated.CombinedSamplers, s => s.IsShadowComparison && s.TextureSlot == SceneRendererBuiltinShaders.FallbackShadowMapSlot && s.SamplerSlot == SceneRendererBuiltinShaders.FallbackShadowCmpSamplerSlot);
                    Assert.Contains(translated.CombinedSamplers, s => s.TextureSlot == SceneRendererBuiltinShaders.FallbackBaseMapSlot && s.SamplerSlot == SceneRendererBuiltinShaders.FallbackLinearSamplerSlot);
                    Assert.Contains(translated.CombinedSamplers, s => s.TextureSlot == SceneRendererBuiltinShaders.FallbackLightmapSlot && s.SamplerSlot == SceneRendererBuiltinShaders.FallbackLinearClampSamplerSlot);
                    Assert.Contains(translated.CombinedSamplers, s => s.TextureSlot == SceneRendererBuiltinShaders.FallbackLightmapDirSlot && s.SamplerSlot == SceneRendererBuiltinShaders.FallbackLinearClampSamplerSlot);
                    Assert.Contains(translated.CombinedSamplers, s => s.TextureSlot == SceneRendererBuiltinShaders.FallbackShadowMaskSlot && s.SamplerSlot == SceneRendererBuiltinShaders.FallbackLinearClampSamplerSlot);
                    Assert.Contains(translated.CombinedSamplers, s => s.Dimension == DxbcResourceDimension.TextureCube && s.TextureSlot == SceneRendererBuiltinShaders.FallbackSpecCubeSlot && s.SamplerSlot == SceneRendererBuiltinShaders.FallbackLinearClampSamplerSlot);
                    Assert.Contains("sampler2DShadow", translated.Fragment.GlslSource, StringComparison.Ordinal);
                    Assert.Contains("samplerCube", translated.Fragment.GlslSource, StringComparison.Ordinal);
                }
                else if (pipe.Name == "ReflectionProbeAtlas")
                {
                    Assert.Contains(translated.UniformBuffers, u => u.Stage == DxbcShaderStage.Pixel && u.DxbcSlot == 0 && u.Vec4Count == 2);
                    Assert.Contains(translated.CombinedSamplers, s => s.Dimension == DxbcResourceDimension.TextureCube && s.TextureSlot == SceneRendererBuiltinShaders.ReflectionProbeAtlasSourceSlot);
                }
                else if (pipe.Name == "ScreenSpaceShadowCollect")
                {
                    Assert.Contains(translated.UniformBuffers, u => u.Stage == DxbcShaderStage.Pixel && u.DxbcSlot == ScreenSpaceShadowCb.Slot && u.Vec4Count == 30);
                    Assert.Contains(translated.CombinedSamplers, s => s.IsShadowComparison && s.TextureSlot == SceneRendererBuiltinShaders.ScreenSpaceShadowMapSlot && s.SamplerSlot == SceneRendererBuiltinShaders.ScreenSpaceShadowCmpSamplerSlot);
                }
                else if (pipe.Name == "CubemapPrefilter")
                {
                    Assert.Contains(translated.UniformBuffers, u => u.Stage == DxbcShaderStage.Pixel && u.DxbcSlot == CubemapPrefilterCb.Slot && u.Vec4Count == 1);
                    Assert.Contains(translated.CombinedSamplers, s => s.Dimension == DxbcResourceDimension.TextureCube && s.TextureSlot == SceneRendererBuiltinShaders.CubemapPrefilterSourceSlot);
                }
            }
        }
    }

    [Fact]
    public void AllBuiltinPipelines_CompileOnLiveD3D11DeviceWithoutErrors()
    {
        if (!IsLiveD3D11Available())
        {
            return;
        }

        using var device = new D3D11PreviewDevice();
        using (device.EnterContextScope())
        {
            foreach (var pipe in SceneRendererBuiltinShaders.AllPipelines)
            {
                var state = new ShaderPreviewState
                {
                    Cull = ShaderPreviewCull.Off,
                    ZTest = pipe.DepthOnly ? ShaderPreviewDepth.GEqual : ShaderPreviewDepth.Always,
                    ZWrite = pipe.DepthOnly,
                    Blend = false
                };

                var handle = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: SceneRendererBuiltinShaders.CreateStage(pipe.VertexBytecode),
                    Fragment: SceneRendererBuiltinShaders.CreateStage(pipe.FragmentBytecode),
                    State: state,
                    VertexAttributes: pipe.VertexAttributes,
                    VertexStride: pipe.VertexStride,
                    DepthOnly: pipe.DepthOnly));

                Assert.True(handle.IsValid, $"D3D11 failed to create pipeline '{pipe.Name}'.");
            }
        }
    }

    [Fact]
    public void LiveD3D11_FallbackPbr_ShadowCaster_AndAcesTonemap_ProduceLitShadowedAndTonemappedOutput()
    {
        if (!IsLiveD3D11Available())
        {
            return;
        }

        const int colorSize = 64;
        const int shadowSize = 128;

        using var device = new D3D11PreviewDevice();
        using (device.EnterContextScope())
        {
            // Verify whether PreviewSamplerDesc exposes an explicit ComparisonFunc or defaults to LEqual.
            bool supportsGEqualComparison = TryCreateComparisonSampler(device, ShaderPreviewDepth.GEqual, out var shadowCmpSampler);
            bool useReversedZShadow = supportsGEqualComparison;
            if (!supportsGEqualComparison)
            {
                shadowCmpSampler = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: 1, Comparison: true));
            }

            var linearWrapSampler = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: 0));
            var linearClampSampler = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: 1));
            var whiteTex = CreateSolidTexture2D(device, 255, 255, 255, 255);
            var neutralNormalTex = CreateSolidTexture2D(device, 128, 128, 255, 255);
            var envCube = CreateSolidCubemap(device, new NVector4(0.10f, 0.12f, 0.16f, 1f));

            // 1. Create shadow map (Depth32Float) + HDR target (Rgba16Float) + Depth + Present (Rgba8Unorm)
            var shadowMap = device.CreateTexture(new PreviewTextureDesc(
                shadowSize, shadowSize, PreviewTextureFormat.Depth32Float,
                PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource,
                IncludeStencil: false));
            var hdrTarget = device.CreateTexture(new PreviewTextureDesc(
                colorSize, colorSize, PreviewTextureFormat.Rgba16Float,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource));
            var sceneDepth = device.CreateTexture(new PreviewTextureDesc(
                colorSize, colorSize, PreviewTextureFormat.Depth32Float,
                PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource,
                IncludeStencil: false));
            var presentTarget = device.CreateTexture(new PreviewTextureDesc(
                colorSize, colorSize, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));

            // 2. Create pipelines
            var shadowPipe = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.ShadowCasterOpaqueVs),
                Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.ShadowCasterOpaquePs),
                State: new ShaderPreviewState
                {
                    Cull = ShaderPreviewCull.Off,
                    ZTest = useReversedZShadow ? ShaderPreviewDepth.GEqual : ShaderPreviewDepth.LEqual,
                    ZWrite = true,
                    Blend = false
                },
                VertexAttributes: SceneRendererBuiltinShaders.ShadowCasterVertexAttributes,
                VertexStride: ShaderPreviewRenderer.VertexStride,
                DepthOnly: true));

            var pbrPipe = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FallbackPbrVs),
                Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FallbackPbrPs),
                State: new ShaderPreviewState
                {
                    Cull = ShaderPreviewCull.Off,
                    ZTest = ShaderPreviewDepth.GEqual,
                    ZWrite = true,
                    Blend = false
                },
                VertexAttributes: SceneRendererBuiltinShaders.FallbackPbrVertexAttributes,
                VertexStride: ShaderPreviewRenderer.VertexStride));

            var tonemapPipe = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.AcesTonemapResolvePs),
                State: new ShaderPreviewState
                {
                    Cull = ShaderPreviewCull.Off,
                    ZTest = ShaderPreviewDepth.Always,
                    ZWrite = false,
                    Blend = false
                },
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));

            // 3. Geometry:
            //    Ground plane at y=0 covering x in [-2, 2], z in [-2, 2], normal +Y.
            //    Occluder quad at y=1.5 covering ONLY right half x in [0.1, 2.2], z in [-2, 2].
            var (groundVb, groundIb, groundIdxCount) = CreateHorizontalQuad(device, -2f, 2f, -2f, 2f, y: 0f);
            var (occluderVb, occluderIb, occluderIdxCount) = CreateHorizontalQuad(device, 0.1f, 2.2f, -2f, 2f, y: 1.5f);

            // Top-down ortho matrix mapping x in [-2, 2] -> [-1, 1], z in [-2, 2] -> [-1, 1], y in [0..4] -> depth:
            // Forward-Z: y=4 (near light) -> 0.0, y=0 (ground) -> 1.0 (occluder y=1.5 -> 0.625, ground y=0 -> 0.90 via y in [-0.4, 3.6]).
            // Reversed-Z: y=4 (near light) -> 1.0, y=0 (ground) -> 0.10 (occluder y=1.5 -> 0.4375 > ground 0.10 > clear 0.0).
            var lightViewProj = CreateTopDownOrtho(minX: -2f, maxX: 2f, minZ: -2f, maxZ: 2f, topY: 4f, bottomY: -0.5f, reversedZ: useReversedZShadow);
            var ndcToShadowTex = new NMatrix(
                0.5f, 0f, 0f, 0f,
                0f, -0.5f, 0f, 0f,
                0f, 0f, 1f, 0f,
                0.5f, 0.5f, 0f, 1f);
            var worldToShadow = lightViewProj * ndcToShadowTex;

            // Verify Reversed-Z ShadowCaster depth independently (even when LEqual sampler is active pre-merge)
            {
                var revZShadowPipe = useReversedZShadow
                    ? shadowPipe
                    : device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                        Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.ShadowCasterOpaqueVs),
                        Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.ShadowCasterOpaquePs),
                        State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.GEqual, ZWrite = true, Blend = false },
                        VertexAttributes: SceneRendererBuiltinShaders.ShadowCasterVertexAttributes,
                        VertexStride: ShaderPreviewRenderer.VertexStride,
                        DepthOnly: true));
                var revLightVp = CreateTopDownOrtho(-2f, 2f, -2f, 2f, topY: 4f, bottomY: -0.5f, reversedZ: true);
                var revCb = ShadowCasterCb.CreateDefault();
                revCb.LightViewProj = revLightVp;
                revCb.LightDir = new NVector4(0f, 1f, 0f, 0f);
                var revCbHandle = device.CreateBuffer<ShadowCasterCb>([revCb], PreviewBufferKind.Constant, mutable: true);

                device.ClearBindings();
                device.ClearDepth(shadowMap, 0f);
                device.SetRenderPass(new PreviewRenderPassDesc(default, shadowMap, revZShadowPipe, 0, 0, shadowSize, shadowSize));
                device.SetGeometry(occluderVb, occluderIb, ShaderPreviewRenderer.VertexStride, PreviewPrimitiveTopology.TriangleList);
                device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, ShadowCasterCb.Slot, revCbHandle);
                device.DrawIndexed(occluderIdxCount);

                byte[] depthBytes = device.ReadPixels(shadowMap, shadowSize, shadowSize, PreviewTextureFormat.Depth32Float);
                var depthFloats = MemoryMarshal.Cast<byte, float>(depthBytes);
                float leftDepth = depthFloats[(shadowSize / 2) * shadowSize + (shadowSize / 4)];
                float rightDepth = depthFloats[(shadowSize / 2) * shadowSize + (3 * shadowSize / 4)];
                Assert.Equal(0f, leftDepth, 4);
                Assert.InRange(rightDepth, 0.35f, 0.55f); // (1.5 - (-0.5)) / (4.0 - (-0.5)) = 2.0 / 4.5 = 0.4444
            }

            // 4. Shadow Pass for live PBR comparison
            var shadowCb = ShadowCasterCb.CreateDefault();
            shadowCb.LightViewProj = lightViewProj;
            shadowCb.LightDir = new NVector4(0f, 1f, 0f, 0f);
            var shadowCbHandle = device.CreateBuffer<ShadowCasterCb>([shadowCb], PreviewBufferKind.Constant, mutable: true);

            device.ClearBindings();
            device.ClearDepth(shadowMap, useReversedZShadow ? 0f : 1f);
            device.SetRenderPass(new PreviewRenderPassDesc(default, shadowMap, shadowPipe, 0, 0, shadowSize, shadowSize));
            device.SetGeometry(occluderVb, occluderIb, ShaderPreviewRenderer.VertexStride, PreviewPrimitiveTopology.TriangleList);
            device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, ShadowCasterCb.Slot, shadowCbHandle);
            device.DrawIndexed(occluderIdxCount);

            // 5. Fallback PBR Pass (render ground only into Rgba16Float HDR target)
            var camViewProj = CreateTopDownOrtho(-2f, 2f, -2f, 2f, topY: 4f, bottomY: -0.5f, reversedZ: true);
            var frameCb = SceneFrameCb.CreateDefault();
            frameCb.ViewProj = camViewProj;
            frameCb.CameraPos = new NVector4(0f, 4f, 0f, 1f);
            frameCb.MainLightDir = new NVector4(0f, 1f, 0f, 0f);
            frameCb.MainLightColor = new NVector4(2.4f, 2.2f, 2.0f, 1f);
            frameCb.MainLightShadowParams = new NVector4(1f, 1f, 0f, 0f); // full strength, 9-tap soft PCF
            frameCb.MainLightWorldToShadow = worldToShadow;
            frameCb.MainLightShadowmapSize = new NVector4(1f / shadowSize, 1f / shadowSize, shadowSize, shadowSize);
            frameCb.SHAr = new NVector4(0f, 0f, 0f, 0.14f);
            frameCb.SHAg = new NVector4(0f, 0f, 0f, 0.16f);
            frameCb.SHAb = new NVector4(0f, 0f, 0f, 0.20f);
            frameCb.SpecCubeHdr = new NVector4(0.5f, 0f, 0f, 0f);

            var objCb = FallbackObjectCb.CreateDefault();
            objCb.BaseColor = new NVector4(0.8f, 0.75f, 0.7f, 1f);
            objCb.PbrParams = new NVector4(0.05f, 0.4f, 1f, 1f);
            objCb.SurfaceFlags = (uint)FallbackSurfaceFlags.ReceiveShadows;

            var frameCbHandle = device.CreateBuffer<SceneFrameCb>([frameCb], PreviewBufferKind.Constant, mutable: true);
            var objCbHandle = device.CreateBuffer<FallbackObjectCb>([objCb], PreviewBufferKind.Constant, mutable: true);

            device.ClearBindings();
            device.ClearColor(hdrTarget, NVector4.Zero);
            device.ClearDepth(sceneDepth, 0f);
            device.SetRenderPass(new PreviewRenderPassDesc(hdrTarget, sceneDepth, pbrPipe, 0, 0, colorSize, colorSize));
            device.SetGeometry(groundVb, groundIb, ShaderPreviewRenderer.VertexStride, PreviewPrimitiveTopology.TriangleList);
            device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, SceneFrameCb.Slot, frameCbHandle);
            device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, FallbackObjectCb.Slot, objCbHandle);
            device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, SceneFrameCb.Slot, frameCbHandle);
            device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, FallbackObjectCb.Slot, objCbHandle);
            device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackBaseMapSlot, whiteTex);
            device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackNormalMapSlot, neutralNormalTex);
            device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackMaskMapSlot, whiteTex);
            device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackEmissionMapSlot, whiteTex);
            device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowMapSlot, shadowMap);
            device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackSpecCubeSlot, envCube);
            device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLightmapSlot, whiteTex);
            device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLightmapDirSlot, whiteTex);
            device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowMaskSlot, whiteTex);
            device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearSamplerSlot, linearWrapSampler);
            device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowCmpSamplerSlot, shadowCmpSampler);
            device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearClampSamplerSlot, linearClampSampler);
            device.DrawIndexed(groundIdxCount);

            // 6. GPU ACES Filmic Tonemap + Linear->sRGB Resolve Pass
            device.ClearBindings();
            device.ClearColor(presentTarget, NVector4.Zero);
            device.SetRenderPass(new PreviewRenderPassDesc(presentTarget, default, tonemapPipe, 0, 0, colorSize, colorSize));
            device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ResolveSourceTexSlot, hdrTarget);
            device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ResolveLinearSamplerSlot, linearClampSampler);
            device.DrawVertices(3);

            byte[] srgbPixels = device.ReadPixels(presentTarget, colorSize, colorSize, PreviewTextureFormat.Rgba8Unorm);
            int row = colorSize / 2;
            int litIdx = (row * colorSize + (colorSize / 4)) * 4;
            int shadowedIdx = (row * colorSize + (3 * colorSize / 4)) * 4;

            byte litR = srgbPixels[litIdx], litG = srgbPixels[litIdx + 1], litB = srgbPixels[litIdx + 2], litA = srgbPixels[litIdx + 3];
            byte shdR = srgbPixels[shadowedIdx], shdG = srgbPixels[shadowedIdx + 1], shdB = srgbPixels[shadowedIdx + 2], shdA = srgbPixels[shadowedIdx + 3];

            _output.WriteLine($"FallbackPbr+Shadow+ACES (revZ={useReversedZShadow}): lit=({litR},{litG},{litB},{litA}), shadowed=({shdR},{shdG},{shdB},{shdA})");

            // Alpha is 255 from ACES resolve
            Assert.Equal((byte)255, litA);
            Assert.Equal((byte)255, shdA);

            // Lit region is clearly bright & non-black
            Assert.True(litR > 160 && litG > 140 && litB > 125, $"Expected bright lit surface, got ({litR},{litG},{litB}).");

            // Shadowed region is strictly darker than lit region (direct light occluded) yet non-black (ambient SH preserved)
            Assert.True(shdR > 40 && shdR < litR - 50, $"Expected shadowed surface strictly darker than lit ({litR}), got ({shdR},{shdG},{shdB}).");
            Assert.True(shdG < litG - 50 && shdB < litB - 40);
        }
    }

    [Fact]
    public void LiveD3D11_ShadowCasterAlphaClip_AcesMath_BuiltinGammaMerge_ScreenSpaceShadow_AndCubemapPrefilter_AllWork()
    {
        if (!IsLiveD3D11Available())
        {
            return;
        }

        using var device = new D3D11PreviewDevice();
        using (device.EnterContextScope())
        {
            var linearClamp = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: 1));
            var pointClamp = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 0, WrapMode: 1));

            // --- 1. ShadowCasterAlphaClipPs clips alpha < Cutoff.x ---
            {
                const int sz = 32;
                var depthTarget = device.CreateTexture(new PreviewTextureDesc(
                    sz, sz, PreviewTextureFormat.Depth32Float,
                    PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource,
                    IncludeStencil: false));

                // 2x1 alpha texture: left texel alpha=255 (opaque), right texel alpha=0 (transparent)
                byte[] alphaTexData = [255, 255, 255, 255, 255, 255, 255, 0];
                var alphaTex = device.CreateTexture(
                    new PreviewTextureDesc(2, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource),
                    alphaTexData,
                    [new PreviewTextureSubresource(0, alphaTexData.Length, 8, alphaTexData.Length)]);

                var clipPipe = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.ShadowCasterOpaqueVs),
                    Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.ShadowCasterAlphaClipPs),
                    State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.GEqual, ZWrite = true, Blend = false },
                    VertexAttributes: SceneRendererBuiltinShaders.ShadowCasterVertexAttributes,
                    VertexStride: ShaderPreviewRenderer.VertexStride,
                    DepthOnly: true));

                var (vb, ib, idxCount) = CreateHorizontalQuad(device, -1f, 1f, -1f, 1f, y: 1.0f);
                var cb = ShadowCasterCb.CreateDefault();
                cb.LightViewProj = CreateTopDownOrtho(-1f, 1f, -1f, 1f, topY: 2f, bottomY: 0f, reversedZ: true);
                cb.Cutoff = new NVector4(0.5f, 1f, 0f, 0f);
                var cbHandle = device.CreateBuffer<ShadowCasterCb>([cb], PreviewBufferKind.Constant, mutable: true);

                device.ClearBindings();
                device.ClearDepth(depthTarget, 0f);
                device.SetRenderPass(new PreviewRenderPassDesc(default, depthTarget, clipPipe, 0, 0, sz, sz));
                device.SetGeometry(vb, ib, ShaderPreviewRenderer.VertexStride, PreviewPrimitiveTopology.TriangleList);
                device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, ShadowCasterCb.Slot, cbHandle);
                device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, ShadowCasterCb.Slot, cbHandle);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ShadowCasterBaseMapSlot, alphaTex);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ShadowCasterLinearSamplerSlot, pointClamp);
                device.DrawIndexed(idxCount);

                byte[] depthBytes = device.ReadPixels(depthTarget, sz, sz, PreviewTextureFormat.Depth32Float);
                var depths = MemoryMarshal.Cast<byte, float>(depthBytes);
                float opaqueDepth = depths[(sz / 2) * sz + (sz / 4)];
                float clippedDepth = depths[(sz / 2) * sz + (3 * sz / 4)];
                Assert.InRange(opaqueDepth, 0.45f, 0.55f);
                Assert.Equal(0f, clippedDepth, 4);
            }

            // --- 2. AcesTonemapResolvePs matches CPU ACES + sRGB reference within +/- 2/255 ---
            {
                Half[] hdrInput =
                [
                    (Half)0.0f, (Half)0.5f, (Half)2.0f, (Half)1.0f,
                    (Half)0.0f, (Half)0.5f, (Half)2.0f, (Half)1.0f,
                    (Half)0.0f, (Half)0.5f, (Half)2.0f, (Half)1.0f,
                    (Half)0.0f, (Half)0.5f, (Half)2.0f, (Half)1.0f
                ];
                ReadOnlySpan<byte> hdrBytes = MemoryMarshal.AsBytes(hdrInput.AsSpan());
                var hdrSrc = device.CreateTexture(
                    new PreviewTextureDesc(2, 2, PreviewTextureFormat.Rgba16Float, PreviewTextureUsage.ShaderResource),
                    hdrBytes,
                    [new PreviewTextureSubresource(0, hdrBytes.Length, 16, hdrBytes.Length)]);
                var srgbDst = device.CreateTexture(new PreviewTextureDesc(
                    2, 2, PreviewTextureFormat.Rgba8Unorm,
                    PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));

                var tonemapPipe = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                    Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.AcesTonemapResolvePs),
                    State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Always, ZWrite = false, Blend = false },
                    VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                    VertexStride: 0));

                device.ClearBindings();
                device.SetRenderPass(new PreviewRenderPassDesc(srgbDst, default, tonemapPipe, 0, 0, 2, 2));
                device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ResolveSourceTexSlot, hdrSrc);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ResolveLinearSamplerSlot, pointClamp);
                device.DrawVertices(3);

                byte[] px = device.ReadPixels(srgbDst, 2, 2, PreviewTextureFormat.Rgba8Unorm);
                int expectedR = (int)MathF.Round(D3D11ShaderPreviewRenderer.LinearToSrgbChannel(D3D11ShaderPreviewRenderer.AcesToneMap(0.0f)) * 255f);
                int expectedG = (int)MathF.Round(D3D11ShaderPreviewRenderer.LinearToSrgbChannel(D3D11ShaderPreviewRenderer.AcesToneMap(0.5f)) * 255f);
                int expectedB = (int)MathF.Round(D3D11ShaderPreviewRenderer.LinearToSrgbChannel(D3D11ShaderPreviewRenderer.AcesToneMap(2.0f)) * 255f);

                Assert.InRange(Math.Abs(px[0] - expectedR), 0, 2);
                Assert.InRange(Math.Abs(px[1] - expectedG), 0, 2);
                Assert.InRange(Math.Abs(px[2] - expectedB), 0, 2);
                Assert.Equal((byte)255, px[3]);
            }

            // --- 3. BuiltinGammaMergePs preserves untouched HDR pixels and linearizes Built-in sRGB pixels ---
            {
                // 2x1 Built-in gamma source: left=(0,0,0,0) untouched, right=(188,128,64,255)
                byte[] gammaSrcBytes = [0, 0, 0, 0, 188, 128, 64, 255];
                var gammaSrc = device.CreateTexture(
                    new PreviewTextureDesc(2, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource),
                    gammaSrcBytes,
                    [new PreviewTextureSubresource(0, gammaSrcBytes.Length, 8, gammaSrcBytes.Length)]);
                var hdrDst = device.CreateTexture(new PreviewTextureDesc(
                    2, 1, PreviewTextureFormat.Rgba16Float,
                    PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));

                var mergePipe = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                    Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.BuiltinGammaMergePs),
                    State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Always, ZWrite = false, Blend = false },
                    VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                    VertexStride: 0));

                device.ClearBindings();
                device.ClearColor(hdrDst, new NVector4(0.25f, 0.50f, 0.75f, 1.0f));
                device.SetRenderPass(new PreviewRenderPassDesc(hdrDst, default, mergePipe, 0, 0, 2, 1));
                device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ResolveSourceTexSlot, gammaSrc);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ResolveLinearSamplerSlot, pointClamp);
                device.DrawVertices(3);

                byte[] hdrOutBytes = device.ReadPixels(hdrDst, 2, 1, PreviewTextureFormat.Rgba16Float);
                var halves = MemoryMarshal.Cast<byte, Half>(hdrOutBytes);
                // Left pixel discarded -> original HDR preserved!
                Assert.InRange((float)halves[0], 0.24f, 0.26f);
                Assert.InRange((float)halves[1], 0.49f, 0.51f);
                Assert.InRange((float)halves[2], 0.74f, 0.76f);
                // Right pixel linearized from sRGB (188, 128, 64)
                Assert.InRange(MathF.Abs((float)halves[4] - D3D11ShaderPreviewRenderer.SrgbToLinearChannel(188f / 255f)), 0f, 0.01f);
                Assert.InRange(MathF.Abs((float)halves[5] - D3D11ShaderPreviewRenderer.SrgbToLinearChannel(128f / 255f)), 0f, 0.01f);
                Assert.InRange(MathF.Abs((float)halves[6] - D3D11ShaderPreviewRenderer.SrgbToLinearChannel(64f / 255f)), 0f, 0.01f);
            }

            // --- 3b. BuiltinGammaTransparentMergePs unpremultiplies & blends sRGB transparents without double-gamma ---
            {
                // 3x1 source: [0] untouched (0,0,0,0), [1] premultiplied sRGB 0.5 at alpha=0.5 -> (64,64,64,128), [2] additive (128,64,0,0)
                byte[] transSrcBytes = [0, 0, 0, 0, 64, 64, 64, 128, 128, 64, 0, 0];
                var transSrc = device.CreateTexture(
                    new PreviewTextureDesc(3, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource),
                    transSrcBytes,
                    [new PreviewTextureSubresource(0, transSrcBytes.Length, 12, transSrcBytes.Length)]);
                var hdrDst = device.CreateTexture(new PreviewTextureDesc(
                    3, 1, PreviewTextureFormat.Rgba16Float,
                    PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));

                var transMergePipe = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                    Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.BuiltinGammaTransparentMergePs),
                    State: new ShaderPreviewState
                    {
                        Cull = ShaderPreviewCull.Off,
                        ZTest = ShaderPreviewDepth.Always,
                        ZWrite = false,
                        Blend = true,
                        Source = ShaderPreviewBlend.One,
                        Destination = ShaderPreviewBlend.OneMinusSrcAlpha,
                        SourceAlpha = ShaderPreviewBlend.One,
                        DestinationAlpha = ShaderPreviewBlend.OneMinusSrcAlpha,
                        Operation = ShaderPreviewBlendOp.Add,
                        AlphaOperation = ShaderPreviewBlendOp.Add
                    },
                    VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                    VertexStride: 0));

                device.ClearBindings();
                device.ClearColor(hdrDst, new NVector4(0.40f, 0.20f, 0.10f, 1.0f));
                device.SetRenderPass(new PreviewRenderPassDesc(hdrDst, default, transMergePipe, 0, 0, 3, 1));
                device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ResolveSourceTexSlot, transSrc);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ResolveLinearSamplerSlot, pointClamp);
                device.DrawVertices(3);

                byte[] outBytes = device.ReadPixels(hdrDst, 3, 1, PreviewTextureFormat.Rgba16Float);
                var halves = MemoryMarshal.Cast<byte, Half>(outBytes);
                // Pixel 0 untouched HDR
                Assert.InRange((float)halves[0], 0.39f, 0.41f);
                // Pixel 1: alpha=128/255 (~0.502), unpremult=(64/128)=0.5 -> SrgbToLinear(0.5) ~= 0.214 blended over 0.40 -> ~0.307
                float a1 = 128f / 255f;
                float expected1 = D3D11ShaderPreviewRenderer.SrgbToLinearChannel((64f / 255f) / a1) * a1 + 0.40f * (1f - a1);
                Assert.InRange(MathF.Abs((float)halves[4] - expected1), 0f, 0.015f);
                // Pixel 2: additive (a=0) -> 0.40 + SrgbToLinear(128/255)
                float expected2 = 0.40f + D3D11ShaderPreviewRenderer.SrgbToLinearChannel(128f / 255f);
                Assert.InRange(MathF.Abs((float)halves[8] - expected2), 0f, 0.015f);
            }

            // --- 4. ScreenSpaceShadowCollectPs returns 1.0 for sky (depth=0) and collects shadows for geometry ---
            {
                bool supportsGEqual = TryCreateComparisonSampler(device, ShaderPreviewDepth.GEqual, out var cmpSampler);
                if (!supportsGEqual)
                {
                    cmpSampler = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: 1, Comparison: true));
                }

                // 2x1 reversed-Z depth texture: left pixel = 0.0 (sky), right pixel = 0.5 (surface)
                float[] depthValues = [0.0f, 0.5f];
                ReadOnlySpan<byte> depthData = MemoryMarshal.AsBytes(depthValues.AsSpan());
                var depthTex = device.CreateTexture(
                    new PreviewTextureDesc(2, 1, PreviewTextureFormat.R32Float, PreviewTextureUsage.ShaderResource),
                    depthData,
                    [new PreviewTextureSubresource(0, depthData.Length, 8, depthData.Length)]);

                // Shadow map cleared so surface at z=0.5 fails comparison (occluded -> shadow=0)
                var shadowMap = device.CreateTexture(new PreviewTextureDesc(
                    8, 8, PreviewTextureFormat.Depth32Float,
                    PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource,
                    IncludeStencil: false));
                var ssShadowDst = device.CreateTexture(new PreviewTextureDesc(
                    2, 1, PreviewTextureFormat.R8Unorm,
                    PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));

                var ssPipe = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                    Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.ScreenSpaceShadowCollectPs),
                    State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Always, ZWrite = false, Blend = false },
                    VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                    VertexStride: 0));

                var ssCb = ScreenSpaceShadowCb.CreateDefault();
                ssCb.InvViewProj = NMatrix.Identity;
                // Map NDC (x,y,0.5) to shadow UV (0.5, 0.5, 0.5)
                ssCb.MainLightWorldToShadow = new NMatrix(
                    0.5f, 0f, 0f, 0f,
                    0f, -0.5f, 0f, 0f,
                    0f, 0f, 1f, 0f,
                    0.5f, 0.5f, 0f, 1f);
                ssCb.MainLightShadowParams = new NVector4(1f, 1f, 0f, 0f);
                ssCb.MainLightShadowmapSize = new NVector4(1f / 8f, 1f / 8f, 8f, 8f);
                var ssCbHandle = device.CreateBuffer<ScreenSpaceShadowCb>([ssCb], PreviewBufferKind.Constant, mutable: true);

                device.ClearBindings();
                // For GEqual: occluder at 0.9 > 0.5 fails; for LEqual: occluder at 0.1 < 0.5 fails.
                device.ClearDepth(shadowMap, supportsGEqual ? 0.9f : 0.1f);
                device.SetRenderPass(new PreviewRenderPassDesc(ssShadowDst, default, ssPipe, 0, 0, 2, 1));
                device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, ScreenSpaceShadowCb.Slot, ssCbHandle);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ScreenSpaceDepthTexSlot, depthTex);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ScreenSpaceShadowMapSlot, shadowMap);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ScreenSpacePointSamplerSlot, pointClamp);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ScreenSpaceShadowCmpSamplerSlot, cmpSampler);
                device.DrawVertices(3);

                byte[] ssOut = device.ReadPixels(ssShadowDst, 2, 1, PreviewTextureFormat.R8Unorm);
                Assert.Equal((byte)255, ssOut[0]); // sky pixel -> 1.0 unshadowed
                Assert.Equal((byte)0, ssOut[1]);   // occluded geometry pixel -> 0.0 shadowed
            }

            // --- 5. CubemapPrefilterPs mip-0 crisp pass-through and rough GGX convolution ---
            {
                var srcCube = CreateColoredFaceCubemap(device);
                var faceTarget = device.CreateTexture(new PreviewTextureDesc(
                    8, 8, PreviewTextureFormat.Rgba16Float,
                    PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));

                var prefilterPipe = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.CubemapPrefilterVs),
                    Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.CubemapPrefilterPs),
                    State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Always, ZWrite = false, Blend = false },
                    VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                    VertexStride: 0));

                // Mip 0 pass-through on Face 0 (+X = pure red (1,0,0))
                var cbMip0 = CubemapPrefilterCb.CreateDefault(faceIndex: 0u, roughness: 0f, sourceSize: 8f, sampleCount: 32u);
                var cbHandle = device.CreateBuffer<CubemapPrefilterCb>([cbMip0], PreviewBufferKind.Constant, mutable: true);

                device.ClearBindings();
                device.SetRenderPass(new PreviewRenderPassDesc(faceTarget, default, prefilterPipe, 0, 0, 8, 8));
                device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, CubemapPrefilterCb.Slot, cbHandle);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.CubemapPrefilterSourceSlot, srcCube);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.CubemapPrefilterSamplerSlot, linearClamp);
                device.DrawVertices(3);

                byte[] mip0Bytes = device.ReadPixels(faceTarget, 8, 8, PreviewTextureFormat.Rgba16Float);
                var mip0Halves = MemoryMarshal.Cast<byte, Half>(mip0Bytes);
                int centerIdx = (4 * 8 + 4) * 4;
                Assert.InRange((float)mip0Halves[centerIdx], 0.95f, 1.05f);
                Assert.InRange((float)mip0Halves[centerIdx + 1], 0.0f, 0.05f);
                Assert.InRange((float)mip0Halves[centerIdx + 2], 0.0f, 0.05f);

                // Rough GGX convolution (roughness = 0.75) blends neighboring faces into +X
                var cbRough = CubemapPrefilterCb.CreateDefault(faceIndex: 0u, roughness: 0.75f, sourceSize: 8f, sampleCount: 32u);
                device.UpdateBuffer<CubemapPrefilterCb>(cbHandle, [cbRough]);
                device.DrawVertices(3);

                byte[] roughBytes = device.ReadPixels(faceTarget, 8, 8, PreviewTextureFormat.Rgba16Float);
                var roughHalves = MemoryMarshal.Cast<byte, Half>(roughBytes);
                float rRough = (float)roughHalves[centerIdx];
                float gRough = (float)roughHalves[centerIdx + 1];
                float bRough = (float)roughHalves[centerIdx + 2];
                _output.WriteLine($"CubemapPrefilter Face +X rough=0.75: ({rRough:F3}, {gRough:F3}, {bRough:F3})");
                Assert.True(rRough > 0.25f && rRough < 0.99f, $"Expected convolved red < 0.99, got {rRough}.");
                Assert.True(gRough > 0.02f || bRough > 0.02f, $"Expected neighboring face bleed into G/B, got ({rRough},{gRough},{bRough}).");
            }
        }
    }

    [Fact]
    public void LiveD3D11_FallbackPbr_FeatureFlags_AdditionalLights_Fog_Lightmap_NormalMap_Toon_Unlit_AndAlphaClip_Work()
    {
        if (!IsLiveD3D11Available())
        {
            return;
        }

        const int sz = 16;
        using var device = new D3D11PreviewDevice();
        using (device.EnterContextScope())
        {
            var linearWrap = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: 0));
            var linearClamp = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: 1));
            var shadowCmp = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: 1, Comparison: true));
            var whiteTex = CreateSolidTexture2D(device, 255, 255, 255, 255);
            var greenLightmap = CreateSolidTexture2D(device, 0, 200, 0, 255);
            var tiltedNormalTex = CreateSolidTexture2D(device, 200, 128, 200, 255);
            var blackCube = CreateSolidCubemap(device, NVector4.Zero);
            var shadowMap = device.CreateTexture(new PreviewTextureDesc(
                8, 8, PreviewTextureFormat.Depth32Float,
                PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource,
                IncludeStencil: false));
            var hdrTarget = device.CreateTexture(new PreviewTextureDesc(
                sz, sz, PreviewTextureFormat.Rgba16Float,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
            var depthTarget = device.CreateTexture(new PreviewTextureDesc(
                sz, sz, PreviewTextureFormat.Depth32Float,
                PreviewTextureUsage.DepthStencil,
                IncludeStencil: false));

            var pbrPipe = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FallbackPbrVs),
                Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FallbackPbrPs),
                State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.GEqual, ZWrite = true, Blend = false },
                VertexAttributes: SceneRendererBuiltinShaders.FallbackPbrVertexAttributes,
                VertexStride: ShaderPreviewRenderer.VertexStride));

            // Quad with degenerate zero tangent to also exercise the ddx/ddy cotangent fallback when HasNormalMap is enabled
            var (vb, ib, idxCount) = CreateHorizontalQuad(device, -1f, 1f, -1f, 1f, y: 0f, zeroTangent: true);
            var camVp = CreateTopDownOrtho(-1f, 1f, -1f, 1f, topY: 4f, bottomY: -1f, reversedZ: true);

            var frameCbHandle = device.CreateBuffer<SceneFrameCb>([SceneFrameCb.CreateDefault()], PreviewBufferKind.Constant, mutable: true);
            var objCbHandle = device.CreateBuffer<FallbackObjectCb>([FallbackObjectCb.CreateDefault()], PreviewBufferKind.Constant, mutable: true);

            (float R, float G, float B, float A) RenderCenter(in SceneFrameCb frame, in FallbackObjectCb obj, GpuTextureHandle baseTex)
            {
                device.UpdateBuffer<SceneFrameCb>(frameCbHandle, [frame]);
                device.UpdateBuffer<FallbackObjectCb>(objCbHandle, [obj]);
                device.ClearBindings();
                device.ClearColor(hdrTarget, new NVector4(0.11f, 0.22f, 0.33f, 1f));
                device.ClearDepth(depthTarget, 0f);
                device.SetRenderPass(new PreviewRenderPassDesc(hdrTarget, depthTarget, pbrPipe, 0, 0, sz, sz));
                device.SetGeometry(vb, ib, ShaderPreviewRenderer.VertexStride, PreviewPrimitiveTopology.TriangleList);
                device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, SceneFrameCb.Slot, frameCbHandle);
                device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, FallbackObjectCb.Slot, objCbHandle);
                device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, SceneFrameCb.Slot, frameCbHandle);
                device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, FallbackObjectCb.Slot, objCbHandle);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackBaseMapSlot, baseTex);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackNormalMapSlot, tiltedNormalTex);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackMaskMapSlot, whiteTex);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackEmissionMapSlot, whiteTex);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowMapSlot, shadowMap);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackSpecCubeSlot, blackCube);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLightmapSlot, greenLightmap);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLightmapDirSlot, whiteTex);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowMaskSlot, whiteTex);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearSamplerSlot, linearWrap);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowCmpSamplerSlot, shadowCmp);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearClampSamplerSlot, linearClamp);
                device.DrawIndexed(idxCount);

                byte[] bytes = device.ReadPixels(hdrTarget, sz, sz, PreviewTextureFormat.Rgba16Float);
                var halves = MemoryMarshal.Cast<byte, Half>(bytes);
                int idx = ((sz / 2) * sz + (sz / 2)) * 4;
                return ((float)halves[idx], (float)halves[idx + 1], (float)halves[idx + 2], (float)halves[idx + 3]);
            }

            // 1. Additional point light illuminates dark-ambient scene
            var frame = SceneFrameCb.CreateDefault();
            frame.ViewProj = camVp;
            frame.CameraPos = new NVector4(0f, 4f, 0f, 1f);
            frame.MainLightColor = NVector4.Zero;
            frame.SpecCubeHdr = NVector4.Zero;
            var obj = FallbackObjectCb.CreateDefault();
            obj.BaseColor = NVector4.One;
            var darkPx = RenderCenter(in frame, in obj, whiteTex);
            Assert.True(darkPx.R < 0.01f && darkPx.G < 0.01f && darkPx.B < 0.01f);

            frame.AdditionalLightCount = 1;
            frame.AdditionalLightPos[0] = new NVector4(0f, 1.5f, 0f, 1f); // point light above center
            frame.AdditionalLightColor[0] = new NVector4(4f, 2f, 0.5f, 1f);
            frame.AdditionalLightAtten[0] = new NVector4(1f / 25f, 1f, 0f, 1f);
            var pointLitPx = RenderCenter(in frame, in obj, whiteTex);
            Assert.True(pointLitPx.R > 0.3f && pointLitPx.R > pointLitPx.G && pointLitPx.G > pointLitPx.B,
                $"Expected warm point-lit HDR, got ({pointLitPx.R:F3},{pointLitPx.G:F3},{pointLitPx.B:F3}).");

            // 2. Normal map with degenerate tangent exercises ddx/ddy cotangent perturbation cleanly (finite non-black)
            obj.SurfaceFlags = (uint)FallbackSurfaceFlags.HasNormalMap;
            var normalMappedPx = RenderCenter(in frame, in obj, whiteTex);
            Assert.True(float.IsFinite(normalMappedPx.R) && normalMappedPx.R > 0.1f);

            // 3. Baked lightmap overrides SH ambient with green GI
            frame.AdditionalLightCount = 0;
            obj.SurfaceFlags = (uint)FallbackSurfaceFlags.HasLightmap;
            var lmPx = RenderCenter(in frame, in obj, whiteTex);
            Assert.True(lmPx.G > 0.5f && lmPx.R < 0.05f && lmPx.B < 0.05f,
                $"Expected green lightmap GI, got ({lmPx.R:F3},{lmPx.G:F3},{lmPx.B:F3}).");

            // 4. Linear Fog blends surface toward blue FogColor at distance=4 (start=0, end=4 -> fogFactor=0)
            frame.FogParams = new NVector4(0f, 0f, -1f / 4f, 4f / 4f);
            frame.FogColor = new NVector4(0.1f, 0.2f, 0.9f, 1f);
            obj.SurfaceFlags = (uint)(FallbackSurfaceFlags.HasLightmap | FallbackSurfaceFlags.FogLinear);
            var fogPx = RenderCenter(in frame, in obj, whiteTex);
            Assert.True(fogPx.B > 0.8f && fogPx.G < 0.3f,
                $"Expected linear fog color (0.1,0.2,0.9), got ({fogPx.R:F3},{fogPx.G:F3},{fogPx.B:F3}).");

            // 5. Unlit + Emission outputs exact linear albedo + emission
            obj.BaseColor = new NVector4(0.3f, 0.1f, 0.0f, 1f);
            obj.EmissionColor = new NVector4(0.0f, 0.4f, 0.8f, 2f); // strength=2 -> (0, 0.8, 1.6)
            obj.SurfaceFlags = (uint)FallbackSurfaceFlags.Unlit;
            var unlitPx = RenderCenter(in frame, in obj, whiteTex);
            Assert.InRange(unlitPx.R, 0.28f, 0.32f);
            Assert.InRange(unlitPx.G, 0.88f, 0.92f);
            Assert.InRange(unlitPx.B, 1.55f, 1.65f);

            // 6. Toon path renders cel-shaded lit HDR
            frame.MainLightDir = new NVector4(0f, 1f, 0f, 0f);
            frame.MainLightColor = new NVector4(1.5f, 1.5f, 1.5f, 1f);
            obj.BaseColor = new NVector4(0.6f, 0.4f, 0.2f, 1f);
            obj.EmissionColor = NVector4.Zero;
            obj.SurfaceFlags = (uint)FallbackSurfaceFlags.Toon;
            var toonPx = RenderCenter(in frame, in obj, whiteTex);
            Assert.True(toonPx.R > 0.7f && toonPx.G > 0.45f && toonPx.B > 0.2f);

            // 7. AlphaClip discards pixels below AlphaCutoff, leaving clear color (0.11, 0.22, 0.33) untouched
            var lowAlphaTex = CreateSolidTexture2D(device, 255, 255, 255, 50);
            obj.BaseColor = NVector4.One;
            obj.AlphaCutoff = 0.5f;
            obj.SurfaceFlags = (uint)(FallbackSurfaceFlags.Unlit | FallbackSurfaceFlags.AlphaClip);
            var clippedPx = RenderCenter(in frame, in obj, lowAlphaTex);
            Assert.InRange(clippedPx.R, 0.10f, 0.12f);
            Assert.InRange(clippedPx.G, 0.21f, 0.23f);
            Assert.InRange(clippedPx.B, 0.32f, 0.34f);
        }
    }

    [Fact]
    public void LiveD3D11_FallbackPbr_VertexColorFlag_ClampSampler_AndReflectionProbeAtlas_Work()
    {
        if (!IsLiveD3D11Available())
        {
            return;
        }

        const int sz = 16;
        using var device = new D3D11PreviewDevice();
        using (device.EnterContextScope())
        {
            var pointWrap = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 0, WrapMode: 0));
            var pointClamp = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 0, WrapMode: 1));
            var linearClamp = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: 1));
            var shadowCmp = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: 1, Comparison: true));
            var whiteTex = CreateSolidTexture2D(device, 255, 255, 255, 255);
            var neutralNormal = CreateSolidTexture2D(device, 128, 128, 255, 255);
            var blackCube = CreateSolidCubemap(device, NVector4.Zero);
            var shadowMap = device.CreateTexture(new PreviewTextureDesc(
                8, 8, PreviewTextureFormat.Depth32Float,
                PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource,
                IncludeStencil: false));
            var hdrTarget = device.CreateTexture(new PreviewTextureDesc(
                sz, sz, PreviewTextureFormat.Rgba16Float,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
            var depthTarget = device.CreateTexture(new PreviewTextureDesc(
                sz, sz, PreviewTextureFormat.Depth32Float,
                PreviewTextureUsage.DepthStencil,
                IncludeStencil: false));

            // 2x1 Red/Blue split texture: u in [0, 0.5) = Red, u in [0.5, 1.0] = Blue
            byte[] splitBytes = [255, 0, 0, 255, 0, 0, 255, 255];
            var splitTex = device.CreateTexture(
                new PreviewTextureDesc(2, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource),
                splitBytes,
                [new PreviewTextureSubresource(0, splitBytes.Length, 8, splitBytes.Length)]);

            var pbrPipe = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FallbackPbrVs),
                Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FallbackPbrPs),
                State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.GEqual, ZWrite = true, Blend = false },
                VertexAttributes: SceneRendererBuiltinShaders.FallbackPbrVertexAttributes,
                VertexStride: ShaderPreviewRenderer.VertexStride));

            // Quad with bright green splatmap vertex color (0, 1, 0, 0.25)
            var (vb, ib, idxCount) = CreateHorizontalQuad(device, -1f, 1f, -1f, 1f, y: 0f,
                vertexColor: new NVector4(0f, 1f, 0f, 0.25f));
            var camVp = CreateTopDownOrtho(-1f, 1f, -1f, 1f, topY: 4f, bottomY: -1f, reversedZ: true);

            var frame = SceneFrameCb.CreateDefault();
            frame.ViewProj = camVp;
            frame.CameraPos = new NVector4(0f, 4f, 0f, 1f);
            frame.MainLightColor = NVector4.Zero;
            frame.SpecCubeHdr = NVector4.Zero;
            var frameCbHandle = device.CreateBuffer<SceneFrameCb>([frame], PreviewBufferKind.Constant, mutable: true);
            var objCbHandle = device.CreateBuffer<FallbackObjectCb>([FallbackObjectCb.CreateDefault()], PreviewBufferKind.Constant, mutable: true);

            (float R, float G, float B, float A) RenderCenter(in FallbackObjectCb obj, GpuTextureHandle baseTex, GpuTextureHandle lightmapTex)
            {
                device.UpdateBuffer<FallbackObjectCb>(objCbHandle, [obj]);
                device.ClearBindings();
                device.ClearColor(hdrTarget, NVector4.Zero);
                device.ClearDepth(depthTarget, 0f);
                device.SetRenderPass(new PreviewRenderPassDesc(hdrTarget, depthTarget, pbrPipe, 0, 0, sz, sz));
                device.SetGeometry(vb, ib, ShaderPreviewRenderer.VertexStride, PreviewPrimitiveTopology.TriangleList);
                device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, SceneFrameCb.Slot, frameCbHandle);
                device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, FallbackObjectCb.Slot, objCbHandle);
                device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, SceneFrameCb.Slot, frameCbHandle);
                device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, FallbackObjectCb.Slot, objCbHandle);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackBaseMapSlot, baseTex);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackNormalMapSlot, neutralNormal);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackMaskMapSlot, whiteTex);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackEmissionMapSlot, whiteTex);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowMapSlot, shadowMap);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackSpecCubeSlot, blackCube);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLightmapSlot, lightmapTex);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLightmapDirSlot, whiteTex);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowMaskSlot, whiteTex);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearSamplerSlot, pointWrap);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowCmpSamplerSlot, shadowCmp);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearClampSamplerSlot, pointClamp);
                device.DrawIndexed(idxCount);

                byte[] bytes = device.ReadPixels(hdrTarget, sz, sz, PreviewTextureFormat.Rgba16Float);
                var halves = MemoryMarshal.Cast<byte, Half>(bytes);
                int idx = ((sz / 2) * sz + (sz / 2)) * 4;
                return ((float)halves[idx], (float)halves[idx + 1], (float)halves[idx + 2], (float)halves[idx + 3]);
            }

            // 1. Default (UseVertexColor OFF): ignores green (0,1,0,0.25) splatmap vertex color -> outputs BaseColor (1,1,1,1)
            var objOff = FallbackObjectCb.CreateDefault();
            objOff.BaseColor = NVector4.One;
            objOff.SurfaceFlags = (uint)FallbackSurfaceFlags.Unlit;
            var offPx = RenderCenter(in objOff, whiteTex, whiteTex);
            Assert.InRange(offPx.R, 0.95f, 1.05f);
            Assert.InRange(offPx.G, 0.95f, 1.05f);
            Assert.InRange(offPx.B, 0.95f, 1.05f);
            Assert.InRange(offPx.A, 0.95f, 1.05f);

            // 2. UseVertexColor ON: applies vertex color (0,1,0,0.25)
            var objOn = objOff;
            objOn.SurfaceFlags = (uint)(FallbackSurfaceFlags.Unlit | FallbackSurfaceFlags.UseVertexColor);
            var onPx = RenderCenter(in objOn, whiteTex, whiteTex);
            Assert.InRange(onPx.R, 0.0f, 0.05f);
            Assert.InRange(onPx.G, 0.95f, 1.05f);
            Assert.InRange(onPx.B, 0.0f, 0.05f);
            Assert.InRange(onPx.A, 0.20f, 0.30f);

            // 3. LightmapTex uses LinearClampSampler (s2) while BaseMap keeps LinearSampler (s0, wrap):
            //    Center pixel has uv0.x = uv1.x = 0.5; offset +0.75 -> u = 1.25.
            //    Wrap (s0) wraps 1.25 -> 0.25 (Red); Clamp (s2) clamps 1.25 -> 1.0 (Blue).
            var objWrapBase = FallbackObjectCb.CreateDefault();
            objWrapBase.BaseColor = NVector4.One;
            objWrapBase.UvScaleOffset = new NVector4(1f, 1f, 0.75f, 0f);
            objWrapBase.SurfaceFlags = (uint)FallbackSurfaceFlags.Unlit;
            var baseWrapPx = RenderCenter(in objWrapBase, splitTex, whiteTex);
            Assert.True(baseWrapPx.R > 0.9f && baseWrapPx.B < 0.05f,
                $"Expected BaseMap wrap (s0) to sample Red at u=1.25, got ({baseWrapPx.R:F2},{baseWrapPx.G:F2},{baseWrapPx.B:F2}).");

            var objClampLm = FallbackObjectCb.CreateDefault();
            objClampLm.BaseColor = NVector4.One;
            objClampLm.LightmapST = new NVector4(1f, 1f, 0.75f, 0f);
            objClampLm.SurfaceFlags = (uint)FallbackSurfaceFlags.HasLightmap;
            var lmClampPx = RenderCenter(in objClampLm, whiteTex, splitTex);
            Assert.True(lmClampPx.B > 0.9f && lmClampPx.R < 0.05f,
                $"Expected LightmapTex clamp (s2) to clamp u=1.25 to Blue, got ({lmClampPx.R:F2},{lmClampPx.G:F2},{lmClampPx.B:F2}).");

            // 4. ReflectionProbeAtlasPs octahedral bake renders +Z center (Blue) and -Z corner (Yellow)
            var coloredCube = CreateColoredFaceCubemap(device);
            var atlasTarget = device.CreateTexture(new PreviewTextureDesc(
                16, 16, PreviewTextureFormat.Rgba16Float,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
            var atlasPipe = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.ReflectionProbeAtlasPs),
                State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Always, ZWrite = false, Blend = false },
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));
            NVector4[] probeCbData = [new NVector4(1f, 1f, 0f, 0f), new NVector4(0f, 16f, 0f, 0f)];
            var probeCbHandle = device.CreateBuffer<NVector4>(probeCbData, PreviewBufferKind.Constant, mutable: false);

            device.ClearBindings();
            device.ClearColor(atlasTarget, NVector4.Zero);
            device.SetRenderPass(new PreviewRenderPassDesc(atlasTarget, default, atlasPipe, 0, 0, 16, 16));
            device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, probeCbHandle);
            device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ReflectionProbeAtlasSourceSlot, coloredCube);
            device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ReflectionProbeAtlasSamplerSlot, linearClamp);
            device.DrawVertices(3);

            byte[] atlasBytes = device.ReadPixels(atlasTarget, 16, 16, PreviewTextureFormat.Rgba16Float);
            var atlasHalves = MemoryMarshal.Cast<byte, Half>(atlasBytes);
            int centerIdx = (8 * 16 + 8) * 4;
            int cornerIdx = 0; // (0, 0) maps to octahedron corner (-Z = Yellow)
            Assert.True((float)atlasHalves[centerIdx + 2] > 0.8f && (float)atlasHalves[centerIdx + 0] < 0.2f,
                $"Expected +Z Blue at octahedral center, got ({(float)atlasHalves[centerIdx]:F2},{(float)atlasHalves[centerIdx + 1]:F2},{(float)atlasHalves[centerIdx + 2]:F2}).");
            Assert.True((float)atlasHalves[cornerIdx + 0] > 0.8f && (float)atlasHalves[cornerIdx + 1] > 0.8f && (float)atlasHalves[cornerIdx + 2] < 0.2f,
                $"Expected -Z Yellow at octahedral corner, got ({(float)atlasHalves[cornerIdx]:F2},{(float)atlasHalves[cornerIdx + 1]:F2},{(float)atlasHalves[cornerIdx + 2]:F2}).");
        }
    }

    [Fact]
    public void VertexStrideAndExtractVertexAttributes_Support240BLayout_SecondarySemantics_NonContiguousMasks_AndSpirvParity()
    {
        Assert.Equal(240, ShaderPreviewRenderer.VertexStride);
        Assert.Equal(ShaderPreviewRenderer.VertexStride, Marshal.SizeOf<ShaderPreviewRenderer.Vertex>());

        // Synthetic DXBC ISGN testing BINORMAL, secondary semantics, uint vs float BLENDINDICES, and non-contiguous masks.
        byte[] dxbcFloatIndices = BuildSyntheticDxbcIsgn(
        [
            ("POSITION", 0u, 3u, 0x07),      // xyz -> 3
            ("BINORMAL", 0u, 3u, 0x07),      // zero fallback (176)
            ("COLOR", 1u, 3u, 0x0F),         // secondary color -> zero fallback (176)
            ("NORMAL", 1u, 3u, 0x05),        // non-contiguous x|z -> 3 components, zero fallback (176)
            ("TANGENT", 1u, 3u, 0x02),       // non-contiguous y -> 2 components, zero fallback (176)
            ("BLENDWEIGHT", 0u, 3u, 0x0F),   // primary weights -> 192
            ("BLENDWEIGHT", 1u, 3u, 0x0F),   // secondary weights -> zero fallback (176)
            ("BLENDINDICES", 0u, 3u, 0x08),  // float indices, non-contiguous w -> 4 components, offset 224
            ("BLENDINDICES", 1u, 1u, 0x0F)   // secondary uint indices -> zero fallback (176), UInt32
        ]);

        var attrs = ShaderPreviewRenderer.ExtractVertexAttributes(dxbcFloatIndices, usesSecondaryUv: true, uiElements: false);
        Assert.Equal(9, attrs.Length);
        Assert.Equal(new PreviewVertexAttribute("POSITION", 0, 0, 3, PreviewVertexAttributeFormat.Float), attrs[0]);
        Assert.Equal(new PreviewVertexAttribute("BINORMAL", 0, 176, 3, PreviewVertexAttributeFormat.Float), attrs[1]);
        Assert.Equal(new PreviewVertexAttribute("COLOR", 1, 176, 4, PreviewVertexAttributeFormat.Float), attrs[2]);
        Assert.Equal(new PreviewVertexAttribute("NORMAL", 1, 176, 3, PreviewVertexAttributeFormat.Float), attrs[3]);
        Assert.Equal(new PreviewVertexAttribute("TANGENT", 1, 176, 2, PreviewVertexAttributeFormat.Float), attrs[4]);
        Assert.Equal(new PreviewVertexAttribute("BLENDWEIGHT", 0, 192, 4, PreviewVertexAttributeFormat.Float), attrs[5]);
        Assert.Equal(new PreviewVertexAttribute("BLENDWEIGHT", 1, 176, 4, PreviewVertexAttributeFormat.Float), attrs[6]);
        Assert.Equal(new PreviewVertexAttribute("BLENDINDICES", 0, 224, 4, PreviewVertexAttributeFormat.Float), attrs[7]);
        Assert.Equal(new PreviewVertexAttribute("BLENDINDICES", 1, 176, 4, PreviewVertexAttributeFormat.UInt32), attrs[8]);

        // UInt BLENDINDICES0 stays at offset 208 with UInt32 format
        byte[] dxbcUintIndices = BuildSyntheticDxbcIsgn([("BLENDINDICES", 0u, 1u, 0x0F)]);
        var uintAttrs = ShaderPreviewRenderer.ExtractVertexAttributes(dxbcUintIndices, usesSecondaryUv: false, uiElements: false);
        Assert.Single(uintAttrs);
        Assert.Equal(new PreviewVertexAttribute("BLENDINDICES", 0, 208, 4, PreviewVertexAttributeFormat.UInt32), uintAttrs[0]);

        // The mesh layout is tested with declared, accessed SPIR-V inputs and an explicit Unity channel map.
        byte[] spirvMagic = [0x03, 0x02, 0x23, 0x07, 0, 0, 0, 0];
        Assert.Throws<InvalidDataException>(() => ShaderPreviewRenderer.ExtractVertexAttributes(spirvMagic, true, false));
        var stage = Shaders.SpirV.PreviewSpirvTests.VertexInputs(4, 5, 6, 7, 8, 9, 10, 11, 12, 13);
        var spirvAttrs = ShaderPreviewRenderer.ExtractVertexAttributes(stage, usesSecondaryUv: true, uiElements: false);
        Assert.Equal(10, spirvAttrs.Length);
        Assert.Contains(spirvAttrs, a => a.SemanticName == "TEXCOORD" && a.SemanticIndex == 1 && a.ByteOffset == 80);
        Assert.Contains(spirvAttrs, a => a.SemanticName == "TEXCOORD" && a.SemanticIndex == 7 && a.ByteOffset == 176);
        Assert.Contains(spirvAttrs, a => a.SemanticName == "BLENDWEIGHT" && a.SemanticIndex == 0 && a.ByteOffset == 192);
        Assert.Contains(spirvAttrs, a => a.SemanticName == "BLENDINDICES" && a.SemanticIndex == 0 && a.ByteOffset == 208);
        Assert.Contains(attrs, a => a.SemanticName == "BINORMAL" && a.SemanticIndex == 0 && a.ByteOffset == 176);
        Assert.Contains(attrs, a => a.SemanticName == "COLOR" && a.SemanticIndex == 1 && a.ByteOffset == 176);
        Assert.DoesNotContain(spirvAttrs, a => a.SemanticName is "BINORMAL" or "COLOR");
    }

    private static byte[] BuildSyntheticDxbcIsgn((string Name, uint Index, uint CompType, byte Mask)[] inputs)
    {
        using var isgnMs = new MemoryStream();
        using (var bw = new BinaryWriter(isgnMs, System.Text.Encoding.ASCII, leaveOpen: true))
        {
            bw.Write((uint)inputs.Length);
            bw.Write(8u); // header size
            int stringBase = 8 + inputs.Length * 24;
            var nameOffsets = new uint[inputs.Length];
            int cursor = stringBase;
            for (int i = 0; i < inputs.Length; i++)
            {
                nameOffsets[i] = (uint)cursor;
                cursor += inputs[i].Name.Length + 1;
            }
            for (int i = 0; i < inputs.Length; i++)
            {
                bw.Write(nameOffsets[i]);
                bw.Write(inputs[i].Index);
                bw.Write(0u); // systemValue
                bw.Write(inputs[i].CompType);
                bw.Write((uint)i); // register
                bw.Write(inputs[i].Mask);
                bw.Write(inputs[i].Mask);
                bw.Write((ushort)0);
            }
            for (int i = 0; i < inputs.Length; i++)
            {
                bw.Write(System.Text.Encoding.ASCII.GetBytes(inputs[i].Name));
                bw.Write((byte)0);
            }
            while ((isgnMs.Length & 3) != 0) bw.Write((byte)0);
        }
        byte[] isgnPayload = isgnMs.ToArray();
        int totalSize = 32 + 4 + 8 + isgnPayload.Length;
        byte[] dxbc = new byte[totalSize];
        dxbc[0] = (byte)'D'; dxbc[1] = (byte)'X'; dxbc[2] = (byte)'B'; dxbc[3] = (byte)'C';
        BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(20, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(24, 4), (uint)totalSize);
        BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(28, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(32, 4), 36u);
        dxbc[36] = (byte)'I'; dxbc[37] = (byte)'S'; dxbc[38] = (byte)'G'; dxbc[39] = (byte)'N';
        BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(40, 4), (uint)isgnPayload.Length);
        isgnPayload.CopyTo(dxbc.AsSpan(44));
        return dxbc;
    }

    private static bool TryCreateComparisonSampler(D3D11PreviewDevice device, ShaderPreviewDepth comparisonFunc, out GpuSamplerHandle handle)
    {
        handle = default;
        var ctor = typeof(PreviewSamplerDesc).GetConstructors()
            .FirstOrDefault(c => c.GetParameters().Any(p => string.Equals(p.Name, "ComparisonFunc", StringComparison.Ordinal)));
        if (ctor == null)
        {
            return false;
        }

        var parameters = ctor.GetParameters();
        var args = new object?[parameters.Length];
        for (int i = 0; i < parameters.Length; i++)
        {
            args[i] = parameters[i].Name switch
            {
                "FilterMode" => 1,
                "WrapMode" => 1,
                "Anisotropy" => 1,
                "MipBias" => 0f,
                "Comparison" => true,
                "ComparisonFunc" => comparisonFunc,
                _ => parameters[i].HasDefaultValue ? parameters[i].DefaultValue : Activator.CreateInstance(parameters[i].ParameterType)
            };
        }
        var desc = (PreviewSamplerDesc)ctor.Invoke(args);
        handle = device.CreateSampler(desc);
        return true;
    }

    private static NMatrix CreateTopDownOrtho(float minX, float maxX, float minZ, float maxZ, float topY, float bottomY, bool reversedZ)
    {
        // Row-vector transform:
        // x_ndc = 2*(x - minX)/(maxX - minX) - 1
        // y_ndc = 2*(z - minZ)/(maxZ - minZ) - 1
        // z_ndc = (y - bottomY)/(topY - bottomY) if reversedZ (topY -> 1.0, bottomY -> 0.0)
        //       = (topY - y)/(topY - bottomY)   if !reversedZ (topY -> 0.0, bottomY -> 1.0)
        float sx = 2f / (maxX - minX);
        float tx = -(maxX + minX) / (maxX - minX);
        float sz = 2f / (maxZ - minZ);
        float tz = -(maxZ + minZ) / (maxZ - minZ);
        float sy = reversedZ ? (1f / (topY - bottomY)) : (-1f / (topY - bottomY));
        float ty = reversedZ ? (-bottomY / (topY - bottomY)) : (topY / (topY - bottomY));

        return new NMatrix(
            sx, 0f, 0f, 0f,
            0f, 0f, sy, 0f,
            0f, sz, 0f, 0f,
            tx, tz, ty, 1f);
    }

    private static (GpuBufferHandle Vb, GpuBufferHandle Ib, int IndexCount) CreateHorizontalQuad(
        D3D11PreviewDevice device, float minX, float maxX, float minZ, float maxZ, float y, bool zeroTangent = false, NVector4? vertexColor = null)
    {
        var n = new NVector4(0f, 1f, 0f, 0f);
        var t = zeroTangent ? NVector4.Zero : new NVector4(1f, 0f, 0f, 1f);
        var c = vertexColor ?? NVector4.One;
        ShaderPreviewRenderer.Vertex[] verts =
        [
            new(new(minX, y, minZ, 1f), n, t, c, new(0f, 1f, 0f, 0f), new(0f, 1f, 0f, 0f)),
            new(new(maxX, y, minZ, 1f), n, t, c, new(1f, 1f, 0f, 0f), new(1f, 1f, 0f, 0f)),
            new(new(maxX, y, maxZ, 1f), n, t, c, new(1f, 0f, 0f, 0f), new(1f, 0f, 0f, 0f)),
            new(new(minX, y, maxZ, 1f), n, t, c, new(0f, 0f, 0f, 0f), new(0f, 0f, 0f, 0f))
        ];
        uint[] indices = [0, 1, 2, 0, 2, 3];
        var vb = device.CreateBuffer<ShaderPreviewRenderer.Vertex>(verts, PreviewBufferKind.Vertex);
        var ib = device.CreateBuffer<uint>(indices, PreviewBufferKind.Index);
        return (vb, ib, indices.Length);
    }

    private static GpuTextureHandle CreateSolidTexture2D(D3D11PreviewDevice device, byte r, byte g, byte b, byte a)
    {
        byte[] data = [r, g, b, a];
        return device.CreateTexture(
            new PreviewTextureDesc(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource),
            data,
            [new PreviewTextureSubresource(0, 4, 4, 4)]);
    }

    private static GpuTextureHandle CreateSolidCubemap(D3D11PreviewDevice device, NVector4 linearColor)
    {
        Half[] face = [(Half)linearColor.X, (Half)linearColor.Y, (Half)linearColor.Z, (Half)linearColor.W];
        byte[] all = new byte[6 * 8];
        var subs = new PreviewTextureSubresource[6];
        for (int f = 0; f < 6; f++)
        {
            MemoryMarshal.AsBytes(face.AsSpan()).CopyTo(all.AsSpan(f * 8, 8));
            subs[f] = new PreviewTextureSubresource(f * 8, 8, 8, 8);
        }
        return device.CreateTexture(
            new PreviewTextureDesc(
                1, 1, PreviewTextureFormat.Rgba16Float, PreviewTextureUsage.ShaderResource,
                Dimension: ShaderPreviewTextureDimension.Cube, MipLevels: 1, ArraySize: 6),
            all,
            subs);
    }

    private static GpuTextureHandle CreateColoredFaceCubemap(D3D11PreviewDevice device)
    {
        // Distinct face colors: +X=Red, -X=Cyan, +Y=Green, -Y=Magenta, +Z=Blue, -Z=Yellow
        NVector4[] colors =
        [
            new(1f, 0f, 0f, 1f),
            new(0f, 1f, 1f, 1f),
            new(0f, 1f, 0f, 1f),
            new(1f, 0f, 1f, 1f),
            new(0f, 0f, 1f, 1f),
            new(1f, 1f, 0f, 1f)
        ];
        const int faceSz = 8;
        int faceBytes = faceSz * faceSz * 8;
        byte[] all = new byte[6 * faceBytes];
        var subs = new PreviewTextureSubresource[6];
        for (int f = 0; f < 6; f++)
        {
            var faceSpan = MemoryMarshal.Cast<byte, Half>(all.AsSpan(f * faceBytes, faceBytes));
            for (int p = 0; p < faceSz * faceSz; p++)
            {
                faceSpan[p * 4 + 0] = (Half)colors[f].X;
                faceSpan[p * 4 + 1] = (Half)colors[f].Y;
                faceSpan[p * 4 + 2] = (Half)colors[f].Z;
                faceSpan[p * 4 + 3] = (Half)colors[f].W;
            }
            subs[f] = new PreviewTextureSubresource(f * faceBytes, faceBytes, faceSz * 8, faceBytes);
        }
        return device.CreateTexture(
            new PreviewTextureDesc(
                faceSz, faceSz, PreviewTextureFormat.Rgba16Float, PreviewTextureUsage.ShaderResource,
                Dimension: ShaderPreviewTextureDimension.Cube, MipLevels: 1, ArraySize: 6),
            all,
            subs);
    }
}
