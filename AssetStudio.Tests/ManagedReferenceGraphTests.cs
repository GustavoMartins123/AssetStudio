#nullable enable
using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using Xunit;

namespace AssetStudio.Tests;

public sealed partial class ManagedReferenceEditorRegressionTests
{
    private const string V1Source = "editor-roundtrip/2020.3/managed-references/graph-source";
    private const string V2Source = "editor-roundtrip/6000.5/managed-references/graph-source";

    [Theory]
    [InlineData(V1Source, 0L, 1L)]
    [InlineData(V2Source, 101L, 202L)]
    public async Task Workbench_StagesGraphWithSharedLinksTypeChangesAndUndoRedo(string fixture, long root, long sibling)
    {
        using var temp = new TempTestDir("as-managed-workbench-");
        string source = Path.Combine(temp.Root, "original.bundle");
        File.Copy(UnityFixtureCorpus.File(fixture), source);
        using var vm = new StructuredEditWorkbenchViewModel(initialContainerFilePath: source,
            journalDirectoryPath: Path.Combine(temp.Root, "journals"));
        Assert.True(vm.ProbeContainer(), vm.StatusMessage);
        vm.SelectedObject = vm.EditableObjects.Single(o => o.ClassId == ClassIDType.MonoBehaviour);
        var graph = Assert.IsType<ManagedReferenceGraphViewModel>(vm.ManagedGraph);
        Assert.Contains("Cycles detected", graph.Summary);
        Assert.Equal(3, graph.Nodes.Count);
        var host = graph.Selected!;
        var alias = host.Fields.Single(f => f.Path == "aliases[1]");
        Assert.Equal(root, alias.Target!.Rid);
        alias.FollowCommand!.Execute();
        var a = graph.Selected!;
        Assert.Equal(root, a.Rid);
        a.Template = graph.Templates.Single(t => t.Payload.Rid == sibling);
        var radius = a.Fields.Single(f => f.Path == "radius");
        radius.Text = "bad value";
        Assert.False(vm.StageManagedGraph());
        Assert.Empty(vm.StagedEdits);
        radius.Text = "9.5";
        var link = a.Fields.Single(f => f.Path == "next");
        link.Target = link.Targets.Single(t => t.Rid == sibling);
        alias.Target = alias.Targets.Single(t => t.Rid == sibling);
        Assert.True(vm.StageEdit(), vm.EditorValidationSummary);
        Assert.Equal(AssetEditCommandKind.ModifyManagedReferences, Assert.Single(vm.StagedEdits).Kind);
        Assert.Equal("GraphLeaf", vm.ManagedGraph!.Selected!.Template!.Payload.ClassName);
        Assert.True(vm.UndoStagedEdit());
        Assert.Equal("GraphBranch", vm.ManagedGraph!.Selected!.Template!.Payload.ClassName);
        Assert.Equal(root, vm.ManagedGraph.Nodes[0].Fields.Single(f => f.Path == "aliases[1]").Target!.Rid);
        Assert.True(vm.RedoStagedEdit());
        Assert.Equal("GraphLeaf", vm.ManagedGraph!.Selected!.Template!.Payload.ClassName);
        Assert.Equal(sibling, vm.ManagedGraph.Nodes[0].Fields.Single(f => f.Path == "aliases[1]").Target!.Rid);
        vm.ManagedGraph.Selected.Fields.Single(f => f.Path == "group.label").Text = "updated";
        Assert.True(vm.StageManagedGraph(), vm.EditorValidationSummary);
        Assert.Single(vm.GetCurrentStagedCommands());
        Assert.True(vm.UndoStagedEdit());
        Assert.Equal("sibling", vm.ManagedGraph!.Selected!.Fields.Single(f => f.Path == "group.label").Text);
        Assert.True(vm.RedoStagedEdit());
        vm.OutputCopyPath = Path.Combine(temp.Root, "edited.bundle");
        vm.CommitMode = StructuredEditCommitMode.VerifiedCopy;
        Assert.True(await vm.ExecuteCommitAsync(), vm.StatusMessage + " " + string.Join(" ", vm.VerificationIssues));
        using var check = new AssetsManager { AutoLoadExternalDependencies = false };
        check.LoadFiles(vm.OutputCopyPath);
        var written = Assert.Single(check.assetsFileList.Single().Objects.OfType<MonoBehaviour>());
        var layout = ManagedReferenceEditLayout.Resolve(written.assetsFile, written.serializedType!.m_Type!, written.ToType()!)!;
        Assert.True(layout.HasCycles);
        Assert.Equal(9.5f, layout.Entries.Single(x => x.Rid == root).Data["radius"]);
        Assert.Contains(layout.Links, l => l.SourceRid == null && l.FieldPath == "aliases[1]" && l.TargetRid == sibling);
        Assert.Contains(layout.Links, l => l.SourceRid == root && l.FieldPath == "next" && l.TargetRid == sibling);
        Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.File(fixture)), File.ReadAllBytes(source));
    }

    [Fact]
    public void Unity20203_RegistryV1_PreservesPositionalIdsCyclesAndAliasedReferences()
    {
        string source = UnityFixtureCorpus.File(V1Source);
        using var temp = new TempTestDir("as-managed-v1-");
        using var manager = new AssetsManager { AutoLoadExternalDependencies = false };
        manager.LoadFiles(source);
        var file = Assert.Single(manager.assetsFileList);
        var mono = Assert.Single(file.Objects.OfType<MonoBehaviour>());
        var original = ManagedReferenceEditLayout.Resolve(file, mono.serializedType!.m_Type!, mono.ToType()!)!;
        Assert.Equal(1, original.Version);
        Assert.True(original.HasCycles);
        Assert.Equal(new long[] { 0, 1 }, original.Entries.Select(x => x.Rid));
        Assert.Equal(3, original.Links.Count(x => x.SourceRid == null && x.TargetRid == 0));
        Assert.Equal(2, original.AllocateRid());
        using var bytes = new MemoryStream();
        file.reader.BaseStream.Position = 0;
        file.reader.BaseStream.CopyTo(bytes);
        byte[] before = bytes.ToArray();

        byte[] Patch(byte[] data, string type, string json) =>
            MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(data, mono.m_PathID,
                new ManagedReferenceEditSpec(new[] { new ManagedReferenceRecordEdit(0, type, DataJson: json) }));
        const string leaf = """{"next":{"id":1},"group":{"label":"edited","children":[{"id":1},{"id":0}]},"radius":9.5}""";
        Assert.Throws<InvalidDataException>(() => Patch(before, "GraphLeaf", leaf.Replace("\"id\":0", "\"id\":42")));
        byte[] edited = Patch(before, "GraphLeaf", leaf);
        var after = Reopen("graph-edited", edited);
        Assert.Equal(1, after.Version);
        Assert.True(after.HasCycles);
        Assert.Equal("GraphLeaf", after.Entries.Single(x => x.Rid == 0).ClassName);
        Assert.Equal(9.5f, after.Entries.Single(x => x.Rid == 0).Data["radius"]);
        Assert.Equal(2.25f, after.Entries.Single(x => x.Rid == 1).Data["radius"]);
        Assert.Contains(after.Links, l => l.SourceRid == 0 && l.TargetRid == 0 && l.FieldPath == "group.children[1]");
        Assert.Equal(original.Links.Where(l => l.SourceRid != 0), after.Links.Where(l => l.SourceRid != 0));
        byte[] restored = Patch(edited, "GraphBranch",
            """{"next":{"id":1},"group":{"label":"source","children":[{"id":1},{"id":1}]},"weight":17}""");
        Assert.Equal(original.Links, Reopen("graph-restored", restored).Links);
        Assert.Equal(before, restored);

        if (Environment.GetEnvironmentVariable("ASSETSTUDIO_MANAGED_GRAPH_V1_OUTPUT") is { Length: > 0 } output)
        {
            Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(Path.Combine(output, "graph-source")));
            foreach (string name in new[] { "graph-edited", "graph-restored" })
                File.Copy(Path.Combine(temp.Root, name), Path.Combine(output, name), overwrite: true);
        }

        ManagedReferenceEditLayout Reopen(string name, byte[] serialized)
        {
            string path = Path.Combine(temp.Root, name);
            UnityFsBundleRepacker.RepackBundle(source, path,
                (_, _) => new[] { new UnityFsEntryMutation(file.fileName, serialized) }, UnityFsCompressionMode.Lz4);
            using var reader = new AssetsManager { AutoLoadExternalDependencies = false };
            reader.LoadFiles(path);
            var loaded = reader.assetsFileList.Single().Objects.OfType<MonoBehaviour>().Single();
            Assert.Equal(mono.m_PathID, loaded.m_PathID);
            var parsed = loaded.ToType()!;
            Assert.Equal(123456, parsed["marker"]);
            return ManagedReferenceEditLayout.Resolve(loaded.assetsFile, loaded.serializedType!.m_Type!, parsed)!;
        }
    }

    [Fact]
    public async Task Workbench_RegistryV1_AllowsClearingLinkToNullAndReloadingNullLink()
    {
        using var temp = new TempTestDir("as-managed-v1-null-");
        string source = Path.Combine(temp.Root, "original.bundle");
        File.Copy(UnityFixtureCorpus.File(V1Source), source);

        string output = Path.Combine(temp.Root, "v1-null.bundle");
        using (var vm = new StructuredEditWorkbenchViewModel(initialContainerFilePath: source,
            journalDirectoryPath: Path.Combine(temp.Root, "journals")))
        {
            Assert.True(vm.ProbeContainer(), vm.StatusMessage);
            vm.SelectedObject = vm.EditableObjects.Single(o => o.ClassId == ClassIDType.MonoBehaviour);
            var graph = Assert.IsType<ManagedReferenceGraphViewModel>(vm.ManagedGraph);
            Assert.StartsWith("Registry v1", graph.Summary);

            var alias = graph.Nodes[0].Fields.Single(f => f.Path == "aliases[1]");
            var nullHostTarget = alias.Targets.Single(t => t.Rid == -2L);
            Assert.Equal("Null", nullHostTarget.Label);
            alias.Target = nullHostTarget;

            var rootNode = graph.Nodes.Single(n => n.Rid == 0L);
            var nextField = rootNode.Fields.Single(f => f.Path == "next");
            nextField.Target = nextField.Targets.Single(t => t.Rid == -2L);

            Assert.True(vm.StageManagedGraph(), vm.EditorValidationSummary);
            Assert.Equal(-2L, vm.ManagedGraph!.Nodes[0].Fields.Single(f => f.Path == "aliases[1]").Target!.Rid);
            Assert.Equal(-2L, vm.ManagedGraph.Nodes.Single(n => n.Rid == 0L).Fields.Single(f => f.Path == "next").Target!.Rid);

            vm.OutputCopyPath = output;
            vm.CommitMode = StructuredEditCommitMode.VerifiedCopy;
            Assert.True(await vm.ExecuteCommitAsync(), vm.StatusMessage + " " + string.Join(" ", vm.VerificationIssues));
        }

        using (var reloaded = new StructuredEditWorkbenchViewModel(initialContainerFilePath: output,
            journalDirectoryPath: Path.Combine(temp.Root, "journals-reload")))
        {
            Assert.True(reloaded.ProbeContainer(), reloaded.StatusMessage);
            reloaded.SelectedObject = reloaded.EditableObjects.Single(o => o.ClassId == ClassIDType.MonoBehaviour);
            Assert.Equal(string.Empty, reloaded.EditorValidationSummary);

            var graph = Assert.IsType<ManagedReferenceGraphViewModel>(reloaded.ManagedGraph);
            var alias = graph.Nodes[0].Fields.Single(f => f.Path == "aliases[1]");
            Assert.Equal(-2L, alias.Target!.Rid);
            Assert.False(alias.FollowCommand!.CanExecute());

            var next = graph.Nodes.Single(n => n.Rid == 0L).Fields.Single(f => f.Path == "next");
            Assert.Equal(-2L, next.Target!.Rid);
            Assert.False(next.FollowCommand!.CanExecute());
        }
    }

    [Fact]
    public async Task Workbench_RemovingSelectedRid_RefreshesSelectionCleanly()
    {
        using var temp = new TempTestDir("as-managed-remove-selected-");
        string source = Path.Combine(temp.Root, "original.bundle");
        File.Copy(UnityFixtureCorpus.File(V2Source), source);

        using var vm = new StructuredEditWorkbenchViewModel(initialContainerFilePath: source,
            journalDirectoryPath: Path.Combine(temp.Root, "journals"));
        Assert.True(vm.ProbeContainer(), vm.StatusMessage);
        vm.SelectedObject = vm.EditableObjects.Single(o => o.ClassId == ClassIDType.MonoBehaviour);
        var graph = Assert.IsType<ManagedReferenceGraphViewModel>(vm.ManagedGraph);

        graph.Selected = graph.Nodes.Single(n => n.Rid == 202L);
        var hostRewires = graph.Nodes[0].Fields
            .Where(f => f.Target?.Rid == 202L)
            .Select(f => new ManagedReferenceHostLinkEdit(f.Path, 101L))
            .ToArray();
        var spec = new ManagedReferenceEditSpec(
            new[]
            {
                new ManagedReferenceRecordEdit(
                    101L,
                    DataJson: """{"next":{"rid":101},"group":{"label":"rewired","children":[{"rid":101},{"rid":-2},{"rid":101}]},"weight":17}"""),
                new ManagedReferenceRecordEdit(202L, Remove: true)
            },
            hostRewires.Length > 0 ? hostRewires : new[] { new ManagedReferenceHostLinkEdit("aliases[1]", 101L) });

        Assert.True(vm.StageManagedGraph(spec), vm.EditorValidationSummary);
        Assert.NotNull(vm.ManagedGraph);
        Assert.DoesNotContain(vm.ManagedGraph!.Nodes, n => n.Rid == 202L);
        Assert.Same(vm.ManagedGraph.Nodes[0], vm.ManagedGraph.Selected);
        Assert.Null(vm.ManagedGraph.Selected!.Rid);

        Assert.True(vm.UndoStagedEdit());
        vm.ManagedGraph!.Selected = vm.ManagedGraph.Nodes.Single(n => n.Rid == 202L);
        Assert.True(vm.RedoStagedEdit());
        Assert.DoesNotContain(vm.ManagedGraph!.Nodes, n => n.Rid == 202L);
        Assert.Same(vm.ManagedGraph.Nodes[0], vm.ManagedGraph.Selected);

        vm.OutputCopyPath = Path.Combine(temp.Root, "removed.bundle");
        vm.CommitMode = StructuredEditCommitMode.VerifiedCopy;
        Assert.True(await vm.ExecuteCommitAsync(), vm.StatusMessage + " " + string.Join(" ", vm.VerificationIssues));

        using var check = new AssetsManager { AutoLoadExternalDependencies = false };
        check.LoadFiles(vm.OutputCopyPath);
        var written = Assert.Single(check.assetsFileList.Single().Objects.OfType<MonoBehaviour>());
        var layout = ManagedReferenceEditLayout.Resolve(written.assetsFile, written.serializedType!.m_Type!, written.ToType()!)!;
        Assert.Equal(new[] { 101L }, layout.Entries.Select(e => e.Rid));
    }

    [Fact]
    public void ManagedReferenceGraphViewModel_TemplateToStringByteArrayAndNonFiniteFloats()
    {
        var payloadSchema = MakePayloadSchema("BlobNode",
            new TypeTreeNode("vector", "bytes", 1, false),
            new TypeTreeNode("Array", "Array", 2, true) { m_MetaFlag = Align4Flag },
            new TypeTreeNode("int", "size", 3, false) { m_ByteSize = 4 },
            new TypeTreeNode("UInt8", "data", 3, false) { m_ByteSize = 1 },
            new TypeTreeNode("float", "nanVal", 1, false) { m_ByteSize = 4 },
            new TypeTreeNode("float", "posInf", 1, false) { m_ByteSize = 4 },
            new TypeTreeNode("float", "negInf", 1, false) { m_ByteSize = 4 },
            new TypeTreeNode("double", "dNan", 1, false) { m_ByteSize = 8 },
            new TypeTreeNode("double", "dInf", 1, false) { m_ByteSize = 8 });

        var hostTree = MakeHostTree(registryVersion: 2);
        byte[] objectBytes = BuildObjectBytes(ms =>
        {
            WriteInt32LE(ms, 2);
            WriteInt32LE(ms, 1);
            WriteInt64LE(ms, 10);
            WriteAlignedStringLE(ms, "BlobNode", 0);
            WriteAlignedStringLE(ms, "", 0);
            WriteAlignedStringLE(ms, "GameAsm", 0);
            WriteInt32LE(ms, 3);
            ms.WriteByte(1);
            ms.WriteByte(2);
            ms.WriteByte(255);
            Align4(ms, 0);
            WriteUInt32LE(ms, unchecked((uint)BitConverter.SingleToInt32Bits(float.NaN)));
            WriteUInt32LE(ms, unchecked((uint)BitConverter.SingleToInt32Bits(float.PositiveInfinity)));
            WriteUInt32LE(ms, unchecked((uint)BitConverter.SingleToInt32Bits(float.NegativeInfinity)));
            WriteUInt64LE(ms, unchecked((ulong)BitConverter.DoubleToInt64Bits(double.NaN)));
            WriteUInt64LE(ms, unchecked((ulong)BitConverter.DoubleToInt64Bits(double.PositiveInfinity)));
        });

        byte[] fileBytes = BuildSerializedFileV22(
            hostTree,
            new[] { new RefTypeSpec("BlobNode", "", "GameAsm", payloadSchema) },
            objectBytes);

        var (sf, _, parsed) = ReadBackTarget(fileBytes);
        var layout = ManagedReferenceEditLayout.Resolve(sf, hostTree, parsed)!;
        layout.Entries.Single().Data["bytes"] = new byte[] { 1, 2, 255 };

        var graph = new ManagedReferenceGraphViewModel(layout, layout, null);
        var template = Assert.Single(graph.Templates);
        Assert.Equal("BlobNode · GameAsm (RID 10)", template.ToString());
        Assert.DoesNotContain(".BlobNode", template.ToString());
        var nullNsTemplate = new ManagedReferenceTemplate(template.Payload with { NamespaceName = null! }, template.Links);
        Assert.Equal("BlobNode · GameAsm (RID 10)", nullNsTemplate.ToString());
        var withNsTemplate = new ManagedReferenceTemplate(template.Payload with { NamespaceName = "Game" }, template.Links);
        Assert.Equal("Game.BlobNode · GameAsm (RID 10)", withNsTemplate.ToString());

        var node = graph.Nodes.Single(n => n.Rid == 10L);
        var fields = node.Fields;
        Assert.Equal("1", fields.Single(f => f.Path == "bytes[0]").Text);
        Assert.Equal("2", fields.Single(f => f.Path == "bytes[1]").Text);
        Assert.Equal("255", fields.Single(f => f.Path == "bytes[2]").Text);
        Assert.Equal("NaN", fields.Single(f => f.Path == "nanVal").Text);
        Assert.Equal("Infinity", fields.Single(f => f.Path == "posInf").Text);
        Assert.Equal("-Infinity", fields.Single(f => f.Path == "negInf").Text);
        Assert.Equal("NaN", fields.Single(f => f.Path == "dNan").Text);
        Assert.Equal("Infinity", fields.Single(f => f.Path == "dInf").Text);

        Assert.Throws<InvalidDataException>(() => node.BuildRecord());

        fields.Single(f => f.Path == "bytes[1]").Text = "42";
        fields.Single(f => f.Path == "nanVal").Text = "1.5";
        fields.Single(f => f.Path == "posInf").Text = "2.5";
        fields.Single(f => f.Path == "negInf").Text = "-3.5";
        fields.Single(f => f.Path == "dNan").Text = "4.25";
        fields.Single(f => f.Path == "dInf").Text = "5.25";

        var edit = node.BuildRecord();
        using (var doc = JsonDocument.Parse(edit.DataJson!))
        {
            var bytesEl = doc.RootElement.GetProperty("bytes");
            Assert.Equal(JsonValueKind.Array, bytesEl.ValueKind);
            Assert.Equal(new[] { 1, 42, 255 }, bytesEl.EnumerateArray().Select(e => e.GetInt32()).ToArray());
            Assert.Equal(JsonValueKind.Number, doc.RootElement.GetProperty("nanVal").ValueKind);
            Assert.Equal(1.5f, doc.RootElement.GetProperty("nanVal").GetSingle());
        }

        byte[] patched = MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(
            fileBytes,
            TargetPathId,
            new ManagedReferenceEditSpec(new[] { edit }));
        var (sf2, _, parsed2) = ReadBackTarget(patched);
        var layout2 = ManagedReferenceEditLayout.Resolve(sf2, hostTree, parsed2)!;
        var data2 = layout2.Entries.Single(e => e.Rid == 10L).Data;
        Assert.Equal(new byte[] { 1, 42, 255 }, ((IList)data2["bytes"]!).Cast<byte>().ToArray());
        Assert.Equal(1.5f, data2["nanVal"]);
        Assert.Equal(2.5f, data2["posInf"]);
        Assert.Equal(-3.5f, data2["negInf"]);
        Assert.Equal(4.25d, data2["dNan"]);
        Assert.Equal(5.25d, data2["dInf"]);
    }

    [Theory]
    [InlineData("2019.4/fixture/StandaloneWindows64/lz4/fixture")]
    [InlineData("2020.3/fixture/StandaloneWindows64/lz4/fixture")]
    public void RealLegacyUnity20194And20203_RegistryV1PositionalNullSlot_ResolvesInspectsAndEditsCleanly(string relativeFixture)
    {
        using var temp = new TempTestDir("as-managed-v1-nullslot-");
        string source = Path.Combine(temp.Root, "fixture");
        File.Copy(UnityFixtureCorpus.File(relativeFixture), source, overwrite: true);

        using var am = new AssetsManager { AutoLoadExternalDependencies = false };
        am.LoadFiles(source);
        var sf = Assert.Single(am.assetsFileList);
        var mono = sf.Objects.OfType<MonoBehaviour>().Single(mb =>
        {
            var t = mb.ToType();
            return t != null && t.Contains("intValue") && t.Contains("shapes") && t.Contains("references");
        });
        var parsed = mono.ToType()!;
        var layout = ManagedReferenceEditLayout.Resolve(sf, mono.serializedType!.m_Type!, parsed)!;

        Assert.Equal(1, layout.Version);
        Assert.False(layout.HasCycles);
        Assert.Equal(new long[] { 0, 1, 2 }, layout.Entries.Select(e => e.Rid).OrderBy(static r => r));
        Assert.Contains(3L, layout.NullSlotRids);
        Assert.True(layout.IsNullRid(3L));
        Assert.True(layout.IsNullRid(-2L));
        Assert.False(layout.IsNullRid(0L));
        Assert.Contains(layout.Links, l => l.SourceRid == null && l.FieldPath == "shapes[2]" && l.TargetRid == 3L);

        // Graph ViewModel binds positional null slot cleanly without marking the field dirty or navigable
        var graph = new ManagedReferenceGraphViewModel(layout, layout, null);
        Assert.False(graph.Modified);
        var nullLinkField = graph.Nodes[0].Fields.Single(f => f.Path == "shapes[2]");
        Assert.NotNull(nullLinkField.Target);
        Assert.Equal(3L, nullLinkField.Target!.Rid);
        Assert.True(nullLinkField.Target.IsNull);
        Assert.False(nullLinkField.Modified);
        Assert.False(nullLinkField.FollowCommand!.CanExecute());

        // Workbench loads fields and managed graph with zero errors
        using (var vm = new StructuredEditWorkbenchViewModel(initialContainerFilePath: source,
            journalDirectoryPath: Path.Combine(temp.Root, "journals")))
        {
            Assert.True(vm.ProbeContainer(), vm.StatusMessage);
            vm.SelectedObject = vm.EditableObjects.Single(o => o.PathId == mono.m_PathID);
            Assert.Equal(string.Empty, vm.EditorValidationSummary);
            Assert.NotNull(vm.ManagedGraph);
            Assert.NotEmpty(vm.EditableFields);
            Assert.False(vm.ManagedGraph!.Modified);
        }

        // Inspector marks the MonoBehaviour editable instead of failing with MANAGED_REFERENCE_UNSUPPORTED
        var inspectorDoc = StructuredInspectorService.Build(mono, source);
        Assert.True(inspectorDoc.EditableFieldCount > 0);

        // Removing the referenced positional null slot without rewiring shapes[2] must still fail closed
        using var sfBytes = new MemoryStream();
        sf.reader.BaseStream.Position = 0;
        sf.reader.BaseStream.CopyTo(sfBytes);
        byte[] rawSf = sfBytes.ToArray();

        Assert.Throws<InvalidDataException>(() =>
            MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(
                rawSf,
                mono.m_PathID,
                new ManagedReferenceEditSpec(new[] { new ManagedReferenceRecordEdit(3L, Remove: true) })));

        // Atomically rewiring shapes[2] to -2 and removing tail null slot 3 succeeds and verifies
        byte[] compacted = MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(
            rawSf,
            mono.m_PathID,
            new ManagedReferenceEditSpec(
                new[] { new ManagedReferenceRecordEdit(3L, Remove: true) },
                new[] { new ManagedReferenceHostLinkEdit("shapes[2]", -2L) }));
        using var verifyMs = new ReadOnlyMemoryStream(compacted);
        using var verifyFr = FileReader.OpenPlain(sf.fileName, verifyMs);
        var verifySf = new SerializedFile(verifyFr, new AssetsManager { AutoLoadExternalDependencies = false });
        var verifyInfo = verifySf.ObjectInfoDic[mono.m_PathID];
        var verifyReader = new ObjectReader(verifyFr, verifySf, verifyInfo);
        verifyReader.Reset();
        var verifyParsed = TypeTreeHelper.ReadType(verifyInfo.serializedType!.m_Type!, verifyReader);
        var verifyLayout = ManagedReferenceEditLayout.Resolve(verifySf, verifyInfo.serializedType!.m_Type!, verifyParsed)!;
        Assert.Empty(verifyLayout.NullSlotRids);
        Assert.Contains(verifyLayout.Links, l => l.SourceRid == null && l.FieldPath == "shapes[2]" && l.TargetRid == -2L);
    }
}
