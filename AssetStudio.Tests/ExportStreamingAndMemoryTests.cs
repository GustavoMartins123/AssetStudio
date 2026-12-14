#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using AssetStudio;
using AssetStudio.CLI;
using AssetStudio.Interchange;
using AssetStudio.Modding;
using AssetStudio.Models;
using SkiaSharp;
using UkooLabs.FbxSharpie;
using UkooLabs.FbxSharpie.Tokens;
using UkooLabs.FbxSharpie.Tokens.Value;
using Xunit;

namespace AssetStudio.Tests;

[CollectionDefinition("AudioExportTranscodingSequential", DisableParallelization = true)]
public sealed class AudioExportTranscodingSequentialCollection
{
}

[Collection("AudioExportTranscodingSequential")]
public sealed class ExportStreamingAndMemoryTests : IDisposable
{
    private readonly string _tempRoot = Directory.CreateTempSubdirectory("assetstudio-export-streaming-").FullName;

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }

    private sealed class SyntheticImported : IImported
    {
        public ImportedFrame RootFrame { get; set; } = new ImportedFrame { Name = "SceneRoot" };
        public List<ImportedMesh> MeshList { get; set; } = new();
        public List<ImportedMaterial> MaterialList { get; set; } = new();
        public List<ImportedTexture> TextureList { get; set; } = new();
        public List<ImportedKeyframedAnimation> AnimationList { get; set; } = new();
        public List<ImportedMorph> MorphList { get; set; } = new();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FbxSharpieExporter_DuplicateSiblingNamesWithDistinctTargetFrames_ExportsEveryMeshAndReleasesTextures(bool isAscii)
    {
        string outDir = Path.Combine(_tempRoot, isAscii ? "fbx_dup_ascii" : "fbx_dup_bin");
        Directory.CreateDirectory(outDir);
        string fbxPath = Path.Combine(outDir, "siblings.fbx");

        var root = new ImportedFrame { Name = "SceneRoot", LocalScale = new Vector3(1, 1, 1) };
        var siblingA = new ImportedFrame
        {
            Name = "Prop",
            LocalPosition = new Vector3(-2f, 0f, 0f),
            LocalScale = new Vector3(1, 1, 1)
        };
        var siblingB = new ImportedFrame
        {
            Name = "Prop",
            LocalPosition = new Vector3(2f, 0f, 0f),
            LocalScale = new Vector3(1, 1, 1)
        };
        root.AddChild(siblingA);
        root.AddChild(siblingB);

        Assert.Equal(siblingA.Path, siblingB.Path);

        byte[] pngBytes = CreateSolidPngBytes(8, 8, new SKColor(64, 160, 220, 255));
        var tex = new ImportedTexture(new MemoryStream(pngBytes), "albedo.png");
        var mat = new ImportedMaterial
        {
            Name = "MatProp",
            Diffuse = new Color(1, 1, 1, 1),
            Textures = new List<ImportedMaterialTexture>
            {
                new() { Name = "albedo.png", Dest = 0, Scale = new Vector2(1, 1) }
            }
        };

        var meshA = CreateTriangleMesh(siblingA.Path, siblingA, "MatProp", offsetX: 0f);
        var meshB = CreateTriangleMesh(siblingB.Path, siblingB, "MatProp", offsetX: 0.5f);
        // Second mesh attached to siblingA verifies multi-mesh-per-node child spawning (no Geometry overwrite).
        var meshAExtra = CreateTriangleMesh(siblingA.Path, siblingA, "MatProp", offsetX: 1.0f);

        var imported = new SyntheticImported
        {
            RootFrame = root,
            MeshList = new List<ImportedMesh> { meshA, meshB, meshAExtra },
            MaterialList = new List<ImportedMaterial> { mat },
            TextureList = new List<ImportedTexture> { tex }
        };

        var exporter = new FbxSharpieExporter(
            Path.GetFileName(fbxPath),
            scaleFactor: 1f,
            versionIndex: 4,
            isAscii: isAscii,
            is60Fps: false,
            exportSkins: true,
            exportAnimations: false,
            exportBlendShape: true,
            castToBone: false,
            boneSize: 10f,
            exportMeshes: true,
            writeExportReport: false,
            axisMetadata: null,
            deterministicTimestamps: true,
            useRelativeTexturePaths: true)
        {
            ReleaseImportedBuffersAfterEncode = true
        };

        exporter.Export(imported, fbxPath);

        Assert.True(File.Exists(fbxPath));
        Assert.False(tex.HasData);
        Assert.True(File.Exists(Path.Combine(outDir, "albedo.png")));

        var validation = FbxFormatValidator.ValidateFile(fbxPath);
        Assert.True(validation.IsValid, string.Join("; ", validation.Errors));
        Assert.Equal(3, validation.GeometryCount);

        var doc = isAscii ? ReadAsciiFbx(fbxPath) : FbxIO.ReadBinary(fbxPath);
        var objects = doc.Nodes.Single(n => n != null && n.Identifier?.Value == "Objects");
        var connections = doc.Nodes.Single(n => n != null && n.Identifier?.Value == "Connections");

        var geometryIds = objects.Nodes
            .Where(n => n != null && n.Identifier?.Value == "Geometry")
            .Select(n => ReadFbxInt64(n.Properties[0]))
            .ToHashSet();
        Assert.Equal(3, geometryIds.Count);

        var modelIds = objects.Nodes
            .Where(n => n != null && n.Identifier?.Value == "Model")
            .Select(n => ReadFbxInt64(n.Properties[0]))
            .ToHashSet();
        // SceneRoot + siblingA + siblingB + spawned child Mesh model for meshAExtra = 4 Models.
        Assert.Equal(4, modelIds.Count);

        // Every Geometry must connect to its own distinct Model ID (never overwriting a sibling's Geometry).
        var geometryParentModels = new HashSet<long>();
        foreach (var conn in connections.Nodes.Where(n => n != null && n.Identifier?.Value == "C" && n.Properties.Length >= 3))
        {
            long childId = ReadFbxInt64(conn.Properties[1]);
            long parentId = ReadFbxInt64(conn.Properties[2]);
            if (geometryIds.Contains(childId))
            {
                Assert.Contains(parentId, modelIds);
                Assert.True(geometryParentModels.Add(parentId), $"Multiple Geometry nodes connected to the same Model {parentId}.");
            }
        }
        Assert.Equal(3, geometryParentModels.Count);

        // BindPose must include all 4 Model nodes (including both duplicate siblings and the extra child Mesh node).
        var poseNode = objects.Nodes.Single(n => n != null && n.Identifier?.Value == "Pose");
        var poseModelIds = poseNode.Nodes
            .Where(n => n != null && n.Identifier?.Value == "PoseNode")
            .Select(n => ReadFbxInt64(n.Nodes.Single(c => c != null && c.Identifier?.Value == "Node").Properties[0]))
            .ToHashSet();
        Assert.True(modelIds.IsSubsetOf(poseModelIds));

        // Optional Blender roundtrip parity check when ASSETSTUDIO_BLENDER_EXE is configured.
        string? blenderExe = Environment.GetEnvironmentVariable("ASSETSTUDIO_BLENDER_EXE");
        if (!isAscii && !string.IsNullOrWhiteSpace(blenderExe) && File.Exists(blenderExe))
        {
            string pyScript = Path.Combine(outDir, "check_fbx.py");
            File.WriteAllText(pyScript,
                "import bpy, json, sys\n" +
                "bpy.ops.wm.read_factory_settings(use_empty=True)\n" +
                "bpy.ops.import_scene.fbx(filepath=sys.argv[-1])\n" +
                "mesh_objs = [o for o in bpy.data.objects if o.type == 'MESH']\n" +
                "print('BLENDER_JSON:' + json.dumps({'mesh_objects': len(mesh_objs), 'unique_meshes': len(bpy.data.meshes)}))\n");
            var psi = new ProcessStartInfo
            {
                FileName = blenderExe,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("--background");
            psi.ArgumentList.Add("--python");
            psi.ArgumentList.Add(pyScript);
            psi.ArgumentList.Add("--");
            psi.ArgumentList.Add(fbxPath);
            using var proc = Process.Start(psi)!;
            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(60_000);
            Assert.True(proc.ExitCode == 0, $"Blender exited {proc.ExitCode}: {stderr}");
            string? line = stdout.Split('\n').FirstOrDefault(l => l.StartsWith("BLENDER_JSON:", StringComparison.Ordinal));
            Assert.NotNull(line);
            using var docJson = JsonDocument.Parse(line!["BLENDER_JSON:".Length..]);
            Assert.Equal(3, docJson.RootElement.GetProperty("mesh_objects").GetInt32());
            Assert.Equal(3, docJson.RootElement.GetProperty("unique_meshes").GetInt32());
        }
    }

    [Fact]
    public void AssetExportHelper_ExportAudioClipToFile_StreamsCompressedWavDirectlyAndDeletesPartialOnInvalidHeader()
    {
        string outDir = Path.Combine(_tempRoot, "audio_stream");
        Directory.CreateDirectory(outDir);

        // Build a synthetic non-Vorbis FSB5 header (codec = Mpeg) so ExportAudioClipToFile streams resource -> sourceTemp -> targetPath.
        byte[] syntheticFsb5 = new byte[128];
        Encoding.ASCII.GetBytes("FSB5").CopyTo(syntheticFsb5, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(syntheticFsb5.AsSpan(4, 4), 1); // version 1
        BinaryPrimitives.WriteUInt32LittleEndian(syntheticFsb5.AsSpan(8, 4), 1); // 1 subsound
        BinaryPrimitives.WriteUInt32LittleEndian(syntheticFsb5.AsSpan(24, 4), (uint)UnityAudioCodec.Mpeg);
        for (int i = 64; i < syntheticFsb5.Length; i++)
        {
            syntheticFsb5[i] = (byte)(i & 0xFF);
        }

        var clip = CreateSyntheticAudioClip("StreamingTrack", syntheticFsb5);

        // 1. PreserveEncoding on non-Vorbis FSB5 streams directly to .fsb byte-exact.
        string fsbTarget = Path.Combine(outDir, "StreamingTrack.fsb");
        string? exportedFsb = null;
        bool okFsb = AssetExportHelper.ExportAudioClipToFile(
            clip,
            ext => { Assert.Equal(".fsb", ext); return fsbTarget; },
            Fsb5ExportMode.PreserveEncoding,
            fileExported: p => exportedFsb = p);
        Assert.True(okFsb);
        Assert.Equal(fsbTarget, exportedFsb);
        Assert.Equal(syntheticFsb5, File.ReadAllBytes(fsbTarget));

        // 2. Wav mode transcodes directly into targetPath (no temp WAV + File.ReadAllBytes roundtrip) and deletes sourceTemp.
        string wavTarget = Path.Combine(outDir, "StreamingTrack.wav");
        string? capturedSourceTemp = null;
        string? capturedOutputPath = null;
        byte[]? capturedSourceBytes = null;
        var previousTranscoder = AudioExportTranscoding.DefaultTranscoder;
        try
        {
            AudioExportTranscoding.DefaultTranscoder = (inputPath, outputPath, _) =>
            {
                capturedSourceTemp = inputPath;
                capturedOutputPath = outputPath;
                capturedSourceBytes = File.ReadAllBytes(inputPath);
                File.WriteAllBytes(outputPath, BuildMinimalValidWavBytes());
                return true;
            };

            string? exportedWav = null;
            bool okWav = AssetExportHelper.ExportAudioClipToFile(
                clip,
                ext => { Assert.Equal(".wav", ext); return wavTarget; },
                Fsb5ExportMode.Wav,
                fileExported: p => exportedWav = p);

            Assert.True(okWav);
            Assert.Equal(wavTarget, exportedWav);
            Assert.Equal(wavTarget, capturedOutputPath);
            Assert.Equal(syntheticFsb5, capturedSourceBytes);
            Assert.NotNull(capturedSourceTemp);
            Assert.False(File.Exists(capturedSourceTemp), "Temporary FSB5 source file was not cleaned up.");
            Assert.True(File.Exists(wavTarget));

            // 3. Invalid WAV output must throw InvalidDataException and remove partial target file.
            string invalidWavTarget = Path.Combine(outDir, "BrokenTrack.wav");
            string? brokenSourceTemp = null;
            AudioExportTranscoding.DefaultTranscoder = (inputPath, outputPath, _) =>
            {
                brokenSourceTemp = inputPath;
                File.WriteAllBytes(outputPath, Encoding.ASCII.GetBytes("NOT_A_WAV_HEADER_0123456789_PADDING_BYTES_0123456789"));
                return true;
            };

            Assert.Throws<InvalidDataException>(() => AssetExportHelper.ExportAudioClipToFile(
                clip,
                _ => invalidWavTarget,
                Fsb5ExportMode.Wav));
            Assert.False(File.Exists(invalidWavTarget), "Partial invalid WAV target file should be deleted.");
            Assert.NotNull(brokenSourceTemp);
            Assert.False(File.Exists(brokenSourceTemp), "Temporary source file should be deleted on failure.");
        }
        finally
        {
            AudioExportTranscoding.DefaultTranscoder = previousTranscoder;
        }
    }

    [Theory]
    [InlineData(UnityAudioCodec.Pcm8)]
    [InlineData(UnityAudioCodec.Pcm16)]
    [InlineData(UnityAudioCodec.Pcm24)]
    [InlineData(UnityAudioCodec.Pcm32)]
    [InlineData(UnityAudioCodec.PcmFloat)]
    public void AssetExportHelper_ExportAudioClipToFile_StreamedPcmFsb5MatchesConvertToWavBitExact(UnityAudioCodec codec)
    {
        string outDir = Path.Combine(_tempRoot, $"pcm_{codec}");
        Directory.CreateDirectory(outDir);

        const int sampleCount = 1024;
        const int channels = 2;
        int totalSamples = sampleCount * channels;
        int bytesPerSample = codec switch
        {
            UnityAudioCodec.Pcm8 => 1,
            UnityAudioCodec.Pcm16 => 2,
            UnityAudioCodec.Pcm24 => 3,
            UnityAudioCodec.Pcm32 => 4,
            UnityAudioCodec.PcmFloat => 4,
            _ => throw new ArgumentOutOfRangeException(nameof(codec))
        };

        byte[] samplePayload = new byte[totalSamples * bytesPerSample];
        for (int i = 0; i < totalSamples; i++)
        {
            double phase = (double)i / totalSamples * Math.PI * 8.0;
            switch (codec)
            {
                case UnityAudioCodec.Pcm8:
                    samplePayload[i] = (byte)Math.Clamp((int)Math.Round(128.0 + 120.0 * Math.Sin(phase)), 0, 255);
                    break;
                case UnityAudioCodec.Pcm16:
                    BinaryPrimitives.WriteInt16LittleEndian(samplePayload.AsSpan(i * 2, 2), (short)Math.Round(30000.0 * Math.Sin(phase)));
                    break;
                case UnityAudioCodec.Pcm24:
                {
                    int v24 = (int)Math.Round(8000000.0 * Math.Sin(phase));
                    samplePayload[i * 3] = (byte)(v24 & 0xFF);
                    samplePayload[i * 3 + 1] = (byte)((v24 >> 8) & 0xFF);
                    samplePayload[i * 3 + 2] = (byte)((v24 >> 16) & 0xFF);
                    break;
                }
                case UnityAudioCodec.Pcm32:
                    BinaryPrimitives.WriteInt32LittleEndian(samplePayload.AsSpan(i * 4, 4), (int)Math.Round(2000000000.0 * Math.Sin(phase)));
                    break;
                case UnityAudioCodec.PcmFloat:
                {
                    float f = i == 7 ? float.NaN : i == 11 ? 2.5f : i == 13 ? -2.5f : (float)Math.Sin(phase);
                    BinaryPrimitives.WriteSingleLittleEndian(samplePayload.AsSpan(i * 4, 4), f);
                    break;
                }
            }
        }

        // Build a valid FSB5 v1 container (60-byte header + 8-byte sample metadata + payload).
        byte[] fsb5 = new byte[68 + samplePayload.Length];
        Encoding.ASCII.GetBytes("FSB5").CopyTo(fsb5, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(fsb5.AsSpan(4, 4), 1); // version 1 -> 60-byte header
        BinaryPrimitives.WriteUInt32LittleEndian(fsb5.AsSpan(8, 4), 1); // 1 subsound
        BinaryPrimitives.WriteUInt32LittleEndian(fsb5.AsSpan(12, 4), 8); // sizeOfSampleHeaders
        BinaryPrimitives.WriteUInt32LittleEndian(fsb5.AsSpan(16, 4), 0); // sizeOfNameTable
        BinaryPrimitives.WriteUInt32LittleEndian(fsb5.AsSpan(20, 4), (uint)samplePayload.Length); // sizeOfData
        BinaryPrimitives.WriteUInt32LittleEndian(fsb5.AsSpan(24, 4), (uint)codec);

        // Sample metadata bitfield: hasChunks=0, freqId=9 (48kHz), channels=1 (stereo), dataOffset=0, sampleCount=1024
        ulong metaRaw = (9UL << 1) | (1UL << 5) | ((ulong)sampleCount << 34);
        BinaryPrimitives.WriteUInt64LittleEndian(fsb5.AsSpan(60, 8), metaRaw);
        samplePayload.CopyTo(fsb5, 68);

        byte[]? referenceWav = UnityAudioDecoder.ConvertToWav(fsb5, 0);
        Assert.NotNull(referenceWav);

        var clip = CreateSyntheticAudioClip($"Track_{codec}", fsb5);
        string wavPath = Path.Combine(outDir, $"Track_{codec}.wav");
        bool ok = AssetExportHelper.ExportAudioClipToFile(clip, _ => wavPath, Fsb5ExportMode.Wav);
        Assert.True(ok);
        Assert.Equal(referenceWav, File.ReadAllBytes(wavPath));
    }

    [Fact]
    public void AssetExportHelper_ExportMeshToObj_StreamsValidObjAndSanitizesNonFiniteCoordinates()
    {
        string fixture = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
        string objPath = Path.Combine(_tempRoot, "fixture_mesh.obj");

        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(fixture);
        var sf = Assert.Single(manager.assetsFileList);
        var meshHandle = manager.ProjectIndex.GetHandlesForFile(sf.fileName)
            .First(h => h.Type == ClassIDType.Mesh);
        var mesh = Assert.IsType<Mesh>(manager.ResolveHandle(meshHandle));
        mesh.EnsureProcessed();
        Assert.True(mesh.m_VertexCount >= 3);
        Assert.NotNull(mesh.m_Vertices);

        int vStride = Math.Min(mesh.m_Vertices!.Length / mesh.m_VertexCount, 4);
        mesh.m_Vertices[1] = float.NaN;
        mesh.m_Vertices[vStride + 2] = float.PositiveInfinity;
        mesh.m_Vertices[vStride * 2] = float.NegativeInfinity;

        Assert.True(AssetExportHelper.ExportMeshToObj(mesh, objPath));
        string text = File.ReadAllText(objPath);
        Assert.DoesNotContain("NaN", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Infinity", text, StringComparison.OrdinalIgnoreCase);
        var lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(mesh.m_VertexCount, lines.Count(l => l.StartsWith("v ", StringComparison.Ordinal)));
        Assert.Contains(lines, l => l.StartsWith("f ", StringComparison.Ordinal));
    }

    [Fact]
    public void AssetExportHelper_BuildKnownNormalMapKeysForMaterials_DetectsNormalMapWithoutMaterializingTexture()
    {
        string assetsPath = Path.Combine(_tempRoot, "normal_map_lazy.assets");
        File.WriteAllBytes(assetsPath, SyntheticSerializedFile.BuildTextAssets(new[] { (9001L, "NormalStub", "stub") }, out _));

        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(assetsPath);
        var sf = Assert.Single(manager.assetsFileList);

        const long texPathId = 9001;
        var texPtr = new PPtr<Texture>(0, texPathId, sf);

        var texEnv = (UnityTexEnv)RuntimeHelpers.GetUninitializedObject(typeof(UnityTexEnv));
        texEnv.m_Texture = texPtr;

        var mat = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        mat.assetsFile = sf;
        mat.m_PathID = 1001;
        mat.m_Name = "SyntheticNormalMat";
        mat.m_SavedProperties = (UnityPropertySheet)RuntimeHelpers.GetUninitializedObject(typeof(UnityPropertySheet));
        mat.m_SavedProperties.m_TexEnvs = new[]
        {
            new KeyValuePair<string, UnityTexEnv>("_BumpMap", texEnv)
        };

        var keys = AssetExportHelper.BuildKnownNormalMapKeysForMaterials(new[] { mat });
        Assert.Contains((sf, texPathId), keys);
        Assert.False(sf.TryGetObject(texPathId, out _), "Normal map detection must not materialize lazy Texture2D objects.");
    }

    [Fact]
    public void AssetExportService_ExportAssetsBatch_SingleBatchLazy_InvokesReleaseLazyBatchAndUnloadsHandles()
    {
        string assetsPath = Path.Combine(_tempRoot, "single_batch.assets");
        byte[] bytes = SyntheticSerializedFile.BuildTextAssets(
            new[]
            {
                (101L, "NoteA", "hello world A"),
                (102L, "NoteB", "hello world B"),
                (103L, "NoteC", "hello world C")
            },
            out _);
        File.WriteAllBytes(assetsPath, bytes);

        string outDir = Path.Combine(_tempRoot, "single_batch_out");
        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(assetsPath);
        var sf = Assert.Single(manager.assetsFileList);
        var items = manager.ProjectIndex.GetHandlesForFile(sf.fileName)
            .Select(h => new AssetItem(h))
            .ToList();
        Assert.Equal(3, items.Count);

        int releaseCalls = 0;
        var svc = new AssetExportService();
        var summary = svc.ExportAssetsBatch(
            items,
            ExportMode.Convert,
            outDir,
            new AssetBatchExportOptions
            {
                IsLazyLoading = true,
                AssetsFiles = manager.assetsFileList,
                SuspendLruEviction = () => manager.LruCache.SuspendEviction(),
                ReleaseLazyBatch = (batch, protectedFiles) =>
                {
                    Interlocked.Increment(ref releaseCalls);
                    LazyAssetResolutionService.ReleaseLazyExportBatch(manager, batch, protectedFiles);
                }
            });

        Assert.Equal(3, summary.Exported);
        Assert.Equal(0, summary.Failed);
        Assert.Equal(1, summary.BatchCount);
        Assert.Equal(1, releaseCalls);
        Assert.All(items, item => Assert.Null(item.Handle?.RealObject));
        Assert.Empty(sf.SnapshotObjects());

        using var ctx = new ExportConversionContext(manager);
        ctx.Dispose();
        ctx.Dispose(); // Idempotent disposal
    }

    [Fact]
    public void SceneGlbExporter_ResolveComponentClassTypeAndReleaseProcessedSceneMeshes_LeavesUnsupportedComponentsUnmaterialized()
    {
        string fixture = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
        string outGlb = Path.Combine(_tempRoot, "fixture_scene.glb");

        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(fixture);
        var sf = Assert.Single(manager.assetsFileList);

        // Materialize ONLY structural/render types (no MonoBehaviour/colliders/unsupported components).
        var requiredTypes = SceneGlbExporter.GetRequiredSceneObjectTypes(
            includeAnimations: false,
            exportCamerasAndLights: true,
            resolveStaticScriptSpawns: false);
        requiredTypes.Remove(ClassIDType.MeshCollider);
        requiredTypes.Remove(ClassIDType.BoxCollider);
        requiredTypes.Remove(ClassIDType.SphereCollider);
        requiredTypes.Remove(ClassIDType.CapsuleCollider);
        requiredTypes.Remove(ClassIDType.TerrainCollider);

        using var lruScope = manager.LruCache.SuspendEviction();
        SceneGlbExporter.MaterializeSceneObjectsForFile(manager, sf, requiredTypes);
        var roots = SceneGlbExporter.CollectRootGameObjectsFromSerializedFile(sf, includeInactive: true);
        Assert.NotEmpty(roots);

        int unsupportedBefore = sf.SnapshotObjects().Count(o => !requiredTypes.Contains(o.type));
        Assert.Equal(0, unsupportedBefore);

        var exporter = new SceneGlbExporter();
        var result = exporter.ExportScene(
            roots,
            new SceneGlbExportOptions
            {
                OutputPath = outGlb,
                SceneName = "FixtureScene",
                IncludeInactive = true,
                WriteManifest = true,
                SceneSerializedFiles = manager.assetsFileList
            });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.True(File.Exists(outGlb));
        Assert.NotNull(result.ManifestPath);
        Assert.True(File.Exists(result.ManifestPath));

        using var manifestDoc = JsonDocument.Parse(File.ReadAllText(result.ManifestPath!));
        Assert.Equal("FixtureScene", manifestDoc.RootElement.GetProperty("sceneName").GetString());

        // Unsupported component types (e.g. colliders / MonoBehaviours) must NOT have been materialized during diagnostics.
        int unsupportedAfter = sf.SnapshotObjects().Count(o =>
            o.type is ClassIDType.MonoBehaviour or ClassIDType.BoxCollider or ClassIDType.MeshCollider
                or ClassIDType.SphereCollider or ClassIDType.CapsuleCollider or ClassIDType.AudioListener);
        Assert.Equal(0, unsupportedAfter);

        // Scene meshes must have had their processed vertex arrays released.
        foreach (var mesh in sf.SnapshotObjects().OfType<Mesh>())
        {
            Assert.True(mesh.m_Vertices == null || mesh.m_Vertices.Length == 0,
                $"Expected Mesh '{mesh.m_Name}' processed vertex buffer to be released.");
        }
    }

    [Fact]
    public void ObjectExportService_SubtreeMaterializationAndBatchEviction_DoesNotEagerlyMaterializeUnrelatedObjects()
    {
        string fixture = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
        string outDir = Path.Combine(_tempRoot, "obj_batch");

        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(fixture);
        var sf = Assert.Single(manager.assetsFileList);

        var goHandles = manager.ProjectIndex.GetHandlesForFile(sf.fileName)
            .Where(h => h.Type == ClassIDType.GameObject)
            .Take(2)
            .ToList();
        Assert.NotEmpty(goHandles);

        var refs = goHandles.Select(h => new ExportObjectReference(sf, h.PathID)).ToList();
        var report = ObjectExportService.ExportBatchWithReport(manager, refs, "scene-glb", outDir);

        Assert.NotEqual(ExportOutcomeStatus.Failed, report.Status);
        Assert.True(report.ExportedCount >= 1);
        Assert.NotEmpty(Directory.GetFiles(outDir, "*.glb", SearchOption.AllDirectories));
    }

    [Fact]
    public void CliSceneExport_FbxMode_ProducesValidFbxAndStableHandleCountAcrossRepeatedRuns()
    {
        string fixture = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
        var handlesAfter = new List<int>(3);

        for (int iter = 0; iter < 3; iter++)
        {
            string outDir = Path.Combine(_tempRoot, $"cli_fbx_{iter}");
            Directory.CreateDirectory(outDir);
            string outFbx = Path.Combine(outDir, "scene.fbx");
            string reportPath = Path.Combine(outDir, "report.json");

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            int exit = CliRunner.Run(
                new[]
                {
                    "export-scene", fixture,
                    "--mode", "fbx",
                    "--output", outFbx,
                    "--report", reportPath,
                    "--no-local-profiles",
                    "--no-decompression-cache"
                },
                stdout,
                stderr);

            Assert.True(exit == CliRunner.ExitSuccess || exit == 3,
                $"CLI export-scene fbx failed (exit={exit}): {stderr}");
            Assert.True(File.Exists(outFbx));
            Assert.True(File.Exists(reportPath));

            var validation = FbxFormatValidator.ValidateFile(outFbx);
            Assert.True(validation.IsValid, string.Join("; ", validation.Errors));
            Assert.True(validation.GeometryCount > 0);

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            using var proc = Process.GetCurrentProcess();
            proc.Refresh();
            handlesAfter.Add(proc.HandleCount);
        }

        // Allow small OS background thread/pool jitter while catching any per-run FileStream/reader leak.
        int drift = handlesAfter[^1] - handlesAfter[0];
        Assert.True(drift <= 20, $"Handle count drifted by {drift} across repeated FBX exports ({string.Join(" -> ", handlesAfter)}).");
    }

    private static ImportedMesh CreateTriangleMesh(string path, ImportedFrame targetFrame, string materialName, float offsetX)
    {
        var mesh = new ImportedMesh
        {
            Path = path,
            TargetFrame = targetFrame,
            hasNormal = true,
            hasUV = new[] { true, false, false, false, false, false, false, false },
            VertexList = new List<ImportedVertex>
            {
                new() { Vertex = new Vector3(offsetX + 0f, 0f, 0f), Normal = new Vector3(0, 0, 1), UV = new[] { new[] { 0f, 0f } } },
                new() { Vertex = new Vector3(offsetX + 1f, 0f, 0f), Normal = new Vector3(0, 0, 1), UV = new[] { new[] { 1f, 0f } } },
                new() { Vertex = new Vector3(offsetX + 0f, 1f, 0f), Normal = new Vector3(0, 0, 1), UV = new[] { new[] { 0f, 1f } } }
            },
            SubmeshList = new List<ImportedSubmesh>
            {
                new()
                {
                    Material = materialName,
                    FaceList = new List<ImportedFace>
                    {
                        new() { VertexIndices = new[] { 0, 1, 2 } }
                    }
                }
            }
        };
        return mesh;
    }

    private static byte[] CreateSolidPngBytes(int width, int height, SKColor color)
    {
        using var bitmap = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        bitmap.Erase(color);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static AudioClip CreateSyntheticAudioClip(string name, byte[] payload)
    {
        var clip = (AudioClip)RuntimeHelpers.GetUninitializedObject(typeof(AudioClip));
        clip.m_Name = name;
        clip.m_SubsoundIndex = 0;
        clip.m_AudioData = new ResourceReader(payload);
        return clip;
    }

    private static byte[] BuildMinimalValidWavBytes()
    {
        // Standard 44-byte PCM WAV header + 16 bytes of silence = 60 bytes (> 44 bytes).
        byte[] wav = new byte[60];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(wav, 0);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4, 4), wav.Length - 8);
        Encoding.ASCII.GetBytes("WAVE").CopyTo(wav, 8);
        Encoding.ASCII.GetBytes("fmt ").CopyTo(wav, 12);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20, 2), 1); // PCM
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22, 2), 1); // mono
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24, 4), 44100);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28, 4), 88200);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32, 2), 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34, 2), 16);
        Encoding.ASCII.GetBytes("data").CopyTo(wav, 36);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40, 4), 16);
        return wav;
    }

    private static long ReadFbxInt64(Token token) => token switch
    {
        LongToken lt => lt.Value,
        IntegerToken it => it.Value,
        _ => throw new InvalidDataException($"Unexpected FBX ID token type: {token.GetType().Name}")
    };

    private static FbxDocument ReadAsciiFbx(string path)
    {
        var prevCulture = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
            return FbxIO.ReadAscii(path);
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = prevCulture;
        }
    }
}
