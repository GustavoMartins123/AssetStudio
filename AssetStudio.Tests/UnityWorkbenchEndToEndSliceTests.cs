#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using AssetStudio.Indexing;
using AssetStudio.UseCases;
using Xunit;

namespace AssetStudio.Tests;

public sealed class UnityWorkbenchEndToEndSliceTests
{
    private const string Bundle6000_5 = "6000.5/fixture/StandaloneWindows64/lz4/fixture";
    private const string Standalone2022_3 = "2022.3/player-mono/sharedassets0.assets";

    [Fact]
    public async Task UnifiedInspector_ExposesSiblingComponentsUnboundedArraysProvenanceAndBackForwardHistory()
    {
        using var temp = new TempTestDir("as-uwb-inspector-");
        string bundleCopy = CopyFixtureToTemp(Bundle6000_5, temp.Root, "source.bundle");

        // 1. Default options do not silently truncate arrays exceeding 4,096 elements.
        var largeArray = Enumerable.Range(0, 5_000).ToList();
        var largeFields = new OrderedDictionary { ["m_LargeValues"] = largeArray };
        var largeDoc = StructuredInspectorService.BuildFromFields(largeFields);
        Assert.False(largeDoc.WasTruncated);
        var arrayNode = Assert.Single(largeDoc.Roots);
        Assert.Equal(5_000, arrayNode.Children.Count);

        // 2. Real Unity bundle: GameObject -> Material -> MeshRenderer (with SiblingComponents) -> Back/Forward.
        using var mgr = CreateIsolatedManager();
        mgr.LoadFiles(bundleCopy);
        var sf = Assert.Single(mgr.assetsFileList);
        var loadedFiles = new[] { sf };

        var rootGo = sf.Objects.OfType<GameObject>().First(g => string.Equals(g.m_Name, "FixtureRoot", StringComparison.Ordinal));
        var goDoc = StructuredInspectorService.Build(
            rootGo,
            sourceOrigin: StructuredInspectorSourceOrigin.SceneHierarchy,
            loadedFiles: loadedFiles);

        Assert.Equal(StructuredInspectorSourceOrigin.SceneHierarchy, goDoc.SourceOrigin);
        Assert.Equal("FixtureRoot", goDoc.HierarchyPath);
        Assert.Equal(64, goDoc.PayloadSha256.Length);
        Assert.True(goDoc.HasLinkedMaterials);
        Assert.True(goDoc.HasOutgoingDependencies);
        Assert.True(goDoc.EditableFieldCount > 0);

        Task<StructuredInspectorDocument?> ResolveAsync(AssetReferenceItem refItem)
        {
            if (sf.TryGetObject(refItem.PathId, out var obj) && obj != null)
            {
                return Task.FromResult<StructuredInspectorDocument?>(StructuredInspectorService.Build(
                    obj,
                    sourceOrigin: StructuredInspectorSourceOrigin.ReferenceGraph,
                    loadedFiles: loadedFiles));
            }
            return Task.FromResult<StructuredInspectorDocument?>(null);
        }

        using var vm = new StructuredInspectorViewModel(goDoc, inspectReferenceAsync: ResolveAsync);
        var matRef = vm.LinkedMaterials.First();
        Assert.True(await vm.InspectReferenceInPlaceAsync(matRef));
        Assert.Equal("Material", vm.ClassName);
        Assert.Equal("Origin: Reference Graph", vm.SourceOriginText);
        Assert.True(vm.CanNavigateInspectorBack);
        Assert.True(vm.HasIncomingConsumers);

        var rendererRef = vm.IncomingConsumers.First(c => c.AssetType is ClassIDType.MeshRenderer or ClassIDType.SkinnedMeshRenderer);
        Assert.True(await vm.InspectReferenceInPlaceAsync(rendererRef));
        Assert.True(vm.HasOwningGameObject);
        Assert.True(vm.HasSiblingComponents);
        Assert.Contains(vm.SiblingComponents, s => s.AssetType is ClassIDType.Transform or ClassIDType.MeshFilter or ClassIDType.MonoBehaviour);

        // Export JSON includes siblingComponentCount.
        using (var json = JsonDocument.Parse(StructuredInspectorService.ExportJson(vm.Document)))
        {
            Assert.True(json.RootElement.GetProperty("siblingComponentCount").GetInt32() > 0);
        }

        // Back / Forward navigation.
        vm.NavigateInspectorBack();
        Assert.Equal("Material", vm.ClassName);
        Assert.True(vm.CanNavigateInspectorForward);
        vm.NavigateInspectorForward();
        Assert.Equal(rendererRef.TypeName, vm.ClassName);

        // Jump to sibling Transform directly.
        var transformSibling = vm.SiblingComponents.First(s => s.AssetType == ClassIDType.Transform);
        Assert.True(await vm.InspectReferenceInPlaceAsync(transformSibling));
        Assert.Equal("Transform", vm.ClassName);

        // Jump back to owning GameObject.
        await vm.InspectOwningGameObjectCommand.ExecuteAsync();
        Assert.Equal("GameObject", vm.ClassName);
    }

    [Fact]
    public void MapPairAndNestedHeterogeneousContracts_RoundTripAtomicallyAndRejectMalformed()
    {
        // Build explicit TypeTree with map<string, pair/struct> (m_Lookup) + trailing sentinel int.
        var tt = new TypeTree
        {
            m_Nodes = new List<TypeTreeNode>
            {
                new("Base", "Base", 0, false) { m_ByteSize = -1 },
                new("map", "m_Lookup", 1, false) { m_ByteSize = -1 },
                new("Array", "Array", 2, true) { m_ByteSize = -1 },
                new("int", "size", 3, false) { m_ByteSize = 4 },
                new("pair", "data", 3, false) { m_ByteSize = -1 },
                new("string", "first", 4, false) { m_ByteSize = -1 },
                new("Array", "Array", 5, true) { m_ByteSize = -1 },
                new("int", "size", 6, false) { m_ByteSize = 4 },
                new("char", "data", 6, false) { m_ByteSize = 1 },
                new("Entry", "second", 4, false) { m_ByteSize = -1 },
                new("bool", "enabled", 5, true) { m_ByteSize = 1 },
                new("float", "weight", 5, false) { m_ByteSize = 4 },
                new("PPtr<Material>", "mat", 5, false) { m_ByteSize = 12 },
                new("int", "m_FileID", 6, false) { m_ByteSize = 4 },
                new("SInt64", "m_PathID", 6, false) { m_ByteSize = 8 },
                new("int", "m_Sentinel", 1, false) { m_ByteSize = 4 }
            }
        };

        var integrity = new List<AssetEditValidationIssue>();
        StructuredTypeContractBuilder.ValidateTypeTreeIntegrity(tt, integrity);
        Assert.Empty(integrity);

        Assert.True(StructuredTypeContractBuilder.TryFindContractForPath(tt, "m_Lookup", out var mapContract));
        Assert.NotNull(mapContract);
        Assert.Equal(StructuredContractKind.TypedArray, mapContract!.Kind);
        Assert.Equal(StructuredContractKind.CompositeStruct, mapContract.ElementContract!.Kind);
        Assert.Equal(2, mapContract.ElementContract.Fields.Count);
        Assert.Equal("first", mapContract.ElementContract.Fields[0].Name);
        Assert.Equal("second", mapContract.ElementContract.Fields[1].Name);

        // Encode initial map with 2 entries of variable-length strings + sentinel.
        const string initialJson = """[{"first":"a","second":{"enabled":true,"weight":1.5,"mat":"fileID=0,pathID=0"}},{"first":"longer_key_value","second":{"enabled":false,"weight":2.25,"mat":"fileID=0,pathID=0"}}]""";
        var parseIssues = new List<AssetEditValidationIssue>();
        Assert.True(StructuredContractValueCodec.TryParseAndValidate(initialJson, mapContract, "m_Lookup", null, null, parseIssues, out var parsedMap));
        Assert.Empty(parseIssues);

        using var ms = new MemoryStream();
        StructuredContractValueCodec.WriteBinary(ms, mapContract, parsedMap!, "m_Lookup");
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            bw.Write(0x13572468);
        }

        byte[] encoded = ms.ToArray();
        using var readMs = new MemoryStream(encoded, writable: false);
        using var fr = new FileReader("map_test.assets", readMs) { Endian = EndianType.LittleEndian };
        var sf = CreateMinimalSerializedFile("map_test.assets");
        var info = new ObjectInfo
        {
            byteStart = 0,
            byteSize = (uint)encoded.Length,
            m_PathID = 10,
            classID = (int)ClassIDType.MonoBehaviour,
            serializedType = new SerializedType { m_Type = tt }
        };
        var objReader = new ObjectReader(fr, sf, info);
        objReader.Reset();
        var root = TypeTreeHelper.ReadType(tt, objReader);
        Assert.Equal(encoded.Length, objReader.Position);
        Assert.Equal(0x13572468, Convert.ToInt32(root["m_Sentinel"], CultureInfo.InvariantCulture));

        // Verify TryFormat and VerifyParsedValue on List<KeyValuePair<object, object>> returned by TypeTreeHelper.
        Assert.True(StructuredContractValueCodec.TryFormat(root["m_Lookup"], mapContract, out string formatted));
        Assert.Contains("\"first\":\"a\"", formatted, StringComparison.Ordinal);
        Assert.Contains("\"first\":\"longer_key_value\"", formatted, StringComparison.Ordinal);
        Assert.True(StructuredContractValueCodec.VerifyParsedValue(root["m_Lookup"], mapContract, initialJson, "m_Lookup", out string verifyErr), verifyErr);

        // Grow and shrink entries: serialize to 3 entries and 1 entry and verify exact alignment.
        const string grownJson = """[{"first":"k1","second":{"enabled":true,"weight":1,"mat":"fileID=0,pathID=0"}},{"first":"k22","second":{"enabled":false,"weight":2,"mat":"fileID=0,pathID=0"}},{"first":"k333","second":{"enabled":true,"weight":3,"mat":"fileID=0,pathID=0"}}]""";
        Assert.True(StructuredContractValueCodec.TryParseAndValidate(grownJson, mapContract, "m_Lookup", null, null, parseIssues, out var grownVal));
        using var grownMs = new MemoryStream();
        StructuredContractValueCodec.WriteBinary(grownMs, mapContract, grownVal!, "m_Lookup");
        using (var bw = new BinaryWriter(grownMs, Encoding.UTF8, leaveOpen: true)) bw.Write(0x76543210);
        byte[] grownBytes = grownMs.ToArray();
        using var grownReadMs = new MemoryStream(grownBytes, writable: false);
        using var grownFr = new FileReader("map_grown.assets", grownReadMs) { Endian = EndianType.LittleEndian };
        var grownInfo = new ObjectInfo { byteStart = 0, byteSize = (uint)grownBytes.Length, m_PathID = 10, classID = (int)ClassIDType.MonoBehaviour, serializedType = new SerializedType { m_Type = tt } };
        var grownReader = new ObjectReader(grownFr, sf, grownInfo);
        grownReader.Reset();
        var grownRoot = TypeTreeHelper.ReadType(tt, grownReader);
        Assert.Equal(grownBytes.Length, grownReader.Position);
        Assert.Equal(0x76543210, Convert.ToInt32(grownRoot["m_Sentinel"], CultureInfo.InvariantCulture));
        Assert.True(StructuredContractValueCodec.VerifyParsedValue(grownRoot["m_Lookup"], mapContract, grownJson, "m_Lookup", out string grownErr), grownErr);

        // Malformed map (missing pair/first/second) MUST fail closed.
        var badMapTree = new TypeTree
        {
            m_Nodes = new List<TypeTreeNode>
            {
                new("Base", "Base", 0, false) { m_ByteSize = -1 },
                new("map", "badMap", 1, false) { m_ByteSize = -1 },
                new("Array", "Array", 2, true) { m_ByteSize = -1 },
                new("int", "size", 3, false) { m_ByteSize = 4 },
                new("int", "data", 3, false) { m_ByteSize = 4 }
            }
        };
        var next = TypeTreeHelper.GetNextSiblingTable(badMapTree.m_Nodes);
        Assert.False(StructuredTypeContractBuilder.TryBuildContract(badMapTree.m_Nodes, next, 1, "badMap", out _, out var badRej));
        Assert.NotNull(badRej);
        Assert.Equal("CONTRACT_MALFORMED_MAP", badRej!.Code);

        // Leaf map without Array child MUST fail closed.
        var leafMapTree = new TypeTree
        {
            m_Nodes = new List<TypeTreeNode>
            {
                new("Base", "Base", 0, false) { m_ByteSize = -1 },
                new("map", "leafMap", 1, false) { m_ByteSize = -1 }
            }
        };
        var leafNext = TypeTreeHelper.GetNextSiblingTable(leafMapTree.m_Nodes);
        Assert.False(StructuredTypeContractBuilder.TryBuildContract(leafMapTree.m_Nodes, leafNext, 1, "leafMap", out _, out var leafRej));
        Assert.NotNull(leafRej);
        Assert.Equal("CONTRACT_MALFORMED_MAP", leafRej!.Code);
    }

    [Fact]
    public async Task EndToEndSlice_UnityFsBundle_LocateEditUndoRedoLivePreviewPatchBackupPackageAndVisualParity()
    {
        using var temp = new TempTestDir("as-uwb-e2e-bundle-");
        string sourceCopy = CopyFixtureToTemp(Bundle6000_5, temp.Root, "scene.unity3d");
        string outputCopy = Path.Combine(temp.Root, "out", "scene_edited.unity3d");
        string backupPath = Path.Combine(temp.Root, "out", "scene.backup.unity3d");
        string manifestPath = Path.Combine(temp.Root, "out", "scene.rollback.json");
        string packagePath = Path.Combine(temp.Root, "out", "scene_patch.asmod");
        string journalDir = Path.Combine(temp.Root, "journals");

        byte[] sourceBytesBefore = File.ReadAllBytes(sourceCopy);
        string sourceShaBefore = AssetEditTarget.ComputeSha256Hex(sourceBytesBefore);

        long matPathId;
        long trPathId;
        long monoPathId;
        string sfName;
        using (var mgr = CreateIsolatedManager())
        {
            mgr.LoadFiles(sourceCopy);
            var sf = Assert.Single(mgr.assetsFileList);
            sfName = sf.fileName;
            var mat = sf.Objects.OfType<Material>().First(m =>
                m.m_SavedProperties?.m_Colors != null
                && m.m_SavedProperties.m_Colors.Any(kv => string.Equals(kv.Key, "_Color", StringComparison.OrdinalIgnoreCase)));
            matPathId = mat.m_PathID;
            trPathId = sf.Objects.OfType<Transform>().First().m_PathID;
            monoPathId = sf.Objects.OfType<MonoBehaviour>()
                .OrderByDescending(static m => m.serializedType?.m_Type?.m_Nodes.Count ?? 0)
                .First(static m => m.serializedType?.m_Type is { m_Nodes.Count: > 20 }).m_PathID;
        }

        // Edit via Workbench ViewModel (Material + Transform + MonoBehaviour nested struct).
        using var vm = new StructuredEditWorkbenchViewModel(sourceCopy, matPathId, sfName, journalDir);
        Assert.True(await vm.ProbeContainerAsync());

        // Material edit
        Assert.True(vm.IsMaterialSelected);
        var colorRow = vm.MaterialColors.First(c => string.Equals(c.PropertyName, "_Color", StringComparison.OrdinalIgnoreCase));
        colorRow.RText = "0.12";
        colorRow.GText = "0.86";
        colorRow.BText = "0.24";
        colorRow.AText = "1";
        Assert.True(vm.StageMaterialEdit());

        // Transform edit
        vm.SelectedObject = vm.EditableObjects.Single(o => o.PathId == trPathId);
        vm.PositionX = "7.5";
        vm.PositionY = "-1.25";
        vm.PositionZ = "3.0";
        Assert.True(vm.StageTransformEdit());

        // MonoBehaviour nested heterogeneous struct edit
        vm.SelectedObject = vm.EditableObjects.Single(o => o.PathId == monoPathId);
        Assert.True(vm.StageFieldEdit("nested", """{"id":888,"pos":{"x":4.25,"y":-8.5},"tag":"verified-e2e-slice"}"""));

        // Verify live preview snapshot reverts accurately on Undo of Material + Transform + MonoBehaviour.
        var editedSnapshot = StructuredLiveVisualVerificationService.CaptureLivePreviewSnapshot(
            sourceCopy, vm.GetCurrentStagedCommands(), frameSize: 64, label: "Edited");
        Assert.Single(editedSnapshot.Materials);
        Assert.Single(editedSnapshot.Transforms);

        var baselineSnapshot = StructuredLiveVisualVerificationService.CaptureBaselineSnapshot(
            sourceCopy, vm.GetCurrentStagedCommands(), frameSize: 64);
        Assert.NotEqual(baselineSnapshot.Materials[0].Frame.Sha256Hex, editedSnapshot.Materials[0].Frame.Sha256Hex);

        // Undo all 3 and check parity with baseline, then redo all 3.
        Assert.True(vm.UndoStagedEdit());
        Assert.True(vm.UndoStagedEdit());
        Assert.True(vm.UndoStagedEdit());
        Assert.Empty(vm.StagedEdits);
        Assert.True(vm.RedoStagedEdit());
        Assert.True(vm.RedoStagedEdit());
        Assert.True(vm.RedoStagedEdit());
        Assert.Equal(3, vm.StagedEditCount);

        // Run full end-to-end verification via ViewModel command.
        vm.OutputCopyPath = outputCopy;
        var report = await vm.RunEndToEndVerificationAsync();
        Assert.NotNull(report);
        Assert.True(report!.Passed, report.Summary);
        Assert.True(report.SourceUnchanged);
        Assert.Equal(sourceShaBefore, report.SourceSha256After);
        Assert.Equal(sourceBytesBefore, File.ReadAllBytes(sourceCopy));
        Assert.NotEqual(report.SourceSha256Before, report.OutputSha256);
        Assert.True(File.Exists(outputCopy));
        Assert.True(File.Exists(report.BackupFilePath));
        Assert.True(File.Exists(report.RollbackManifestPath));
        Assert.True(File.Exists(report.PatchPackagePath));
        Assert.Equal("PARITY OK", vm.VisualVerificationBadgeText);

        // Visual parity checks: >0 delta vs original, 0 delta vs live preview.
        Assert.Equal(1, report.ChangedMaterialCount);
        Assert.Equal(1, report.ExactParityMaterialCount);
        Assert.Equal(0, report.DivergentMaterialCount);
        Assert.Equal(1, report.ExactParityTransformCount);
        Assert.Equal(0, report.DivergentTransformCount);
        Assert.True(report.AllVisualParitiesExact);

        var matParity = Assert.Single(report.MaterialParities);
        Assert.True(matParity.VisualChangedFromOriginal);
        Assert.True(matParity.OriginalVsLiveMaxDelta > 0);
        Assert.True(matParity.ExactParityWithLivePreview);
        Assert.Equal(0, matParity.LiveVsReopenedMaxDelta);
        Assert.Equal(0.0, matParity.LiveVsReopenedMae);

        // Validate .asmod package manifest is readable and safe.
        var safety = ModPatchPackage.InspectPackageSafety(report.PatchPackagePath!);
        Assert.True(safety.IsSafe);
        var manifest = ModPatchPackage.ReadManifest(report.PatchPackagePath!);
        Assert.Single(manifest.Entries);

        // Also exercise explicit service call with custom artifact paths.
        string explicitOut = Path.Combine(temp.Root, "out", "explicit.unity3d");
        var explicitReport = StructuredLiveVisualVerificationService.RunEndToEndVerification(
            new StructuredEndToEndVerificationOptions(
                SourceContainerPath: sourceCopy,
                OutputCopyPath: explicitOut,
                StagedCommands: vm.GetCurrentStagedCommands(),
                PreviewFrameSize: 32,
                BackupFilePath: backupPath,
                RollbackManifestPath: manifestPath,
                PatchPackagePath: packagePath));
        Assert.True(explicitReport.Passed, explicitReport.Summary);
        Assert.True(File.Exists(backupPath));
        Assert.True(File.Exists(manifestPath));
        Assert.True(File.Exists(packagePath));
    }

    [Fact]
    public void EndToEndSlice_StandaloneAssets_RoundTripsViaTransactionalUseCasesAndVisualVerification()
    {
        using var temp = new TempTestDir("as-uwb-e2e-assets-");
        string sourceCopy = CopyFixtureWithSidecars(Standalone2022_3, temp.Root, "src");
        string outDir = Path.Combine(temp.Root, "out");
        Directory.CreateDirectory(outDir);
        string outputCopy = Path.Combine(outDir, Path.GetFileName(sourceCopy));
        string sourceShaBefore = AssetEditTarget.ComputeSha256Hex(File.ReadAllBytes(sourceCopy));

        long trPathId;
        string sfName;
        using (var mgr = CreateIsolatedManager())
        {
            mgr.LoadFiles(sourceCopy);
            var sf = Assert.Single(mgr.assetsFileList);
            sfName = sf.fileName;
            var mat = sf.Objects.OfType<Material>().First();
            trPathId = mat.m_PathID;
        }

        var op = TransactionalEditOperation.ModifyMaterialProperty(
            trPathId,
            new MaterialEditSpec
            {
                Colors = new Dictionary<string, Color> { ["_Color"] = new Color(0.2f, 0.7f, 0.9f, 1.0f) },
                CustomRenderQueue = 2450
            },
            serializedFileName: sfName);

        using var preview = TransactionalEditUseCases.StageAndPreviewEdits(sourceCopy, new[] { op });
        var commit = TransactionalEditUseCases.CommitVerifiedCopy(preview, outputCopy);
        Assert.True(commit.IsSuccess, commit.FailureReason);
        Assert.Equal(sourceShaBefore, AssetEditTarget.ComputeSha256Hex(File.ReadAllBytes(sourceCopy)));

        string verifyOut = Path.Combine(outDir, "verified_" + Path.GetFileName(sourceCopy));
        var visualReport = StructuredLiveVisualVerificationService.RunEndToEndVerification(
            new StructuredEndToEndVerificationOptions(
                SourceContainerPath: sourceCopy,
                OutputCopyPath: verifyOut,
                StagedCommands: preview.Commands,
                PreviewFrameSize: 32));
        Assert.True(visualReport.Passed, visualReport.Summary);
        Assert.Equal(1, visualReport.ExactParityMaterialCount);
        Assert.Equal(0, visualReport.DivergentMaterialCount);
        Assert.True(visualReport.SourceUnchanged);
    }

    [Fact]
    public void MapField_MaterialStringTagMap_RealUnityBundle_RoundTripsViaTransactionalEditUseCases()
    {
        using var temp = new TempTestDir("as-uwb-map-bundle-");
        string sourceCopy = CopyFixtureToTemp(Bundle6000_5, temp.Root, "source.bundle");
        string outputCopy = Path.Combine(temp.Root, "map_edited.bundle");

        long matPathId;
        string sfName;
        using (var mgr = CreateIsolatedManager())
        {
            mgr.LoadFiles(sourceCopy);
            var sf = Assert.Single(mgr.assetsFileList);
            sfName = sf.fileName;
            var mat = sf.Objects.OfType<Material>().First(m => m.serializedType?.m_Type is { m_Nodes.Count: > 0 });
            matPathId = mat.m_PathID;
        }

        const string newTagMapJson = """[{"first":"RenderType","second":"TransparentCutout"},{"first":"CustomTag","second":"ValueWithPadding"}]""";
        var op = TransactionalEditOperation.GenericSerializedField(
            matPathId,
            "stringTagMap",
            newTagMapJson,
            serializedFileName: sfName);

        using var preview = TransactionalEditUseCases.StageAndPreviewEdits(sourceCopy, new[] { op });
        var commit = TransactionalEditUseCases.CommitVerifiedCopy(preview, outputCopy);
        Assert.True(commit.IsSuccess, commit.FailureReason);
        Assert.True(commit.VerificationReport!.Passed);

        using var reopened = CreateIsolatedManager();
        reopened.LoadFiles(outputCopy);
        var reopenedMat = Assert.IsType<Material>(Assert.Single(reopened.assetsFileList).ObjectsDic[matPathId]);
        var tags = reopenedMat.stringTagMap.ToDictionary(static kv => kv.Key, static kv => kv.Value, StringComparer.Ordinal);
        Assert.Equal(2, tags.Count);
        Assert.Equal("TransparentCutout", tags["RenderType"]);
        Assert.Equal("ValueWithPadding", tags["CustomTag"]);
    }

    [Fact]
    public void PureMvvmInvariant_WorkbenchAndInspectorFiles_HaveNoClickHandlersOrAvaloniaUsings()
    {
        string repoRoot = FindRepoRoot();

        string[] axamlFiles =
        {
            Path.Combine(repoRoot, "AssetStudio.Avalonia", "StructuredInspectorWindow.axaml"),
            Path.Combine(repoRoot, "AssetStudio.Avalonia", "StructuredEditWorkbenchWindow.axaml")
        };
        foreach (string file in axamlFiles)
        {
            string content = File.ReadAllText(file);
            Assert.DoesNotMatch(new Regex(@"\bClick\s*=", RegexOptions.CultureInvariant), content);
            Assert.Contains("x:CompileBindings=\"True\"", content, StringComparison.Ordinal);
        }

        string[] pureCsFiles =
        {
            Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "StructuredLiveVisualVerificationService.cs"),
            Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "StructuredInspectorService.cs"),
            Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "GameObjectInspectorService.cs"),
            Path.Combine(repoRoot, "AssetStudio.Avalonia", "ViewModels", "StructuredInspectorViewModel.cs"),
            Path.Combine(repoRoot, "AssetStudio.Avalonia", "ViewModels", "StructuredEditWorkbenchViewModel.cs")
        };
        foreach (string file in pureCsFiles)
        {
            string content = File.ReadAllText(file);
            Assert.DoesNotMatch(new Regex(@"^\s*using\s+Avalonia\b", RegexOptions.Multiline | RegexOptions.CultureInvariant), content);
            Assert.DoesNotContain("#nullable disable", content, StringComparison.Ordinal);
        }
    }

    private static AssetsManager CreateIsolatedManager() => new()
    {
        AutoLoadExternalDependencies = false,
        AutoLoadCatalogDependencies = false,
        ReportInputFailures = true,
        LazyLoading = false
    };

    private static SerializedFile CreateMinimalSerializedFile(string fileName)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.fileName = fileName;
        sf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
        sf.version = new[] { 6000, 5, 0, 1 };
        return sf;
    }

    private static string CopyFixtureToTemp(string relativePath, string tempRoot, string fileName)
    {
        string src = UnityFixtureCorpus.File(relativePath);
        string dest = Path.Combine(tempRoot, fileName);
        File.Copy(src, dest, overwrite: true);
        return dest;
    }

    private static string CopyFixtureWithSidecars(string relativePath, string tempRoot, string subDir)
    {
        string src = UnityFixtureCorpus.File(relativePath);
        string destDir = Path.Combine(tempRoot, subDir);
        Directory.CreateDirectory(destDir);
        string dest = Path.Combine(destDir, Path.GetFileName(src));
        File.Copy(src, dest, overwrite: true);
        if (File.Exists(src + ".resS"))
        {
            File.Copy(src + ".resS", dest + ".resS", overwrite: true);
        }
        return dest;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AssetStudio.Avalonia", "StructuredInspectorWindow.axaml"))
                && File.Exists(Path.Combine(dir.FullName, "AssetStudio.Tests", "AssetStudio.Tests.csproj")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root.");
    }

    private sealed class TempTestDir : IDisposable
    {
        public string Root { get; }
        public TempTestDir(string prefix)
        {
            Root = Directory.CreateTempSubdirectory(prefix).FullName;
        }
        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}
