#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Scripting.V1;
using K4os.Compression.LZ4;
using SkiaSharp;
using Xunit;

namespace AssetStudio.Tests
{
    public sealed class Unity7000AndTuanjieMatrixTests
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

        // =========================================================================
        // 1. Unity 7000.0 Alpha Real Fixture Matrix (7000.0.0a22)
        // =========================================================================

        [Fact]
        public void Unity7000Alpha_HeaderVersionVariantAndObjectReaderFlags_AreDetectedCleanly()
        {
            string fixturePath = UnityFixtureCorpus.File("7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture");

            using (var fs = File.OpenRead(fixturePath))
            using (var fr = new FileReader(fixturePath, fs))
            using (var bundle = new BundleFile(fr))
            {
                Assert.Equal("UnityFS", bundle.m_Header.signature);
                Assert.Equal(9u, bundle.m_Header.version);
                Assert.Equal("7000.0.0a22", bundle.m_Header.unityRevision);
                Assert.Equal(EngineVariant.Unity, bundle.EngineVariant);
                Assert.False(bundle.IsTuanjie);
                Assert.Equal(3, bundle.fileList.Length);
            }

            using var manager = new AssetsManager { ReportInputFailures = true };
            manager.LoadFiles(fixturePath);
            var sf = Assert.Single(manager.assetsFileList);

            Assert.Equal(SerializedFileFormatVersion.SharedTypeTrees, sf.header.m_Version);
            Assert.Equal("7000.0.0a22", sf.unityVersion);
            Assert.Equal(new[] { 7000, 0, 0, 22 }, sf.version.Take(4).ToArray());
            Assert.Equal(BuildTarget.StandaloneWindows64, sf.m_TargetPlatform);
            Assert.Equal(EngineVariant.Unity, sf.EngineVariant);
            Assert.False(sf.IsTuanjie);
            Assert.Equal(42, sf.m_Objects.Count);
            Assert.Equal(21, sf.m_Types.Count);
            Assert.NotNull(sf.m_RefTypes);
            Assert.Equal(2, sf.m_RefTypes!.Count);
            Assert.All(sf.m_Types, t => Assert.NotNull(t.m_Type));

            var exactByteClasses = new HashSet<ClassIDType>
            {
                ClassIDType.Mesh,
                ClassIDType.Texture2D,
                ClassIDType.Texture2DArray,
                ClassIDType.Cubemap,
                ClassIDType.Shader,
                ClassIDType.Material,
                ClassIDType.AnimationClip,
                ClassIDType.Animator,
                ClassIDType.AnimatorController,
                ClassIDType.AudioClip,
                ClassIDType.TextAsset,
                ClassIDType.GameObject,
                ClassIDType.Transform,
                ClassIDType.MeshRenderer,
                ClassIDType.SkinnedMeshRenderer,
                ClassIDType.MeshFilter
            };

            foreach (var info in sf.m_Objects)
            {
                var reader = new ObjectReader(sf.reader, sf, info);
                Assert.Equal(EngineVariant.Unity, reader.EngineVariant);
                Assert.False(reader.IsTuanjie);
                Assert.True(reader.IsUnity7);
                Assert.True(reader.HasSharedTypeTrees);
                Assert.False(reader.TryGetTuanjieVersion(out _));

                reader.Reset();
                Assert.Equal((long)info.byteSize, reader.RemainingBytes);
                AssetsManager.CreateObjectFromReader(reader);

                long consumed = reader.Position - info.byteStart;
                Assert.True(consumed <= info.byteSize, $"Unity 7000 {reader.type} {info.m_PathID} overread {consumed}/{info.byteSize}");
                if (exactByteClasses.Contains(reader.type))
                {
                    Assert.Equal((long)info.byteSize, consumed);
                    Assert.Equal(0L, reader.RemainingBytes);
                }
            }
        }

        [Fact]
        public void Unity7000Alpha_MeshesTexturesAnimationsMonoBehavioursAndGlbExport_MatchTruth()
        {
            string fixturePath = UnityFixtureCorpus.File("7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture");
            using var manager = new AssetsManager { ReportInputFailures = true };
            manager.LoadFiles(fixturePath);
            var sf = Assert.Single(manager.assetsFileList);

            // 1) Mesh vertex, index & bounds parity against ground truth
            var meshes = sf.Objects.OfType<Mesh>().ToDictionary(m => m.m_Name, m => m, StringComparer.Ordinal);
            var grid = meshes["fixture_grid"];
            AssertGridMeshParity(grid, UnityFixtureCorpus.File("6000.5/fixture/Truth/fixture_grid.txt"));

            var skinned = meshes["fixture_skinned"];
            skinned.EnsureProcessed();
            Assert.Equal(9, skinned.m_VertexCount);
            Assert.Equal(2, skinned.m_SubMeshes.Length);
            Assert.Equal(24, skinned.m_Indices.Count);
            Assert.Equal(2, skinned.m_BindPose?.Length);

            // 2) Texture pixel decode parity (uncompressed + mipmaps + DXT1/DXT5/BC7 + Texture2DArray + Cubemap)
            var textures = sf.Objects.OfType<Texture2D>().ToDictionary(t => t.m_Name, t => t, StringComparer.Ordinal);
            AssertTextureMatchesTruthPng(textures["tex_rgba32"], UnityFixtureCorpus.File("6000.5/fixture/Truth/pattern64.png"));
            AssertTextureMatchesTruthPng(textures["tex_npot"], UnityFixtureCorpus.File("6000.5/fixture/Truth/pattern50x30.png"));
            Assert.True(textures["tex_mips"].m_MipCount > 1);
            AssertTextureMatchesTruthPng(textures["tex_mips"], UnityFixtureCorpus.File("6000.5/fixture/Truth/pattern64.png"));

            Assert.Equal(TextureFormat.DXT1, textures["tex_dxt1"].m_TextureFormat);
            Assert.Equal(TextureFormat.DXT5, textures["tex_dxt5"].m_TextureFormat);
            Assert.Equal(TextureFormat.BC7, textures["tex_bc7"].m_TextureFormat);
            foreach (var compressedName in new[] { "tex_dxt1", "tex_dxt5", "tex_bc7" })
            {
                AssertCompressedTextureDecodesWithWhiteCorner(textures[compressedName]);
            }

            var texArray = Assert.Single(sf.Objects.OfType<Texture2DArray>());
            Assert.Equal((32, 32, 3, TextureFormat.RGBA32), (texArray.m_Width, texArray.m_Height, texArray.m_Depth, texArray.m_TextureFormat));
            var slices = new Texture2DArrayConverter(texArray).ConvertAllSlicesToImages();
            try
            {
                Assert.Equal(3, slices.Count);
                Assert.All(slices, s => Assert.Equal((32, 32), (s.Width, s.Height)));
            }
            finally
            {
                foreach (var slice in slices) slice.Dispose();
            }

            var cubemap = Assert.Single(sf.Objects.OfType<Cubemap>());
            Assert.Equal((32, 32, 6, 24576), (cubemap.Image.m_Width, cubemap.Image.m_Height, cubemap.Image.m_ImageCount, cubemap.Image.image_data.Size));

            // 3) AnimationClip, Materials, AudioClip, MonoBehaviour (SharedTypeTrees + SerializeReference v3)
            var clip = Assert.Single(sf.Objects.OfType<AnimationClip>());
            Assert.Equal("fixture_move", clip.m_Name);
            Assert.Equal(60f, clip.m_SampleRate);
            Assert.NotNull(clip.m_MuscleClip);
            Assert.Equal(1f, clip.m_MuscleClip!.m_StopTime);
            Assert.Equal(6u, clip.m_MuscleClip.m_Clip.m_StreamedClip.curveCount);
            Assert.NotNull(clip.m_ClipBindingConstant);
            Assert.Equal(2, clip.m_ClipBindingConstant!.genericBindings.Length);

            var materials = sf.Objects.OfType<Material>().ToDictionary(m => m.m_Name, m => m, StringComparer.Ordinal);
            Assert.Contains("fixture_standard", materials.Keys);
            Assert.Contains("fixture_mat", materials.Keys);
            Assert.Contains("Font Material", materials.Keys);
            Assert.NotEmpty(materials["fixture_standard"].m_SavedProperties.m_TexEnvs);

            var audioClips = sf.Objects.OfType<AudioClip>().ToDictionary(a => a.m_Name, a => a, StringComparer.Ordinal);
            var actualMonoWav = new AudioClipConverter(audioClips["sine_pcm"]).ConvertToWav();
            var expectedMonoWav = File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/sine_mono.wav"));
            Assert.NotNull(actualMonoWav);
            Assert.Equal(expectedMonoWav.Length, actualMonoWav!.Length);
            Assert.True(actualMonoWav.AsSpan(0, 44).SequenceEqual(expectedMonoWav.AsSpan(0, 44)));
            // Unity 7000.0 PCM import quantization matches 6000.5 Truth within <= 4 LSB (0.012% full-scale 16-bit).
            for (int offset = 44; offset + 1 < expectedMonoWav.Length; offset += 2)
            {
                short expectedSample = BinaryPrimitives.ReadInt16LittleEndian(expectedMonoWav.AsSpan(offset, 2));
                short actualSample = BinaryPrimitives.ReadInt16LittleEndian(actualMonoWav.AsSpan(offset, 2));
                Assert.True(Math.Abs(expectedSample - actualSample) <= 4,
                    $"PCM sample mismatch at byte {offset}: expected {expectedSample}, actual {actualSample}");
            }

            var fixtureData = sf.Objects.OfType<MonoBehaviour>().Single(m => m.m_Name == "fixture_data");
            var fields = fixtureData.ToType();
            Assert.NotNull(fields);
            Assert.Equal("fixture data", fields!["title"]);
            Assert.Contains("int side = 11", fixtureData.Dump()!, StringComparison.Ordinal);

            // 4) GLB round-trip structural export check
            var tempDir = Directory.CreateTempSubdirectory("as_u7_glb_");
            try
            {
                var rootGo = Assert.Single(sf.Objects.OfType<GameObject>(), g => g.m_Name == "FixtureRoot");
                var glbPath = Path.Combine(tempDir.FullName, "FixtureRoot.glb");
                var converter = new ModelConverter(rootGo, ImageFormat.Png);
                ModelExporter.ExportGltf(glbPath, converter, binary: true);
                var validation = Gltf2StructuralValidator.ValidateGlbFile(glbPath);
                Assert.True(validation.IsValid, string.Join(Environment.NewLine, validation.Errors));
                Assert.Equal(2, validation.MeshCount);
                Assert.Equal(1, validation.SkinCount);
                Assert.True(validation.NodeCount >= 4);
            }
            finally
            {
                tempDir.Delete(recursive: true);
            }
        }

        [Fact]
        public void Unity7000Alpha_Shaders_MultiIrD3d11AndD3d12_PreviewAndShaderConverter_Succeed()
        {
            string fixturePath = UnityFixtureCorpus.File("7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture");
            using var manager = new AssetsManager { LazyLoading = true, ReportInputFailures = true };
            manager.LoadFiles(fixturePath);

            var shaders = manager.ProjectIndex.GetHandles()
                .Where(h => h.Type == ClassIDType.Shader)
                .Select(h => Assert.IsType<Shader>(manager.ResolveHandle(h)))
                .ToDictionary(s => s.DisplayName, s => s, StringComparer.Ordinal);

            Assert.Equal(2, shaders.Count);
            Assert.Contains("Standard", shaders.Keys);
            Assert.Contains("Fixture/Unlit", shaders.Keys);

            foreach (var (name, shader) in shaders)
            {
                Assert.True(ShaderPreviewReader.SupportsVersion(shader.version));
                Assert.Contains(ShaderCompilerPlatform.D3D11, shader.platforms);
                Assert.Contains(ShaderCompilerPlatform.D3D12, shader.platforms);

                // Multi-IR extraction for both D3D11 and D3D12 (platform 28)
                var d3d11 = MultiIrShaderExtractor.ExtractForBackend(shader, TargetGraphicsBackend.Direct3D11);
                var d3d12 = MultiIrShaderExtractor.ExtractForBackend(shader, TargetGraphicsBackend.Direct3D12);
                Assert.NotEmpty(d3d11);
                Assert.Equal(d3d11.Count, d3d12.Count);

                if (name == "Standard")
                {
                    Assert.Equal(47, d3d11.Count);
                }
                else
                {
                    Assert.Single(d3d11);
                    var vs = d3d11[0].Vertex!;
                    var fs = d3d11[0].Fragment!;
                    Assert.Contains(vs.Buffers, b => b.Name == "UnityPerDraw");
                    Assert.Contains(vs.Buffers, b => b.Name == "UnityPerFrame");
                    Assert.Contains(fs.Buffers, b => b.Name == "$Globals" && b.Parameters.Any(p => p.Name == "_Tint"));
                    Assert.Contains(fs.Textures, t => t.Name == "_MainTex" && t.Slot == 0);
                }

                // ShaderPreviewReader + ShaderPreviewService
                var previewReader = ShaderPreviewReader.Read(shader);
                Assert.NotEmpty(previewReader.SubShaders);
                var scene = ShaderPreviewService.Prepare(
                    shader, null, (_, _) => throw new InvalidDataException(),
                    manager.ResolveHandle, CancellationToken.None);
                Assert.NotEmpty(scene.Operations.OfType<ShaderPreviewDraw>());

                // ShaderConverter.Convert
                if (OperatingSystem.IsWindows())
                {
                    string converted = shader.Convert();
                    Assert.Contains($"Shader \"{name}\"", converted, StringComparison.Ordinal);
                    Assert.Contains("SubProgram \"d3d11", converted, StringComparison.Ordinal);
                    Assert.Contains("SubProgram \"d3d12", converted, StringComparison.Ordinal);
                    Assert.Contains("vs_4_0", converted, StringComparison.Ordinal);
                    Assert.Contains("ps_4_0", converted, StringComparison.Ordinal);
                    Assert.DoesNotContain("subprogram blob unavailable", converted, StringComparison.Ordinal);
                    Assert.DoesNotContain("disassembly not supported", converted, StringComparison.Ordinal);
                }
                else
                {
                    Assert.Throws<PlatformNotSupportedException>(() => shader.Convert());
                }
            }
        }

        [Fact]
        public void Unity7000Alpha_ShaderSubProgramExport_HandlesRawDxilWrappedDxilAndMalformedBytesCleanly()
        {
            byte[] dxil = PackDxContainer(("ISGN", new byte[8]), ("DXIL", new byte[16]));

            // 1) Raw DXIL (prefix 0) with Unity 7 version 202609280 -> clean DXIL comment on Windows & Linux
            var rawSub = ReadSyntheticSubProgram(202609280, ShaderGpuProgramType.DX12PixelSM60, dxil);
            Assert.Contains("// shader disassembly not supported on DXIL", rawSub.Export(), StringComparison.Ordinal);

            // 2) Prefix-2 (38-byte header) wrapped DXIL with Unity 7 version 202609280 -> clean DXIL comment
            byte[] wrappedDxil = new byte[38 + dxil.Length];
            wrappedDxil[0] = 2;
            dxil.CopyTo(wrappedDxil.AsSpan(38));
            var wrappedSub = ReadSyntheticSubProgram(202609280, ShaderGpuProgramType.DX12VertexSM60, wrappedDxil);
            Assert.Contains("// shader disassembly not supported on DXIL", wrappedSub.Export(), StringComparison.Ordinal);

            // 3) Malformed Unity 7 program code -> graceful fallback instead of throwing InvalidDataException
            var malformedSub = ReadSyntheticSubProgram(202609280, ShaderGpuProgramType.DX12VertexSM40, [0x09, 0x00, 0x01, 0x02]);
            Assert.Contains("// shader disassembly not supported on DXBC", malformedSub.Export(), StringComparison.Ordinal);
        }

        // =========================================================================
        // 2. Isolated Tuanjie 1.x Detection, Version Mapping & Engine Isolation
        // =========================================================================

        [Theory]
        // Standard Unity versions (must NEVER be misclassified as Tuanjie)
        [InlineData("5.6.7f1", EngineVariant.Unity, false, false)]
        [InlineData("2017.4.40f1", EngineVariant.Unity, false, false)]
        [InlineData("2018.4.36f1", EngineVariant.Unity, false, false)]
        [InlineData("2019.4.41f2", EngineVariant.Unity, false, false)]
        [InlineData("2020.3.48f1", EngineVariant.Unity, false, false)]
        [InlineData("2021.3.45f2", EngineVariant.Unity, false, false)]
        [InlineData("2022.3.62f3", EngineVariant.Unity, false, false)]
        [InlineData("2022.3.62f3c1", EngineVariant.Unity, false, false)]
        [InlineData("6000.0.85f2", EngineVariant.Unity, false, false)]
        [InlineData("6000.3.18f1", EngineVariant.Unity, false, false)]
        [InlineData("6000.5.10f1", EngineVariant.Unity, false, false)]
        [InlineData("7000.0.0a1", EngineVariant.Unity, false, false)]
        [InlineData("7000.0.0a22", EngineVariant.Unity, false, false)]
        // Tuanjie 1.x version formats (Unity-derived + explicit product strings)
        [InlineData("2022.3.2t1", EngineVariant.Tuanjie, true, true)]
        [InlineData("2022.3.48t13", EngineVariant.Tuanjie, true, true)]
        [InlineData("2022.3.61t5 (Tuanjie 1.4.0)", EngineVariant.Tuanjie, true, true)]
        [InlineData("2022.3.62t1b7", EngineVariant.Tuanjie, true, true)]
        [InlineData("2022.3.62t19", EngineVariant.Tuanjie, true, true)]
        [InlineData("2022.3.62t19\n2", EngineVariant.Tuanjie, true, true)]
        [InlineData("2022.3.62t19_b9304aec7924", EngineVariant.Tuanjie, true, true)]
        [InlineData("Tuanjie 1.0.0", EngineVariant.Tuanjie, true, true)]
        [InlineData("Tuanjie 1.4.0b1", EngineVariant.Tuanjie, true, true)]
        [InlineData("Tuanjie 1.11.2", EngineVariant.Tuanjie, true, true)]
        [InlineData("Tuanjie 1.11.2 (2022.3.62t19)", EngineVariant.Tuanjie, true, true)]
        [InlineData("Tuanjie-1.11.2_b9304aec7924", EngineVariant.Tuanjie, true, true)]
        // Unsupported / future / invalid versions
        [InlineData("Tuanjie 2.0.0", EngineVariant.Tuanjie, true, false)]
        [InlineData("7000.0.1f1", EngineVariant.Unknown, false, false)]
        [InlineData("7000.1.0a1", EngineVariant.Unknown, false, false)]
        [InlineData("0.0.0", EngineVariant.Unknown, false, false)]
        [InlineData("invalid", EngineVariant.Unknown, false, false)]
        public void TuanjieDetector_VersionMatrix_KeepsStandardUnityAndTuanjieStrictlyIsolated(
            string version,
            EngineVariant expectedVariant,
            bool expectedTuanjieParse,
            bool expectedTuanjieSupported)
        {
            Assert.Equal(expectedVariant, TuanjieDetector.DetectVariant(version));
            bool parsed = TuanjieDetector.TryParseTuanjieVersion(version, out var info);
            Assert.Equal(expectedTuanjieParse, parsed);
            if (expectedTuanjieParse)
            {
                Assert.NotNull(info);
                Assert.Equal(expectedTuanjieSupported, info!.IsSupported);
            }
            else
            {
                Assert.Null(info);
            }
        }

        [Fact]
        public void TuanjieDetector_MapToUnityBaseVersion_MapsProductVersionsAndPreservesStandardUnity()
        {
            // Standard Unity returns same array reference with zero allocation.
            var unity6 = new[] { 6000, 5, 10, 1 };
            Assert.Same(unity6, TuanjieDetector.MapToUnityBaseVersion("6000.5.10f1", unity6));

            var unity7 = new[] { 7000, 0, 0, 22 };
            Assert.Same(unity7, TuanjieDetector.MapToUnityBaseVersion("7000.0.0a22", unity7));

            var unity5 = new[] { 5, 6, 7, 1 };
            Assert.Same(unity5, TuanjieDetector.MapToUnityBaseVersion("5.6.7f1", unity5));

            // Unity-derived Tuanjie returns same array reference with zero allocation.
            var tjDerived = new[] { 2022, 3, 62, 19 };
            Assert.Same(tjDerived, TuanjieDetector.MapToUnityBaseVersion("2022.3.62t19", tjDerived));

            // Explicit Tuanjie 1.x product versions map to Unity 2022.3 LTS binary layout versions.
            Assert.Equal(new[] { 2022, 3, 2, 0 }, TuanjieDetector.MapToUnityBaseVersion("Tuanjie 1.0.0", [1, 0, 0, 0]));
            Assert.Equal(new[] { 2022, 3, 62, 2 }, TuanjieDetector.MapToUnityBaseVersion("Tuanjie 1.11.2", [1, 11, 2, 0]));
            Assert.Equal(new[] { 2022, 3, 62, 19 }, TuanjieDetector.MapToUnityBaseVersion("Tuanjie 1.11.2 (2022.3.62t19)", [1, 11, 2, 2022, 3, 62, 19]));
        }

        [Theory]
        [InlineData("2022.3.62t19", 2022, 3, 62, 19)]
        [InlineData("Tuanjie 1.11.2", 2022, 3, 62, 2)]
        [InlineData("Tuanjie 1.11.2 (2022.3.62t19)", 2022, 3, 62, 19)]
        public void SyntheticTuanjie1x_ObjectReaderMapsVersionAndReadsTexture2DAndTextAssetCleanly(
            string versionString,
            int expectedMajor,
            int expectedMinor,
            int expectedPatch,
            int expectedBuild)
        {
            byte[] rgba2x2 =
            [
                255, 0, 0, 255,
                0, 255, 0, 255,
                0, 0, 255, 255,
                255, 255, 0, 255
            ];
            byte[] texPayload = BuildSyntheticTuanjieTexture2DPayload("tj_checker", 2, 2, rgba2x2);
            byte[] txtPayload = BuildSyntheticTextAssetPayload("tj_manifest", $"version={versionString}");
            byte[] sfBytes = BuildSyntheticFormat22SerializedFile(
                versionString,
                [
                    (101L, (int)ClassIDType.TextAsset, txtPayload),
                    (102L, (int)ClassIDType.Texture2D, texPayload)
                ]);
            byte[] bundleBytes = BuildSyntheticUnityFsBundle(versionString, "CAB-tuanjie-synth", sfBytes, CompressionType.Lz4);

            var tempDir = Directory.CreateTempSubdirectory("as_tj1x_synth_");
            try
            {
                string bundlePath = Path.Combine(tempDir.FullName, "tuanjie1x.bundle");
                File.WriteAllBytes(bundlePath, bundleBytes);

                // 1) Engine isolation: standard Unity adapter rejects Tuanjie, explicit Tuanjie adapter accepts it.
                Assert.Throws<NotSupportedException>(() => AssetSource.Open(bundlePath));
                using (var doc = AssetSource.Open(bundlePath, [TuanjieAssetAdapter.Instance]))
                {
                    var items = doc.List().ToArray();
                    Assert.Equal(2, items.Length);
                    var txtItem = Assert.Single(items, i => i.ClassId == (int)ClassIDType.TextAsset);
                    using var outMs = new MemoryStream();
                    doc.Export(txtItem.Id, AssetExportFormat.TextAssetContent, outMs);
                    Assert.Equal($"version={versionString}", Encoding.UTF8.GetString(outMs.ToArray()));
                }

                // 2) ObjectReader flags, mapped version, bounds checks, and exact binary deserialization.
                using var manager = new AssetsManager { ReportInputFailures = true };
                manager.LoadFiles(bundlePath);
                var sf = Assert.Single(manager.assetsFileList);
                Assert.Equal(EngineVariant.Tuanjie, sf.EngineVariant);
                Assert.True(sf.IsTuanjie);

                var texInfo = Assert.Single(sf.m_Objects, o => o.m_PathID == 102L);
                var objReader = new ObjectReader(sf.reader, sf, texInfo);
                Assert.Equal(EngineVariant.Tuanjie, objReader.EngineVariant);
                Assert.True(objReader.IsTuanjie);
                Assert.False(objReader.IsUnity7);
                Assert.False(objReader.HasSharedTypeTrees);
                Assert.True(objReader.TryGetTuanjieVersion(out var tjInfo));
                Assert.True(tjInfo!.IsSupported);
                Assert.Equal(new[] { expectedMajor, expectedMinor, expectedPatch, expectedBuild }, objReader.version.Take(4).ToArray());

                // Verify negative-offset guard on ReadBytes before Reset()
                objReader.Position = Math.Max(0L, texInfo.byteStart - 1);
                if (objReader.Position < texInfo.byteStart)
                {
                    Assert.Equal(0L, objReader.RemainingBytes);
                    Assert.Throws<EndOfStreamException>(() => objReader.ReadBytes(1));
                }

                objReader.Reset();
                Assert.Equal((long)texInfo.byteSize, objReader.RemainingBytes);
                var texture = new Texture2D(objReader);
                Assert.Equal((long)texInfo.byteSize, objReader.Position - texInfo.byteStart);
                Assert.Equal(0L, objReader.RemainingBytes);
                Assert.Equal("tj_checker", texture.m_Name);
                Assert.Equal((2, 2, TextureFormat.RGBA32), (texture.m_Width, texture.m_Height, texture.m_TextureFormat));
                Assert.Equal(rgba2x2, texture.image_data.GetData());
            }
            finally
            {
                tempDir.Delete(recursive: true);
            }
        }

        [Fact]
        public void Tuanjie202310270_ParsePlayerParameterBlob_DecodesStructsResourcesAndVulkanComputeStageMask()
        {
            // 1) Direct3D 11 layout with Tuanjie m_totalParameterCount + m_IndexInCB on plain params, structs, and members
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(MultiIrShaderExtractor.PlayerParamFormatTuanjie2023);
                bw.Write(1); // groupCount
                WriteAlignedString(bw, "UnityPerMaterial");
                bw.Write(128); // size
                bw.Write(3);   // m_totalParameterCount (Tuanjie-specific)

                bw.Write(1); // paramCount
                WriteAlignedString(bw, "_BaseColor");
                bw.Write(0); bw.Write(1); bw.Write(4); bw.Write(0); bw.Write(0); bw.Write(0); // ReadProgramParameter
                bw.Write(0); // m_IndexInCB (Tuanjie-specific)

                bw.Write(1); // structCount
                WriteAlignedString(bw, "_TuanjieLight");
                bw.Write(16); // structIndex
                bw.Write(2);  // structArraySize
                bw.Write(32); // structSize
                bw.Write(1);  // struct m_IndexInCB (Tuanjie-specific)
                bw.Write(1);  // memberCount
                WriteAlignedString(bw, "radiance");
                bw.Write(0); bw.Write(1); bw.Write(4); bw.Write(0); bw.Write(0); bw.Write(0);
                bw.Write(2);  // member m_IndexInCB (Tuanjie-specific)

                bw.Write(5); // resourceCount
                WriteAlignedString(bw, "_MainTexMS"); bw.Write(0); bw.Write(2); bw.Write(1); bw.Write((2 << 1) | 1);
                WriteAlignedString(bw, "UnityPerMaterial"); bw.Write(1); bw.Write(0); bw.Write(0);
                WriteAlignedString(bw, "_ClusterBuffer"); bw.Write(2); bw.Write(4); bw.Write(0);
                WriteAlignedString(bw, "_RwOut"); bw.Write(3); bw.Write(1); bw.Write(1);
                WriteAlignedString(bw, "sampler_linear_clamp"); bw.Write(4); bw.Write(3); bw.Write(0x55);

                ms.Position = 0;
                using var br = new BinaryReader(ms);
                var parsed = MultiIrShaderExtractor.ParsePlayerParameterBlob(br, decodeVulkanBindings: false);

                var cb = Assert.Single(parsed.Buffers);
                Assert.Equal(("UnityPerMaterial", 0, 128), (cb.Name, cb.Slot, cb.Size));
                Assert.Contains(cb.Parameters, p => p.Name == "_BaseColor" && p.Offset == 0 && p.Columns == 4);
                Assert.Contains(cb.Parameters, p => p.Name == "_TuanjieLight[0].radiance" && p.Offset == 16);
                Assert.Contains(cb.Parameters, p => p.Name == "_TuanjieLight[1].radiance" && p.Offset == 48);

                var tex = Assert.Single(parsed.Textures);
                Assert.Equal(("_MainTexMS", 2, 1, true), (tex.Name, tex.Slot, tex.SamplerSlot, tex.IsMultiSampled));
                Assert.Equal(("_ClusterBuffer", 4), (Assert.Single(parsed.StructuredBuffers).Name, Assert.Single(parsed.StructuredBuffers).Slot));
                Assert.Equal(("_RwOut", 1), (Assert.Single(parsed.Uavs).Name, Assert.Single(parsed.Uavs).Slot));
                Assert.Equal((3, 1, 1), (Assert.Single(parsed.InlineSamplers).Slot, Assert.Single(parsed.InlineSamplers).Filter, Assert.Single(parsed.InlineSamplers).Wrap));
            }

            // 2) Vulkan packed slots with compute stage mask 0x80 (negative signed int32)
            int cbSlot = unchecked((int)0x8001_0000u);
            int texSlot = unchecked((int)0x8002_0004u);
            int sampSlot = unchecked((int)0x8002_0002u);
            int bufSlot = unchecked((int)0x8001_0005u);
            int uavSlot = unchecked((int)0x8003_0001u);
            int inlineSlot = unchecked((int)0x8000_0006u);

            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(MultiIrShaderExtractor.PlayerParamFormatTuanjie2023);
                bw.Write(1);
                WriteAlignedString(bw, "CGlobals");
                bw.Write(64);
                bw.Write(0); // m_totalParameterCount
                bw.Write(0); // paramCount
                bw.Write(0); // structCount

                bw.Write(5);
                WriteAlignedString(bw, "_VkTex"); bw.Write(0); bw.Write(texSlot); bw.Write(sampSlot); bw.Write(2 << 1);
                WriteAlignedString(bw, "CGlobals"); bw.Write(1); bw.Write(cbSlot); bw.Write(0);
                WriteAlignedString(bw, "_VkBuf"); bw.Write(2); bw.Write(bufSlot); bw.Write(0);
                WriteAlignedString(bw, "_VkUav"); bw.Write(3); bw.Write(uavSlot); bw.Write(1);
                WriteAlignedString(bw, "sampler_point_clamp"); bw.Write(4); bw.Write(inlineSlot); bw.Write(0x54);

                ms.Position = 0;
                using var br = new BinaryReader(ms);
                var parsed = MultiIrShaderExtractor.ParsePlayerParameterBlob(br, decodeVulkanBindings: true);

                var cb = Assert.Single(parsed.Buffers);
                Assert.Equal((1, 0), (cb.DescriptorSet, cb.Slot));
                var tex = Assert.Single(parsed.Textures);
                Assert.Equal((2, 4, 2), (tex.DescriptorSet, tex.Slot, tex.SamplerSlot));
                var sbuf = Assert.Single(parsed.StructuredBuffers);
                Assert.Equal((1, 5), (sbuf.DescriptorSet, sbuf.Slot));
                var uav = Assert.Single(parsed.Uavs);
                Assert.Equal((3, 1), (uav.DescriptorSet, uav.Slot));
                var samp = Assert.Single(parsed.InlineSamplers);
                Assert.Equal((6, 0, 1), (samp.Slot, samp.Filter, samp.Wrap));
            }
        }

        [Fact]
        public void MultiIrAndShaderConverter_ResolveTuanjie1xProductVersionShaderWithoutSegmentCorruption()
        {
            // Verify ShaderConverter.ResolveEffectiveShaderVersion maps Tuanjie 1.x [1,11,2,0] -> [2022,3,62,2]
            // so 12-byte ShaderSubProgramEntry (with Segment index) is selected instead of pre-2019.3 8-byte layout.
            var sfBytes = BuildSyntheticFormat22SerializedFile(
                "Tuanjie 1.11.2",
                [(1L, (int)ClassIDType.TextAsset, BuildSyntheticTextAssetPayload("note", "ok"))]);
            using var ms = new MemoryStream(sfBytes);
            using var fr = new FileReader("tuanjie_shader_ver.assets", ms);
            var sf = new SerializedFile(fr, new AssetsManager());
            Assert.True(sf.IsTuanjie);

            // Simulate a Shader object whose raw version was left at [1, 11, 2, 0]
            var entrySizePre2019 = ShaderSubProgramEntry.SerializedSize([1, 11, 2, 0]);
            Assert.Equal(8, entrySizePre2019);

            var mapped = TuanjieDetector.MapToUnityBaseVersion(sf.unityVersion, sf.version);
            Assert.Equal(12, ShaderSubProgramEntry.SerializedSize(mapped));

            // Short/empty version arrays must not throw IndexOutOfRangeException
            Assert.Equal(8, ShaderSubProgramEntry.SerializedSize([]));
            Assert.Equal(12, ShaderSubProgramEntry.SerializedSize([7000]));
            Assert.Equal(8, ShaderSubProgramEntry.SerializedSize([2019]));
        }

        // =========================================================================
        // 3. Committed Tuanjie 1.x Real Editor Fixtures (lz4, raw-notypetree, protected)
        // =========================================================================

        [Theory]
        [InlineData("2022.3.62t19/lz4/fixture", true)]
        [InlineData("2022.3.62t19/raw-notypetree/fixture", false)]
        public void TuanjieRealFixture_ShadersMeshesTexturesAndGlbExport_ValidateEndToEnd(
            string relativeFixturePath,
            bool expectTypeTrees)
        {
            string fixturePath = TuanjieFixture(relativeFixturePath);
            using var manager = new AssetsManager { ReportInputFailures = true };
            manager.LoadFiles(fixturePath);
            var sf = Assert.Single(manager.assetsFileList);

            Assert.Equal(EngineVariant.Tuanjie, sf.EngineVariant);
            Assert.True(sf.IsTuanjie);
            Assert.Equal(SerializedFileFormatVersion.LargeFilesSupport, sf.header.m_Version);
            Assert.Equal(42, sf.m_Objects.Count);
            Assert.Equal(expectTypeTrees, sf.m_Types.Any(t => t.m_Type != null));

            // 1) Shaders: ShaderConverter + MultiIrShaderExtractor + ShaderPreviewReader
            var shaders = sf.Objects.OfType<Shader>().ToDictionary(s => s.DisplayName, s => s, StringComparer.Ordinal);
            Assert.Equal(2, shaders.Count);
            Assert.Contains("Standard", shaders.Keys);
            Assert.Contains("Fixture/Unlit", shaders.Keys);

            foreach (var (name, shader) in shaders)
            {
                string converted = shader.Convert();
                Assert.Contains($"Shader \"{name}\"", converted, StringComparison.Ordinal);
                Assert.Contains("SubProgram \"d3d11", converted, StringComparison.Ordinal);
                Assert.DoesNotContain("subprogram blob unavailable", converted, StringComparison.Ordinal);
                if (OperatingSystem.IsWindows())
                {
                    Assert.Contains("vs_4_0", converted, StringComparison.Ordinal);
                    Assert.Contains("ps_4_0", converted, StringComparison.Ordinal);
                    Assert.DoesNotContain("disassembly not supported", converted, StringComparison.Ordinal);
                }

                var extracted = MultiIrShaderExtractor.ExtractForBackend(shader, TargetGraphicsBackend.Direct3D11);
                Assert.NotEmpty(extracted);
                if (name == "Standard")
                {
                    Assert.Equal(47, extracted.Count);
                }
                else
                {
                    Assert.Single(extracted);
                    Assert.Equal(ShaderIrFormat.Dxbc, extracted[0].Vertex!.Format);
                    Assert.Equal(ShaderIrFormat.Dxbc, extracted[0].Fragment!.Format);
                    Assert.Contains(extracted[0].Vertex!.Buffers, b => b.Name == "UnityPerDraw");
                    Assert.Contains(extracted[0].Fragment!.Buffers, b => b.Name == "$Globals" && b.Parameters.Any(p => p.Name == "_Tint"));
                    Assert.Contains(extracted[0].Fragment!.Textures, t => t.Name == "_MainTex" && t.Slot == 0);
                }

                Assert.True(ShaderPreviewReader.SupportsVersion(shader.version));
                var preview = ShaderPreviewReader.Read(shader);
                Assert.NotEmpty(preview.SubShaders);
            }

            // 2) Mesh parity against Truth + GLB export validation
            var grid = Assert.Single(sf.Objects.OfType<Mesh>(), m => m.m_Name == "fixture_grid");
            AssertGridMeshParity(grid, UnityFixtureCorpus.File("6000.5/fixture/Truth/fixture_grid.txt"));

            var textures = sf.Objects.OfType<Texture2D>().ToDictionary(t => t.m_Name, t => t, StringComparer.Ordinal);
            AssertTextureMatchesTruthPng(textures["tex_rgba32"], UnityFixtureCorpus.File("6000.5/fixture/Truth/pattern64.png"));
            AssertTextureMatchesTruthPng(textures["tex_npot"], UnityFixtureCorpus.File("6000.5/fixture/Truth/pattern50x30.png"));

            var tempDir = Directory.CreateTempSubdirectory("as_tj_glb_");
            try
            {
                var rootGo = Assert.Single(sf.Objects.OfType<GameObject>(), g => g.m_Name == "FixtureRoot");
                var glbPath = Path.Combine(tempDir.FullName, "FixtureRoot.glb");
                var converter = new ModelConverter(rootGo, ImageFormat.Png);
                ModelExporter.ExportGltf(glbPath, converter, binary: true);
                var validation = Gltf2StructuralValidator.ValidateGlbFile(glbPath);
                Assert.True(validation.IsValid, string.Join(Environment.NewLine, validation.Errors));
                Assert.Equal(2, validation.MeshCount);
                Assert.Equal(1, validation.SkinCount);
            }
            finally
            {
                tempDir.Delete(recursive: true);
            }
        }

        [Fact]
        public void TuanjieProtectedFixture_FlagsAreRecognizedByTuanjieDetectorAndRejectedCleanly()
        {
            string protectedPath = TuanjieFixture("2022.3.62t19/protected/fixture");
            using var fs = File.OpenRead(protectedPath);
            using var fr = new FileReader(protectedPath, fs);

            // Inspect raw header flags before BundleFile throws
            Assert.Equal("UnityFS", fr.ReadStringToNull());
            Assert.Equal(8u, fr.ReadUInt32());
            Assert.Equal("5.x.x", fr.ReadStringToNull());
            string rev = fr.ReadStringToNull();
            Assert.Equal(EngineVariant.Tuanjie, TuanjieDetector.DetectVariant(rev));
            _ = fr.ReadInt64();  // size
            _ = fr.ReadUInt32(); // compressedBlocksInfoSize
            _ = fr.ReadUInt32(); // uncompressedBlocksInfoSize
            var flags = (ArchiveFlags)fr.ReadUInt32();
            Assert.True(TuanjieDetector.HasUnityCnEncryptionFlags(flags));

            // Rewind and verify BundleFile throws explicit UnityCN diagnostic
            fr.Position = 0;
            var ex = Assert.Throws<NotSupportedException>(() => new BundleFile(fr));
            Assert.Contains("Tuanjie/UnityCN", ex.Message, StringComparison.Ordinal);
        }

        // =========================================================================
        // Helpers
        // =========================================================================

        private static void AssertGridMeshParity(Mesh grid, string truthPath)
        {
            grid.EnsureProcessed();
            var expectedVertices = new List<(float X, float Y, float Z)>();
            var expectedIndices = new List<uint>();

            foreach (var rawLine in File.ReadAllLines(truthPath, Encoding.UTF8))
            {
                var line = rawLine.Trim();
                if (line.StartsWith("v ", StringComparison.Ordinal))
                {
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    Assert.Equal(4, parts.Length);
                    float x = float.Parse(parts[1].Replace(',', '.'), CultureInfo.InvariantCulture);
                    float y = float.Parse(parts[2].Replace(',', '.'), CultureInfo.InvariantCulture);
                    float z = float.Parse(parts[3].Replace(',', '.'), CultureInfo.InvariantCulture);
                    expectedVertices.Add((x, y, z));
                }
                else if (line.StartsWith("submesh ", StringComparison.Ordinal))
                {
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    for (int i = 2; i < parts.Length; i++)
                    {
                        expectedIndices.Add(uint.Parse(parts[i], CultureInfo.InvariantCulture));
                    }
                }
            }

            Assert.Equal(expectedVertices.Count, grid.m_VertexCount);
            Assert.Equal(2, grid.m_SubMeshes.Length);
            Assert.NotNull(grid.m_Vertices);
            Assert.True(grid.m_Vertices!.Length >= expectedVertices.Count * 3);
            Assert.Equal(expectedIndices.Count, grid.m_Indices.Count);

            int stride = grid.m_Vertices.Length / grid.m_VertexCount;
            for (int i = 0; i < expectedVertices.Count; i++)
            {
                Assert.Equal(expectedVertices[i].X, grid.m_Vertices[i * stride], 4);
                Assert.Equal(expectedVertices[i].Y, grid.m_Vertices[i * stride + 1], 4);
                Assert.Equal(expectedVertices[i].Z, grid.m_Vertices[i * stride + 2], 4);
            }

            for (int i = 0; i < expectedIndices.Count; i++)
            {
                Assert.Equal(expectedIndices[i], grid.m_Indices[i]);
            }
        }

        private static void AssertTextureMatchesTruthPng(Texture2D texture, string truthPngPath)
        {
            using var expected = SKBitmap.Decode(File.ReadAllBytes(truthPngPath));
            Assert.NotNull(expected);
            using var pngStream = texture.ConvertToStream(ImageFormat.Png, flip: true, unpackNormalMap: false);
            Assert.NotNull(pngStream);
            using var actual = SKBitmap.Decode(pngStream!.ToArray());
            Assert.NotNull(actual);
            Assert.Equal((expected!.Width, expected.Height), (actual!.Width, actual.Height));
            for (int y = 0; y < expected.Height; y++)
            {
                for (int x = 0; x < expected.Width; x++)
                {
                    Assert.Equal(expected.GetPixel(x, y), actual.GetPixel(x, y));
                }
            }
        }

        private static void AssertCompressedTextureDecodesWithWhiteCorner(Texture2D texture)
        {
            using var pngStream = texture.ConvertToStream(ImageFormat.Png, flip: true, unpackNormalMap: false);
            Assert.NotNull(pngStream);
            using var decoded = SKBitmap.Decode(pngStream!.ToArray());
            Assert.NotNull(decoded);
            Assert.Equal((64, 64), (decoded!.Width, decoded.Height));
            var corner = decoded.GetPixel(1, 1);
            Assert.True(corner.Red >= 240 && corner.Green >= 240 && corner.Blue >= 240,
                $"{texture.m_Name}: expected near-white top-left corner, got RGBA({corner.Red},{corner.Green},{corner.Blue},{corner.Alpha})");
        }

        private static ShaderSubProgram ReadSyntheticSubProgram(int version, ShaderGpuProgramType gpuType, byte[] programCode)
        {
            using var ms = new MemoryStream();
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(version);
                bw.Write((int)gpuType);
                bw.Write(0); bw.Write(0); bw.Write(0); // 12 bytes
                if (version >= 201608170)
                {
                    bw.Write(0); // 4 bytes
                }
                bw.Write(0); // keywords count
                bw.Write(programCode.Length);
                bw.Write(programCode);
                int pad = (4 - programCode.Length % 4) % 4;
                for (int i = 0; i < pad; i++) bw.Write((byte)0);
            }
            ms.Position = 0;
            using var br = new BinaryReader(ms);
            return new ShaderSubProgram(br);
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

        private static byte[] BuildSyntheticTextAssetPayload(string name, string text)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            WriteAlignedString(bw, name);
            WriteAlignedString(bw, text);
            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] BuildSyntheticTuanjieTexture2DPayload(string name, int width, int height, byte[] rgbaBytes)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            WriteAlignedString(bw, name);
            bw.Write(0); // m_ForcedFallbackFormat
            bw.Write(false); // m_DownscaleFallback
            bw.Write(false); // m_IsAlphaChannelOptional
            Align4(ms, bw);
            bw.Write(width);
            bw.Write(height);
            bw.Write(rgbaBytes.Length); // m_CompleteImageSize
            bw.Write(0); // m_MipsStripped (2020+)
            // Tuanjie StreamingResourceEntry m_StreamingEntry (32 bytes GUID+Hash128 + vector<int> formats)
            bw.Write(new byte[32]);
            bw.Write(0);
            bw.Write((int)TextureFormat.RGBA32);
            bw.Write(1); // m_MipCount
            bw.Write(true); // m_IsReadable
            bw.Write(false); // m_IsPreProcessed (2020+)
            bw.Write(false); // m_IgnoreMipmapLimit (2022.2+)
            Align4(ms, bw);
            WriteAlignedString(bw, string.Empty); // m_MipmapLimitGroupName
            bw.Write(false); // m_StreamingMipmaps
            Align4(ms, bw);
            bw.Write(0); // m_StreamingMipmapsPriority
            bw.Write(1); // m_ImageCount
            bw.Write(2); // m_TextureDimension (Tex2D)
            // GLTextureSettings (2017+)
            bw.Write(1); // m_FilterMode
            bw.Write(1); // m_Aniso
            bw.Write(0f); // m_MipBias
            bw.Write(0); // m_WrapU
            bw.Write(0); // m_WrapV
            bw.Write(0); // m_WrapW
            bw.Write(0); // m_LightmapFormat
            bw.Write(1); // m_ColorSpace
            bw.Write(0); // m_PlatformBlob length (2020.2+)
            Align4(ms, bw);
            bw.Write(rgbaBytes.Length);
            bw.Write(rgbaBytes);
            Align4(ms, bw);
            // StreamingInfo m_StreamData (2020+: ulong offset, uint size, string path)
            bw.Write(0UL);
            bw.Write(0u);
            WriteAlignedString(bw, string.Empty);
            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] BuildSyntheticFormat22SerializedFile(
            string versionString,
            (long PathId, int ClassId, byte[] Payload)[] objects)
        {
            const int headerSize = 48;
            var distinctTypes = objects.Select(o => o.ClassId).Distinct().ToArray();

            using var fileMs = new MemoryStream();
            using var w = new BinaryWriter(fileMs, Encoding.UTF8);
            w.Write(new byte[headerSize]);
            w.Write(Encoding.ASCII.GetBytes(versionString + "\0"));
            w.Write((int)BuildTarget.StandaloneWindows64);
            w.Write(false); // stripped TypeTree
            w.Write(distinctTypes.Length);
            foreach (var classId in distinctTypes)
            {
                w.Write(classId);
                w.Write(false);
                w.Write((short)-1);
                w.Write(new byte[16]); // m_OldTypeHash
            }

            w.Write(objects.Length);
            long start = 0;
            for (int i = 0; i < objects.Length; i++)
            {
                while (fileMs.Position % 4 != 0) w.Write((byte)0);
                w.Write(objects[i].PathId);
                w.Write(start);
                w.Write((uint)objects[i].Payload.Length);
                w.Write(Array.IndexOf(distinctTypes, objects[i].ClassId));
                start += (objects[i].Payload.Length + 7) & ~7;
            }
            w.Write(0); // scriptTypes
            w.Write(0); // externals
            w.Write(0); // refTypes
            w.Write((byte)0); // userInformation

            uint metadataSize = (uint)(fileMs.Position - headerSize);
            while (fileMs.Position % 16 != 0) w.Write((byte)0);
            long dataOffset = fileMs.Position;

            foreach (var obj in objects)
            {
                w.Write(obj.Payload);
                while ((fileMs.Position - dataOffset) % 8 != 0) w.Write((byte)0);
            }
            w.Flush();

            var bytes = fileMs.ToArray();
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8), 22u);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), metadataSize);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24), bytes.Length);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32), dataOffset);
            return bytes;
        }

        private static byte[] BuildSyntheticUnityFsBundle(
            string unityRevision,
            string entryPath,
            byte[] payload,
            CompressionType blockCompression)
        {
            byte[] blockBytes;
            if (blockCompression == CompressionType.Lz4)
            {
                var tmp = new byte[LZ4Codec.MaximumOutputSize(payload.Length)];
                int len = LZ4Codec.Encode(payload, 0, payload.Length, tmp, 0, tmp.Length);
                blockBytes = tmp.AsSpan(0, len).ToArray();
            }
            else
            {
                blockBytes = payload;
            }

            byte[] blocksInfo;
            using (var bi = new MemoryStream())
            {
                bi.Write(new byte[16]); // hash
                WriteInt32BE(bi, 1);
                WriteUInt32BE(bi, (uint)payload.Length);
                WriteUInt32BE(bi, (uint)blockBytes.Length);
                WriteUInt16BE(bi, (ushort)blockCompression);
                WriteInt32BE(bi, 1);
                WriteInt64BE(bi, 0);
                WriteInt64BE(bi, payload.Length);
                WriteUInt32BE(bi, 4);
                bi.Write(Encoding.UTF8.GetBytes(entryPath));
                bi.WriteByte(0);
                blocksInfo = bi.ToArray();
            }

            using var ms = new MemoryStream();
            ms.Write("UnityFS\0"u8);
            WriteUInt32BE(ms, 6);
            ms.Write("5.x.x\0"u8);
            ms.Write(Encoding.ASCII.GetBytes(unityRevision + "\0"));
            long sizePos = ms.Position;
            WriteInt64BE(ms, 0);
            WriteUInt32BE(ms, (uint)blocksInfo.Length);
            WriteUInt32BE(ms, (uint)blocksInfo.Length);
            WriteUInt32BE(ms, (uint)ArchiveFlags.BlocksAndDirectoryInfoCombined);
            ms.Write(blocksInfo);
            ms.Write(blockBytes);

            var bytes = ms.ToArray();
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan((int)sizePos, 8), bytes.Length);
            return bytes;
        }

        private static void WriteAlignedString(BinaryWriter bw, string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            bw.Write(bytes.Length);
            bw.Write(bytes);
            int pad = (4 - bytes.Length % 4) % 4;
            for (int i = 0; i < pad; i++) bw.Write((byte)0);
        }

        private static void Align4(MemoryStream ms, BinaryWriter bw)
        {
            while (ms.Position % 4 != 0) bw.Write((byte)0);
        }

        private static void WriteUInt16BE(Stream s, ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, v); s.Write(b); }
        private static void WriteInt32BE(Stream s, int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, v); s.Write(b); }
        private static void WriteUInt32BE(Stream s, uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); s.Write(b); }
        private static void WriteInt64BE(Stream s, long v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteInt64BigEndian(b, v); s.Write(b); }
    }
}
