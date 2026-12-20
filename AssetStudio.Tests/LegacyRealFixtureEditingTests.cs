#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Editing;
using Xunit;

namespace AssetStudio.Tests;

public sealed class LegacyRealFixtureEditingTests : IDisposable
{
    private const string SpecialUtf8Text = "Olá 世界 — café ΔΩ 🚀\nline2";

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("as-legacy-real-");

    public void Dispose()
    {
        try
        {
            if (_root.Exists)
            {
                _root.Delete(recursive: true);
            }
        }
        catch
        {
        }
    }

    [Theory]
    [InlineData("5.6/fixture/StandaloneWindows64/lz4/fixture", "5.6.7f1", 6u, SerializedFileFormatVersion.RefactorTypeData, true)]
    [InlineData("2017.4/fixture/StandaloneWindows64/lz4/fixture", "2017.4.40f1", 6u, SerializedFileFormatVersion.RefactorTypeData, false)]
    [InlineData("2018.4/fixture/StandaloneWindows64/lz4/fixture", "2018.4.36f1", 6u, SerializedFileFormatVersion.RefactorTypeData, false)]
    [InlineData("2019.4/fixture/StandaloneWindows64/lz4/fixture", "2019.4.41f2", 7u, SerializedFileFormatVersion.StoresTypeDependencies, false)]
    [InlineData("2020.3/fixture/StandaloneWindows64/lz4/fixture", "2020.3.48f1", 8u, SerializedFileFormatVersion.LargeFilesSupport, false)]
    [InlineData("2021.3/fixture/StandaloneWindows64/lz4/fixture", "2021.3.45f2", 8u, SerializedFileFormatVersion.LargeFilesSupport, false)]
    [InlineData("2022.3/fixture/StandaloneWindows64/lz4/fixture", "2022.3.62f3", 8u, SerializedFileFormatVersion.LargeFilesSupport, false)]
    [InlineData("6000.0/fixture/StandaloneWindows64/lz4/fixture", "6000.0.85f2", 8u, SerializedFileFormatVersion.LargeFilesSupport, false)]
    [InlineData("6000.3/fixture/StandaloneWindows64/lz4/fixture", "6000.3.18f1", 8u, SerializedFileFormatVersion.LargeFilesSupport, false)]
    [InlineData("6000.5/fixture/StandaloneWindows64/lz4/fixture", "6000.5.10f1", 8u, SerializedFileFormatVersion.ExtractableTypeTree, false)]
    [InlineData("6000.7/fixture/StandaloneWindows64/lz4/fixture", "6000.7.1f1", 9u, SerializedFileFormatVersion.SharedTypeTreesFormat26, false)]
    [InlineData("7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture", "7000.0.0a22", 9u, SerializedFileFormatVersion.SharedTypeTrees, false)]
    public void AllTwelveRealUnityFixtures_FullTextAssetRoundtripBackupAndRestore(
        string relativeFixturePath,
        string expectedUnityVersion,
        uint expectedBundleVersion,
        SerializedFileFormatVersion expectedFormat,
        bool hasLegacyPathName)
    {
        string caseDir = CreateSubDir("matrix_" + SanitizeToken(expectedUnityVersion));
        string workingSource = CopyFixtureTo(relativeFixturePath, caseDir, "fixture");
        string originalSha256 = HashFile(workingSource);

        ContainerCapabilityProbeResult originalProbe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(workingSource);
        Assert.Equal("UnityFS", originalProbe.BundleSignature);
        Assert.Equal(expectedBundleVersion, originalProbe.BundleFormatVersion);
        Assert.True(originalProbe.CanRepack, originalProbe.DiagnosticReason);

        byte[] expectedTruthNotes = File.ReadAllBytes(LocateFixture("6000.5/fixture/Truth/notes.txt"));

        string entryName;
        long notesPathId;
        byte[] originalNotesBytes;
        string originalPathName;
        byte[] originalNotesTrailing;
        Dictionary<long, string> originalObjectHashes;

        using (var am = CreateIsolatedManager())
        {
            am.LoadFiles(workingSource);
            var sf = Assert.Single(am.assetsFileList);
            Assert.StartsWith(expectedUnityVersion, sf.unityVersion, StringComparison.Ordinal);
            Assert.Equal(expectedFormat, sf.header.m_Version);

            entryName = sf.fileName;
            var notes = Assert.Single(sf.Objects.OfType<TextAsset>(), static t => t.m_Name == "notes");
            notesPathId = notes.m_PathID;
            originalNotesBytes = (byte[])notes.m_Script.Clone();
            originalPathName = notes.m_PathName;
            Assert.Equal(expectedTruthNotes, originalNotesBytes);

            originalNotesTrailing = ExtractTextAssetTrailingBytes(sf, sf.ObjectInfoDic[notesPathId]);
            if (hasLegacyPathName)
            {
                Assert.True(originalNotesTrailing.Length >= 4, "Unity < 2017.1 TextAsset should serialize m_PathName.");
            }

            originalObjectHashes = CaptureObjectSha256Map(sf);
            Assert.True(originalObjectHashes.Count >= 40);
        }

        // No-op rebuild preserves exact signature, bundle version, format version, compression, and every object payload.
        using (StagedContainerPatch noOpPatch = EditRoundTripVerifier.BuildNoOpRepackedContainerToFile(workingSource, bundleCompression: null))
        {
            var noOpProbe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(noOpPatch.ContainerFilePath);
            Assert.Equal(originalProbe.BundleSignature, noOpProbe.BundleSignature);
            Assert.Equal(originalProbe.BundleFormatVersion, noOpProbe.BundleFormatVersion);
            Assert.Equal(originalProbe.CompressionKind, noOpProbe.CompressionKind);

            var noOpReport = EditRoundTripVerifier.VerifyNoOpRoundTrip(workingSource, noOpPatch.ContainerFilePath);
            Assert.True(noOpReport.Passed, noOpReport.ToSummaryString());
            Assert.Empty(noOpReport.Issues);
            Assert.Equal(originalObjectHashes.Count, noOpReport.TotalObjectsVerified);
            Assert.Equal(originalObjectHashes.Count, noOpReport.UntouchedObjectsVerified);
            Assert.True(noOpReport.UntouchedPPtrReferencesVerified > 0);

            using var noOpAm = CreateIsolatedManager();
            noOpAm.LoadFiles(noOpPatch.ContainerFilePath);
            var noOpSf = Assert.Single(noOpAm.assetsFileList);
            Assert.Equal(expectedFormat, noOpSf.header.m_Version);
            AssertAllObjectHashesMatch(originalObjectHashes, CaptureObjectSha256Map(noOpSf), excludedPathIds: null);
        }

        byte[] smallerBytes = "ok"u8.ToArray();
        byte[] largerUtf8Bytes = Encoding.UTF8.GetBytes(SpecialUtf8Text + "\n" + new string('é', 48));
        byte[] sameSizeBytes = Encoding.UTF8.GetBytes(new string('Z', originalNotesBytes.Length));
        byte[] repeatedUtf8Bytes = Encoding.UTF8.GetBytes(SpecialUtf8Text + "\nrepeat-edit");

        Assert.True(smallerBytes.Length < originalNotesBytes.Length);
        Assert.True(largerUtf8Bytes.Length > originalNotesBytes.Length);
        Assert.Equal(originalNotesBytes.Length, sameSizeBytes.Length);

        void VerifyTextEditOutput(string editedPath, byte[] expectedBytes)
        {
            var editedProbe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(editedPath);
            Assert.Equal(originalProbe.BundleSignature, editedProbe.BundleSignature);
            Assert.Equal(originalProbe.BundleFormatVersion, editedProbe.BundleFormatVersion);
            Assert.Equal(originalProbe.CompressionKind, editedProbe.CompressionKind);

            var report = EditRoundTripVerifier.VerifyRoundTrip(
                workingSource,
                editedPath,
                new[]
                {
                    new EditedObjectExpectation
                    {
                        SerializedFileName = entryName,
                        PathId = notesPathId,
                        ExpectedClassId = ClassIDType.TextAsset,
                        AssertEditedObject = (obj, sf) =>
                        {
                            var ta = Assert.IsType<TextAsset>(obj);
                            Assert.Equal(expectedBytes, ta.m_Script);
                            if (hasLegacyPathName)
                            {
                                Assert.Equal(originalPathName, ta.m_PathName);
                                Assert.Equal(originalNotesTrailing, ExtractTextAssetTrailingBytes(sf, sf.ObjectInfoDic[notesPathId]));
                            }
                        }
                    }
                });
            Assert.True(report.Passed, report.ToSummaryString());
            Assert.Empty(report.Issues);
            Assert.Equal(1, report.EditedObjectsVerified);
            Assert.Equal(originalObjectHashes.Count - 1, report.UntouchedObjectsVerified);
            Assert.True(report.UntouchedPPtrReferencesVerified > 0);

            using var verifyAm = CreateIsolatedManager();
            verifyAm.LoadFiles(editedPath);
            var verifySf = Assert.Single(verifyAm.assetsFileList);
            Assert.Equal(expectedFormat, verifySf.header.m_Version);
            var verifyNotes = Assert.IsType<TextAsset>(verifySf.ObjectsDic[notesPathId]);
            Assert.Equal(expectedBytes, verifyNotes.m_Script);
            if (hasLegacyPathName)
            {
                Assert.Equal(originalPathName, verifyNotes.m_PathName);
            }
            AssertAllObjectHashesMatch(originalObjectHashes, CaptureObjectSha256Map(verifySf), new HashSet<long> { notesPathId });
            Assert.Equal(originalSha256, HashFile(workingSource));
        }

        string smallerOut = Path.Combine(caseDir, "notes_smaller.bundle");
        BundleTextAssetEditor.WriteRepackedCopy(workingSource, entryName, notesPathId, smallerBytes.AsSpan(), smallerOut, compression: null);
        VerifyTextEditOutput(smallerOut, smallerBytes);

        string largerOut = Path.Combine(caseDir, "notes_larger_utf8.bundle");
        BundleTextAssetEditor.WriteRepackedCopy(workingSource, entryName, notesPathId, largerUtf8Bytes.AsSpan(), largerOut, compression: null);
        VerifyTextEditOutput(largerOut, largerUtf8Bytes);

        string sameSizeOut = Path.Combine(caseDir, "notes_samesize.bundle");
        BundleTextAssetEditor.WriteRepackedCopy(workingSource, entryName, notesPathId, sameSizeBytes.AsSpan(), sameSizeOut, compression: null);
        VerifyTextEditOutput(sameSizeOut, sameSizeBytes);

        string repeatedOut = Path.Combine(caseDir, "notes_repeated.bundle");
        BundleTextAssetEditor.WriteRepackedCopy(largerOut, entryName, notesPathId, repeatedUtf8Bytes.AsSpan(), repeatedOut, compression: null);
        VerifyTextEditOutput(repeatedOut, repeatedUtf8Bytes);

        // Verify backup creation matches original SHA-256 and restoring backup reproduces exact original SHA-256.
        string backupCopyDir = Path.Combine(caseDir, "backup_copy");
        TextAssetEditCopyResult copyResult = AssetEditUseCases.EditTextAsset(
            new EditedCopyTarget
            {
                SourceFilePath = workingSource,
                ExactOutputDirectory = backupCopyDir,
                TreatAsBundle = true,
                SerializedEntryName = entryName,
                PathId = notesPathId,
                Compression = null
            },
            largerUtf8Bytes);

        Assert.Equal(originalSha256, HashFile(workingSource));
        Assert.True(File.Exists(copyResult.BackupFilePath));
        Assert.Equal(originalSha256, HashFile(copyResult.BackupFilePath));
        VerifyTextEditOutput(copyResult.EditedFilePath, largerUtf8Bytes);

        File.Copy(copyResult.BackupFilePath, copyResult.EditedFilePath, overwrite: true);
        Assert.Equal(originalSha256, HashFile(copyResult.EditedFilePath));
    }

    [Fact]
    public void RealUnity56LzmaBundle_DefaultCompressionEditPreservesUnityFsV6LzmaAndAllUntouchedObjects()
    {
        string caseDir = CreateSubDir("unity56_lzma");
        string sourceCopy = CopyFixtureTo("5.6/fixture/StandaloneWindows64/lzma/fixture", caseDir, "fixture");
        string originalSha256 = HashFile(sourceCopy);

        var origProbe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(sourceCopy);
        Assert.Equal("UnityFS", origProbe.BundleSignature);
        Assert.Equal(6u, origProbe.BundleFormatVersion);
        Assert.Equal(ContainerCompressionKind.Lzma, origProbe.CompressionKind);
        Assert.True(origProbe.CanRepack, origProbe.DiagnosticReason);

        string entryName;
        long notesPathId;
        string originalPathName;
        Dictionary<long, string> originalObjectHashes;

        using (var am = CreateIsolatedManager())
        {
            am.LoadFiles(sourceCopy);
            var sf = Assert.Single(am.assetsFileList);
            Assert.Equal(SerializedFileFormatVersion.RefactorTypeData, sf.header.m_Version);
            entryName = sf.fileName;
            var notes = Assert.Single(sf.Objects.OfType<TextAsset>(), static t => t.m_Name == "notes");
            notesPathId = notes.m_PathID;
            originalPathName = notes.m_PathName;
            originalObjectHashes = CaptureObjectSha256Map(sf);
            Assert.Equal(42, originalObjectHashes.Count);
        }

        byte[] replacement = Encoding.UTF8.GetBytes(SpecialUtf8Text + "\nUnity 5.6 LZMA roundtrip payload");
        string outputPath = Path.Combine(caseDir, "edited_56_lzma.bundle");

        UnityFsRepackResult repack = BundleTextAssetEditor.WriteRepackedCopy(
            sourceCopy,
            entryName,
            notesPathId,
            replacement.AsSpan(),
            outputPath,
            compression: null);

        Assert.Equal(UnityFsCompressionMode.Lzma, repack.CompressionMode);
        Assert.Equal(originalSha256, HashFile(sourceCopy));

        var editedProbe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(outputPath);
        Assert.Equal("UnityFS", editedProbe.BundleSignature);
        Assert.Equal(6u, editedProbe.BundleFormatVersion);
        Assert.Equal(ContainerCompressionKind.Lzma, editedProbe.CompressionKind);

        var report = EditRoundTripVerifier.VerifyRoundTrip(
            sourceCopy,
            outputPath,
            new[]
            {
                new EditedObjectExpectation
                {
                    SerializedFileName = entryName,
                    PathId = notesPathId,
                    ExpectedClassId = ClassIDType.TextAsset,
                    AssertEditedObject = (obj, _) =>
                    {
                        var ta = Assert.IsType<TextAsset>(obj);
                        Assert.Equal(replacement, ta.m_Script);
                        Assert.Equal(originalPathName, ta.m_PathName);
                    }
                }
            });

        Assert.True(report.Passed, report.ToSummaryString());
        Assert.Empty(report.Issues);
        Assert.Equal(1, report.EditedObjectsVerified);
        Assert.Equal(41, report.UntouchedObjectsVerified);

        using var verifyAm = CreateIsolatedManager();
        verifyAm.LoadFiles(outputPath);
        var verifySf = Assert.Single(verifyAm.assetsFileList);
        Assert.Equal(SerializedFileFormatVersion.RefactorTypeData, verifySf.header.m_Version);
        Assert.Equal(replacement, Assert.IsType<TextAsset>(verifySf.ObjectsDic[notesPathId]).m_Script);
        AssertAllObjectHashesMatch(originalObjectHashes, CaptureObjectSha256Map(verifySf), new HashSet<long> { notesPathId });
    }

    [Fact]
    public void RealUnity56RawNoTypeTreeBundle_BinaryEditsSixAssetTypesAndFailsClosedOnStrippedMonoBehaviour()
    {
        string caseDir = CreateSubDir("unity56_raw_notypetree");
        string sourceCopy = CopyFixtureTo("5.6/fixture/StandaloneWindows64/raw-notypetree/fixture", caseDir, "fixture");
        string originalSha256 = HashFile(sourceCopy);

        var origProbe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(sourceCopy);
        Assert.Equal("UnityFS", origProbe.BundleSignature);
        Assert.Equal(6u, origProbe.BundleFormatVersion);
        Assert.Equal(ContainerCompressionKind.None, origProbe.CompressionKind);

        string entryName;
        long textPathId;
        long texPathId;
        long siblingTexPathId;
        byte[] origSiblingTexPixels;
        long matPathId;
        long audioPathId;
        long siblingAudioPathId;
        byte[] origSiblingAudioWav;
        long meshPathId;
        long animPathId;
        long mbPathId;
        string origNotesPathName;
        AssetEditCommand strippedMbCmd;

        using (var am = CreateIsolatedManager())
        {
            am.LoadFiles(sourceCopy);
            var sf = Assert.Single(am.assetsFileList);
            Assert.Equal(SerializedFileFormatVersion.RefactorTypeData, sf.header.m_Version);
            Assert.DoesNotContain(sf.m_Types, static t => t.m_Type is { m_Nodes.Count: > 0 });

            entryName = sf.fileName;
            var notes = sf.Objects.OfType<TextAsset>().Single(static t => t.m_Name == "notes");
            textPathId = notes.m_PathID;
            origNotesPathName = notes.m_PathName;

            var tex = sf.Objects.OfType<Texture2D>().Single(static t => t.m_Name == "tex_rgba32");
            var siblingTex = sf.Objects.OfType<Texture2D>().Single(static t => t.m_Name == "tex_dxt5");
            texPathId = tex.m_PathID;
            siblingTexPathId = siblingTex.m_PathID;
            origSiblingTexPixels = siblingTex.image_data.GetData();

            matPathId = sf.Objects.OfType<Material>().Single(static m => m.m_Name == "fixture_standard").m_PathID;

            var sine = sf.Objects.OfType<AudioClip>().Single(static a => a.m_Name == "sine_pcm");
            var stereo = sf.Objects.OfType<AudioClip>().Single(static a => a.m_Name == "stereo_pcm");
            audioPathId = sine.m_PathID;
            siblingAudioPathId = stereo.m_PathID;
            origSiblingAudioWav = AssetExportHelper.PrepareAudioExport(stereo, stereo.m_AudioData.GetData(), Fsb5ExportMode.Wav).Data;

            meshPathId = sf.Objects.OfType<Mesh>().Single(static m => m.m_Name == "fixture_grid").m_PathID;
            animPathId = sf.Objects.OfType<AnimationClip>().Single(static a => a.m_Name == "fixture_move").m_PathID;

            var mb = sf.Objects.OfType<MonoBehaviour>().First();
            mbPathId = mb.m_PathID;

            strippedMbCmd = AssetEditCommand.CreateModifyMonoBehaviourField(mb, "intValue", "99", containerFilePath: sourceCopy);
            var mbValidation = strippedMbCmd.Validate(mb, sf);
            Assert.False(mbValidation.IsValid);
            Assert.Equal(EditSupportLevel.ReadOnly, mbValidation.SupportLevel);
            string validationSummary = mbValidation.ToSummaryString();
            Assert.Contains("TypeTree", validationSummary, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("MonoBehaviour", validationSummary, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("5.6.7f1", validationSummary, StringComparison.OrdinalIgnoreCase);
        }

        // 1. TextAsset (binary mode)
        byte[] newTextBytes = Encoding.UTF8.GetBytes(SpecialUtf8Text + "\nraw-notypetree binary edit");
        string outText = Path.Combine(caseDir, "raw_text.bundle");
        BundleTextAssetEditor.WriteRepackedCopy(sourceCopy, entryName, textPathId, newTextBytes.AsSpan(), outText, compression: null);
        AssertPreservesContainerMetadata(origProbe, outText);
        AssertStrictRoundTrip(sourceCopy, outText, entryName, textPathId, ClassIDType.TextAsset, (obj, _) =>
        {
            var ta = Assert.IsType<TextAsset>(obj);
            Assert.Equal(newTextBytes, ta.m_Script);
            Assert.Equal(origNotesPathName, ta.m_PathName);
        });

        // 2. Texture2D (binary mode with streamed .resS sidecar)
        byte[] texPixels = CreateSolidRgba(8, 8, 210, 60, 40, 255);
        var texSpec = Texture2DReplacementSpec.FromRgba32(8, 8, texPixels, generateMipmaps: true, writeToStreamedResS: true);
        string outTex = Path.Combine(caseDir, "raw_tex.bundle");
        Texture2DEditResult texRes = Texture2DEditor.WriteBundleEditedCopy(sourceCopy, entryName, texPathId, texSpec, outTex, compression: null);
        Assert.True(texRes.IsStreamed);
        Assert.NotNull(texRes.SidecarResSPath);
        AssertPreservesContainerMetadata(origProbe, outTex);
        AssertStrictRoundTrip(sourceCopy, outTex, entryName, texPathId, ClassIDType.Texture2D, (obj, sf) =>
        {
            var editedTex = Assert.IsType<Texture2D>(obj);
            Assert.Equal(8, editedTex.m_Width);
            Assert.Equal(8, editedTex.m_Height);
            Assert.Equal(TextureFormat.RGBA32, editedTex.m_TextureFormat);
            Assert.Equal(texSpec.ImageData, editedTex.image_data.GetData());
            var sib = Assert.IsType<Texture2D>(sf.ObjectsDic[siblingTexPathId]);
            Assert.Equal(origSiblingTexPixels, sib.image_data.GetData());
        });

        // 3. Material (binary mode)
        var matSpec = CreateLegacyMaterialSpec();
        string outMat = Path.Combine(caseDir, "raw_mat.bundle");
        MaterialEditor.WriteBundleEditedCopy(sourceCopy, entryName, matPathId, matSpec, outMat, compression: null);
        AssertPreservesContainerMetadata(origProbe, outMat);
        AssertStrictRoundTrip(sourceCopy, outMat, entryName, matPathId, ClassIDType.Material, (obj, _) =>
            AssertLegacyMaterialApplied(Assert.IsType<Material>(obj)));

        // 4. AudioClip (binary mode with streamed .resource sidecar)
        byte[] replacementWav = BuildSinePcm16Wav(sampleRate: 22050, channels: 1, frameCount: 4410, freqHz: 523.25);
        var audioSpec = AudioClipReplacementSpec.FromWavBytes(replacementWav, writeToStreamedResource: true);
        string outAudio = Path.Combine(caseDir, "raw_audio.bundle");
        AudioClipEditResult audioRes = AudioClipEditor.WriteBundleEditedCopy(sourceCopy, entryName, audioPathId, audioSpec, outAudio, compression: null);
        Assert.True(audioRes.IsStreamed);
        Assert.NotNull(audioRes.SidecarResourcePath);
        AssertPreservesContainerMetadata(origProbe, outAudio);
        AssertStrictRoundTrip(sourceCopy, outAudio, entryName, audioPathId, ClassIDType.AudioClip, (obj, sf) =>
        {
            var editedClip = Assert.IsType<AudioClip>(obj);
            Assert.Equal(1, editedClip.m_Channels);
            Assert.Equal(22050, editedClip.m_Frequency);
            Assert.Equal(audioSpec.PayloadBytes, editedClip.m_AudioData.GetData());
            var (_, decodedWav) = AssetExportHelper.PrepareAudioExport(editedClip, editedClip.m_AudioData.GetData(), Fsb5ExportMode.Wav);
            Assert.Equal(replacementWav, decodedWav);

            var sibClip = Assert.IsType<AudioClip>(sf.ObjectsDic[siblingAudioPathId]);
            var (_, sibWav) = AssetExportHelper.PrepareAudioExport(sibClip, sibClip.m_AudioData.GetData(), Fsb5ExportMode.Wav);
            Assert.Equal(origSiblingAudioWav, sibWav);
        });

        // 5. Mesh (binary mode, 8-channel Unity 5.6 inline vertex layout)
        var meshSpec = BuildTriangleMeshSpec(writeToStreamedResS: false);
        string outMesh = Path.Combine(caseDir, "raw_mesh.bundle");
        MeshEditResult meshRes = MeshEditor.WriteBundleEditedCopy(sourceCopy, entryName, meshPathId, meshSpec, outMesh, compression: null);
        Assert.False(meshRes.IsStreamed);
        Assert.Equal(3, meshRes.VertexCount);
        AssertPreservesContainerMetadata(origProbe, outMesh);
        AssertStrictRoundTrip(sourceCopy, outMesh, entryName, meshPathId, ClassIDType.Mesh, (obj, _) =>
            AssertTriangleMeshApplied(Assert.IsType<Mesh>(obj), expectedChannelCount: 8));

        // 6. AnimationClip (binary mode)
        var animSpec = CreateLegacyAnimationSpec("fixture_move_raw56");
        string outAnim = Path.Combine(caseDir, "raw_anim.bundle");
        AnimationClipEditor.WriteBundleEditedCopy(sourceCopy, entryName, animPathId, animSpec, outAnim, compression: null);
        AssertPreservesContainerMetadata(origProbe, outAnim);
        AssertStrictRoundTrip(sourceCopy, outAnim, entryName, animPathId, ClassIDType.AnimationClip, (obj, _) =>
        {
            var clip = Assert.IsType<AnimationClip>(obj);
            Assert.Equal("fixture_move_raw56", clip.m_Name);
            Assert.Equal(30f, clip.m_SampleRate, precision: 3);
        });

        // 7. Stripped MonoBehaviour without external schema fails closed with detailed missing-schema diagnostic.
        string refusedMonoOut = Path.Combine(caseDir, "must_not_exist_mono.bundle");
        var ex = Assert.Throws<NotSupportedException>(() =>
            MonoBehaviourFieldEditor.WriteBundleEditedCopy(
                sourceCopy,
                entryName,
                mbPathId,
                new[] { new MonoBehaviourFieldPatch("intValue", "99") },
                refusedMonoOut));
        Assert.Contains("TypeTree", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("MonoBehaviour", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("5.6.7f1", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("external", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(refusedMonoOut));

        string refusedCmdOut = Path.Combine(caseDir, "must_not_exist_cmd.bundle");
        Assert.Throws<InvalidOperationException>(() =>
            EditRoundTripVerifier.WritePatchedContainerCopy(sourceCopy, refusedCmdOut, new[] { strippedMbCmd }));
        Assert.False(File.Exists(refusedCmdOut));
        Assert.Equal(originalSha256, HashFile(sourceCopy));
    }

    [Theory]
    [InlineData("5.6/player-mono/sharedassets0.assets", "5.6.7f1", SerializedFileFormatVersion.RefactorTypeData, 8)]
    [InlineData("2019.4/player-mono/sharedassets0.assets", "2019.4.41f2", SerializedFileFormatVersion.StoresTypeDependencies, 14)]
    public void RealStandaloneLegacyPlayers_BinaryModeEditsPreserveSidecarsAndUntouchedObjects(
        string relativeAssetsPath,
        string expectedUnityVersion,
        SerializedFileFormatVersion expectedFormat,
        int expectedMeshChannels)
    {
        string caseDir = CreateSubDir("player_" + SanitizeToken(expectedUnityVersion));
        string srcAssets = CopyFixtureWithSidecars(relativeAssetsPath, caseDir, "src");
        string srcResS = srcAssets + ".resS";
        string srcResource = Path.Combine(Path.GetDirectoryName(srcAssets)!, "sharedassets0.resource");

        string origAssetsSha = HashFile(srcAssets);
        string origResSSha = HashFile(srcResS);
        string origResourceSha = HashFile(srcResource);

        long texPathId;
        long siblingTexPathId;
        byte[] origSiblingTexPixels;
        long matPathId;
        long audioPathId;
        long meshPathId;
        long animPathId;

        using (var am = CreateIsolatedManager())
        {
            am.LoadFiles(srcAssets);
            var sf = Assert.Single(am.assetsFileList);
            Assert.StartsWith(expectedUnityVersion, sf.unityVersion, StringComparison.Ordinal);
            Assert.Equal(expectedFormat, sf.header.m_Version);
            Assert.DoesNotContain(sf.m_Types, static t => t.m_Type is { m_Nodes.Count: > 0 });

            var textures = sf.Objects.OfType<Texture2D>().Where(static t => t.m_Width > 0 && t.m_Height > 0).ToList();
            Assert.True(textures.Count >= 2);
            texPathId = textures[0].m_PathID;
            siblingTexPathId = textures[1].m_PathID;
            origSiblingTexPixels = textures[1].image_data.GetData();

            matPathId = sf.Objects.OfType<Material>().Single(static m => m.m_Name == "fixture_standard").m_PathID;
            audioPathId = sf.Objects.OfType<AudioClip>().First().m_PathID;
            meshPathId = sf.Objects.OfType<Mesh>().Single(static m => m.m_Name == "fixture_grid").m_PathID;
            animPathId = sf.Objects.OfType<AnimationClip>().First().m_PathID;
        }

        // 1. Texture2D streamed to .resS sidecar (sibling Texture2D in .resS remains intact)
        string texOutDir = CreateChildDir(caseDir, "out_tex");
        string texOutPath = Path.Combine(texOutDir, "sharedassets0.assets");
        byte[] texPixels = CreateSolidRgba(4, 4, 80, 180, 240, 255);
        var texSpec = Texture2DReplacementSpec.FromRgba32(4, 4, texPixels, generateMipmaps: false, writeToStreamedResS: true);
        Texture2DEditResult texRes = Texture2DEditor.WriteStandaloneEditedCopy(srcAssets, texPathId, texSpec, texOutPath);
        Assert.True(texRes.IsStreamed);
        Assert.NotNull(texRes.SidecarResSPath);
        Assert.True(File.Exists(texRes.SidecarResSPath!));
        AssertStrictRoundTrip(srcAssets, texOutPath, "sharedassets0.assets", texPathId, ClassIDType.Texture2D, (obj, sf) =>
        {
            var editedTex = Assert.IsType<Texture2D>(obj);
            Assert.Equal(4, editedTex.m_Width);
            Assert.Equal(4, editedTex.m_Height);
            Assert.Equal(texSpec.ImageData, editedTex.image_data.GetData());
            var sibTex = Assert.IsType<Texture2D>(sf.ObjectsDic[siblingTexPathId]);
            Assert.Equal(origSiblingTexPixels, sibTex.image_data.GetData());
        });

        // 2. AudioClip streamed to .resource sidecar
        string audioOutDir = CreateChildDir(caseDir, "out_audio");
        string audioOutPath = Path.Combine(audioOutDir, "sharedassets0.assets");
        byte[] replacementWav = BuildSinePcm16Wav(sampleRate: 22050, channels: 1, frameCount: 4410, freqHz: 660.0);
        var audioSpec = AudioClipReplacementSpec.FromWavBytes(replacementWav, writeToStreamedResource: true);
        AudioClipEditResult audioRes = AudioClipEditor.WriteStandaloneEditedCopy(srcAssets, audioPathId, audioSpec, audioOutPath);
        Assert.True(audioRes.IsStreamed);
        Assert.NotNull(audioRes.SidecarResourcePath);
        Assert.True(File.Exists(audioRes.SidecarResourcePath!));
        AssertStrictRoundTrip(srcAssets, audioOutPath, "sharedassets0.assets", audioPathId, ClassIDType.AudioClip, (obj, _) =>
        {
            var clip = Assert.IsType<AudioClip>(obj);
            Assert.Equal(1, clip.m_Channels);
            Assert.Equal(22050, clip.m_Frequency);
            Assert.Equal(audioSpec.PayloadBytes, clip.m_AudioData.GetData());
            var (_, decodedWav) = AssetExportHelper.PrepareAudioExport(clip, clip.m_AudioData.GetData(), Fsb5ExportMode.Wav);
            Assert.Equal(replacementWav, decodedWav);
        });

        // 3. Material (binary mode)
        string matOutDir = CreateChildDir(caseDir, "out_mat");
        string matOutPath = Path.Combine(matOutDir, "sharedassets0.assets");
        MaterialEditor.WriteStandaloneEditedCopy(srcAssets, matPathId, CreateLegacyMaterialSpec(), matOutPath);
        AssertStrictRoundTrip(srcAssets, matOutPath, "sharedassets0.assets", matPathId, ClassIDType.Material, (obj, _) =>
            AssertLegacyMaterialApplied(Assert.IsType<Material>(obj)));

        // 4. Mesh (binary mode, inline)
        string meshOutDir = CreateChildDir(caseDir, "out_mesh");
        string meshOutPath = Path.Combine(meshOutDir, "sharedassets0.assets");
        MeshEditor.WriteStandaloneEditedCopy(srcAssets, meshPathId, BuildTriangleMeshSpec(writeToStreamedResS: false), meshOutPath);
        AssertStrictRoundTrip(srcAssets, meshOutPath, "sharedassets0.assets", meshPathId, ClassIDType.Mesh, (obj, _) =>
            AssertTriangleMeshApplied(Assert.IsType<Mesh>(obj), expectedMeshChannels));

        // 5. AnimationClip (binary mode)
        string animOutDir = CreateChildDir(caseDir, "out_anim");
        string animOutPath = Path.Combine(animOutDir, "sharedassets0.assets");
        AnimationClipEditor.WriteStandaloneEditedCopy(srcAssets, animPathId, CreateLegacyAnimationSpec("player_clip_edited"), animOutPath);
        AssertStrictRoundTrip(srcAssets, animOutPath, "sharedassets0.assets", animPathId, ClassIDType.AnimationClip, (obj, _) =>
        {
            var clip = Assert.IsType<AnimationClip>(obj);
            Assert.Equal("player_clip_edited", clip.m_Name);
            Assert.Equal(30f, clip.m_SampleRate, precision: 3);
        });

        Assert.Equal(origAssetsSha, HashFile(srcAssets));
        Assert.Equal(origResSSha, HashFile(srcResS));
        Assert.Equal(origResourceSha, HashFile(srcResource));
    }

    [Theory]
    [InlineData("5.6/fixture/StandaloneWindows64/lz4/fixture", "5.6.7f1", false, 8)]
    [InlineData("2017.4/fixture/StandaloneWindows64/lz4/fixture", "2017.4.40f1", true, 8)]
    [InlineData("2018.4/fixture/StandaloneWindows64/lz4/fixture", "2018.4.36f1", true, 14)]
    [InlineData("2019.4/fixture/StandaloneWindows64/lz4/fixture", "2019.4.41f2", true, 14)]
    [InlineData("2020.3/fixture/StandaloneWindows64/lz4/fixture", "2020.3.48f1", true, 14)]
    public void MultiAssetLegacyEditing_RealUnity56Through20203_EditsAllEightAssetClassesWithFullReadBack(
        string relativeFixturePath,
        string expectedUnityVersion,
        bool streamTextureToResS,
        int expectedMeshChannels)
    {
        string caseDir = CreateSubDir("multi8_" + SanitizeToken(expectedUnityVersion));
        string sourceCopy = CopyFixtureTo(relativeFixturePath, caseDir, "fixture");
        string originalSha256 = HashFile(sourceCopy);
        var origProbe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(sourceCopy);

        string entryName;
        long texPathId;
        long audioPathId;
        long siblingAudioPathId;
        byte[] origSiblingAudioWav;
        long meshPathId;
        bool origMeshStreamed;
        long matPathId;
        long animPathId;
        long mbPathId;
        long trPathId;
        long goPathId;
        int origGoComponentCount;

        using (var am = CreateIsolatedManager())
        {
            am.LoadFiles(sourceCopy);
            var sf = Assert.Single(am.assetsFileList);
            Assert.StartsWith(expectedUnityVersion, sf.unityVersion, StringComparison.Ordinal);

            entryName = sf.fileName;
            texPathId = sf.Objects.OfType<Texture2D>().Single(static t => t.m_Name == "tex_rgba32").m_PathID;

            var sine = sf.Objects.OfType<AudioClip>().Single(static a => a.m_Name == "sine_pcm");
            var stereo = sf.Objects.OfType<AudioClip>().Single(static a => a.m_Name == "stereo_pcm");
            audioPathId = sine.m_PathID;
            siblingAudioPathId = stereo.m_PathID;
            origSiblingAudioWav = AssetExportHelper.PrepareAudioExport(stereo, stereo.m_AudioData.GetData(), Fsb5ExportMode.Wav).Data;

            var mesh = sf.Objects.OfType<Mesh>().Single(static m => m.m_Name == "fixture_grid");
            meshPathId = mesh.m_PathID;
            origMeshStreamed = mesh.m_StreamData is { size: > 0 };

            matPathId = sf.Objects.OfType<Material>().Single(static m => m.m_Name == "fixture_standard").m_PathID;
            animPathId = sf.Objects.OfType<AnimationClip>().Single(static a => a.m_Name == "fixture_move").m_PathID;
            mbPathId = FindRichMonoBehaviour(sf).m_PathID;
            trPathId = sf.Objects.OfType<Transform>().First().m_PathID;

            var go = sf.Objects.OfType<GameObject>().Single(static g => g.m_Name == "FixtureRoot");
            goPathId = go.m_PathID;
            origGoComponentCount = go.m_Components.Length;
        }

        // 1. Texture2D (inline on 5.6, streamed .resS on 2017.4-2020.3)
        byte[] texPixels = CreateSolidRgba(8, 8, 190, 95, 45, 255);
        var texSpec = Texture2DReplacementSpec.FromRgba32(8, 8, texPixels, generateMipmaps: true, writeToStreamedResS: streamTextureToResS);
        string outTex = Path.Combine(caseDir, "edited_tex.bundle");
        Texture2DEditResult texRes = Texture2DEditor.WriteBundleEditedCopy(sourceCopy, entryName, texPathId, texSpec, outTex, compression: null);
        Assert.Equal(streamTextureToResS, texRes.IsStreamed);
        AssertPreservesContainerMetadata(origProbe, outTex);
        AssertStrictRoundTrip(sourceCopy, outTex, entryName, texPathId, ClassIDType.Texture2D, (obj, _) =>
        {
            var tex = Assert.IsType<Texture2D>(obj);
            Assert.Equal(8, tex.m_Width);
            Assert.Equal(8, tex.m_Height);
            Assert.Equal(TextureFormat.RGBA32, tex.m_TextureFormat);
            Assert.Equal(4, tex.m_MipCount);
            Assert.Equal(texSpec.ImageData, tex.image_data.GetData());
            if (streamTextureToResS)
            {
                Assert.NotNull(tex.m_StreamData);
                Assert.False(string.IsNullOrEmpty(tex.m_StreamData!.path));
                Assert.Equal((uint)texSpec.ImageData.Length, tex.m_StreamData.size);
            }
            else
            {
                Assert.True(string.IsNullOrEmpty(tex.m_StreamData?.path));
            }
        });

        // 2. AudioClip (streamed .resource)
        byte[] replacementWav = BuildSinePcm16Wav(sampleRate: 22050, channels: 1, frameCount: 4410, freqHz: 784.0);
        var audioSpec = AudioClipReplacementSpec.FromWavBytes(replacementWav, writeToStreamedResource: true);
        string outAudio = Path.Combine(caseDir, "edited_audio.bundle");
        AudioClipEditResult audioRes = AudioClipEditor.WriteBundleEditedCopy(sourceCopy, entryName, audioPathId, audioSpec, outAudio, compression: null);
        Assert.True(audioRes.IsStreamed);
        Assert.NotNull(audioRes.SidecarResourcePath);
        AssertPreservesContainerMetadata(origProbe, outAudio);
        AssertStrictRoundTrip(sourceCopy, outAudio, entryName, audioPathId, ClassIDType.AudioClip, (obj, sf) =>
        {
            var clip = Assert.IsType<AudioClip>(obj);
            Assert.Equal(1, clip.m_Channels);
            Assert.Equal(22050, clip.m_Frequency);
            Assert.Equal(audioSpec.PayloadBytes, clip.m_AudioData.GetData());
            var (_, decodedWav) = AssetExportHelper.PrepareAudioExport(clip, clip.m_AudioData.GetData(), Fsb5ExportMode.Wav);
            Assert.Equal(replacementWav, decodedWav);

            var sibClip = Assert.IsType<AudioClip>(sf.ObjectsDic[siblingAudioPathId]);
            var (_, sibWav) = AssetExportHelper.PrepareAudioExport(sibClip, sibClip.m_AudioData.GetData(), Fsb5ExportMode.Wav);
            Assert.Equal(origSiblingAudioWav, sibWav);
        });

        // 3. Mesh (8-channel on 5.6/2017.4, 14-channel on 2018.4-2020.3)
        var meshSpec = BuildTriangleMeshSpec(writeToStreamedResS: false);
        string outMesh = Path.Combine(caseDir, "edited_mesh.bundle");
        MeshEditResult meshRes = MeshEditor.WriteBundleEditedCopy(sourceCopy, entryName, meshPathId, meshSpec, outMesh, compression: null);
        Assert.Equal(3, meshRes.VertexCount);
        AssertPreservesContainerMetadata(origProbe, outMesh);
        if (!origMeshStreamed)
        {
            AssertStrictRoundTrip(sourceCopy, outMesh, entryName, meshPathId, ClassIDType.Mesh, (obj, _) =>
                AssertTriangleMeshApplied(Assert.IsType<Mesh>(obj), expectedMeshChannels));
        }
        else
        {
            AssertMeshEditWithPossibleResSRelocation(sourceCopy, outMesh, meshPathId, expectedMeshChannels);
        }

        // 4. Material
        string outMat = Path.Combine(caseDir, "edited_mat.bundle");
        MaterialEditor.WriteBundleEditedCopy(sourceCopy, entryName, matPathId, CreateLegacyMaterialSpec(), outMat, compression: null);
        AssertPreservesContainerMetadata(origProbe, outMat);
        AssertStrictRoundTrip(sourceCopy, outMat, entryName, matPathId, ClassIDType.Material, (obj, _) =>
            AssertLegacyMaterialApplied(Assert.IsType<Material>(obj)));

        // 5. AnimationClip
        string outAnim = Path.Combine(caseDir, "edited_anim.bundle");
        AnimationClipEditor.WriteBundleEditedCopy(sourceCopy, entryName, animPathId, CreateLegacyAnimationSpec("legacy_clip_edited"), outAnim, compression: null);
        AssertPreservesContainerMetadata(origProbe, outAnim);
        AssertStrictRoundTrip(sourceCopy, outAnim, entryName, animPathId, ClassIDType.AnimationClip, (obj, _) =>
        {
            var clip = Assert.IsType<AnimationClip>(obj);
            Assert.Equal("legacy_clip_edited", clip.m_Name);
            Assert.Equal(30f, clip.m_SampleRate, precision: 3);
        });

        // 6. MonoBehaviour (TypeTree field patching)
        var mbPatches = new MonoBehaviourFieldPatch[]
        {
            new("intValue", "2026"),
            new("floatValue", "7.5"),
            new("text", "legacy_mb_updated"),
            new("nested.id", "77"),
            new("names[0]", "slot_zero_legacy")
        };
        string outMb = Path.Combine(caseDir, "edited_mb.bundle");
        MonoBehaviourFieldEditor.WriteBundleEditedCopy(sourceCopy, entryName, mbPathId, mbPatches, outMb, compression: null);
        AssertPreservesContainerMetadata(origProbe, outMb);
        AssertStrictRoundTrip(sourceCopy, outMb, entryName, mbPathId, ClassIDType.MonoBehaviour, (obj, _) =>
        {
            var mb = Assert.IsType<MonoBehaviour>(obj);
            var tree = Assert.IsType<OrderedDictionary>(mb.ToType());
            Assert.Equal(2026, Convert.ToInt32(tree["intValue"], CultureInfo.InvariantCulture));
            Assert.Equal(7.5f, Convert.ToSingle(tree["floatValue"], CultureInfo.InvariantCulture), precision: 4);
            Assert.Equal("legacy_mb_updated", tree["text"]);
            var nested = Assert.IsType<OrderedDictionary>(tree["nested"]);
            Assert.Equal(77, Convert.ToInt32(nested["id"], CultureInfo.InvariantCulture));
            var names = Assert.IsAssignableFrom<IList>(tree["names"]);
            Assert.Equal("slot_zero_legacy", names[0]);
        });

        // 7. Transform
        var trSpec = new TransformEditSpec
        {
            LocalPosition = new Vector3(9.25f, -3.5f, 14.75f),
            LocalRotation = new Quaternion(0f, 0f, 0f, 1f),
            LocalScale = new Vector3(1.25f, 2.5f, 0.5f)
        };
        string outTr = Path.Combine(caseDir, "edited_tr.bundle");
        TransformGameObjectEditor.WriteBundleTransformEditedCopy(sourceCopy, entryName, trPathId, trSpec, outTr, compression: null);
        AssertPreservesContainerMetadata(origProbe, outTr);
        AssertStrictRoundTrip(sourceCopy, outTr, entryName, trPathId, ClassIDType.Transform, (obj, _) =>
        {
            var tr = Assert.IsAssignableFrom<Transform>(obj);
            Assert.Equal(trSpec.LocalPosition!.Value, tr.m_LocalPosition);
            Assert.Equal(trSpec.LocalRotation!.Value, tr.m_LocalRotation);
            Assert.Equal(trSpec.LocalScale!.Value, tr.m_LocalScale);
        });

        // 8. GameObject
        var goSpec = new GameObjectEditSpec
        {
            Name = "FixtureRootLegacyEdited",
            Layer = 5,
            IsActive = false
        };
        string outGo = Path.Combine(caseDir, "edited_go.bundle");
        TransformGameObjectEditor.WriteBundleGameObjectEditedCopy(sourceCopy, entryName, goPathId, goSpec, outGo, compression: null);
        AssertPreservesContainerMetadata(origProbe, outGo);
        AssertStrictRoundTrip(sourceCopy, outGo, entryName, goPathId, ClassIDType.GameObject, (obj, _) =>
        {
            var go = Assert.IsType<GameObject>(obj);
            Assert.Equal("FixtureRootLegacyEdited", go.m_Name);
            Assert.Equal(5, go.m_Layer);
            Assert.False(go.m_IsActive);
            Assert.Equal(origGoComponentCount, go.m_Components.Length);
        });

        Assert.Equal(originalSha256, HashFile(sourceCopy));
    }

    [Theory]
    [InlineData("5.6/fixture/StandaloneWindows64/lz4/fixture", "5.6.7f1", 6u, SerializedFileFormatVersion.RefactorTypeData, false)]
    [InlineData("2019.4/fixture/StandaloneWindows64/lz4/fixture", "2019.4.41f2", 7u, SerializedFileFormatVersion.StoresTypeDependencies, true)]
    public void BatchAssetEditor_Legacy56And20194Bundles_SimultaneousMultiAssetEditPreservesUntouchedObjects(
        string relativeFixturePath,
        string expectedUnityVersion,
        uint expectedBundleVersion,
        SerializedFileFormatVersion expectedFormat,
        bool streamTexture)
    {
        string caseDir = CreateSubDir("batch_" + SanitizeToken(expectedUnityVersion));
        string sourceCopy = CopyFixtureTo(relativeFixturePath, caseDir, "fixture");
        string originalSha256 = HashFile(sourceCopy);
        var origProbe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(sourceCopy);
        Assert.Equal(expectedBundleVersion, origProbe.BundleFormatVersion);

        string entryName;
        long textPathId;
        long matPathId;
        long trPathId;
        long texPathId;
        int totalObjects;

        using (var am = CreateIsolatedManager())
        {
            am.LoadFiles(sourceCopy);
            var sf = Assert.Single(am.assetsFileList);
            Assert.Equal(expectedFormat, sf.header.m_Version);
            entryName = sf.fileName;
            totalObjects = sf.m_Objects.Count;
            textPathId = sf.Objects.OfType<TextAsset>().Single(static t => t.m_Name == "notes").m_PathID;
            matPathId = sf.Objects.OfType<Material>().Single(static m => m.m_Name == "fixture_standard").m_PathID;
            trPathId = sf.Objects.OfType<Transform>().First().m_PathID;
            texPathId = sf.Objects.OfType<Texture2D>().Single(static t => t.m_Name == "tex_rgba32").m_PathID;
        }

        byte[] batchTextBytes = Encoding.UTF8.GetBytes(SpecialUtf8Text + "\nbatch-multi-asset-" + expectedUnityVersion);
        var matSpec = CreateLegacyMaterialSpec();
        var trSpec = new TransformEditSpec
        {
            LocalPosition = new Vector3(4.5f, 8.25f, -2.75f),
            LocalScale = new Vector3(2f, 1.5f, 0.75f)
        };
        byte[] texPixels = CreateSolidRgba(8, 8, 50, 175, 225, 255);
        var texSpec = Texture2DReplacementSpec.FromRgba32(8, 8, texPixels, generateMipmaps: false, writeToStreamedResS: streamTexture);

        var operations = new BatchEditOperation[]
        {
            new BatchTextAssetEdit(entryName, textPathId, batchTextBytes),
            new BatchMaterialEdit(entryName, matPathId, matSpec),
            new BatchTransformEdit(entryName, trPathId, trSpec),
            new BatchTexture2DEdit(entryName, texPathId, texSpec)
        };

        string outBundle = Path.Combine(caseDir, "batch_edited.bundle");
        BatchEditResult batchResult = BatchAssetEditor.WriteBundleBatchEditedCopy(
            sourceCopy,
            operations,
            outBundle,
            compression: null);

        Assert.Equal(4, batchResult.AppliedOperationCount);
        Assert.Equal(4, batchResult.AppliedOperations.Count);
        Assert.Equal(originalSha256, HashFile(sourceCopy));
        AssertPreservesContainerMetadata(origProbe, outBundle);

        var report = EditRoundTripVerifier.VerifyRoundTrip(
            sourceCopy,
            outBundle,
            new[]
            {
                new EditedObjectExpectation
                {
                    SerializedFileName = entryName,
                    PathId = textPathId,
                    ExpectedClassId = ClassIDType.TextAsset,
                    AssertEditedObject = (obj, _) =>
                        Assert.Equal(batchTextBytes, Assert.IsType<TextAsset>(obj).m_Script)
                },
                new EditedObjectExpectation
                {
                    SerializedFileName = entryName,
                    PathId = matPathId,
                    ExpectedClassId = ClassIDType.Material,
                    AssertEditedObject = (obj, _) =>
                        AssertLegacyMaterialApplied(Assert.IsType<Material>(obj))
                },
                new EditedObjectExpectation
                {
                    SerializedFileName = entryName,
                    PathId = trPathId,
                    ExpectedClassId = ClassIDType.Transform,
                    AssertEditedObject = (obj, _) =>
                    {
                        var tr = Assert.IsAssignableFrom<Transform>(obj);
                        Assert.Equal(trSpec.LocalPosition!.Value, tr.m_LocalPosition);
                        Assert.Equal(trSpec.LocalScale!.Value, tr.m_LocalScale);
                    }
                },
                new EditedObjectExpectation
                {
                    SerializedFileName = entryName,
                    PathId = texPathId,
                    ExpectedClassId = ClassIDType.Texture2D,
                    AssertEditedObject = (obj, _) =>
                    {
                        var tex = Assert.IsType<Texture2D>(obj);
                        Assert.Equal(8, tex.m_Width);
                        Assert.Equal(8, tex.m_Height);
                        Assert.Equal(texSpec.ImageData, tex.image_data.GetData());
                    }
                }
            });

        Assert.True(report.Passed, report.ToSummaryString());
        Assert.Empty(report.Issues);
        Assert.Equal(4, report.EditedObjectsVerified);
        Assert.Equal(totalObjects - 4, report.UntouchedObjectsVerified);
        Assert.True(report.UntouchedPPtrReferencesVerified > 0);
    }

    [Fact]
    public void RealLegacySpritesAndHdrTerrainFixtures_RoundtripAndEditPreservingSpritesAtlasAndTerrain()
    {
        // 1. Unity 5.6 sprites bundle: no-op + batch edit Texture2D & Transform preserving all Sprite objects
        {
            string dir = CreateSubDir("sprites_56");
            string src = CopyFixtureTo("5.6/StandaloneWindows64/sprites", dir, "sprites");
            var origProbe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(src);
            Assert.Equal(6u, origProbe.BundleFormatVersion);

            using (var noOp = EditRoundTripVerifier.BuildNoOpRepackedContainerToFile(src, bundleCompression: null))
            {
                AssertPreservesContainerMetadata(origProbe, noOp.ContainerFilePath);
                var noOpReport = EditRoundTripVerifier.VerifyNoOpRoundTrip(src, noOp.ContainerFilePath);
                Assert.True(noOpReport.Passed, noOpReport.ToSummaryString());
            }

            string entryName;
            long texPathId;
            long trPathId;
            int spriteCount;

            using (var am = CreateIsolatedManager())
            {
                am.LoadFiles(src);
                var sf = Assert.Single(am.assetsFileList);
                Assert.Equal(SerializedFileFormatVersion.RefactorTypeData, sf.header.m_Version);
                entryName = sf.fileName;
                texPathId = sf.Objects.OfType<Texture2D>().First(static t => t.m_Width > 0 && t.m_Height > 0).m_PathID;
                trPathId = sf.Objects.OfType<Transform>().First().m_PathID;
                spriteCount = sf.Objects.OfType<Sprite>().Count();
                Assert.True(spriteCount >= 12);
            }

            var texSpec = Texture2DReplacementSpec.FromRgba32(
                8, 8, CreateSolidRgba(8, 8, 120, 200, 90, 255), generateMipmaps: false, writeToStreamedResS: false);
            var trSpec = new TransformEditSpec { LocalPosition = new Vector3(1.5f, 2.5f, 3.5f) };
            string edited = Path.Combine(dir, "sprites56_edited.bundle");

            BatchAssetEditor.WriteBundleBatchEditedCopy(
                src,
                new BatchEditOperation[]
                {
                    new BatchTexture2DEdit(entryName, texPathId, texSpec),
                    new BatchTransformEdit(entryName, trPathId, trSpec)
                },
                edited,
                compression: null);

            AssertPreservesContainerMetadata(origProbe, edited);
            var report = EditRoundTripVerifier.VerifyRoundTrip(
                src,
                edited,
                new[]
                {
                    new EditedObjectExpectation
                    {
                        SerializedFileName = entryName,
                        PathId = texPathId,
                        ExpectedClassId = ClassIDType.Texture2D,
                        AssertEditedObject = (obj, _) =>
                            Assert.Equal(texSpec.ImageData, Assert.IsType<Texture2D>(obj).image_data.GetData())
                    },
                    new EditedObjectExpectation
                    {
                        SerializedFileName = entryName,
                        PathId = trPathId,
                        ExpectedClassId = ClassIDType.Transform,
                        AssertEditedObject = (obj, sf) =>
                        {
                            Assert.Equal(trSpec.LocalPosition!.Value, Assert.IsAssignableFrom<Transform>(obj).m_LocalPosition);
                            var sprites = sf.Objects.OfType<Sprite>().ToList();
                            Assert.Equal(spriteCount, sprites.Count);
                            Assert.All(sprites, static s => Assert.True(s.m_Rect.width > 0f && s.m_Rect.height > 0f));
                        }
                    }
                });
            Assert.True(report.Passed, report.ToSummaryString());
        }

        // 2. Unity 2019.4 sprites bundle: no-op + edit Texture2D preserving SpriteAtlas and all Sprites
        {
            string dir = CreateSubDir("sprites_20194");
            string src = CopyFixtureTo("2019.4/StandaloneWindows64/sprites", dir, "sprites");
            var origProbe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(src);
            Assert.Equal(7u, origProbe.BundleFormatVersion);

            using (var noOp = EditRoundTripVerifier.BuildNoOpRepackedContainerToFile(src, bundleCompression: null))
            {
                AssertPreservesContainerMetadata(origProbe, noOp.ContainerFilePath);
                var noOpReport = EditRoundTripVerifier.VerifyNoOpRoundTrip(src, noOp.ContainerFilePath);
                Assert.True(noOpReport.Passed, noOpReport.ToSummaryString());
            }

            string entryName;
            long texPathId;
            int spriteCount;

            using (var am = CreateIsolatedManager())
            {
                am.LoadFiles(src);
                var sf = Assert.Single(am.assetsFileList);
                Assert.Equal(SerializedFileFormatVersion.StoresTypeDependencies, sf.header.m_Version);
                entryName = sf.fileName;
                texPathId = sf.Objects.OfType<Texture2D>().First(static t => t.m_Width > 0 && t.m_Height > 0).m_PathID;
                spriteCount = sf.Objects.OfType<Sprite>().Count();
                Assert.True(spriteCount >= 12);
            }

            var texSpec = Texture2DReplacementSpec.FromRgba32(
                8, 8, CreateSolidRgba(8, 8, 90, 140, 230, 255), generateMipmaps: false, writeToStreamedResS: true);
            string edited = Path.Combine(dir, "sprites20194_edited.bundle");
            Texture2DEditor.WriteBundleEditedCopy(src, entryName, texPathId, texSpec, edited, compression: null);

            AssertPreservesContainerMetadata(origProbe, edited);
            AssertStrictRoundTrip(src, edited, entryName, texPathId, ClassIDType.Texture2D, (obj, sf) =>
            {
                Assert.Equal(texSpec.ImageData, Assert.IsType<Texture2D>(obj).image_data.GetData());
                var sprites = sf.Objects.OfType<Sprite>().ToList();
                Assert.Equal(spriteCount, sprites.Count);
                Assert.All(sprites, static s => Assert.True(s.m_Rect.width > 0f && s.m_Rect.height > 0f));
            });
        }

        // 3. Unity 2019.4 hdr-terrain bundle: no-op + batch edit grass texture & terrain Transform preserving HDR textures & TerrainData
        {
            string dir = CreateSubDir("hdr_terrain_20194");
            string src = CopyFixtureTo("2019.4/StandaloneWindows64/hdr-terrain", dir, "hdr-terrain");
            var origProbe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(src);
            Assert.Equal(7u, origProbe.BundleFormatVersion);

            using (var noOp = EditRoundTripVerifier.BuildNoOpRepackedContainerToFile(src, bundleCompression: null))
            {
                AssertPreservesContainerMetadata(origProbe, noOp.ContainerFilePath);
                var noOpReport = EditRoundTripVerifier.VerifyNoOpRoundTrip(src, noOp.ContainerFilePath);
                Assert.True(noOpReport.Passed, noOpReport.ToSummaryString());
            }

            string entryName;
            long grassTexId;
            long trPathId;

            using (var am = CreateIsolatedManager())
            {
                am.LoadFiles(src);
                var sf = Assert.Single(am.assetsFileList);
                Assert.Equal(SerializedFileFormatVersion.StoresTypeDependencies, sf.header.m_Version);
                entryName = sf.fileName;
                grassTexId = sf.Objects.OfType<Texture2D>().Single(static t => t.m_Name == "tex_terrain_grass").m_PathID;
                trPathId = sf.Objects.OfType<Transform>().First().m_PathID;
                Assert.NotEmpty(sf.Objects.OfType<Terrain>());
            }

            var grassSpec = Texture2DReplacementSpec.FromRgba32(
                8, 8, CreateSolidRgba(8, 8, 40, 180, 60, 255), generateMipmaps: false, writeToStreamedResS: true);
            var trSpec = new TransformEditSpec { LocalPosition = new Vector3(-16f, 0f, -16f) };
            string edited = Path.Combine(dir, "hdr_terrain_edited.bundle");

            BatchAssetEditor.WriteBundleBatchEditedCopy(
                src,
                new BatchEditOperation[]
                {
                    new BatchTexture2DEdit(entryName, grassTexId, grassSpec),
                    new BatchTransformEdit(entryName, trPathId, trSpec)
                },
                edited,
                compression: null);

            AssertPreservesContainerMetadata(origProbe, edited);
            var report = EditRoundTripVerifier.VerifyRoundTrip(
                src,
                edited,
                new[]
                {
                    new EditedObjectExpectation
                    {
                        SerializedFileName = entryName,
                        PathId = grassTexId,
                        ExpectedClassId = ClassIDType.Texture2D,
                        AssertEditedObject = (obj, _) =>
                            Assert.Equal(grassSpec.ImageData, Assert.IsType<Texture2D>(obj).image_data.GetData())
                    },
                    new EditedObjectExpectation
                    {
                        SerializedFileName = entryName,
                        PathId = trPathId,
                        ExpectedClassId = ClassIDType.Transform,
                        AssertEditedObject = (obj, sf) =>
                        {
                            Assert.Equal(trSpec.LocalPosition!.Value, Assert.IsAssignableFrom<Transform>(obj).m_LocalPosition);
                            var terrains = sf.Objects.OfType<Terrain>().ToList();
                            Assert.NotEmpty(terrains);
                            Assert.All(terrains, static t => Assert.False(t.IsTruncated));
                        }
                    }
                });
            Assert.True(report.Passed, report.ToSummaryString());
        }
    }

    [Fact]
    public void RealUnity20203ManagedReferencesV1Fixture_RoundtripAndGraphEditPreservesPositionalRidsAndCycles()
    {
        string dir = CreateSubDir("managed_ref_20203");
        string src = CopyFixtureTo("editor-roundtrip/2020.3/managed-references/graph-source", dir, "graph-source");
        string originalSha256 = HashFile(src);
        var origProbe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(src);
        Assert.Equal("UnityFS", origProbe.BundleSignature);
        Assert.Equal(8u, origProbe.BundleFormatVersion);

        using (var noOp = EditRoundTripVerifier.BuildNoOpRepackedContainerToFile(src, bundleCompression: null))
        {
            AssertPreservesContainerMetadata(origProbe, noOp.ContainerFilePath);
            var noOpReport = EditRoundTripVerifier.VerifyNoOpRoundTrip(src, noOp.ContainerFilePath);
            Assert.True(noOpReport.Passed, noOpReport.ToSummaryString());
        }

        string entryName;
        long monoPathId;
        AssetEditCommand managedCmd;

        using (var am = CreateIsolatedManager())
        {
            am.LoadFiles(src);
            var sf = Assert.Single(am.assetsFileList);
            Assert.Equal(SerializedFileFormatVersion.LargeFilesSupport, sf.header.m_Version);
            entryName = sf.fileName;

            var mono = Assert.Single(sf.Objects.OfType<MonoBehaviour>());
            monoPathId = mono.m_PathID;

            var origLayout = ManagedReferenceEditLayout.Resolve(sf, mono.serializedType!.m_Type!, mono.ToType()!);
            Assert.NotNull(origLayout);
            Assert.Equal(1, origLayout!.Version);
            Assert.True(origLayout.HasCycles);

            var spec = new ManagedReferenceEditSpec(new[]
            {
                new ManagedReferenceRecordEdit(
                    0L,
                    "GraphLeaf",
                    DataJson: """{"next":{"id":1},"group":{"label":"legacy_v1_edited","children":[{"id":1},{"id":0}]},"radius":8.25}""")
            });

            managedCmd = AssetEditCommand.CreateModifyManagedReferences(mono, spec, src);
            var validation = managedCmd.Validate(mono, sf);
            Assert.True(validation.IsValid, validation.ToSummaryString());
            Assert.Equal(EditSupportLevel.Supported, validation.SupportLevel);
        }

        string editedPath = Path.Combine(dir, "graph_edited.bundle");
        var patchResult = EditRoundTripVerifier.WritePatchedContainerCopy(
            src,
            editedPath,
            new[] { managedCmd },
            bundleCompression: null);
        Assert.Equal(1, patchResult.AppliedCommandCount);
        AssertPreservesContainerMetadata(origProbe, editedPath);

        AssertStrictRoundTrip(src, editedPath, entryName, monoPathId, ClassIDType.MonoBehaviour, (obj, sf) =>
        {
            var editedMono = Assert.IsType<MonoBehaviour>(obj);
            var parsed = Assert.IsType<OrderedDictionary>(editedMono.ToType());
            Assert.Equal(123456, parsed["marker"]);

            var layout = ManagedReferenceEditLayout.Resolve(sf, editedMono.serializedType!.m_Type!, parsed);
            Assert.NotNull(layout);
            Assert.Equal(1, layout!.Version);
            Assert.True(layout.HasCycles);
            Assert.Equal("GraphLeaf", layout.Entries.Single(static e => e.Rid == 0L).ClassName);
            Assert.Equal(8.25f, layout.Entries.Single(static e => e.Rid == 0L).Data["radius"]);
            Assert.Equal(2.25f, layout.Entries.Single(static e => e.Rid == 1L).Data["radius"]);
            Assert.Contains(layout.Links, static l => l.SourceRid == 0L && l.TargetRid == 0L && l.FieldPath == "group.children[1]");
        });

        Assert.Equal(originalSha256, HashFile(src));
    }

    [Theory]
    [InlineData("5.6/fixture/StandaloneWindows64/lz4/fixture", "5.6")]
    [InlineData("2019.4/fixture/StandaloneWindows64/lz4/fixture", "2019.4")]
    public async Task CancellationMidWrite_RealLegacyBundles_LeavesOriginalUntouchedWithNoCorruptOutputOrTempLeaks(
        string relativeFixturePath,
        string versionTag)
    {
        string caseDir = CreateSubDir("cancel_" + SanitizeToken(versionTag));
        string sourceCopy = CopyFixtureTo(relativeFixturePath, caseDir, "fixture");
        string originalSha256 = HashFile(sourceCopy);

        string entryName;
        long notesPathId;
        using (var am = CreateIsolatedManager())
        {
            am.LoadFiles(sourceCopy);
            var sf = Assert.Single(am.assetsFileList);
            entryName = sf.fileName;
            notesPathId = sf.Objects.OfType<TextAsset>().Single(static t => t.m_Name == "notes").m_PathID;
        }

        // 1. Mid-stream cancellation of direct BundleTextAssetEditor repack leaves zero output and zero temp leaks.
        string directOutDir = Path.Combine(caseDir, "direct_out");
        Directory.CreateDirectory(directOutDir);
        string directOutPath = Path.Combine(directOutDir, "cancelled.bundle");
        byte[] largePayload = Encoding.UTF8.GetBytes(new string('C', 256 * 1024));

        using (var cts = new CancellationTokenSource())
        using (var cancelStream = new CancelMidReadStream(largePayload, cts))
        {
            Assert.ThrowsAny<OperationCanceledException>(() =>
                BundleTextAssetEditor.WriteRepackedCopy(
                    sourceCopy,
                    entryName,
                    notesPathId,
                    cancelStream,
                    directOutPath,
                    compression: null,
                    cancellationToken: cts.Token));
            Assert.InRange(cancelStream.Position, 1L, cancelStream.Length - 1);
        }

        Assert.False(File.Exists(directOutPath));
        Assert.Empty(Directory.GetFiles(directOutDir));
        Assert.Equal(originalSha256, HashFile(sourceCopy));

        // 2. Mid-write cancellation during transactional staging leaves target untouched and removes staged temp files.
        string journalDir = Path.Combine(caseDir, "journals");
        using TransactionalEditPreview preview = TransactionalEditUseCases.StageAndPreviewEdits(
            sourceCopy,
            new[] { TransactionalEditOperation.ReplaceTextAsset(notesPathId, SpecialUtf8Text + "\ncancel-tx") },
            bundleCompression: null);

        using var txCts = new CancellationTokenSource();
        using var txStream = new CancelMidReadStream(preview.PatchedBytes, txCts);

        TransactionResult txResult = await AssetEditTransaction.ExecuteAsync(
            new[] { FileEditOperation.FromStream(sourceCopy, txStream, expectedOriginalSha256: originalSha256) },
            new AssetEditTransactionOptions
            {
                JournalDirectory = journalDir,
                RootDirectory = caseDir
            },
            txCts.Token);

        Assert.InRange(txStream.Position, 1L, txStream.Length - 1);
        Assert.Equal(TransactionStatus.Canceled, txResult.Status);
        Assert.NotNull(txResult.JournalPath);

        var journal = AssetEditTransaction.ReadJournal(txResult.JournalPath!);
        Assert.Equal(TransactionJournalState.RolledBack, journal.State);
        Assert.False(File.Exists(Assert.Single(journal.Entries).TempStagedPath));
        Assert.Equal(originalSha256, HashFile(sourceCopy));
    }

    [Theory]
    [InlineData("5.6/fixture/StandaloneWindows64/lz4/fixture", "5.6", false)]
    [InlineData("5.6/fixture/StandaloneWindows64/lz4/fixture", "5.6", true)]
    [InlineData("2019.4/fixture/StandaloneWindows64/lz4/fixture", "2019.4", false)]
    [InlineData("2019.4/fixture/StandaloneWindows64/lz4/fixture", "2019.4", true)]
    public async Task TransactionalPartialFailureRecovery_RealLegacyBundles_RestoresExactOriginalSha256(
        string relativeFixturePath,
        string versionTag,
        bool interruptRollback)
    {
        string caseDir = CreateSubDir($"tx_recover_{SanitizeToken(versionTag)}_{(interruptRollback ? "interrupted" : "auto")}");
        string livePrimary = CopyFixtureTo(relativeFixturePath, caseDir, "primary.bundle");
        string originalPrimarySha = HashFile(livePrimary);
        string journalDir = Path.Combine(caseDir, "journals");

        long notesPathId;
        using (var am = CreateIsolatedManager())
        {
            am.LoadFiles(livePrimary);
            var sf = Assert.Single(am.assetsFileList);
            notesPathId = sf.Objects.OfType<TextAsset>().Single(static t => t.m_Name == "notes").m_PathID;
        }

        // 1. Single-file in-place commit fails after live replacement; rollback or recovery restores exact original SHA-256.
        using TransactionalEditPreview preview = TransactionalEditUseCases.StageAndPreviewEdits(
            livePrimary,
            new[] { TransactionalEditOperation.ReplaceTextAsset(notesPathId, SpecialUtf8Text + "\npartial-failure-test") },
            bundleCompression: null);
        Assert.True(preview.ContainerProbe.IsWritableContainer, preview.ContainerProbe.DiagnosticReason);

        bool reachedCommit = false;
        var faults = new DelegateTransactionFaultInjector(ctx =>
        {
            if (ctx.Stage == TransactionFaultStage.BeforeJournalCommitWrite)
            {
                reachedCommit = true;
                throw new IOException("Simulated crash after replacing live legacy bundle.");
            }
            if (interruptRollback && ctx.Stage == TransactionFaultStage.DuringRollback)
            {
                throw new IOException("Simulated crash during rollback of legacy bundle.");
            }
        });

        TransactionalEditCommitResult commitResult = await TransactionalEditUseCases.CommitTransactionalInPlaceAsync(
            preview,
            journalDir,
            TransactionBackupMode.Required,
            faults);

        Assert.True(reachedCommit, commitResult.FailureReason);
        Assert.False(commitResult.IsSuccess);
        Assert.NotNull(commitResult.JournalPath);
        Assert.Equal(
            interruptRollback ? TransactionStatus.RecoveryRequired : TransactionStatus.RolledBack,
            commitResult.TransactionResult?.Status);

        if (interruptRollback)
        {
            var interruptedJournal = AssetEditTransaction.ReadJournal(commitResult.JournalPath!);
            Assert.Equal(TransactionJournalState.RecoveryRequired, interruptedJournal.State);
            Assert.Equal(originalPrimarySha, HashFile(Assert.Single(interruptedJournal.Entries).BackupPath!));

            JournalInspectionAndRecoveryResult recovery = await TransactionalEditUseCases.InspectAndRecoverJournalsAsync(
                journalDir,
                applyRecovery: true);
            Assert.True(recovery.RecoveryApplied);
            Assert.NotNull(recovery.RecoveryReport);
        }

        var finalJournal = AssetEditTransaction.ReadJournal(commitResult.JournalPath!);
        Assert.Equal(TransactionJournalState.RolledBack, finalJournal.State);
        Assert.False(File.Exists(Assert.Single(finalJournal.Entries).TempStagedPath));
        Assert.Equal(originalPrimarySha, HashFile(livePrimary));

        // 2. Multi-file partial failure: target 0 replaced, target 1 fails before replace -> both restored to exact original SHA-256.
        string multiTarget0 = CopyFixtureTo(relativeFixturePath, caseDir, "multi_0.bundle");
        string multiTarget1 = CopyFixtureTo(relativeFixturePath, caseDir, "multi_1.bundle");
        string origMultiSha0 = HashFile(multiTarget0);
        string origMultiSha1 = HashFile(multiTarget1);
        string multiJournalDir = Path.Combine(caseDir, "multi_journals");

        TransactionResult multiResult = await AssetEditTransaction.ExecuteAsync(
            new[]
            {
                FileEditOperation.FromBytes(multiTarget0, preview.PatchedBytes, expectedOriginalSha256: origMultiSha0, label: "legacy-0"),
                FileEditOperation.FromBytes(multiTarget1, preview.PatchedBytes, expectedOriginalSha256: origMultiSha1, label: "legacy-1")
            },
            new AssetEditTransactionOptions
            {
                JournalDirectory = multiJournalDir,
                RootDirectory = caseDir,
                StagedFileVerifier = AssetEditTransaction.VerifyStagedUnityContainer,
                FaultInjector = new DelegateTransactionFaultInjector(ctx =>
                {
                    if (ctx.Stage == TransactionFaultStage.BeforeReplaceFile && ctx.OperationIndex == 1)
                    {
                        throw new IOException("Simulated second-file replacement failure.");
                    }
                })
            });

        Assert.Equal(TransactionStatus.RolledBack, multiResult.Status);
        Assert.Equal(origMultiSha0, HashFile(multiTarget0));
        Assert.Equal(origMultiSha1, HashFile(multiTarget1));
    }

    private static string LocateFixture(string relativePath) => UnityFixtureCorpus.File(relativePath);

    private string CreateSubDir(string name) => _root.CreateSubdirectory(name).FullName;

    private static string CreateChildDir(string parentDir, string childName)
    {
        string path = Path.Combine(parentDir, childName);
        Directory.CreateDirectory(path);
        return path;
    }

    private static string CopyFixtureTo(string relativeFixturePath, string destinationDir, string fileName)
    {
        string dest = Path.Combine(destinationDir, fileName);
        File.Copy(LocateFixture(relativeFixturePath), dest, overwrite: true);
        return dest;
    }

    private static string CopyFixtureWithSidecars(string relativeAssetsPath, string parentDir, string subDirName)
    {
        string src = LocateFixture(relativeAssetsPath);
        string srcDir = Path.GetDirectoryName(src)!;
        string destDir = Path.Combine(parentDir, subDirName);
        Directory.CreateDirectory(destDir);

        string baseName = Path.GetFileName(src);
        string destMain = Path.Combine(destDir, baseName);
        File.Copy(src, destMain, overwrite: true);

        string resS = src + ".resS";
        if (File.Exists(resS))
        {
            File.Copy(resS, destMain + ".resS", overwrite: true);
        }

        string resource = Path.Combine(srcDir, Path.GetFileNameWithoutExtension(baseName) + ".resource");
        if (File.Exists(resource))
        {
            File.Copy(resource, Path.Combine(destDir, Path.GetFileName(resource)), overwrite: true);
        }

        return destMain;
    }

    private static AssetsManager CreateIsolatedManager() => new()
    {
        AutoLoadExternalDependencies = false,
        AutoLoadCatalogDependencies = false,
        ReportInputFailures = true,
        LazyLoading = false
    };

    private static string HashFile(string path) =>
        AssetEditTransaction.CaptureFileFingerprint(path).Sha256 ?? throw new FileNotFoundException(null, path);

    private static Dictionary<long, string> CaptureObjectSha256Map(SerializedFile sf)
    {
        var hashes = new Dictionary<long, string>(sf.m_Objects.Count);
        foreach (ObjectInfo info in sf.m_Objects)
        {
            using var ms = new MemoryStream(checked((int)info.byteSize));
            sf.WriteRawObject(info, ms);
            hashes[info.m_PathID] = Convert.ToHexStringLower(SHA256.HashData(ms.ToArray()));
        }
        return hashes;
    }

    private static void AssertAllObjectHashesMatch(
        IReadOnlyDictionary<long, string> original,
        IReadOnlyDictionary<long, string> actual,
        IReadOnlySet<long>? excludedPathIds)
    {
        Assert.Equal(original.Count, actual.Count);
        foreach (var (pathId, origHash) in original)
        {
            if (excludedPathIds != null && excludedPathIds.Contains(pathId))
            {
                continue;
            }
            Assert.True(actual.TryGetValue(pathId, out string? actualHash), $"Missing PathID {pathId}.");
            Assert.Equal(origHash, actualHash);
        }
    }

    private static void AssertPreservesContainerMetadata(ContainerCapabilityProbeResult originalProbe, string outputPath)
    {
        var editedProbe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(outputPath);
        Assert.Equal(originalProbe.BundleSignature, editedProbe.BundleSignature);
        Assert.Equal(originalProbe.BundleFormatVersion, editedProbe.BundleFormatVersion);
        Assert.Equal(originalProbe.CompressionKind, editedProbe.CompressionKind);
    }

    private static void AssertStrictRoundTrip(
        string originalPath,
        string writtenPath,
        string serializedFileName,
        long editedPathId,
        ClassIDType expectedClassId,
        Action<AssetStudio.Object, SerializedFile> assertEdited)
    {
        var report = EditRoundTripVerifier.VerifyRoundTrip(
            originalPath,
            writtenPath,
            new[]
            {
                new EditedObjectExpectation
                {
                    SerializedFileName = serializedFileName,
                    PathId = editedPathId,
                    ExpectedClassId = expectedClassId,
                    AssertEditedObject = assertEdited
                }
            });
        Assert.True(report.Passed, report.ToSummaryString());
        Assert.Empty(report.Issues);
        Assert.Equal(1, report.EditedObjectsVerified);
        Assert.Equal(report.TotalObjectsVerified - 1, report.UntouchedObjectsVerified);
    }

    private static void AssertMeshEditWithPossibleResSRelocation(
        string originalPath,
        string writtenPath,
        long editedMeshPathId,
        int expectedChannels)
    {
        using var origAm = CreateIsolatedManager();
        origAm.LoadFiles(originalPath);
        var origSf = Assert.Single(origAm.assetsFileList);

        using var editAm = CreateIsolatedManager();
        editAm.LoadFiles(writtenPath);
        var editSf = Assert.Single(editAm.assetsFileList);

        Assert.Equal(origSf.header.m_Version, editSf.header.m_Version);
        Assert.Equal(origSf.m_Objects.Count, editSf.m_Objects.Count);

        var editedMesh = Assert.IsType<Mesh>(editSf.ObjectsDic[editedMeshPathId]);
        AssertTriangleMeshApplied(editedMesh, expectedChannels);

        var origHashes = CaptureObjectSha256Map(origSf);
        var editHashes = CaptureObjectSha256Map(editSf);

        foreach (AssetStudio.Object origObj in origSf.Objects)
        {
            if (origObj.m_PathID == editedMeshPathId)
            {
                continue;
            }

            AssetStudio.Object otherObj = editSf.ObjectsDic[origObj.m_PathID];
            Assert.Equal(origObj.type, otherObj.type);

            if (origObj is Texture2D origTex && origTex.m_StreamData is { size: > 0 })
            {
                Assert.Equal(origTex.image_data.GetData(), Assert.IsType<Texture2D>(otherObj).image_data.GetData());
                continue;
            }

            if (origObj is Mesh origSiblingMesh && origSiblingMesh.m_StreamData is { size: > 0 })
            {
                var otherSiblingMesh = Assert.IsType<Mesh>(otherObj);
                origSiblingMesh.EnsureProcessed();
                otherSiblingMesh.EnsureProcessed();
                Assert.Equal(origSiblingMesh.m_VertexCount, otherSiblingMesh.m_VertexCount);
                Assert.Equal(origSiblingMesh.m_Vertices, otherSiblingMesh.m_Vertices);
                Assert.Equal(origSiblingMesh.m_Indices, otherSiblingMesh.m_Indices);
                continue;
            }

            Assert.Equal(origHashes[origObj.m_PathID], editHashes[origObj.m_PathID]);
        }
    }

    private static byte[] ExtractTextAssetTrailingBytes(SerializedFile sf, ObjectInfo info)
    {
        using var ms = new MemoryStream(checked((int)info.byteSize));
        sf.WriteRawObject(info, ms);
        byte[] raw = ms.ToArray();
        bool bigEndian = sf.header.m_Endianess != 0;
        int pos = 0;

        int nameLen = ReadInt32(raw.AsSpan(pos, 4), bigEndian);
        pos += 4 + nameLen;
        if (nameLen > 0)
        {
            pos = (pos + 3) & ~3;
        }

        int scriptLen = ReadInt32(raw.AsSpan(pos, 4), bigEndian);
        pos += 4 + scriptLen;
        pos = (pos + 3) & ~3;

        return pos < raw.Length ? raw[pos..] : Array.Empty<byte>();
    }

    private static int ReadInt32(ReadOnlySpan<byte> bytes, bool bigEndian) =>
        bigEndian ? BinaryPrimitives.ReadInt32BigEndian(bytes) : BinaryPrimitives.ReadInt32LittleEndian(bytes);

    private static MonoBehaviour FindRichMonoBehaviour(SerializedFile sf)
    {
        foreach (var mb in sf.Objects.OfType<MonoBehaviour>())
        {
            var tree = mb.ToType();
            if (tree != null && tree.Contains("intValue") && tree.Contains("nested") && tree.Contains("names"))
            {
                return mb;
            }
        }
        throw new InvalidDataException($"Could not locate rich TypeTree MonoBehaviour in '{sf.fileName}'.");
    }

    private static MaterialEditSpec CreateLegacyMaterialSpec() => new()
    {
        Floats = new Dictionary<string, float>
        {
            ["_Metallic"] = 0.725f,
            ["_Glossiness"] = 0.425f
        },
        Colors = new Dictionary<string, Color>
        {
            ["_Color"] = new Color(0.15f, 0.45f, 0.85f, 1.0f)
        },
        CustomRenderQueue = 2475
    };

    private static void AssertLegacyMaterialApplied(Material mat)
    {
        Assert.Equal(2475, mat.m_CustomRenderQueue);
        Assert.Equal(0.725f, mat.m_SavedProperties.m_Floats.Single(static kv => kv.Key == "_Metallic").Value, precision: 5);
        Assert.Equal(0.425f, mat.m_SavedProperties.m_Floats.Single(static kv => kv.Key == "_Glossiness").Value, precision: 5);
        var color = mat.m_SavedProperties.m_Colors.Single(static kv => kv.Key == "_Color").Value;
        Assert.Equal(0.15f, color.R, precision: 5);
        Assert.Equal(0.45f, color.G, precision: 5);
        Assert.Equal(0.85f, color.B, precision: 5);
        Assert.Equal(1.0f, color.A, precision: 5);
    }

    private static AnimationClipReplacementSpec CreateLegacyAnimationSpec(string clipName) => new(
        clipName: clipName,
        sampleRate: 30f,
        positionCurves: new[]
        {
            new AnimationVector3Curve(
                "child",
                new[]
                {
                    new AnimationKeyframe<Vector3>(0f, new Vector3(0f, 0f, 0f)),
                    new AnimationKeyframe<Vector3>(1f, new Vector3(3f, 5f, 7f))
                })
        });

    private static MeshReplacementSpec BuildTriangleMeshSpec(bool writeToStreamedResS) => new()
    {
        Name = "legacy_triangle",
        VertexCount = 3,
        Positions = [0f, 0f, 0f, 2f, 0f, 0f, 0f, 2f, 0f],
        Normals = [0f, 0f, -1f, 0f, 0f, -1f, 0f, 0f, -1f],
        UV0 = [0f, 0f, 1f, 0f, 0f, 1f],
        Indices = [0u, 1u, 2u],
        SubMeshes = [new SubMeshReplacementSpec(0u, 3u, 0u, 3u, new Vector3(1f, 1f, 0f), new Vector3(1f, 1f, 0f))],
        LocalAabbCenter = new Vector3(1f, 1f, 0f),
        LocalAabbExtent = new Vector3(1f, 1f, 0f),
        WriteToStreamedResS = writeToStreamedResS
    };

    private static void AssertTriangleMeshApplied(Mesh mesh, int expectedChannelCount)
    {
        mesh.EnsureProcessed();
        Assert.NotNull(mesh.m_VertexData);
        Assert.Equal(expectedChannelCount, mesh.m_VertexData!.m_Channels.Length);
        Assert.Equal(3, mesh.m_VertexCount);
        Assert.Equal(3, mesh.m_Indices.Count);
        Assert.Single(mesh.m_SubMeshes);
        Assert.NotNull(mesh.m_Vertices);
        Assert.Equal(9, mesh.m_Vertices!.Length);
        Assert.Equal(2f, mesh.m_Vertices[3], precision: 4);
        Assert.Equal(2f, mesh.m_Vertices[7], precision: 4);
        Assert.NotNull(mesh.m_Normals);
        Assert.Equal(-1f, mesh.m_Normals![2], precision: 4);
    }

    private static byte[] CreateSolidRgba(int width, int height, byte r, byte g, byte b, byte a)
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

    private static byte[] BuildSinePcm16Wav(int sampleRate, int channels, int frameCount, double freqHz)
    {
        int dataBytes = frameCount * channels * 2;
        using var ms = new MemoryStream(44 + dataBytes);
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write("RIFF"u8);
        bw.Write(36 + dataBytes);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((short)1);
        bw.Write((short)channels);
        bw.Write(sampleRate);
        bw.Write(sampleRate * channels * 2);
        bw.Write((short)(channels * 2));
        bw.Write((short)16);
        bw.Write("data"u8);
        bw.Write(dataBytes);

        for (int i = 0; i < frameCount; i++)
        {
            short sample = (short)Math.Round(Math.Sin(2.0 * Math.PI * freqHz * i / sampleRate) * 14000.0);
            for (int c = 0; c < channels; c++)
            {
                bw.Write(sample);
            }
        }

        bw.Flush();
        return ms.ToArray();
    }

    private static string SanitizeToken(string value) =>
        value.Replace('.', '_').Replace('/', '_');

    private sealed class CancelMidReadStream(byte[] payload, CancellationTokenSource cancellationSource)
        : MemoryStream(payload, writable: false)
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (Position > 0)
            {
                cancellationSource.Cancel();
            }

            int maxChunk = Math.Max(1, Math.Min(16 * 1024, (int)(Length / 4)));
            return base.Read(buffer, offset, Math.Min(count, maxChunk));
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position > 0)
            {
                cancellationSource.Cancel();
            }

            int maxChunk = Math.Max(1, Math.Min(16 * 1024, (int)(Length / 4)));
            return base.ReadAsync(buffer[..Math.Min(buffer.Length, maxChunk)], cancellationToken);
        }
    }
}
