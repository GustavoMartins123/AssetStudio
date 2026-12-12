#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AssetStudio;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests
{
    public sealed class UnityProjectMemoryLessTests
    {
        private readonly ITestOutputHelper _output;

        public UnityProjectMemoryLessTests(ITestOutputHelper output)
        {
            _output = output;
        }
        [Fact]
        public void StreamedUnityProjectExport_IsByteDeterministic_AndValidatesGuidsFileIdsManifestAndPackage()
        {
            var tempDir = CreateTempDirectory("unityproj_det");
            try
            {
                using var am = new AssetsManager();
                var sf = CreateSyntheticSerializedFile(am, "CAB-stream-det", "2022.3.40f1");

                // Build serialized deferred static mesh + deferred skinned mesh (3 bones, bone 1 unused).
                var (staticMesh, skinnedMesh) = BuildSharedSerializedMeshes(sf, staticPathId: 100, skinnedPathId: 101);

                var albedo = CreateGradientRgbaTexture2D(sf, 200, "T_Albedo", 64, 64, seed: 11);
                var normal = CreateGradientRgbaTexture2D(sf, 201, "T_Normal", 64, 64, seed: 29);
                var shader = CreateSyntheticShader(sf, 300, "Standard");
                var mat = CreateSyntheticMaterial(
                    sf,
                    301,
                    "M_Hero",
                    shader,
                    texEnvs: new[] { ("_MainTex", albedo), ("_BumpMap", normal) },
                    colors: new[] { ("_Color", new Color(0.9f, 0.8f, 0.7f, 1f)) },
                    floats: new[] { ("_Metallic", 0.35f), ("_Glossiness", 0.65f) });

                var script = CreateSyntheticMonoScript(sf, 400, "Game.Streaming", "HeroConfig", "Assembly-CSharp");

                var rootGo = CreateSyntheticGameObject(sf, 1, "HeroRoot", isActive: true, layer: 8, tag: 20001);
                var rootTr = CreateSyntheticTransform(sf, 2, rootGo, null, new Vector3(1.5f, 2.25f, -3.5f));

                var staticGo = CreateSyntheticGameObject(sf, 10, "StaticProp: \"Quoted\"", isActive: true, layer: 0);
                var staticTr = CreateSyntheticTransform(sf, 11, staticGo, rootTr, new Vector3(2f, 0f, 1f));
                var staticMf = CreateSyntheticMeshFilter(sf, 12, staticGo, staticMesh.m_PathID);
                var staticMr = CreateSyntheticMeshRenderer(sf, 13, staticGo, new[] { CreatePPtr<Material>(sf, 0, mat.m_PathID) });
                AttachComponents(staticGo, staticTr, staticMf, staticMr);

                var bone0Go = CreateSyntheticGameObject(sf, 20, "Bone0", isActive: true, layer: 0);
                var bone0Tr = CreateSyntheticTransform(sf, 21, bone0Go, rootTr, new Vector3(0f, 1f, 0f));
                AttachComponents(bone0Go, bone0Tr);

                var bone1Go = CreateSyntheticGameObject(sf, 22, "Bone1_ZeroWeight", isActive: true, layer: 0);
                var bone1Tr = CreateSyntheticTransform(sf, 23, bone1Go, bone0Tr, new Vector3(0f, 1f, 0f));
                AttachComponents(bone1Go, bone1Tr);

                var bone2Go = CreateSyntheticGameObject(sf, 24, "Bone2", isActive: true, layer: 0);
                var bone2Tr = CreateSyntheticTransform(sf, 25, bone2Go, bone1Tr, new Vector3(0f, 1f, 0f));
                AttachComponents(bone2Go, bone2Tr);

                bone0Tr.m_Children = new[] { CreatePPtr<Transform>(sf, 0, bone1Tr.m_PathID) };
                bone1Tr.m_Children = new[] { CreatePPtr<Transform>(sf, 0, bone2Tr.m_PathID) };

                var skinnedGo = CreateSyntheticGameObject(sf, 30, "SkinnedBody", isActive: false, layer: 9);
                var skinnedTr = CreateSyntheticTransform(sf, 31, skinnedGo, rootTr, Vector3.Zero);
                var smr = CreateSyntheticSkinnedMeshRenderer(
                    sf,
                    32,
                    skinnedGo,
                    skinnedMesh.m_PathID,
                    new[] { CreatePPtr<Material>(sf, 0, mat.m_PathID) },
                    new[] { bone0Tr, bone1Tr, bone2Tr },
                    bone0Tr);
                AttachComponents(skinnedGo, skinnedTr, smr);

                var mb = CreateSyntheticMonoBehaviour(sf, 40, rootGo, script, "HeroConfigInstance");
                AttachComponents(rootGo, rootTr, mb);
                rootTr.m_Children = new[]
                {
                    CreatePPtr<Transform>(sf, 0, staticTr.m_PathID),
                    CreatePPtr<Transform>(sf, 0, bone0Tr.m_PathID),
                    CreatePPtr<Transform>(sf, 0, skinnedTr.m_PathID)
                };

                // Large quoted string (> 128 KB, exceeding LOH threshold) + 64 KB byte[] payload.
                var largeTextBuilder = new StringBuilder(140_000);
                for (int i = 0; i < 2000; i++)
                {
                    largeTextBuilder.Append("line ").Append(i).Append(": \"quoted\" \\path\\item\t\x07\n");
                }
                string largeQuotedString = largeTextBuilder.ToString();

                var largeBytes = new byte[65_536];
                for (int i = 0; i < largeBytes.Length; i++)
                {
                    largeBytes[i] = (byte)((i * 37 + 13) & 0xFF);
                }

                OrderedDictionary BuildMonoBehaviourFields(MonoBehaviour _) => new OrderedDictionary
                {
                    ["enabledFlag"] = true,
                    ["threshold"] = 12.5f,
                    ["targetObject"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = staticGo.m_PathID },
                    ["targetMesh"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = staticMesh.m_PathID },
                    ["offset"] = new OrderedDictionary { ["x"] = 1f, ["y"] = 2.5f, ["z"] = -3f },
                    ["tint"] = new OrderedDictionary { ["r"] = 0.25f, ["g"] = 0.5f, ["b"] = 0.75f, ["a"] = 1f },
                    ["largeDescription"] = largeQuotedString,
                    ["rawPayload"] = largeBytes,
                    ["items"] = new object[]
                    {
                        new OrderedDictionary { ["name"] = "true", ["count"] = 3 },
                        new OrderedDictionary { ["name"] = "plain_item", ["count"] = 7 }
                    }
                };

                var exporter = new UnityProjectExporterService();
                var run1Dir = Path.Combine(tempDir, "Run1");
                var run2Dir = Path.Combine(tempDir, "Run2");
                var pkg1Path = Path.Combine(tempDir, "Run1.unitypackage");
                var pkg2Path = Path.Combine(tempDir, "Run2.unitypackage");

                var res1 = exporter.ExportSceneToUnityProject(
                    new[] { rootGo },
                    new UnityProjectExportOptions
                    {
                        OutputDirectory = run1Dir,
                        SceneName = "DeterministicScene",
                        IncludeInactive = true,
                        AlsoBuildUnityPackage = true,
                        UnityPackageOutputPath = pkg1Path,
                        WriteManifest = true,
                        MonoBehaviourFieldProvider = BuildMonoBehaviourFields
                    });

                var res2 = exporter.ExportSceneToUnityProject(
                    new[] { rootGo },
                    new UnityProjectExportOptions
                    {
                        OutputDirectory = run2Dir,
                        SceneName = "DeterministicScene",
                        IncludeInactive = true,
                        AlsoBuildUnityPackage = true,
                        UnityPackageOutputPath = pkg2Path,
                        WriteManifest = true,
                        MonoBehaviourFieldProvider = BuildMonoBehaviourFields
                    });

                Assert.True(res1.Success, res1.ErrorMessage);
                Assert.True(res2.Success, res2.ErrorMessage);
                Assert.NotNull(res1.Manifest);
                Assert.NotNull(res2.Manifest);

                // Verify both deferred meshes released processed data cleanly after export.
                Assert.False(staticMesh.IsDataProcessed);
                Assert.False(skinnedMesh.IsDataProcessed);

                // Verify byte-for-byte determinism of every generated YAML, meta, and ProjectSettings file.
                string[] deterministicRelativePaths =
                {
                    Path.Combine("ProjectSettings", "ProjectVersion.txt"),
                    Path.Combine("ProjectSettings", "TagManager.asset"),
                    Path.Combine("Assets", "Scenes.meta"),
                    Path.Combine("Assets", "Materials.meta"),
                    Path.Combine("Assets", "Meshes.meta"),
                    Path.Combine("Assets", "Textures.meta"),
                    Path.Combine("Assets", "Scenes", "DeterministicScene.unity"),
                    Path.Combine("Assets", "Scenes", "DeterministicScene.unity.meta"),
                    Path.Combine("Assets", "Materials", "M_Hero.mat"),
                    Path.Combine("Assets", "Materials", "M_Hero.mat.meta"),
                    Path.Combine("Assets", "Meshes", "DeferredStaticMesh.fbx.meta"),
                    Path.Combine("Assets", "Meshes", "DeferredSkinnedMesh.fbx.meta"),
                    Path.Combine("Assets", "Textures", "T_Albedo.png.meta"),
                    Path.Combine("Assets", "Textures", "T_Normal.png.meta")
                };

                foreach (var rel in deterministicRelativePaths)
                {
                    var bytes1 = File.ReadAllBytes(Path.Combine(run1Dir, rel));
                    var bytes2 = File.ReadAllBytes(Path.Combine(run2Dir, rel));
                    Assert.Equal(bytes1, bytes2);
                    // No UTF-8 BOM on any YAML/text output.
                    Assert.False(bytes1.Length >= 3 && bytes1[0] == 0xEF && bytes1[1] == 0xBB && bytes1[2] == 0xBF, $"Unexpected BOM in {rel}");
                }

                // Verify scene YAML structure, active-only skin bones, large hex & quoted string fidelity.
                string sceneYaml = File.ReadAllText(res1.SceneFilePath, Encoding.UTF8);
                Assert.StartsWith("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n", sceneYaml, StringComparison.Ordinal);
                Assert.DoesNotContain("\r\n", sceneYaml, StringComparison.Ordinal);
                Assert.Contains("m_Name: \"StaticProp: \\\"Quoted\\\"\"\n", sceneYaml, StringComparison.Ordinal);
                Assert.Contains("name: \"true\"\n", sceneYaml, StringComparison.Ordinal);
                Assert.Contains("rawPayload: " + Convert.ToHexString(largeBytes.AsSpan(0, 32)).ToLowerInvariant(), sceneYaml, StringComparison.Ordinal);
                Assert.Contains("\\u0007\\n", sceneYaml, StringComparison.Ordinal);

                // SkinnedMeshRenderer must emit ONLY the 2 active bones (Bone0 & Bone2), omitting zero-weight Bone1.
                int smrIdx = sceneYaml.IndexOf("SkinnedMeshRenderer:", StringComparison.Ordinal);
                Assert.True(smrIdx > 0);
                int bonesStart = sceneYaml.IndexOf("  m_Bones:\n", smrIdx, StringComparison.Ordinal);
                int rootBoneIdx = sceneYaml.IndexOf("  m_RootBone:", bonesStart, StringComparison.Ordinal);
                Assert.True(bonesStart > 0 && rootBoneIdx > bonesStart);
                string bonesSection = sceneYaml.Substring(bonesStart, rootBoneIdx - bonesStart);
                int emittedBoneLines = bonesSection.Split('\n').Count(static line => line.StartsWith("  - {fileID: ", StringComparison.Ordinal));
                Assert.Equal(2, emittedBoneLines);

                // Verify ExportManifest.json streamed cleanly and has exact counts.
                Assert.True(!string.IsNullOrEmpty(res1.ManifestPath) && File.Exists(res1.ManifestPath));
                using (var doc = JsonDocument.Parse(File.ReadAllBytes(res1.ManifestPath!)))
                {
                    var stats = doc.RootElement.GetProperty("statistics");
                    Assert.Equal(6, stats.GetProperty("gameObjects").GetInt32());
                    Assert.Equal(5, stats.GetProperty("activeGameObjects").GetInt32());
                    Assert.Equal(1, stats.GetProperty("inactiveGameObjects").GetInt32());
                    Assert.Equal(2, stats.GetProperty("uniqueMeshes").GetInt32());
                    Assert.Equal(1, stats.GetProperty("uniqueMaterials").GetInt32());
                    Assert.Equal(2, stats.GetProperty("uniqueTextures").GetInt32());
                    Assert.Equal(1, stats.GetProperty("monoBehaviours").GetInt32());
                }

                // Verify .unitypackage passes structural inspection AND raw USTAR tar.gz round-trip.
                var inspection = UnityPackageExporterService.InspectUnityPackage(pkg1Path);
                Assert.True(inspection.IsValid, inspection.ErrorMessage);
                Assert.Equal(0, inspection.DuplicateGuidCount);
                Assert.Equal(0, inspection.InvalidEntryCount);
                Assert.Equal(4, inspection.FolderCount);
                Assert.Equal(6, inspection.AssetCount);

                VerifyTarGzMatchesAssetsDirectory(pkg1Path, Path.Combine(run1Dir, "Assets"));
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public void StreamedPrefabExport_IsByteDeterministic_AndPacksValidUnityPackage()
        {
            var tempDir = CreateTempDirectory("unityprefab_det");
            try
            {
                using var am = new AssetsManager();
                var sf = CreateSyntheticSerializedFile(am, "CAB-prefab-det", "2022.3.40f1");
                var (mesh, _) = BuildSharedSerializedMeshes(sf, staticPathId: 500, skinnedPathId: 501);

                var rootGo = CreateSyntheticGameObject(sf, 510, "TurretPrefab", isActive: true, layer: 0);
                var rootTr = CreateSyntheticTransform(sf, 511, rootGo, null, new Vector3(0f, 1f, 0f));
                var childGo = CreateSyntheticGameObject(sf, 512, "Barrel", isActive: true, layer: 0);
                var childTr = CreateSyntheticTransform(sf, 513, childGo, rootTr, new Vector3(0f, 0.5f, 1.25f));
                var mf = CreateSyntheticMeshFilter(sf, 514, childGo, mesh.m_PathID);
                var mr = CreateSyntheticMeshRenderer(sf, 515, childGo, Array.Empty<PPtr<Material>>());
                AttachComponents(rootGo, rootTr);
                AttachComponents(childGo, childTr, mf, mr);
                rootTr.m_Children = new[] { CreatePPtr<Transform>(sf, 0, childTr.m_PathID) };

                var exporter = new UnityProjectExporterService();
                var run1Dir = Path.Combine(tempDir, "Prefab1");
                var run2Dir = Path.Combine(tempDir, "Prefab2");
                var pkgPath = Path.Combine(tempDir, "TurretPrefab.unitypackage");

                var res1 = exporter.ExportPrefabToUnityProject(rootGo, new UnityProjectExportOptions
                {
                    OutputDirectory = run1Dir,
                    SceneName = "TurretPrefab",
                    AlsoBuildUnityPackage = true,
                    UnityPackageOutputPath = pkgPath,
                    WriteManifest = true
                });

                var res2 = exporter.ExportPrefabToUnityProject(rootGo, new UnityProjectExportOptions
                {
                    OutputDirectory = run2Dir,
                    SceneName = "TurretPrefab",
                    WriteManifest = false
                });

                Assert.True(res1.Success, res1.ErrorMessage);
                Assert.True(res2.Success, res2.ErrorMessage);
                Assert.NotNull(res1.PrefabFilePath);
                Assert.NotNull(res2.PrefabFilePath);
                Assert.False(mesh.IsDataProcessed);

                var bytes1 = File.ReadAllBytes(res1.PrefabFilePath!);
                var bytes2 = File.ReadAllBytes(res2.PrefabFilePath!);
                Assert.Equal(bytes1, bytes2);
                Assert.Equal(File.ReadAllBytes(res1.PrefabFilePath! + ".meta"), File.ReadAllBytes(res2.PrefabFilePath! + ".meta"));

                string prefabYaml = Encoding.UTF8.GetString(bytes1);
                Assert.StartsWith("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1 &1000\n", prefabYaml, StringComparison.Ordinal);
                Assert.DoesNotContain("OcclusionCullingSettings:", prefabYaml, StringComparison.Ordinal);
                Assert.DoesNotContain("RenderSettings:", prefabYaml, StringComparison.Ordinal);

                var inspection = UnityPackageExporterService.InspectUnityPackage(pkgPath);
                Assert.True(inspection.IsValid, inspection.ErrorMessage);
                Assert.Contains("Assets/Prefabs/TurretPrefab.prefab", inspection.Pathnames);
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public void ExportMeshes_ReleasesProcessedDataImmediately_PreservesPreProcessedMeshes_AndRedecodesIdentically()
        {
            var tempDir = CreateTempDirectory("unityproj_mesh_release");
            try
            {
                using var am = new AssetsManager();
                var sf = CreateSyntheticSerializedFile(am, "CAB-mesh-release", "2022.3.40f1");

                const int deferredCount = 16;
                var meshes = BuildManyDeferredMeshesInSingleFile(sf, count: deferredCount + 1, vertexCount: 512, firstPathId: 1000);
                var preProcessedMesh = meshes[deferredCount];

                // Pre-process one mesh BEFORE export to prove we only release meshes processed for export.
                preProcessedMesh.EnsureProcessed();
                Assert.True(preProcessedMesh.IsDataProcessed);

                // Capture reference decoded vertices of mesh[0] via temporary process + release.
                meshes[0].EnsureProcessed();
                float[] expectedMesh0Verts = (float[])meshes[0].m_Vertices!.Clone();
                uint[] expectedMesh0Indices = meshes[0].m_Indices.ToArray();
                Assert.True(meshes[0].ReleaseProcessedData());
                Assert.False(meshes[0].IsDataProcessed);

                var rootGo = CreateSyntheticGameObject(sf, 1, "MeshSceneRoot", isActive: true, layer: 0);
                var rootTr = CreateSyntheticTransform(sf, 2, rootGo, null, Vector3.Zero);
                var childTrPtrs = new List<PPtr<Transform>>(meshes.Count);
                long nextId = 10;

                for (int i = 0; i < meshes.Count; i++)
                {
                    var go = CreateSyntheticGameObject(sf, nextId++, $"MeshObj_{i}", isActive: true, layer: 0);
                    var tr = CreateSyntheticTransform(sf, nextId++, go, rootTr, new Vector3(i * 2f, 0f, 0f));
                    var mf = CreateSyntheticMeshFilter(sf, nextId++, go, meshes[i].m_PathID);
                    var mr = CreateSyntheticMeshRenderer(sf, nextId++, go, Array.Empty<PPtr<Material>>());
                    AttachComponents(go, tr, mf, mr);
                    childTrPtrs.Add(CreatePPtr<Transform>(sf, 0, tr.m_PathID));
                }

                rootTr.m_Children = childTrPtrs.ToArray();
                AttachComponents(rootGo, rootTr);

                var outDir = Path.Combine(tempDir, "Project");
                var result = new UnityProjectExporterService().ExportSceneToUnityProject(
                    new[] { rootGo },
                    new UnityProjectExportOptions
                    {
                        OutputDirectory = outDir,
                        SceneName = "MeshReleaseScene",
                        WriteManifest = true
                    });

                Assert.True(result.Success, result.ErrorMessage);
                Assert.Equal(meshes.Count, result.Manifest!.Statistics.UniqueMeshes);

                // Every deferred mesh processed solely for export MUST have released its decoded arrays.
                for (int i = 0; i < deferredCount; i++)
                {
                    Assert.False(meshes[i].IsDataProcessed, $"Deferred mesh {i} remained processed after export.");
                    Assert.Null(meshes[i].m_Vertices);
                    Assert.Empty(meshes[i].m_Indices);
                    Assert.Equal(0, meshes[i].EstimateProcessedByteSize());
                }

                // The mesh that was already processed before export MUST remain processed.
                Assert.True(preProcessedMesh.IsDataProcessed);
                Assert.NotNull(preProcessedMesh.m_Vertices);

                // Re-processing mesh[0] transparently restores bit-identical geometry.
                meshes[0].EnsureProcessed();
                Assert.True(meshes[0].IsDataProcessed);
                Assert.Equal(expectedMesh0Verts, meshes[0].m_Vertices);
                Assert.Equal(expectedMesh0Indices, meshes[0].m_Indices.ToArray());
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public void LargeMultiObjectSceneExport_StreamsYamlAndBoundedTexturesWithLowRetainedHeap()
        {
            Assert.InRange(UnityProjectExporterService.TextureExportMaxLiveBitmaps, 2, 4);
            Assert.InRange(UnityProjectExporterService.MeshExportMaxBatchSize, 1, 4);

            var tempDir = CreateTempDirectory("unityproj_large_stream");
            try
            {
                using var am = new AssetsManager();
                var sf = CreateSyntheticSerializedFile(am, "CAB-large-stream", "2022.3.40f1");

                const int objectCount = 2_000;
                const int meshCount = 12;
                const int textureCount = 12;

                var meshes = BuildManyDeferredMeshesInSingleFile(sf, count: meshCount, vertexCount: 256, firstPathId: 50_000);
                var shader = CreateSyntheticShader(sf, 60_000, "Standard");
                var materials = new List<Material>(textureCount);
                for (int t = 0; t < textureCount; t++)
                {
                    var tex = CreateGradientRgbaTexture2D(sf, 61_000 + t, $"Tex_{t:D2}", 256, 256, seed: t + 1);
                    var mat = CreateSyntheticMaterial(
                        sf,
                        62_000 + t,
                        $"Mat_{t:D2}",
                        shader,
                        texEnvs: new[] { ("_MainTex", tex) });
                    materials.Add(mat);
                }

                var script = CreateSyntheticMonoScript(sf, 63_000, "Game.Perf", "NodeTag", "Assembly-CSharp");
                var rootGo = CreateSyntheticGameObject(sf, 1, "LargeRoot", isActive: true, layer: 0);
                var rootTr = CreateSyntheticTransform(sf, 2, rootGo, null, Vector3.Zero);
                var children = new List<PPtr<Transform>>(objectCount);

                long nextId = 100;
                for (int i = 0; i < objectCount; i++)
                {
                    var go = CreateSyntheticGameObject(sf, nextId++, $"Node_{i:D5}", isActive: (i & 7) != 0, layer: i % 16);
                    var tr = CreateSyntheticTransform(sf, nextId++, go, rootTr, new Vector3(i * 0.5f, (i % 10) * 0.25f, -(i % 20)));
                    var mf = CreateSyntheticMeshFilter(sf, nextId++, go, meshes[i % meshCount].m_PathID);
                    var mr = CreateSyntheticMeshRenderer(sf, nextId++, go, new[] { CreatePPtr<Material>(sf, 0, materials[i % textureCount].m_PathID) });
                    var mb = CreateSyntheticMonoBehaviour(sf, nextId++, go, script, $"Tag_{i:D5}");
                    AttachComponents(go, tr, mf, mr, mb);
                    children.Add(CreatePPtr<Transform>(sf, 0, tr.m_PathID));
                }

                rootTr.m_Children = children.ToArray();
                AttachComponents(rootGo, rootTr);

                var sharedPayload = new byte[128];
                for (int i = 0; i < sharedPayload.Length; i++) sharedPayload[i] = (byte)i;

                OrderedDictionary ProvideFields(MonoBehaviour mb) => new OrderedDictionary
                {
                    ["label"] = mb.m_Name,
                    ["position"] = new OrderedDictionary { ["x"] = 1f, ["y"] = 2f, ["z"] = 3f },
                    ["digest"] = sharedPayload
                };

                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                long heapBefore = GC.GetTotalMemory(forceFullCollection: true);

                var outDir = Path.Combine(tempDir, "LargeProject");
                var result = new UnityProjectExporterService().ExportSceneToUnityProject(
                    new[] { rootGo },
                    new UnityProjectExportOptions
                    {
                        OutputDirectory = outDir,
                        SceneName = "LargeScene",
                        IncludeInactive = true,
                        WriteManifest = true,
                        MonoBehaviourFieldProvider = ProvideFields
                    });

                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                long heapAfter = GC.GetTotalMemory(forceFullCollection: true);
                long retainedDelta = Math.Max(0L, heapAfter - heapBefore);

                Assert.True(result.Success, result.ErrorMessage);
                Assert.NotNull(result.Manifest);
                Assert.Equal(objectCount + 1, result.Manifest!.Statistics.GameObjects);
                Assert.Equal(meshCount, result.Manifest.Statistics.UniqueMeshes);
                Assert.Equal(textureCount, result.Manifest.Statistics.UniqueTextures);
                Assert.Equal(textureCount, result.Manifest.Statistics.UniqueMaterials);
                Assert.Equal(objectCount, result.Manifest.Statistics.MonoBehaviours);

                // Scene YAML is multi-megabyte on disk, yet retained heap delta remains tiny (< 16 MB).
                long sceneFileBytes = new FileInfo(result.SceneFilePath).Length;
                _output.WriteLine($"[LargeScene] GameObjects={objectCount + 1}, SceneYamlBytes={sceneFileBytes:N0}, RetainedHeapDeltaBytes={retainedDelta:N0}");
                Assert.True(sceneFileBytes > 2_000_000, $"Expected multi-MB streamed scene YAML, got {sceneFileBytes} bytes.");
                Assert.True(retainedDelta < 16L * 1024 * 1024, $"Retained managed heap grew by {retainedDelta:N0} bytes after export.");

                // All 12 deferred meshes must be released immediately after export.
                foreach (var mesh in meshes)
                {
                    Assert.False(mesh.IsDataProcessed);
                    Assert.Equal(0, mesh.EstimateProcessedByteSize());
                }
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public void UnityPackageStreamingWriter_LargeAsset_StreamsWithBoundedAllocationsAndExactRoundTrip()
        {
            var tempDir = CreateTempDirectory("unitypkg_stream_large");
            try
            {
                var projectDir = Path.Combine(tempDir, "Project");
                var assetsDir = Path.Combine(projectDir, "Assets");
                var dataDir = Path.Combine(assetsDir, "Data");
                Directory.CreateDirectory(dataDir);

                var utf8NoBom = new UTF8Encoding(false);
                const string folderGuid = "1234567890abcdef1234567890abcd01";
                const string smallGuid = "1234567890abcdef1234567890abcd02";
                const string largeGuid = "1234567890abcdef1234567890abcd03";

                File.WriteAllText(
                    Path.Combine(assetsDir, "Data.meta"),
                    $"fileFormatVersion: 2\nguid: {folderGuid}\nfolderAsset: yes\nDefaultImporter:\n  externalObjects: {{}}\n",
                    utf8NoBom);

                var smallPath = Path.Combine(dataDir, "Config.txt");
                File.WriteAllText(smallPath, "streaming-check=ok\n", utf8NoBom);
                File.WriteAllText(smallPath + ".meta", $"fileFormatVersion: 2\nguid: {smallGuid}\nDefaultImporter:\n  externalObjects: {{}}\n", utf8NoBom);

                // Write a 24 MB binary asset using streaming chunks so test setup itself never pins LOH.
                const int largeAssetBytes = 24 * 1024 * 1024;
                var largePath = Path.Combine(dataDir, "LargePayload.bytes");
                byte[] expectedLargeSha256;
                using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                using (var fs = new FileStream(largePath, FileMode.Create, FileAccess.Write, FileShare.None, 65_536))
                {
                    var block = new byte[65_536];
                    int remaining = largeAssetBytes;
                    int blockIdx = 0;
                    while (remaining > 0)
                    {
                        int chunk = Math.Min(block.Length, remaining);
                        for (int i = 0; i < chunk; i++)
                        {
                            block[i] = (byte)((i * 31 + blockIdx * 17 + (i >> 8)) & 0xFF);
                        }
                        fs.Write(block, 0, chunk);
                        hasher.AppendData(block, 0, chunk);
                        remaining -= chunk;
                        blockIdx++;
                    }
                    expectedLargeSha256 = hasher.GetHashAndReset();
                }

                File.WriteAllText(largePath + ".meta", $"fileFormatVersion: 2\nguid: {largeGuid}\nDefaultImporter:\n  externalObjects: {{}}\n", utf8NoBom);

                var packagePath = Path.Combine(tempDir, "StreamedLarge.unitypackage");
                var exporter = new UnityPackageExporterService();

                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                long allocBefore = GC.GetAllocatedBytesForCurrentThread();

                var result = exporter.ExportFromUnityProjectDirectory(new UnityPackageExportOptions
                {
                    SourceProjectOrAssetsDirectory = projectDir,
                    OutputPackagePath = packagePath,
                    CompressionLevel = CompressionLevel.Fastest,
                    OverwriteExisting = true
                });

                long allocatedDuringPack = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

                Assert.True(result.Success, result.ErrorMessage);
                Assert.Equal(2, result.AssetEntriesPacked);
                Assert.Equal(1, result.FolderEntriesPacked);
                Assert.Equal(3, result.TotalEntriesPacked);
                Assert.True(result.TotalBytesWritten > 0);

                // Packing a 24 MB asset MUST stream via a rented 64 KB buffer with far less than 4 MB
                // of total managed allocations (zero File.ReadAllBytes / MemoryStream LOH copies).
                _output.WriteLine($"[UnityPackage] SourceAssetBytes={largeAssetBytes:N0}, ArchiveBytes={result.TotalBytesWritten:N0}, AllocatedDuringPackBytes={allocatedDuringPack:N0}");
                Assert.True(
                    allocatedDuringPack < 4L * 1024 * 1024,
                    $"Expected < 4 MB managed allocations while packing 24 MB asset, observed {allocatedDuringPack:N0} bytes.");

                // Validate archive with built-in inspector.
                var inspection = UnityPackageExporterService.InspectUnityPackage(packagePath);
                Assert.True(inspection.IsValid, inspection.ErrorMessage);
                Assert.Equal(2, inspection.AssetCount);
                Assert.Equal(1, inspection.FolderCount);
                Assert.Equal(0, inspection.DuplicateGuidCount);
                Assert.Equal(0, inspection.InvalidEntryCount);

                // Stream-verify the 24 MB payload via raw GZipStream + TarReader without loading it into RAM.
                bool foundLargeAsset = false;
                using (var fs = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65_536))
                using (var gzip = new GZipStream(fs, CompressionMode.Decompress))
                using (var tar = new TarReader(gzip))
                {
                    var verifyBuf = new byte[65_536];
                    while (tar.GetNextEntry(copyData: false) is { } entry)
                    {
                        Assert.Equal(TarEntryFormat.Ustar, entry.Format);
                        Assert.Equal(TarEntryType.RegularFile, entry.EntryType);
                        Assert.Equal(
                            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
                            entry.Mode);

                        if (string.Equals(entry.Name, $"{largeGuid}/asset", StringComparison.Ordinal))
                        {
                            foundLargeAsset = true;
                            Assert.Equal(largeAssetBytes, entry.Length);
                            Assert.NotNull(entry.DataStream);

                            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                            long totalRead = 0;
                            int read;
                            while ((read = entry.DataStream!.Read(verifyBuf, 0, verifyBuf.Length)) > 0)
                            {
                                hasher.AppendData(verifyBuf, 0, read);
                                totalRead += read;
                            }

                            Assert.Equal(largeAssetBytes, totalRead);
                            Assert.Equal(expectedLargeSha256, hasher.GetHashAndReset());
                        }
                    }
                }

                Assert.True(foundLargeAsset, "Expected large asset entry in .unitypackage archive.");
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        // =====================================================================
        // Synthetic Fixture & Verification Helpers
        // =====================================================================

        private static void VerifyTarGzMatchesAssetsDirectory(string packagePath, string assetsDir)
        {
            var entries = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            using (var fs = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65_536))
            using (var gz = new GZipStream(fs, CompressionMode.Decompress))
            using (var tar = new TarReader(gz))
            {
                while (tar.GetNextEntry(copyData: false) is { } entry)
                {
                    Assert.Equal(TarEntryFormat.Ustar, entry.Format);
                    Assert.Equal(TarEntryType.RegularFile, entry.EntryType);
                    using var ms = new MemoryStream();
                    entry.DataStream?.CopyTo(ms);
                    entries[entry.Name] = ms.ToArray();
                }
            }

            var guids = entries.Keys.Select(static k => k[..k.IndexOf('/')]).Distinct(StringComparer.Ordinal).ToList();
            Assert.NotEmpty(guids);

            foreach (var guid in guids)
            {
                Assert.True(entries.ContainsKey($"{guid}/pathname"));
                Assert.True(entries.ContainsKey($"{guid}/asset.meta"));
                string pathname = Encoding.UTF8.GetString(entries[$"{guid}/pathname"]);
                Assert.StartsWith("Assets/", pathname, StringComparison.Ordinal);

                string rel = pathname["Assets/".Length..].Replace('/', Path.DirectorySeparatorChar);
                string diskPath = Path.Combine(assetsDir, rel);
                Assert.Equal(File.ReadAllBytes(diskPath + ".meta"), entries[$"{guid}/asset.meta"]);

                if (Directory.Exists(diskPath))
                {
                    Assert.False(entries.ContainsKey($"{guid}/asset"), $"Folder '{pathname}' must not have an asset entry.");
                }
                else
                {
                    Assert.True(File.Exists(diskPath));
                    Assert.True(entries.ContainsKey($"{guid}/asset"), $"Asset '{pathname}' is missing its asset entry.");
                    Assert.Equal(File.ReadAllBytes(diskPath), entries[$"{guid}/asset"]);
                }
            }
        }

        private static SerializedFile CreateSyntheticSerializedFile(AssetsManager am, string fileName, string unityVersion)
        {
            var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
            sf.assetsManager = am;
            sf.fileName = fileName;
            sf.originalPath = fileName;
            sf.fullName = fileName;
            sf.unityVersion = unityVersion;
            sf.version = unityVersion.Split('.', StringSplitOptions.RemoveEmptyEntries)
                .Select(static p => int.TryParse(new string(p.TakeWhile(char.IsDigit).ToArray()), out int v) ? v : 0)
                .ToArray();
            sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
            sf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
            sf.SetVersion(unityVersion);
            typeof(SerializedFile)
                .GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(sf, new object());
            sf.m_Externals = new List<FileIdentifier>();
            sf.m_Types = new List<SerializedType>();
            sf.m_Objects = new List<ObjectInfo>();
            sf.Objects = new List<AssetStudio.Object>();
            sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
            sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
            am.assetsFileList.Add(sf);
            return sf;
        }

        private static (Mesh StaticMesh, Mesh SkinnedMesh) BuildSharedSerializedMeshes(
            SerializedFile sf,
            long staticPathId,
            long skinnedPathId)
        {
            byte[] staticPayload = SerializeUnity2021MeshPayload("DeferredStaticMesh", vertexCount: 512, includeSkinning: false);
            byte[] skinnedPayload = SerializeUnity2021MeshPayload("DeferredSkinnedMesh", vertexCount: 512, includeSkinning: true);

            var combined = new byte[staticPayload.Length + skinnedPayload.Length];
            Buffer.BlockCopy(staticPayload, 0, combined, 0, staticPayload.Length);
            Buffer.BlockCopy(skinnedPayload, 0, combined, staticPayload.Length, skinnedPayload.Length);

            var fileReader = new FileReader(sf.fileName, new MemoryStream(combined, writable: false))
            {
                Endian = EndianType.LittleEndian
            };
            sf.reader = fileReader;

            var staticMesh = ReadMeshAtOffset(sf, fileReader, staticPathId, byteStart: 0, byteSize: (uint)staticPayload.Length);
            var skinnedMesh = ReadMeshAtOffset(sf, fileReader, skinnedPathId, byteStart: staticPayload.Length, byteSize: (uint)skinnedPayload.Length);
            return (staticMesh, skinnedMesh);
        }

        private static List<Mesh> BuildManyDeferredMeshesInSingleFile(
            SerializedFile sf,
            int count,
            int vertexCount,
            long firstPathId)
        {
            var payloads = new byte[count][];
            int totalBytes = 0;
            for (int i = 0; i < count; i++)
            {
                payloads[i] = SerializeUnity2021MeshPayload($"DeferredMesh_{i:D2}", vertexCount, includeSkinning: false, seed: i);
                totalBytes += payloads[i].Length;
            }

            var combined = new byte[totalBytes];
            var offsets = new int[count];
            int cursor = 0;
            for (int i = 0; i < count; i++)
            {
                offsets[i] = cursor;
                Buffer.BlockCopy(payloads[i], 0, combined, cursor, payloads[i].Length);
                cursor += payloads[i].Length;
            }

            var fileReader = new FileReader(sf.fileName, new MemoryStream(combined, writable: false))
            {
                Endian = EndianType.LittleEndian
            };
            sf.reader = fileReader;

            var meshes = new List<Mesh>(count);
            for (int i = 0; i < count; i++)
            {
                meshes.Add(ReadMeshAtOffset(sf, fileReader, firstPathId + i, offsets[i], (uint)payloads[i].Length));
            }
            return meshes;
        }

        private static Mesh ReadMeshAtOffset(SerializedFile sf, FileReader fileReader, long pathId, long byteStart, uint byteSize)
        {
            var info = new ObjectInfo
            {
                m_PathID = pathId,
                byteStart = byteStart,
                byteSize = byteSize,
                typeID = (int)ClassIDType.Mesh,
                classID = (int)ClassIDType.Mesh
            };
            var objReader = new ObjectReader(fileReader, sf, info);
            var mesh = new Mesh(objReader);
            sf.AddObject(mesh);
            sf.ObjectInfoDic[pathId] = info;
            return mesh;
        }

        private static byte[] SerializeUnity2021MeshPayload(string name, int vertexCount, bool includeSkinning, int seed = 0)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

            WriteAlignedString(bw, name);

            // 1 submesh of triangles (make index buffer > 16 KB or vertex buffer > 16 KB so deferred inline loading activates).
            int triCount = Math.Max(2, vertexCount - 2);
            int indexCount = triCount * 3;
            bw.Write(1); // m_SubMeshes.Length
            bw.Write(0u); // firstByte
            bw.Write((uint)indexCount);
            bw.Write((int)GfxPrimitiveType.Triangles);
            bw.Write(0u); // baseVertex
            bw.Write(0u); // firstVertex
            bw.Write((uint)vertexCount);
            for (int k = 0; k < 6; k++) bw.Write(0f); // localAABB

            // m_Shapes (BlendShapeData empty)
            bw.Write(0);
            bw.Write(0);
            bw.Write(0);
            bw.Write(0);

            // m_BindPose (3 identity matrices if skinned, else 0)
            if (includeSkinning)
            {
                bw.Write(3);
                for (int b = 0; b < 3; b++)
                {
                    WriteIdentityMatrix4x4(bw);
                }
            }
            else
            {
                bw.Write(0);
            }

            // m_BoneNameHashes, m_RootBoneNameHash
            bw.Write(0);
            bw.Write(0u);

            // 2019+: m_BonesAABB, m_VariableBoneCountWeights
            bw.Write(0);
            bw.Write(0);

            // m_MeshCompression, m_IsReadable, m_KeepVertices, m_KeepIndices
            bw.Write((byte)0);
            bw.Write((byte)1);
            bw.Write((byte)1);
            bw.Write((byte)1);

            // m_IndexFormat = 1 (32-bit UInt32)
            bw.Write(1);
            bw.Write(indexCount * 4);
            for (int t = 0; t < triCount; t++)
            {
                bw.Write((uint)0);
                bw.Write((uint)((t + 1) % vertexCount));
                bw.Write((uint)((t + 2) % vertexCount));
            }

            // VertexData (2018+: 14 channels)
            // Pos(12) + Norm(12) + UV0(8) [+ BlendWeight(16) + BlendIndices(16) when skinned]
            int stride = includeSkinning ? 64 : 32;
            bw.Write((uint)vertexCount);
            bw.Write(14);
            WriteChannel(bw, 0, 0, 0, 3);  // ch 0: Position (Float3)
            WriteChannel(bw, 0, 12, 0, 3); // ch 1: Normal (Float3)
            WriteChannel(bw, 0, 0, 0, 0);  // ch 2: Tangent
            WriteChannel(bw, 0, 0, 0, 0);  // ch 3: Color
            WriteChannel(bw, 0, 24, 0, 2); // ch 4: UV0 (Float2)
            for (int c = 5; c < 12; c++) WriteChannel(bw, 0, 0, 0, 0);
            if (includeSkinning)
            {
                WriteChannel(bw, 0, 32, 0, 4);  // ch 12: BlendWeight (Float4)
                WriteChannel(bw, 0, 48, 11, 4); // ch 13: BlendIndices (UInt32 x4)
            }
            else
            {
                WriteChannel(bw, 0, 0, 0, 0);
                WriteChannel(bw, 0, 0, 0, 0);
            }

            var vData = new byte[vertexCount * stride];
            for (int v = 0; v < vertexCount; v++)
            {
                int off = v * stride;
                BinaryPrimitives.WriteSingleLittleEndian(vData.AsSpan(off + 0, 4), v * 0.1f + seed);
                BinaryPrimitives.WriteSingleLittleEndian(vData.AsSpan(off + 4, 4), (v % 11) * 0.25f);
                BinaryPrimitives.WriteSingleLittleEndian(vData.AsSpan(off + 8, 4), (v % 7) * 0.15f);
                BinaryPrimitives.WriteSingleLittleEndian(vData.AsSpan(off + 12, 4), 0f);
                BinaryPrimitives.WriteSingleLittleEndian(vData.AsSpan(off + 16, 4), 1f);
                BinaryPrimitives.WriteSingleLittleEndian(vData.AsSpan(off + 20, 4), 0f);
                BinaryPrimitives.WriteSingleLittleEndian(vData.AsSpan(off + 24, 4), (v % 16) / 16f);
                BinaryPrimitives.WriteSingleLittleEndian(vData.AsSpan(off + 28, 4), (v % 8) / 8f);

                if (includeSkinning)
                {
                    // Bind strictly to bone 0 (0.75) and bone 2 (0.25); bone 1 has 0 weight everywhere!
                    BinaryPrimitives.WriteSingleLittleEndian(vData.AsSpan(off + 32, 4), 0.75f);
                    BinaryPrimitives.WriteSingleLittleEndian(vData.AsSpan(off + 36, 4), 0.25f);
                    BinaryPrimitives.WriteSingleLittleEndian(vData.AsSpan(off + 40, 4), 0f);
                    BinaryPrimitives.WriteSingleLittleEndian(vData.AsSpan(off + 44, 4), 0f);
                    BinaryPrimitives.WriteUInt32LittleEndian(vData.AsSpan(off + 48, 4), 0u);
                    BinaryPrimitives.WriteUInt32LittleEndian(vData.AsSpan(off + 52, 4), 2u);
                    BinaryPrimitives.WriteUInt32LittleEndian(vData.AsSpan(off + 56, 4), 1u);
                    BinaryPrimitives.WriteUInt32LittleEndian(vData.AsSpan(off + 60, 4), 0u);
                }
            }

            bw.Write(vData.Length);
            bw.Write(vData);
            AlignWriter4(bw);

            // m_CompressedMesh (10 PackedBitVectors + m_UVInfo)
            WriteEmptyPackedBitVector(bw, isFloat: true);
            WriteEmptyPackedBitVector(bw, isFloat: true);
            WriteEmptyPackedBitVector(bw, isFloat: true);
            WriteEmptyPackedBitVector(bw, isFloat: true);
            WriteEmptyPackedBitVector(bw, isFloat: false);
            WriteEmptyPackedBitVector(bw, isFloat: false);
            WriteEmptyPackedBitVector(bw, isFloat: false);
            WriteEmptyPackedBitVector(bw, isFloat: true);
            WriteEmptyPackedBitVector(bw, isFloat: false);
            WriteEmptyPackedBitVector(bw, isFloat: false);
            bw.Write(0u);

            // m_LocalAABB
            for (int k = 0; k < 6; k++) bw.Write(0f);

            // m_MeshUsageFlags, m_CookingOptions (2022.1+), m_BakedConvexCollisionMesh, m_BakedTriangleCollisionMesh
            bw.Write(0);
            bw.Write(30);
            bw.Write(0);
            bw.Write(0);

            // m_MeshMetrics (2 floats, 2018.2+)
            bw.Write(1f);
            bw.Write(1f);

            // m_StreamData (2020+: uint64 offset, uint32 size, aligned path)
            bw.Write(0UL);
            bw.Write(0u);
            WriteAlignedString(bw, string.Empty);

            bw.Flush();
            return ms.ToArray();
        }

        private static void WriteIdentityMatrix4x4(BinaryWriter bw)
        {
            bw.Write(1f); bw.Write(0f); bw.Write(0f); bw.Write(0f);
            bw.Write(0f); bw.Write(1f); bw.Write(0f); bw.Write(0f);
            bw.Write(0f); bw.Write(0f); bw.Write(1f); bw.Write(0f);
            bw.Write(0f); bw.Write(0f); bw.Write(0f); bw.Write(1f);
        }

        private static void WriteChannel(BinaryWriter bw, byte stream, byte offset, byte format, byte dimension)
        {
            bw.Write(stream);
            bw.Write(offset);
            bw.Write(format);
            bw.Write(dimension);
        }

        private static void WriteEmptyPackedBitVector(BinaryWriter bw, bool isFloat)
        {
            bw.Write(0u); // m_NumItems
            if (isFloat)
            {
                bw.Write(0f); // m_Range
                bw.Write(0f); // m_Start
            }
            bw.Write(0);      // m_Data.Length
            bw.Write((byte)0); // m_BitSize
            AlignWriter4(bw);
        }

        private static void WriteAlignedString(BinaryWriter bw, string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            bw.Write(bytes.Length);
            bw.Write(bytes);
            AlignWriter4(bw);
        }

        private static void AlignWriter4(BinaryWriter bw)
        {
            long mod = bw.BaseStream.Position & 3;
            if (mod != 0)
            {
                for (long i = mod; i < 4; i++)
                {
                    bw.Write((byte)0);
                }
            }
        }

        private static T CreateSyntheticObject<T>(SerializedFile sf, long pathId, ClassIDType type) where T : AssetStudio.Object
        {
            var obj = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
            obj.assetsFile = sf;
            obj.m_PathID = pathId;
            obj.type = type;
            obj.version = sf.version;
            obj.platform = BuildTarget.StandaloneWindows64;
            sf.AddObject(obj);
            sf.ObjectInfoDic[pathId] = new ObjectInfo { m_PathID = pathId, classID = (int)type, typeID = (int)type };
            return obj;
        }

        private static PPtr<T> CreatePPtr<T>(SerializedFile sf, int fileId, long pathId) where T : AssetStudio.Object
            => new PPtr<T>(fileId, pathId, sf);

        private static GameObject CreateSyntheticGameObject(SerializedFile sf, long pathId, string name, bool isActive, int layer, ushort tag = 0)
        {
            var go = CreateSyntheticObject<GameObject>(sf, pathId, ClassIDType.GameObject);
            go.m_Name = name;
            go.m_IsActive = isActive;
            go.m_Layer = layer;
            go.m_Tag = tag;
            go.m_Components = Array.Empty<PPtr<Component>>();
            return go;
        }

        private static Transform CreateSyntheticTransform(SerializedFile sf, long pathId, GameObject go, Transform? father, Vector3 pos)
        {
            var tr = CreateSyntheticObject<Transform>(sf, pathId, ClassIDType.Transform);
            tr.m_GameObject = CreatePPtr<GameObject>(sf, 0, go.m_PathID);
            tr.m_LocalPosition = pos;
            tr.m_LocalRotation = new Quaternion(0f, 0f, 0f, 1f);
            tr.m_LocalScale = Vector3.One;
            tr.m_Father = father != null ? CreatePPtr<Transform>(sf, 0, father.m_PathID) : CreatePPtr<Transform>(sf, 0, 0);
            tr.m_Children = Array.Empty<PPtr<Transform>>();
            return tr;
        }

        private static MeshFilter CreateSyntheticMeshFilter(SerializedFile sf, long pathId, GameObject go, long meshPathId)
        {
            var mf = CreateSyntheticObject<MeshFilter>(sf, pathId, ClassIDType.MeshFilter);
            mf.m_GameObject = CreatePPtr<GameObject>(sf, 0, go.m_PathID);
            mf.m_Mesh = CreatePPtr<Mesh>(sf, 0, meshPathId);
            return mf;
        }

        private static MeshRenderer CreateSyntheticMeshRenderer(SerializedFile sf, long pathId, GameObject go, PPtr<Material>[] materials)
        {
            var mr = CreateSyntheticObject<MeshRenderer>(sf, pathId, ClassIDType.MeshRenderer);
            mr.m_GameObject = CreatePPtr<GameObject>(sf, 0, go.m_PathID);
            mr.m_Enabled = true;
            mr.m_CastShadows = Renderer.ShadowCastingModeOn;
            mr.m_ReceiveShadows = 1;
            mr.m_Materials = materials;
            mr.m_SubsetIndices = Array.Empty<uint>();
            return mr;
        }

        private static SkinnedMeshRenderer CreateSyntheticSkinnedMeshRenderer(
            SerializedFile sf,
            long pathId,
            GameObject go,
            long meshPathId,
            PPtr<Material>[] materials,
            Transform[] bones,
            Transform rootBone)
        {
            var smr = CreateSyntheticObject<SkinnedMeshRenderer>(sf, pathId, ClassIDType.SkinnedMeshRenderer);
            smr.m_GameObject = CreatePPtr<GameObject>(sf, 0, go.m_PathID);
            smr.m_Enabled = true;
            smr.m_CastShadows = Renderer.ShadowCastingModeOn;
            smr.m_ReceiveShadows = 1;
            smr.m_Mesh = CreatePPtr<Mesh>(sf, 0, meshPathId);
            smr.m_Materials = materials;
            smr.m_Bones = bones.Select(b => CreatePPtr<Transform>(sf, 0, b.m_PathID)).ToArray();
            smr.m_RootBone = CreatePPtr<Transform>(sf, 0, rootBone.m_PathID);
            smr.m_SubsetIndices = Array.Empty<uint>();
            return smr;
        }

        private static MonoScript CreateSyntheticMonoScript(SerializedFile sf, long pathId, string ns, string className, string assemblyName)
        {
            var ms = CreateSyntheticObject<MonoScript>(sf, pathId, ClassIDType.MonoScript);
            ms.m_Name = className;
            ms.m_Namespace = ns;
            ms.m_ClassName = className;
            ms.m_AssemblyName = assemblyName;
            return ms;
        }

        private static MonoBehaviour CreateSyntheticMonoBehaviour(SerializedFile sf, long pathId, GameObject go, MonoScript script, string name)
        {
            var mb = CreateSyntheticObject<MonoBehaviour>(sf, pathId, ClassIDType.MonoBehaviour);
            mb.m_GameObject = CreatePPtr<GameObject>(sf, 0, go.m_PathID);
            mb.m_Enabled = 1;
            mb.m_Script = CreatePPtr<MonoScript>(sf, 0, script.m_PathID);
            mb.m_Name = name;
            return mb;
        }

        private static Shader CreateSyntheticShader(SerializedFile sf, long pathId, string shaderName)
        {
            var shader = CreateSyntheticObject<Shader>(sf, pathId, ClassIDType.Shader);
            shader.m_Name = shaderName;
            var parsed = (SerializedShader)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShader));
            parsed.m_Name = shaderName;
            parsed.m_SubShaders = Array.Empty<SerializedSubShader>();
            shader.m_ParsedForm = parsed;
            return shader;
        }

        private static Texture2D CreateGradientRgbaTexture2D(SerializedFile sf, long pathId, string name, int width, int height, int seed)
        {
            var pixels = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int p = (y * width + x) * 4;
                    pixels[p + 0] = (byte)((x * 3 + seed * 17) & 0xFF);
                    pixels[p + 1] = (byte)((y * 5 + seed * 23) & 0xFF);
                    pixels[p + 2] = (byte)(((x + y) * 7 + seed * 31) & 0xFF);
                    pixels[p + 3] = 255;
                }
            }

            var tex = CreateSyntheticObject<Texture2D>(sf, pathId, ClassIDType.Texture2D);
            tex.m_Name = name;
            tex.m_Width = width;
            tex.m_Height = height;
            tex.m_TextureFormat = TextureFormat.RGBA32;
            tex.m_MipCount = 1;
            tex.m_ImageCount = 1;
            tex.m_TextureDimension = 2;
            tex.image_data = new ResourceReader(pixels);
            return tex;
        }

        private static Material CreateSyntheticMaterial(
            SerializedFile sf,
            long pathId,
            string name,
            Shader? shader = null,
            (string Key, Texture2D Texture)[]? texEnvs = null,
            (string Key, Color Color)[]? colors = null,
            (string Key, float Value)[]? floats = null)
        {
            var mat = CreateSyntheticObject<Material>(sf, pathId, ClassIDType.Material);
            mat.m_Name = name;
            mat.m_Shader = shader != null ? CreatePPtr<Shader>(sf, 0, shader.m_PathID) : CreatePPtr<Shader>(sf, 0, 0);
            mat.m_Parent = CreatePPtr<Material>(sf, 0, 0);
            mat.m_CustomRenderQueue = 2000;
            mat.m_ValidKeywords = Array.Empty<string>();
            mat.m_InvalidKeywords = Array.Empty<string>();
            mat.disabledShaderPasses = Array.Empty<string>();
            mat.stringTagMap = Array.Empty<KeyValuePair<string, string>>();
            mat.m_SavedProperties = new UnityPropertySheet
            {
                m_TexEnvs = texEnvs != null
                    ? texEnvs.Select(t => new KeyValuePair<string, UnityTexEnv>(
                        t.Key,
                        new UnityTexEnv(CreatePPtr<Texture>(sf, 0, t.Texture.m_PathID), new Vector2(1f, 1f), Vector2.Zero))).ToArray()
                    : Array.Empty<KeyValuePair<string, UnityTexEnv>>(),
                m_Ints = Array.Empty<KeyValuePair<string, int>>(),
                m_Floats = floats != null
                    ? floats.Select(f => new KeyValuePair<string, float>(f.Key, f.Value)).ToArray()
                    : Array.Empty<KeyValuePair<string, float>>(),
                m_Colors = colors != null
                    ? colors.Select(c => new KeyValuePair<string, Color>(c.Key, c.Color)).ToArray()
                    : Array.Empty<KeyValuePair<string, Color>>()
            };
            return mat;
        }

        private static void AttachComponents(GameObject go, params AssetStudio.Object[] components)
        {
            go.m_Components = components.Select(c => CreatePPtr<Component>(go.assetsFile, 0, c.m_PathID)).ToArray();
        }

        private static string CreateTempDirectory(string prefix)
        {
            var path = Path.Combine(Path.GetTempPath(), $"AssetStudio_{prefix}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(path);
            return path;
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}
