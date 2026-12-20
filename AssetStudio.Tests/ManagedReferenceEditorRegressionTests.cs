#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using Xunit;

namespace AssetStudio.Tests;

public sealed partial class ManagedReferenceEditorRegressionTests
{
    private const int Align4Flag = 0x4000;
    private const long TargetPathId = 1001L;

    [Fact]
    public void Unity60005_NestedGraph_RewiresSharedReferencesCyclesAndPolymorphicNodes()
    {
        string source = UnityFixtureCorpus.File("editor-roundtrip/6000.5/managed-references/graph-source");
        using var temp = new TempTestDir("as-managed-graph-");
        using var manager = new AssetsManager { AutoLoadExternalDependencies = false };
        manager.LoadFiles(source);
        var file = manager.assetsFileList.Single();
        var mono = file.Objects.OfType<MonoBehaviour>().Single();
        var original = ManagedReferenceEditLayout.Resolve(file, mono.serializedType!.m_Type!, mono.ToType()!)!;
        Assert.True(original.HasCycles);
        Assert.Equal(10, original.Links.Count);
        Assert.Equal(3, original.Links.Count(x => x.SourceRid == null && x.TargetRid == 101));
        Assert.Contains(original.Links, x => x.SourceRid == 101 && x.FieldPath == "group.children[1]" && x.TargetRid == -2);
        long newRid = original.AllocateRid();
        Assert.Equal(1, newRid);
        Assert.Equal(2, original.AllocateRid());
        using var bytes = new MemoryStream();
        file.reader.BaseStream.Position = 0;
        file.reader.BaseStream.CopyTo(bytes);
        byte[] before = bytes.ToArray();

        byte[] Patch(byte[] data, params ManagedReferenceRecordEdit[] records) =>
            MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(data, mono.m_PathID, new ManagedReferenceEditSpec(records));

        string Leaf(long child) => JsonSerializer.Serialize(new
        {
            next = new { rid = newRid },
            group = new { label = "edited", children = new[] { new { rid = child }, new { rid = -2L }, new { rid = child } } },
            radius = 9.5f
        });
        var change = new ManagedReferenceRecordEdit(101, "GraphLeaf", DataJson: Leaf(newRid));
        var create = new ManagedReferenceRecordEdit(newRid, "GraphBranch", "AssetStudioFixtures", "Assembly-CSharp",
            JsonSerializer.Serialize(new
            {
                next = new { rid = 101 },
                group = new { label = "created", children = new[] { new { rid = newRid }, new { rid = 202L } } },
                weight = 42
            }));
        Assert.Throws<InvalidDataException>(() => Patch(before, change, create with { AssemblyName = "Other.Assembly" }));
        Assert.Throws<InvalidDataException>(() => Patch(before, change, create with { NamespaceName = "Unknown" }));
        Assert.Throws<InvalidDataException>(() => Patch(before, change, create with { ClassName = "Unknown" }));
        Assert.Throws<InvalidDataException>(() => Patch(before, change, create with { Rid = -2 }));
        Assert.Throws<InvalidDataException>(() => Patch(before, change, create, create));
        var dangling = Assert.Throws<InvalidDataException>(() => Patch(before, change with { DataJson = Leaf(404) }, create));
        Assert.Contains("group.children[0]", dangling.Message);
        Assert.Contains("404", dangling.Message);

        byte[] edited = Patch(before, change, create);
        var after = Reopen("graph-edited", edited);
        Assert.True(after.HasCycles);
        Assert.Equal(3, after.Entries.Count());
        Assert.Equal(13, after.Links.Count);
        Assert.Equal(2, after.AllocateRid());
        Assert.Equal("GraphLeaf", after.Entries.Single(x => x.Rid == 101).ClassName);
        Assert.Equal(9.5f, after.Entries.Single(x => x.Rid == 101).Data["radius"]);
        Assert.Equal(2.25f, after.Entries.Single(x => x.Rid == 202).Data["radius"]);
        Assert.Equal(42, after.Entries.Single(x => x.Rid == newRid).Data["weight"]);
        Assert.Equal(3, after.Links.Count(x => x.SourceRid == 101 && x.TargetRid == newRid));
        Assert.Contains(after.Links, x => x.SourceRid == newRid && x.TargetRid == newRid);
        Assert.Equal(original.Links.Where(x => x.SourceRid != 101), after.Links.Where(x => x.SourceRid != 101 && x.SourceRid != newRid));
        var remove = new ManagedReferenceRecordEdit(newRid, Remove: true);
        Assert.Throws<InvalidDataException>(() => Patch(edited, remove));
        byte[] restored = Patch(edited, remove, new ManagedReferenceRecordEdit(101, "GraphBranch",
            DataJson: """{"next":{"rid":202},"group":{"label":"source","children":[{"rid":202},{"rid":-2},{"rid":202}]},"weight":17}"""));
        var reopened = Reopen("graph-restored", restored);
        Assert.Equal(original.Links, reopened.Links);
        Assert.Equal(before, restored);

        // The external Unity acceptance probe consumes these exact, checked bytes.
        if (Environment.GetEnvironmentVariable("ASSETSTUDIO_MANAGED_GRAPH_OUTPUT") is { Length: > 0 } output)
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

    // -------------------------------------------------------------------------
    // Bug 1: alignmentBaseOffset must be registryStart (not TargetInfo.byteStart)
    // -------------------------------------------------------------------------
    [Fact]
    public void UnalignedRegistryStart_RoundTripsExactByteSizeAndPadding()
    {
        var payloadSchema = MakePayloadSchema("Note",
            new TypeTreeNode("string", "label", 1, false),
            new TypeTreeNode("Array", "Array", 2, true) { m_MetaFlag = Align4Flag },
            new TypeTreeNode("int", "size", 3, false),
            new TypeTreeNode("char", "data", 3, false),
            new TypeTreeNode("int", "count", 1, false));

        var hostTree = MakeHostTree(
            registryVersion: 2,
            extraHostFields: new[]
            {
                // Single unaligned bool places ManagedReferencesRegistry at (byteStart + 1),
                // so (registryStart - byteStart) % 4 == 1!
                new TypeTreeNode("UInt8", "flagBeforeRegistry", 1, false)
            });

        byte[] objectBytes = BuildObjectBytes(ms =>
        {
            ms.WriteByte(1); // offset +0..+1 (unaligned!)
            long regBase = ms.Position;
            Assert.Equal(1, regBase % 4);
            WriteInt32LE(ms, 2); // version = 2
            WriteInt32LE(ms, 1); // count = 1
            WriteInt64LE(ms, 10); // rid = 10
            WriteAlignedStringLE(ms, "Note", 0);
            WriteAlignedStringLE(ms, "Game", 0);
            WriteAlignedStringLE(ms, "GameAsm", 0);
            WriteAlignedStringLE(ms, "ab", 0); // non-4-byte string
            WriteInt32LE(ms, 7);
        });

        byte[] fileBytes = BuildSerializedFileV22(
            hostTree,
            new[] { new RefTypeSpec("Note", "Game", "GameAsm", payloadSchema) },
            objectBytes);

        byte[] patched = MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(
            fileBytes,
            TargetPathId,
            new ManagedReferenceEditSpec(new[]
            {
                new ManagedReferenceRecordEdit(
                    10,
                    DataJson: "{\"label\":\"a\",\"count\":42}"),
                new ManagedReferenceRecordEdit(
                    11,
                    ClassName: "Note",
                    NamespaceName: "Game",
                    AssemblyName: "GameAsm",
                    DataJson: "{\"label\":\"abc\",\"count\":99}")
            }));

        var (sf, info, parsed) = ReadBackTarget(patched);
        Assert.Equal((byte)1, parsed["flagBeforeRegistry"]);
        var layout = ManagedReferenceEditLayout.Resolve(sf, hostTree, parsed)!;
        var r10 = layout.Entries.Single(x => x.Rid == 10);
        var r11 = layout.Entries.Single(x => x.Rid == 11);
        Assert.Equal("a", r10.Data["label"]);
        Assert.Equal(42, r10.Data["count"]);
        Assert.Equal("abc", r11.Data["label"]);
        Assert.Equal(99, r11.Data["count"]);
        Assert.True(info.byteSize > 0);
    }

    // -------------------------------------------------------------------------
    // Bug 2: WritePayload must fall back to host.ReferencedTypeResolver
    // -------------------------------------------------------------------------
    [Fact]
    public void WritePayload_UsesReferencedTypeResolverWhenRefTypesStripped()
    {
        var payloadSchema = MakePayloadSchema("Item",
            new TypeTreeNode("int", "value", 1, false),
            new TypeTreeNode("string", "tag", 1, false),
            new TypeTreeNode("Array", "Array", 2, true) { m_MetaFlag = Align4Flag },
            new TypeTreeNode("int", "size", 3, false),
            new TypeTreeNode("char", "data", 3, false));

        var hostTree = MakeHostTree(registryVersion: 2);
        hostTree.ReferencedTypeResolver = (cls, ns, asm) =>
            cls == "Item" && ns == "Game" && asm == "GameAsm" ? payloadSchema : null;

        byte[] objectBytes = BuildObjectBytes(ms =>
        {
            WriteInt32LE(ms, 2); // version = 2
            WriteInt32LE(ms, 1); // count = 1
            WriteInt64LE(ms, 5);
            WriteAlignedStringLE(ms, "Item", 0);
            WriteAlignedStringLE(ms, "Game", 0);
            WriteAlignedStringLE(ms, "GameAsm", 0);
            WriteInt32LE(ms, 123);
            WriteAlignedStringLE(ms, "old", 0);
        });

        // Empty m_RefTypes! Only hostTree.ReferencedTypeResolver can resolve "Item".
        byte[] fileBytes = BuildSerializedFileV22(
            hostTree,
            Array.Empty<RefTypeSpec>(),
            objectBytes);

        byte[] patched = MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(
            fileBytes,
            TargetPathId,
            new ManagedReferenceEditSpec(new[]
            {
                new ManagedReferenceRecordEdit(5, DataJson: "{\"value\":456,\"tag\":\"updated\"}"),
                new ManagedReferenceRecordEdit(6, "Item", "Game", "GameAsm", "{\"value\":789,\"tag\":\"added\"}")
            }),
            externalTypeTree: hostTree);

        var (sf, _, parsed) = ReadBackTarget(patched, externalTypeTree: hostTree);
        var layout = ManagedReferenceEditLayout.Resolve(sf, hostTree, parsed)!;
        Assert.Equal(456, layout.Entries.Single(x => x.Rid == 5).Data["value"]);
        Assert.Equal("updated", layout.Entries.Single(x => x.Rid == 5).Data["tag"]);
        Assert.Equal(789, layout.Entries.Single(x => x.Rid == 6).Data["value"]);
        Assert.Equal("added", layout.Entries.Single(x => x.Rid == 6).Data["tag"]);
    }

    // -------------------------------------------------------------------------
    // Bug 3a: refNodes[0] with m_MetaFlag = 0x4000 must align trailing unaligned field
    // -------------------------------------------------------------------------
    [Fact]
    public void ReferencedTypeRootAlign4_PadsTrailingUnalignedField()
    {
        var payloadSchema = MakePayloadSchema("Flags",
            rootAlign4: true,
            new TypeTreeNode("UInt8", "enabled", 1, false));

        var hostTree = MakeHostTree(registryVersion: 2);
        byte[] objectBytes = BuildObjectBytes(ms =>
        {
            WriteInt32LE(ms, 2);
            WriteInt32LE(ms, 1);
            WriteInt64LE(ms, 1);
            WriteAlignedStringLE(ms, "Flags", 0);
            WriteAlignedStringLE(ms, "Game", 0);
            WriteAlignedStringLE(ms, "GameAsm", 0);
            ms.WriteByte(1);
            Align4(ms, 0); // 3 padding bytes required by refNodes[0] Align4
        });

        byte[] fileBytes = BuildSerializedFileV22(
            hostTree,
            new[] { new RefTypeSpec("Flags", "Game", "GameAsm", payloadSchema) },
            objectBytes);

        byte[] patched = MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(
            fileBytes,
            TargetPathId,
            new ManagedReferenceEditSpec(new[]
            {
                new ManagedReferenceRecordEdit(1, DataJson: "{\"enabled\":0}"),
                new ManagedReferenceRecordEdit(2, "Flags", "Game", "GameAsm", "{\"enabled\":1}")
            }));

        var (sf, info, parsed) = ReadBackTarget(patched);
        // Header (4+4) + 2 * (rid 8 + "Flags" 12 + "Game" 8 + "GameAsm" 12 + aligned bool 4) = 8 + 88 = 96
        Assert.Equal(96u, info.byteSize);
        var layout = ManagedReferenceEditLayout.Resolve(sf, hostTree, parsed)!;
        Assert.Equal((byte)0, layout.Entries.Single(x => x.Rid == 1).Data["enabled"]);
        Assert.Equal((byte)1, layout.Entries.Single(x => x.Rid == 2).Data["enabled"]);
    }

    // -------------------------------------------------------------------------
    // Bug 3b: alignment flags on rid, RefIds/Array, and ManagedReferencesRegistry
    // -------------------------------------------------------------------------
    [Fact]
    public void RegistryContainerAndArrayAndRidAlignmentFlags_RoundTripExactByteSize()
    {
        var payloadSchema = MakePayloadSchema("ByteBox",
            rootAlign4: false,
            new TypeTreeNode("UInt8", "b", 1, false));

        var hostTree = MakeHostTree(
            registryVersion: 2,
            registryAlign4: true,
            versionAlign4: true,
            refIdsAlign4: true,
            arrayAlign4: true,
            ridAlign4: true,
            typeAlign4: true,
            dataAlign4: false,
            refObjAlign4: false);

        byte[] objectBytes = BuildObjectBytes(ms =>
        {
            WriteInt32LE(ms, 2);
            Align4(ms, 0);
            WriteInt32LE(ms, 1);
            WriteInt64LE(ms, 10);
            Align4(ms, 0);
            WriteAlignedStringLE(ms, "ByteBox", 0);
            WriteAlignedStringLE(ms, "Game", 0);
            WriteAlignedStringLE(ms, "GameAsm", 0);
            Align4(ms, 0);
            ms.WriteByte(0x0A); // unaligned byte! Array/Registry Align4 must pad +3 bytes after loop.
            Align4(ms, 0);
        });

        byte[] fileBytes = BuildSerializedFileV22(
            hostTree,
            new[] { new RefTypeSpec("ByteBox", "Game", "GameAsm", payloadSchema) },
            objectBytes);

        byte[] patched = MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(
            fileBytes,
            TargetPathId,
            new ManagedReferenceEditSpec(new[]
            {
                new ManagedReferenceRecordEdit(10, DataJson: "{\"b\":77}"),
                new ManagedReferenceRecordEdit(11, "ByteBox", "Game", "GameAsm", "{\"b\":88}")
            }));

        var (sf, info, parsed) = ReadBackTarget(patched);
        // After record 10's byte (no dataAlign/refObjAlign), record 11's rid starts at unaligned offset!
        // With RefIds/Array/Registry Align4, trailing byte of record 11 is padded to 4-byte boundary.
        Assert.Equal(0u, info.byteSize % 4u);
        var layout = ManagedReferenceEditLayout.Resolve(sf, hostTree, parsed)!;
        Assert.Equal((byte)77, layout.Entries.Single(x => x.Rid == 10).Data["b"]);
        Assert.Equal((byte)88, layout.Entries.Single(x => x.Rid == 11).Data["b"]);
    }

    // Big-endian SerializedFile v22: malformed little-endian payload version fails closed, valid big-endian payload round-trips.
    [Fact]
    public void BigEndianSerializedFile_RejectsMalformedEndianPayloadAndRoundTripsValidBigEndian()
    {
        var payloadSchema = MakePayloadSchema("Val",
            new TypeTreeNode("int", "x", 1, false));
        var hostTree = MakeHostTree(registryVersion: 2);

        byte[] malformedLeObjectBytes = BuildObjectBytes(ms =>
        {
            WriteInt32LE(ms, 2);
            WriteInt32LE(ms, 0);
        });

        byte[] malformedBeFileBytes = BuildSerializedFileV22(
            hostTree,
            new[] { new RefTypeSpec("Val", "Game", "GameAsm", payloadSchema) },
            malformedLeObjectBytes,
            bigEndianHeaderFlag: true);

        Assert.Throws<InvalidDataException>(() =>
            MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(
                malformedBeFileBytes,
                TargetPathId,
                new ManagedReferenceEditSpec(new[]
                {
                    new ManagedReferenceRecordEdit(1, "Val", "Game", "GameAsm", "{\"x\":1}")
                })));

        byte[] validBeObjectBytes = BuildObjectBytes(ms =>
        {
            WriteInt32(ms, 2, bigEndian: true);
            WriteInt32(ms, 0, bigEndian: true);
        });

        byte[] validBeFileBytes = BuildSerializedFileV22(
            hostTree,
            new[] { new RefTypeSpec("Val", "Game", "GameAsm", payloadSchema) },
            validBeObjectBytes,
            bigEndianHeaderFlag: true);

        byte[] patched = MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(
            validBeFileBytes,
            TargetPathId,
            new ManagedReferenceEditSpec(new[]
            {
                new ManagedReferenceRecordEdit(1, "Val", "Game", "GameAsm", "{\"x\":42}")
            }));

        var (sf, _, parsed) = ReadBackTarget(patched);
        Assert.Equal((byte)1, sf.header.m_Endianess);
        var layout = ManagedReferenceEditLayout.Resolve(sf, hostTree, parsed)!;
        Assert.Equal(42, layout.Entries.Single(x => x.Rid == 1).Data["x"]);
    }

    // -------------------------------------------------------------------------
    // Bug 4: v1 registry rules + type change without DataJson
    // -------------------------------------------------------------------------
    [Fact]
    public void RegistryV1_TypeSwitchTailAddTailRemoveAndRejectsMiddleRemoveAndNonSequentialAdd()
    {
        var schemaA = MakePayloadSchema("TypeA", new TypeTreeNode("int", "a", 1, false));
        var schemaB = MakePayloadSchema("TypeB", new TypeTreeNode("float", "b", 1, false));
        var hostTree = MakeHostTree(registryVersion: 1);

        byte[] objectBytes = BuildObjectBytes(ms =>
        {
            WriteInt32LE(ms, 1); // version = 1
            WriteV1Record(ms, "TypeA", "Game", "GameAsm", () => WriteInt32LE(ms, 10));
            WriteV1Record(ms, "TypeA", "Game", "GameAsm", () => WriteInt32LE(ms, 20));
            WriteV1Record(ms, "TypeA", "Game", "GameAsm", () => WriteInt32LE(ms, 30));
            WriteAlignedStringLE(ms, "Terminus", 0);
            WriteAlignedStringLE(ms, "UnityEngine.DMAT", 0);
            WriteAlignedStringLE(ms, "FAKE_ASM", 0);
        });

        byte[] fileBytes = BuildSerializedFileV22(
            hostTree,
            new[]
            {
                new RefTypeSpec("TypeA", "Game", "GameAsm", schemaA),
                new RefTypeSpec("TypeB", "Game", "GameAsm", schemaB)
            },
            objectBytes);

        // Middle remove (RID 1 while RID 2 survives) must fail closed
        Assert.Throws<InvalidDataException>(() =>
            MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(
                fileBytes,
                TargetPathId,
                new ManagedReferenceEditSpec(new[] { new ManagedReferenceRecordEdit(1, Remove: true) })));

        // Non-sequential add (RID 5 when count is 3) must fail closed
        Assert.Throws<InvalidDataException>(() =>
            MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(
                fileBytes,
                TargetPathId,
                new ManagedReferenceEditSpec(new[]
                {
                    new ManagedReferenceRecordEdit(5, "TypeB", "Game", "GameAsm", "{\"b\":1.5}")
                })));

        // Type change without DataJson must fail closed
        Assert.Throws<InvalidDataException>(() =>
            MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(
                fileBytes,
                TargetPathId,
                new ManagedReferenceEditSpec(new[]
                {
                    new ManagedReferenceRecordEdit(1, ClassName: "TypeB", NamespaceName: "Game", AssemblyName: "GameAsm", DataJson: null)
                })));

        // Valid type-switch on RID 1 + sequential tail Add (RID 3)
        byte[] added = MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(
            fileBytes,
            TargetPathId,
            new ManagedReferenceEditSpec(new[]
            {
                new ManagedReferenceRecordEdit(1, "TypeB", "Game", "GameAsm", "{\"b\":2.5}"),
                new ManagedReferenceRecordEdit(3, "TypeB", "Game", "GameAsm", "{\"b\":3.5}")
            }));

        var (sf1, _, parsed1) = ReadBackTarget(added);
        var layout1 = ManagedReferenceEditLayout.Resolve(sf1, hostTree, parsed1)!;
        Assert.Equal(4, layout1.Entries.Count());
        Assert.False(layout1.HasCycles);
        Assert.Empty(layout1.Links);
        Assert.Equal(4, layout1.AllocateRid());
        Assert.Equal("TypeB", layout1.Entries.Single(x => x.Rid == 1).ClassName);
        Assert.Equal(2.5f, layout1.Entries.Single(x => x.Rid == 1).Data["b"]);
        Assert.Equal(3.5f, layout1.Entries.Single(x => x.Rid == 3).Data["b"]);

        // Valid sequential tail Remove (RID 3)
        byte[] removedTail = MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(
            added,
            TargetPathId,
            new ManagedReferenceEditSpec(new[] { new ManagedReferenceRecordEdit(3, Remove: true) }));

        var (sf2, _, parsed2) = ReadBackTarget(removedTail);
        var layout2 = ManagedReferenceEditLayout.Resolve(sf2, hostTree, parsed2)!;
        Assert.Equal(new long[] { 0, 1, 2 }, layout2.Entries.Select(x => x.Rid).OrderBy(x => x));
    }

    [Fact]
    public void RegistryV2_TypeChangeWithoutDataJson_FailsClosed()
    {
        var schemaA = MakePayloadSchema("TypeA", new TypeTreeNode("int", "a", 1, false));
        var schemaB = MakePayloadSchema("TypeB", new TypeTreeNode("float", "b", 1, false));
        var hostTree = MakeHostTree(registryVersion: 2);

        byte[] objectBytes = BuildObjectBytes(ms =>
        {
            WriteInt32LE(ms, 2);
            WriteInt32LE(ms, 1);
            WriteInt64LE(ms, 100);
            WriteAlignedStringLE(ms, "TypeA", 0);
            WriteAlignedStringLE(ms, "Game", 0);
            WriteAlignedStringLE(ms, "GameAsm", 0);
            WriteInt32LE(ms, 42);
        });

        byte[] fileBytes = BuildSerializedFileV22(
            hostTree,
            new[]
            {
                new RefTypeSpec("TypeA", "Game", "GameAsm", schemaA),
                new RefTypeSpec("TypeB", "Game", "GameAsm", schemaB)
            },
            objectBytes);

        Assert.Throws<InvalidDataException>(() =>
            MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(
                fileBytes,
                TargetPathId,
                new ManagedReferenceEditSpec(new[]
                {
                    new ManagedReferenceRecordEdit(100, ClassName: "TypeB", DataJson: null)
                })));
    }

    // -------------------------------------------------------------------------
    // Bug 5: TypeTree-aware link detection (blocks internal links, no false positives)
    // -------------------------------------------------------------------------
    [Fact]
    public void RemoveValidation_BlocksInternalCrossRecordLinkAndAllowsOrdinaryHostRidField()
    {
        var nodeSchema = MakePayloadSchema("LinkNode",
            new TypeTreeNode("ManagedReference", "next", 1, false),
            new TypeTreeNode("SInt64", "rid", 2, false));
        var leafSchema = MakePayloadSchema("Leaf",
            new TypeTreeNode("int", "v", 1, false));

        var hostTree = MakeHostTree(
            registryVersion: 2,
            extraHostFields: new[]
            {
                // Ordinary SInt64 field named "rid" — NOT a ManagedReference link!
                new TypeTreeNode("SInt64", "rid", 1, false)
            });

        byte[] objectBytes = BuildObjectBytes(ms =>
        {
            WriteInt64LE(ms, 300); // ordinary host "rid" matching unused record 300
            WriteInt32LE(ms, 2);   // version = 2
            WriteInt32LE(ms, 3);   // count = 3
            // Record 100 (LinkNode) -> nested link to Record 200
            WriteInt64LE(ms, 100);
            WriteAlignedStringLE(ms, "LinkNode", 0);
            WriteAlignedStringLE(ms, "Game", 0);
            WriteAlignedStringLE(ms, "GameAsm", 0);
            WriteInt64LE(ms, 200);
            // Record 200 (Leaf) — referenced by Record 100
            WriteInt64LE(ms, 200);
            WriteAlignedStringLE(ms, "Leaf", 0);
            WriteAlignedStringLE(ms, "Game", 0);
            WriteAlignedStringLE(ms, "GameAsm", 0);
            WriteInt32LE(ms, 2);
            // Record 300 (Leaf) — NOT referenced by any ManagedReference link
            WriteInt64LE(ms, 300);
            WriteAlignedStringLE(ms, "Leaf", 0);
            WriteAlignedStringLE(ms, "Game", 0);
            WriteAlignedStringLE(ms, "GameAsm", 0);
            WriteInt32LE(ms, 3);
        });

        byte[] fileBytes = BuildSerializedFileV22(
            hostTree,
            new[]
            {
                new RefTypeSpec("LinkNode", "Game", "GameAsm", nodeSchema),
                new RefTypeSpec("Leaf", "Game", "GameAsm", leafSchema)
            },
            objectBytes);

        // Removing Record 200 MUST be blocked because surviving Record 100 links to it!
        Assert.Throws<InvalidDataException>(() =>
            MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(
                fileBytes,
                TargetPathId,
                new ManagedReferenceEditSpec(new[] { new ManagedReferenceRecordEdit(200, Remove: true) })));

        // Removing Record 300 MUST succeed even though ordinary host SInt64 field "rid" == 300!
        byte[] patched = MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(
            fileBytes,
            TargetPathId,
            new ManagedReferenceEditSpec(new[] { new ManagedReferenceRecordEdit(300, Remove: true) }));

        var (sf, _, parsed) = ReadBackTarget(patched);
        Assert.Equal(300L, parsed["rid"]);
        var layout = ManagedReferenceEditLayout.Resolve(sf, hostTree, parsed)!;
        Assert.Equal(new long[] { 100, 200 }, layout.Entries.Select(x => x.Rid).OrderBy(x => x));
        Assert.False(layout.HasCycles);
        Assert.Equal(new ManagedReferenceEditLayout.Link(100, "next", 200), Assert.Single(layout.Links));
    }

    // -------------------------------------------------------------------------
    // Bug 6: Preserve untouched sibling records byte-for-byte
    // -------------------------------------------------------------------------
    [Fact]
    public void UntouchedSibling_WithNestedManagedLinkAndNaN_PreservedByteForByte()
    {
        const uint customQuietNanBits = 0x7FC01234u;
        var simpleSchema = MakePayloadSchema("Simple",
            new TypeTreeNode("int", "n", 1, false));
        var complexSchema = MakePayloadSchema("Complex",
            new TypeTreeNode("ManagedReference", "child", 1, false),
            new TypeTreeNode("SInt64", "rid", 2, false),
            new TypeTreeNode("float", "nanValue", 1, false));

        var hostTree = MakeHostTree(registryVersion: 2);
        byte[] objectBytes = BuildObjectBytes(ms =>
        {
            WriteInt32LE(ms, 2); // version = 2
            WriteInt32LE(ms, 2); // count = 2
            // Record 1 (editable Simple)
            WriteInt64LE(ms, 1);
            WriteAlignedStringLE(ms, "Simple", 0);
            WriteAlignedStringLE(ms, "Game", 0);
            WriteAlignedStringLE(ms, "GameAsm", 0);
            WriteInt32LE(ms, 11);
            // Record 2 (untouched Complex with nested link + non-canonical NaN bit pattern)
            WriteInt64LE(ms, 2);
            WriteAlignedStringLE(ms, "Complex", 0);
            WriteAlignedStringLE(ms, "Game", 0);
            WriteAlignedStringLE(ms, "GameAsm", 0);
            WriteInt64LE(ms, 1); // nested ManagedReference link to RID 1
            WriteUInt32LE(ms, customQuietNanBits);
        });

        byte[] fileBytes = BuildSerializedFileV22(
            hostTree,
            new[]
            {
                new RefTypeSpec("Simple", "Game", "GameAsm", simpleSchema),
                new RefTypeSpec("Complex", "Game", "GameAsm", complexSchema)
            },
            objectBytes);

        byte[] patched = MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(
            fileBytes,
            TargetPathId,
            new ManagedReferenceEditSpec(new[]
            {
                new ManagedReferenceRecordEdit(1, DataJson: "{\"n\":999}")
            }));

        var (sf, info, parsed) = ReadBackTarget(patched);
        var layout = ManagedReferenceEditLayout.Resolve(sf, hostTree, parsed)!;
        Assert.Equal(999, layout.Entries.Single(x => x.Rid == 1).Data["n"]);
        var complex = layout.Entries.Single(x => x.Rid == 2);
        Assert.Equal(1L, Assert.IsType<OrderedDictionary>(complex.Data["child"])["rid"]);
        Assert.True(float.IsNaN(Assert.IsType<float>(complex.Data["nanValue"])));

        // Verify the exact 4 bytes of the non-canonical quiet NaN survived verbatim at the tail of the object!
        uint tailBits = BinaryPrimitives.ReadUInt32LittleEndian(
            patched.AsSpan(checked((int)(info.byteStart + info.byteSize - 4)), 4));
        Assert.Equal(customQuietNanBits, tailBits);
    }

    [Fact]
    public void UntouchedSibling_WithNullOrEmptyClassRecord_PreservedWithoutCrash()
    {
        var simpleSchema = MakePayloadSchema("Simple",
            new TypeTreeNode("int", "n", 1, false));
        var hostTree = MakeHostTree(registryVersion: 2);

        byte[] objectBytes = BuildObjectBytes(ms =>
        {
            WriteInt32LE(ms, 2);
            WriteInt32LE(ms, 3);
            // Editable record
            WriteInt64LE(ms, 10);
            WriteAlignedStringLE(ms, "Simple", 0);
            WriteAlignedStringLE(ms, "Game", 0);
            WriteAlignedStringLE(ms, "GameAsm", 0);
            WriteInt32LE(ms, 5);
            // Null sentinel record (rid == -2, empty class)
            WriteInt64LE(ms, -2);
            WriteAlignedStringLE(ms, "", 0);
            WriteAlignedStringLE(ms, "", 0);
            WriteAlignedStringLE(ms, "", 0);
            // Non-(-2) empty-class record
            WriteInt64LE(ms, 50);
            WriteAlignedStringLE(ms, "", 0);
            WriteAlignedStringLE(ms, "", 0);
            WriteAlignedStringLE(ms, "", 0);
        });

        byte[] fileBytes = BuildSerializedFileV22(
            hostTree,
            new[] { new RefTypeSpec("Simple", "Game", "GameAsm", simpleSchema) },
            objectBytes);

        byte[] patched = MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(
            fileBytes,
            TargetPathId,
            new ManagedReferenceEditSpec(new[]
            {
                new ManagedReferenceRecordEdit(10, DataJson: "{\"n\":123}")
            }));

        var (_, _, parsed) = ReadBackTarget(patched);
        var reg = Assert.IsType<OrderedDictionary>(parsed["references"]);
        var refIds = Assert.IsAssignableFrom<IList>(reg["RefIds"]);
        Assert.Equal(3, refIds.Count);
        var r10 = refIds.Cast<OrderedDictionary>().Single(r => (long)r["rid"]! == 10L);
        Assert.Equal(123, Assert.IsType<OrderedDictionary>(r10["data"])["n"]);
        Assert.Contains(refIds.Cast<OrderedDictionary>(), r => (long)r["rid"]! == -2L);
        Assert.Contains(refIds.Cast<OrderedDictionary>(), r => (long)r["rid"]! == 50L);
    }

    // -------------------------------------------------------------------------
    // Bug 8: StructuredEditWorkbenchViewModel extracts ManagedReference link fields
    // -------------------------------------------------------------------------
    [Fact]
    public void WorkbenchViewModel_Real60005Fixture_ExtractsManagedReferenceLinkFields()
    {
        string fixturePath = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
        using var temp = new TempTestDir("as-wb-managed-links-");
        string copy = Path.Combine(temp.Root, "fixture.bundle");
        File.Copy(fixturePath, copy, overwrite: true);

        long richMonoPathId;
        using (var mgr = new AssetsManager { AutoLoadExternalDependencies = false })
        {
            mgr.LoadFiles(copy);
            var sf = mgr.assetsFileList.Single();
            var mono = sf.Objects.OfType<MonoBehaviour>().First(mb =>
            {
                var t = mb.ToType();
                return t != null && t.Contains("shape") && t.Contains("shapes") && t.Contains("references");
            });
            richMonoPathId = mono.m_PathID;
        }

        using var vm = new StructuredEditWorkbenchViewModel(
            initialContainerFilePath: copy,
            journalDirectoryPath: Path.Combine(temp.Root, "journals"));
        Assert.True(vm.ProbeContainer());
        var entry = vm.EditableObjects.Single(o => o.PathId == richMonoPathId);
        vm.SelectedObject = entry;

        Assert.Contains(vm.EditableFields, f => f.FieldPath == "shape.rid");
        Assert.Contains(vm.EditableFields, f => f.FieldPath == "shapes[0].rid");
    }

    [Fact]
    public void RegistryV2_AtomicRemoveAddAndHostLinkRewireWithCycles_SucceedsAndVerifies()
    {
        var linkNodeSchema = MakePayloadSchema("LinkNode",
            new TypeTreeNode("ManagedReference", "next", 1, false),
            new TypeTreeNode("SInt64", "rid", 2, false) { m_ByteSize = 8 },
            new TypeTreeNode("string", "tag", 1, false),
            new TypeTreeNode("Array", "Array", 2, true) { m_MetaFlag = Align4Flag },
            new TypeTreeNode("int", "size", 3, false) { m_ByteSize = 4 },
            new TypeTreeNode("char", "data", 3, false) { m_ByteSize = 1 });

        var hostTree = MakeHostTree(
            registryVersion: 2,
            extraHostFields: new[]
            {
                new TypeTreeNode("ManagedReference", "primary", 1, false),
                new TypeTreeNode("SInt64", "rid", 2, false) { m_ByteSize = 8 },
                new TypeTreeNode("vector", "aliases", 1, false),
                new TypeTreeNode("Array", "Array", 2, true) { m_MetaFlag = Align4Flag },
                new TypeTreeNode("int", "size", 3, false) { m_ByteSize = 4 },
                new TypeTreeNode("ManagedReference", "data", 3, false),
                new TypeTreeNode("SInt64", "rid", 4, false) { m_ByteSize = 8 },
                new TypeTreeNode("Holder", "holder", 1, false),
                new TypeTreeNode("ManagedReference", "target", 2, false),
                new TypeTreeNode("SInt64", "rid", 3, false) { m_ByteSize = 8 }
            });

        byte[] objectBytes = BuildObjectBytes(ms =>
        {
            WriteInt64LE(ms, 200);
            WriteInt32LE(ms, 2);
            WriteInt64LE(ms, 100);
            WriteInt64LE(ms, 200);
            WriteInt64LE(ms, 200);

            WriteInt32LE(ms, 2);
            WriteInt32LE(ms, 2);
            WriteInt64LE(ms, 100);
            WriteAlignedStringLE(ms, "LinkNode", 0);
            WriteAlignedStringLE(ms, "Game", 0);
            WriteAlignedStringLE(ms, "GameAsm", 0);
            WriteInt64LE(ms, 200);
            WriteAlignedStringLE(ms, "n100", 0);

            WriteInt64LE(ms, 200);
            WriteAlignedStringLE(ms, "LinkNode", 0);
            WriteAlignedStringLE(ms, "Game", 0);
            WriteAlignedStringLE(ms, "GameAsm", 0);
            WriteInt64LE(ms, 100);
            WriteAlignedStringLE(ms, "n200", 0);
        });

        byte[] fileBytes = BuildSerializedFileV22(
            hostTree,
            new[] { new RefTypeSpec("LinkNode", "Game", "GameAsm", linkNodeSchema) },
            objectBytes);

        // Removing a RID still referenced by host links without rewiring must fail closed.
        Assert.Throws<InvalidDataException>(() =>
            MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(
                fileBytes,
                TargetPathId,
                new ManagedReferenceEditSpec(new[]
                {
                    new ManagedReferenceRecordEdit(100, DataJson: """{"next":{"rid":100},"tag":"n100"}"""),
                    new ManagedReferenceRecordEdit(200, Remove: true)
                })));

        // Atomic remove + host-link rewiring to an existing node and Null.
        byte[] afterRemove = MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(
            fileBytes,
            TargetPathId,
            new ManagedReferenceEditSpec(
                new[]
                {
                    new ManagedReferenceRecordEdit(100, DataJson: """{"next":{"rid":100},"tag":"n100-self"}"""),
                    new ManagedReferenceRecordEdit(200, Remove: true)
                },
                new[]
                {
                    new ManagedReferenceHostLinkEdit("primary", 100),
                    new ManagedReferenceHostLinkEdit("aliases[1]", -2),
                    new ManagedReferenceHostLinkEdit("holder.target", 100)
                }));

        var (sf1, _, parsed1) = ReadBackTarget(afterRemove);
        var layout1 = ManagedReferenceEditLayout.Resolve(sf1, hostTree, parsed1)!;
        Assert.Equal(new[] { 100L }, layout1.Entries.Select(e => e.Rid));
        Assert.True(layout1.HasCycles);
        Assert.Equal("n100-self", layout1.Entries.Single(e => e.Rid == 100).Data["tag"]);
        Assert.Contains(layout1.Links, l => l.SourceRid == null && l.FieldPath == "primary" && l.TargetRid == 100);
        Assert.Contains(layout1.Links, l => l.SourceRid == null && l.FieldPath == "aliases[0]" && l.TargetRid == 100);
        Assert.Contains(layout1.Links, l => l.SourceRid == null && l.FieldPath == "aliases[1]" && l.TargetRid == -2);
        Assert.Contains(layout1.Links, l => l.SourceRid == null && l.FieldPath == "holder.target" && l.TargetRid == 100);

        // Atomic add + host-link rewiring to the newly added node.
        byte[] afterAdd = MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(
            afterRemove,
            TargetPathId,
            new ManagedReferenceEditSpec(
                new[]
                {
                    new ManagedReferenceRecordEdit(300, "LinkNode", "Game", "GameAsm", """{"next":{"rid":100},"tag":"n300"}""")
                },
                new[]
                {
                    new ManagedReferenceHostLinkEdit("aliases[1]", 300)
                }));

        var (sf2, _, parsed2) = ReadBackTarget(afterAdd);
        var layout2 = ManagedReferenceEditLayout.Resolve(sf2, hostTree, parsed2)!;
        Assert.Equal(new[] { 100L, 300L }, layout2.Entries.Select(e => e.Rid).OrderBy(x => x));
        Assert.Contains(layout2.Links, l => l.SourceRid == null && l.FieldPath == "aliases[1]" && l.TargetRid == 300);
        Assert.Contains(layout2.Links, l => l.SourceRid == 300 && l.FieldPath == "next" && l.TargetRid == 100);

        // Simultaneous add + remove + update + host-link rewiring + cycle.
        byte[] afterSwap = MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(
            afterAdd,
            TargetPathId,
            new ManagedReferenceEditSpec(
                new[]
                {
                    new ManagedReferenceRecordEdit(100, DataJson: """{"next":{"rid":400},"tag":"n100-cycle"}"""),
                    new ManagedReferenceRecordEdit(300, Remove: true),
                    new ManagedReferenceRecordEdit(400, "LinkNode", "Game", "GameAsm", """{"next":{"rid":100},"tag":"n400"}""")
                },
                new[]
                {
                    new ManagedReferenceHostLinkEdit("primary", 400),
                    new ManagedReferenceHostLinkEdit("aliases[1]", 400),
                    new ManagedReferenceHostLinkEdit("holder.target", -2)
                }));

        var (sf3, _, parsed3) = ReadBackTarget(afterSwap);
        var layout3 = ManagedReferenceEditLayout.Resolve(sf3, hostTree, parsed3)!;
        Assert.Equal(new[] { 100L, 400L }, layout3.Entries.Select(e => e.Rid).OrderBy(x => x));
        Assert.True(layout3.HasCycles);
        Assert.Equal("n100-cycle", layout3.Entries.Single(e => e.Rid == 100).Data["tag"]);
        Assert.Equal("n400", layout3.Entries.Single(e => e.Rid == 400).Data["tag"]);
        Assert.Contains(layout3.Links, l => l.SourceRid == null && l.FieldPath == "primary" && l.TargetRid == 400);
        Assert.Contains(layout3.Links, l => l.SourceRid == null && l.FieldPath == "aliases[0]" && l.TargetRid == 100);
        Assert.Contains(layout3.Links, l => l.SourceRid == null && l.FieldPath == "aliases[1]" && l.TargetRid == 400);
        Assert.Contains(layout3.Links, l => l.SourceRid == null && l.FieldPath == "holder.target" && l.TargetRid == -2);
        Assert.Contains(layout3.Links, l => l.SourceRid == 100 && l.FieldPath == "next" && l.TargetRid == 400);
        Assert.Contains(layout3.Links, l => l.SourceRid == 400 && l.FieldPath == "next" && l.TargetRid == 100);

        // Host-link-only edit preserves the registry untouched.
        byte[] afterHostOnly = MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(
            afterSwap,
            TargetPathId,
            new ManagedReferenceEditSpec(
                Array.Empty<ManagedReferenceRecordEdit>(),
                new[]
                {
                    new ManagedReferenceHostLinkEdit("holder.target", 100)
                }));

        var (sf4, _, parsed4) = ReadBackTarget(afterHostOnly);
        var layout4 = ManagedReferenceEditLayout.Resolve(sf4, hostTree, parsed4)!;
        Assert.Equal(new[] { 100L, 400L }, layout4.Entries.Select(e => e.Rid).OrderBy(x => x));
        Assert.Contains(layout4.Links, l => l.SourceRid == null && l.FieldPath == "holder.target" && l.TargetRid == 100);
    }

    [Fact]
    public void RegistryV1_AtomicTailRemoveAndHostLinkRewireToNull_SucceedsAndVerifies()
    {
        var linkSchema = MakePayloadSchema("LinkV1",
            new TypeTreeNode("ManagedReference", "next", 1, false),
            new TypeTreeNode("int", "id", 2, false) { m_ByteSize = 4 });

        var hostTree = MakeHostTree(
            registryVersion: 1,
            extraHostFields: new[]
            {
                new TypeTreeNode("ManagedReference", "primary", 1, false),
                new TypeTreeNode("int", "id", 2, false) { m_ByteSize = 4 },
                new TypeTreeNode("ManagedReference", "secondary", 1, false),
                new TypeTreeNode("int", "id", 2, false) { m_ByteSize = 4 }
            });

        byte[] objectBytes = BuildObjectBytes(ms =>
        {
            WriteInt32LE(ms, 0);
            WriteInt32LE(ms, 1);
            WriteInt32LE(ms, 1);
            WriteV1Record(ms, "LinkV1", "Game", "GameAsm", () => WriteInt32LE(ms, 1));
            WriteV1Record(ms, "LinkV1", "Game", "GameAsm", () => WriteInt32LE(ms, 0));
            WriteAlignedStringLE(ms, "Terminus", 0);
            WriteAlignedStringLE(ms, "UnityEngine.DMAT", 0);
            WriteAlignedStringLE(ms, "FAKE_ASM", 0);
        });

        byte[] fileBytes = BuildSerializedFileV22(
            hostTree,
            new[] { new RefTypeSpec("LinkV1", "Game", "GameAsm", linkSchema) },
            objectBytes);

        byte[] patched = MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(
            fileBytes,
            TargetPathId,
            new ManagedReferenceEditSpec(
                new[]
                {
                    new ManagedReferenceRecordEdit(0, DataJson: """{"next":{"id":-2}}"""),
                    new ManagedReferenceRecordEdit(1, Remove: true)
                },
                new[]
                {
                    new ManagedReferenceHostLinkEdit("secondary", -2)
                }));

        var (sf, _, parsed) = ReadBackTarget(patched);
        var layout = ManagedReferenceEditLayout.Resolve(sf, hostTree, parsed)!;
        Assert.Equal(1, layout.Version);
        Assert.Equal(new[] { 0L }, layout.Entries.Select(e => e.Rid));
        Assert.Contains(layout.Links, l => l.SourceRid == null && l.FieldPath == "primary" && l.TargetRid == 0);
        Assert.Contains(layout.Links, l => l.SourceRid == null && l.FieldPath == "secondary" && l.TargetRid == -2);
        Assert.Contains(layout.Links, l => l.SourceRid == 0 && l.FieldPath == "next" && l.TargetRid == -2);

        var graph = new ManagedReferenceGraphViewModel(layout, layout, null);
        Assert.Equal(-2L, graph.Nodes[0].Fields.Single(f => f.Path == "secondary").Target!.Rid);
        Assert.Equal(-2L, graph.Nodes.Single(n => n.Rid == 0L).Fields.Single(f => f.Path == "next").Target!.Rid);
    }

    // =========================================================================
    // Helpers: Minimal Unity SerializedFile v22 builder & reader
    // =========================================================================
    private sealed record RefTypeSpec(string ClassName, string Namespace, string Assembly, TypeTree TypeTree);

    private static TypeTree MakePayloadSchema(string rootType, params TypeTreeNode[] children)
        => MakePayloadSchema(rootType, rootAlign4: false, children);

    private static TypeTree MakePayloadSchema(string rootType, bool rootAlign4, params TypeTreeNode[] children)
    {
        var nodes = new List<TypeTreeNode>
        {
            new TypeTreeNode(rootType, "Base", 0, false) { m_MetaFlag = rootAlign4 ? Align4Flag : 0 }
        };
        nodes.AddRange(children);
        return new TypeTree { m_Nodes = nodes };
    }

    private static TypeTree MakeHostTree(
        int registryVersion,
        IReadOnlyList<TypeTreeNode>? extraHostFields = null,
        bool registryAlign4 = false,
        bool versionAlign4 = false,
        bool refIdsAlign4 = false,
        bool arrayAlign4 = false,
        bool ridAlign4 = false,
        bool typeAlign4 = false,
        bool dataAlign4 = false,
        bool refObjAlign4 = false)
    {
        var nodes = new List<TypeTreeNode>
        {
            new TypeTreeNode("MonoBehaviour", "Base", 0, false)
        };
        if (extraHostFields != null)
            nodes.AddRange(extraHostFields);

        nodes.Add(new TypeTreeNode("ManagedReferencesRegistry", "references", 1, false)
        {
            m_MetaFlag = registryAlign4 ? Align4Flag : 0
        });
        nodes.Add(new TypeTreeNode("int", "version", 2, false)
        {
            m_ByteSize = 4,
            m_MetaFlag = versionAlign4 ? Align4Flag : 0
        });

        if (registryVersion == 2)
        {
            nodes.Add(new TypeTreeNode("vector", "RefIds", 2, false) { m_MetaFlag = refIdsAlign4 ? Align4Flag : 0 });
            nodes.Add(new TypeTreeNode("Array", "Array", 3, true) { m_MetaFlag = arrayAlign4 ? Align4Flag : 0 });
            nodes.Add(new TypeTreeNode("int", "size", 4, false) { m_ByteSize = 4 });
            nodes.Add(new TypeTreeNode("ReferencedObject", "data", 4, false) { m_MetaFlag = refObjAlign4 ? Align4Flag : 0 });
            nodes.Add(new TypeTreeNode("SInt64", "rid", 5, false) { m_ByteSize = 8, m_MetaFlag = ridAlign4 ? Align4Flag : 0 });
            AddReferencedTypeAndDataNodes(nodes, level: 5, typeAlign4, dataAlign4);
        }
        else
        {
            nodes.Add(new TypeTreeNode("ReferencedObject", "00000000", 2, false) { m_MetaFlag = refObjAlign4 ? Align4Flag : 0 });
            AddReferencedTypeAndDataNodes(nodes, level: 3, typeAlign4, dataAlign4);
        }

        return new TypeTree { m_Nodes = nodes };
    }

    private static void AddReferencedTypeAndDataNodes(
        List<TypeTreeNode> nodes,
        int level,
        bool typeAlign4,
        bool dataAlign4)
    {
        nodes.Add(new TypeTreeNode("ReferencedManagedType", "type", level, false) { m_MetaFlag = typeAlign4 ? Align4Flag : 0 });
        AddStringField(nodes, "class", level + 1);
        AddStringField(nodes, "ns", level + 1);
        AddStringField(nodes, "asm", level + 1);
        nodes.Add(new TypeTreeNode("ReferencedObjectData", "data", level, false) { m_MetaFlag = dataAlign4 ? Align4Flag : 0 });
    }

    private static void AddStringField(List<TypeTreeNode> nodes, string name, int level)
    {
        nodes.Add(new TypeTreeNode("string", name, level, false));
        nodes.Add(new TypeTreeNode("Array", "Array", level + 1, true) { m_MetaFlag = Align4Flag });
        nodes.Add(new TypeTreeNode("int", "size", level + 2, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("char", "data", level + 2, false) { m_ByteSize = 1 });
    }

    private static (SerializedFile File, ObjectInfo Info, OrderedDictionary Parsed) ReadBackTarget(
        byte[] fileBytes,
        TypeTree? externalTypeTree = null)
    {
        using var ms = new MemoryStream(fileBytes, writable: false);
        using var fr = FileReader.OpenPlain("test_readback.assets", ms);
        var sf = new SerializedFile(fr, new AssetsManager { AutoLoadExternalDependencies = false });
        var info = sf.m_Objects.Single(o => o.m_PathID == TargetPathId);
        var tree = externalTypeTree ?? info.serializedType!.m_Type!;
        var reader = new ObjectReader(fr, sf, info);
        reader.Reset();
        var parsed = TypeTreeHelper.ReadType(tree, reader);
        Assert.Equal(info.byteSize, (uint)(reader.Position - info.byteStart));
        return (sf, info, parsed);
    }

    private static byte[] BuildSerializedFileV22(
        TypeTree hostTree,
        IReadOnlyList<RefTypeSpec> refTypes,
        byte[] objectBytes,
        bool bigEndianHeaderFlag = false)
    {
        using var meta = new MemoryStream();
        WriteCString(meta, "2022.3.16f1");
        WriteInt32(meta, 19, bigEndianHeaderFlag); // StandaloneWindows64
        meta.WriteByte(1);      // m_EnableTypeTree = true

        // m_Types (1 entry: MonoBehaviour, classID 114)
        WriteInt32(meta, 1, bigEndianHeaderFlag);
        WriteSerializedType(meta, classId: 114, isRefType: false, hostTree, null, null, null, bigEndianHeaderFlag);

        // m_Objects (1 entry)
        WriteInt32(meta, 1, bigEndianHeaderFlag);
        Align4(meta, 0);
        WriteInt64(meta, TargetPathId, bigEndianHeaderFlag);
        WriteInt64(meta, 0, bigEndianHeaderFlag); // byteStart relative to dataOffset
        WriteUInt32(meta, checked((uint)objectBytes.Length), bigEndianHeaderFlag);
        WriteInt32(meta, 0, bigEndianHeaderFlag); // typeId

        // m_ScriptTypes (0), m_Externals (0)
        WriteInt32(meta, 0, bigEndianHeaderFlag);
        WriteInt32(meta, 0, bigEndianHeaderFlag);

        // m_RefTypes
        WriteInt32(meta, refTypes.Count, bigEndianHeaderFlag);
        foreach (var rt in refTypes)
            WriteSerializedType(meta, classId: 114, isRefType: true, rt.TypeTree, rt.ClassName, rt.Namespace, rt.Assembly, bigEndianHeaderFlag);

        // userInformation
        WriteCString(meta, string.Empty);

        byte[] metaBytes = meta.ToArray();
        const int headerSize = 48; // v22 header size
        long dataOffset = headerSize + metaBytes.Length;
        dataOffset = (dataOffset + 7L) & ~7L;
        long totalFileSize = dataOffset + objectBytes.Length;

        using var file = new MemoryStream();
        // v22 header (legacy 20 bytes + 28 bytes large-file fields = 48 bytes)
        WriteUInt32BE(file, 0); // legacy m_MetadataSize
        WriteUInt32BE(file, 0); // legacy m_FileSize
        WriteUInt32BE(file, 22); // m_Version = 22
        WriteUInt32BE(file, 0); // legacy m_DataOffset
        file.WriteByte(bigEndianHeaderFlag ? (byte)1 : (byte)0); // m_Endianess
        file.Write(new byte[3]); // m_Reserved
        WriteUInt32BE(file, checked((uint)metaBytes.Length));
        WriteInt64BE(file, totalFileSize);
        WriteInt64BE(file, dataOffset);
        WriteInt64BE(file, 0);
        file.Write(metaBytes);
        while (file.Position < dataOffset)
            file.WriteByte(0);
        file.Write(objectBytes);
        return file.ToArray();
    }

    private static void WriteSerializedType(
        MemoryStream ms,
        int classId,
        bool isRefType,
        TypeTree tree,
        string? cls,
        string? ns,
        string? asm,
        bool bigEndian = false)
    {
        WriteInt32(ms, classId, bigEndian);
        ms.WriteByte(0); // m_IsStrippedType
        WriteInt16(ms, isRefType ? (short)-1 : (short)0, bigEndian); // m_ScriptTypeIndex
        if (classId == 114)
            ms.Write(new byte[16]); // m_ScriptID
        ms.Write(new byte[16]); // m_OldTypeHash
        WriteTypeTreeBlob(ms, tree, bigEndian);
        if (isRefType)
        {
            WriteCString(ms, cls ?? string.Empty);
            WriteCString(ms, ns ?? string.Empty);
            WriteCString(ms, asm ?? string.Empty);
        }
        else
        {
            WriteInt32(ms, 0, bigEndian); // m_TypeDependencies count
        }
    }

    private static void WriteTypeTreeBlob(MemoryStream ms, TypeTree tree, bool bigEndian = false)
    {
        var nodes = tree.m_Nodes;
        var stringOffsets = new Dictionary<string, uint>(StringComparer.Ordinal);
        using var strBuf = new MemoryStream();
        uint GetOffset(string s)
        {
            if (stringOffsets.TryGetValue(s, out uint off))
                return off;
            off = checked((uint)strBuf.Position);
            var bytes = Encoding.UTF8.GetBytes(s);
            strBuf.Write(bytes);
            strBuf.WriteByte(0);
            stringOffsets[s] = off;
            return off;
        }

        var nodeOffsets = nodes.Select(n => (Type: GetOffset(n.m_Type), Name: GetOffset(n.m_Name))).ToArray();
        WriteInt32(ms, nodes.Count, bigEndian);
        WriteInt32(ms, checked((int)strBuf.Length), bigEndian);
        for (int i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            WriteUInt16(ms, (ushort)(n.m_Version == 0 ? 1 : n.m_Version), bigEndian);
            ms.WriteByte((byte)n.m_Level);
            ms.WriteByte((byte)n.m_TypeFlags);
            WriteUInt32(ms, nodeOffsets[i].Type, bigEndian);
            WriteUInt32(ms, nodeOffsets[i].Name, bigEndian);
            WriteInt32(ms, n.m_ByteSize == 0 ? GetDefaultByteSize(n.m_Type) : n.m_ByteSize, bigEndian);
            WriteInt32(ms, i, bigEndian);
            WriteInt32(ms, n.m_MetaFlag, bigEndian);
            WriteUInt64(ms, n.m_RefTypeHash, bigEndian);
        }
        ms.Write(strBuf.ToArray());
    }

    private static void WriteInt16(MemoryStream ms, short v, bool bigEndian)
    {
        Span<byte> b = stackalloc byte[2];
        if (bigEndian) BinaryPrimitives.WriteInt16BigEndian(b, v);
        else BinaryPrimitives.WriteInt16LittleEndian(b, v);
        ms.Write(b);
    }

    private static void WriteUInt16(MemoryStream ms, ushort v, bool bigEndian)
    {
        Span<byte> b = stackalloc byte[2];
        if (bigEndian) BinaryPrimitives.WriteUInt16BigEndian(b, v);
        else BinaryPrimitives.WriteUInt16LittleEndian(b, v);
        ms.Write(b);
    }

    private static void WriteInt32(MemoryStream ms, int v, bool bigEndian)
    {
        Span<byte> b = stackalloc byte[4];
        if (bigEndian) BinaryPrimitives.WriteInt32BigEndian(b, v);
        else BinaryPrimitives.WriteInt32LittleEndian(b, v);
        ms.Write(b);
    }

    private static void WriteUInt32(MemoryStream ms, uint v, bool bigEndian)
    {
        Span<byte> b = stackalloc byte[4];
        if (bigEndian) BinaryPrimitives.WriteUInt32BigEndian(b, v);
        else BinaryPrimitives.WriteUInt32LittleEndian(b, v);
        ms.Write(b);
    }

    private static void WriteInt64(MemoryStream ms, long v, bool bigEndian)
    {
        Span<byte> b = stackalloc byte[8];
        if (bigEndian) BinaryPrimitives.WriteInt64BigEndian(b, v);
        else BinaryPrimitives.WriteInt64LittleEndian(b, v);
        ms.Write(b);
    }

    private static void WriteUInt64(MemoryStream ms, ulong v, bool bigEndian)
    {
        Span<byte> b = stackalloc byte[8];
        if (bigEndian) BinaryPrimitives.WriteUInt64BigEndian(b, v);
        else BinaryPrimitives.WriteUInt64LittleEndian(b, v);
        ms.Write(b);
    }

    private static int GetDefaultByteSize(string type) => type switch
    {
        "bool" or "UInt8" or "SInt8" or "char" => 1,
        "SInt16" or "UInt16" => 2,
        "int" or "SInt32" or "UInt32" or "float" => 4,
        "SInt64" or "UInt64" or "long long" or "double" => 8,
        _ => -1
    };

    private static byte[] BuildObjectBytes(Action<MemoryStream> writer)
    {
        using var ms = new MemoryStream();
        writer(ms);
        return ms.ToArray();
    }

    private static void WriteV1Record(MemoryStream ms, string cls, string ns, string asm, Action writePayload)
    {
        WriteAlignedStringLE(ms, cls, 0);
        WriteAlignedStringLE(ms, ns, 0);
        WriteAlignedStringLE(ms, asm, 0);
        writePayload();
    }

    private static void WriteCString(MemoryStream ms, string text)
    {
        ms.Write(Encoding.UTF8.GetBytes(text));
        ms.WriteByte(0);
    }

    private static void WriteAlignedStringLE(MemoryStream ms, string text, long alignBase)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        WriteInt32LE(ms, bytes.Length);
        ms.Write(bytes);
        Align4(ms, alignBase);
    }

    private static void Align4(MemoryStream ms, long alignBase)
    {
        while (((ms.Position - alignBase) & 3) != 0)
            ms.WriteByte(0);
    }

    private static void WriteInt16LE(MemoryStream ms, short v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteInt16LittleEndian(b, v);
        ms.Write(b);
    }

    private static void WriteUInt16LE(MemoryStream ms, ushort v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(b, v);
        ms.Write(b);
    }

    private static void WriteInt32LE(MemoryStream ms, int v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(b, v);
        ms.Write(b);
    }

    private static void WriteUInt32LE(MemoryStream ms, uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, v);
        ms.Write(b);
    }

    private static void WriteInt64LE(MemoryStream ms, long v)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(b, v);
        ms.Write(b);
    }

    private static void WriteUInt64LE(MemoryStream ms, ulong v)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(b, v);
        ms.Write(b);
    }

    private static void WriteUInt32BE(MemoryStream ms, uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        ms.Write(b);
    }

    private static void WriteInt64BE(MemoryStream ms, long v)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(b, v);
        ms.Write(b);
    }

    private sealed class TempTestDir : IDisposable
    {
        private readonly DirectoryInfo _dir;
        public TempTestDir(string prefix) => _dir = Directory.CreateTempSubdirectory(prefix);
        public string Root => _dir.FullName;
        public void Dispose()
        {
            try { if (_dir.Exists) _dir.Delete(recursive: true); } catch { }
        }
    }
}
