#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Indexing;
using Xunit;

namespace AssetStudio.Tests;

public sealed class StructuredInspectorTests
{
    [Fact]
    public void Build_MultiComponentGameObject_ResolvesComponentsCanonicalPathsAndPPtrs()
    {
        var sourceFile = CreateSyntheticSerializedFile("level0", "2022.3.20f1");

        var mat = CreateUninitialized<Material>();
        mat.assetsFile = sourceFile;
        mat.m_PathID = 500;
        mat.type = ClassIDType.Material;
        mat.m_Name = "StandardWallMat";
        sourceFile.AddObject(mat);

        var script = CreateUninitialized<MonoScript>();
        script.assetsFile = sourceFile;
        script.m_PathID = 600;
        script.type = ClassIDType.MonoScript;
        script.m_Name = "DoorController";
        script.m_Namespace = "Gameplay";
        script.m_ClassName = "DoorController";
        script.m_AssemblyName = "Assembly-CSharp.dll";
        sourceFile.AddObject(script);

        var gameObject = CreateUninitialized<GameObject>();
        gameObject.assetsFile = sourceFile;
        gameObject.m_PathID = 100;
        gameObject.type = ClassIDType.GameObject;
        gameObject.byteSize = 312;
        gameObject.m_Name = "MainDoor";
        gameObject.m_IsActive = true;
        gameObject.m_Layer = 8;
        gameObject.m_Tag = 2;

        var transform = CreateUninitialized<Transform>();
        transform.assetsFile = sourceFile;
        transform.m_PathID = 101;
        transform.type = ClassIDType.Transform;
        transform.m_GameObject = new PPtr<GameObject>(0, 100, sourceFile);
        transform.m_LocalPosition = new Vector3(1.5f, 2.25f, -4f);
        transform.m_LocalRotation = new Quaternion(0f, 0f, 0f, 1f);
        transform.m_LocalScale = new Vector3(1f, 1f, 1f);
        transform.m_Father = new PPtr<Transform>(0, 0, sourceFile);
        transform.m_Children = Array.Empty<PPtr<Transform>>();
        sourceFile.AddObject(transform);

        var renderer = CreateUninitialized<MeshRenderer>();
        renderer.assetsFile = sourceFile;
        renderer.m_PathID = 102;
        renderer.type = ClassIDType.MeshRenderer;
        renderer.m_GameObject = new PPtr<GameObject>(0, 100, sourceFile);
        renderer.m_Enabled = true;
        renderer.m_Materials = new[]
        {
            new PPtr<Material>(0, 500, sourceFile),
            new PPtr<Material>(0, 0, sourceFile)
        };
        sourceFile.AddObject(renderer);

        var behaviour = CreateUninitialized<MonoBehaviour>();
        behaviour.assetsFile = sourceFile;
        behaviour.m_PathID = 103;
        behaviour.type = ClassIDType.MonoBehaviour;
        behaviour.m_GameObject = new PPtr<GameObject>(0, 100, sourceFile);
        behaviour.m_Enabled = 1;
        behaviour.m_Script = new PPtr<MonoScript>(0, 600, sourceFile);
        behaviour.m_Name = string.Empty;
        sourceFile.AddObject(behaviour);

        gameObject.m_Components = new[]
        {
            new PPtr<Component>(0, 101, sourceFile),
            new PPtr<Component>(0, 102, sourceFile),
            new PPtr<Component>(0, 103, sourceFile),
            new PPtr<Component>(0, 9999, sourceFile)
        };
        sourceFile.AddObject(gameObject);

        var doc = StructuredInspectorService.Build(
            gameObject,
            container: "assets/prefabs/maindoor.prefab");

        Assert.Equal("MainDoor", doc.ObjectName);
        Assert.Equal("GameObject", doc.ClassName);
        Assert.Equal((int)ClassIDType.GameObject, doc.ClassId);
        Assert.Equal("level0", doc.SerializedFileName);
        Assert.Equal(100, doc.PathId);
        Assert.Equal("level0#100", doc.AssetIdentity);
        Assert.Equal(312, doc.ByteSize);
        Assert.Equal("assets/prefabs/maindoor.prefab", doc.Container);
        Assert.Equal("2022.3.20f1", doc.UnityVersion);
        Assert.True(doc.IsMultiComponent);
        Assert.Equal(4, doc.TotalComponentCount);
        Assert.True(doc.TotalPPtrCount >= 6);

        var componentSections = doc.Roots.Where(n => n.IsComponentHeader).ToList();
        Assert.Equal(4, componentSections.Count);
        Assert.Equal("Components[0]: Transform", componentSections[0].DisplayName);
        Assert.Equal("Components[0]", componentSections[0].CanonicalFieldPath);
        Assert.Equal("Components[1]: MeshRenderer", componentSections[1].DisplayName);
        Assert.Equal("Components[2]: MonoBehaviour (Gameplay.DoorController)", componentSections[2].DisplayName);
        Assert.True(componentSections[3].IsPPtr);
        Assert.True(componentSections[3].IsPPtrUnresolved);

        var posX = FindNodeByPath(doc.Roots, "Components[0].m_LocalPosition.x");
        Assert.NotNull(posX);
        Assert.Equal("float", posX!.TypeName);
        Assert.Equal("1.5", posX.ValueText);

        var mat0 = FindNodeByPath(doc.Roots, "Components[1].m_Materials[0]");
        Assert.NotNull(mat0);
        Assert.True(mat0!.IsPPtr);
        Assert.False(mat0.IsPPtrNull);
        Assert.False(mat0.IsPPtrUnresolved);
        Assert.True(mat0.IsPPtrNavigable);
        Assert.Equal(500, mat0.PPtrPathId);
        Assert.Equal("level0", mat0.PPtrTargetFileName);
        Assert.Contains("StandardWallMat", mat0.PPtrTargetLabel);

        var mat1 = FindNodeByPath(doc.Roots, "Components[1].m_Materials[1]");
        Assert.NotNull(mat1);
        Assert.True(mat1!.IsPPtr);
        Assert.True(mat1.IsPPtrNull);
        Assert.False(mat1.IsPPtrNavigable);

        var scriptField = FindNodeByPath(doc.Roots, "Components[2].m_Script");
        Assert.NotNull(scriptField);
        Assert.True(scriptField!.IsPPtrNavigable);
        Assert.Equal(600, scriptField.PPtrPathId);
    }

    [Fact]
    public void Build_SingleAssetWithoutTypeTree_EmitsCoreMetadataFallbackWithoutInventingFields()
    {
        var bytes = SyntheticSerializedFile.BuildTextAssets(
            new[] { (PathId: 42L, Name: "ConfigTable", Script: "key=value") },
            out _);

        using var ms = new MemoryStream(bytes, writable: false);
        var manager = new AssetsManager();
        var fileReader = new FileReader("unit_bundle.assets", ms);
        var sf = new SerializedFile(fileReader, manager);

        var objInfo = sf.m_Objects.Single();
        var reader = new ObjectReader(sf.reader, sf, objInfo);
        var textAsset = new TextAsset(reader);

        var doc = StructuredInspectorService.Build(textAsset, container: "assets/data/config.txt");

        Assert.False(doc.IsMultiComponent);
        Assert.True(doc.UsedMetadataFallback);
        Assert.Equal("ConfigTable", doc.ObjectName);
        Assert.Equal("TextAsset", doc.ClassName);
        Assert.Equal(42, doc.PathId);
        Assert.Equal("unit_bundle.assets#42", doc.AssetIdentity);
        Assert.Equal("2022.3.20f1", doc.UnityVersion);
        Assert.Equal(Path.GetFullPath("unit_bundle.assets"), doc.SourceFilePath);
        var expectedPayloadSha256 =
            Convert.ToHexString(SHA256.HashData(textAsset.GetRawData())).ToLowerInvariant();
        Assert.Equal(expectedPayloadSha256, doc.PayloadSha256);
        Assert.True(doc.HasPayloadSha256);

        var nameNode = FindNodeByPath(doc.Roots, "m_Name");
        Assert.NotNull(nameNode);
        Assert.Equal("ConfigTable", StructuredInspectorService.FormatCopyPropertyValue(nameNode));

        var scriptNode = FindNodeByPath(doc.Roots, "m_Script");
        Assert.NotNull(scriptNode);
        Assert.Equal("byte[]", scriptNode!.TypeName);
        Assert.StartsWith("byte[9]", scriptNode.ValueText, StringComparison.Ordinal);
        Assert.Equal(2, doc.Roots.Count);
    }

    [Fact]
    public void BuildFromFields_HandlesNestedStructsArraysPPtrStatesAndSafetyCaps()
    {
        var fields = new OrderedDictionary
        {
            ["m_Title"] = "Inventory Table",
            ["m_IsActive"] = true,
            ["m_LocalPosition"] = new OrderedDictionary
            {
                ["x"] = 3.5f,
                ["y"] = 4.0f,
                ["z"] = -1.25f
            },
            ["m_Items"] = new List<object>
            {
                new OrderedDictionary
                {
                    ["name"] = "HealthPotion",
                    ["count"] = 5,
                    ["icon"] = new OrderedDictionary { ["m_FileID"] = 1, ["m_PathID"] = 777L },
                    ["missingRef"] = new OrderedDictionary { ["m_FileID"] = 2, ["m_PathID"] = 888L },
                    ["emptyRef"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = 0L }
                }
            },
            ["m_Attributes"] = new List<KeyValuePair<object, object>>
            {
                new("rarity", "epic")
            }
        };

        var doc = StructuredInspectorService.BuildFromFields(
            fields,
            metadata: new StructuredInspectorMetadata
            {
                ObjectName = "ItemDatabase",
                ClassName = "MonoBehaviour",
                ClassType = ClassIDType.MonoBehaviour,
                SerializedFileName = "sharedassets0.assets",
                PathId = 9001,
                ByteSize = 2048
            },
            pptrResolver: (fileId, pathId) =>
            {
                if (fileId == 1 && pathId == 777)
                {
                    return new AssetReferenceItem
                    {
                        AssetUniqueId = "resources.assets#777",
                        Name = "PotionIcon",
                        AssetType = ClassIDType.Sprite,
                        TypeName = "Sprite",
                        PathId = 777,
                        SerializedFileName = "resources.assets"
                    };
                }

                return null;
            });

        Assert.False(doc.WasTruncated);
        Assert.Equal(3, doc.TotalPPtrCount);

        var posNode = FindNodeByPath(doc.Roots, "m_LocalPosition");
        Assert.NotNull(posNode);
        Assert.Equal("Vector3", posNode!.TypeName);
        Assert.Equal("(3.5, 4, -1.25)", posNode.ValueText);

        var posX = FindNodeByPath(doc.Roots, "m_LocalPosition.x");
        Assert.NotNull(posX);
        Assert.Equal("3.5", posX!.ValueText);

        var validIcon = FindNodeByPath(doc.Roots, "m_Items[0].icon");
        Assert.NotNull(validIcon);
        Assert.True(validIcon!.IsPPtr);
        Assert.True(validIcon.IsPPtrNavigable);
        Assert.False(validIcon.IsPPtrNull);
        Assert.False(validIcon.IsPPtrUnresolved);
        Assert.Equal("resources.assets#777", validIcon.PPtrIdentity);

        var unresolvedRef = FindNodeByPath(doc.Roots, "m_Items[0].missingRef");
        Assert.NotNull(unresolvedRef);
        Assert.True(unresolvedRef!.IsPPtr);
        Assert.False(unresolvedRef.IsPPtrNull);
        Assert.True(unresolvedRef.IsPPtrUnresolved);
        Assert.False(unresolvedRef.IsPPtrNavigable);

        var nullRef = FindNodeByPath(doc.Roots, "m_Items[0].emptyRef");
        Assert.NotNull(nullRef);
        Assert.True(nullRef!.IsPPtr);
        Assert.True(nullRef.IsPPtrNull);
        Assert.False(nullRef.IsPPtrUnresolved);
        Assert.False(nullRef.IsPPtrNavigable);

        var pairKey = FindNodeByPath(doc.Roots, "m_Attributes[0].Key");
        Assert.NotNull(pairKey);
        Assert.Equal("rarity", StructuredInspectorService.FormatCopyPropertyValue(pairKey));

        // Depth cap safeguard without stack overflow.
        var deepRoot = new OrderedDictionary();
        var cursor = deepRoot;
        for (var i = 0; i < 40; i++)
        {
            var next = new OrderedDictionary();
            cursor[$"level_{i}"] = next;
            cursor = next;
        }
        cursor["leaf"] = 123;

        var deepDoc = StructuredInspectorService.BuildFromFields(
            deepRoot,
            options: new StructuredInspectorBuildOptions { MaxDepth = 6, MaxTotalNodes = 10_000 });
        Assert.True(deepDoc.WasTruncated);
        Assert.Contains("depth limit", deepDoc.TruncationNotice, StringComparison.OrdinalIgnoreCase);

        // Node budget safeguard.
        var wideDict = new OrderedDictionary();
        for (var i = 0; i < 200; i++)
        {
            wideDict[$"field_{i}"] = i;
        }

        var cappedDoc = StructuredInspectorService.BuildFromFields(
            wideDict,
            options: new StructuredInspectorBuildOptions { MaxDepth = 24, MaxTotalNodes = 25 });
        Assert.True(cappedDoc.WasTruncated);
        Assert.Contains("node budget", cappedDoc.TruncationNotice, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(cappedDoc.Roots, n => n.IsTruncationNotice);

        // Circular dictionary safeguard.
        var cyclic = new OrderedDictionary();
        cyclic["self"] = cyclic;
        var cyclicDoc = StructuredInspectorService.BuildFromFields(cyclic);
        Assert.True(cyclicDoc.WasTruncated);
        Assert.Contains("circular", cyclicDoc.TruncationNotice, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FilterTree_MatchesNamePathTypeValueAndPPtrsOnlyWhilePreservingAncestors()
    {
        var doc = CreateSampleInventoryDocument();

        // 1) Text / path match preserves ancestor chain (m_Items -> [0] -> name).
        var byPath = StructuredInspectorService.FilterTree(doc.Roots, "m_Items[0].name", onlyPPtrs: false);
        Assert.Equal(1, byPath.MatchCount);
        Assert.Single(byPath.Roots);
        Assert.Equal("m_Items", byPath.Roots[0].DisplayName);
        Assert.Single(byPath.Roots[0].Children);
        Assert.Single(byPath.Roots[0].Children[0].Children);
        Assert.Equal("name", byPath.Roots[0].Children[0].Children[0].DisplayName);

        // 2) Type match ("float") finds scalar floats under nested struct.
        var byType = StructuredInspectorService.FilterTree(doc.Roots, "float", onlyPPtrs: false);
        Assert.Equal(2, byType.MatchCount);
        Assert.NotNull(FindNodeByPath(byType.Roots, "m_Bounds.x"));
        Assert.NotNull(FindNodeByPath(byType.Roots, "m_Bounds.y"));

        // 3) Value match ("ShieldSprite").
        var byValue = StructuredInspectorService.FilterTree(doc.Roots, "ShieldSprite", onlyPPtrs: false);
        Assert.Equal(1, byValue.MatchCount);
        Assert.NotNull(FindNodeByPath(byValue.Roots, "m_Items[1].icon"));

        // 4) PPtrs only filter drops non-PPtr leaves and keeps ancestor containers for PPtrs.
        var onlyPPtrs = StructuredInspectorService.FilterTree(doc.Roots, query: null, onlyPPtrs: true);
        Assert.Equal(2, onlyPPtrs.MatchCount);
        Assert.Null(FindNodeByPath(onlyPPtrs.Roots, "m_Bounds"));
        Assert.Null(FindNodeByPath(onlyPPtrs.Roots, "m_Items[0].name"));
        Assert.NotNull(FindNodeByPath(onlyPPtrs.Roots, "m_Items[0].icon"));
        Assert.NotNull(FindNodeByPath(onlyPPtrs.Roots, "m_Items[1].icon"));

        // 5) Combined PPtrs only + query.
        var combined = StructuredInspectorService.FilterTree(doc.Roots, "Sword", onlyPPtrs: true);
        Assert.Equal(1, combined.MatchCount);
        Assert.NotNull(FindNodeByPath(combined.Roots, "m_Items[0].icon"));
        Assert.Null(FindNodeByPath(combined.Roots, "m_Items[1].icon"));
    }

    [Fact]
    public void CopyFormatters_JsonExportAndRfc4180CsvExport_ProduceAccuratePayloads()
    {
        var fields = new OrderedDictionary
        {
            ["m_Description"] = "Line 1, with \"quotes\"\nLine 2",
            ["m_Enabled"] = true,
            ["m_Weight"] = 12.5f,
            ["m_BadFloat"] = float.NaN,
            ["m_NullField"] = null,
            ["m_Icon"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = 321L },
            ["m_Missing"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = 0L },
            ["m_Tags"] = new List<object> { "quest", "special,item" }
        };

        var doc = StructuredInspectorService.BuildFromFields(
            fields,
            metadata: new StructuredInspectorMetadata
            {
                ObjectName = "QuestItem",
                ClassName = "MonoBehaviour",
                ClassType = ClassIDType.MonoBehaviour,
                SerializedFileName = "sharedassets1.assets",
                PathId = 555,
                ByteSize = 1024,
                Container = "assets/items/questitem.asset"
            },
            pptrResolver: (fileId, pathId) => pathId == 321
                ? new AssetReferenceItem
                {
                    AssetUniqueId = "sharedassets1.assets#321",
                    Name = "QuestIcon",
                    AssetType = ClassIDType.Sprite,
                    TypeName = "Sprite",
                    PathId = 321,
                    SerializedFileName = "sharedassets1.assets"
                }
                : null);

        var descNode = FindNodeByPath(doc.Roots, "m_Description");
        var iconNode = FindNodeByPath(doc.Roots, "m_Icon");
        var nullPPtrNode = FindNodeByPath(doc.Roots, "m_Missing");

        Assert.Equal("sharedassets1.assets#555", StructuredInspectorService.FormatCopyIdentity(doc));
        Assert.Equal("m_Description", StructuredInspectorService.FormatCopyPropertyPath(descNode));
        Assert.Equal("Line 1, with \"quotes\"\nLine 2", StructuredInspectorService.FormatCopyPropertyValue(descNode));
        Assert.Equal("m_Icon", StructuredInspectorService.FormatCopyPropertyPath(iconNode));
        Assert.Equal("sharedassets1.assets#321 (QuestIcon)", StructuredInspectorService.FormatCopyPropertyValue(iconNode));
        Assert.Equal("m_Icon = sharedassets1.assets#321 (QuestIcon)", StructuredInspectorService.FormatCopyPathAndValue(iconNode));
        Assert.Equal("None (null)", StructuredInspectorService.FormatCopyPropertyValue(nullPPtrNode));

        // JSON export round-trip parseability & preserved JSON types.
        var json = StructuredInspectorService.ExportJson(doc);
        using var parsed = JsonDocument.Parse(json);
        var root = parsed.RootElement;
        Assert.Equal("QuestItem", root.GetProperty("objectName").GetString());
        Assert.Equal("sharedassets1.assets#555", root.GetProperty("assetIdentity").GetString());
        Assert.Equal(string.Empty, root.GetProperty("sourceFilePath").GetString());
        Assert.Equal(string.Empty, root.GetProperty("payloadSha256").GetString());
        var fieldsEl = root.GetProperty("fields");
        Assert.True(fieldsEl.GetProperty("m_Enabled").GetBoolean());
        Assert.Equal(12.5, fieldsEl.GetProperty("m_Weight").GetDouble(), precision: 4);
        Assert.Equal(JsonValueKind.Null, fieldsEl.GetProperty("m_NullField").ValueKind);
        Assert.Equal("NaN", fieldsEl.GetProperty("m_BadFloat").GetString());
        var iconEl = fieldsEl.GetProperty("m_Icon");
        Assert.True(iconEl.GetProperty("$pptr").GetBoolean());
        Assert.Equal(321, iconEl.GetProperty("pathId").GetInt64());
        Assert.Equal("sharedassets1.assets#321", iconEl.GetProperty("identity").GetString());
        var tagsEl = fieldsEl.GetProperty("m_Tags");
        Assert.Equal(JsonValueKind.Array, tagsEl.ValueKind);
        Assert.Equal("special,item", tagsEl[1].GetString());

        // CSV export header, CRLF rows, and strict RFC-4180 escaping.
        var csv = StructuredInspectorService.ExportFlatCsv(doc);
        Assert.StartsWith("FieldPath,Type,Value,PPtrTarget,PPtrIdentity\r\n", csv, StringComparison.Ordinal);

        var rows = ParseRfc4180Csv(csv);
        Assert.Equal(new[] { "FieldPath", "Type", "Value", "PPtrTarget", "PPtrIdentity" }, rows[0]);

        var descRow = rows.Single(r => r[0] == "m_Description");
        Assert.Equal("string", descRow[1]);
        Assert.Equal("Line 1, with \"quotes\"\nLine 2", descRow[2]);

        var iconRow = rows.Single(r => r[0] == "m_Icon");
        Assert.Equal("PPtr", iconRow[1]);
        Assert.Equal("sharedassets1.assets#321 (QuestIcon)", iconRow[2]);
        Assert.Equal("[Sprite] QuestIcon", iconRow[3]);
        Assert.Equal("sharedassets1.assets#321", iconRow[4]);

        var tagRow = rows.Single(r => r[0] == "m_Tags[1]");
        Assert.Equal("special,item", tagRow[2]);
    }

    [Fact]
    public async Task ViewModel_LiveFilteringSelectionCopyExportAndPPtrNavigationWorkEndToEnd()
    {
        var doc = CreateSampleInventoryDocument();
        var copiedPayloads = new List<string>();
        var navigatedNodes = new List<StructuredInspectorNode>();
        var tempDir = Path.Combine(Path.GetTempPath(), "AssetStudio_StructuredInspectorTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            string? nextSavePath = null;
            using var vm = new StructuredInspectorViewModel(
                document: doc,
                navigateToPPtrAsync: node =>
                {
                    navigatedNodes.Add(node);
                    return Task.CompletedTask;
                },
                copyTextAsync: text =>
                {
                    copiedPayloads.Add(text);
                    return Task.FromResult(true);
                },
                pickSaveFileAsync: (_, _, _, _) => Task.FromResult(nextSavePath));

            Assert.Equal("InventoryConfig", vm.ObjectName);
            Assert.Equal("sharedassets0.assets#404", vm.AssetIdentity);
            Assert.True(vm.HasVisibleNodes);
            Assert.NotNull(vm.SelectedNode);

            // Copy identity.
            await vm.CopyIdentityCommand.ExecuteAsync();
            Assert.Equal("sharedassets0.assets#404", copiedPayloads.Last());

            // Expand / Collapse all.
            vm.CollapseAllCommand.Execute();
            Assert.All(vm.VisibleRoots.Where(n => n.HasChildren), n => Assert.False(n.IsExpanded));
            vm.ExpandAllCommand.Execute();
            Assert.All(vm.VisibleRoots.Where(n => n.HasChildren), n => Assert.True(n.IsExpanded));

            // Live filter to PPtrs only + query.
            vm.OnlyPPtrs = true;
            Assert.Equal(2, vm.MatchCount);
            vm.SearchQuery = "SwordSprite";
            Assert.Equal(1, vm.MatchCount);
            Assert.Contains("1 match", vm.MatchCounterText, StringComparison.OrdinalIgnoreCase);

            var swordIconVm = FindVmByPath(vm.VisibleRoots, "m_Items[0].icon");
            Assert.NotNull(swordIconVm);
            vm.SelectedNode = swordIconVm;

            Assert.Equal("m_Items[0].icon", vm.SelectedFieldPath);
            Assert.True(vm.SelectedIsPPtr);
            Assert.True(vm.CanNavigateSelectedPPtr);
            Assert.True(vm.NavigateSelectedPPtrCommand.CanExecute());

            // Copy field path, value, and path = value.
            await vm.CopyFieldPathCommand.ExecuteAsync();
            Assert.Equal("m_Items[0].icon", copiedPayloads.Last());

            await vm.CopyFieldValueCommand.ExecuteAsync();
            Assert.Equal("sprites.assets#1001 (SwordSprite)", copiedPayloads.Last());

            await vm.CopyPathAndValueCommand.ExecuteAsync();
            Assert.Equal("m_Items[0].icon = sprites.assets#1001 (SwordSprite)", copiedPayloads.Last());

            // Navigate via selected command AND via inline node command.
            await vm.NavigateSelectedPPtrCommand.ExecuteAsync();
            Assert.Single(navigatedNodes);
            Assert.Equal(1001, navigatedNodes[0].PPtrPathId);

            await vm.NavigateNodePPtrCommand.ExecuteAsync(swordIconVm);
            Assert.Equal(2, navigatedNodes.Count);

            // Non-navigable search clears to empty state, then ClearFilter restores full tree.
            vm.SearchQuery = "no_such_field_xyz";
            Assert.True(vm.HasNoVisibleNodes);
            Assert.Null(vm.SelectedNode);
            Assert.False(vm.NavigateSelectedPPtrCommand.CanExecute());

            vm.ClearFilterCommand.Execute();
            Assert.Equal(string.Empty, vm.SearchQuery);
            Assert.False(vm.OnlyPPtrs);
            Assert.True(vm.HasVisibleNodes);

            // Selecting scalar node disables NavigateSelectedPPtrCommand.
            var xNodeVm = FindVmByPath(vm.VisibleRoots, "m_Bounds.x");
            Assert.NotNull(xNodeVm);
            vm.SelectedNode = xNodeVm;
            Assert.False(vm.CanNavigateSelectedPPtr);
            Assert.False(vm.NavigateSelectedPPtrCommand.CanExecute());

            // Export JSON and CSV through commands.
            nextSavePath = Path.Combine(tempDir, vm.BuildSuggestedExportFileName(".json"));
            await vm.ExportJsonCommand.ExecuteAsync();
            Assert.True(File.Exists(nextSavePath));
            using (var jsonDoc = JsonDocument.Parse(await File.ReadAllTextAsync(nextSavePath)))
            {
                Assert.Equal("InventoryConfig", jsonDoc.RootElement.GetProperty("objectName").GetString());
            }

            nextSavePath = Path.Combine(tempDir, vm.BuildSuggestedExportFileName(".csv"));
            await vm.ExportCsvCommand.ExecuteAsync();
            Assert.True(File.Exists(nextSavePath));
            var csvText = await File.ReadAllTextAsync(nextSavePath);
            Assert.StartsWith("FieldPath,Type,Value,PPtrTarget,PPtrIdentity\r\n", csvText, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static StructuredInspectorDocument CreateSampleInventoryDocument()
    {
        var fields = new OrderedDictionary
        {
            ["m_Bounds"] = new OrderedDictionary
            {
                ["x"] = 10.5f,
                ["y"] = 20.25f
            },
            ["m_Items"] = new List<object>
            {
                new OrderedDictionary
                {
                    ["name"] = "Iron Sword",
                    ["damage"] = 42,
                    ["icon"] = new OrderedDictionary { ["m_FileID"] = 1, ["m_PathID"] = 1001L }
                },
                new OrderedDictionary
                {
                    ["name"] = "Oak Shield",
                    ["armor"] = 18,
                    ["icon"] = new OrderedDictionary { ["m_FileID"] = 1, ["m_PathID"] = 1002L }
                }
            }
        };

        return StructuredInspectorService.BuildFromFields(
            fields,
            metadata: new StructuredInspectorMetadata
            {
                ObjectName = "InventoryConfig",
                ClassName = "MonoBehaviour",
                ClassType = ClassIDType.MonoBehaviour,
                SerializedFileName = "sharedassets0.assets",
                PathId = 404,
                ByteSize = 512,
                Container = "assets/configs/inventory.asset",
                UnityVersion = "2022.3.20f1"
            },
            pptrResolver: (_, pathId) => pathId switch
            {
                1001 => new AssetReferenceItem
                {
                    AssetUniqueId = "sprites.assets#1001",
                    Name = "SwordSprite",
                    AssetType = ClassIDType.Sprite,
                    TypeName = "Sprite",
                    PathId = 1001,
                    SerializedFileName = "sprites.assets"
                },
                1002 => new AssetReferenceItem
                {
                    AssetUniqueId = "sprites.assets#1002",
                    Name = "ShieldSprite",
                    AssetType = ClassIDType.Sprite,
                    TypeName = "Sprite",
                    PathId = 1002,
                    SerializedFileName = "sprites.assets"
                },
                _ => null
            });
    }

    private static SerializedFile CreateSyntheticSerializedFile(string fileName, string unityVersion)
    {
        var bytes = SyntheticSerializedFile.BuildTextAssets(Array.Empty<(long, string, string)>(), out _);
        var ms = new MemoryStream(bytes, writable: false);
        var manager = new AssetsManager();
        var fileReader = new FileReader(fileName, ms);
        var sf = new SerializedFile(fileReader, manager)
        {
            fileName = fileName,
            fullName = fileName,
            unityVersion = unityVersion
        };
        return sf;
    }

    private static T CreateUninitialized<T>() where T : class
    {
        return (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    }

    private static StructuredInspectorNode? FindNodeByPath(IReadOnlyList<StructuredInspectorNode> roots, string path)
    {
        var stack = new Stack<StructuredInspectorNode>(roots);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (string.Equals(current.CanonicalFieldPath, path, StringComparison.Ordinal))
            {
                return current;
            }

            for (var i = current.Children.Count - 1; i >= 0; i--)
            {
                stack.Push(current.Children[i]);
            }
        }

        return null;
    }

    private static StructuredInspectorNodeViewModel? FindVmByPath(
        IReadOnlyList<StructuredInspectorNodeViewModel> roots,
        string path)
    {
        var stack = new Stack<StructuredInspectorNodeViewModel>(roots);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (string.Equals(current.CanonicalFieldPath, path, StringComparison.Ordinal))
            {
                return current;
            }

            for (var i = current.Children.Count - 1; i >= 0; i--)
            {
                stack.Push(current.Children[i]);
            }
        }

        return null;
    }

    private static List<string[]> ParseRfc4180Csv(string csv)
    {
        var rows = new List<string[]>();
        var currentRow = new List<string>();
        var currentField = new System.Text.StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < csv.Length; i++)
        {
            var c = csv[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < csv.Length && csv[i + 1] == '"')
                    {
                        currentField.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    currentField.Append(c);
                }
            }
            else
            {
                if (c == '"')
                {
                    inQuotes = true;
                }
                else if (c == ',')
                {
                    currentRow.Add(currentField.ToString());
                    currentField.Clear();
                }
                else if (c == '\r' && i + 1 < csv.Length && csv[i + 1] == '\n')
                {
                    currentRow.Add(currentField.ToString());
                    currentField.Clear();
                    rows.Add(currentRow.ToArray());
                    currentRow.Clear();
                    i++;
                }
                else if (c == '\n')
                {
                    currentRow.Add(currentField.ToString());
                    currentField.Clear();
                    rows.Add(currentRow.ToArray());
                    currentRow.Clear();
                }
                else
                {
                    currentField.Append(c);
                }
            }
        }

        if (currentField.Length > 0 || currentRow.Count > 0)
        {
            currentRow.Add(currentField.ToString());
            rows.Add(currentRow.ToArray());
        }

        return rows;
    }

    [Fact]
    public void GameObjectInspectorService_DoesNotArtificiallyCapRendererMaterials_AndExposesLinkedMaterials()
    {
        var sourceFile = CreateSyntheticSerializedFile("level_many_mats", "6000.0.1f1");
        const int totalMaterials = 40;
        var matPtrs = new PPtr<Material>[totalMaterials];
        for (int i = 0; i < totalMaterials; i++)
        {
            var mat = CreateUninitialized<Material>();
            mat.assetsFile = sourceFile;
            mat.m_PathID = 5000 + i;
            mat.type = ClassIDType.Material;
            mat.m_Name = $"Mat_{i:00}";
            sourceFile.AddObject(mat);
            matPtrs[i] = new PPtr<Material>(0, mat.m_PathID, sourceFile);
        }

        var go = CreateUninitialized<GameObject>();
        go.assetsFile = sourceFile;
        go.m_PathID = 100;
        go.type = ClassIDType.GameObject;
        go.m_Name = "MultiMatMesh";
        go.m_IsActive = true;

        var renderer = CreateUninitialized<MeshRenderer>();
        renderer.assetsFile = sourceFile;
        renderer.m_PathID = 101;
        renderer.type = ClassIDType.MeshRenderer;
        renderer.m_GameObject = new PPtr<GameObject>(0, 100, sourceFile);
        renderer.m_Enabled = true;
        renderer.m_Materials = matPtrs;
        sourceFile.AddObject(renderer);

        go.m_Components = new[] { new PPtr<Component>(0, 101, sourceFile) };
        sourceFile.AddObject(go);

        var snapshot = GameObjectInspectorService.BuildFromGameObject(go);
        Assert.Equal(totalMaterials, snapshot.LinkedMaterials.Count);
        Assert.Single(snapshot.Components);
        Assert.Equal(totalMaterials, snapshot.Components[0].LinkedAssets.Count);
        Assert.Equal("6000.0.1f1", snapshot.UnityVersion);
    }

    [Fact]
    public void UnifiedInspector_OnlyEditableFilterAndJsonExport_PreservesProvenanceAndOriginMetadata()
    {
        var doc = new StructuredInspectorDocument
        {
            ObjectName = "ConfigAsset",
            ClassName = "MonoBehaviour",
            ClassId = (int)ClassIDType.MonoBehaviour,
            ClassType = ClassIDType.MonoBehaviour,
            SerializedFileName = "sharedassets0.assets",
            SourceFilePath = "/assets/sharedassets0.assets",
            PathId = 42,
            AssetIdentity = "sharedassets0.assets#42",
            UniqueId = "sharedassets0.assets#42",
            UnityVersion = "6000.5.0f1",
            SourceOrigin = StructuredInspectorSourceOrigin.ReferenceGraph,
            HierarchyPath = "Root / ConfigAsset",
            EditSupportLevel = AssetStudio.Editing.EditSupportLevel.Supported,
            EditableFieldCount = 1,
            TotalFieldCount = 2,
            Roots = new[]
            {
                new StructuredInspectorNode
                {
                    DisplayName = "speed",
                    CanonicalFieldPath = "speed",
                    EditableFieldPath = "speed",
                    TypeName = "float",
                    ValueText = "3.5",
                    RawValue = 3.5f,
                    IsEditableField = true,
                    EditContractKind = AssetStudio.Editing.StructuredContractKind.Primitive,
                    EditValueText = "3.5"
                },
                new StructuredInspectorNode
                {
                    DisplayName = "managedList",
                    CanonicalFieldPath = "managedList",
                    EditableFieldPath = "managedList",
                    TypeName = "Array",
                    ValueText = "[1 item]",
                    IsEditableField = false,
                    ReadOnlyReason = "[MANAGED_REFERENCE_UNSUPPORTED] Polymorphic managed reference cannot be edited."
                }
            }
        };

        using var vm = new StructuredInspectorViewModel(doc);
        Assert.Equal("Origin: Reference Graph", vm.SourceOriginText);
        Assert.Equal("Root / ConfigAsset", vm.HierarchyPath);
        Assert.Equal(2, vm.VisibleRoots.Count);

        vm.OnlyEditableFields = true;
        Assert.Single(vm.VisibleRoots);
        Assert.Equal("speed", vm.VisibleRoots[0].DisplayName);

        string json = StructuredInspectorService.ExportJson(doc);
        using var parsed = JsonDocument.Parse(json);
        Assert.Equal("ReferenceGraph", parsed.RootElement.GetProperty("sourceOrigin").GetString());
        Assert.Equal("Root / ConfigAsset", parsed.RootElement.GetProperty("hierarchyPath").GetString());
        Assert.Equal("Supported", parsed.RootElement.GetProperty("editSupportLevel").GetString());
        Assert.Equal(1, parsed.RootElement.GetProperty("editableFieldCount").GetInt32());
    }
}
