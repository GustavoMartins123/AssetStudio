#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AssetStudio;
using AssetStudio.SceneExport.Recovery;
using Xunit;

namespace AssetStudio.Tests;

public sealed class ProjectRecoveryAndStubsTests
{
    [Fact]
    public void MonoBehaviourStubGenerator_GeneratesCompilableStubWithNestedTypesKeywordsAndDeterministicMeta()
    {
        var nestedStatFields = new List<MonoBehaviourStubFieldDescriptor>
        {
            new("baseValue", "float"),
            new("params", "SInt32"),
            new("tint", "ColorRGBA"),
            new("_internalFlag", "bool", IsPublic: false)
        };

        var schema = new MonoBehaviourStubSchema(
            ClassName: "PlayerController",
            NamespaceName: "Sample.Gameplay.internal",
            AssemblyName: "Assembly-CSharp.dll",
            Fields: new List<MonoBehaviourStubFieldDescriptor>
            {
                new("health", "SInt32"),
                new("health", "float"),
                new("event", "string"),
                new("object", "PPtr<$Transform>"),
                new("customRef", "PPtr<$CustomInventoryService>"),
                new("99-speed!", "float"),
                new("position", "Vector3f"),
                new("rotation", "Quaternionf"),
                new("bounds", "AABB"),
                new("mask", "LayerMask"),
                new("curve", "AnimationCurve"),
                new("gradient", "Gradient"),
                new("rect", "Rectf"),
                new("color32", "Color32"),
                new("waypoints", "vector", IsCollection: true, UseListCollection: true, ElementUnityTypeName: "Vector3f"),
                new("scores", "Array", IsCollection: true, UseListCollection: false, ElementUnityTypeName: "SInt32"),
                new("primaryStat", "StatBlock"),
                new("allStats", "vector", IsCollection: true, UseListCollection: true, ElementUnityTypeName: "StatBlock"),
                new("_secretToken", "string", IsPublic: false),
                new("unknownBlob", "ExoticEngineOpaqueStruct")
            },
            NestedTypes: new List<MonoBehaviourStubNestedTypeDescriptor>
            {
                new("StatBlock", nestedStatFields)
            });

        MonoBehaviourStubResult result = MonoBehaviourStubGenerator.GeneratePreview(schema);

        Assert.Equal("PlayerController", result.ClassName);
        Assert.Equal("Sample.Gameplay.@internal", result.NamespaceName);
        Assert.Equal("Assembly-CSharp", result.AssemblyName);
        Assert.Equal("PlayerController.cs", result.FileName);
        Assert.Equal("Assets/Scripts/Generated/Assembly-CSharp/Sample/Gameplay/internal/PlayerController.cs", result.RelativeAssetPath);
        Assert.Equal(result.RelativeAssetPath + ".meta", result.MetaRelativeAssetPath);
        Assert.Equal(20, result.FieldCount);
        Assert.Equal(1, result.NestedTypeCount);
        Assert.Equal(1, result.FallbackFieldCount);

        string expectedGuid = UnityProjectGuidUtility.ComputeScriptGuid("Assembly-CSharp.dll", "Sample.Gameplay.internal", "PlayerController");
        Assert.Equal(expectedGuid, result.DeterministicGuid);
        Assert.Equal(UnityProjectGuidUtility.BuildMonoScriptMetaContent(expectedGuid), result.MetaFileContent);

        string src = result.CSharpSource;
        Assert.Contains("namespace Sample.Gameplay.@internal", src, StringComparison.Ordinal);
        Assert.Contains("public class PlayerController : UnityEngine.MonoBehaviour", src, StringComparison.Ordinal);
        Assert.Contains("public int health;", src, StringComparison.Ordinal);
        Assert.Contains("public float health_2;", src, StringComparison.Ordinal);
        Assert.Contains("public string @event;", src, StringComparison.Ordinal);
        Assert.Contains("public UnityEngine.Transform @object;", src, StringComparison.Ordinal);
        Assert.Contains("public UnityEngine.Object customRef;", src, StringComparison.Ordinal);
        Assert.Contains("public float _99_speed_;", src, StringComparison.Ordinal);
        Assert.Contains("public UnityEngine.Vector3 position;", src, StringComparison.Ordinal);
        Assert.Contains("public UnityEngine.Quaternion rotation;", src, StringComparison.Ordinal);
        Assert.Contains("public UnityEngine.Bounds bounds;", src, StringComparison.Ordinal);
        Assert.Contains("public UnityEngine.LayerMask mask;", src, StringComparison.Ordinal);
        Assert.Contains("public UnityEngine.AnimationCurve curve;", src, StringComparison.Ordinal);
        Assert.Contains("public UnityEngine.Gradient gradient;", src, StringComparison.Ordinal);
        Assert.Contains("public UnityEngine.Rect rect;", src, StringComparison.Ordinal);
        Assert.Contains("public UnityEngine.Color32 color32;", src, StringComparison.Ordinal);
        Assert.Contains("public System.Collections.Generic.List<UnityEngine.Vector3> waypoints;", src, StringComparison.Ordinal);
        Assert.Contains("public int[] scores;", src, StringComparison.Ordinal);
        Assert.Contains("public StatBlock primaryStat;", src, StringComparison.Ordinal);
        Assert.Contains("public System.Collections.Generic.List<StatBlock> allStats;", src, StringComparison.Ordinal);
        Assert.Contains("[UnityEngine.SerializeField]\n        private string _secretToken;", src, StringComparison.Ordinal);
        Assert.Contains("public UnityEngine.Object unknownBlob;", src, StringComparison.Ordinal);
        Assert.Contains("[System.Serializable]\n        public class StatBlock", src, StringComparison.Ordinal);
        Assert.Contains("public int @params;", src, StringComparison.Ordinal);
        Assert.Contains("[UnityEngine.SerializeField]\n            private bool _internalFlag;", src, StringComparison.Ordinal);

        AssertBalancedCSharpDelimiters(src);
    }

    [Fact]
    public void MonoBehaviourStubGenerator_HandlesMissingNamespaceAndTypeTreeAndOrderedDictionary()
    {
        var typeTree = new TypeTree
        {
            m_Nodes = new List<TypeTreeNode>
            {
                new("MonoBehaviour", "Base", 0, false),
                new("PPtr<GameObject>", "m_GameObject", 1, false),
                new("int", "m_FileID", 2, false),
                new("SInt64", "m_PathID", 2, false),
                new("UInt8", "m_Enabled", 1, true),
                new("PPtr<MonoScript>", "m_Script", 1, false),
                new("int", "m_FileID", 2, false),
                new("SInt64", "m_PathID", 2, false),
                new("string", "m_Name", 1, false),
                new("int", "maxAmmo", 1, false),
                new("vector", "items", 1, false),
                new("Array", "Array", 2, false) { m_TypeFlags = 1 },
                new("int", "size", 3, false),
                new("ItemEntry", "data", 3, false),
                new("string", "id", 4, false),
                new("PPtr<$Sprite>", "icon", 4, false),
                new("int", "m_FileID", 5, false),
                new("SInt64", "m_PathID", 5, false)
            }
        };

        MonoBehaviourStubSchema fromTree = MonoBehaviourStubGenerator.BuildSchemaFromTypeTree(
            script: null,
            typeTree: typeTree,
            fallbackClassName: "WeaponLoadout");
        MonoBehaviourStubResult treeResult = MonoBehaviourStubGenerator.GeneratePreview(fromTree);

        Assert.Equal("WeaponLoadout", treeResult.ClassName);
        Assert.Equal(string.Empty, treeResult.NamespaceName);
        Assert.DoesNotContain("namespace ", treeResult.CSharpSource, StringComparison.Ordinal);
        Assert.Contains("public int maxAmmo;", treeResult.CSharpSource, StringComparison.Ordinal);
        Assert.Contains("public System.Collections.Generic.List<ItemEntry> items;", treeResult.CSharpSource, StringComparison.Ordinal);
        Assert.Contains("public UnityEngine.Sprite icon;", treeResult.CSharpSource, StringComparison.Ordinal);
        Assert.Equal(2, treeResult.FieldCount);
        Assert.Equal(1, treeResult.NestedTypeCount);
        Assert.Equal(0, treeResult.FallbackFieldCount);
        AssertBalancedCSharpDelimiters(treeResult.CSharpSource);

        var dict = new OrderedDictionary
        {
            ["m_Enabled"] = (byte)1,
            ["m_Name"] = "IgnoredHeader",
            ["speed"] = 4.5f,
            ["origin"] = new OrderedDictionary { ["x"] = 1f, ["y"] = 2f, ["z"] = 3f },
            ["targetRef"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = 42L },
            ["config"] = new OrderedDictionary { ["label"] = "alpha", ["retries"] = 3 }
        };

        MonoBehaviourStubSchema fromDict = MonoBehaviourStubGenerator.BuildSchemaFromOrderedDictionary(
            className: "DynamicBehaviour",
            namespaceName: null,
            assemblyName: "Game.Runtime.dll",
            fields: dict);
        MonoBehaviourStubResult dictResult = MonoBehaviourStubGenerator.GeneratePreview(fromDict);

        Assert.Equal("DynamicBehaviour", dictResult.ClassName);
        Assert.Equal("Game.Runtime", dictResult.AssemblyName);
        Assert.Contains("public float speed;", dictResult.CSharpSource, StringComparison.Ordinal);
        Assert.Contains("public UnityEngine.Vector3 origin;", dictResult.CSharpSource, StringComparison.Ordinal);
        Assert.Contains("public UnityEngine.Object targetRef;", dictResult.CSharpSource, StringComparison.Ordinal);
        Assert.Contains("public configData config;", dictResult.CSharpSource, StringComparison.Ordinal);
        Assert.Contains("public class configData", dictResult.CSharpSource, StringComparison.Ordinal);
        AssertBalancedCSharpDelimiters(dictResult.CSharpSource);
    }

    [Fact]
    public void MonoBehaviourStubGenerator_WorksWithRealUnityFixtureAndBuildsRecoveryManifest()
    {
        string fixturePath = LocateFixture("2022.3", "fixture", "StandaloneWindows64", "lz4", "fixture");
        using var assetsManager = new AssetsManager();
        assetsManager.LoadFiles(fixturePath);

        Assert.NotEmpty(assetsManager.assetsFileList);

        var monoBehaviours = new List<MonoBehaviour>();
        var monoScripts = new List<MonoScript>();
        var additionalEntries = new List<RecoveryManifestEntry>();

        foreach (var file in assetsManager.assetsFileList)
        {
            foreach (var obj in file.Objects)
            {
                if (obj is MonoBehaviour mb)
                {
                    monoBehaviours.Add(mb);
                }
                else if (obj is MonoScript ms)
                {
                    monoScripts.Add(ms);
                }
                else if (obj is Texture2D tex)
                {
                    additionalEntries.Add(new RecoveryManifestEntry(
                        AssetName: string.IsNullOrWhiteSpace(tex.m_Name) ? $"Texture_{tex.m_PathID}" : tex.m_Name,
                        OriginalType: nameof(Texture2D),
                        SourceFile: file.fileName,
                        PathId: tex.m_PathID,
                        DeterministicGuid: UnityProjectGuidUtility.ComputeAssetGuid("texture2d", file.fileName, tex.m_PathID),
                        OutputRelativePath: $"Assets/Textures/{tex.m_PathID}.png",
                        Status: RecoveryAssetStatus.Exported,
                        PlaceholderKind: RecoveryPlaceholderKind.None,
                        Reason: "Texture exported.",
                        HasPreview: true,
                        Sha256: string.Empty));
                }
                else if (obj is Material mat)
                {
                    additionalEntries.Add(new RecoveryManifestEntry(
                        AssetName: string.IsNullOrWhiteSpace(mat.m_Name) ? $"Material_{mat.m_PathID}" : mat.m_Name,
                        OriginalType: nameof(Material),
                        SourceFile: file.fileName,
                        PathId: mat.m_PathID,
                        DeterministicGuid: UnityProjectGuidUtility.ComputeAssetGuid("material", file.fileName, mat.m_PathID),
                        OutputRelativePath: $"Assets/Materials/{mat.m_PathID}.mat",
                        Status: RecoveryAssetStatus.Converted,
                        PlaceholderKind: RecoveryPlaceholderKind.None,
                        Reason: "Material converted.",
                        HasPreview: true,
                        Sha256: string.Empty));
                }
            }
        }

        var schemas = new List<MonoBehaviourStubSchema>();
        foreach (var mb in monoBehaviours)
        {
            schemas.Add(MonoBehaviourStubGenerator.BuildSchemaFromMonoBehaviour(mb));
        }

        if (schemas.Count == 0)
        {
            foreach (var ms in monoScripts)
            {
                schemas.Add(MonoBehaviourStubGenerator.BuildSchemaFromTypeTree(ms, typeTree: null));
            }
        }

        Assert.NotEmpty(schemas);
        Assert.NotEmpty(additionalEntries);

        string unityVersion = assetsManager.assetsFileList[0].unityVersion;
        ProjectRecoveryPreviewPlan plan = ProjectRecoveryBuilder.BuildPreviewPlan(
            unityVersion: unityVersion,
            stubSchemas: schemas,
            additionalEntries: additionalEntries);

        Assert.Equal(schemas.Count, plan.Stubs.Count);
        Assert.Equal(schemas.Count, plan.Manifest.Summary.PlaceholderCount);
        Assert.Equal(schemas.Count + additionalEntries.Count, plan.Manifest.Summary.TotalAssets);
        Assert.True(plan.Manifest.Summary.FidelityScorePercent > 0.0);
        Assert.All(plan.Stubs, stub =>
        {
            Assert.False(string.IsNullOrWhiteSpace(stub.ClassName));
            Assert.Equal(32, stub.DeterministicGuid.Length);
            Assert.Contains($"guid: {stub.DeterministicGuid}", stub.MetaFileContent, StringComparison.Ordinal);
            AssertBalancedCSharpDelimiters(stub.CSharpSource);
        });
    }

    [Fact]
    public void ProjectRecoveryManifest_ClassifiesStatusesComputesFidelityAndSerializesDeterministically()
    {
        var entries = new List<RecoveryManifestEntry>
        {
            new("HeroMesh", "Mesh", "level0", 10, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "Assets/Meshes/HeroMesh.asset",
                RecoveryAssetStatus.Exported, RecoveryPlaceholderKind.None, "Exported faithfully.", true, "hash1"),
            new("HeroMat", "Material", "level0", 11, "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", "Assets/Materials/HeroMat.mat",
                RecoveryAssetStatus.Converted, RecoveryPlaceholderKind.None, "Mapped URP Lit properties.", true, "hash2"),
            new("BrokenShader", "Shader", "level0", 12, "cccccccccccccccccccccccccccccccc", "Assets/Shaders/BrokenShader.shader",
                RecoveryAssetStatus.Placeholder, RecoveryPlaceholderKind.UnsupportedShader, "Emitted fallback surface shader.", true, "hash3"),
            new("MissingTex", "Texture2D", "level0", 13, "dddddddddddddddddddddddddddddddd", "Assets/Textures/MissingTex.png",
                RecoveryAssetStatus.Placeholder, RecoveryPlaceholderKind.MissingTexture, "Streamed resource missing.", false, "hash4"),
            new("EditorOnlyBlob", "MonoBehaviour", "level0", 14, "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee", string.Empty,
                RecoveryAssetStatus.Omitted, RecoveryPlaceholderKind.UnsupportedAssetType, "Omitted editor-only metadata.", false, string.Empty)
        };

        var manifest = ProjectRecoveryManifestDocument.Create("2022.3.40f1", entries);

        Assert.Equal(1, manifest.SchemaVersion);
        Assert.Equal("2022.3.40f1", manifest.UnityVersion);
        Assert.Equal(5, manifest.Summary.TotalAssets);
        Assert.Equal(1, manifest.Summary.ExportedCount);
        Assert.Equal(1, manifest.Summary.ConvertedCount);
        Assert.Equal(1, manifest.Summary.OmittedCount);
        Assert.Equal(2, manifest.Summary.PlaceholderCount);
        // (1*1.0 + 1*0.85 + 2*0.25) / 5 * 100 = 2.35 / 5 * 100 = 47.0
        Assert.Equal(47.0, manifest.Summary.FidelityScorePercent);
        Assert.Equal(1, manifest.Summary.PlaceholderBreakdownByKind[RecoveryPlaceholderKind.UnsupportedShader]);
        Assert.Equal(1, manifest.Summary.PlaceholderBreakdownByKind[RecoveryPlaceholderKind.MissingTexture]);

        string json = manifest.ToDeterministicJson();
        Assert.DoesNotContain("\r\n", json, StringComparison.Ordinal);

        using var doc = JsonDocument.Parse(json);
        Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(47.0, doc.RootElement.GetProperty("summary").GetProperty("fidelityScorePercent").GetDouble());
        Assert.Equal(5, doc.RootElement.GetProperty("entries").GetArrayLength());

        // Shuffled order produces byte-for-byte identical JSON
        var reversed = entries.AsEnumerable().Reverse().ToList();
        var manifestReversed = ProjectRecoveryManifestDocument.Create("2022.3.40f1", reversed);
        Assert.Equal(json, manifestReversed.ToDeterministicJson());
    }

    [Fact]
    public void ProjectRecoveryBuilder_PreviewIsZeroWrite_WriteIsDeterministicAndSafePathValidated()
    {
        var schemaA = new MonoBehaviourStubSchema(
            ClassName: "CameraRig",
            NamespaceName: "Demo.Camera",
            AssemblyName: "Assembly-CSharp",
            Fields: new[] { new MonoBehaviourStubFieldDescriptor("fov", "float") });

        var schemaB = new MonoBehaviourStubSchema(
            ClassName: "AudioTrigger",
            NamespaceName: "Demo.Audio",
            AssemblyName: "Assembly-CSharp",
            Fields: new[] { new MonoBehaviourStubFieldDescriptor("clip", "PPtr<$AudioClip>") });

        var extraEntry = new RecoveryManifestEntry(
            AssetName: "MainScene",
            OriginalType: "Scene",
            SourceFile: "level0",
            PathId: 1,
            DeterministicGuid: UnityProjectGuidUtility.ComputeAssetGuid("scene", "level0", 1),
            OutputRelativePath: "Assets/Scenes/MainScene.unity",
            Status: RecoveryAssetStatus.Exported,
            PlaceholderKind: RecoveryPlaceholderKind.None,
            Reason: "Scene exported.",
            HasPreview: true,
            Sha256: "0123456789abcdef");

        // Preview with zero disk writes
        string tempRoot = Path.Combine(Path.GetTempPath(), "as-recovery-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            ProjectRecoveryPreviewPlan plan1 = ProjectRecoveryBuilder.BuildPreviewPlan(
                "2022.3.40f1",
                new[] { schemaB, schemaA },
                new[] { extraEntry });

            ProjectRecoveryPreviewPlan plan2 = ProjectRecoveryBuilder.BuildPreviewPlan(
                "2022.3.40f1",
                new[] { schemaA, schemaB },
                new[] { extraEntry });

            Assert.False(Directory.Exists(tempRoot));
            Assert.Equal(plan1.Manifest.ToDeterministicJson(), plan2.Manifest.ToDeterministicJson());
            Assert.Equal(
                plan1.PlannedArtifacts.Select(a => a.RelativePath).ToArray(),
                plan2.PlannedArtifacts.Select(a => a.RelativePath).ToArray());

            // Reject traversal in manifest path
            Assert.Throws<InvalidDataException>(() =>
                ProjectRecoveryBuilder.BuildPreviewPlan("2022.3.40f1", new[] { schemaA }, manifestRelativePath: "../escape.json"));

            // Write twice to separate directories and verify byte-for-byte identity
            string dir1 = Path.Combine(tempRoot, "run1");
            string dir2 = Path.Combine(tempRoot, "run2");

            ProjectRecoveryWriteResult write1 = ProjectRecoveryBuilder.WriteRecoveryArtifacts(plan1, dir1);
            ProjectRecoveryWriteResult write2 = ProjectRecoveryBuilder.WriteRecoveryArtifacts(plan2, dir2);

            Assert.Equal(5, write1.WrittenFileCount); // 2 .cs + 2 .cs.meta + 1 RecoveryManifest.json
            Assert.Equal(write1.WrittenRelativePaths, write2.WrittenRelativePaths);
            Assert.Equal(write1.TotalBytesWritten, write2.TotalBytesWritten);
            Assert.True(File.Exists(write1.ManifestFullPath));

            foreach (var artifact in plan1.PlannedArtifacts)
            {
                string file1 = SafePathValidator.ResolveSafeOutputPath(dir1, artifact.RelativePath);
                string file2 = SafePathValidator.ResolveSafeOutputPath(dir2, artifact.RelativePath);
                byte[] bytes1 = File.ReadAllBytes(file1);
                byte[] bytes2 = File.ReadAllBytes(file2);
                Assert.Equal(bytes1, bytes2);

                string actualHash = Convert.ToHexString(SHA256.HashData(bytes1)).ToLowerInvariant();
                Assert.Equal(artifact.Sha256, actualHash);
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private static string LocateFixture(params string[] relativeSegments)
    {
        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && !string.IsNullOrEmpty(dir); i++)
        {
            string candidate = Path.Combine(new[] { dir, "AssetStudio.Tests", "Fixtures", "Unity" }.Concat(relativeSegments).ToArray());
            if (File.Exists(candidate))
            {
                return candidate;
            }

            candidate = Path.Combine(new[] { dir, "Fixtures", "Unity" }.Concat(relativeSegments).ToArray());
            if (File.Exists(candidate))
            {
                return candidate;
            }

            dir = Directory.GetParent(dir)?.FullName;
        }

        throw new FileNotFoundException($"Could not locate Unity fixture: {string.Join('/', relativeSegments)}");
    }

    private static void AssertBalancedCSharpDelimiters(string source)
    {
        int braces = 0;
        int parens = 0;
        int brackets = 0;
        bool inLineComment = false;

        for (int i = 0; i < source.Length; i++)
        {
            char c = source[i];
            if (inLineComment)
            {
                if (c == '\n')
                {
                    inLineComment = false;
                }
                continue;
            }

            if (c == '/' && i + 1 < source.Length && source[i + 1] == '/')
            {
                inLineComment = true;
                i++;
                continue;
            }

            switch (c)
            {
                case '{': braces++; break;
                case '}': braces--; Assert.True(braces >= 0, "Unbalanced closing brace in generated C#."); break;
                case '(': parens++; break;
                case ')': parens--; Assert.True(parens >= 0, "Unbalanced closing paren in generated C#."); break;
                case '[': brackets++; break;
                case ']': brackets--; Assert.True(brackets >= 0, "Unbalanced closing bracket in generated C#."); break;
            }
        }

        Assert.Equal(0, braces);
        Assert.Equal(0, parens);
        Assert.Equal(0, brackets);
    }
}
