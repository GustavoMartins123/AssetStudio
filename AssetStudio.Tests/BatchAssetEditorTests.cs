#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using AssetStudio.CLI;
using AssetStudio.Editing;
using SkiaSharp;
using Xunit;

namespace AssetStudio.Tests;

[Collection("ResourceReaderXorHeuristic")]
public sealed class BatchAssetEditorTests
{
    private const string FixtureEntry = "CAB-5976fa93cd5840156543c9067460ab4e";
    private static readonly byte[] UnityFsPrefix = "UnityFS\0"u8.ToArray();

    private static string Fixture60005Bundle =>
        UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");

    private static string Fixture60005PlayerAssets =>
        UnityFixtureCorpus.File("6000.5/player-mono/sharedassets0.assets");

    private static string Fixture60005SineWav =>
        UnityFixtureCorpus.File("6000.5/fixture/Truth/sine_mono.wav");

    [Fact]
    public void WriteBundleBatchEditedCopy_PatchesAllSevenAssetTypesAndAccumulatesStreamedSidecarsInOnePass()
    {
        var temp = Directory.CreateTempSubdirectory("as-batch-bundle-all-");
        try
        {
            byte[] sourceBefore = File.ReadAllBytes(Fixture60005Bundle);
            var originalRawObjects = ReadAllRawObjects(Fixture60005Bundle);
            var untouchedTextures = new Dictionary<long, (StreamingInfo Stream, byte[] Pixels)>();

            long textPathId;
            long matPathId;
            long mbPathId;
            long tex1PathId;
            long tex2PathId;
            long meshPathId;
            long audioSinePathId;
            long audioStereoPathId;
            long animPathId;
            byte[] originalStereoWav;
            string animYamlPath = Path.Combine(temp.FullName, "batch_clip.anim");

            using (var origAm = new AssetsManager())
            {
                origAm.LoadFiles(Fixture60005Bundle);
                var sf = Assert.Single(origAm.assetsFileList);

                textPathId = sf.Objects.OfType<TextAsset>().First().m_PathID;
                matPathId = sf.Objects.OfType<Material>().First(m => m.m_Name == "fixture_standard").m_PathID;
                mbPathId = sf.Objects.OfType<MonoBehaviour>().Single(m => m.m_PathID == 2257676177298787208L).m_PathID;

                var textures = sf.Objects.OfType<Texture2D>().Take(2).ToArray();
                Assert.Equal(2, textures.Length);
                tex1PathId = textures[0].m_PathID;
                tex2PathId = textures[1].m_PathID;
                foreach (var texture in sf.Objects.OfType<Texture2D>().Skip(2))
                    if (texture.m_StreamData is { size: > 0 } stream)
                        untouchedTextures.Add(texture.m_PathID, (stream, texture.image_data.GetData()));

                meshPathId = sf.Objects.OfType<Mesh>().First(m => (m.m_BindPose?.Length ?? 0) == 0).m_PathID;

                var sineClip = sf.Objects.OfType<AudioClip>().Single(a => a.m_Name == "sine_pcm");
                var stereoClip = sf.Objects.OfType<AudioClip>().Single(a => a.m_Name == "stereo_pcm");
                audioSinePathId = sineClip.m_PathID;
                audioStereoPathId = stereoClip.m_PathID;
                originalStereoWav = AssetExportHelper.PrepareAudioExport(
                    stereoClip,
                    stereoClip.m_AudioData.GetData(),
                    Fsb5ExportMode.Wav).Data;

                var anim = sf.Objects.OfType<AnimationClip>().Single(a => a.m_Name == "fixture_move");
                animPathId = anim.m_PathID;
                Assert.True(AssetExportHelper.ExportAnimationClipToFile(
                    anim,
                    animYamlPath,
                    AssetExportHelper.BuildBonePathHash(origAm.assetsFileList),
                    AssetExportHelper.BuildMorphChannelNames(origAm.assetsFileList)));
            }

            // Prepare replacement payloads for every asset type
            byte[] newTextBytes = Encoding.UTF8.GetBytes("Batch single-pass verified text payload " + new string('X', 256));

            var matSpec = new MaterialEditSpec
            {
                Colors = new Dictionary<string, Color>
                {
                    ["_Color"] = new Color(0.2f, 0.6f, 0.9f, 1.0f)
                },
                Floats = new Dictionary<string, float>
                {
                    ["_Metallic"] = 0.75f,
                    ["_Glossiness"] = 0.35f
                },
                CustomRenderQueue = 2600
            };

            var mbPatches = new MonoBehaviourFieldPatch[]
            {
                new("intValue", "4321"),
                new("text", "batch_monobehaviour_string"),
                new("nested.tag", "batch_nested_tag")
            };

            byte[] tex1Pixels = CreateSolidRgbaPixels(8, 8, 220, 40, 30, 255);
            var tex1Spec = Texture2DReplacementSpec.FromRgba32(8, 8, tex1Pixels, generateMipmaps: true, writeToStreamedResS: true);

            byte[] tex2Pixels = CreateSolidRgbaPixels(4, 4, 30, 210, 120, 200);
            var tex2Spec = Texture2DReplacementSpec.FromRgba32(4, 4, tex2Pixels, generateMipmaps: false, writeToStreamedResS: true);

            var meshSpec = BuildTriangleMeshSpec(scale: 2.5f, writeToStreamedResS: true);

            var audioSpec = AudioClipReplacementSpec.FromWavFile(Fixture60005SineWav, writeToStreamedResource: true);

            string modifiedAnimYaml = File.ReadAllText(animYamlPath)
                .Replace("m_SampleRate: 60", "m_SampleRate: 24", StringComparison.Ordinal);
            var animSpec = AnimationClipReplacementSpec.FromUnityAnimYaml(modifiedAnimYaml);

            // Use null SerializedEntryName to verify single-entry auto-resolution
            var operations = new BatchEditOperation[]
            {
                new BatchTextAssetEdit(null, textPathId, newTextBytes),
                new BatchMaterialEdit(null, matPathId, matSpec),
                new BatchMonoBehaviourEdit(null, mbPathId, mbPatches),
                new BatchTexture2DEdit(null, tex1PathId, tex1Spec),
                new BatchTexture2DEdit(null, tex2PathId, tex2Spec),
                new BatchMeshEdit(null, meshPathId, meshSpec),
                new BatchAudioClipEdit(null, audioSinePathId, audioSpec),
                new BatchAnimationClipEdit(null, animPathId, animSpec)
            };

            string outputBundle = Path.Combine(temp.FullName, "batch_all_7_types.bundle");
            BatchEditResult result = BatchAssetEditor.WriteBundleBatchEditedCopy(
                Fixture60005Bundle,
                operations,
                outputBundle,
                UnityFsCompressionMode.Lz4HC);

            // Source bundle untouched
            Assert.Equal(sourceBefore, File.ReadAllBytes(Fixture60005Bundle));

            // Exact batch result metadata: 8 operations across 3 entries (CAB + .resS + .resource)
            Assert.Equal(Path.GetFullPath(outputBundle), result.OutputFilePath);
            Assert.Equal(8, result.AppliedOperationCount);
            Assert.Equal(8, result.AppliedOperations.Count);
            Assert.Equal(3, result.ModifiedEntryCount);
            Assert.Equal(2, result.SidecarPaths.Count);
            Assert.NotNull(result.BundleRepackResult);
            Assert.Equal(UnityFsCompressionMode.Lz4HC, result.BundleRepackResult!.CompressionMode);
            Assert.Null(result.BundleRepackResult.ReEncryptedProfileId);

            // Reload edited bundle and verify every modified asset + byte-identical untouched siblings
            using var verifyAm = new AssetsManager();
            verifyAm.LoadFiles(outputBundle);
            var verifySf = Assert.Single(verifyAm.assetsFileList);
            Assert.Equal(originalRawObjects.Count, verifySf.Objects.Count);

            var editedText = verifySf.Objects.OfType<TextAsset>().Single(t => t.m_PathID == textPathId);
            Assert.Equal(newTextBytes, editedText.m_Script);

            var editedMat = verifySf.Objects.OfType<Material>().Single(m => m.m_PathID == matPathId);
            Assert.Equal(2600, editedMat.m_CustomRenderQueue);
            Assert.Equal(new Color(0.2f, 0.6f, 0.9f, 1.0f), editedMat.m_SavedProperties.m_Colors.Single(kv => kv.Key == "_Color").Value);
            Assert.Equal(0.75f, editedMat.m_SavedProperties.m_Floats.Single(kv => kv.Key == "_Metallic").Value);
            Assert.Equal(0.35f, editedMat.m_SavedProperties.m_Floats.Single(kv => kv.Key == "_Glossiness").Value);

            var editedMb = verifySf.Objects.OfType<MonoBehaviour>().Single(m => m.m_PathID == mbPathId);
            var mbTree = editedMb.ToType()!;
            Assert.Equal(4321, Convert.ToInt32(mbTree["intValue"], CultureInfo.InvariantCulture));
            Assert.Equal("batch_monobehaviour_string", mbTree["text"]);
            Assert.Equal("batch_nested_tag", Assert.IsType<OrderedDictionary>(mbTree["nested"])["tag"]);

            // Both streamed textures and streamed mesh must have distinct non-overlapping .resS ranges
            var editedTex1 = verifySf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == tex1PathId);
            var editedTex2 = verifySf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == tex2PathId);
            var editedMesh = verifySf.Objects.OfType<Mesh>().Single(m => m.m_PathID == meshPathId);
            Assert.Equal(tex1Spec.ImageData, editedTex1.image_data.GetData());
            Assert.Equal(tex2Spec.ImageData, editedTex2.image_data.GetData());
            Assert.NotNull(editedTex1.m_StreamData);
            Assert.NotNull(editedTex2.m_StreamData);
            Assert.NotNull(editedMesh.m_StreamData);
            Assert.True(editedTex2.m_StreamData!.offset >= editedTex1.m_StreamData!.offset + editedTex1.m_StreamData.size);
            Assert.True(editedMesh.m_StreamData!.offset >= editedTex2.m_StreamData.offset + editedTex2.m_StreamData.size);

            editedMesh.EnsureProcessed();
            Assert.Equal(meshSpec.VertexCount, editedMesh.m_VertexCount);
            Assert.Equal(meshSpec.Indices.Length, editedMesh.m_Indices.Count);
            Assert.Equal(meshSpec.Positions[3], editedMesh.m_Vertices![3], precision: 4);

            var editedAudio = verifySf.Objects.OfType<AudioClip>().Single(a => a.m_PathID == audioSinePathId);
            Assert.Equal(audioSpec.PayloadBytes, editedAudio.m_AudioData.GetData());

            var untouchedStereo = verifySf.Objects.OfType<AudioClip>().Single(a => a.m_PathID == audioStereoPathId);
            var (_, stereoWavAfter) = AssetExportHelper.PrepareAudioExport(
                untouchedStereo,
                untouchedStereo.m_AudioData.GetData(),
                Fsb5ExportMode.Wav);
            Assert.Equal(originalStereoWav, stereoWavAfter);

            var editedAnim = verifySf.Objects.OfType<AnimationClip>().Single(a => a.m_PathID == animPathId);
            Assert.Equal(24f, editedAnim.m_SampleRate);

            // Compaction can change the offset of an untouched texture. Its pixels
            // and every other byte of its object must be identical.
            var editedPathIds = new HashSet<long>
            {
                textPathId, matPathId, mbPathId, tex1PathId, tex2PathId, meshPathId, audioSinePathId, animPathId
            };
            var editedRawObjects = ReadAllRawObjects(outputBundle);
            foreach (var (pathId, origBytes) in originalRawObjects)
            {
                if (!editedPathIds.Contains(pathId))
                {
                    if (untouchedTextures.TryGetValue(pathId, out var original))
                    {
                        var texture = verifySf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == pathId);
                        var stream = Assert.IsType<StreamingInfo>(texture.m_StreamData);
                        Assert.Equal(original.Pixels, texture.image_data.GetData());
                        int field = origBytes.AsSpan().LastIndexOf(Encoding.UTF8.GetBytes(original.Stream.path)) - 16;
                        Assert.Equal(original.Stream.offset, BinaryPrimitives.ReadInt64LittleEndian(origBytes.AsSpan(field)));
                        BinaryPrimitives.WriteInt64LittleEndian(origBytes.AsSpan(field), stream.offset);
                    }
                    Assert.Equal(origBytes, editedRawObjects[pathId]);
                }
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void WriteBundleBatchEditedCopy_Aes256CbcEncryptedBundle_SinglePassDecryptEditReEncryptRoundTrip()
    {
        var temp = Directory.CreateTempSubdirectory("as-batch-encrypted-");
        var profile = new DecryptionProfile
        {
            Id = "test-batch-aes256-cbc-" + Guid.NewGuid().ToString("N")[..8],
            Enabled = true,
            Algorithm = "aes-cbc",
            KeyHex = "0123456789ABCDEF0123456789ABCDEF1032547698BADCFE1032547698BADCFE",
            IvHex = "A0A1A2A3A4A5A6A7A8A9AAABACADAEAF",
            Padding = "pkcs7",
            ValidateUnityHeader = true
        };

        try
        {
            long textPathId;
            long matPathId;
            long mbPathId;
            long texPathId;
            var originalRawObjects = ReadAllRawObjects(Fixture60005Bundle);

            using (var origAm = new AssetsManager())
            {
                origAm.LoadFiles(Fixture60005Bundle);
                var sf = Assert.Single(origAm.assetsFileList);
                textPathId = sf.Objects.OfType<TextAsset>().First().m_PathID;
                matPathId = sf.Objects.OfType<Material>().First(m => m.m_Name == "fixture_standard").m_PathID;
                mbPathId = sf.Objects.OfType<MonoBehaviour>().Single(m => m.m_PathID == 2257676177298787208L).m_PathID;
                texPathId = sf.Objects.OfType<Texture2D>().First().m_PathID;
            }

            byte[] plainBundleBytes = File.ReadAllBytes(Fixture60005Bundle);
            string encryptedSourcePath = Path.Combine(temp.FullName, "encrypted_source.bundle");
            Assert.True(
                SymmetricBundleEncryptor.TryEncrypt(
                    plainBundleBytes,
                    profile,
                    encryptedSourcePath,
                    ReadOnlySpan<byte>.Empty,
                    out byte[] encryptedBytes,
                    out string? encErr),
                encErr);
            Assert.False(encryptedBytes.AsSpan(0, UnityFsPrefix.Length).SequenceEqual(UnityFsPrefix));
            File.WriteAllBytes(encryptedSourcePath, encryptedBytes);

            byte[] newText = Encoding.UTF8.GetBytes("Encrypted multi-asset batch payload");
            var matSpec = new MaterialEditSpec
            {
                Floats = new Dictionary<string, float> { ["_Metallic"] = 0.9f },
                CustomRenderQueue = 2750
            };
            var mbPatches = new[] { new MonoBehaviourFieldPatch("intValue", "8888") };
            var texSpec = Texture2DReplacementSpec.FromRgba32(
                4,
                4,
                CreateSolidRgbaPixels(4, 4, 10, 90, 240, 255),
                generateMipmaps: false,
                writeToStreamedResS: true);

            DecryptionHelper.RegisterProfile(profile);
            try
            {
                string encryptedOutPath = Path.Combine(temp.FullName, "encrypted_batch_out.bundle");
                var result = BatchAssetEditor.WriteBundleBatchEditedCopy(
                    encryptedSourcePath,
                    new BatchEditOperation[]
                    {
                        new BatchTextAssetEdit(FixtureEntry, textPathId, newText),
                        new BatchMaterialEdit(FixtureEntry, matPathId, matSpec),
                        new BatchMonoBehaviourEdit(FixtureEntry, mbPathId, mbPatches),
                        new BatchTexture2DEdit(FixtureEntry, texPathId, texSpec)
                    },
                    encryptedOutPath,
                    UnityFsCompressionMode.Lz4HC);

                Assert.Equal(4, result.AppliedOperationCount);
                Assert.Equal(2, result.ModifiedEntryCount); // CAB + .resS
                Assert.NotNull(result.BundleRepackResult);
                Assert.Equal(profile.Id, result.BundleRepackResult!.ReEncryptedProfileId);

                byte[] outputBytes = File.ReadAllBytes(encryptedOutPath);
                Assert.False(outputBytes.AsSpan(0, UnityFsPrefix.Length).SequenceEqual(UnityFsPrefix));
                Assert.Equal(
                    result.BundleRepackResult.UncompressedPayloadCrc32,
                    UnityFsBundleRepacker.ComputeBundleUncompressedCrc32(encryptedOutPath));

                using var verifyAm = new AssetsManager();
                verifyAm.LoadFiles(encryptedOutPath);
                var sf = Assert.Single(verifyAm.assetsFileList);
                Assert.Equal(originalRawObjects.Count, sf.Objects.Count);

                Assert.Equal(newText, sf.Objects.OfType<TextAsset>().Single(t => t.m_PathID == textPathId).m_Script);
                var mat = sf.Objects.OfType<Material>().Single(m => m.m_PathID == matPathId);
                Assert.Equal(2750, mat.m_CustomRenderQueue);
                Assert.Equal(0.9f, mat.m_SavedProperties.m_Floats.Single(kv => kv.Key == "_Metallic").Value);
                Assert.Equal(
                    8888,
                    Convert.ToInt32(sf.Objects.OfType<MonoBehaviour>().Single(m => m.m_PathID == mbPathId).ToType()!["intValue"], CultureInfo.InvariantCulture));
                Assert.Equal(texSpec.ImageData, sf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == texPathId).image_data.GetData());
            }
            finally
            {
                DecryptionHelper.RemoveProfile(profile.Id);
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void WriteStandaloneBatchEditedCopy_EditsMultipleAssetsAndAccumulatesStreamedSidecar()
    {
        var temp = Directory.CreateTempSubdirectory("as-batch-standalone-");
        try
        {
            long tex1PathId;
            long tex2PathId;
            long? siblingTexPathId = null;
            byte[]? originalSiblingTexBytes = null;
            long? matPathId;

            using (var origAm = new AssetsManager())
            {
                origAm.LoadFiles(Fixture60005PlayerAssets);
                var sf = Assert.Single(origAm.assetsFileList);
                var textures = sf.Objects.OfType<Texture2D>().ToArray();
                Assert.True(textures.Length >= 2, "Expected at least 2 Texture2D assets in standalone player fixture.");
                tex1PathId = textures[0].m_PathID;
                tex2PathId = textures[1].m_PathID;
                if (textures.Length >= 3)
                {
                    siblingTexPathId = textures[2].m_PathID;
                    originalSiblingTexBytes = textures[2].image_data.GetData();
                }

                matPathId = sf.Objects.OfType<Material>().FirstOrDefault()?.m_PathID;
            }

            var tex1Spec = Texture2DReplacementSpec.FromRgba32(
                8, 8, CreateSolidRgbaPixels(8, 8, 250, 100, 20, 255), generateMipmaps: true, writeToStreamedResS: true);
            var tex2Spec = Texture2DReplacementSpec.FromRgba32(
                4, 4, CreateSolidRgbaPixels(4, 4, 20, 150, 250, 255), generateMipmaps: false, writeToStreamedResS: true);

            var operations = new List<BatchEditOperation>
            {
                new BatchTexture2DEdit(null, tex1PathId, tex1Spec),
                new BatchTexture2DEdit(null, tex2PathId, tex2Spec)
            };
            if (matPathId.HasValue)
            {
                operations.Add(new BatchMaterialEdit(
                    null,
                    matPathId.Value,
                    new MaterialEditSpec { CustomRenderQueue = 2900 }));
            }

            string outDir = Directory.CreateDirectory(Path.Combine(temp.FullName, "standalone_out")).FullName;
            string outAssets = Path.Combine(outDir, "sharedassets0.assets");

            var result = BatchAssetEditor.WriteStandaloneBatchEditedCopy(
                Fixture60005PlayerAssets,
                operations,
                outAssets);

            Assert.Equal(Path.GetFullPath(outAssets), result.OutputFilePath);
            Assert.Equal(operations.Count, result.AppliedOperationCount);
            Assert.Equal(2, result.ModifiedEntryCount); // serialized file + .resS sidecar
            Assert.Null(result.BundleRepackResult);
            string sidecarPath = Assert.Single(result.SidecarPaths);
            Assert.True(File.Exists(sidecarPath));

            using (var checkAm = new AssetsManager())
            {
                checkAm.LoadFiles(outAssets);
                var sf = Assert.Single(checkAm.assetsFileList);
                var editedTex1 = sf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == tex1PathId);
                var editedTex2 = sf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == tex2PathId);
                Assert.Equal(tex1Spec.ImageData, editedTex1.image_data.GetData());
                Assert.Equal(tex2Spec.ImageData, editedTex2.image_data.GetData());
                Assert.True(editedTex2.m_StreamData!.offset >= editedTex1.m_StreamData!.offset + editedTex1.m_StreamData.size);

                if (siblingTexPathId.HasValue && originalSiblingTexBytes != null)
                {
                    var sibling = sf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == siblingTexPathId.Value);
                    Assert.Equal(originalSiblingTexBytes, sibling.image_data.GetData());
                }

                if (matPathId.HasValue)
                {
                    var editedMat = sf.Objects.OfType<Material>().Single(m => m.m_PathID == matPathId.Value);
                    Assert.Equal(2900, editedMat.m_CustomRenderQueue);
                }
            }

            // Guard checks: empty operations and existing destination file are rejected
            Assert.Throws<ArgumentException>(() =>
                BatchAssetEditor.WriteStandaloneBatchEditedCopy(
                    Fixture60005PlayerAssets,
                    Array.Empty<BatchEditOperation>(),
                    Path.Combine(outDir, "empty.assets")));
            Assert.Throws<IOException>(() =>
                BatchAssetEditor.WriteStandaloneBatchEditedCopy(Fixture60005PlayerAssets, operations, outAssets));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void Cli_EditBatch_PlainAndEncryptedBundles_UpdatesCatalogPreservesBackupAndRecordsHistory()
    {
        var temp = Directory.CreateTempSubdirectory("as-cli-batch-");
        string isolatedDataDir = Directory.CreateDirectory(Path.Combine(temp.FullName, "data_dir")).FullName;
        string? previousDataDir = Environment.GetEnvironmentVariable(DecryptionHelper.UserDataDirectoryVariable);

        var profile = new DecryptionProfile
        {
            Id = "test-cli-batch-aes256-" + Guid.NewGuid().ToString("N")[..8],
            Enabled = true,
            Algorithm = "aes-cbc",
            KeyHex = "AABBCCDDEEFF00112233445566778899FFEEDDCCBBAA99887766554433221100",
            IvHex = "0102030405060708090A0B0C0D0E0F10",
            Padding = "pkcs7",
            ValidateUnityHeader = true
        };

        try
        {
            Environment.SetEnvironmentVariable(DecryptionHelper.UserDataDirectoryVariable, isolatedDataDir);

            long textPathId;
            long matPathId;
            long mbPathId;
            long texPathId;
            long meshPathId;
            long audioPathId;
            long animPathId;

            string specDir = Directory.CreateDirectory(Path.Combine(temp.FullName, "spec_assets")).FullName;
            string animFile = Path.Combine(specDir, "clip.anim");

            using (var origAm = new AssetsManager())
            {
                origAm.LoadFiles(Fixture60005Bundle);
                var sf = Assert.Single(origAm.assetsFileList);
                textPathId = sf.Objects.OfType<TextAsset>().First().m_PathID;
                matPathId = sf.Objects.OfType<Material>().First(m => m.m_Name == "fixture_standard").m_PathID;
                mbPathId = sf.Objects.OfType<MonoBehaviour>().Single(m => m.m_PathID == 2257676177298787208L).m_PathID;
                texPathId = sf.Objects.OfType<Texture2D>().First().m_PathID;
                meshPathId = sf.Objects.OfType<Mesh>().First(m => (m.m_BindPose?.Length ?? 0) == 0).m_PathID;
                audioPathId = sf.Objects.OfType<AudioClip>().Single(a => a.m_Name == "sine_pcm").m_PathID;
                var anim = sf.Objects.OfType<AnimationClip>().Single(a => a.m_Name == "fixture_move");
                animPathId = anim.m_PathID;

                Assert.True(AssetExportHelper.ExportAnimationClipToFile(
                    anim,
                    animFile,
                    AssetExportHelper.BuildBonePathHash(origAm.assetsFileList),
                    AssetExportHelper.BuildMorphChannelNames(origAm.assetsFileList)));
            }

            // Prepare relative files next to batch-spec.json
            File.WriteAllText(Path.Combine(specDir, "replacement.txt"), "CLI batch text file payload", new UTF8Encoding(false));
            WriteTestPng(Path.Combine(specDir, "replacement.png"), 8, 8, (_, _) => new byte[] { 15, 220, 140, 255 });
            WriteMinimalTriangleGlb(Path.Combine(specDir, "triangle.glb"));
            File.Copy(Fixture60005SineWav, Path.Combine(specDir, "sine.wav"));
            File.WriteAllText(
                animFile,
                File.ReadAllText(animFile).Replace("m_SampleRate: 60", "m_SampleRate: 45", StringComparison.Ordinal),
                new UTF8Encoding(false));

            string batchSpecPath = Path.Combine(specDir, "batch-spec.json");
            File.WriteAllText(
                batchSpecPath,
                JsonSerializer.Serialize(new
                {
                    operations = new object[]
                    {
                        new { type = "text", pathId = textPathId, entry = FixtureEntry, file = "replacement.txt" },
                        new
                        {
                            type = "material",
                            pathId = matPathId,
                            colors = new Dictionary<string, float[]> { ["_Color"] = new[] { 0.3f, 0.7f, 0.5f, 1.0f } },
                            floats = new Dictionary<string, float> { ["_Metallic"] = 0.65f },
                            customRenderQueue = 2550
                        },
                        new
                        {
                            type = "monobehaviour",
                            pathId = mbPathId,
                            fields = new Dictionary<string, object>
                            {
                                ["intValue"] = 7777,
                                ["text"] = "cli_batch_mb"
                            }
                        },
                        new { type = "texture", pathId = texPathId, file = "replacement.png", mipmaps = true, streamed = true },
                        new { type = "mesh", pathId = meshPathId, file = "triangle.glb", streamed = true },
                        new { type = "audio", pathId = audioPathId, file = "sine.wav", streamed = true },
                        new { type = "animation", pathId = animPathId, file = "clip.anim" }
                    }
                }, new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false));

            string catalogJson = Path.Combine(temp.FullName, "catalog.json");
            File.WriteAllText(catalogJson, BuildCatalogJsonForTest(("fixture", "cab_fixture", 123u, 456L)), new UTF8Encoding(false));

            // 1. Plain bundle CLI edit-batch with Addressables catalog update
            string plainOutDir = Path.Combine(temp.FullName, "cli_plain_out");
            var plainRes = RunCli(
                "edit-batch",
                Fixture60005Bundle,
                batchSpecPath,
                plainOutDir,
                "--compression", "lz4hc",
                "--catalog", catalogJson);

            Assert.True(plainRes.Exit == CliRunner.ExitSuccess, plainRes.Stderr);
            Assert.Contains("7 operation(s)", plainRes.Stdout, StringComparison.Ordinal);
            Assert.Contains("Updated Addressables catalog (json)", plainRes.Stdout, StringComparison.Ordinal);

            string editedBundle = Path.Combine(plainOutDir, "fixture");
            string backupBundle = editedBundle + ".bak";
            Assert.True(File.Exists(editedBundle));
            Assert.True(File.Exists(backupBundle));
            Assert.Equal(File.ReadAllBytes(Fixture60005Bundle), File.ReadAllBytes(backupBundle));
            Assert.True(File.Exists(Path.Combine(plainOutDir, "catalog.json")));
            Assert.True(File.Exists(Path.Combine(plainOutDir, "catalog.json.bak")));

            using (var checkAm = new AssetsManager())
            {
                checkAm.LoadFiles(editedBundle);
                var sf = Assert.Single(checkAm.assetsFileList);
                Assert.Equal("CLI batch text file payload", Encoding.UTF8.GetString(sf.Objects.OfType<TextAsset>().Single(t => t.m_PathID == textPathId).m_Script));
                Assert.Equal(2550, sf.Objects.OfType<Material>().Single(m => m.m_PathID == matPathId).m_CustomRenderQueue);
                Assert.Equal(7777, Convert.ToInt32(sf.Objects.OfType<MonoBehaviour>().Single(m => m.m_PathID == mbPathId).ToType()!["intValue"], CultureInfo.InvariantCulture));
                var tex = sf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == texPathId);
                Assert.Equal(8, tex.m_Width);
                Assert.Equal(4, tex.m_MipCount);
                var mesh = sf.Objects.OfType<Mesh>().Single(m => m.m_PathID == meshPathId);
                mesh.EnsureProcessed();
                Assert.Equal(3, mesh.m_VertexCount);
                Assert.Equal(3, mesh.m_Indices.Count);
                Assert.Equal(45f, sf.Objects.OfType<AnimationClip>().Single(a => a.m_PathID == animPathId).m_SampleRate);
            }

            // 2. Encrypted bundle CLI edit-batch with inline text + relative material patchFile
            byte[] plainBytes = File.ReadAllBytes(Fixture60005Bundle);
            string encryptedSource = Path.Combine(temp.FullName, "cli_encrypted_fixture.bundle");
            Assert.True(
                SymmetricBundleEncryptor.TryEncrypt(
                    plainBytes,
                    profile,
                    encryptedSource,
                    ReadOnlySpan<byte>.Empty,
                    out byte[] encBytes,
                    out string? encErr),
                encErr);
            File.WriteAllBytes(encryptedSource, encBytes);

            File.WriteAllText(
                Path.Combine(specDir, "mat_patch.json"),
                """{ "floats": { "_Metallic": 0.42 }, "customRenderQueue": 2800 }""",
                new UTF8Encoding(false));

            string encSpecPath = Path.Combine(specDir, "enc-batch-spec.json");
            File.WriteAllText(
                encSpecPath,
                JsonSerializer.Serialize(new
                {
                    operations = new object[]
                    {
                        new { type = "text", pathId = textPathId, text = "Inline encrypted CLI batch text" },
                        new { type = "material", pathId = matPathId, patchFile = "mat_patch.json" }
                    }
                }, new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false));

            DecryptionHelper.RegisterProfile(profile);
            try
            {
                string encOutDir = Path.Combine(temp.FullName, "cli_enc_out");
                var encRes = RunCli(
                    "edit-batch",
                    encryptedSource,
                    encSpecPath,
                    encOutDir,
                    "--compression", "lz4");

                Assert.True(encRes.Exit == CliRunner.ExitSuccess, encRes.Stderr);
                Assert.Contains($"Re-encrypted with profile: {profile.Id}", encRes.Stdout, StringComparison.Ordinal);

                string encEditedBundle = Path.Combine(encOutDir, Path.GetFileName(encryptedSource));
                Assert.True(File.Exists(encEditedBundle));
                Assert.True(File.Exists(encEditedBundle + ".bak"));
                Assert.False(File.ReadAllBytes(encEditedBundle).AsSpan(0, UnityFsPrefix.Length).SequenceEqual(UnityFsPrefix));

                using var checkEncAm = new AssetsManager();
                checkEncAm.LoadFiles(encEditedBundle);
                var sf = Assert.Single(checkEncAm.assetsFileList);
                Assert.Equal("Inline encrypted CLI batch text", Encoding.UTF8.GetString(sf.Objects.OfType<TextAsset>().Single(t => t.m_PathID == textPathId).m_Script));
                Assert.Equal(2800, sf.Objects.OfType<Material>().Single(m => m.m_PathID == matPathId).m_CustomRenderQueue);
            }
            finally
            {
                DecryptionHelper.RemoveProfile(profile.Id);
            }

            // 3. Standalone SerializedFile CLI edit-batch (preserves sibling streamed .resS textures)
            long standaloneTexId;
            long standaloneSiblingTexId;
            byte[] originalStandaloneSiblingBytes;
            using (var standaloneOrigAm = new AssetsManager())
            {
                standaloneOrigAm.LoadFiles(Fixture60005PlayerAssets);
                var sf = Assert.Single(standaloneOrigAm.assetsFileList);
                var textures = sf.Objects.OfType<Texture2D>().ToArray();
                standaloneTexId = textures[0].m_PathID;
                standaloneSiblingTexId = textures[1].m_PathID;
                originalStandaloneSiblingBytes = textures[1].image_data.GetData();
            }

            string standaloneSpecPath = Path.Combine(specDir, "standalone-batch-spec.json");
            File.WriteAllText(
                standaloneSpecPath,
                JsonSerializer.Serialize(new
                {
                    operations = new object[]
                    {
                        new { type = "texture", pathId = standaloneTexId, file = "replacement.png", mipmaps = false, streamed = true }
                    }
                }, new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false));

            string standaloneOutDir = Path.Combine(temp.FullName, "cli_standalone_out");
            var standaloneCliRes = RunCli("edit-batch", Fixture60005PlayerAssets, standaloneSpecPath, standaloneOutDir);
            Assert.True(standaloneCliRes.Exit == CliRunner.ExitSuccess, standaloneCliRes.Stderr);
            string standaloneEdited = Path.Combine(standaloneOutDir, Path.GetFileName(Fixture60005PlayerAssets));
            Assert.True(File.Exists(standaloneEdited));
            Assert.True(File.Exists(standaloneEdited + ".bak"));
            using (var standaloneCheckAm = new AssetsManager())
            {
                standaloneCheckAm.LoadFiles(standaloneEdited);
                var sf = Assert.Single(standaloneCheckAm.assetsFileList);
                Assert.Equal(8, sf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == standaloneTexId).m_Width);
                Assert.Equal(originalStandaloneSiblingBytes, sf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == standaloneSiblingTexId).image_data.GetData());
            }

            // 4. Verify ModHistoryStore recorded all 10 batch edits (7 plain + 2 re-encrypted + 1 standalone)
            var historySnapshot = ModHistoryStore.Default.LoadSnapshot();
            Assert.Equal(10, historySnapshot.AssetEdits.Count);
            Assert.Equal(7, historySnapshot.AssetEdits.Count(e => e.CatalogUpdated && e.ReEncryptedProfileId == null));
            Assert.Equal(2, historySnapshot.AssetEdits.Count(e => string.Equals(e.ReEncryptedProfileId, profile.Id, StringComparison.Ordinal)));
            Assert.Equal(1, historySnapshot.AssetEdits.Count(e => !e.CatalogUpdated && e.ReEncryptedProfileId == null));
        }
        finally
        {
            Environment.SetEnvironmentVariable(DecryptionHelper.UserDataDirectoryVariable, previousDataDir);
            temp.Delete(recursive: true);
        }
    }

    private static (int Exit, string Stdout, string Stderr) RunCli(params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        int exit = CliRunner.Run(args, stdout, stderr);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    private static Dictionary<long, byte[]> ReadAllRawObjects(string bundlePath)
    {
        using var am = new AssetsManager();
        am.LoadFiles(bundlePath);
        var sf = Assert.Single(am.assetsFileList);
        var result = new Dictionary<long, byte[]>(sf.m_Objects.Count);
        foreach (var info in sf.m_Objects)
        {
            sf.reader.Position = info.byteStart;
            result[info.m_PathID] = sf.reader.ReadBytes(checked((int)info.byteSize));
        }
        return result;
    }

    private static byte[] CreateSolidRgbaPixels(int width, int height, byte r, byte g, byte b, byte a)
    {
        byte[] data = new byte[width * height * 4];
        for (int i = 0; i < data.Length; i += 4)
        {
            data[i + 0] = r;
            data[i + 1] = g;
            data[i + 2] = b;
            data[i + 3] = a;
        }
        return data;
    }

    private static MeshReplacementSpec BuildTriangleMeshSpec(float scale, bool? writeToStreamedResS)
    {
        return new MeshReplacementSpec
        {
            Name = "batch_triangle",
            VertexCount = 3,
            Positions = new[]
            {
                0f, 0f, 0f,
                scale, 0f, 0f,
                0f, scale, 0f
            },
            Normals = new[]
            {
                0f, 0f, -1f,
                0f, 0f, -1f,
                0f, 0f, -1f
            },
            UV0 = new[]
            {
                0f, 0f,
                1f, 0f,
                0f, 1f
            },
            Indices = new uint[] { 0, 1, 2 },
            SubMeshes = new[]
            {
                new SubMeshReplacementSpec(0, 3, 0, 3, new Vector3(scale * 0.5f, scale * 0.5f, 0f), new Vector3(scale * 0.5f, scale * 0.5f, 0f))
            },
            LocalAabbCenter = new Vector3(scale * 0.5f, scale * 0.5f, 0f),
            LocalAabbExtent = new Vector3(scale * 0.5f, scale * 0.5f, 0f),
            WriteToStreamedResS = writeToStreamedResS
        };
    }

    private static void WriteTestPng(string path, int width, int height, Func<int, int, byte[]> pixelRgba)
    {
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var bitmap = new SKBitmap(info);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                var c = pixelRgba(x, y);
                bitmap.SetPixel(x, y, new SKColor(c[0], c[1], c[2], c[3]));
            }
        }
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var fs = File.Create(path);
        data.SaveTo(fs);
    }

    private static void WriteMinimalTriangleGlb(string path)
    {
        // 3 vertices * 3 floats (36 bytes) + 3 uint16 indices (6 bytes) + 2 bytes pad = 44 bytes
        using var binMs = new MemoryStream();
        using (var bw = new BinaryWriter(binMs, Encoding.UTF8, leaveOpen: true))
        {
            bw.Write(0f); bw.Write(0f); bw.Write(0f);
            bw.Write(1f); bw.Write(0f); bw.Write(0f);
            bw.Write(0f); bw.Write(1f); bw.Write(0f);
            bw.Write((ushort)0); bw.Write((ushort)1); bw.Write((ushort)2);
            bw.Write((ushort)0); // 4-byte align BIN chunk
        }
        byte[] binBytes = binMs.ToArray();

        string gltfJson = """
        {
          "asset": { "version": "2.0" },
          "buffers": [ { "byteLength": 44 } ],
          "bufferViews": [
            { "buffer": 0, "byteOffset": 0, "byteLength": 36 },
            { "buffer": 0, "byteOffset": 36, "byteLength": 6 }
          ],
          "accessors": [
            { "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3", "min": [0, 0, 0], "max": [1, 1, 0] },
            { "bufferView": 1, "componentType": 5123, "count": 3, "type": "SCALAR" }
          ],
          "meshes": [
            { "name": "cli_triangle", "primitives": [ { "attributes": { "POSITION": 0 }, "indices": 1, "mode": 4 } ] }
          ]
        }
        """;
        byte[] rawJson = Encoding.UTF8.GetBytes(gltfJson);
        int jsonPad = (4 - (rawJson.Length % 4)) % 4;
        byte[] jsonBytes = new byte[rawJson.Length + jsonPad];
        rawJson.CopyTo(jsonBytes, 0);
        for (int i = rawJson.Length; i < jsonBytes.Length; i++) jsonBytes[i] = (byte)' ';

        int totalLength = 12 + 8 + jsonBytes.Length + 8 + binBytes.Length;
        byte[] glb = new byte[totalLength];
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(0, 4), 0x46546C67u); // "glTF"
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(4, 4), 2u);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(8, 4), (uint)totalLength);

        int offset = 12;
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(offset, 4), (uint)jsonBytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(offset + 4, 4), 0x4E4F534Au); // "JSON"
        jsonBytes.CopyTo(glb.AsSpan(offset + 8));
        offset += 8 + jsonBytes.Length;

        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(offset, 4), (uint)binBytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(offset + 4, 4), 0x004E4942u); // "BIN\0"
        binBytes.CopyTo(glb.AsSpan(offset + 8));

        File.WriteAllBytes(path, glb);
    }

    private static string BuildCatalogJsonForTest(params (string fileName, string bundleName, uint crc, long size)[] bundles)
    {
        using var entryMs = new MemoryStream();
        using var extraMs = new MemoryStream();
        using (var ebw = new BinaryWriter(entryMs, Encoding.UTF8, leaveOpen: true))
        using (var xbw = new BinaryWriter(extraMs, Encoding.UTF8, leaveOpen: true))
        {
            ebw.Write(bundles.Length);
            for (int i = 0; i < bundles.Length; i++)
            {
                var b = bundles[i];
                int dataIdx = (int)extraMs.Position;
                string optionsJson = JsonSerializer.Serialize(new
                {
                    m_Hash = "0123456789abcdef0123456789abcdef",
                    m_Crc = b.crc,
                    m_Timeout = 0,
                    m_ChunkedTransfer = false,
                    m_RedirectLimit = -1,
                    m_RetryCount = 0,
                    m_BundleName = b.bundleName,
                    m_AssetLoadMode = 0,
                    m_BundleSize = b.size,
                    m_UseCrcForCachedBundles = true,
                    m_UseUWRForLocalBundles = false,
                    m_ClearOtherCachedVersionsWhenLoaded = false
                });
                xbw.Write((byte)7); // JsonObject
                byte[] asm = Encoding.ASCII.GetBytes("Unity.ResourceManager");
                xbw.Write((byte)asm.Length);
                xbw.Write(asm);
                byte[] cls = Encoding.ASCII.GetBytes("UnityEngine.ResourceManagement.ResourceProviders.AssetBundleRequestOptions");
                xbw.Write((byte)cls.Length);
                xbw.Write(cls);
                byte[] jsonBytes = Encoding.Unicode.GetBytes(optionsJson);
                xbw.Write(jsonBytes.Length);
                xbw.Write(jsonBytes);
                xbw.Flush();

                ebw.Write(i);  // internalIdIdx
                ebw.Write(0);  // providerIdx
                ebw.Write(-1); // depBucketIdx
                ebw.Write(0);  // depHash
                ebw.Write(dataIdx);
                ebw.Write(0);  // primaryKey
                ebw.Write(0);  // resourceType
            }
        }

        var root = new
        {
            m_LocatorId = "AddressablesMainContentCatalog",
            m_ProviderIds = new[] { "UnityEngine.ResourceManagement.ResourceProviders.AssetBundleProvider" },
            m_InternalIdPrefixes = Array.Empty<string>(),
            m_InternalIds = bundles.Select(b => $"{{UnityEngine.AddressableAssets.Addressables.RuntimePath}}/StandaloneWindows64/{b.fileName}").ToArray(),
            m_KeyDataString = Convert.ToBase64String(new byte[] { 1, 0, 0, 0, 0, 0, 0, 0, 0 }),
            m_BucketDataString = Convert.ToBase64String(new byte[] { 0, 0, 0, 0 }),
            m_EntryDataString = Convert.ToBase64String(entryMs.ToArray()),
            m_ExtraDataString = Convert.ToBase64String(extraMs.ToArray()),
            m_resourceTypes = new[] { new { m_AssemblyName = "Unity.ResourceManager", m_ClassName = "UnityEngine.ResourceManagement.ResourceProviders.IAssetBundleResource" } }
        };
        return JsonSerializer.Serialize(root);
    }
}
