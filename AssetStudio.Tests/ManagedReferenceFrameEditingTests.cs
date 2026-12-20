using System;
using System.IO;
using System.Linq;
using AssetStudio.Editing;
using Xunit;

namespace AssetStudio.Tests;

public sealed partial class ManagedReferenceEditorRegressionTests
{
    [Theory]
    [InlineData("6000.7")]
    [InlineData("7000.0.0a22")]
    public void RealSharedTrees_RebuildRegistryFrameAndRewireHostWithoutChangingOtherRecords(string version)
    {
        var source = UnityFixtureCorpus.File($"{version}/fixture/StandaloneWindows64/lz4/fixture");
        using var temp = new TempTestDir("managed-frame-");
        using var manager = new AssetsManager { AutoLoadExternalDependencies = false };
        manager.LoadFiles(source);
        var file = Assert.Single(manager.assetsFileList);
        var host = Assert.Single(file.Objects.OfType<MonoBehaviour>(), m => m.ToType()!.Contains("intValue"));
        var layout = ManagedReferenceEditLayout.Resolve(file, host.serializedType!.m_Type!, host.ToType()!)!;
        Assert.Equal(3, layout.Version);
        var circle = Assert.Single(layout.Entries, p => Equals(p.Data["label"], "main"));
        var square = Assert.Single(layout.Entries, p => p.ClassName == "FixtureSquare");
        var other = Assert.Single(layout.Entries, p => Equals(p.Data["label"], "small"));
        long newId = layout.AllocateRid();
        var graphEdit = new ManagedReferenceEditSpec(
            [
                new(circle.Rid, DataJson: """{"radius":9.75,"label":"updated variable-length payload"}"""),
                new(newId, square.ClassName, square.NamespaceName, square.AssemblyName, """{"side":17,"values":[-7,5]}""")
            ],
            [new("shapes[2]", newId)]);
        var output = Path.Combine(temp.Root, "modified");
        byte[] before = new byte[checked((int)file.header.m_FileSize)];
        file.reader.Position = 0;
        file.reader.BaseStream.ReadExactly(before);
        var markedFieldOnly = MonoBehaviourFieldEditor.PatchSerializedFileBytes(before, host.m_PathID, [new("intValue", "872")]);
        Assert.Equal(before.Length, markedFieldOnly.Length);
        int[] changed = Enumerable.Range(0, before.Length).Where(i => before[i] != markedFieldOnly[i]).ToArray();
        Assert.NotEmpty(changed);
        Assert.InRange(changed[^1] - changed[0], 0, sizeof(int) - 1);
        Assert.Throws<InvalidDataException>(() => MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(
            before, host.m_PathID, new ManagedReferenceEditSpec([new(circle.Rid, Remove: true)])));
        var patched = MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(before, host.m_PathID, graphEdit);
        var restored = MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(patched, host.m_PathID,
            new ManagedReferenceEditSpec(
                [new(circle.Rid, DataJson: """{"radius":4.5,"label":"main"}"""), new(newId, Remove: true)],
                [new("shapes[2]", -2)]));
        Assert.Equal(before, restored);

        UnityFsEditEntries.Repack(source, output, _ => [new(file.fileName, patched)], UnityFsCompressionMode.Lz4);
        using var after = new AssetsManager { AutoLoadExternalDependencies = false };
        after.LoadFiles(output);
        var reopened = Assert.Single(after.assetsFileList);
        var editedHost = Assert.Single(reopened.Objects.OfType<MonoBehaviour>(), m => m.m_PathID == host.m_PathID);
        ManagedReferenceEditor.VerifyReadBack(editedHost, graphEdit);
        var parsed = editedHost.ToType()!;
        var result = ManagedReferenceEditLayout.Resolve(reopened, editedHost.serializedType!.m_Type!, parsed)!;
        Assert.Equal(host.ToType()!["intValue"], parsed["intValue"]);
        Assert.Equal(3, result.Entries.Single(p => p.Rid == square.Rid).Data["side"]);
        Assert.Equal("small", result.Entries.Single(p => p.Rid == other.Rid).Data["label"]);
        Assert.Contains(result.Links, l => l.FieldPath == "shapes[2]" && l.TargetRid == newId);
    }

    [Theory]
    [InlineData("6000.7")]
    [InlineData("7000.0.0a22")]
    public void RealSharedTrees_GenericEditsResizeFrameAndEditTheMarkedFieldInOnePass(string version)
    {
        var source = UnityFixtureCorpus.File($"{version}/fixture/StandaloneWindows64/lz4/fixture");
        using var temp = new TempTestDir("managed-field-");
        using var manager = new AssetsManager { AutoLoadExternalDependencies = false };
        manager.LoadFiles(source);
        var file = Assert.Single(manager.assetsFileList);
        var host = Assert.Single(file.Objects.OfType<MonoBehaviour>(), m => m.ToType()!.Contains("intValue"));
        var layout = ManagedReferenceEditLayout.Resolve(file, host.serializedType!.m_Type!, host.ToType()!)!;
        var circle = Assert.Single(layout.Entries, p => Equals(p.Data["label"], "main"));
        const string label = "edição de referência — 東京";
        string output = Path.Combine(temp.Root, "generic");
        MonoBehaviourFieldEditor.WriteBundleEditedCopy(source, file.fileName, host.m_PathID,
            [new("intValue", "872"), new(circle.Path + ".label", label)], output, UnityFsCompressionMode.Lz4HC);
        using var manager2 = new AssetsManager { AutoLoadExternalDependencies = false };
        manager2.LoadFiles(output);
        var reopened = Assert.Single(manager2.assetsFileList);
        var editedHost = Assert.Single(reopened.Objects.OfType<MonoBehaviour>(), m => m.m_PathID == host.m_PathID);
        var parsed = editedHost.ToType()!;
        var result = ManagedReferenceEditLayout.Resolve(reopened, editedHost.serializedType!.m_Type!, parsed)!;
        Assert.Equal(872, parsed["intValue"]);
        Assert.Equal(label, result.Entries.Single(p => p.Rid == circle.Rid).Data["label"]);
        Assert.Equal(layout.Links, result.Links);
        Assert.Equal(layout.Entries.Select(p => p.Rid), result.Entries.Select(p => p.Rid));
    }
}
