#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AssetStudio.Editing;
using Xunit;

namespace AssetStudio.Tests;

public sealed class BigEndianMediaAndMeshStreamingTests
{
    private const string Unity2022Version = "2022.3.20f1";
    private const string Unity60007Version = "6000.7.0a1";

    [Fact]
    public void Texture2DEditor_BigEndian_RoundTripsRgba32AndRejectsMultiByteTexelFormats()
    {
        var temp = Directory.CreateTempSubdirectory("as-be-tex-");
        try
        {
            byte[] origPixels = new byte[2 * 2 * 4];
            for (int i = 0; i < origPixels.Length; i++) origPixels[i] = (byte)(0x10 + i);

            byte[] texObj = BuildTexture2DBinary(
                "be_tex",
                width: 2,
                height: 2,
                format: TextureFormat.RGBA32,
                mipCount: 1,
                inlinePixels: origPixels,
                streamOffset: 0,
                streamSize: 0,
                streamPath: string.Empty,
                bigEndian: true);
            byte[] siblingText = BuildTextAssetBinary("be_neighbor", "untouched-be-payload", bigEndian: true);

            byte[] serialized = BuildStrippedSerializedFile(
                formatVersion: 22u,
                unityVersion: Unity2022Version,
                bigEndian: true,
                [
                    (ClassIDType.Texture2D, 101L, texObj),
                    (ClassIDType.TextAsset, 102L, siblingText)
                ]);

            string srcPath = Path.Combine(temp.FullName, "be_source.assets");
            File.WriteAllBytes(srcPath, serialized);

            byte[] newRgba = new byte[4 * 4 * 4];
            for (int i = 0; i < newRgba.Length; i++) newRgba[i] = (byte)(0xA0 + (i % 64));

            // 1) Inline BE roundtrip with mipmaps
            var inlineSpec = Texture2DReplacementSpec.FromRgba32(
                width: 4,
                height: 4,
                rgba32Pixels: newRgba,
                generateMipmaps: true,
                flipVerticalForUnity: false,
                writeToStreamedResS: false);

            string inlineOut = Path.Combine(temp.FullName, "be_tex_inline.assets");
            var inlineRes = Texture2DEditor.WriteStandaloneEditedCopy(srcPath, 101L, inlineSpec, inlineOut);
            Assert.False(inlineRes.IsStreamed);
            Assert.Null(inlineRes.SidecarResSPath);
            Assert.Equal(4, inlineRes.Width);
            Assert.Equal(4, inlineRes.Height);
            Assert.Equal(3, inlineRes.MipCount);

            using (var am = new AssetsManager())
            {
                am.LoadFiles(inlineOut);
                var sf = Assert.Single(am.assetsFileList);
                Assert.Equal((byte)1, sf.header.m_Endianess);
                var tex = sf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == 101L);
                Assert.Equal("be_tex", tex.m_Name);
                Assert.Equal(4, tex.m_Width);
                Assert.Equal(4, tex.m_Height);
                Assert.Equal(TextureFormat.RGBA32, tex.m_TextureFormat);
                Assert.Equal(3, tex.m_MipCount);
                Assert.Equal(inlineSpec.ImageData, tex.image_data.GetData());

                var sibling = sf.Objects.OfType<TextAsset>().Single(t => t.m_PathID == 102L);
                Assert.Equal("untouched-be-payload"u8.ToArray(), sibling.m_Script);
            }

            // 2) Streamed BE roundtrip (.resS created via ExternalResourceStreamPatcher)
            var streamedSpec = Texture2DReplacementSpec.FromRgba32(
                width: 4,
                height: 4,
                rgba32Pixels: newRgba,
                generateMipmaps: false,
                flipVerticalForUnity: false,
                writeToStreamedResS: true,
                resSFileName: "be_streamed.resS");

            string streamedDir = Path.Combine(temp.FullName, "streamed");
            Directory.CreateDirectory(streamedDir);
            string streamedOut = Path.Combine(streamedDir, "be_tex_streamed.assets");
            var streamedRes = Texture2DEditor.WriteStandaloneEditedCopy(srcPath, 101L, streamedSpec, streamedOut);
            Assert.True(streamedRes.IsStreamed);
            Assert.Equal(Path.Combine(streamedDir, "be_streamed.resS"), streamedRes.SidecarResSPath);
            Assert.True(File.Exists(streamedRes.SidecarResSPath!));

            using (var am = new AssetsManager())
            {
                am.LoadFiles(streamedOut);
                var sf = Assert.Single(am.assetsFileList);
                Assert.Equal((byte)1, sf.header.m_Endianess);
                var tex = sf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == 101L);
                Assert.Equal("be_streamed.resS", tex.m_StreamData!.path);
                Assert.Equal(0L, tex.m_StreamData.offset);
                Assert.Equal((uint)streamedSpec.ImageData.Length, tex.m_StreamData.size);
                Assert.Equal(streamedSpec.ImageData, tex.image_data.GetData());
            }

            // 3) Multi-byte BE texel formats must be explicitly rejected with NotSupportedException
            TextureFormat[] rejectedMultiByteFormats =
            [
                TextureFormat.R16,
                TextureFormat.RG16,
                TextureFormat.RGB565,
                TextureFormat.RGBA4444,
                TextureFormat.ARGB4444,
                TextureFormat.RHalf,
                TextureFormat.RGHalf,
                TextureFormat.RGBAHalf,
                TextureFormat.RFloat,
                TextureFormat.RGFloat,
                TextureFormat.RGBAFloat
            ];

            foreach (var badFormat in rejectedMultiByteFormats)
            {
                var badSpec = new Texture2DReplacementSpec(2, 2, badFormat, new byte[64], mipCount: 1, writeToStreamedResS: false);
                string badOut = Path.Combine(temp.FullName, $"reject_{badFormat}.assets");
                Assert.Throws<NotSupportedException>(() =>
                    Texture2DEditor.WriteStandaloneEditedCopy(srcPath, 101L, badSpec, badOut));
                Assert.False(File.Exists(badOut));
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void Texture2DEditor_StreamingSidecar_StandaloneAndBundle_AppendsAlignedAndPreservesPrefix()
    {
        var temp = Directory.CreateTempSubdirectory("as-stream-tex-");
        try
        {
            // Existing .resS has 21 bytes (unaligned -> next 16-byte aligned offset is 32)
            byte[] existingPrefix = Enumerable.Range(0, 21).Select(i => (byte)(0x40 + i)).ToArray();
            byte[] newPixels = Enumerable.Range(0, 4 * 4 * 4).Select(i => (byte)(0x80 + i)).ToArray();

            const string sidecarName = "shared_tex.resS";
            const string cabName = "CAB-tex-stream";

            // Standalone test
            byte[] standaloneTex = BuildTexture2DBinary(
                "tex_streamed",
                2,
                2,
                TextureFormat.RGBA32,
                1,
                Array.Empty<byte>(),
                streamOffset: 0,
                streamSize: 16,
                streamPath: sidecarName,
                bigEndian: false);
            byte[] standaloneCab = BuildStrippedSerializedFile(
                22u,
                Unity2022Version,
                bigEndian: false,
                [(ClassIDType.Texture2D, 11L, standaloneTex)]);

            string srcDir = Path.Combine(temp.FullName, "src");
            string outDir = Path.Combine(temp.FullName, "out");
            Directory.CreateDirectory(srcDir);
            Directory.CreateDirectory(outDir);

            string srcAssets = Path.Combine(srcDir, "level0.assets");
            File.WriteAllBytes(srcAssets, standaloneCab);
            File.WriteAllBytes(Path.Combine(srcDir, sidecarName), existingPrefix);

            var spec = new Texture2DReplacementSpec(4, 4, TextureFormat.RGBA32, newPixels, mipCount: 1, writeToStreamedResS: true);
            string outAssets = Path.Combine(outDir, "level0.assets");
            var standaloneResult = Texture2DEditor.WriteStandaloneEditedCopy(srcAssets, 11L, spec, outAssets);

            Assert.True(standaloneResult.IsStreamed);
            Assert.NotNull(standaloneResult.SidecarResSPath);
            byte[] patchedResS = File.ReadAllBytes(standaloneResult.SidecarResSPath!);
            Assert.Equal(32 + newPixels.Length, patchedResS.Length);
            Assert.Equal(existingPrefix, patchedResS.AsSpan(0, existingPrefix.Length).ToArray());
            Assert.False(patchedResS.AsSpan(existingPrefix.Length, 32 - existingPrefix.Length).ContainsAnyExcept((byte)0));
            Assert.Equal(newPixels, patchedResS.AsSpan(32, newPixels.Length).ToArray());

            // Bundle test (LZ4HC compression)
            byte[] bundleTex = BuildTexture2DBinary(
                "tex_bundle_streamed",
                2,
                2,
                TextureFormat.RGBA32,
                1,
                Array.Empty<byte>(),
                streamOffset: 0,
                streamSize: 16,
                streamPath: $"archive:/{cabName}/{sidecarName}",
                bigEndian: false);
            byte[] bundleCab = BuildStrippedSerializedFile(
                22u,
                Unity2022Version,
                bigEndian: false,
                [(ClassIDType.Texture2D, 11L, bundleTex)]);

            string srcBundle = Path.Combine(temp.FullName, "src_tex.bundle");
            string outBundle = Path.Combine(temp.FullName, "out_tex.bundle");
            File.WriteAllBytes(srcBundle, BuildUncompressedUnityFsV6Bundle(
            [
                (cabName, bundleCab, 4u),
                (sidecarName, existingPrefix, 0u)
            ]));

            var bundleResult = Texture2DEditor.WriteBundleEditedCopy(
                srcBundle,
                cabName,
                11L,
                spec,
                outBundle,
                UnityFsCompressionMode.Lz4HC);

            Assert.True(bundleResult.IsStreamed);
            Assert.NotNull(bundleResult.BundleRepackResult);
            Assert.True(bundleResult.BundleRepackResult!.UsedStreamingPipeline);

            using var am = new AssetsManager();
            am.LoadFiles(outBundle);
            var sf = Assert.Single(am.assetsFileList);
            var reloaded = sf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == 11L);
            Assert.Equal(32L, reloaded.m_StreamData!.offset);
            Assert.Equal((uint)newPixels.Length, reloaded.m_StreamData.size);
            Assert.Equal(newPixels, reloaded.image_data.GetData());
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void AudioClipEditor_BigEndian_AndFromFsb5FileStreaming_StandaloneAndBundle()
    {
        var temp = Directory.CreateTempSubdirectory("as-be-audio-");
        try
        {
            // Build two valid LE FSB5 containers (original + replacement) and write replacement to disk.
            byte[] origWav = BuildPcm16Wav(sampleRate: 22050, channels: 1, frameCount: 2205);
            byte[] origFsb5 = AudioClipReplacementSpec.FromWavBytes(origWav).PayloadBytes;

            byte[] newWav = BuildPcm16Wav(sampleRate: 48000, channels: 2, frameCount: 4800);
            byte[] newFsb5Bytes = AudioClipReplacementSpec.FromWavBytes(newWav).PayloadBytes;
            string fsb5Path = Path.Combine(temp.FullName, "replacement_48k.fsb");
            File.WriteAllBytes(fsb5Path, newFsb5Bytes);

            // Header-only streaming spec from disk
            var fileSpec = AudioClipReplacementSpec.FromFsb5File(fsb5Path, writeToStreamedResource: true);
            Assert.Equal(Path.GetFullPath(fsb5Path), fileSpec.PayloadFilePath);
            Assert.Equal(newFsb5Bytes.LongLength, fileSpec.PayloadLength);
            Assert.Equal(2, fileSpec.Channels);
            Assert.Equal(48000, fileSpec.Frequency);
            Assert.Equal(16, fileSpec.BitsPerSample);
            Assert.Equal(0.1f, fileSpec.LengthSeconds, precision: 4);
            Assert.Equal(AudioCompressionFormat.PCM, fileSpec.CompressionFormat);

            // Existing .resource has 19 bytes prefix -> aligned append offset = 32
            byte[] existingPrefix = Enumerable.Range(0, 19).Select(i => (byte)(0x30 + i)).ToArray();
            const string resName = "be_audio.resource";
            const string cabName = "CAB-be-audio";

            // 1) Standalone Big-Endian streamed AudioClip edit via FromFsb5File
            byte[] beAudioObj = BuildAudioClipBinary(
                "be_clip",
                channels: 1,
                frequency: 22050,
                bitsPerSample: 16,
                lengthSeconds: 0.1f,
                sourcePath: resName,
                offset: 0,
                size: (ulong)origFsb5.Length,
                compressionFormat: AudioCompressionFormat.PCM,
                inlinePayload: null,
                bigEndian: true);
            byte[] beSibling = BuildTextAssetBinary("audio_neighbor", "keep-me-intact", bigEndian: true);
            byte[] standaloneBeCab = BuildStrippedSerializedFile(
                22u,
                Unity2022Version,
                bigEndian: true,
                [
                    (ClassIDType.AudioClip, 201L, beAudioObj),
                    (ClassIDType.TextAsset, 202L, beSibling)
                ]);

            string srcDir = Path.Combine(temp.FullName, "src");
            string outDir = Path.Combine(temp.FullName, "out");
            Directory.CreateDirectory(srcDir);
            Directory.CreateDirectory(outDir);
            string srcAssets = Path.Combine(srcDir, "be_audio.assets");
            File.WriteAllBytes(srcAssets, standaloneBeCab);
            File.WriteAllBytes(Path.Combine(srcDir, resName), existingPrefix);

            string outAssets = Path.Combine(outDir, "be_audio.assets");
            var standaloneRes = AudioClipEditor.WriteStandaloneEditedCopy(srcAssets, 201L, fileSpec, outAssets);
            Assert.True(standaloneRes.IsStreamed);
            Assert.NotNull(standaloneRes.SidecarResourcePath);
            byte[] outResourceBytes = File.ReadAllBytes(standaloneRes.SidecarResourcePath!);
            Assert.Equal(32 + newFsb5Bytes.Length, outResourceBytes.Length);
            Assert.Equal(existingPrefix, outResourceBytes.AsSpan(0, existingPrefix.Length).ToArray());
            Assert.False(outResourceBytes.AsSpan(existingPrefix.Length, 32 - existingPrefix.Length).ContainsAnyExcept((byte)0));
            Assert.Equal(newFsb5Bytes, outResourceBytes.AsSpan(32).ToArray());

            using (var am = new AssetsManager())
            {
                am.LoadFiles(outAssets);
                var sf = Assert.Single(am.assetsFileList);
                Assert.Equal((byte)1, sf.header.m_Endianess);
                var clip = sf.Objects.OfType<AudioClip>().Single(a => a.m_PathID == 201L);
                Assert.Equal(2, clip.m_Channels);
                Assert.Equal(48000, clip.m_Frequency);
                Assert.Equal(16, clip.m_BitsPerSample);
                Assert.Equal(0.1f, clip.m_Length, precision: 4);
                Assert.Equal(32L, clip.m_Offset);
                Assert.Equal(newFsb5Bytes.LongLength, clip.m_Size);
                Assert.Equal(newFsb5Bytes, clip.m_AudioData.GetData());
                Assert.True(clip.m_AudioData.GetData().AsSpan().StartsWith("FSB5"u8));

                var text = sf.Objects.OfType<TextAsset>().Single(t => t.m_PathID == 202L);
                Assert.Equal("keep-me-intact"u8.ToArray(), text.m_Script);
            }

            // 2) Inline streaming from FromFsb5File onto Big-Endian AudioClip
            var inlineFileSpec = AudioClipReplacementSpec.FromFsb5File(fsb5Path, writeToStreamedResource: false);
            string inlineOut = Path.Combine(temp.FullName, "be_audio_inline.assets");
            var inlineRes = AudioClipEditor.WriteStandaloneEditedCopy(srcAssets, 201L, inlineFileSpec, inlineOut);
            Assert.False(inlineRes.IsStreamed);
            Assert.Null(inlineRes.SidecarResourcePath);

            using (var am = new AssetsManager())
            {
                am.LoadFiles(inlineOut);
                var sf = Assert.Single(am.assetsFileList);
                Assert.Equal((byte)1, sf.header.m_Endianess);
                var clip = sf.Objects.OfType<AudioClip>().Single(a => a.m_PathID == 201L);
                Assert.Equal(string.Empty, clip.m_Source);
                Assert.Equal(newFsb5Bytes, clip.m_AudioData.GetData());
            }

            // 3) Bundle Big-Endian streamed AudioClip edit via FromFsb5File
            byte[] bundleAudioObj = BuildAudioClipBinary(
                "be_bundle_clip",
                channels: 1,
                frequency: 22050,
                bitsPerSample: 16,
                lengthSeconds: 0.1f,
                sourcePath: $"archive:/{cabName}/{resName}",
                offset: 0,
                size: (ulong)origFsb5.Length,
                compressionFormat: AudioCompressionFormat.PCM,
                inlinePayload: null,
                bigEndian: true);
            byte[] bundleBeCab = BuildStrippedSerializedFile(
                22u,
                Unity2022Version,
                bigEndian: true,
                [(ClassIDType.AudioClip, 201L, bundleAudioObj)]);

            string srcBundle = Path.Combine(temp.FullName, "src_be_audio.bundle");
            string outBundle = Path.Combine(temp.FullName, "out_be_audio.bundle");
            File.WriteAllBytes(srcBundle, BuildUncompressedUnityFsV6Bundle(
            [
                (cabName, bundleBeCab, 4u),
                (resName, existingPrefix, 0u)
            ]));

            var bundleRes = AudioClipEditor.WriteBundleEditedCopy(
                srcBundle,
                cabName,
                201L,
                fileSpec,
                outBundle,
                UnityFsCompressionMode.Lz4);
            Assert.True(bundleRes.IsStreamed);
            Assert.NotNull(bundleRes.BundleRepackResult);
            Assert.True(bundleRes.BundleRepackResult!.UsedStreamingPipeline);

            using (var am = new AssetsManager())
            {
                am.LoadFiles(outBundle);
                var sf = Assert.Single(am.assetsFileList);
                Assert.Equal((byte)1, sf.header.m_Endianess);
                var clip = sf.Objects.OfType<AudioClip>().Single(a => a.m_PathID == 201L);
                Assert.Equal(48000, clip.m_Frequency);
                Assert.Equal(2, clip.m_Channels);
                Assert.Equal(32L, clip.m_Offset);
                Assert.Equal(newFsb5Bytes, clip.m_AudioData.GetData());
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void MaterialEditor_BigEndian_RoundTripsStandaloneAndBundle()
    {
        var temp = Directory.CreateTempSubdirectory("as-be-mat-");
        try
        {
            byte[] matObj = BuildMaterialBinary("be_mat", shaderPathId: 50L, bigEndian: true);
            byte[] siblingObj = BuildTextAssetBinary("mat_neighbor", "be-mat-sibling", bigEndian: true);
            byte[] cabBytes = BuildStrippedSerializedFile(
                22u,
                Unity2022Version,
                bigEndian: true,
                [
                    (ClassIDType.Material, 301L, matObj),
                    (ClassIDType.TextAsset, 302L, siblingObj)
                ]);

            var editSpec = new MaterialEditSpec
            {
                Colors = new Dictionary<string, Color>
                {
                    ["_Color"] = new Color(0.75f, 0.5f, 0.25f, 1.0f),
                    ["_AddedTint"] = new Color(0.125f, 0.875f, 0.625f, 0.5f)
                },
                Floats = new Dictionary<string, float>
                {
                    ["_Glossiness"] = 0.625f,
                    ["_AddedScalar"] = 4.25f
                },
                Ints = new Dictionary<string, int>
                {
                    ["_StencilRef"] = 12
                },
                Textures =
                [
                    new MaterialTexturePatch("_MainTex", FileId: 0, PathId: 999L, Scale: new Vector2(2f, 3f), Offset: new Vector2(0.5f, -0.25f)),
                    new MaterialTexturePatch("_DetailTex", FileId: 1, PathId: 1234L)
                ],
                ShaderPPtr = (0, 777L),
                CustomRenderQueue = 2450,
                EnableInstancingVariants = true,
                DoubleSidedGI = true,
                AddValidKeywords = ["_EMISSION", "_BE_KEYWORD"],
                RemoveValidKeywords = ["_OLD_KW"]
            };

            // Standalone BE roundtrip
            string srcAssets = Path.Combine(temp.FullName, "be_mat.assets");
            string outAssets = Path.Combine(temp.FullName, "be_mat_edited.assets");
            File.WriteAllBytes(srcAssets, cabBytes);

            var standaloneRes = MaterialEditor.WriteStandaloneEditedCopy(srcAssets, 301L, editSpec, outAssets);
            Assert.True(standaloneRes.PatchedPropertyCount > 0);
            AssertEditedBigEndianMaterial(outAssets);

            // Bundle BE roundtrip (streaming CAB)
            const string cabName = "CAB-be-mat";
            string srcBundle = Path.Combine(temp.FullName, "be_mat.bundle");
            string outBundle = Path.Combine(temp.FullName, "be_mat_edited.bundle");
            File.WriteAllBytes(srcBundle, BuildUncompressedUnityFsV6Bundle([(cabName, cabBytes, 4u)]));

            var bundleRes = MaterialEditor.WriteBundleEditedCopy(srcBundle, cabName, 301L, editSpec, outBundle, UnityFsCompressionMode.Lz4HC);
            Assert.NotNull(bundleRes.BundleRepackResult);
            Assert.True(bundleRes.BundleRepackResult!.UsedStreamingPipeline);
            AssertEditedBigEndianMaterial(outBundle);

            static void AssertEditedBigEndianMaterial(string path)
            {
                using var am = new AssetsManager();
                am.LoadFiles(path);
                var sf = Assert.Single(am.assetsFileList);
                Assert.Equal((byte)1, sf.header.m_Endianess);

                var mat = sf.Objects.OfType<Material>().Single(m => m.m_PathID == 301L);
                Assert.Equal("be_mat", mat.m_Name);
                Assert.Equal(777L, mat.m_Shader.m_PathID);
                Assert.Equal(2450, mat.m_CustomRenderQueue);
                Assert.True(mat.m_EnableInstancingVariants);
                Assert.True(mat.m_DoubleSidedGI);
                Assert.Equal(new[] { "_EMISSION", "_BE_KEYWORD" }, mat.m_ValidKeywords);

                var colors = mat.m_SavedProperties.m_Colors.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
                Assert.Equal(new Color(0.75f, 0.5f, 0.25f, 1.0f), colors["_Color"]);
                Assert.Equal(new Color(0.125f, 0.875f, 0.625f, 0.5f), colors["_AddedTint"]);

                var floats = mat.m_SavedProperties.m_Floats.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
                Assert.Equal(0.625f, floats["_Glossiness"]);
                Assert.Equal(4.25f, floats["_AddedScalar"]);

                var ints = mat.m_SavedProperties.m_Ints.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
                Assert.Equal(12, ints["_StencilRef"]);

                var texEnvs = mat.m_SavedProperties.m_TexEnvs.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
                Assert.Equal(999L, texEnvs["_MainTex"].m_Texture.m_PathID);
                Assert.Equal(new Vector2(2f, 3f), texEnvs["_MainTex"].m_Scale);
                Assert.Equal(new Vector2(0.5f, -0.25f), texEnvs["_MainTex"].m_Offset);
                Assert.Equal(1, texEnvs["_DetailTex"].m_Texture.m_FileID);
                Assert.Equal(1234L, texEnvs["_DetailTex"].m_Texture.m_PathID);

                var sibling = sf.Objects.OfType<TextAsset>().Single(t => t.m_PathID == 302L);
                Assert.Equal("be-mat-sibling"u8.ToArray(), sibling.m_Script);
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void AnimationClipEditor_BigEndian_RoundTripsStandaloneAndBundle()
    {
        var temp = Directory.CreateTempSubdirectory("as-be-anim-");
        try
        {
            byte[] animObj = BuildAnimationClipBinary("be_anim_orig", bigEndian: true);
            byte[] siblingObj = BuildTextAssetBinary("anim_neighbor", "be-anim-sibling", bigEndian: true);
            byte[] cabBytes = BuildStrippedSerializedFile(
                22u,
                Unity2022Version,
                bigEndian: true,
                [
                    (ClassIDType.AnimationClip, 401L, animObj),
                    (ClassIDType.TextAsset, 402L, siblingObj)
                ]);

            var replacement = new AnimationClipReplacementSpec(
                clipName: "be_anim_edited",
                sampleRate: 60f,
                wrapMode: 2,
                legacy: false,
                loopTime: true,
                positionCurves:
                [
                    new AnimationVector3Curve("Root/Arm",
                    [
                        new AnimationKeyframe<Vector3>(0f, new Vector3(0f, 1f, 2f)),
                        new AnimationKeyframe<Vector3>(1.5f, new Vector3(3f, 4f, 5f))
                    ])
                ],
                rotationCurves:
                [
                    new AnimationQuaternionCurve("Root/Arm",
                    [
                        new AnimationKeyframe<Quaternion>(0f, new Quaternion(0f, 0f, 0f, 1f)),
                        new AnimationKeyframe<Quaternion>(1.5f, new Quaternion(0f, 0.70710677f, 0f, 0.70710677f))
                    ])
                ],
                scaleCurves:
                [
                    new AnimationVector3Curve("Root",
                    [
                        new AnimationKeyframe<Vector3>(0f, new Vector3(1f, 1f, 1f)),
                        new AnimationKeyframe<Vector3>(1.5f, new Vector3(2f, 2f, 2f))
                    ])
                ],
                floatCurves:
                [
                    new AnimationFloatCurve("Body", "blendShape.Smile", ClassIDType.SkinnedMeshRenderer,
                    [
                        new AnimationKeyframe<float>(0f, 0f),
                        new AnimationKeyframe<float>(1.5f, 100f)
                    ])
                ]);

            // Standalone BE roundtrip
            string srcAssets = Path.Combine(temp.FullName, "be_anim.assets");
            string outAssets = Path.Combine(temp.FullName, "be_anim_edited.assets");
            File.WriteAllBytes(srcAssets, cabBytes);

            var standaloneRes = AnimationClipEditor.WriteStandaloneEditedCopy(srcAssets, 401L, replacement, outAssets);
            Assert.Equal("be_anim_edited", standaloneRes.ClipName);
            Assert.Equal(60f, standaloneRes.SampleRate);
            Assert.Equal(1.5f, standaloneRes.DurationSeconds, precision: 4);
            Assert.Equal(4, standaloneRes.CurveCount);
            AssertEditedBigEndianAnimationClip(outAssets);

            // Bundle BE roundtrip (streaming CAB)
            const string cabName = "CAB-be-anim";
            string srcBundle = Path.Combine(temp.FullName, "be_anim.bundle");
            string outBundle = Path.Combine(temp.FullName, "be_anim_edited.bundle");
            File.WriteAllBytes(srcBundle, BuildUncompressedUnityFsV6Bundle([(cabName, cabBytes, 4u)]));

            var bundleRes = AnimationClipEditor.WriteBundleEditedCopy(srcBundle, cabName, 401L, replacement, outBundle, UnityFsCompressionMode.Lz4);
            Assert.NotNull(bundleRes.BundleRepackResult);
            Assert.True(bundleRes.BundleRepackResult!.UsedStreamingPipeline);
            AssertEditedBigEndianAnimationClip(outBundle);

            static void AssertEditedBigEndianAnimationClip(string path)
            {
                using var am = new AssetsManager();
                am.LoadFiles(path);
                var sf = Assert.Single(am.assetsFileList);
                Assert.Equal((byte)1, sf.header.m_Endianess);

                var clip = sf.Objects.OfType<AnimationClip>().Single(a => a.m_PathID == 401L);
                Assert.Equal("be_anim_edited", clip.m_Name);
                Assert.Equal(60f, clip.m_SampleRate);
                Assert.Equal(2, clip.m_WrapMode);
                Assert.True(clip.m_MuscleClip!.m_LoopTime);
                Assert.Single(clip.m_PositionCurves);
                Assert.Equal(new Vector3(3f, 4f, 5f), clip.m_PositionCurves[0].curve.m_Curve[1].value);
                Assert.Single(clip.m_RotationCurves);
                Assert.Single(clip.m_ScaleCurves);
                Assert.Single(clip.m_FloatCurves);
                Assert.Equal(100f, clip.m_FloatCurves[0].curve.m_Curve[1].value);

                var sibling = sf.Objects.OfType<TextAsset>().Single(t => t.m_PathID == 402L);
                Assert.Equal("be-anim-sibling"u8.ToArray(), sibling.m_Script);
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void MeshEditor_BigEndian_VerticesIndicesAndResSStreaming_StandaloneAndBundle()
    {
        var temp = Directory.CreateTempSubdirectory("as-be-mesh-");
        try
        {
            const string resName = "be_mesh.resS";
            const string cabName = "CAB-be-mesh";

            // Original .resS: [0..72) = original mesh (3 verts * 24B), [80..96) = sibling Texture2D (16B RGBA32)
            byte[] origMeshVerts = PackPosNormVertices(
                positions: [0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f],
                normals: [0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f],
                bigEndian: true);
            byte[] siblingTexPixels = Enumerable.Range(0, 16).Select(i => (byte)(0x55 + i)).ToArray();
            byte[] origResS = new byte[96];
            origMeshVerts.CopyTo(origResS, 0);
            siblingTexPixels.CopyTo(origResS, 80);

            byte[] standaloneMeshObj = BuildMeshBinary(
                name: "be_mesh",
                vertexCount: 3,
                indices: [0u, 1u, 2u],
                use32BitIndices: false,
                inlineVertices: null,
                streamOffset: 0UL,
                streamSize: (uint)origMeshVerts.Length,
                streamPath: resName,
                includeUnity6000LodInfo: false,
                bigEndian: true);
            byte[] standaloneTexObj = BuildTexture2DBinary(
                "be_mesh_sibling_tex",
                2,
                2,
                TextureFormat.RGBA32,
                1,
                Array.Empty<byte>(),
                streamOffset: 80UL,
                streamSize: 16u,
                streamPath: resName,
                bigEndian: true);
            byte[] standaloneCab = BuildStrippedSerializedFile(
                22u,
                Unity2022Version,
                bigEndian: true,
                [
                    (ClassIDType.Mesh, 501L, standaloneMeshObj),
                    (ClassIDType.Texture2D, 502L, standaloneTexObj)
                ]);

            // Replacement mesh: 4 vertices (quad = 2 triangles), 16-bit BE indices, distinctive floats to verify BE byte order!
            float[] newPositions = [1.5f, -2.25f, 3.75f, 4.5f, 5.25f, -6.5f, 7.0f, 8.5f, 9.25f, -1.0f, 2.0f, 3.0f];
            float[] newNormals = [0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f, 0f];
            var replacement = new MeshReplacementSpec
            {
                Name = "be_mesh",
                VertexCount = 4,
                Positions = newPositions,
                Normals = newNormals,
                Indices = [0u, 1u, 2u, 0u, 2u, 3u],
                SubMeshes = [new SubMeshReplacementSpec(0, 6, 0, 4, new Vector3(3f, 3f, 2f), new Vector3(5f, 6f, 8f))],
                LocalAabbCenter = new Vector3(3f, 3f, 2f),
                LocalAabbExtent = new Vector3(5f, 6f, 8f),
                WriteToStreamedResS = true
            };

            // 1) Standalone BE edit (compacts sibling Texture2D from offset 80 -> 0 and appends new BE mesh vertices at 16!)
            string srcDir = Path.Combine(temp.FullName, "src");
            string outDir = Path.Combine(temp.FullName, "out");
            Directory.CreateDirectory(srcDir);
            Directory.CreateDirectory(outDir);
            string srcAssets = Path.Combine(srcDir, "be_mesh.assets");
            File.WriteAllBytes(srcAssets, standaloneCab);
            File.WriteAllBytes(Path.Combine(srcDir, resName), origResS);

            string outAssets = Path.Combine(outDir, "be_mesh.assets");
            var standaloneRes = MeshEditor.WriteStandaloneEditedCopy(srcAssets, 501L, replacement, outAssets);
            Assert.True(standaloneRes.IsStreamed);
            Assert.Equal(4, standaloneRes.VertexCount);
            Assert.Equal(2, standaloneRes.TriangleCount);

            Assert.NotNull(standaloneRes.SidecarResSPath);
            byte[] outResSBytes = File.ReadAllBytes(standaloneRes.SidecarResSPath!);
            // Sibling texture relocated to offset 0 (16B); new mesh starts at offset 16 (4 verts * 24B = 96B) -> total 112B
            Assert.Equal(16 + 96, outResSBytes.Length);
            Assert.Equal(siblingTexPixels, outResSBytes.AsSpan(0, 16).ToArray());
            // Verify raw .resS vertex bytes are Big-Endian IEEE-754 floats (1.5f = 0x3FC00000 BE)!
            Assert.Equal(1.5f, BinaryPrimitives.ReadSingleBigEndian(outResSBytes.AsSpan(16, 4)));
            Assert.Equal(-2.25f, BinaryPrimitives.ReadSingleBigEndian(outResSBytes.AsSpan(20, 4)));
            Assert.Equal(3.75f, BinaryPrimitives.ReadSingleBigEndian(outResSBytes.AsSpan(24, 4)));

            using (var am = new AssetsManager())
            {
                am.LoadFiles(outAssets);
                var sf = Assert.Single(am.assetsFileList);
                Assert.Equal((byte)1, sf.header.m_Endianess);

                var mesh = sf.Objects.OfType<Mesh>().Single(m => m.m_PathID == 501L);
                mesh.EnsureProcessed();
                Assert.Equal(16L, mesh.m_StreamData!.offset);
                Assert.Equal(96u, mesh.m_StreamData.size);
                Assert.Equal(newPositions, mesh.m_Vertices);
                Assert.Equal(newNormals, mesh.m_Normals);
                Assert.Equal(new uint[] { 0, 1, 2, 0, 2, 3 }, mesh.m_Indices);

                var tex = sf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == 502L);
                Assert.Equal(0L, tex.m_StreamData!.offset);
                Assert.Equal(siblingTexPixels, tex.image_data.GetData());
            }

            // 2) Bundle BE edit (streaming CAB + streaming .resS + sibling BE Texture2D relocation)
            byte[] bundleMeshObj = BuildMeshBinary(
                name: "be_mesh",
                vertexCount: 3,
                indices: [0u, 1u, 2u],
                use32BitIndices: false,
                inlineVertices: null,
                streamOffset: 0UL,
                streamSize: (uint)origMeshVerts.Length,
                streamPath: $"archive:/{cabName}/{resName}",
                includeUnity6000LodInfo: false,
                bigEndian: true);
            byte[] bundleTexObj = BuildTexture2DBinary(
                "be_mesh_sibling_tex",
                2,
                2,
                TextureFormat.RGBA32,
                1,
                Array.Empty<byte>(),
                streamOffset: 80UL,
                streamSize: 16u,
                streamPath: $"archive:/{cabName}/{resName}",
                bigEndian: true);
            byte[] bundleCab = BuildStrippedSerializedFile(
                22u,
                Unity2022Version,
                bigEndian: true,
                [
                    (ClassIDType.Mesh, 501L, bundleMeshObj),
                    (ClassIDType.Texture2D, 502L, bundleTexObj)
                ]);

            string srcBundle = Path.Combine(temp.FullName, "be_mesh.bundle");
            string outBundle = Path.Combine(temp.FullName, "be_mesh_edited.bundle");
            File.WriteAllBytes(srcBundle, BuildUncompressedUnityFsV6Bundle(
            [
                (cabName, bundleCab, 4u),
                (resName, origResS, 0u)
            ]));

            var bundleRes = MeshEditor.WriteBundleEditedCopy(srcBundle, cabName, 501L, replacement, outBundle, UnityFsCompressionMode.Lz4HC);
            Assert.True(bundleRes.IsStreamed);
            Assert.NotNull(bundleRes.BundleRepackResult);
            Assert.True(bundleRes.BundleRepackResult!.UsedStreamingPipeline);

            using (var am = new AssetsManager())
            {
                am.LoadFiles(outBundle);
                var sf = Assert.Single(am.assetsFileList);
                Assert.Equal((byte)1, sf.header.m_Endianess);

                var mesh = sf.Objects.OfType<Mesh>().Single(m => m.m_PathID == 501L);
                mesh.EnsureProcessed();
                Assert.Equal(16L, mesh.m_StreamData!.offset);
                Assert.Equal(newPositions, mesh.m_Vertices);
                Assert.Equal(new uint[] { 0, 1, 2, 0, 2, 3 }, mesh.m_Indices);

                var tex = sf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == 502L);
                Assert.Equal(0L, tex.m_StreamData!.offset);
                Assert.Equal(siblingTexPixels, tex.image_data.GetData());
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void MeshResourceRepacker_PreserveOffsetsMode_AlwaysAppendsAlignedEvenOnShrink_Medium3Regression()
    {
        var temp = Directory.CreateTempSubdirectory("as-medium3-preserve-");
        try
        {
            const string resName = "shared_f26.resS";
            const string cabName = "CAB-f26-mesh";

            // Original mesh in format 26 (SharedTypeTreesFormat26 => preserveOffsets=true) owns 10 vertices (240 bytes)
            // at offset 0. Add a 5-byte unaligned tail sentinel simulating an external .assets owner / opaque bytes,
            // making original .resS length = 245 -> Align64(245, 16) = 256.
            float[] origPositions = new float[10 * 3];
            float[] origNormals = new float[10 * 3];
            for (int v = 0; v < 10; v++)
            {
                origPositions[v * 3 + 0] = v + 1f;
                origPositions[v * 3 + 1] = v * 2f;
                origPositions[v * 3 + 2] = v * 3f;
                origNormals[v * 3 + 2] = 1f;
            }
            byte[] origMeshVerts = PackPosNormVertices(origPositions, origNormals, bigEndian: false);
            Assert.Equal(240, origMeshVerts.Length);

            byte[] origResS = new byte[245];
            origMeshVerts.CopyTo(origResS, 0);
            origResS[240] = 0xDE;
            origResS[241] = 0xAD;
            origResS[242] = 0xBE;
            origResS[243] = 0xEF;
            origResS[244] = 0x42;

            // Smaller replacement: only 3 vertices = 72 bytes (< 240 bytes original slot!)
            var smallerSpec = new MeshReplacementSpec
            {
                Name = "f26_mesh",
                VertexCount = 3,
                Positions = [0f, 0f, 0f, 2f, 0f, 0f, 0f, 2f, 0f],
                Normals = [0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f],
                Indices = [0u, 1u, 2u],
                SubMeshes = [new SubMeshReplacementSpec(0, 3, 0, 3, new Vector3(1f, 1f, 0f), new Vector3(1f, 1f, 0f))],
                LocalAabbCenter = new Vector3(1f, 1f, 0f),
                LocalAabbExtent = new Vector3(1f, 1f, 0f),
                WriteToStreamedResS = true
            };

            // 1) Streaming standalone path (Format 26 -> preserveOffsets = true)
            byte[] standaloneMeshObj = BuildMeshBinary(
                name: "f26_mesh",
                vertexCount: 10,
                indices: [0u, 1u, 2u],
                use32BitIndices: false,
                inlineVertices: null,
                streamOffset: 0UL,
                streamSize: 240u,
                streamPath: resName,
                includeUnity6000LodInfo: true,
                bigEndian: false);
            byte[] standaloneCab = BuildStrippedSerializedFile(
                formatVersion: 26u,
                unityVersion: Unity60007Version,
                bigEndian: false,
                [(ClassIDType.Mesh, 601L, standaloneMeshObj)]);

            string srcDir = Path.Combine(temp.FullName, "src");
            string outDir = Path.Combine(temp.FullName, "out");
            Directory.CreateDirectory(srcDir);
            Directory.CreateDirectory(outDir);
            string srcAssets = Path.Combine(srcDir, "f26.assets");
            File.WriteAllBytes(srcAssets, standaloneCab);
            File.WriteAllBytes(Path.Combine(srcDir, resName), origResS);

            string outAssets = Path.Combine(outDir, "f26.assets");
            var standaloneResult = MeshEditor.WriteStandaloneEditedCopy(srcAssets, 601L, smallerSpec, outAssets);
            Assert.NotNull(standaloneResult.SidecarResSPath);
            byte[] standaloneResS = File.ReadAllBytes(standaloneResult.SidecarResSPath!);

            // Medium #3 invariant: NEVER overwrite [0..240) in-place; ALWAYS append at Align64(245, 16) = 256!
            Assert.Equal(256 + 72, standaloneResS.Length);
            Assert.Equal(origResS, standaloneResS.AsSpan(0, origResS.Length).ToArray());
            Assert.False(standaloneResS.AsSpan(245, 256 - 245).ContainsAnyExcept((byte)0));

            using (var am = new AssetsManager())
            {
                am.LoadFiles(outAssets);
                var mesh = Assert.Single(Assert.Single(am.assetsFileList).Objects.OfType<Mesh>());
                Assert.Equal(256L, mesh.m_StreamData!.offset);
                Assert.Equal(72u, mesh.m_StreamData.size);
                mesh.EnsureProcessed();
                Assert.Equal(smallerSpec.Positions, mesh.m_Vertices);
            }

            // 2) Legacy in-memory PatchSerializedFileBytes path (used by BatchAssetEditor) must uphold the exact same Medium #3 invariant
            byte[] inMemCab = MeshEditor.PatchSerializedFileBytes(
                standaloneCab,
                601L,
                smallerSpec,
                bundleEntryName: null,
                resolveExistingResSBytes: n => n == resName ? origResS : null,
                defaultResSFileName: "default.resS",
                out _,
                out bool wroteStreamed,
                out var inMemPlan);
            Assert.True(wroteStreamed);
            Assert.Equal(256UL, inMemPlan.Offset);
            var inMemSidecar = Assert.Single(inMemPlan.Sidecars);
            Assert.Equal(256 + 72, inMemSidecar.NewBytes.Length);
            Assert.Equal(origResS, inMemSidecar.NewBytes.AsSpan(0, origResS.Length).ToArray());
            Assert.False(inMemSidecar.NewBytes.AsSpan(245, 256 - 245).ContainsAnyExcept((byte)0));
            Assert.NotEmpty(inMemCab);

            // 3) Streaming bundle path (Format 26 -> preserveOffsets = true)
            byte[] bundleMeshObj = BuildMeshBinary(
                name: "f26_mesh",
                vertexCount: 10,
                indices: [0u, 1u, 2u],
                use32BitIndices: false,
                inlineVertices: null,
                streamOffset: 0UL,
                streamSize: 240u,
                streamPath: $"archive:/{cabName}/{resName}",
                includeUnity6000LodInfo: true,
                bigEndian: false);
            byte[] bundleCab = BuildStrippedSerializedFile(
                formatVersion: 26u,
                unityVersion: Unity60007Version,
                bigEndian: false,
                [(ClassIDType.Mesh, 601L, bundleMeshObj)]);

            string srcBundle = Path.Combine(temp.FullName, "f26.bundle");
            string outBundle = Path.Combine(temp.FullName, "f26_edited.bundle");
            File.WriteAllBytes(srcBundle, BuildUncompressedUnityFsV6Bundle(
            [
                (cabName, bundleCab, 4u),
                (resName, origResS, 0u)
            ]));

            var bundleResult = MeshEditor.WriteBundleEditedCopy(srcBundle, cabName, 601L, smallerSpec, outBundle, UnityFsCompressionMode.None);
            Assert.True(bundleResult.IsStreamed);
            Assert.NotNull(bundleResult.BundleRepackResult);

            using (var reader = new FileReader(outBundle))
            using (var bundle = new BundleFile(reader, UnityFsBundleRepacker.SizeLimit))
            {
                var resNode = Assert.Single(bundle.DirectoryNodes, n => n.path == resName);
                Assert.Equal(256 + 72, resNode.size);
                var bundleResS = UnityFsBundleRepacker.GetBundlePayload(bundle).Slice(checked((int)resNode.offset), checked((int)resNode.size));
                Assert.Equal(origResS, bundleResS.Slice(0, origResS.Length).ToArray());
                Assert.False(bundleResS.Slice(245, 256 - 245).ContainsAnyExcept((byte)0));
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static byte[] BuildStrippedSerializedFile(
        uint formatVersion,
        string unityVersion,
        bool bigEndian,
        (ClassIDType ClassId, long PathId, byte[] Data)[] objects)
    {
        const int headerSize = 48;
        var typeIndexByClass = new Dictionary<int, int>();
        var typeClasses = new List<int>();
        foreach (var obj in objects)
        {
            int cid = (int)obj.ClassId;
            if (!typeIndexByClass.ContainsKey(cid))
            {
                typeIndexByClass[cid] = typeClasses.Count;
                typeClasses.Add(cid);
            }
        }

        using var ms = new MemoryStream();
        ms.Write(new byte[headerSize]);
        ms.Write(Encoding.ASCII.GetBytes(unityVersion));
        ms.WriteByte(0);
        WriteInt32(ms, (int)BuildTarget.StandaloneWindows64, bigEndian);
        ms.WriteByte(0); // m_EnableTypeTree = false

        WriteInt32(ms, typeClasses.Count, bigEndian);
        foreach (int cid in typeClasses)
        {
            WriteInt32(ms, cid, bigEndian);
            ms.WriteByte(0); // stripped
            WriteInt16(ms, -1, bigEndian); // scriptTypeIndex
            ms.Write(new byte[16]); // oldTypeHash
        }

        WriteInt32(ms, objects.Length, bigEndian);
        long start = 0;
        foreach (var obj in objects)
        {
            WriteAlign4(ms);
            WriteInt64(ms, obj.PathId, bigEndian);
            WriteInt64(ms, start, bigEndian);
            WriteUInt32(ms, checked((uint)obj.Data.Length), bigEndian);
            WriteInt32(ms, typeIndexByClass[(int)obj.ClassId], bigEndian);
            start = (start + obj.Data.Length + 7L) & ~7L;
        }

        WriteInt32(ms, 0, bigEndian); // script types
        WriteInt32(ms, 0, bigEndian); // externals
        WriteInt32(ms, 0, bigEndian); // ref types
        if (formatVersion is 26u or 28u)
        {
            WriteInt32(ms, 0, bigEndian); // sharedTypeTrees count
        }
        ms.WriteByte(0); // userInformation

        uint metadataSize = checked((uint)(ms.Position - headerSize));
        while ((ms.Position & 15) != 0) ms.WriteByte(0);
        long dataOffset = ms.Position;

        foreach (var obj in objects)
        {
            ms.Write(obj.Data);
            while (((ms.Position - dataOffset) & 7) != 0) ms.WriteByte(0);
        }

        byte[] bytes = ms.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8, 4), formatVersion);
        bytes[16] = bigEndian ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20, 4), metadataSize);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24, 8), bytes.Length);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32, 8), dataOffset);
        return bytes;
    }

    private static byte[] BuildUncompressedUnityFsV6Bundle((string Path, byte[] Data, uint Flags)[] entries)
    {
        using var payloadMs = new MemoryStream();
        var nodes = new List<(long Offset, long Size, uint Flags, string Path)>(entries.Length);
        foreach (var (path, data, flags) in entries)
        {
            while ((payloadMs.Position & 15) != 0) payloadMs.WriteByte(0);
            long offset = payloadMs.Position;
            payloadMs.Write(data);
            nodes.Add((offset, data.LongLength, flags, path));
        }
        byte[] payload = payloadMs.ToArray();

        using var tableMs = new MemoryStream();
        tableMs.Write(new byte[16]); // zero hash
        WriteInt32(tableMs, 1, bigEndian: true); // 1 block
        WriteUInt32(tableMs, checked((uint)payload.Length), bigEndian: true);
        WriteUInt32(tableMs, checked((uint)payload.Length), bigEndian: true);
        WriteUInt16(tableMs, 0, bigEndian: true); // None
        WriteInt32(tableMs, nodes.Count, bigEndian: true);
        foreach (var n in nodes)
        {
            WriteInt64(tableMs, n.Offset, bigEndian: true);
            WriteInt64(tableMs, n.Size, bigEndian: true);
            WriteUInt32(tableMs, n.Flags, bigEndian: true);
            tableMs.Write(Encoding.UTF8.GetBytes(n.Path));
            tableMs.WriteByte(0);
        }
        byte[] table = tableMs.ToArray();

        using var headerMs = new MemoryStream();
        headerMs.Write("UnityFS\0"u8);
        WriteUInt32(headerMs, 6u, bigEndian: true);
        headerMs.Write("5.x.x\0"u8);
        headerMs.Write("2022.3.20f1\0"u8);
        long sizeFieldPos = headerMs.Position;
        WriteInt64(headerMs, 0L, bigEndian: true);
        WriteUInt32(headerMs, checked((uint)table.Length), bigEndian: true);
        WriteUInt32(headerMs, checked((uint)table.Length), bigEndian: true);
        WriteUInt32(headerMs, (uint)ArchiveFlags.BlocksAndDirectoryInfoCombined, bigEndian: true);

        byte[] header = headerMs.ToArray();
        long totalSize = header.LongLength + table.LongLength + payload.LongLength;
        BinaryPrimitives.WriteInt64BigEndian(header.AsSpan(checked((int)sizeFieldPos), 8), totalSize);

        byte[] result = new byte[checked((int)totalSize)];
        header.CopyTo(result, 0);
        table.CopyTo(result, header.Length);
        payload.CopyTo(result, header.Length + table.Length);
        return result;
    }

    private static byte[] BuildTextAssetBinary(string name, string text, bool bigEndian)
    {
        using var ms = new MemoryStream();
        WriteAlignedString(ms, name, bigEndian);
        WriteAlignedString(ms, text, bigEndian);
        return ms.ToArray();
    }

    private static byte[] BuildTexture2DBinary(
        string name,
        int width,
        int height,
        TextureFormat format,
        int mipCount,
        byte[] inlinePixels,
        ulong streamOffset,
        uint streamSize,
        string streamPath,
        bool bigEndian)
    {
        using var ms = new MemoryStream();
        WriteAlignedString(ms, name, bigEndian);
        WriteInt32(ms, 4, bigEndian); // m_ForcedFallbackFormat
        ms.WriteByte(0); // m_DownscaleFallback
        ms.WriteByte(0); // m_IsAlphaChannelOptional
        WriteAlign4(ms);

        uint completeSize = inlinePixels.Length > 0 ? checked((uint)inlinePixels.Length) : streamSize;
        WriteInt32(ms, width, bigEndian);
        WriteInt32(ms, height, bigEndian);
        WriteUInt32(ms, completeSize, bigEndian);
        WriteInt32(ms, 0, bigEndian); // m_MipsStripped
        WriteInt32(ms, (int)format, bigEndian);
        WriteInt32(ms, mipCount, bigEndian);

        ms.WriteByte(1); // m_IsReadable
        ms.WriteByte(0); // m_IsPreProcessed
        ms.WriteByte(0); // m_IgnoreMipmapLimit (2022.2+)
        WriteAlign4(ms);
        WriteAlignedString(ms, string.Empty, bigEndian); // m_MipmapLimitGroupName
        ms.WriteByte(0); // m_StreamingMipmaps
        WriteAlign4(ms);
        WriteInt32(ms, 0, bigEndian); // m_StreamingMipmapsPriority

        WriteInt32(ms, 1, bigEndian); // m_ImageCount
        WriteInt32(ms, 2, bigEndian); // m_TextureDimension (2D)

        // GLTextureSettings (2017+ = 6 fields)
        WriteInt32(ms, 1, bigEndian);
        WriteInt32(ms, 1, bigEndian);
        WriteSingle(ms, 0f, bigEndian);
        WriteInt32(ms, 0, bigEndian);
        WriteInt32(ms, 0, bigEndian);
        WriteInt32(ms, 0, bigEndian);

        WriteInt32(ms, 0, bigEndian); // m_LightmapFormat
        WriteInt32(ms, 1, bigEndian); // m_ColorSpace
        WriteInt32(ms, 0, bigEndian); // m_PlatformBlob len (2020.2+)
        WriteAlign4(ms);

        // image data
        WriteInt32(ms, inlinePixels.Length, bigEndian);
        if (inlinePixels.Length > 0)
        {
            ms.Write(inlinePixels);
            WriteAlign4(ms);
        }

        // m_StreamData (2020+ => 64-bit offset)
        WriteUInt64(ms, streamOffset, bigEndian);
        WriteUInt32(ms, streamSize, bigEndian);
        WriteAlignedString(ms, streamPath, bigEndian);
        return ms.ToArray();
    }

    private static byte[] BuildAudioClipBinary(
        string name,
        int channels,
        int frequency,
        int bitsPerSample,
        float lengthSeconds,
        string sourcePath,
        ulong offset,
        ulong size,
        AudioCompressionFormat compressionFormat,
        byte[]? inlinePayload,
        bool bigEndian)
    {
        using var ms = new MemoryStream();
        WriteAlignedString(ms, name, bigEndian);
        WriteInt32(ms, 0, bigEndian); // m_LoadType
        WriteInt32(ms, channels, bigEndian);
        WriteInt32(ms, frequency, bigEndian);
        WriteInt32(ms, bitsPerSample, bigEndian);
        WriteSingle(ms, lengthSeconds, bigEndian);
        ms.Write([0, 0, 0, 0]); // m_IsTrackerFormat + m_Ambisonic + pad
        WriteInt32(ms, 0, bigEndian); // m_SubsoundIndex
        ms.Write([1, 0, 0, 0]); // m_PreloadAudioData + m_LoadInBackground + m_Legacy3D + pad
        WriteAlignedString(ms, sourcePath, bigEndian);
        WriteUInt64(ms, offset, bigEndian);
        WriteUInt64(ms, size, bigEndian);
        WriteInt32(ms, (int)compressionFormat, bigEndian);
        if (inlinePayload is { Length: > 0 })
        {
            ms.Write(inlinePayload);
        }
        return ms.ToArray();
    }

    private static byte[] BuildMaterialBinary(string name, long shaderPathId, bool bigEndian)
    {
        using var ms = new MemoryStream();
        WriteAlignedString(ms, name, bigEndian);
        WriteInt32(ms, 0, bigEndian); // m_Shader.m_FileID
        WriteInt64(ms, shaderPathId, bigEndian); // m_Shader.m_PathID
        WriteInt32(ms, 1, bigEndian); // m_ValidKeywords count
        WriteAlignedString(ms, "_OLD_KW", bigEndian);
        WriteInt32(ms, 0, bigEndian); // m_InvalidKeywords count
        WriteUInt32(ms, 4u, bigEndian); // m_LightmapFlags
        ms.WriteByte(0); // m_EnableInstancingVariants
        ms.WriteByte(0); // m_DoubleSidedGI
        WriteAlign4(ms);
        WriteInt32(ms, 2000, bigEndian); // m_CustomRenderQueue
        WriteInt32(ms, 0, bigEndian); // stringTagMap
        WriteInt32(ms, 0, bigEndian); // disabledShaderPasses

        // m_SavedProperties: m_TexEnvs, m_Ints, m_Floats, m_Colors
        WriteInt32(ms, 1, bigEndian);
        WriteAlignedString(ms, "_MainTex", bigEndian);
        WriteInt32(ms, 0, bigEndian);
        WriteInt64(ms, 10L, bigEndian);
        WriteSingle(ms, 1f, bigEndian);
        WriteSingle(ms, 1f, bigEndian);
        WriteSingle(ms, 0f, bigEndian);
        WriteSingle(ms, 0f, bigEndian);

        WriteInt32(ms, 1, bigEndian);
        WriteAlignedString(ms, "_StencilRef", bigEndian);
        WriteInt32(ms, 0, bigEndian);

        WriteInt32(ms, 1, bigEndian);
        WriteAlignedString(ms, "_Glossiness", bigEndian);
        WriteSingle(ms, 0.5f, bigEndian);

        WriteInt32(ms, 1, bigEndian);
        WriteAlignedString(ms, "_Color", bigEndian);
        WriteSingle(ms, 1f, bigEndian);
        WriteSingle(ms, 1f, bigEndian);
        WriteSingle(ms, 1f, bigEndian);
        WriteSingle(ms, 1f, bigEndian);

        WriteInt32(ms, 0, bigEndian); // m_BuildTextureStacks (2020.1+)
        return ms.ToArray();
    }

    private static byte[] BuildAnimationClipBinary(string name, bool bigEndian)
    {
        using var ms = new MemoryStream();
        WriteAlignedString(ms, name, bigEndian);
        ms.WriteByte(0); // m_Legacy
        ms.WriteByte(0); // m_Compressed
        ms.WriteByte(1); // m_UseHighQualityCurve
        WriteAlign4(ms);

        // 7 empty curve arrays: Rotation, CompressedRotation, Euler, Position, Scale, Float, PPtr
        for (int i = 0; i < 7; i++) WriteInt32(ms, 0, bigEndian);

        WriteSingle(ms, 30f, bigEndian); // m_SampleRate
        WriteInt32(ms, 0, bigEndian); // m_WrapMode
        for (int i = 0; i < 6; i++) WriteSingle(ms, 0f, bigEndian); // m_Bounds (AABB)

        WriteUInt32(ms, 0u, bigEndian); // m_MuscleClipSize

        // m_DeltaPose (HumanPose)
        WriteIdentityXForm(ms, bigEndian); // m_RootX
        for (int i = 0; i < 7; i++) WriteSingle(ms, 0f, bigEndian); // m_LookAtPosition(3) + m_LookAtWeight(4)
        WriteInt32(ms, 0, bigEndian); // m_GoalArray
        WriteEmptyHandPose(ms, bigEndian); // m_LeftHandPose
        WriteEmptyHandPose(ms, bigEndian); // m_RightHandPose
        WriteInt32(ms, 0, bigEndian); // m_DoFArray
        WriteInt32(ms, 0, bigEndian); // m_TDoFArray

        // m_StartX, m_StopX, m_LeftFootStartX, m_RightFootStartX
        for (int i = 0; i < 4; i++) WriteIdentityXForm(ms, bigEndian);
        for (int i = 0; i < 3; i++) WriteSingle(ms, 0f, bigEndian); // m_AverageSpeed

        // m_Clip (StreamedClip + DenseClip + ConstantClip)
        WriteInt32(ms, 0, bigEndian); // m_StreamedClip.data
        WriteUInt32(ms, 0u, bigEndian); // m_StreamedClip.curveCount
        WriteInt32(ms, 0, bigEndian); // m_DenseClip.m_FrameCount
        WriteUInt32(ms, 0u, bigEndian); // m_DenseClip.m_CurveCount
        WriteSingle(ms, 30f, bigEndian); // m_DenseClip.m_SampleRate
        WriteSingle(ms, 0f, bigEndian); // m_DenseClip.m_BeginTime
        WriteInt32(ms, 0, bigEndian); // m_DenseClip.m_SampleArray
        WriteInt32(ms, 0, bigEndian); // m_ConstantClip.data

        // m_StartTime, m_StopTime, m_OrientationOffsetY, m_Level, m_CycleOffset, m_AverageAngularSpeed
        for (int i = 0; i < 6; i++) WriteSingle(ms, 0f, bigEndian);
        WriteInt32(ms, 0, bigEndian); // m_IndexArray
        WriteInt32(ms, 0, bigEndian); // m_ValueArrayDelta
        WriteInt32(ms, 0, bigEndian); // m_ValueArrayReferencePose

        // 11 muscle booleans + 1 byte pad
        ms.Write(new byte[12]);

        // m_ClipBindingConstant: genericBindings + pptrCurveMapping
        WriteInt32(ms, 0, bigEndian);
        WriteInt32(ms, 0, bigEndian);

        // m_HasGenericRootTransform, m_HasMotionFloatCurves + align
        ms.Write([0, 0, 0, 0]);

        // m_Events + align
        WriteInt32(ms, 0, bigEndian);
        WriteAlign4(ms);
        return ms.ToArray();
    }

    private static byte[] BuildMeshBinary(
        string name,
        int vertexCount,
        uint[] indices,
        bool use32BitIndices,
        byte[]? inlineVertices,
        ulong streamOffset,
        uint streamSize,
        string streamPath,
        bool includeUnity6000LodInfo,
        bool bigEndian)
    {
        using var ms = new MemoryStream();
        WriteAlignedString(ms, name, bigEndian);

        // m_SubMeshes (1 submesh)
        WriteInt32(ms, 1, bigEndian);
        WriteUInt32(ms, 0u, bigEndian); // firstByte
        WriteUInt32(ms, checked((uint)indices.Length), bigEndian);
        WriteInt32(ms, 0, bigEndian); // Triangles
        WriteUInt32(ms, 0u, bigEndian); // baseVertex
        WriteUInt32(ms, 0u, bigEndian); // firstVertex
        WriteUInt32(ms, checked((uint)vertexCount), bigEndian);
        for (int i = 0; i < 6; i++) WriteSingle(ms, 0f, bigEndian); // localAABB

        // m_Shapes (4 empty arrays) + BindPose + BoneNameHashes + RootBoneNameHash + BonesAABB + VariableBoneCountWeights
        for (int i = 0; i < 9; i++) WriteInt32(ms, 0, bigEndian);

        // m_MeshCompression + m_IsReadable + m_KeepVertices + m_KeepIndices
        ms.Write([0, 1, 1, 1]);

        // m_IndexFormat + m_IndexBuffer
        WriteInt32(ms, use32BitIndices ? 1 : 0, bigEndian);
        int idxByteLen = checked(indices.Length * (use32BitIndices ? 4 : 2));
        WriteInt32(ms, idxByteLen, bigEndian);
        foreach (uint idx in indices)
        {
            if (use32BitIndices) WriteUInt32(ms, idx, bigEndian);
            else WriteUInt16(ms, checked((ushort)idx), bigEndian);
        }
        WriteAlign4(ms);

        // m_VertexData: 14 channels (channel 0 = Position Floatx3 at offset 0, channel 1 = Normal Floatx3 at offset 12)
        WriteUInt32(ms, checked((uint)vertexCount), bigEndian);
        WriteInt32(ms, 14, bigEndian);
        ms.Write([0, 0, 0, 3]);   // ch 0: Position
        ms.Write([0, 12, 0, 3]);  // ch 1: Normal
        for (int ch = 2; ch < 14; ch++) ms.Write([0, 0, 0, 0]);
        int inlineLen = inlineVertices?.Length ?? 0;
        WriteInt32(ms, inlineLen, bigEndian);
        if (inlineLen > 0)
        {
            ms.Write(inlineVertices!);
        }
        WriteAlign4(ms);

        // m_CompressedMesh (empty)
        for (int i = 0; i < 4; i++) WriteEmptyPackedFloatVector(ms, bigEndian);
        for (int i = 0; i < 3; i++) WriteEmptyPackedIntVector(ms, bigEndian);
        WriteEmptyPackedFloatVector(ms, bigEndian);
        for (int i = 0; i < 2; i++) WriteEmptyPackedIntVector(ms, bigEndian);
        WriteUInt32(ms, 0u, bigEndian); // m_UVInfo

        // m_LocalAABB
        for (int i = 0; i < 6; i++) WriteSingle(ms, 0f, bigEndian);

        // m_MeshUsageFlags + m_CookingOptions (8 bytes for 2022.1+)
        WriteInt32(ms, 0, bigEndian);
        WriteInt32(ms, 0, bigEndian);

        // m_BakedConvexCollisionMesh + m_BakedTriangleCollisionMesh
        WriteInt32(ms, 0, bigEndian);
        WriteInt32(ms, 0, bigEndian);

        // m_MeshMetrics[0..1]
        WriteSingle(ms, 0f, bigEndian);
        WriteSingle(ms, 0f, bigEndian);

        // m_StreamData (2020+ => 64-bit offset)
        WriteUInt64(ms, streamOffset, bigEndian);
        WriteUInt32(ms, streamSize, bigEndian);
        WriteAlignedString(ms, streamPath, bigEndian);

        if (includeUnity6000LodInfo)
        {
            WriteSingle(ms, 0f, bigEndian); // slope
            WriteSingle(ms, 0f, bigEndian); // bias
            WriteInt32(ms, 1, bigEndian);   // numLevels
            WriteInt32(ms, 1, bigEndian);   // 1 submesh
            WriteInt32(ms, 1, bigEndian);   // 1 level
            WriteUInt32(ms, 0u, bigEndian);
            WriteUInt32(ms, 0u, bigEndian);
        }

        return ms.ToArray();
    }

    private static byte[] PackPosNormVertices(float[] positions, float[] normals, bool bigEndian)
    {
        int vertexCount = positions.Length / 3;
        byte[] buffer = new byte[vertexCount * 24];
        for (int v = 0; v < vertexCount; v++)
        {
            int row = v * 24;
            WriteSingleSpan(buffer.AsSpan(row + 0, 4), positions[v * 3 + 0], bigEndian);
            WriteSingleSpan(buffer.AsSpan(row + 4, 4), positions[v * 3 + 1], bigEndian);
            WriteSingleSpan(buffer.AsSpan(row + 8, 4), positions[v * 3 + 2], bigEndian);
            WriteSingleSpan(buffer.AsSpan(row + 12, 4), normals[v * 3 + 0], bigEndian);
            WriteSingleSpan(buffer.AsSpan(row + 16, 4), normals[v * 3 + 1], bigEndian);
            WriteSingleSpan(buffer.AsSpan(row + 20, 4), normals[v * 3 + 2], bigEndian);
        }
        return buffer;
    }

    private static byte[] BuildPcm16Wav(int sampleRate, int channels, int frameCount)
    {
        int dataSize = checked(frameCount * channels * 2);
        byte[] wav = new byte[44 + dataSize];
        "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4, 4), checked((uint)(36 + dataSize)));
        "WAVE"u8.CopyTo(wav.AsSpan(8, 4));
        "fmt "u8.CopyTo(wav.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(16, 4), 16u);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(20, 2), 1); // PCM
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(22, 2), checked((ushort)channels));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(24, 4), checked((uint)sampleRate));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(28, 4), checked((uint)(sampleRate * channels * 2)));
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(32, 2), checked((ushort)(channels * 2)));
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(34, 2), 16);
        "data"u8.CopyTo(wav.AsSpan(36, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(40, 4), checked((uint)dataSize));

        for (int f = 0; f < frameCount; f++)
        {
            short sample = (short)(Math.Sin(2.0 * Math.PI * 440.0 * f / sampleRate) * 16000.0);
            for (int c = 0; c < channels; c++)
            {
                int pos = 44 + (f * channels + c) * 2;
                BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(pos, 2), sample);
            }
        }
        return wav;
    }

    private static void WriteIdentityXForm(Stream s, bool bigEndian)
    {
        WriteSingle(s, 0f, bigEndian); WriteSingle(s, 0f, bigEndian); WriteSingle(s, 0f, bigEndian);
        WriteSingle(s, 0f, bigEndian); WriteSingle(s, 0f, bigEndian); WriteSingle(s, 0f, bigEndian); WriteSingle(s, 1f, bigEndian);
        WriteSingle(s, 1f, bigEndian); WriteSingle(s, 1f, bigEndian); WriteSingle(s, 1f, bigEndian);
    }

    private static void WriteEmptyHandPose(Stream s, bool bigEndian)
    {
        WriteIdentityXForm(s, bigEndian);
        WriteInt32(s, 0, bigEndian);
        for (int i = 0; i < 4; i++) WriteSingle(s, 0f, bigEndian);
    }

    private static void WriteEmptyPackedFloatVector(Stream s, bool bigEndian)
    {
        WriteUInt32(s, 0u, bigEndian);
        WriteSingle(s, 0f, bigEndian);
        WriteSingle(s, 0f, bigEndian);
        WriteInt32(s, 0, bigEndian);
        s.WriteByte(0);
        WriteAlign4(s);
    }

    private static void WriteEmptyPackedIntVector(Stream s, bool bigEndian)
    {
        WriteUInt32(s, 0u, bigEndian);
        WriteInt32(s, 0, bigEndian);
        s.WriteByte(0);
        WriteAlign4(s);
    }

    private static void WriteAlign4(Stream s)
    {
        while ((s.Position & 3) != 0) s.WriteByte(0);
    }

    private static void WriteAlignedString(Stream s, string value, bool bigEndian)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(value);
        WriteInt32(s, utf8.Length, bigEndian);
        if (utf8.Length > 0) s.Write(utf8);
        WriteAlign4(s);
    }

    private static void WriteInt16(Stream s, short v, bool bigEndian)
    {
        Span<byte> buf = stackalloc byte[2];
        if (bigEndian) BinaryPrimitives.WriteInt16BigEndian(buf, v);
        else BinaryPrimitives.WriteInt16LittleEndian(buf, v);
        s.Write(buf);
    }

    private static void WriteUInt16(Stream s, ushort v, bool bigEndian)
    {
        Span<byte> buf = stackalloc byte[2];
        if (bigEndian) BinaryPrimitives.WriteUInt16BigEndian(buf, v);
        else BinaryPrimitives.WriteUInt16LittleEndian(buf, v);
        s.Write(buf);
    }

    private static void WriteInt32(Stream s, int v, bool bigEndian)
    {
        Span<byte> buf = stackalloc byte[4];
        if (bigEndian) BinaryPrimitives.WriteInt32BigEndian(buf, v);
        else BinaryPrimitives.WriteInt32LittleEndian(buf, v);
        s.Write(buf);
    }

    private static void WriteUInt32(Stream s, uint v, bool bigEndian)
    {
        Span<byte> buf = stackalloc byte[4];
        if (bigEndian) BinaryPrimitives.WriteUInt32BigEndian(buf, v);
        else BinaryPrimitives.WriteUInt32LittleEndian(buf, v);
        s.Write(buf);
    }

    private static void WriteInt64(Stream s, long v, bool bigEndian)
    {
        Span<byte> buf = stackalloc byte[8];
        if (bigEndian) BinaryPrimitives.WriteInt64BigEndian(buf, v);
        else BinaryPrimitives.WriteInt64LittleEndian(buf, v);
        s.Write(buf);
    }

    private static void WriteUInt64(Stream s, ulong v, bool bigEndian)
    {
        Span<byte> buf = stackalloc byte[8];
        if (bigEndian) BinaryPrimitives.WriteUInt64BigEndian(buf, v);
        else BinaryPrimitives.WriteUInt64LittleEndian(buf, v);
        s.Write(buf);
    }

    private static void WriteSingle(Stream s, float v, bool bigEndian)
    {
        Span<byte> buf = stackalloc byte[4];
        WriteSingleSpan(buf, v, bigEndian);
        s.Write(buf);
    }

    private static void WriteSingleSpan(Span<byte> dst, float v, bool bigEndian)
    {
        if (bigEndian) BinaryPrimitives.WriteSingleBigEndian(dst, v);
        else BinaryPrimitives.WriteSingleLittleEndian(dst, v);
    }
}
