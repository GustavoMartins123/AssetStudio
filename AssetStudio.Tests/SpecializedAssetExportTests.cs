using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AssetStudio;
using AssetStudio.SpecializedExport;
using Xunit;

namespace AssetStudio.Tests
{
    public sealed class SpecializedAssetExportTests
    {
        private static string FindUnityFixture(params string[] relativeParts)
        {
            string? dir = AppContext.BaseDirectory;
            for (int depth = 0; depth < 10 && !string.IsNullOrEmpty(dir); depth++)
            {
                string candidate = Path.Combine(new[] { dir, "AssetStudio.Tests", "Fixtures", "Unity" }.Concat(relativeParts).ToArray());
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                candidate = Path.Combine(new[] { dir, "Fixtures", "Unity" }.Concat(relativeParts).ToArray());
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                dir = Path.GetDirectoryName(dir);
            }

            throw new FileNotFoundException($"Could not locate Unity fixture: {Path.Combine(relativeParts)}");
        }

        private static string CreateTempDirectory()
        {
            string path = Path.Combine(Path.GetTempPath(), "AssetStudio_SpecializedExport_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }

        [Fact]
        public void TextureExport_RealHdrFixture_PreservesHdrExrAndRadiance_AndEmitsLossesOnLdr()
        {
            string fixturePath = FindUnityFixture("2022.3", "StandaloneWindows64", "hdr-terrain");
            string tempDir = CreateTempDirectory();
            try
            {
                var manager = new AssetsManager();
                manager.LoadFiles(fixturePath);
                var hdrTextures = manager.assetsFileList
                    .SelectMany(f => f.Objects)
                    .OfType<Texture2D>()
                    .Where(t => HdrTextureExporter.IsHdrFormat(t.m_TextureFormat))
                    .ToList();

                Assert.NotEmpty(hdrTextures);
                var hdrTex = hdrTextures[0];

                // 1. Auto decoded -> EXR preserving HDR float range
                var exrResult = AdvancedTextureExporter.Export(hdrTex, Path.Combine(tempDir, "exr"), "hdr_auto");
                Assert.True(exrResult.Success, exrResult.ErrorMessage);
                Assert.EndsWith(".exr", exrResult.PrimaryOutputPath, StringComparison.OrdinalIgnoreCase);
                Assert.True(File.Exists(exrResult.PrimaryOutputPath));
                Assert.NotNull(exrResult.MetadataPath);
                Assert.True(File.Exists(exrResult.MetadataPath!));
                Assert.True(exrResult.Metadata.IsHdr);
                Assert.Equal(hdrTex.m_Width, exrResult.Metadata.Width);
                Assert.Equal(hdrTex.m_Height, exrResult.Metadata.Height);
                Assert.DoesNotContain(exrResult.LossEntries, e => e.Code == "HDR_RANGE_DROPPED");

                using (var fs = File.OpenRead(exrResult.PrimaryOutputPath))
                {
                    Assert.True(HdrTextureExporter.TryReadExrForValidation(fs, out int w, out int h, out float[] floats));
                    Assert.Equal(hdrTex.m_Width, w);
                    Assert.Equal(hdrTex.m_Height, h);
                    Assert.Equal(w * h * 4, floats.Length);
                }

                // 2. Radiance HDR (.hdr) export + validation
                var rgbeResult = AdvancedTextureExporter.Export(
                    hdrTex,
                    Path.Combine(tempDir, "rgbe"),
                    "hdr_rgbe",
                    new TextureExportOptions { TargetFormat = TextureTargetFormat.RadianceHdr });
                Assert.True(rgbeResult.Success, rgbeResult.ErrorMessage);
                Assert.EndsWith(".hdr", rgbeResult.PrimaryOutputPath, StringComparison.OrdinalIgnoreCase);
                Assert.Contains(rgbeResult.LossEntries, e => e.Code == "RGBE_SHARED_EXPONENT_QUANTIZATION");
                using (var fs = File.OpenRead(rgbeResult.PrimaryOutputPath))
                {
                    Assert.True(AdvancedTextureExporter.TryReadRadianceHdrForValidation(fs, out int w, out int h, out float[] rgb));
                    Assert.Equal(hdrTex.m_Width, w);
                    Assert.Equal(hdrTex.m_Height, h);
                    Assert.Equal(w * h * 3, rgb.Length);
                }

                // 3. Forced LDR JPEG -> explicit HDR_RANGE_DROPPED and LOSSY_COMPRESSION losses
                var jpgResult = AdvancedTextureExporter.Export(
                    hdrTex,
                    Path.Combine(tempDir, "jpg"),
                    "hdr_jpg",
                    new TextureExportOptions { TargetFormat = TextureTargetFormat.Jpeg });
                Assert.True(jpgResult.Success, jpgResult.ErrorMessage);
                Assert.Contains(jpgResult.LossEntries, e => e.Code == "HDR_RANGE_DROPPED" && e.Severity == ExportLossSeverity.Loss);
                Assert.Contains(jpgResult.LossEntries, e => e.Code == "LOSSY_COMPRESSION");

                // 4. Raw payload mode -> exact byte match + deterministic JSON container metadata
                var rawDir1 = Path.Combine(tempDir, "raw1");
                var rawDir2 = Path.Combine(tempDir, "raw2");
                var rawOpts = new TextureExportOptions { Mode = TextureExportMode.RawPayload };
                var raw1 = AdvancedTextureExporter.Export(hdrTex, rawDir1, "hdr_raw", rawOpts);
                var raw2 = AdvancedTextureExporter.Export(hdrTex, rawDir2, "hdr_raw", rawOpts);
                Assert.True(raw1.Success, raw1.ErrorMessage);
                Assert.True(raw2.Success, raw2.ErrorMessage);
                Assert.Empty(raw1.LossEntries);

                byte[] expectedRaw = hdrTex.image_data.GetData();
                byte[] exportedRaw = File.ReadAllBytes(raw1.PrimaryOutputPath);
                Assert.Equal(expectedRaw, exportedRaw);
                Assert.False(string.IsNullOrWhiteSpace(raw1.Metadata.RawPayloadSha256));
                Assert.Equal(File.ReadAllText(raw1.MetadataPath!), File.ReadAllText(raw2.MetadataPath!));
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void TextureExport_SyntheticMultiMipRgbaFloat_ReportsMipAndAlphaLossesAccurately()
        {
            string tempDir = CreateTempDirectory();
            try
            {
                // 4x4 + 2x2 + 1x1 RGBAFloat (16 bytes/pixel): 256 + 64 + 16 = 336 bytes
                var rawBytes = new byte[336];
                for (int i = 0; i < 16; i++)
                {
                    int off = i * 16;
                    BinaryPrimitives.WriteSingleLittleEndian(rawBytes.AsSpan(off, 4), 2.5f);   // R > 1.0 HDR
                    BinaryPrimitives.WriteSingleLittleEndian(rawBytes.AsSpan(off + 4, 4), 1.25f);
                    BinaryPrimitives.WriteSingleLittleEndian(rawBytes.AsSpan(off + 8, 4), 0.5f);
                    BinaryPrimitives.WriteSingleLittleEndian(rawBytes.AsSpan(off + 12, 4), 0.75f); // Alpha
                }

                var tex = CreateSyntheticTexture2D("SynthHdrMip", 4, 4, TextureFormat.RGBAFloat, mipCount: 3, colorSpace: 1, rawBytes);

                // Single-mip PNG export: drops HDR, drops mips
                var singlePng = AdvancedTextureExporter.Export(
                    tex,
                    Path.Combine(tempDir, "png"),
                    "synth_png",
                    new TextureExportOptions { TargetFormat = TextureTargetFormat.Png, ExportAllMipLevels = false });
                Assert.True(singlePng.Success, singlePng.ErrorMessage);
                Assert.Contains(singlePng.LossEntries, e => e.Code == "HDR_RANGE_DROPPED");
                Assert.Contains(singlePng.LossEntries, e => e.Code == "MIPMAPS_DROPPED");
                Assert.DoesNotContain(singlePng.LossEntries, e => e.Code == "ALPHA_CHANNEL_DROPPED");
                Assert.Equal("Linear", singlePng.Metadata.ColorSpace);
                Assert.Equal("RGBA", singlePng.Metadata.ChannelLayout);
                Assert.Equal(3, singlePng.Metadata.AvailableMipCount);

                // All-mip EXR Float32 export: zero losses!
                var allExr = AdvancedTextureExporter.Export(
                    tex,
                    Path.Combine(tempDir, "exr_all"),
                    "synth_exr",
                    new TextureExportOptions { TargetFormat = TextureTargetFormat.ExrFloat32, ExportAllMipLevels = true });
                Assert.True(allExr.Success, allExr.ErrorMessage);
                Assert.Empty(allExr.LossEntries);
                Assert.Equal(3, allExr.OutputFilePaths.Count(p => p.EndsWith(".exr", StringComparison.OrdinalIgnoreCase)));

                // Radiance HDR on RGBAFloat: drops alpha
                var hdrOut = AdvancedTextureExporter.Export(
                    tex,
                    Path.Combine(tempDir, "hdr"),
                    "synth_hdr",
                    new TextureExportOptions { TargetFormat = TextureTargetFormat.RadianceHdr });
                Assert.True(hdrOut.Success, hdrOut.ErrorMessage);
                Assert.Contains(hdrOut.LossEntries, e => e.Code == "ALPHA_CHANNEL_DROPPED");
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void SpriteAtlasExport_RealSpritesFixture_ProducesDeterministicStructuredJson()
        {
            string fixturePath = FindUnityFixture("2022.3", "StandaloneWindows64", "sprites");
            var manager = new AssetsManager();
            manager.LoadFiles(fixturePath);

            var atlases = manager.assetsFileList.SelectMany(f => f.Objects).OfType<SpriteAtlas>().ToList();
            var sprites = manager.assetsFileList.SelectMany(f => f.Objects).OfType<Sprite>().ToList();
            Assert.NotEmpty(atlases);
            Assert.NotEmpty(sprites);

            var atlas = atlases[0];
            var doc1 = SpriteAtlasStructuredExporter.ExtractAtlas(atlas);
            var doc2 = SpriteAtlasStructuredExporter.ExtractAtlas(atlas);
            string json1 = SpriteAtlasStructuredExporter.SerializeToJson(doc1);
            string json2 = SpriteAtlasStructuredExporter.SerializeToJson(doc2);

            Assert.Equal(json1, json2);
            Assert.Equal(atlas.m_Name, doc1.AtlasName);
            Assert.NotEmpty(doc1.Sprites);
            Assert.NotEmpty(doc1.AtlasTextures);

            // Verify sprites are deterministically sorted and carry rich metadata
            for (int i = 1; i < doc1.Sprites.Count; i++)
            {
                int cmp = string.CompareOrdinal(doc1.Sprites[i - 1].Name, doc1.Sprites[i].Name);
                Assert.True(cmp <= 0);
            }

            foreach (var sp in doc1.Sprites)
            {
                Assert.True(sp.Rect.Width > 0f && sp.Rect.Height > 0f);
                Assert.True(sp.PixelsPerUnit > 0f);
                Assert.NotNull(sp.TextureReference);
            }

            using var parsed = JsonDocument.Parse(json1);
            Assert.Equal(1, parsed.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.True(parsed.RootElement.GetProperty("sprites").GetArrayLength() > 0);
        }

        [Fact]
        public void AudioExport_RealFixtureAndSyntheticLoopFsb5_PreservesChannelsRateDurationAndWavSmpl()
        {
            string tempDir = CreateTempDirectory();
            try
            {
                // 1. Real Unity fixture AudioClips
                string fixturePath = FindUnityFixture("2022.3", "fixture", "StandaloneWindows64", "lz4", "fixture");
                var manager = new AssetsManager();
                manager.LoadFiles(fixturePath);
                var realClips = manager.assetsFileList.SelectMany(f => f.Objects).OfType<AudioClip>().ToList();
                Assert.NotEmpty(realClips);

                var realClip = realClips[0];
                var realRes = AudioMetadataExporter.Export(realClip, Path.Combine(tempDir, "real"));
                Assert.True(realRes.Success, realRes.ErrorMessage);
                Assert.True(File.Exists(realRes.PrimaryOutputPath));
                Assert.True(File.Exists(realRes.MetadataPath!));
                Assert.True(realRes.Metadata.Channels > 0);
                Assert.True(realRes.Metadata.SampleRate > 0);
                Assert.True(realRes.Metadata.DurationSeconds > 0d);

                // 2. Synthetic FSB5 PCM16 stereo with LOOP chunk (type 3) -> WAV with injected RIFF smpl chunk
                byte[] fsbLoopBytes = BuildSyntheticFsb5Pcm16(
                    channels: 2,
                    sampleRate: 44100,
                    sampleCount: 4410,
                    loopStart: 1000,
                    loopEnd: 4000);
                var synthLoopClip = CreateSyntheticAudioClip("LoopTrack", channels: 2, frequency: 44100, bitsPerSample: 16, length: 0.1f, AudioCompressionFormat.PCM, fsbLoopBytes);

                var loopRes1 = AudioMetadataExporter.Export(synthLoopClip, Path.Combine(tempDir, "loop1"), "loop_track");
                var loopRes2 = AudioMetadataExporter.Export(synthLoopClip, Path.Combine(tempDir, "loop2"), "loop_track");
                Assert.True(loopRes1.Success, loopRes1.ErrorMessage);
                Assert.EndsWith(".wav", loopRes1.PrimaryOutputPath, StringComparison.OrdinalIgnoreCase);
                Assert.True(loopRes1.Metadata.IsLooping);
                Assert.Equal(1000u, loopRes1.Metadata.LoopStartSample);
                Assert.Equal(4000u, loopRes1.Metadata.LoopEndSample);
                Assert.True(loopRes1.Metadata.WavSmplChunkWritten);

                byte[] wavBytes = File.ReadAllBytes(loopRes1.PrimaryOutputPath);
                Assert.Equal(wavBytes, File.ReadAllBytes(loopRes2.PrimaryOutputPath));
                Assert.Equal(File.ReadAllText(loopRes1.MetadataPath!), File.ReadAllText(loopRes2.MetadataPath!));

                Assert.True(AudioMetadataExporter.TryInspectWav(wavBytes, out var wavInfo));
                Assert.Equal(2, wavInfo.Channels);
                Assert.Equal(44100, wavInfo.SampleRate);
                Assert.Equal(16, wavInfo.BitsPerSample);
                Assert.Equal(4410L, wavInfo.SampleCount);
                Assert.True(wavInfo.HasSmplChunk);
                Assert.Equal(1000u, wavInfo.LoopStartSample);
                Assert.Equal(4000u, wavInfo.LoopEndSample);

                // 3. Synthetic unsupported codec with loop override -> raw payload + explicit losses
                var rawUnsupported = CreateSyntheticAudioClip("UnsupportedTrack", 2, 48000, 16, 1.0f, AudioCompressionFormat.AAC, new byte[] { 0x00, 0x01, 0x02, 0x03 });
                var unsupRes = AudioMetadataExporter.Export(
                    rawUnsupported,
                    Path.Combine(tempDir, "unsup"),
                    "unsup",
                    new AudioExportOptions { LoopOverride = new AudioLoopOverride(true, 500, 24000) });
                Assert.True(unsupRes.Success, unsupRes.ErrorMessage);
                Assert.Contains(unsupRes.LossEntries, e => e.Code == "UNSUPPORTED_DECODE_CODEC");
                Assert.Contains(unsupRes.LossEntries, e => e.Code == "LOOP_METADATA_SIDECAR_ONLY");
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void Animation2DExport_SyntheticSpriteSwapAndTransformClip_AndRealFixtureClip_AreDeterministic()
        {
            // 1. Synthetic 2D animation clip with sprite swap curve, transform curves, property curve, and AnimatorController m_TOS
            var spriteA = CreateSyntheticSprite("Hero_Idle_0", pathId: 101, 0f, 0f, 32f, 32f);
            var spriteB = CreateSyntheticSprite("Hero_Idle_1", pathId: 102, 32f, 0f, 32f, 32f);
            var fakeFile = CreateSyntheticSerializedFile(new Object[] { spriteA, spriteB });

            var clip = (AnimationClip)RuntimeHelpers.GetUninitializedObject(typeof(AnimationClip));
            clip.m_Name = "Hero_Idle";
            clip.m_PathID = 5001;
            clip.assetsFile = fakeFile;
            clip.m_SampleRate = 12f;
            clip.m_WrapMode = 2;
            clip.m_Legacy = false;

            clip.m_PPtrCurves = new[]
            {
                new PPtrCurve
                {
                    path = "path_123456",
                    attribute = "m_Sprite",
                    classID = (int)ClassIDType.SpriteRenderer,
                    curve = new[]
                    {
                        new PPtrKeyframe(0.0f, new PPtr<Object>(0, 101, fakeFile)),
                        new PPtrKeyframe(0.25f, new PPtr<Object>(0, 102, fakeFile)),
                        new PPtrKeyframe(0.5f, new PPtr<Object>(0, 9999, fakeFile)) // unresolved edge case
                    }
                }
            };

            var posCurve = (Vector3Curve)RuntimeHelpers.GetUninitializedObject(typeof(Vector3Curve));
            posCurve.path = "path_123456";
            posCurve.curve = CreateSyntheticAnimationCurve(
                (0f, new Vector3(0f, 0f, 0f)),
                (0.5f, new Vector3(1.5f, 2.0f, 0f)));
            clip.m_PositionCurves = new[] { posCurve };

            var floatCurve = (FloatCurve)RuntimeHelpers.GetUninitializedObject(typeof(FloatCurve));
            floatCurve.path = "path_123456";
            floatCurve.classID = ClassIDType.SpriteRenderer;
            floatCurve.attribute = "m_Color.a";
            floatCurve.curve = CreateSyntheticAnimationCurve((0f, 1f), (0.5f, 0.5f));
            clip.m_FloatCurves = new[] { floatCurve };

            var ev = (AnimationEvent)RuntimeHelpers.GetUninitializedObject(typeof(AnimationEvent));
            ev.time = 0.25f;
            ev.functionName = "OnFootstep";
            ev.data = "left";
            ev.floatParameter = 0.8f;
            ev.intParameter = 1;
            clip.m_Events = new[] { ev };

            var controller = (AnimatorController)RuntimeHelpers.GetUninitializedObject(typeof(AnimatorController));
            controller.m_Name = "Hero2DController";
            controller.m_PathID = 6001;
            controller.assetsFile = fakeFile;
            controller.m_TOS = new[]
            {
                new KeyValuePair<uint, string>(123456u, "Body/SpriteRoot")
            };
            controller.m_AnimationClips = new[] { new PPtr<AnimationClip>(0, 5001, fakeFile) };
            fakeFile.Objects.Add(clip);
            fakeFile.ObjectsDic[clip.m_PathID] = clip;

            var doc1 = Animation2DExporter.ExtractClip(clip, controller);
            var doc2 = Animation2DExporter.ExtractClip(clip, controller);
            string json1 = Animation2DExporter.SerializeToJson(doc1);
            string json2 = Animation2DExporter.SerializeToJson(doc2);

            Assert.Equal(json1, json2);
            Assert.Equal("Hero_Idle", doc1.Name);
            Assert.Equal(12f, doc1.SampleRate);
            Assert.Equal(0.5f, doc1.Duration);

            var swapCurve = Assert.Single(doc1.SpriteSwapCurves);
            Assert.Equal("Body/SpriteRoot", swapCurve.Path);
            Assert.Equal(3, swapCurve.Keyframes.Count);
            Assert.Equal("Hero_Idle_0", swapCurve.Keyframes[0].SpriteName);
            Assert.Equal("Hero_Idle_1", swapCurve.Keyframes[1].SpriteName);
            Assert.Null(swapCurve.Keyframes[2].SpriteName);
            Assert.Contains(doc1.LossEntries, e => e.Code == "UNRESOLVED_SPRITE_REFERENCE");

            var txCurve = Assert.Single(doc1.TransformCurves);
            Assert.Equal("Body/SpriteRoot", txCurve.Path);
            Assert.Equal("localPosition", txCurve.Property);
            Assert.Equal(2, txCurve.Keyframes.Count);
            Assert.Equal(1.5f, txCurve.Keyframes[1].X);

            var propCurve = Assert.Single(doc1.PropertyCurves);
            Assert.Equal("m_Color.a", propCurve.Attribute);
            Assert.Equal(0.5f, propCurve.Keyframes[1].Value);

            var exportedEv = Assert.Single(doc1.Events);
            Assert.Equal("OnFootstep", exportedEv.FunctionName);

            // 2. Real Unity fixture AnimationClip (if present in 2022.3 fixture)
            string fixturePath = FindUnityFixture("2022.3", "fixture", "StandaloneWindows64", "lz4", "fixture");
            var manager = new AssetsManager();
            manager.LoadFiles(fixturePath);
            var realClips = manager.assetsFileList.SelectMany(f => f.Objects).OfType<AnimationClip>().ToList();
            if (realClips.Count > 0)
            {
                var realDoc1 = Animation2DExporter.ExtractClip(realClips[0]);
                var realDoc2 = Animation2DExporter.ExtractClip(realClips[0]);
                Assert.Equal(
                    Animation2DExporter.SerializeToJson(realDoc1),
                    Animation2DExporter.SerializeToJson(realDoc2));
            }
        }

        [Fact]
        public void SerializedAssetDataExport_RealFixtureAndSyntheticGraph_JsonAndBinaryRoundTripExact()
        {
            // 1. Real Unity fixture object with TypeTree
            string fixturePath = FindUnityFixture("2022.3", "fixture", "StandaloneWindows64", "lz4", "fixture");
            var manager = new AssetsManager();
            manager.LoadFiles(fixturePath);

            var realObj = manager.assetsFileList
                .SelectMany(f => f.Objects)
                .FirstOrDefault(o => o.serializedType?.m_Type?.m_Nodes != null && o.serializedType.m_Type.m_Nodes.Count > 0);
            Assert.NotNull(realObj);

            var realDoc = SerializedAssetDataExporter.Extract(realObj!);
            Assert.True(realDoc.HasTypeTree);
            Assert.NotEmpty(realDoc.TypeTreeSchema);

            string realJson1 = SerializedAssetDataExporter.SerializeToJson(realDoc);
            string realJson2 = SerializedAssetDataExporter.SerializeToJson(realDoc);
            Assert.Equal(realJson1, realJson2);

            byte[] realBin1 = SerializedAssetDataExporter.SerializeToBinary(realDoc);
            byte[] realBin2 = SerializedAssetDataExporter.SerializeToBinary(realDoc);
            Assert.Equal(realBin1, realBin2);
            Assert.Equal((byte)'A', realBin1[0]);
            Assert.Equal((byte)'S', realBin1[1]);
            Assert.Equal((byte)'B', realBin1[2]);
            Assert.Equal((byte)'D', realBin1[3]);

            Assert.True(SerializedAssetDataExporter.VerifyRoundTrip(realDoc, realBin1, out string? realMismatch), realMismatch);

            // 2. Synthetic edge-case structure covering all primitives, byte[], arrays, nested objects, and PPtr references
            var pptrDict = new OrderedDictionary
            {
                ["m_FileID"] = 2,
                ["m_PathID"] = 9876543210123L
            };
            var nested = new OrderedDictionary
            {
                ["flag"] = true,
                ["s8"] = (sbyte)-42,
                ["u8"] = (byte)200,
                ["i16"] = (short)-12345,
                ["u16"] = (ushort)54321,
                ["i32"] = -999999,
                ["u32"] = 3000000000u,
                ["i64"] = -9000000000000L,
                ["u64"] = 18000000000000UL,
                ["f32"] = 3.1415927f,
                ["f64"] = 2.718281828459045d,
                ["text"] = "hello-unity-struct",
                ["blob"] = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF },
                ["targetRef"] = pptrDict,
                ["items"] = new List<object?> { 1, "two", null, pptrDict }
            };

            var synthDoc = SerializedAssetDataExporter.ExtractFromDictionary(
                nested,
                classId: 114,
                typeName: "CustomBehaviour",
                assetName: "TestComponent",
                pathId: 424242L,
                sourceFile: "synthetic.assets",
                unityVersion: "2022.3.62f3",
                platform: "StandaloneWindows64");

            string synthJson = SerializedAssetDataExporter.SerializeToJson(synthDoc);
            using (var parsed = JsonDocument.Parse(synthJson))
            {
                var targetRef = parsed.RootElement.GetProperty("fields").GetProperty("targetRef");
                Assert.True(targetRef.GetProperty("$pptr").GetBoolean());
                Assert.Equal(2, targetRef.GetProperty("fileID").GetInt32());
                Assert.Equal(9876543210123L, targetRef.GetProperty("pathID").GetInt64());
            }

            byte[] synthBin = SerializedAssetDataExporter.SerializeToBinary(synthDoc);
            Assert.True(SerializedAssetDataExporter.VerifyRoundTrip(synthDoc, synthBin, out string? synthMismatch), synthMismatch);

            var roundTripped = SerializedAssetDataExporter.ReadBinary(synthBin);
            var targetField = Assert.Single(roundTripped.Root.ObjectFields!, f => f.Name == "targetRef");
            Assert.Equal(SerializedValueKind.PPtr, targetField.Value.Kind);
            Assert.Equal(2, targetField.Value.PPtrFileId);
            Assert.Equal(9876543210123L, targetField.Value.PPtrPathId);
        }

        private static Texture2D CreateSyntheticTexture2D(
            string name,
            int width,
            int height,
            TextureFormat format,
            int mipCount,
            int colorSpace,
            byte[] rawBytes)
        {
            var tex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
            tex.m_Name = name;
            tex.m_PathID = 777;
            tex.m_Width = width;
            tex.m_Height = height;
            tex.m_TextureFormat = format;
            tex.m_MipCount = mipCount;
            tex.m_MipMap = mipCount > 1;
            tex.m_ColorSpace = colorSpace;
            tex.m_TextureDimension = 2;
            tex.m_IsReadable = true;
            tex.platform = BuildTarget.StandaloneWindows64;
            tex.version = new[] { 2022, 3, 0, 0 };
            tex.m_TextureSettings = new GLTextureSettings
            {
                m_FilterMode = 2,
                m_Aniso = 4,
                m_MipBias = 0f,
                m_WrapMode = 1,
                m_WrapV = 1,
                m_WrapW = 0
            };
            tex.image_data = new ResourceReader(rawBytes);
            return tex;
        }

        private static AudioClip CreateSyntheticAudioClip(
            string name,
            int channels,
            int frequency,
            int bitsPerSample,
            float length,
            AudioCompressionFormat compressionFormat,
            byte[] rawBytes)
        {
            var clip = (AudioClip)RuntimeHelpers.GetUninitializedObject(typeof(AudioClip));
            clip.m_Name = name;
            clip.m_PathID = 888;
            clip.version = new[] { 2022, 3, 0, 0 };
            clip.m_Channels = channels;
            clip.m_Frequency = frequency;
            clip.m_BitsPerSample = bitsPerSample;
            clip.m_Length = length;
            clip.m_CompressionFormat = compressionFormat;
            clip.m_SubsoundIndex = 0;
            clip.m_AudioData = new ResourceReader(rawBytes);
            return clip;
        }

        private static byte[] BuildSyntheticFsb5Pcm16(int channels, int sampleRate, uint sampleCount, uint loopStart, uint loopEnd)
        {
            // Build a valid FSB5 v1 container with 1 PCM16 sample and CHANNELS(1) + FREQUENCY(2) + LOOP(3) chunks
            using var ms = new MemoryStream();
            using var writer = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

            // Sample header (8 bytes) + CHANNELS chunk (4 + 1 = 5) + FREQUENCY chunk (4 + 4 = 8) + LOOP chunk (4 + 8 = 12) = 33 bytes
            uint sizeOfSampleHeaders = 8 + 5 + 8 + 12;
            uint dataBytes = sampleCount * (uint)channels * 2u;

            // FSB5 v1 60-byte header
            writer.Write(Encoding.ASCII.GetBytes("FSB5"));
            writer.Write(1u); // version
            writer.Write(1u); // numSamples
            writer.Write(sizeOfSampleHeaders);
            writer.Write(0u); // sizeOfNameTable
            writer.Write(dataBytes);
            writer.Write((uint)UnityAudioCodec.Pcm16); // mode/codec = 2 (PCM16)
            writer.Write(new byte[32]); // zero/hash/padding to reach 60 bytes

            // Sample metadata uint64:
            // bit 0: HasAnyChunks = 1
            // bits 1..4: FrequencyId = 8 (44100)
            // bits 5..6: chBits = (channels == 2 ? 1 : 0)
            // bits 7..33: DataOffset/32 = 0
            // bits 34..63: SampleCount
            ulong sampleWord = 1UL
                | (8UL << 1)
                | ((ulong)(channels == 2 ? 1 : 0) << 5)
                | ((ulong)sampleCount << 34);
            writer.Write(sampleWord);

            // Chunk 1: CHANNELS (type 1, size 1, more = 1)
            writer.Write((1u << 25) | (1u << 1) | 1u);
            writer.Write((byte)channels);

            // Chunk 2: FREQUENCY (type 2, size 4, more = 1)
            writer.Write((2u << 25) | (4u << 1) | 1u);
            writer.Write((uint)sampleRate);

            // Chunk 3: LOOP (type 3, size 8, more = 0)
            writer.Write((3u << 25) | (8u << 1) | 0u);
            writer.Write(loopStart);
            writer.Write(loopEnd);

            // PCM16 sine-like sample payload
            for (uint i = 0; i < sampleCount; i++)
            {
                short val = (short)(MathF.Sin(2f * MathF.PI * 440f * i / sampleRate) * 16000f);
                for (int c = 0; c < channels; c++)
                {
                    writer.Write(val);
                }
            }

            return ms.ToArray();
        }

        private static Sprite CreateSyntheticSprite(string name, long pathId, float x, float y, float w, float h)
        {
            var sp = (Sprite)RuntimeHelpers.GetUninitializedObject(typeof(Sprite));
            sp.m_Name = name;
            sp.m_PathID = pathId;
            sp.m_PixelsToUnits = 100f;
            var rect = (Rectf)RuntimeHelpers.GetUninitializedObject(typeof(Rectf));
            rect.x = x;
            rect.y = y;
            rect.width = w;
            rect.height = h;
            sp.m_Rect = rect;
            return sp;
        }

        private static SerializedFile CreateSyntheticSerializedFile(IEnumerable<Object> objects)
        {
            var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
            typeof(SerializedFile)
                .GetField("objectCollectionLock", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                ?.SetValue(sf, new object());
            sf.fileName = "synthetic_2d.assets";
            sf.Objects = new List<Object>();
            sf.ObjectsDic = new Dictionary<long, Object>();
            foreach (var obj in objects)
            {
                obj.assetsFile = sf;
                sf.Objects.Add(obj);
                sf.ObjectsDic[obj.m_PathID] = obj;
            }
            return sf;
        }

        private static AnimationCurve<T> CreateSyntheticAnimationCurve<T>(params (float Time, T Value)[] points) where T : struct
        {
            var curve = (AnimationCurve<T>)RuntimeHelpers.GetUninitializedObject(typeof(AnimationCurve<T>));
            curve.m_Curve = new Keyframe<T>[points.Length];
            for (int i = 0; i < points.Length; i++)
            {
                var kf = (Keyframe<T>)RuntimeHelpers.GetUninitializedObject(typeof(Keyframe<T>));
                kf.time = points[i].Time;
                kf.value = points[i].Value;
                curve.m_Curve[i] = kf;
            }
            return curve;
        }
    }
}
