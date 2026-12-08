using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AssetStudio.Avalonia.Services;
using AssetStudio.BatchExport;
using AssetStudio.Interchange;
using AssetStudio.SpecializedExport;
using SkiaSharp;
using Xunit;
using NumMat4 = System.Numerics.Matrix4x4;
using NumQuat = System.Numerics.Quaternion;
using NumVec3 = System.Numerics.Vector3;

namespace AssetStudio.Tests;

public sealed class ExportFidelityParityTests
{
    private static readonly HashSet<string> UnityBuiltinGuids = new(StringComparer.OrdinalIgnoreCase)
    {
        "0000000000000000e000000000000000",
        "0000000000000000f000000000000000",
        "0000000000000000d000000000000000"
    };

    private static string FixturePath(params string[] relativeSegments)
    {
        var all = new string[relativeSegments.Length + 3];
        all[0] = AppContext.BaseDirectory;
        all[1] = "Fixtures";
        all[2] = "Unity";
        Array.Copy(relativeSegments, 0, all, 3, relativeSegments.Length);
        var path = Path.Combine(all);
        if (File.Exists(path))
        {
            return path;
        }

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidateSegments = new string[relativeSegments.Length + 4];
            candidateSegments[0] = dir.FullName;
            candidateSegments[1] = "AssetStudio.Tests";
            candidateSegments[2] = "Fixtures";
            candidateSegments[3] = "Unity";
            Array.Copy(relativeSegments, 0, candidateSegments, 4, relativeSegments.Length);
            var candidate = Path.Combine(candidateSegments);
            if (File.Exists(candidate))
            {
                return candidate;
            }
            dir = dir.Parent;
        }

        Assert.Fail($"Expected Unity test fixture at '{Path.Combine(relativeSegments)}' from base '{AppContext.BaseDirectory}'.");
        return path;
    }

    private static string CreateTempDirectory(string suffix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"AssetStudio_ExportFidelity_{suffix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public void SingleAsset_MeshAndCharacter_GlbGltfFbxObj_MatchSourceGeometryAndValidators()
    {
        var tempDir = CreateTempDirectory("single_model");
        var am = new AssetsManager();
        try
        {
            am.LoadFiles(FixturePath("2022.3", "fixture", "StandaloneWindows64", "lz4", "fixture"));
            var allObjs = am.assetsFileList.SelectMany(f => f.Objects).ToList();

            var meshes = allObjs.OfType<Mesh>().Where(m => m.m_VertexCount > 0).ToList();
            Assert.NotEmpty(meshes);

            foreach (var mesh in meshes)
            {
                var objPath = Path.Combine(tempDir, $"mesh_{mesh.m_PathID}.obj");
                Assert.True(AssetExportHelper.ExportMeshToObj(mesh, objPath));
                Assert.True(File.Exists(objPath));

                int vCount = 0;
                int vnCount = 0;
                int vtCount = 0;
                int fCount = 0;
                foreach (var line in File.ReadLines(objPath))
                {
                    if (line.StartsWith("v ", StringComparison.Ordinal)) vCount++;
                    else if (line.StartsWith("vn ", StringComparison.Ordinal)) vnCount++;
                    else if (line.StartsWith("vt ", StringComparison.Ordinal)) vtCount++;
                    else if (line.StartsWith("f ", StringComparison.Ordinal)) fCount++;
                }

                int expectedTris = mesh.m_SubMeshes.Sum(sm => (int)(sm.indexCount / 3));
                Assert.Equal(mesh.m_VertexCount, vCount);
                Assert.Equal(expectedTris, fCount);
                if (mesh.m_Normals is { Length: > 0 })
                {
                    Assert.Equal(mesh.m_VertexCount, vnCount);
                }
                if (mesh.m_UV0 is { Length: > 0 })
                {
                    Assert.Equal(mesh.m_VertexCount, vtCount);
                }
            }

            var animator = allObjs.OfType<Animator>().First(a => a.m_GameObject.TryGet(out _));
            Assert.True(animator.m_GameObject.TryGet(out var animGo) && animGo != null);
            var clips = allObjs.OfType<AnimationClip>().ToArray();
            var imported = new ModelConverter(animGo, ImageFormat.Png, clips);
            var srcSummary = ModelInterchangeExporter.Summarize(imported);
            Assert.True(srcSummary.MeshCount > 0);
            Assert.True(srcSummary.TriangleCount > 0);

            var glbPath = Path.Combine(tempDir, "character.glb");
            var glbPath2 = Path.Combine(tempDir, "character_run2.glb");
            var gltfPath = Path.Combine(tempDir, "character.gltf");
            var fbxBinPath = Path.Combine(tempDir, "character_bin.fbx");
            var fbxBinPath2 = Path.Combine(tempDir, "character_bin_run2.fbx");
            var fbxAsciiPath = Path.Combine(tempDir, "character_ascii.fbx");

            var glbReport = ModelInterchangeExporter.Export(imported, glbPath, ModelExportProfile.VisualizationWebGlb);
            var glbReport2 = ModelInterchangeExporter.Export(imported, glbPath2, ModelExportProfile.VisualizationWebGlb);
            var gltfReport = ModelInterchangeExporter.Export(imported, gltfPath, ModelExportProfile.VisualizationWebGltf);

            var fbxBinProfile = new ModelExportProfile { Name = "fbx-bin", Format = ModelExportFormat.Fbx, FbxAscii = false, ValidateOutput = true };
            var fbxAsciiProfile = new ModelExportProfile { Name = "fbx-ascii", Format = ModelExportFormat.Fbx, FbxAscii = true, ValidateOutput = true };
            var fbxBinReport = ModelInterchangeExporter.Export(imported, fbxBinPath, fbxBinProfile);
            var fbxBinReport2 = ModelInterchangeExporter.Export(imported, fbxBinPath2, fbxBinProfile);
            var fbxAsciiReport = ModelInterchangeExporter.Export(imported, fbxAsciiPath, fbxAsciiProfile);

            Assert.True(glbReport.IsValid, string.Join(" | ", glbReport.GltfValidation?.Errors ?? []));
            Assert.True(gltfReport.IsValid, string.Join(" | ", gltfReport.GltfValidation?.Errors ?? []));
            Assert.True(fbxBinReport.IsValid, string.Join(" | ", fbxBinReport.FbxValidation?.Errors ?? []));
            Assert.True(fbxAsciiReport.IsValid, string.Join(" | ", fbxAsciiReport.FbxValidation?.Errors ?? []));

            // Determinism check across repeated exports.
            Assert.Equal(glbReport.Sha256Hex, glbReport2.Sha256Hex);
            Assert.Equal(fbxBinReport.Sha256Hex, fbxBinReport2.Sha256Hex);

            // Binary vs ASCII FBX structural count parity (guards against ASCII validator double-counting Model "Mesh" nodes).
            Assert.NotNull(fbxBinReport.FbxValidation);
            Assert.NotNull(fbxAsciiReport.FbxValidation);
            Assert.Equal(fbxBinReport.FbxValidation!.GeometryCount, fbxAsciiReport.FbxValidation!.GeometryCount);
            Assert.Equal(fbxBinReport.FbxValidation.MaterialCount, fbxAsciiReport.FbxValidation.MaterialCount);
            Assert.Equal(fbxBinReport.FbxValidation.SkinCount, fbxAsciiReport.FbxValidation.SkinCount);
            Assert.Equal(fbxBinReport.FbxValidation.BlendShapeCount, fbxAsciiReport.FbxValidation.BlendShapeCount);
            Assert.Equal(fbxBinReport.FbxValidation.AnimStackCount, fbxAsciiReport.FbxValidation.AnimStackCount);

            // GLB JSON geometry/attribute parity against source summary.
            var glbJson = ExtractGlbJson(glbPath);
            Assert.NotNull(glbJson);
            using var doc = JsonDocument.Parse(glbJson!);
            var root = doc.RootElement;
            var accessors = root.GetProperty("accessors");
            int glbIndices = 0;
            bool hasNormal = false;
            bool hasUv0 = false;
            bool hasSkinAttrs = false;
            int maxMorphTargets = 0;

            foreach (var meshEl in root.GetProperty("meshes").EnumerateArray())
            {
                foreach (var prim in meshEl.GetProperty("primitives").EnumerateArray())
                {
                    if (prim.TryGetProperty("indices", out var idxAcc))
                    {
                        glbIndices += accessors[idxAcc.GetInt32()].GetProperty("count").GetInt32();
                    }
                    var attrs = prim.GetProperty("attributes");
                    if (attrs.TryGetProperty("NORMAL", out _)) hasNormal = true;
                    if (attrs.TryGetProperty("TEXCOORD_0", out _)) hasUv0 = true;
                    if (attrs.TryGetProperty("JOINTS_0", out _) && attrs.TryGetProperty("WEIGHTS_0", out _)) hasSkinAttrs = true;
                    if (prim.TryGetProperty("targets", out var targets))
                    {
                        maxMorphTargets = Math.Max(maxMorphTargets, targets.GetArrayLength());
                    }
                }
            }

            Assert.Equal(srcSummary.TriangleCount, glbIndices / 3);
            Assert.Equal(srcSummary.HasNormals, hasNormal);
            Assert.Equal(srcSummary.MaxUvChannels > 0, hasUv0);
            Assert.Equal(srcSummary.SkinCount > 0, hasSkinAttrs);
            Assert.True(srcSummary.BlendShapeChannelCount == 0 || maxMorphTargets > 0);
        }
        finally
        {
            am.Clear();
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void SingleAsset_Texture2D_SdrHdrRaw_PreservesDimensionsAndHeaders()
    {
        var tempDir = CreateTempDirectory("single_tex");
        var am = new AssetsManager();
        try
        {
            am.LoadFiles(FixturePath("2022.3", "StandaloneWindows64", "hdr-terrain"));
            var textures = am.assetsFileList.SelectMany(f => f.Objects).OfType<Texture2D>()
                .Where(t => t.m_Width > 0 && t.m_Height > 0)
                .ToList();

            var sdr = textures.First(t => !HdrTextureExporter.IsHdrFormat(t.m_TextureFormat));
            var hdr = textures.First(t => HdrTextureExporter.IsHdrFormat(t.m_TextureFormat));

            foreach (var (kind, tex) in new[] { ("sdr", sdr), ("hdr", hdr) })
            {
                var subDir = Path.Combine(tempDir, kind);

                var pngRes = AdvancedTextureExporter.Export(tex, subDir, $"{kind}_png", new TextureExportOptions
                {
                    Mode = TextureExportMode.Decoded,
                    TargetFormat = TextureTargetFormat.Png,
                    WriteMetadataSidecar = true
                });
                Assert.True(pngRes.Success, pngRes.ErrorMessage);
                Assert.True(File.Exists(pngRes.PrimaryOutputPath));
                using (var bmp = SKBitmap.Decode(pngRes.PrimaryOutputPath))
                {
                    Assert.NotNull(bmp);
                    Assert.Equal(tex.m_Width, bmp!.Width);
                    Assert.Equal(tex.m_Height, bmp.Height);
                    Assert.True(HasNonZeroPixel(bmp), $"Decoded PNG for {kind} texture should not be blank.");
                }

                var exrRes = AdvancedTextureExporter.Export(tex, subDir, $"{kind}_exr", new TextureExportOptions
                {
                    Mode = TextureExportMode.Decoded,
                    TargetFormat = TextureTargetFormat.ExrHalf
                });
                Assert.True(exrRes.Success, exrRes.ErrorMessage);
                var exrBytes = File.ReadAllBytes(exrRes.PrimaryOutputPath);
                Assert.True(exrBytes.Length > 8);
                Assert.Equal(0x76, exrBytes[0]);
                Assert.Equal(0x2F, exrBytes[1]);
                Assert.Equal(0x31, exrBytes[2]);
                Assert.Equal(0x01, exrBytes[3]);

                var hdrRes = AdvancedTextureExporter.Export(tex, subDir, $"{kind}_hdr", new TextureExportOptions
                {
                    Mode = TextureExportMode.Decoded,
                    TargetFormat = TextureTargetFormat.RadianceHdr
                });
                Assert.True(hdrRes.Success, hdrRes.ErrorMessage);
                var hdrHeader = Encoding.ASCII.GetString(File.ReadAllBytes(hdrRes.PrimaryOutputPath).Take(10).ToArray());
                Assert.StartsWith("#?RADIANCE", hdrHeader, StringComparison.Ordinal);

                var rawRes = AdvancedTextureExporter.Export(tex, subDir, $"{kind}_raw", new TextureExportOptions
                {
                    Mode = TextureExportMode.RawPayload,
                    WriteMetadataSidecar = true
                });
                Assert.True(rawRes.Success, rawRes.ErrorMessage);
                Assert.True(new FileInfo(rawRes.PrimaryOutputPath).Length > 0);
                Assert.True(!string.IsNullOrEmpty(rawRes.MetadataPath) && File.Exists(rawRes.MetadataPath));
            }
        }
        finally
        {
            am.Clear();
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void SingleAsset_AudioClip_WavAndOgg_HaveValidHeadersAndMetadata()
    {
        var tempDir = CreateTempDirectory("single_audio");
        var am = new AssetsManager();
        try
        {
            am.LoadFiles(FixturePath("2022.3", "fixture", "StandaloneWindows64", "lz4", "fixture"));
            var clips = am.assetsFileList.SelectMany(f => f.Objects).OfType<AudioClip>().ToList();
            Assert.NotEmpty(clips);

            int wavCount = 0;
            int oggCount = 0;
            foreach (var clip in clips)
            {
                var res = AudioMetadataExporter.Export(clip, tempDir, $"audio_{clip.m_PathID}", new AudioExportOptions
                {
                    WriteMetadataSidecar = true
                });
                Assert.True(res.Success, res.ErrorMessage);
                Assert.True(File.Exists(res.PrimaryOutputPath));
                Assert.True(!string.IsNullOrEmpty(res.MetadataPath) && File.Exists(res.MetadataPath));

                var bytes = File.ReadAllBytes(res.PrimaryOutputPath);
                Assert.True(bytes.Length >= 12);
                var magic = Encoding.ASCII.GetString(bytes, 0, 4);

                if (res.PrimaryOutputPath.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
                {
                    wavCount++;
                    Assert.Equal("RIFF", magic);
                    Assert.True(AudioMetadataExporter.TryInspectWav(bytes, out var info));
                    Assert.True(info.Channels > 0);
                    Assert.True(info.SampleRate > 0);
                    Assert.True(info.DurationSeconds > 0);
                }
                else if (res.PrimaryOutputPath.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase))
                {
                    oggCount++;
                    Assert.Equal("OggS", magic);
                }
            }

            Assert.True(wavCount > 0, "Expected at least one WAV AudioClip in fixture.");
            Assert.True(oggCount > 0, "Expected at least one OGG AudioClip in fixture.");
        }
        finally
        {
            am.Clear();
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void SingleAsset_SpriteAndAtlas_PngAndStructuredJson_MatchSourceRects()
    {
        var tempDir = CreateTempDirectory("single_sprites");
        var am = new AssetsManager();
        try
        {
            am.LoadFiles(FixturePath("2022.3", "StandaloneWindows64", "sprites"));
            var sprites = am.assetsFileList.SelectMany(f => f.Objects).OfType<Sprite>().ToList();
            var atlases = am.assetsFileList.SelectMany(f => f.Objects).OfType<SpriteAtlas>().ToList();
            Assert.NotEmpty(sprites);
            Assert.NotEmpty(atlases);

            foreach (var sprite in sprites.Take(4))
            {
                var desc = SpriteAtlasStructuredExporter.ExtractSprite(sprite);
                var jsonPath = Path.Combine(tempDir, $"sprite_{sprite.m_PathID}.json");
                SpriteAtlasStructuredExporter.ExportSpriteJson(sprite, jsonPath);
                Assert.True(File.Exists(jsonPath) && new FileInfo(jsonPath).Length > 0);
                Assert.Equal(sprite.m_Rect.width, desc.Rect.Width);
                Assert.Equal(sprite.m_Rect.height, desc.Rect.Height);

                using var img = sprite.GetImage();
                Assert.NotNull(img);
                Assert.True(img!.Width > 0 && img.Height > 0);
                Assert.True(Math.Abs(img.Width - (int)MathF.Round(sprite.m_Rect.width)) <= 2);
                Assert.True(Math.Abs(img.Height - (int)MathF.Round(sprite.m_Rect.height)) <= 2);
            }

            var atlas = atlases[0];
            var atlasDoc = SpriteAtlasStructuredExporter.ExtractAtlas(atlas);
            var atlasJsonPath = Path.Combine(tempDir, "atlas.json");
            SpriteAtlasStructuredExporter.ExportAtlasJson(atlas, atlasJsonPath);
            Assert.True(File.Exists(atlasJsonPath) && new FileInfo(atlasJsonPath).Length > 0);
            Assert.True(atlasDoc.PackedSpriteCount > 0);
            Assert.Equal(atlasDoc.PackedSpriteCount, atlasDoc.RenderDataCount);
        }
        finally
        {
            am.Clear();
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void SingleAsset_AnimationClip_2DJsonAndStandaloneFbx_PreserveDurationAndTracks()
    {
        var tempDir = CreateTempDirectory("single_anim");
        var am = new AssetsManager();
        try
        {
            am.LoadFiles(FixturePath("2022.3", "fixture", "StandaloneWindows64", "lz4", "fixture"));
            var clip = am.assetsFileList.SelectMany(f => f.Objects).OfType<AnimationClip>().First();

            var doc = Animation2DExporter.ExtractClip(clip);
            var jsonPath = Path.Combine(tempDir, "clip2d.json");
            Animation2DExporter.ExportClipJson(clip, jsonPath);
            Assert.True(File.Exists(jsonPath) && new FileInfo(jsonPath).Length > 0);
            Assert.True(doc.Duration > 0f);
            Assert.True(doc.SampleRate > 0f);
            Assert.True(doc.TransformCurves.Count + doc.PropertyCurves.Count + doc.SpriteSwapCurves.Count > 0);

            var boneHash = AssetExportHelper.BuildBonePathHash(am.assetsFileList);
            var morphHash = AssetExportHelper.BuildMorphChannelNames(am.assetsFileList);
            var clipDir = Path.Combine(tempDir, "standalone");
            Directory.CreateDirectory(clipDir);
            AssetExportHelper.ExportAnimationClip(clip, "fixture_clip", clipDir, boneHash, morphHash);
            var fbxFiles = Directory.GetFiles(clipDir, "*.fbx");
            if (fbxFiles.Length > 0)
            {
                var validation = FbxFormatValidator.ValidateFile(fbxFiles[0]);
                Assert.True(validation.IsValid, string.Join(" | ", validation.Errors));
                Assert.True(validation.AnimStackCount > 0);
            }
        }
        finally
        {
            am.Clear();
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void MultiAsset_BatchExportEngine_MixedTypes_DeterministicSha256AndResume()
    {
        var tempDir = CreateTempDirectory("batch_mixed");
        var am = new AssetsManager();
        try
        {
            am.LoadFiles(
                FixturePath("2022.3", "fixture", "StandaloneWindows64", "lz4", "fixture"),
                FixturePath("2022.3", "StandaloneWindows64", "sprites"));

            var preset = new ExportPreset
            {
                Name = "parity-mixed-batch",
                Filter = new ExportFilterSpec
                {
                    IncludeTypes = new List<ClassIDType>
                    {
                        ClassIDType.Mesh,
                        ClassIDType.Texture2D,
                        ClassIDType.AudioClip,
                        ClassIDType.Sprite,
                        ClassIDType.TextAsset,
                        ClassIDType.MonoBehaviour
                    }
                },
                Execution = new ExportExecutionPolicy
                {
                    ResumeEnabled = true,
                    OverwritePolicy = ExportOverwritePolicy.SkipExisting
                }
            };

            var engine = new BatchExportEngine(am, preset);
            var run1 = engine.Execute(new BatchExportRequest
            {
                InputPath = "fixture-mixed",
                OutputDirectory = tempDir
            });

            Assert.Equal(0, run1.Manifest.Summary.FailedCount);
            Assert.True(run1.Manifest.Summary.ExportedCount > 0);
            Assert.True(!string.IsNullOrEmpty(run1.ManifestFilePath) && File.Exists(run1.ManifestFilePath));

            int verifiedHashes = 0;
            foreach (var entry in run1.Manifest.Entries.Where(e => e.Status == BatchEntryStatus.Exported))
            {
                var fullPath = Path.Combine(tempDir, entry.OutputRelativePath);
                Assert.True(File.Exists(fullPath), $"Missing exported batch file '{entry.OutputRelativePath}'.");
                Assert.False(string.IsNullOrWhiteSpace(entry.Sha256));
                var actualSha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fullPath)));
                Assert.Equal(entry.Sha256, actualSha, ignoreCase: true);
                verifiedHashes++;
            }

            Assert.Equal(run1.Manifest.Summary.ExportedCount, verifiedHashes);

            var run2 = engine.Execute(new BatchExportRequest
            {
                InputPath = "fixture-mixed",
                OutputDirectory = tempDir
            });

            Assert.Equal(0, run2.Manifest.Summary.FailedCount);
            Assert.Equal(run1.Manifest.Summary.ExportedCount, run2.Manifest.Summary.ResumedSkippedCount);
        }
        finally
        {
            am.Clear();
            TryDeleteDirectory(tempDir);
        }
    }

    [Theory]
    [InlineData("fixture/StandaloneWindows64/lz4/fixture")]
    [InlineData("StandaloneWindows64/hdr-terrain")]
    public void FullScene_GlbUnityProjectAndUnityPackage_MatchScene3DBoundsAndZeroBrokenGuids(string relativeFixture)
    {
        var tempDir = CreateTempDirectory("full_scene");
        var am = new AssetsManager();
        try
        {
            var segments = new[] { "2022.3" }.Concat(relativeFixture.Split('/')).ToArray();
            am.LoadFiles(FixturePath(segments));

            var sceneFile = am.assetsFileList.First(f => f.Objects.OfType<GameObject>().Any());
            var roots = sceneFile.Objects.OfType<GameObject>()
                .Where(go => go.m_Transform != null && (!go.m_Transform.m_Father.TryGet(out var father) || father == null))
                .ToList();
            Assert.NotEmpty(roots);

            // 1. Scene 3D preview snapshot vs SceneGlbExporter parity.
            var snapshot = Scene3DSceneBuilder.BuildFromRootGameObjects(roots, sceneTitle: sceneFile.fileName);
            var glbPath = Path.Combine(tempDir, "scene.glb");
            var glbResult = new SceneGlbExporter().ExportScene(roots, new SceneGlbExportOptions
            {
                OutputPath = glbPath,
                SceneName = sceneFile.fileName,
                IncludeInactive = false,
                LodMode = SceneLodExportMode.Lod0Only,
                HideAuxiliaryAndShadowOnlyRenderers = true,
                ExportCamerasAndLights = true,
                WriteManifest = true
            });

            Assert.True(glbResult.Success, glbResult.ErrorMessage);
            Assert.True(File.Exists(glbPath));
            Assert.True(!string.IsNullOrEmpty(glbResult.ManifestPath) && File.Exists(glbResult.ManifestPath));

            var glbVal = Gltf2StructuralValidator.ValidateGlbFile(glbPath);
            Assert.True(glbVal.IsValid, string.Join(" | ", glbVal.Errors));
            Assert.True(glbVal.MeshCount > 0);
            Assert.True(glbVal.MaterialCount > 0);

            var glbBounds = ComputeGlbWorldBounds(glbPath);
            Assert.NotNull(glbBounds);
            Assert.True(NumVec3.Distance(glbBounds!.Value.Min, snapshot.BoundsMin) < 1e-2f,
                $"GLB min {glbBounds.Value.Min} diverged from Scene3D min {snapshot.BoundsMin}.");
            Assert.True(NumVec3.Distance(glbBounds.Value.Max, snapshot.BoundsMax) < 1e-2f,
                $"GLB max {glbBounds.Value.Max} diverged from Scene3D max {snapshot.BoundsMax}.");

            // 2. UnityProjectExporterService: YAML + ExportManifest + zero broken non-script GUID references.
            var unityProjDir = Path.Combine(tempDir, "UnityProject");
            var projResult = new UnityProjectExporterService().ExportSceneToUnityProject(roots, new UnityProjectExportOptions
            {
                OutputDirectory = unityProjDir,
                SceneName = sceneFile.fileName,
                IncludeInactive = true,
                WriteManifest = true
            });

            Assert.True(projResult.Success, projResult.ErrorMessage);
            Assert.True(File.Exists(projResult.SceneFilePath));
            Assert.True(!string.IsNullOrEmpty(projResult.ManifestPath) && File.Exists(projResult.ManifestPath));

            var assetsDir = Path.Combine(unityProjDir, "Assets");
            var emptyFiles = Directory.GetFiles(assetsDir, "*", SearchOption.AllDirectories)
                .Where(f => new FileInfo(f).Length == 0)
                .ToList();
            Assert.Empty(emptyFiles);

            var brokenGuids = FindBrokenAssetGuidReferences(assetsDir);
            Assert.Empty(brokenGuids);

            // 3. UnityPackageExporterService: pack + inspect structural validity.
            var packagePath = Path.Combine(tempDir, "scene.unitypackage");
            var pkgResult = new UnityPackageExporterService().ExportFromUnityProjectDirectory(new UnityPackageExportOptions
            {
                SourceProjectOrAssetsDirectory = unityProjDir,
                OutputPackagePath = packagePath
            });

            Assert.True(pkgResult.Success, pkgResult.ErrorMessage);
            Assert.True(File.Exists(packagePath));

            var inspection = UnityPackageExporterService.InspectUnityPackage(packagePath);
            Assert.True(inspection.IsValid, inspection.ErrorMessage);
            Assert.Equal(0, inspection.DuplicateGuidCount);
            Assert.Equal(0, inspection.InvalidEntryCount);
            Assert.True(inspection.AssetCount > 0);
        }
        finally
        {
            am.Clear();
            TryDeleteDirectory(tempDir);
        }
    }

    private static bool HasNonZeroPixel(SKBitmap bmp)
    {
        int stepX = Math.Max(1, bmp.Width / 16);
        int stepY = Math.Max(1, bmp.Height / 16);
        for (int y = 0; y < bmp.Height; y += stepY)
        {
            for (int x = 0; x < bmp.Width; x += stepX)
            {
                var c = bmp.GetPixel(x, y);
                if (c.Red != 0 || c.Green != 0 || c.Blue != 0 || c.Alpha != 0)
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static string? ExtractGlbJson(string glbPath)
    {
        var bytes = File.ReadAllBytes(glbPath);
        if (bytes.Length < 20) return null;
        uint jsonLen = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(12, 4));
        if (20 + jsonLen > bytes.Length) return null;
        return Encoding.UTF8.GetString(bytes, 20, (int)jsonLen);
    }

    private static List<string> FindBrokenAssetGuidReferences(string assetsDir)
    {
        var definedGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var metaGuidRx = new Regex(@"^guid:\s*([0-9a-fA-F]{32})\s*$", RegexOptions.Multiline);
        var pptrRx = new Regex(@"\{fileID:\s*(-?\d+),\s*guid:\s*([0-9a-fA-F]{32}),\s*type:\s*(\d+)\}", RegexOptions.IgnoreCase);

        foreach (var meta in Directory.GetFiles(assetsDir, "*.meta", SearchOption.AllDirectories))
        {
            var match = metaGuidRx.Match(File.ReadAllText(meta));
            if (match.Success)
            {
                definedGuids.Add(match.Groups[1].Value);
            }
        }

        var broken = new List<string>();
        string[] yamlExts = { ".unity", ".mat", ".prefab", ".asset" };
        foreach (var file in Directory.GetFiles(assetsDir, "*.*", SearchOption.AllDirectories))
        {
            if (!yamlExts.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)) continue;
            var text = File.ReadAllText(file);
            foreach (Match m in pptrRx.Matches(text))
            {
                var fileId = m.Groups[1].Value;
                var guid = m.Groups[2].Value;
                if (UnityBuiltinGuids.Contains(guid) || fileId == "11500000")
                {
                    continue;
                }
                if (!definedGuids.Contains(guid))
                {
                    broken.Add($"{Path.GetFileName(file)}(fileID:{fileId})->{guid}");
                }
            }
        }

        return broken;
    }

    private static (NumVec3 Min, NumVec3 Max)? ComputeGlbWorldBounds(string glbPath)
    {
        var json = ExtractGlbJson(glbPath);
        if (json == null) return null;
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("nodes", out var nodesEl)
            || !root.TryGetProperty("meshes", out var meshesEl)
            || !root.TryGetProperty("accessors", out var accEl))
        {
            return null;
        }

        int nodeCount = nodesEl.GetArrayLength();
        var localMats = new NumMat4[nodeCount];
        var children = new List<int>[nodeCount];
        var hasParent = new bool[nodeCount];
        var meshIdx = new int[nodeCount];

        for (int i = 0; i < nodeCount; i++)
        {
            children[i] = new List<int>();
            meshIdx[i] = -1;
            var n = nodesEl[i];
            if (n.TryGetProperty("mesh", out var mProp)) meshIdx[i] = mProp.GetInt32();
            if (n.TryGetProperty("children", out var chProp))
            {
                foreach (var c in chProp.EnumerateArray())
                {
                    int ci = c.GetInt32();
                    children[i].Add(ci);
                    hasParent[ci] = true;
                }
            }

            if (n.TryGetProperty("matrix", out var matProp))
            {
                var arr = matProp.EnumerateArray().Select(e => e.GetSingle()).ToArray();
                localMats[i] = new NumMat4(
                    arr[0], arr[1], arr[2], arr[3],
                    arr[4], arr[5], arr[6], arr[7],
                    arr[8], arr[9], arr[10], arr[11],
                    arr[12], arr[13], arr[14], arr[15]);
            }
            else
            {
                var t = NumVec3.Zero;
                var r = NumQuat.Identity;
                var s = NumVec3.One;
                if (n.TryGetProperty("translation", out var tp))
                {
                    var a = tp.EnumerateArray().Select(e => e.GetSingle()).ToArray();
                    t = new NumVec3(a[0], a[1], a[2]);
                }
                if (n.TryGetProperty("rotation", out var rp))
                {
                    var a = rp.EnumerateArray().Select(e => e.GetSingle()).ToArray();
                    r = new NumQuat(a[0], a[1], a[2], a[3]);
                }
                if (n.TryGetProperty("scale", out var sp))
                {
                    var a = sp.EnumerateArray().Select(e => e.GetSingle()).ToArray();
                    s = new NumVec3(a[0], a[1], a[2]);
                }
                localMats[i] = NumMat4.CreateScale(s) * NumMat4.CreateFromQuaternion(r) * NumMat4.CreateTranslation(t);
            }
        }

        var meshBounds = new (NumVec3 Min, NumVec3 Max)?[meshesEl.GetArrayLength()];
        for (int mi = 0; mi < meshBounds.Length; mi++)
        {
            var min = new NumVec3(float.PositiveInfinity);
            var max = new NumVec3(float.NegativeInfinity);
            bool any = false;
            if (meshesEl[mi].TryGetProperty("primitives", out var prims))
            {
                foreach (var p in prims.EnumerateArray())
                {
                    if (p.TryGetProperty("attributes", out var attrs) && attrs.TryGetProperty("POSITION", out var posIdx))
                    {
                        var acc = accEl[posIdx.GetInt32()];
                        if (acc.TryGetProperty("min", out var mn) && acc.TryGetProperty("max", out var mx))
                        {
                            var mna = mn.EnumerateArray().Select(e => e.GetSingle()).ToArray();
                            var mxa = mx.EnumerateArray().Select(e => e.GetSingle()).ToArray();
                            min = NumVec3.Min(min, new NumVec3(mna[0], mna[1], mna[2]));
                            max = NumVec3.Max(max, new NumVec3(mxa[0], mxa[1], mxa[2]));
                            any = true;
                        }
                    }
                }
            }
            if (any) meshBounds[mi] = (min, max);
        }

        var worldMin = new NumVec3(float.PositiveInfinity);
        var worldMax = new NumVec3(float.NegativeInfinity);
        bool hasAny = false;

        void Traverse(int idx, NumMat4 parentWorld)
        {
            var world = localMats[idx] * parentWorld;
            if (meshIdx[idx] >= 0 && meshIdx[idx] < meshBounds.Length && meshBounds[meshIdx[idx]].HasValue)
            {
                var (bMin, bMax) = meshBounds[meshIdx[idx]]!.Value;
                for (int c = 0; c < 8; c++)
                {
                    var corner = new NumVec3(
                        (c & 1) == 0 ? bMin.X : bMax.X,
                        (c & 2) == 0 ? bMin.Y : bMax.Y,
                        (c & 4) == 0 ? bMin.Z : bMax.Z);
                    var wc = NumVec3.Transform(corner, world);
                    if (float.IsFinite(wc.X) && float.IsFinite(wc.Y) && float.IsFinite(wc.Z))
                    {
                        worldMin = NumVec3.Min(worldMin, wc);
                        worldMax = NumVec3.Max(worldMax, wc);
                        hasAny = true;
                    }
                }
            }
            foreach (var ch in children[idx]) Traverse(ch, world);
        }

        for (int i = 0; i < nodeCount; i++)
        {
            if (!hasParent[i]) Traverse(i, NumMat4.Identity);
        }

        return hasAny ? (worldMin, worldMax) : null;
    }
}
