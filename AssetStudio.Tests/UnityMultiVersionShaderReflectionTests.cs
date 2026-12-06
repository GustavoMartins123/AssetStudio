#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using Smolv;
using SpirV;
using Xunit;

namespace AssetStudio.Tests
{
    public sealed class UnityMultiVersionShaderReflectionTests
    {
        private static string TuanjieFixture(string relativePath)
        {
            var path = Path.Combine(
                SyntheticSerializedFile.LocateRepositoryRoot(),
                "AssetStudio.Tests",
                "Fixtures",
                "Tuanjie",
                relativePath.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(path), $"Tuanjie fixture missing: {relativePath}");
            return path;
        }

        [Theory]
        [InlineData(new[] { 5, 3, 8, 1 }, true)]
        [InlineData(new[] { 5, 4, 6, 1 }, true)]
        [InlineData(new[] { 5, 5, 0, 1 }, true)]
        [InlineData(new[] { 5, 6, 7, 1 }, true)]
        [InlineData(new[] { 2017, 4, 40, 1 }, true)]
        [InlineData(new[] { 2018, 2, 21, 1 }, true)]
        [InlineData(new[] { 2019, 3, 15, 1 }, true)]
        [InlineData(new[] { 2019, 4, 40, 1 }, true)]
        [InlineData(new[] { 2020, 3, 48, 1 }, true)]
        [InlineData(new[] { 2021, 3, 10, 1 }, true)]
        [InlineData(new[] { 2022, 3, 62, 19 }, true)] // Tuanjie 2022.3.62t19
        [InlineData(new[] { 2023, 2, 20, 1 }, true)]
        [InlineData(new[] { 6000, 0, 28, 1 }, true)]
        [InlineData(new[] { 6000, 3, 18, 1 }, true)]
        [InlineData(new[] { 6000, 5, 10, 1 }, true)]
        [InlineData(new[] { 7000, 0, 0, 22 }, true)]
        [InlineData(new[] { 4, 7, 2, 1 }, false)]
        [InlineData(new[] { 5, 2, 5, 1 }, false)]
        [InlineData(new[] { 0, 0, 0, 0 }, false)]
        [InlineData(new int[0], false)]
        public void SupportsVersion_CoversLegacyAndAllSerializedUnityGenerations(int[] version, bool expected)
        {
            Assert.Equal(expected, ShaderPreviewReader.SupportsVersion(version));
        }

        [Theory]
        [InlineData("5.6/fixture/StandaloneWindows64/lz4/fixture", 2)]
        [InlineData("5.6/fixture/StandaloneWindows64/raw-notypetree/fixture", 2)]
        [InlineData("5.6/player-mono/sharedassets0.assets", 3)]
        [InlineData("2017.4/fixture/StandaloneWindows64/lz4/fixture", 2)]
        [InlineData("2018.4/fixture/StandaloneWindows64/lz4/fixture", 2)]
        [InlineData("2019.4/fixture/StandaloneWindows64/lz4/fixture", 2)]
        [InlineData("2020.3/fixture/StandaloneWindows64/lz4/fixture", 2)]
        [InlineData("2021.3/fixture/StandaloneWindows64/lz4/fixture", 2)]
        [InlineData("2022.3/fixture/StandaloneWindows64/lz4/fixture", 2)]
        [InlineData("6000.0/fixture/StandaloneWindows64/lz4/fixture", 2)]
        [InlineData("6000.3/fixture/StandaloneWindows64/lz4/fixture", 2)]
        [InlineData("6000.5/fixture/StandaloneWindows64/lz4/fixture", 2)]
        [InlineData("6000.5/player-mono/sharedassets0.assets", 3)]
        public void Unity6_Win64Fixtures_Parse202012090ParameterBlobsAndPreparePasses(string fixturePath, int expectedShaders)
        {
            using var manager = new AssetsManager { LazyLoading = true };
            manager.LoadFiles(UnityFixtureCorpus.File(fixturePath));

            var shaders = manager.ProjectIndex.GetHandles()
                .Where(h => h.Type == ClassIDType.Shader)
                .Select(h => Assert.IsType<Shader>(manager.ResolveHandle(h)))
                .ToArray();
            Assert.Equal(expectedShaders, shaders.Length);

            foreach (var shader in shaders)
            {
                Assert.True(ShaderPreviewReader.SupportsVersion(shader.version));
                var reader = ShaderPreviewReader.Read(shader);
                Assert.NotEmpty(reader.SubShaders);

                var scene = ShaderPreviewService.Prepare(
                    shader, null, (_, _) => throw new InvalidDataException(),
                    manager.ResolveHandle, CancellationToken.None);
                var draws = scene.Operations.OfType<ShaderPreviewDraw>().ToArray();
                Assert.NotEmpty(draws);

                foreach (var draw in draws)
                {
                    Assert.Equal(ShaderIrFormat.Dxbc, MultiIrShaderExtractor.DetectDxContainerFormat(draw.Pass.Vertex.Bytecode));
                    Assert.Equal(ShaderIrFormat.Dxbc, MultiIrShaderExtractor.DetectDxContainerFormat(draw.Pass.Fragment.Bytecode));
                    Assert.NotEmpty(draw.Pass.Vertex.Buffers);
                }

                var extracted = MultiIrShaderExtractor.ExtractForBackend(shader, TargetGraphicsBackend.Direct3D11);
                Assert.NotEmpty(extracted);
                Assert.All(extracted, program =>
                {
                    Assert.Equal(ShaderCompilerPlatform.D3D11, program.Platform);
                    Assert.NotNull(program.Vertex);
                    Assert.Equal(ShaderIrFormat.Dxbc, program.Vertex!.Format);
                    Assert.True(MultiIrShaderExtractor.IsZeroConversionMatch(TargetGraphicsBackend.Direct3D11, program.Vertex.Format));
                });
            }
        }

        [Theory]
        [InlineData("6000.5/fixture/Android/lz4/fixture")]
        [InlineData("2022.3/fixture/Android/lz4/fixture")]
        public void UnityAndroidFixtures_ExtractValidSpirVAndGlslEsAndParseVulkanParameterBlobs(string fixturePath)
        {
            using var manager = new AssetsManager { LazyLoading = true };
            manager.LoadFiles(UnityFixtureCorpus.File(fixturePath));

            var shaders = manager.ProjectIndex.GetHandles()
                .Where(h => h.Type == ClassIDType.Shader)
                .Select(h => Assert.IsType<Shader>(manager.ResolveHandle(h)))
                .ToArray();
            Assert.Equal(2, shaders.Length);

            int totalSpirVStages = 0;
            bool sawFixtureUnlitVulkanBindings = false;

            foreach (var shader in shaders)
            {
                Assert.Contains(ShaderCompilerPlatform.Vulkan, shader.platforms);
                Assert.Contains(ShaderCompilerPlatform.GLES3Plus, shader.platforms);

                // Host-aware preference picks zero-conversion pass-through platforms.
                Assert.Equal(
                    ShaderCompilerPlatform.Vulkan,
                    MultiIrShaderExtractor.SelectBestPlatformForBackend(shader, TargetGraphicsBackend.Vulkan));
                Assert.Equal(
                    ShaderCompilerPlatform.GLES3Plus,
                    MultiIrShaderExtractor.SelectBestPlatformForBackend(shader, TargetGraphicsBackend.OpenGLES));

                // 1) Vulkan SMOL-V -> executable SPIR-V extraction.
                var vkPrograms = MultiIrShaderExtractor.ExtractForBackend(shader, TargetGraphicsBackend.Vulkan);
                Assert.NotEmpty(vkPrograms);

                foreach (var program in vkPrograms)
                {
                    Assert.Equal(ShaderCompilerPlatform.Vulkan, program.Platform);
                    Assert.NotNull(program.Vertex);
                    Assert.NotNull(program.Fragment);

                    foreach (var stage in program.Stages)
                    {
                        totalSpirVStages++;
                        Assert.Equal(ShaderIrFormat.SpirV, stage.Format);
                        Assert.True(MultiIrShaderExtractor.IsZeroConversionMatch(TargetGraphicsBackend.Vulkan, stage.Format));
                        Assert.True(stage.Payload.Length >= 20 && (stage.Payload.Length & 3) == 0);

                        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(stage.Payload.AsSpan(0, 4));
                        Assert.Equal(SmolvDecoder.SpirVHeaderMagic, magic);
                        // High byte must be stripped from SMOL-V v1 header version word.
                        uint spvVersion = BinaryPrimitives.ReadUInt32LittleEndian(stage.Payload.AsSpan(4, 4));
                        Assert.Equal(0u, spvVersion >> 24);
                        Assert.InRange(spvVersion, 0x00010000u, 0x00010600u);

                        Assert.True(MultiIrShaderExtractor.TryInspectSpirV(
                            stage.Payload, out uint inspectedVer, out uint bound, out var inspectedStage, out var entryPoint));
                        Assert.Equal(spvVersion, inspectedVer);
                        Assert.True(bound > 0);
                        Assert.Equal(stage.Stage, inspectedStage);
                        Assert.Equal("main", entryPoint);

                        // Full SpirV module parser must accept every extracted binary.
                        using var ms = new MemoryStream(stage.Payload, writable: false);
                        var module = Module.ReadFrom(ms);
                        Assert.Equal(bound, module.Header.Bound);
                    }

                    if (program.ShaderName == "Fixture/Unlit")
                    {
                        // Verify 202012090 Vulkan parameter blob reflection with DescriptorSet/Binding decoding.
                        var vs = program.Vertex!;
                        var fs = program.Fragment!;
                        Assert.Contains(vs.Buffers, b =>
                            b.Name.StartsWith("VGlobals", StringComparison.Ordinal) &&
                            b.DescriptorSet == 1 &&
                            b.Parameters.Any(p => p.Name == "unity_ObjectToWorld") &&
                            b.Parameters.Any(p => p.Name == "unity_MatrixVP"));
                        Assert.Contains(fs.Buffers, b =>
                            b.Name.StartsWith("PGlobals", StringComparison.Ordinal) &&
                            b.DescriptorSet == 1 &&
                            b.Parameters.Any(p => p.Name == "_Tint") &&
                            b.Parameters.Any(p => p.Name == "_Strength"));
                        Assert.Contains(fs.Textures, t =>
                            t.Name == "_MainTex" &&
                            t.DescriptorSet == 0 &&
                            t.Slot == 0 &&
                            t.Dimension == ShaderPreviewTextureDimension.Texture2D);
                        sawFixtureUnlitVulkanBindings = true;
                    }
                }

                // 2) GLES3Plus split GLSL ES extraction.
                var glesPrograms = MultiIrShaderExtractor.ExtractForBackend(shader, TargetGraphicsBackend.OpenGLES);
                Assert.NotEmpty(glesPrograms);
                foreach (var program in glesPrograms)
                {
                    Assert.Equal(ShaderCompilerPlatform.GLES3Plus, program.Platform);
                    Assert.NotNull(program.Vertex);
                    Assert.NotNull(program.Fragment);
                    Assert.Equal(ShaderIrFormat.GlslEs, program.Vertex!.Format);
                    Assert.Equal(ShaderIrFormat.GlslEs, program.Fragment!.Format);
                    Assert.Contains("#version 300 es", program.Vertex.SourceText, StringComparison.Ordinal);
                    Assert.Contains("#version 300 es", program.Fragment.SourceText, StringComparison.Ordinal);
                    Assert.DoesNotContain("#ifdef FRAGMENT", program.Vertex.SourceText, StringComparison.Ordinal);
                    Assert.DoesNotContain("#ifdef VERTEX", program.Fragment.SourceText, StringComparison.Ordinal);
                }
            }

            Assert.True(totalSpirVStages >= 120, $"Expected >=120 decoded Android SPIR-V stages, got {totalSpirVStages}.");
            Assert.True(sawFixtureUnlitVulkanBindings);
        }

        [Fact]
        public void Unity2022_3_IosMacLinuxAndWebGlFixtures_ExtractRealMetalOpenGlCoreVulkanAndGlslEsPrograms()
        {
            // 1) Real Unity 2022.3 iOS & macOS bundles -> Metal source/AIR programs
            foreach (var metalFixture in new[]
            {
                "2022.3/fixture/iOS/lz4/fixture",
                "2022.3/fixture/StandaloneOSX/lz4/fixture"
            })
            {
                using var manager = new AssetsManager { LazyLoading = true };
                manager.LoadFiles(UnityFixtureCorpus.File(metalFixture));
                var shaders = manager.ProjectIndex.GetHandles()
                    .Where(h => h.Type == ClassIDType.Shader)
                    .Select(h => Assert.IsType<Shader>(manager.ResolveHandle(h)))
                    .ToArray();
                Assert.Equal(2, shaders.Length);

                foreach (var shader in shaders)
                {
                    Assert.Contains(ShaderCompilerPlatform.Metal, shader.platforms);
                    Assert.Equal(
                        ShaderCompilerPlatform.Metal,
                        MultiIrShaderExtractor.SelectBestPlatformForBackend(shader, TargetGraphicsBackend.Metal));

                    var metalPrograms = MultiIrShaderExtractor.ExtractForBackend(shader, TargetGraphicsBackend.Metal);
                    Assert.NotEmpty(metalPrograms);
                    foreach (var program in metalPrograms)
                    {
                        Assert.Equal(ShaderCompilerPlatform.Metal, program.Platform);
                        Assert.NotNull(program.Vertex);
                        Assert.NotNull(program.Fragment);
                        Assert.True(program.Vertex!.Format is ShaderIrFormat.MetalSource or ShaderIrFormat.MetalAir);
                        Assert.True(program.Fragment!.Format is ShaderIrFormat.MetalSource or ShaderIrFormat.MetalAir);
                        if (program.Vertex.Format == ShaderIrFormat.MetalSource)
                        {
                            Assert.Contains("vertex ", program.Vertex.SourceText, StringComparison.Ordinal);
                        }
                        if (program.Fragment.Format == ShaderIrFormat.MetalSource)
                        {
                            Assert.Contains("fragment ", program.Fragment.SourceText, StringComparison.Ordinal);
                        }
                    }
                }
            }

            // 2) Real Unity 2022.3 Linux bundle -> OpenGLCore GLSL + Vulkan SMOL-V -> executable SPIR-V
            using (var linuxManager = new AssetsManager { LazyLoading = true })
            {
                linuxManager.LoadFiles(UnityFixtureCorpus.File("2022.3/fixture/StandaloneLinux64/lz4/fixture"));
                var shaders = linuxManager.ProjectIndex.GetHandles()
                    .Where(h => h.Type == ClassIDType.Shader)
                    .Select(h => Assert.IsType<Shader>(linuxManager.ResolveHandle(h)))
                    .ToArray();
                Assert.Equal(2, shaders.Length);

                int linuxSpirVStages = 0;
                foreach (var shader in shaders)
                {
                    Assert.Contains(ShaderCompilerPlatform.OpenGLCore, shader.platforms);
                    Assert.Contains(ShaderCompilerPlatform.Vulkan, shader.platforms);
                    Assert.Equal(
                        ShaderCompilerPlatform.OpenGLCore,
                        MultiIrShaderExtractor.SelectBestPlatformForBackend(shader, TargetGraphicsBackend.OpenGL));
                    Assert.Equal(
                        ShaderCompilerPlatform.Vulkan,
                        MultiIrShaderExtractor.SelectBestPlatformForBackend(shader, TargetGraphicsBackend.Vulkan));

                    var glPrograms = MultiIrShaderExtractor.ExtractForBackend(shader, TargetGraphicsBackend.OpenGL);
                    Assert.NotEmpty(glPrograms);
                    foreach (var program in glPrograms)
                    {
                        Assert.Equal(ShaderCompilerPlatform.OpenGLCore, program.Platform);
                        Assert.NotNull(program.Vertex);
                        Assert.NotNull(program.Fragment);
                        Assert.Equal(ShaderIrFormat.GlslCore, program.Vertex!.Format);
                        Assert.Equal(ShaderIrFormat.GlslCore, program.Fragment!.Format);
                        Assert.Contains("#version ", program.Vertex.SourceText, StringComparison.Ordinal);
                        Assert.Contains("#version ", program.Fragment.SourceText, StringComparison.Ordinal);
                    }

                    var vkPrograms = MultiIrShaderExtractor.ExtractForBackend(shader, TargetGraphicsBackend.Vulkan);
                    Assert.NotEmpty(vkPrograms);
                    foreach (var program in vkPrograms)
                    {
                        foreach (var stage in program.Stages)
                        {
                            linuxSpirVStages++;
                            Assert.Equal(ShaderIrFormat.SpirV, stage.Format);
                            using var ms = new MemoryStream(stage.Payload, writable: false);
                            var module = Module.ReadFrom(ms);
                            Assert.True(module.Header.Bound > 0);
                        }
                    }
                }
                Assert.True(linuxSpirVStages >= 80, $"Expected >=80 decoded Linux SPIR-V stages, got {linuxSpirVStages}.");
            }

            // 3) Real Unity 2022.3 WebGL bundle -> GLES3Plus split GLSL ES
            using (var webglManager = new AssetsManager { LazyLoading = true })
            {
                webglManager.LoadFiles(UnityFixtureCorpus.File("2022.3/fixture/WebGL/lz4/fixture"));
                var shaders = webglManager.ProjectIndex.GetHandles()
                    .Where(h => h.Type == ClassIDType.Shader)
                    .Select(h => Assert.IsType<Shader>(webglManager.ResolveHandle(h)))
                    .ToArray();
                Assert.Equal(2, shaders.Length);

                foreach (var shader in shaders)
                {
                    Assert.Contains(ShaderCompilerPlatform.GLES3Plus, shader.platforms);
                    var glesPrograms = MultiIrShaderExtractor.ExtractForBackend(shader, TargetGraphicsBackend.OpenGLES);
                    Assert.NotEmpty(glesPrograms);
                    foreach (var program in glesPrograms)
                    {
                        Assert.Equal(ShaderCompilerPlatform.GLES3Plus, program.Platform);
                        Assert.NotNull(program.Vertex);
                        Assert.NotNull(program.Fragment);
                        Assert.Equal(ShaderIrFormat.GlslEs, program.Vertex!.Format);
                        Assert.Equal(ShaderIrFormat.GlslEs, program.Fragment!.Format);
                        Assert.Contains("#version 300 es", program.Vertex.SourceText, StringComparison.Ordinal);
                        Assert.Contains("#version 300 es", program.Fragment.SourceText, StringComparison.Ordinal);
                    }
                }
            }
        }

        [Fact]
        public void Tuanjie2022_3_Fixture_Parses202310270ParameterBlobsAndPreparesPasses()
        {
            using var manager = new AssetsManager { LazyLoading = true };
            manager.LoadFiles(TuanjieFixture("2022.3.62t19/lz4/fixture"));

            var shaders = manager.ProjectIndex.GetHandles()
                .Where(h => h.Type == ClassIDType.Shader)
                .Select(h => Assert.IsType<Shader>(manager.ResolveHandle(h)))
                .ToArray();
            Assert.Equal(2, shaders.Length);

            foreach (var shader in shaders)
            {
                Assert.True(ShaderPreviewReader.SupportsVersion(shader.version));
                var scene = ShaderPreviewService.Prepare(
                    shader, null, (_, _) => throw new InvalidDataException(),
                    manager.ResolveHandle, CancellationToken.None);
                var draws = scene.Operations.OfType<ShaderPreviewDraw>().ToArray();
                Assert.NotEmpty(draws);

                foreach (var draw in draws)
                {
                    Assert.Equal(ShaderIrFormat.Dxbc, MultiIrShaderExtractor.DetectDxContainerFormat(draw.Pass.Vertex.Bytecode));
                    Assert.Equal(ShaderIrFormat.Dxbc, MultiIrShaderExtractor.DetectDxContainerFormat(draw.Pass.Fragment.Bytecode));
                    Assert.NotEmpty(draw.Pass.Vertex.Buffers);
                }
            }
        }

        [Fact]
        public void Unity7000_0_Fixture_MapsPlatform28D3D12AndParses202609280ParameterBlobs()
        {
            using var manager = new AssetsManager { LazyLoading = true };
            manager.LoadFiles(UnityFixtureCorpus.File("7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture"));

            var shaders = manager.ProjectIndex.GetHandles()
                .Where(h => h.Type == ClassIDType.Shader)
                .Select(h => Assert.IsType<Shader>(manager.ResolveHandle(h)))
                .ToArray();
            Assert.Equal(2, shaders.Length);

            foreach (var shader in shaders)
            {
                Assert.Contains(ShaderCompilerPlatform.D3D11, shader.platforms);
                Assert.Contains(ShaderCompilerPlatform.D3D12, shader.platforms);
                Assert.Equal(28, (int)ShaderCompilerPlatform.D3D12);
                Assert.Equal("d3d12", ShaderConverter.GetPlatformString(ShaderCompilerPlatform.D3D12));

                Assert.Equal(
                    ShaderCompilerPlatform.D3D11,
                    MultiIrShaderExtractor.SelectBestPlatformForBackend(shader, TargetGraphicsBackend.Direct3D11));
                Assert.Equal(
                    ShaderCompilerPlatform.D3D12,
                    MultiIrShaderExtractor.SelectBestPlatformForBackend(shader, TargetGraphicsBackend.Direct3D12));

                var d3d11Programs = MultiIrShaderExtractor.ExtractForBackend(shader, TargetGraphicsBackend.Direct3D11);
                var d3d12Programs = MultiIrShaderExtractor.ExtractForBackend(shader, TargetGraphicsBackend.Direct3D12);
                Assert.NotEmpty(d3d11Programs);
                Assert.Equal(d3d11Programs.Count, d3d12Programs.Count);

                foreach (var program in d3d12Programs)
                {
                    Assert.Equal(ShaderCompilerPlatform.D3D12, program.Platform);
                    Assert.NotNull(program.Vertex);
                    Assert.NotNull(program.Fragment);
                    Assert.Equal(ShaderGpuProgramType.DX12VertexSM40, program.Vertex!.GpuProgramType);
                    Assert.Equal(ShaderGpuProgramType.DX12PixelSM40, program.Fragment!.GpuProgramType);
                    Assert.Equal(ShaderIrFormat.Dxbc, program.Vertex.Format);
                    Assert.Equal(ShaderIrFormat.Dxbc, program.Fragment.Format);
                    Assert.NotEmpty(program.Vertex.Buffers);
                }
            }
        }

        [Fact]
        public void StructParameter_PreservesBinaryFieldsAndUnfoldsInConstantBufferReflection()
        {
            // Build binary StructParameter payload: m_NameIndex=10, m_Index=32, m_ArraySize=2, m_StructSize=80
            // 1 VectorParameter (nameIdx=11, offset=0, arraySize=0, type=0, dim=4)
            // 1 MatrixParameter (nameIdx=12, offset=16, arraySize=0, type=0, rowCount=4)
            using var ms = new MemoryStream();
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(10); // m_NameIndex
                bw.Write(32); // m_Index
                bw.Write(2);  // m_ArraySize
                bw.Write(80); // m_StructSize
                bw.Write(1);  // numVectorParams
                bw.Write(11); bw.Write(0); bw.Write(0); bw.Write((sbyte)0); bw.Write((sbyte)4); bw.Write((short)0);
                bw.Write(1);  // numMatrixParams
                bw.Write(12); bw.Write(16); bw.Write(0); bw.Write((sbyte)0); bw.Write((sbyte)4); bw.Write((short)0);
            }
            ms.Position = 0;
            using var br = new BinaryReader(ms);
            var structParam = new StructParameter(br);

            Assert.Equal(10, structParam.m_NameIndex);
            Assert.Equal(32, structParam.m_Index);
            Assert.Equal(2, structParam.m_ArraySize);
            Assert.Equal(80, structParam.m_StructSize);
            Assert.Single(structParam.m_VectorParams);
            Assert.Single(structParam.m_MatrixParams);

            var members = new[]
            {
                new ShaderPreviewParameter("color", 0, 1, 4, false, 1, 0),
                new ShaderPreviewParameter("matrix", 0, 4, 4, true, 1, 16)
            };
            var unfolded = ShaderPreviewReader.UnfoldStructParameters(
                "_LightData", structParam.m_Index, structParam.m_ArraySize, structParam.m_StructSize, members);

            Assert.Equal(4, unfolded.Count);
            Assert.Contains(unfolded, p => p.Name == "_LightData[0].color" && p.Offset == 32 && p.Columns == 4 && !p.IsMatrix);
            Assert.Contains(unfolded, p => p.Name == "_LightData[0].matrix" && p.Offset == 48 && p.Rows == 4 && p.IsMatrix);
            Assert.Contains(unfolded, p => p.Name == "_LightData[1].color" && p.Offset == 112);
            Assert.Contains(unfolded, p => p.Name == "_LightData[1].matrix" && p.Offset == 128);
        }

        [Fact]
        public void ReadPlayerBindings_HandlesStructsMultisampledTexturesUavsSamplersAndSpecConstantsAcrossFormats()
        {
            // 1) Format 202012090 with struct param, MSAA texture, structured buffer, UAV, inline sampler.
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(MultiIrShaderExtractor.PlayerParamFormat2020);
                bw.Write(1); // groupCount
                WriteAlignedString(bw, "$Globals");
                bw.Write(128); // size
                bw.Write(0);   // paramCount
                bw.Write(1);   // structCount
                WriteAlignedString(bw, "_Spotlight");
                bw.Write(16);  // structIndex
                bw.Write(2);   // structArraySize
                bw.Write(32);  // structSize
                bw.Write(1);   // memberCount
                WriteAlignedString(bw, "pos");
                bw.Write(0); bw.Write(1); bw.Write(4); bw.Write(0); bw.Write(0); bw.Write(0);

                bw.Write(5); // resourceCount
                // kind 0: multisampled Texture2D (dim = (2 << 1) | 1 = 5)
                WriteAlignedString(bw, "_DepthMS"); bw.Write(0); bw.Write(3); bw.Write(-1); bw.Write((2 << 1) | 1);
                // kind 1: CB binding
                WriteAlignedString(bw, "$Globals"); bw.Write(1); bw.Write(0); bw.Write(0);
                // kind 2: StructuredBuffer
                WriteAlignedString(bw, "_AdditionalLightsBuffer"); bw.Write(2); bw.Write(4); bw.Write(0);
                // kind 3: UAV
                WriteAlignedString(bw, "_OutputRw"); bw.Write(3); bw.Write(1); bw.Write(1);
                // kind 4: Inline sampler (Linear + Repeat + Compare LEqual = (4 << 8) | 0x01)
                WriteAlignedString(bw, "sampler_linear_repeat_compare"); bw.Write(4); bw.Write(2); bw.Write((4 << 8) | 0x01);

                ms.Position = 0;
                using var br = new BinaryReader(ms);
                var parsed = MultiIrShaderExtractor.ParsePlayerParameterBlob(br);

                var cb = Assert.Single(parsed.Buffers);
                Assert.Equal(0, cb.Slot);
                Assert.Equal(2, cb.Parameters.Length);
                Assert.Equal("_Spotlight[0].pos", cb.Parameters[0].Name);
                Assert.Equal(16, cb.Parameters[0].Offset);
                Assert.Equal("_Spotlight[1].pos", cb.Parameters[1].Name);
                Assert.Equal(48, cb.Parameters[1].Offset);

                var tex = Assert.Single(parsed.Textures);
                Assert.Equal("_DepthMS", tex.Name);
                Assert.True(tex.IsMultiSampled);
                Assert.Equal(-1, tex.SamplerSlot);

                Assert.Equal("_AdditionalLightsBuffer", Assert.Single(parsed.StructuredBuffers).Name);
                Assert.Equal("_OutputRw", Assert.Single(parsed.Uavs).Name);

                var samp = Assert.Single(parsed.InlineSamplers);
                Assert.Equal(2, samp.Slot);
                Assert.Equal(1, samp.Filter);
                Assert.Equal(0, samp.WrapU);
                Assert.Equal(4, samp.CompareMode);
                Assert.True(samp.IsComparison);
            }

            // 2) Format 202609280 (Unity 7) with spec constant, struct param, MSAA texture, buffer, UAV, inline sampler.
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(MultiIrShaderExtractor.PlayerParamFormatUnity7);
                bw.Write(1); // specConstants
                WriteAlignedString(bw, "_SpecToggle"); bw.Write(0x10000000u); bw.Write(7); bw.Write(0u);

                bw.Write(1); // constantBuffers
                WriteAlignedString(bw, "UnityPerMaterial");
                bw.Write(64);
                bw.Write(0); // vectors
                bw.Write(0); // matrices
                bw.Write(1); // structs
                WriteAlignedString(bw, "_Layer");
                bw.Write(0);  // structIndex
                bw.Write(1);  // structArraySize
                bw.Write(32); // structSize
                bw.Write(1);  // struct vectors
                WriteAlignedString(bw, "tint"); bw.Write(4); bw.Write(0); bw.Write(0);
                bw.Write(0);  // struct matrices

                bw.Write(1); // textures (multisampled)
                WriteAlignedString(bw, "_MsaaColor");
                bw.Write(0x30000000u); bw.Write(2); bw.Write(0u);
                bw.Write(0x00000000u); bw.Write(-1); bw.Write(0u);
                bw.Write((2 << 1) | 1);

                bw.Write(1); // structured buffers
                WriteAlignedString(bw, "_Clusters"); bw.Write(0x40000000u); bw.Write(5); bw.Write(0u);

                bw.Write(1); // CB bindings
                WriteAlignedString(bw, "UnityPerMaterial"); bw.Write(0x00000000u); bw.Write(1); bw.Write(0u);

                bw.Write(1); // UAVs
                WriteAlignedString(bw, "_RwBuf");
                bw.Write(0x60000000u); bw.Write(0); bw.Write(0u);
                bw.Write(0x60000000u); bw.Write(0); bw.Write(0u);

                bw.Write(1); // Samplers
                bw.Write(0x00000056u); // Trilinear + Clamp
                bw.Write(0x50000000u); bw.Write(3); bw.Write(0u);

                ms.Position = 0;
                using var br = new BinaryReader(ms);
                var parsed = MultiIrShaderExtractor.ParsePlayerParameterBlob(br);

                var spec = Assert.Single(parsed.SpecializationConstants);
                Assert.Equal("_SpecToggle", spec.Name);
                Assert.Equal(7, spec.Slot);

                var cb = Assert.Single(parsed.Buffers);
                Assert.Equal(1, cb.Slot);
                var field = Assert.Single(cb.Parameters);
                Assert.Equal("_Layer.tint", field.Name);
                Assert.Equal(0, field.Offset);

                var tex = Assert.Single(parsed.Textures);
                Assert.True(tex.IsMultiSampled);
                Assert.Equal(2, tex.Slot);

                Assert.Equal(5, Assert.Single(parsed.StructuredBuffers).Slot);
                Assert.Equal("_RwBuf", Assert.Single(parsed.Uavs).Name);

                var samp = Assert.Single(parsed.InlineSamplers);
                Assert.Equal(3, samp.Slot);
                Assert.Equal(2, samp.Filter);
                Assert.Equal(1, samp.WrapU);
                Assert.Equal(1, samp.WrapV);
                Assert.Equal(1, samp.WrapW);
                Assert.False(samp.IsComparison);
            }
        }

        [Fact]
        public void ReadInlineSampler_DecodesFullUnityBitfieldAndRejectsInvalidValues()
        {
            var pointClamp = ShaderPreviewReader.ReadInlineSampler(0x54u, 0);
            Assert.Equal((0, 0, 1, 1, 1, 1, 0, false),
                (pointClamp.Slot, pointClamp.Filter, pointClamp.Wrap, pointClamp.WrapU, pointClamp.WrapV, pointClamp.WrapW, pointClamp.CompareMode, pointClamp.IsComparison));

            var linearClamp = ShaderPreviewReader.ReadInlineSampler(0x55u, 1);
            Assert.Equal((1, 1, 1, 1, 1, 1, 0, false),
                (linearClamp.Slot, linearClamp.Filter, linearClamp.Wrap, linearClamp.WrapU, linearClamp.WrapV, linearClamp.WrapW, linearClamp.CompareMode, linearClamp.IsComparison));

            // Trilinear (2), WrapU=Repeat(0), WrapV=Clamp(1), WrapW=Mirror(2), Compare=GEqual(7)
            uint mixed = 2u | (0u << 2) | (1u << 4) | (2u << 6) | (7u << 8);
            var decoded = ShaderPreviewReader.ReadInlineSampler(mixed, 4);
            Assert.Equal(4, decoded.Slot);
            Assert.Equal(2, decoded.Filter);
            Assert.Equal(0, decoded.Wrap);
            Assert.Equal(0, decoded.WrapU);
            Assert.Equal(1, decoded.WrapV);
            Assert.Equal(2, decoded.WrapW);
            Assert.Equal(7, decoded.CompareMode);
            Assert.True(decoded.IsComparison);

            // MirrorOnce on all axes (3) + Point (0)
            uint mirrorOnce = 0u | (3u << 2) | (3u << 4) | (3u << 6);
            var mo = ShaderPreviewReader.ReadInlineSampler(mirrorOnce, 2);
            Assert.Equal((3, 3, 3), (mo.WrapU, mo.WrapV, mo.WrapW));

            // Invalid filter (3), invalid compare (9), invalid slots (-1, 16)
            Assert.Throws<NotSupportedException>(() => ShaderPreviewReader.ReadInlineSampler(0x57u, 0));
            Assert.Throws<NotSupportedException>(() => ShaderPreviewReader.ReadInlineSampler(0x955u, 0));
            Assert.Throws<NotSupportedException>(() => ShaderPreviewReader.ReadInlineSampler(0x55u, -1));
            Assert.Throws<NotSupportedException>(() => ShaderPreviewReader.ReadInlineSampler(0x55u, 16));
        }

        [Fact]
        public void MultiIrExtractor_DetectsDxbcVsDxil_AndMetalSourceVsAir_AndHostPlatformPreference()
        {
            byte[] dxbcShdr = PackDxContainer(("SHDR", new byte[12]));
            byte[] dxbcShex = PackDxContainer(("SHEX", new byte[12]));
            byte[] dxil = PackDxContainer(("ISGN", new byte[8]), ("DXIL", new byte[16]));

            Assert.Equal(ShaderIrFormat.Dxbc, MultiIrShaderExtractor.DetectDxContainerFormat(dxbcShdr));
            Assert.Equal(ShaderIrFormat.Dxbc, MultiIrShaderExtractor.DetectDxContainerFormat(dxbcShex));
            Assert.Equal(ShaderIrFormat.Dxil, MultiIrShaderExtractor.DetectDxContainerFormat(dxil));

            // Unity prefix-2 (38-byte header) wrapping DXIL
            byte[] wrappedDxil = new byte[38 + dxil.Length];
            wrappedDxil[0] = 2;
            dxil.CopyTo(wrappedDxil.AsSpan(38));
            Assert.True(MultiIrShaderExtractor.TryExtractDxContainer(wrappedDxil, out var extractedDxil, out var fmt));
            Assert.Equal(ShaderIrFormat.Dxil, fmt);
            Assert.True(extractedDxil.SequenceEqual(dxil));

            // Metal source with 0xf00dcafe header + entry name
            byte[] metalSourceBlob;
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms))
            {
                bw.Write(0xF00DCAFEu);
                bw.Write(8);
                bw.Write(Encoding.ASCII.GetBytes("fragMain\0"));
                bw.Write(Encoding.UTF8.GetBytes("fragment half4 fragMain() { return half4(1.0); }"));
                metalSourceBlob = ms.ToArray();
            }
            var metalSrc = MultiIrShaderExtractor.ExtractMetalStage(metalSourceBlob, ShaderGpuProgramType.MetalFS, []);
            Assert.NotNull(metalSrc);
            Assert.Equal(ShaderIrFormat.MetalSource, metalSrc!.Format);
            Assert.Equal(ShaderStageKind.Fragment, metalSrc.Stage);
            Assert.Equal("fragMain", metalSrc.EntryPoint);
            Assert.Contains("fragment half4 fragMain", metalSrc.SourceText, StringComparison.Ordinal);

            // Metal AIR / metallib binary header ('MTLB')
            byte[] metalAirBlob;
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms))
            {
                bw.Write(0xF00DCAFEu);
                bw.Write(8);
                bw.Write(Encoding.ASCII.GetBytes("vertMain\0"));
                bw.Write(Encoding.ASCII.GetBytes("MTLB\x01\x00\x02\x00"));
                metalAirBlob = ms.ToArray();
            }
            var metalAir = MultiIrShaderExtractor.ExtractMetalStage(metalAirBlob, ShaderGpuProgramType.MetalVS, []);
            Assert.NotNull(metalAir);
            Assert.Equal(ShaderIrFormat.MetalAir, metalAir!.Format);
            Assert.Equal(ShaderStageKind.Vertex, metalAir.Stage);
            Assert.Equal("vertMain", metalAir.EntryPoint);
            Assert.Null(metalAir.SourceText);

            // Host-aware platform selection prioritizes zero-conversion pass-through.
            ShaderCompilerPlatform[] multi =
            [
                ShaderCompilerPlatform.D3D11,
                ShaderCompilerPlatform.D3D12,
                ShaderCompilerPlatform.Vulkan,
                ShaderCompilerPlatform.OpenGLCore,
                ShaderCompilerPlatform.Metal
            ];
            Assert.Equal(ShaderCompilerPlatform.Vulkan, MultiIrShaderExtractor.SelectBestPlatformForBackend(multi, TargetGraphicsBackend.Vulkan));
            Assert.Equal(ShaderCompilerPlatform.D3D11, MultiIrShaderExtractor.SelectBestPlatformForBackend(multi, TargetGraphicsBackend.Direct3D11));
            Assert.Equal(ShaderCompilerPlatform.D3D12, MultiIrShaderExtractor.SelectBestPlatformForBackend(multi, TargetGraphicsBackend.Direct3D12));
            Assert.Equal(ShaderCompilerPlatform.OpenGLCore, MultiIrShaderExtractor.SelectBestPlatformForBackend(multi, TargetGraphicsBackend.OpenGL));
            Assert.Equal(ShaderCompilerPlatform.Metal, MultiIrShaderExtractor.SelectBestPlatformForBackend(multi, TargetGraphicsBackend.Metal));
            Assert.Equal(ShaderCompilerPlatform.Vulkan, MultiIrShaderExtractor.SelectBestPlatformForBackend(multi, "vulkan"));
        }

        [Fact]
        public void ParsePlayerParameterBlob_VulkanComputeStageMask0x80_DecodesNegativeSignedSlotsCleanly()
        {
            // Bit 31 (stageMask = 0x80 for Compute) makes packed Vulkan slots negative as signed int32.
            int cbSlot = unchecked((int)0x8001_0000u);      // stage=0x80, set=1, binding=0
            int texSlot = unchecked((int)0x8002_0005u);     // stage=0x80, set=2, binding=5
            int sampSlot = unchecked((int)0x8002_0003u);    // stage=0x80, set=2, binding=3
            int bufSlot = unchecked((int)0x8001_0004u);     // stage=0x80, set=1, binding=4
            int uavSlot = unchecked((int)0x8003_0002u);     // stage=0x80, set=3, binding=2
            int inlineSlot = unchecked((int)0x8000_0007u);  // stage=0x80, set=0, binding=7

            // 1) Format 202012090 with Vulkan compute-masked slots.
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(MultiIrShaderExtractor.PlayerParamFormat2020);
                bw.Write(1); // groupCount
                WriteAlignedString(bw, "CGlobals");
                bw.Write(64); bw.Write(0); bw.Write(0);

                bw.Write(6); // resourceCount
                WriteAlignedString(bw, "_ComputeTex"); bw.Write(0); bw.Write(texSlot); bw.Write(sampSlot); bw.Write(2 << 1);
                WriteAlignedString(bw, "_UnboundSamplerTex"); bw.Write(0); bw.Write(unchecked((int)0x8002_0006u)); bw.Write(-1); bw.Write(2 << 1);
                WriteAlignedString(bw, "CGlobals"); bw.Write(1); bw.Write(cbSlot); bw.Write(0);
                WriteAlignedString(bw, "_ComputeBuf"); bw.Write(2); bw.Write(bufSlot); bw.Write(0);
                WriteAlignedString(bw, "_ComputeUav"); bw.Write(3); bw.Write(uavSlot); bw.Write(2);
                WriteAlignedString(bw, "sampler_linear_clamp"); bw.Write(4); bw.Write(inlineSlot); bw.Write(0x55);

                ms.Position = 0;
                using var br = new BinaryReader(ms);
                var parsed = MultiIrShaderExtractor.ParsePlayerParameterBlob(br, decodeVulkanBindings: true);

                var cb = Assert.Single(parsed.Buffers);
                Assert.Equal((1, 0), (cb.DescriptorSet, cb.Slot));
                var tex = Assert.Single(parsed.Textures, t => t.Name == "_ComputeTex");
                Assert.Equal((2, 5, 3), (tex.DescriptorSet, tex.Slot, tex.SamplerSlot));
                var unboundTex = Assert.Single(parsed.Textures, t => t.Name == "_UnboundSamplerTex");
                Assert.Equal((2, 6, -1), (unboundTex.DescriptorSet, unboundTex.Slot, unboundTex.SamplerSlot));
                var sbuf = Assert.Single(parsed.StructuredBuffers);
                Assert.Equal((1, 4), (sbuf.DescriptorSet, sbuf.Slot));
                var uav = Assert.Single(parsed.Uavs);
                Assert.Equal((3, 2), (uav.DescriptorSet, uav.Slot));
                var samp = Assert.Single(parsed.InlineSamplers);
                Assert.Equal((7, 1, 1), (samp.Slot, samp.Filter, samp.Wrap));
            }

            // 2) Format 202609280 (Unity 7) with Vulkan compute-masked slots.
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(MultiIrShaderExtractor.PlayerParamFormatUnity7);
                bw.Write(0); // specConstants
                bw.Write(1); // constantBuffers
                WriteAlignedString(bw, "CGlobals");
                bw.Write(64); bw.Write(0); bw.Write(0); bw.Write(0);

                bw.Write(1); // textures
                WriteAlignedString(bw, "_ComputeTex7");
                bw.Write(0x30000000u); bw.Write(texSlot); bw.Write(0u);
                bw.Write(0x50000000u); bw.Write(sampSlot); bw.Write(0u);
                bw.Write(2 << 1);

                bw.Write(1); // structured buffers
                WriteAlignedString(bw, "_ComputeBuf7");
                bw.Write(0x40000000u); bw.Write(bufSlot); bw.Write(0u);

                bw.Write(1); // CB bindings
                WriteAlignedString(bw, "CGlobals");
                bw.Write(0x00000000u); bw.Write(cbSlot); bw.Write(0u);

                bw.Write(1); // UAVs
                WriteAlignedString(bw, "_ComputeUav7");
                bw.Write(0x60000000u); bw.Write(uavSlot); bw.Write(0u);
                bw.Write(0x60000000u); bw.Write(2); bw.Write(0u);

                bw.Write(1); // inline samplers
                bw.Write(0x55u);
                bw.Write(0x50000000u); bw.Write(inlineSlot); bw.Write(0u);

                ms.Position = 0;
                using var br = new BinaryReader(ms);
                var parsed = MultiIrShaderExtractor.ParsePlayerParameterBlob(br, decodeVulkanBindings: true);

                var cb = Assert.Single(parsed.Buffers);
                Assert.Equal((1, 0), (cb.DescriptorSet, cb.Slot));
                var tex = Assert.Single(parsed.Textures);
                Assert.Equal((2, 5, 3), (tex.DescriptorSet, tex.Slot, tex.SamplerSlot));
                var sbuf = Assert.Single(parsed.StructuredBuffers);
                Assert.Equal((1, 4), (sbuf.DescriptorSet, sbuf.Slot));
                var uav = Assert.Single(parsed.Uavs);
                Assert.Equal((3, 2), (uav.DescriptorSet, uav.Slot));
                var samp = Assert.Single(parsed.InlineSamplers);
                Assert.Equal(7, samp.Slot);
            }
        }

        [Fact]
        public void TryDecodeSmolv_MalformedV0AndV1OverflowInputs_ReturnFalseWithoutThrowing()
        {
            // 1) Malformed SMOL-V v0 whose instruction stream writes past decodedSize (previously threw NotSupportedException).
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms))
            {
                bw.Write(SmolvDecoder.SmolHeaderMagic);
                bw.Write(0x00010000u); // SMOL-V v0, SPIR-V 1.0
                bw.Write(0u);          // generator
                bw.Write(10u);         // bound
                bw.Write(0u);          // schema
                bw.Write(24);          // decodedSize = 24 bytes (header 20 + 1 word)
                // Encode OpCapability (op 17, rawLen=1 => len=2 words = 8 bytes -> exceeds remaining 4 bytes!)
                // lo = ((op & 0xFFF0) << 4) | (op & 0xF) | ((len & 0xF) << 4) | ((len >> 4) << 20)
                WriteVarint(bw, ((17u & 0xFFF0u) << 4) | (17u & 0xFu) | (1u << 4));
                WriteVarint(bw, 1u); // Shader capability

                Assert.False(MultiIrShaderExtractor.TryDecodeSmolv(ms.ToArray(), out _));
            }

            // 2) Malformed SMOL-V v1 OpMemberDecorate with extraCount = 0xFFFFFFFC (uint wrap attack).
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms))
            {
                bw.Write(SmolvDecoder.SmolHeaderMagic);
                bw.Write(0x01010000u); // SMOL-V v1, SPIR-V 1.0
                bw.Write(0u);
                bw.Write(10u);
                bw.Write(0u);
                bw.Write(64);
                bw.Write((byte)0x37); // Remapped op 7 (SpvOp.String -> SpvOp.MemberDecorate)
                WriteVarint(bw, 2u);          // idDelta
                WriteVarint(bw, 1u);          // memberCount = 1
                WriteVarint(bw, 0u);          // memberDelta = 0
                WriteVarint(bw, 11u);         // dec = 11 (BuiltIn -> unknown extraOps -> read extraCount)
                WriteVarint(bw, 0xFFFFFFFCu); // would wrap 4u + extraCount to 0!

                Assert.False(MultiIrShaderExtractor.TryDecodeSmolv(ms.ToArray(), out _));
            }

            // 3) Malformed SMOL-V v1 instruction with instrLen > 0xFFFF (would truncate 16-bit SPIR-V word count).
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms))
            {
                bw.Write(SmolvDecoder.SmolHeaderMagic);
                bw.Write(0x01010000u); // SMOL-V v1, SPIR-V 1.0
                bw.Write(0u);
                bw.Write(10u);
                bw.Write(0u);
                bw.Write(512 * 1024);
                // SpvOp.Capability (17) with rawLen = 0x10000 => instrLen = 0x10001 (> 0xFFFF)
                uint rawLen = 0x10000u;
                uint lo = ((17u & 0xFFF0u) << 4) | (17u & 0xFu) | ((rawLen & 0xFu) << 4) | ((rawLen >> 4) << 20);
                WriteVarint(bw, lo);
                WriteVarint(bw, 1u);

                Assert.False(MultiIrShaderExtractor.TryDecodeSmolv(ms.ToArray(), out _));
            }
        }

        [Fact]
        public void ParsePlayerParameterBlob_Unity7StructWithAbsoluteMemberOffsets_UnfoldsCleanly()
        {
            using var ms = new MemoryStream();
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(MultiIrShaderExtractor.PlayerParamFormatUnity7);
                bw.Write(0); // specConstants
                bw.Write(1); // constantBuffers
                WriteAlignedString(bw, "UnityPerLight");
                bw.Write(160); // enclosing CB size
                bw.Write(0);   // vectors
                bw.Write(0);   // matrices
                bw.Write(1);   // structs
                WriteAlignedString(bw, "_Light");
                bw.Write(64);  // structIndex (base offset inside CB)
                bw.Write(2);   // structArraySize
                bw.Write(32);  // structSize (smaller than absolute member offsets 64 and 80!)
                bw.Write(2);   // struct vectors (using absolute CB offsets 64 and 80)
                WriteAlignedString(bw, "color"); bw.Write(4); bw.Write(0); bw.Write(64);
                WriteAlignedString(bw, "dir"); bw.Write(4); bw.Write(0); bw.Write(80);
                bw.Write(0);   // struct matrices

                bw.Write(0); // textures
                bw.Write(0); // structured buffers
                bw.Write(1); // CB bindings
                WriteAlignedString(bw, "UnityPerLight"); bw.Write(0x00000000u); bw.Write(0); bw.Write(0u);
                bw.Write(0); // UAVs
                bw.Write(0); // samplers
            }

            ms.Position = 0;
            using var br = new BinaryReader(ms);
            var parsed = MultiIrShaderExtractor.ParsePlayerParameterBlob(br);

            var cb = Assert.Single(parsed.Buffers);
            Assert.Equal(4, cb.Parameters.Length);
            Assert.Contains(cb.Parameters, p => p.Name == "_Light[0].color" && p.Offset == 64);
            Assert.Contains(cb.Parameters, p => p.Name == "_Light[0].dir" && p.Offset == 80);
            Assert.Contains(cb.Parameters, p => p.Name == "_Light[1].color" && p.Offset == 96);
            Assert.Contains(cb.Parameters, p => p.Name == "_Light[1].dir" && p.Offset == 112);
        }

        private static void WriteVarint(BinaryWriter bw, uint value)
        {
            while (value >= 0x80u)
            {
                bw.Write((byte)((value & 0x7Fu) | 0x80u));
                value >>= 7;
            }
            bw.Write((byte)value);
        }

        private static void WriteAlignedString(BinaryWriter bw, string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            bw.Write(bytes.Length);
            bw.Write(bytes);
            int pad = (4 - bytes.Length % 4) % 4;
            for (int i = 0; i < pad; i++)
            {
                bw.Write((byte)0);
            }
        }

        private static byte[] PackDxContainer(params (string FourCc, byte[] Data)[] chunks)
        {
            int headerSize = 32 + chunks.Length * 4;
            int totalSize = headerSize + chunks.Sum(c => 8 + c.Data.Length);
            var bytes = new byte[totalSize];
            Encoding.ASCII.GetBytes("DXBC", bytes.AsSpan(0, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24, 4), (uint)totalSize);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28, 4), (uint)chunks.Length);
            int offset = headerSize;
            for (int i = 0; i < chunks.Length; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(32 + i * 4, 4), (uint)offset);
                Encoding.ASCII.GetBytes(chunks[i].FourCc, bytes.AsSpan(offset, 4));
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset + 4, 4), (uint)chunks[i].Data.Length);
                chunks[i].Data.CopyTo(bytes.AsSpan(offset + 8));
                offset += 8 + chunks[i].Data.Length;
            }
            return bytes;
        }
    }
}
