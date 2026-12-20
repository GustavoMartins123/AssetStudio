#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using AssetStudio.Editing;
using Xunit;

namespace AssetStudio.Tests;

public sealed class BigEndianCoreEditorsTests
{
    private const long PrimaryPathId = 100L;

    [Fact]
    public void TransformAndGameObject_BigEndianRoundTrip_BytesStandaloneAndBundle()
    {
        byte[] transformBytes = EncodeTransformObject(
            gameObjectFileId: 0,
            gameObjectPathId: 200L,
            rotation: new Quaternion(0f, 0f, 0f, 1f),
            position: new Vector3(1.5f, -2.25f, 3.75f),
            scale: new Vector3(1f, 1f, 1f),
            children: [(0, 201L)],
            father: (0, 50L),
            bigEndian: true);

        byte[] gameObjectBytes = EncodeGameObject(
            components: [(0, 100L)],
            layer: 2,
            name: "PlayerRoot",
            tag: 9,
            isActive: true,
            bigEndian: true);

        byte[] siblingBytes = EncodeTextAsset("Sibling", "untouched payload", bigEndian: true);

        byte[] fileBytes = BuildSerializedFileV22WithoutTypeTrees(
            [
                (100L, (int)ClassIDType.Transform, transformBytes),
                (200L, (int)ClassIDType.GameObject, gameObjectBytes),
                (300L, (int)ClassIDType.TextAsset, siblingBytes)
            ],
            bigEndian: true);

        var trSpec = new TransformEditSpec
        {
            LocalRotation = new Quaternion(0f, 3f, 0f, 3f),
            LocalPosition = new Vector3(12.5f, -4.75f, 99.125f),
            LocalScale = new Vector3(2f, 0.5f, 4f)
        };
        var goSpec = new GameObjectEditSpec
        {
            IsActive = false,
            Layer = 11,
            Name = "BigEndianHero_Renamed"
        };

        byte[] patchedTrBytes = TransformGameObjectEditor.PatchTransformSerializedFileBytes(fileBytes, 100L, trSpec);
        byte[] patchedGoBytes = TransformGameObjectEditor.PatchGameObjectSerializedFileBytes(patchedTrBytes, 200L, goSpec);

        VerifyBigEndianSceneFile(patchedGoBytes, trSpec, goSpec, siblingBytes);

        using var temp = new TempTestDir("as-be-tr-go-");
        string srcAssets = Path.Combine(temp.Root, "scene_be.assets");
        string outTrAssets = Path.Combine(temp.Root, "scene_be_tr.assets");
        string outGoAssets = Path.Combine(temp.Root, "scene_be_go.assets");
        File.WriteAllBytes(srcAssets, fileBytes);

        var trRes = TransformGameObjectEditor.WriteStandaloneTransformEditedCopy(srcAssets, 100L, trSpec, outTrAssets);
        Assert.Equal(100L, trRes.PathId);
        var goRes = TransformGameObjectEditor.WriteStandaloneGameObjectEditedCopy(outTrAssets, 200L, goSpec, outGoAssets);
        Assert.Equal(200L, goRes.PathId);
        VerifyBigEndianSceneFile(File.ReadAllBytes(outGoAssets), trSpec, goSpec, siblingBytes);

        string srcBundle = Path.Combine(temp.Root, "scene_be.bundle");
        string outBundleTr = Path.Combine(temp.Root, "scene_be_tr.bundle");
        string outBundleGo = Path.Combine(temp.Root, "scene_be_go.bundle");
        WriteUnityFsV7Bundle(srcBundle, [("CAB-be01", 4u, fileBytes)], blocksInfoCodecId: 0, dataBlockCodecId: 0, payloadBytes: fileBytes);

        var bundleTrRes = TransformGameObjectEditor.WriteBundleTransformEditedCopy(
            srcBundle, "CAB-be01", 100L, trSpec, outBundleTr, UnityFsCompressionMode.None);
        Assert.NotNull(bundleTrRes.BundleRepackResult);

        var bundleGoRes = TransformGameObjectEditor.WriteBundleGameObjectEditedCopy(
            outBundleTr, "CAB-be01", 200L, goSpec, outBundleGo, UnityFsCompressionMode.Lz4);
        Assert.NotNull(bundleGoRes.BundleRepackResult);

        using var am = new AssetsManager { AutoLoadExternalDependencies = false };
        am.LoadFiles(outBundleGo);
        var sf = Assert.Single(am.assetsFileList);
        Assert.Equal((byte)1, sf.header.m_Endianess);
        var tr = Assert.Single(sf.Objects.OfType<Transform>());
        var go = Assert.Single(sf.Objects.OfType<GameObject>());
        var ta = Assert.Single(sf.Objects.OfType<TextAsset>());
        TransformGameObjectEditor.VerifyTransformMatchesSpec(tr, trSpec, 100L);
        TransformGameObjectEditor.VerifyGameObjectMatchesSpec(go, goSpec, 200L);
        Assert.Equal("untouched payload", Encoding.UTF8.GetString(ta.m_Script));
    }

    [Fact]
    public void MonoBehaviourAndGenericTypeTree_BigEndianRoundTrip_StandaloneAndBundle()
    {
        var monoTree = BuildRichMonoBehaviourTypeTree();
        byte[] monoObjBytes = BuildObjectBytes(ms =>
        {
            WriteMonoBehaviourPrefix(ms, "InitialName", bigEndian: true);
            WriteInt16(ms, -1234, bigEndian: true);
            WriteUInt16(ms, 43210, bigEndian: true);
            WriteInt32(ms, 100, bigEndian: true);
            WriteUInt32(ms, 3000000000u, bigEndian: true);
            WriteInt64(ms, -9876543210123L, bigEndian: true);
            WriteUInt64(ms, 12345678901234UL, bigEndian: true);
            WriteSingle(ms, 1.5f, bigEndian: true);
            WriteDouble(ms, 2.25, bigEndian: true);
            ms.WriteByte(0); // flag = false
            Align4(ms, 0);
            WriteAlignedString(ms, "hello", bigEndian: true, 0);
            // Vector3f pos
            WriteSingle(ms, 1f, bigEndian: true);
            WriteSingle(ms, 2f, bigEndian: true);
            WriteSingle(ms, 3f, bigEndian: true);
            // PPtr<GameObject> targetRef -> initially null (0, 0), patched to sibling GameObject 200
            WriteInt32(ms, 0, bigEndian: true);
            WriteInt64(ms, 0L, bigEndian: true);
            // int[] scores = [10, 20]
            WriteInt32(ms, 2, bigEndian: true);
            WriteInt32(ms, 10, bigEndian: true);
            WriteInt32(ms, 20, bigEndian: true);
        });

        var goTree = BuildSimpleGameObjectTypeTree();
        byte[] goBytes = EncodeGameObject([(0, 100L)], layer: 3, name: "TargetGO", tag: 1, isActive: true, bigEndian: true);

        byte[] fileBytes = BuildSerializedFileV22WithTypes(
            [
                ((int)ClassIDType.MonoBehaviour, monoTree),
                ((int)ClassIDType.GameObject, goTree)
            ],
            refTypes: [],
            objects:
            [
                (100L, 0, monoObjBytes),
                (200L, 1, goBytes)
            ],
            bigEndian: true);

        MonoBehaviourFieldPatch[] monoPatches =
        [
            new("shortVal", "2345"),
            new("ushortVal", "54321"),
            new("intVal", "-777"),
            new("uintVal", "4000000123"),
            new("longVal", "999888777666"),
            new("ulongVal", "18000000000000000000"),
            new("floatVal", "6.25"),
            new("doubleVal", "-123.5"),
            new("flag", "true"),
            new("label", "BigEndian UTF-8 — 日本語"),
            new("pos", "x=7.5,y=-8.25,z=9.125"),
            new("targetRef", "fileID=0,pathID=200"),
            new("scores", "[111,222,333]")
        ];

        using var temp = new TempTestDir("as-be-mono-");
        string srcAssets = Path.Combine(temp.Root, "mono_be.assets");
        string outAssets = Path.Combine(temp.Root, "mono_be_edited.assets");
        File.WriteAllBytes(srcAssets, fileBytes);

        var monoResult = MonoBehaviourFieldEditor.WriteStandaloneEditedCopy(srcAssets, 100L, monoPatches, outAssets);
        Assert.Equal(monoPatches.Length, monoResult.PatchedFieldCount);

        byte[] editedStandalone = File.ReadAllBytes(outAssets);
        var (sf1, _, parsed1) = ReadBackObject(editedStandalone, 100L);
        Assert.Equal((byte)1, sf1.header.m_Endianess);
        Assert.Equal((short)2345, parsed1["shortVal"]);
        Assert.Equal((ushort)54321, parsed1["ushortVal"]);
        Assert.Equal(-777, parsed1["intVal"]);
        Assert.Equal(4000000123u, parsed1["uintVal"]);
        Assert.Equal(999888777666L, parsed1["longVal"]);
        Assert.Equal(18000000000000000000UL, parsed1["ulongVal"]);
        Assert.Equal(6.25f, parsed1["floatVal"]);
        Assert.Equal(-123.5, parsed1["doubleVal"]);
        Assert.Equal(true, parsed1["flag"]);
        Assert.Equal("BigEndian UTF-8 — 日本語", parsed1["label"]);
        var posDict = Assert.IsType<OrderedDictionary>(parsed1["pos"]);
        Assert.Equal(7.5f, posDict["x"]);
        Assert.Equal(-8.25f, posDict["y"]);
        Assert.Equal(9.125f, posDict["z"]);
        var refDict = Assert.IsType<OrderedDictionary>(parsed1["targetRef"]);
        Assert.Equal(0, refDict["m_FileID"]);
        Assert.Equal(200L, refDict["m_PathID"]);
        var scoresList = Assert.IsAssignableFrom<IList>(parsed1["scores"]);
        Assert.Equal(3, scoresList.Count);
        Assert.Equal(111, scoresList[0]);
        Assert.Equal(222, scoresList[1]);
        Assert.Equal(333, scoresList[2]);

        // Generic TypeTree edit on non-MonoBehaviour (GameObject) in BE
        byte[] genericEdited = TypeTreeFieldPatcher.PatchSerializedFileBytes(
            editedStandalone,
            200L,
            ClassIDType.GameObject,
            [new GenericSerializedFieldPatch("m_Layer", "15"), new GenericSerializedFieldPatch("m_Name", "GenericRenamedBE")]);
        var (_, _, goParsed) = ReadBackObject(genericEdited, 200L);
        Assert.Equal(15u, goParsed["m_Layer"]);
        Assert.Equal("GenericRenamedBE", goParsed["m_Name"]);

        // Bundle streaming MonoBehaviour edit in BE
        string srcBundle = Path.Combine(temp.Root, "mono_be.bundle");
        string outBundle = Path.Combine(temp.Root, "mono_be_edited.bundle");
        WriteUnityFsV7Bundle(srcBundle, [("CAB-mono", 4u, fileBytes)], blocksInfoCodecId: 0, dataBlockCodecId: 0, payloadBytes: fileBytes);

        var bundleRes = MonoBehaviourFieldEditor.WriteBundleEditedCopy(
            srcBundle, "CAB-mono", 100L, [new MonoBehaviourFieldPatch("intVal", "4242")], outBundle, UnityFsCompressionMode.Lz4HC);
        Assert.NotNull(bundleRes.BundleRepackResult);

        using var am = new AssetsManager { AutoLoadExternalDependencies = false };
        am.LoadFiles(outBundle);
        var reopenedSf = Assert.Single(am.assetsFileList);
        Assert.Equal((byte)1, reopenedSf.header.m_Endianess);
        var mono = Assert.Single(reopenedSf.Objects.OfType<MonoBehaviour>());
        var bundleParsed = mono.ToType()!;
        Assert.Equal(4242, bundleParsed["intVal"]);
    }

    [Fact]
    public void ManagedReference_V2_BigEndianRoundTrip_UpdatesAddsAndRewiresHostLink()
    {
        var itemSchema = BuildPayloadSchema("ItemData",
            new TypeTreeNode("int", "count", 1, false),
            new TypeTreeNode("float", "weight", 1, false));
        AddStringField(itemSchema.m_Nodes, "title", 1);

        var hostTree = BuildV2ManagedRefHostTypeTree();
        byte[] objectBytes = BuildObjectBytes(ms =>
        {
            WriteMonoBehaviourPrefix(ms, "V2Host", bigEndian: true);
            WriteInt64(ms, 1L, bigEndian: true); // link.rid = 1
            WriteInt32(ms, 2, bigEndian: true); // registry version = 2
            WriteInt32(ms, 1, bigEndian: true); // RefIds count = 1
            WriteInt64(ms, 1L, bigEndian: true); // rid = 1
            WriteAlignedString(ms, "ItemData", bigEndian: true, 0);
            WriteAlignedString(ms, "Game", bigEndian: true, 0);
            WriteAlignedString(ms, "GameAsm", bigEndian: true, 0);
            WriteInt32(ms, 7, bigEndian: true);
            WriteSingle(ms, 2.5f, bigEndian: true);
            WriteAlignedString(ms, "sword", bigEndian: true, 0);
        });

        byte[] fileBytes = BuildSerializedFileV22WithTypes(
            [((int)ClassIDType.MonoBehaviour, hostTree)],
            [new RefTypeSpec("ItemData", "Game", "GameAsm", itemSchema)],
            [(PrimaryPathId, 0, objectBytes)],
            bigEndian: true);

        var spec = new ManagedReferenceEditSpec(
            [
                new ManagedReferenceRecordEdit(1L, DataJson: """{"count":99,"weight":4.75,"title":"greatsword"}"""),
                new ManagedReferenceRecordEdit(2L, "ItemData", "Game", "GameAsm", """{"count":3,"weight":0.5,"title":"potion"}""")
            ],
            [new ManagedReferenceHostLinkEdit("link", 2L)]);

        byte[] patched = MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(fileBytes, PrimaryPathId, spec);
        var (sf, _, parsed) = ReadBackObject(patched, PrimaryPathId);
        Assert.Equal((byte)1, sf.header.m_Endianess);

        var layout = ManagedReferenceEditLayout.Resolve(sf, sf.m_Objects.Single().serializedType!.m_Type!, parsed)!;
        Assert.Equal(2, layout.Version);
        var r1 = Assert.Single(layout.Entries, e => e.Rid == 1L);
        var r2 = Assert.Single(layout.Entries, e => e.Rid == 2L);
        Assert.Equal(99, r1.Data["count"]);
        Assert.Equal(4.75f, r1.Data["weight"]);
        Assert.Equal("greatsword", r1.Data["title"]);
        Assert.Equal(3, r2.Data["count"]);
        Assert.Equal("potion", r2.Data["title"]);
        Assert.Contains(layout.Links, l => l.SourceRid == null && l.FieldPath == "link" && l.TargetRid == 2L);

        // Also patch a managed reference payload field via generic MonoBehaviourFieldEditor on BE
        byte[] fieldPatched = MonoBehaviourFieldEditor.PatchSerializedFileBytes(
            patched,
            PrimaryPathId,
            [new MonoBehaviourFieldPatch("references.RefIds[1].data.title", "elixir")]);
        var (sf2, _, parsed2) = ReadBackObject(fieldPatched, PrimaryPathId);
        var layout2 = ManagedReferenceEditLayout.Resolve(sf2, sf2.m_Objects.Single().serializedType!.m_Type!, parsed2)!;
        Assert.Equal("elixir", layout2.Entries.Single(e => e.Rid == 2L).Data["title"]);
    }

    [Fact]
    public void ManagedReference_V3Frame_BigEndianRoundTrip_RebuildsFrameAndGenericFieldEdit()
    {
        var itemSchema = BuildPayloadSchema("ItemData",
            new TypeTreeNode("int", "count", 1, false),
            new TypeTreeNode("float", "weight", 1, false));
        AddStringField(itemSchema.m_Nodes, "title", 1);

        var hostTree = BuildV3ManagedRefHostTypeTree();
        byte[] objectBytes = BuildV3HostObjectBytes(
            prefixName: "V3HostBE",
            types: [("ItemData", "Game", "GameAsm")],
            records:
            [
                (1L, 0, BuildObjectBytes(p =>
                {
                    WriteInt32(p, 11, bigEndian: true);
                    WriteSingle(p, 1.25f, bigEndian: true);
                    WriteAlignedString(p, "alpha", bigEndian: true, 0);
                }))
            ],
            trailingFlag: true,
            trailingInt: 500,
            linkRid: 1L,
            bigEndian: true);

        byte[] fileBytes = BuildSerializedFileV26(
            hostTree,
            [new RefTypeSpec("ItemData", "Game", "GameAsm", itemSchema)],
            objectBytes,
            bigEndian: true);

        var spec = new ManagedReferenceEditSpec(
            [
                new ManagedReferenceRecordEdit(1L, DataJson: """{"count":22,"weight":8.5,"title":"updated-be"}"""),
                new ManagedReferenceRecordEdit(2L, "ItemData", "Game", "GameAsm", """{"count":44,"weight":3.25,"title":"added-be"}""")
            ],
            [new ManagedReferenceHostLinkEdit("primaryLink", 2L)]);

        byte[] patched = MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(fileBytes, PrimaryPathId, spec);
        var (sf, _, parsed) = ReadBackObject(patched, PrimaryPathId);
        Assert.Equal((byte)1, sf.header.m_Endianess);
        Assert.Equal(500, parsed["trailingInt"]);

        var layout = ManagedReferenceEditLayout.Resolve(sf, sf.m_Objects.Single().serializedType!.m_Type!, parsed)!;
        Assert.Equal(3, layout.Version);
        Assert.Equal("updated-be", layout.Entries.Single(e => e.Rid == 1L).Data["title"]);
        Assert.Equal(44, layout.Entries.Single(e => e.Rid == 2L).Data["count"]);
        Assert.Contains(layout.Links, l => l.SourceRid == null && l.FieldPath == "primaryLink" && l.TargetRid == 2L);

        // Generic TypeTree edit modifying both a v3 frame payload and a host field in BE
        byte[] genericPatched = MonoBehaviourFieldEditor.PatchSerializedFileBytes(
            patched,
            PrimaryPathId,
            [
                new MonoBehaviourFieldPatch("trailingInt", "888"),
                new MonoBehaviourFieldPatch("references.RefIds[0].data.title", "generic-v3-be")
            ]);
        var (sf2, _, parsed2) = ReadBackObject(genericPatched, PrimaryPathId);
        Assert.Equal(888, parsed2["trailingInt"]);
        var layout2 = ManagedReferenceEditLayout.Resolve(sf2, sf2.m_Objects.Single().serializedType!.m_Type!, parsed2)!;
        Assert.Equal("generic-v3-be", layout2.Entries.Single(e => e.Rid == 1L).Data["title"]);
        Assert.Equal("added-be", layout2.Entries.Single(e => e.Rid == 2L).Data["title"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ManagedReference_V3Frame_UnalignedRecordResizeMod4_RealignsUntouchedRecordsAndTrailingHost(bool bigEndian)
    {
        var byteBlobSchema = BuildUnalignedByteBlobSchema();
        var alignedRecordSchema = BuildAlignedRecordSchema();
        var hostTree = BuildV3ManagedRefHostTypeTree();

        // Record 0 (rid=1): ByteBlob [10, 20] -> 4 + 2 = 6 bytes (starts mod4=0, ends mod4=2).
        // Record 1 (rid=2): AlignedRecord starting at mod4=2 -> bool(1) + pad(1) + int(4) + string("ok": 4+2+2=8) = 14 bytes (ends mod4=0).
        // Record 2 (rid=3): ByteBlob [7] -> 4 + 1 = 5 bytes (starts mod4=0, ends mod4=1 -> frame ends at mod4=1).
        // Trailing host starts at mod4=1 -> bool(1) + pad(2) + int(4) + link.rid(8).
        byte[] objectBytes = BuildV3HostObjectBytesWithCustomPayloads(
            prefixName: "Low2Host",
            types:
            [
                ("ByteBlob", "Game", "GameAsm"),
                ("AlignedRecord", "Game", "GameAsm")
            ],
            writeRecords: (ms, alignBase) =>
            {
                var sizes = new List<uint>(3);

                long s0 = ms.Position;
                WriteInt32(ms, 2, bigEndian);
                ms.WriteByte(10);
                ms.WriteByte(20);
                sizes.Add(checked((uint)(ms.Position - s0)));

                long s1 = ms.Position;
                Assert.Equal(2L, (s1 - alignBase) & 3L);
                ms.WriteByte(1); // flag = true
                Align4(ms, alignBase); // 1 pad byte
                WriteInt32(ms, 4242, bigEndian);
                WriteAlignedString(ms, "ok", bigEndian, alignBase);
                sizes.Add(checked((uint)(ms.Position - s1)));

                long s2 = ms.Position;
                Assert.Equal(0L, (s2 - alignBase) & 3L);
                WriteInt32(ms, 1, bigEndian);
                ms.WriteByte(7);
                sizes.Add(checked((uint)(ms.Position - s2)));

                return [(1L, 0, sizes[0]), (2L, 1, sizes[1]), (3L, 0, sizes[2])];
            },
            trailingFlag: true,
            trailingInt: 999,
            linkRid: 2L,
            bigEndian: bigEndian);

        byte[] fileBytes = BuildSerializedFileV26(
            hostTree,
            [
                new RefTypeSpec("ByteBlob", "Game", "GameAsm", byteBlobSchema),
                new RefTypeSpec("AlignedRecord", "Game", "GameAsm", alignedRecordSchema)
            ],
            objectBytes,
            bigEndian: bigEndian);

        // 1. Resize record 0 from 2 bytes to 3 bytes (shifts record 1 start mod4 from 2 -> 3).
        var editRec0 = new ManagedReferenceEditSpec(
            [new ManagedReferenceRecordEdit(1L, DataJson: """{"bytes":[10,20,30]}""")]);
        byte[] afterRec0 = MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(fileBytes, PrimaryPathId, editRec0);

        var (sf1, _, parsed1) = ReadBackObject(afterRec0, PrimaryPathId);
        var layout1 = ManagedReferenceEditLayout.Resolve(sf1, sf1.m_Objects.Single().serializedType!.m_Type!, parsed1)!;
        var blob0 = Assert.IsAssignableFrom<IList>(layout1.Entries.Single(e => e.Rid == 1L).Data["bytes"]);
        Assert.Equal(new[] { 10, 20, 30 }, blob0.Cast<byte>().Select(b => (int)b).ToArray());
        var untouched1 = layout1.Entries.Single(e => e.Rid == 2L);
        Assert.Equal(true, untouched1.Data["flag"]);
        Assert.Equal(4242, untouched1.Data["value"]);
        Assert.Equal("ok", untouched1.Data["label"]);
        var untouched2 = Assert.IsAssignableFrom<IList>(layout1.Entries.Single(e => e.Rid == 3L).Data["bytes"]);
        Assert.Equal(new[] { 7 }, untouched2.Cast<byte>().Select(b => (int)b).ToArray());
        Assert.Equal(true, parsed1["trailingFlag"]);
        Assert.Equal(999, parsed1["trailingInt"]);

        // 2. Resize record 2 from 1 byte to 2 bytes (shifts frame end mod4 from 1 -> 2, shifting trailing host fields + host link).
        var editRec2AndHostLink = new ManagedReferenceEditSpec(
            [new ManagedReferenceRecordEdit(3L, DataJson: """{"bytes":[7,8]}""")],
            [new ManagedReferenceHostLinkEdit("primaryLink", 1L)]);
        byte[] afterRec2 = MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(afterRec0, PrimaryPathId, editRec2AndHostLink);

        var (sf2, _, parsed2) = ReadBackObject(afterRec2, PrimaryPathId);
        var layout2 = ManagedReferenceEditLayout.Resolve(sf2, sf2.m_Objects.Single().serializedType!.m_Type!, parsed2)!;
        Assert.Equal(4242, layout2.Entries.Single(e => e.Rid == 2L).Data["value"]);
        Assert.Equal("ok", layout2.Entries.Single(e => e.Rid == 2L).Data["label"]);
        Assert.Equal(new[] { 7, 8 }, Assert.IsAssignableFrom<IList>(layout2.Entries.Single(e => e.Rid == 3L).Data["bytes"]).Cast<byte>().Select(b => (int)b).ToArray());
        Assert.Equal(true, parsed2["trailingFlag"]);
        Assert.Equal(999, parsed2["trailingInt"]);
        Assert.Contains(layout2.Links, l => l.SourceRid == null && l.FieldPath == "primaryLink" && l.TargetRid == 1L);

        // 3. Also test resizing record 0 via TypeTreeFieldPatcher / MonoBehaviourFieldEditor (2 -> 5 bytes, mod4 2 -> 1).
        byte[] afterGeneric = MonoBehaviourFieldEditor.PatchSerializedFileBytes(
            fileBytes,
            PrimaryPathId,
            [new MonoBehaviourFieldPatch("references.RefIds[0].data.bytes", "[10,20,30,40,50]")]);

        var (sf3, _, parsed3) = ReadBackObject(afterGeneric, PrimaryPathId);
        var layout3 = ManagedReferenceEditLayout.Resolve(sf3, sf3.m_Objects.Single().serializedType!.m_Type!, parsed3)!;
        Assert.Equal(new[] { 10, 20, 30, 40, 50 }, Assert.IsAssignableFrom<IList>(layout3.Entries.Single(e => e.Rid == 1L).Data["bytes"]).Cast<byte>().Select(b => (int)b).ToArray());
        Assert.Equal(true, layout3.Entries.Single(e => e.Rid == 2L).Data["flag"]);
        Assert.Equal(4242, layout3.Entries.Single(e => e.Rid == 2L).Data["value"]);
        Assert.Equal("ok", layout3.Entries.Single(e => e.Rid == 2L).Data["label"]);
        Assert.Equal(999, parsed3["trailingInt"]);
    }

    [Fact]
    public void ValidateRawObjectPayloadCommand_BigEndianSerializedFile_AndStreamingTargetSha256()
    {
        var tree = BuildSimpleMonoBehaviourTypeTree();
        byte[] origObjBytes = BuildObjectBytes(ms =>
        {
            WriteMonoBehaviourPrefix(ms, "RawBE", bigEndian: true);
            WriteInt32(ms, 123, bigEndian: true);
            WriteAlignedString(ms, "valid", bigEndian: true, 0);
        });

        byte[] fileBytes = BuildSerializedFileV22WithTypes(
            [((int)ClassIDType.MonoBehaviour, tree)],
            refTypes: [],
            objects: [(PrimaryPathId, 0, origObjBytes)],
            bigEndian: true);

        using var temp = new TempTestDir("as-be-raw-");
        string assetsPath = Path.Combine(temp.Root, "raw_be.assets");
        File.WriteAllBytes(assetsPath, fileBytes);

        using var am = new AssetsManager { AutoLoadExternalDependencies = false };
        am.LoadFiles(assetsPath);
        var sf = Assert.Single(am.assetsFileList);
        var mono = Assert.Single(sf.Objects.OfType<MonoBehaviour>());
        var objInfo = sf.ObjectInfoDic[PrimaryPathId];

        // Streaming SHA-256 in AssetEditTarget.FromObjectInfo matches exact SHA-256 of raw object bytes.
        var target = AssetEditTarget.FromObjectInfo(sf, objInfo, mono.m_Name, containerFilePath: assetsPath);
        string expectedSha = Convert.ToHexStringLower(SHA256.HashData(origObjBytes));
        Assert.Equal(expectedSha, target.OriginalObjectSha256);

        byte[] validBeReplacement = BuildObjectBytes(ms =>
        {
            WriteMonoBehaviourPrefix(ms, "RawBEUpdated", bigEndian: true);
            WriteInt32(ms, 98765, bigEndian: true);
            WriteAlignedString(ms, "still-valid-be", bigEndian: true, 0);
        });

        var validCmd = AssetEditCommand.CreateReplaceRawObjectPayload(mono, validBeReplacement, allowExperimental: true, containerFilePath: assetsPath);
        var validResult = validCmd.Validate(mono, sf);
        Assert.True(validResult.IsValid, validResult.ToSummaryString());

        // Little-endian encoded string length in a big-endian file must fail TypeTree parse validation.
        byte[] wrongEndianReplacement = BuildObjectBytes(ms =>
        {
            WriteMonoBehaviourPrefix(ms, "RawLEWrong", bigEndian: false);
            WriteInt32(ms, 98765, bigEndian: false);
            WriteAlignedString(ms, "wrong-endian", bigEndian: false, 0);
        });

        var invalidCmd = AssetEditCommand.CreateReplaceRawObjectPayload(mono, wrongEndianReplacement, allowExperimental: true, containerFilePath: assetsPath);
        var invalidResult = invalidCmd.Validate(mono, sf);
        Assert.False(invalidResult.IsValid);
        Assert.Contains(invalidResult.Issues, i => i.Code is "RAW_PAYLOAD_TYPETREE_PARSE_FAILED" or "RAW_PAYLOAD_TYPETREE_SIZE_MISMATCH");
    }

    [Fact]
    public void ProbeContainerCapabilities_LargeLzmaBundle_DoesNotDecompressPayload()
    {
        using var temp = new TempTestDir("as-probe-lzma-");
        string bundlePath = Path.Combine(temp.Root, "large_lzma.bundle");

        // Declare an 80 MiB LZMA storage block backed by 32 non-LZMA bytes.
        // Any attempt to decompress the storage block would fail or spill 80 MiB to temp disk.
        const uint declaredUncompressed = 80u * 1024u * 1024u;
        byte[] bogusCompressed = Enumerable.Range(0, 32).Select(i => (byte)(0xFF - i)).ToArray();

        WriteSyntheticUnityFsV7Bundle(
            bundlePath,
            blocks: [(declaredUncompressed, (uint)bogusCompressed.Length, (ushort)CompressionType.Lzma)],
            nodes: [(0L, declaredUncompressed, 4u, "CAB-huge")],
            blocksInfoCodecId: (int)CompressionType.None,
            blocksInfoTransform: static raw => raw,
            rawBlockPayloads: [bogusCompressed]);

        var probe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(bundlePath);
        Assert.Equal(ContainerStorageKind.UnityFsBundle, probe.StorageKind);
        Assert.Equal(ContainerCompressionKind.Lzma, probe.CompressionKind);
        Assert.Equal(7u, probe.BundleFormatVersion);
        Assert.True(probe.CanRepack);

        var assessment = AssetEditCapabilityRegistry.Default.Assess(
            ClassIDType.TextAsset,
            "6000.5.10f1",
            SerializedFileFormatVersion.ExtractableTypeTree,
            hasTypeTrees: true,
            probe.CompressionKind,
            probe.StorageKind,
            AssetEditCommandKind.ReplaceTextAsset);
        Assert.Equal(EditSupportLevel.Supported, assessment.SupportLevel);
    }

    [Fact]
    public void ProbeContainerCapabilities_ClassifiesZstdAsSupportedAndLzhamAsReadOnly()
    {
        using var temp = new TempTestDir("as-probe-codecs-");

        // 1. Zstd bundle (blocksInfo + storage block compressed via built-in .NET 11 ZstandardEncoder, codec id 5).
        byte[] rawPayload = Encoding.UTF8.GetBytes(new string('Z', 4096));
        byte[] zstdPayload = CompressZstd(rawPayload);
        string zstdPath = Path.Combine(temp.Root, "zstd.bundle");
        WriteSyntheticUnityFsV7Bundle(
            zstdPath,
            blocks: [((uint)rawPayload.Length, (uint)zstdPayload.Length, 5)],
            nodes: [(0L, rawPayload.Length, 4u, "CAB-zstd")],
            blocksInfoCodecId: 5,
            blocksInfoTransform: CompressZstd,
            rawBlockPayloads: [zstdPayload]);

        var zstdProbe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(zstdPath);
        Assert.Equal(ContainerStorageKind.UnityFsBundle, zstdProbe.StorageKind);
        Assert.Equal(ContainerCompressionKind.Zstd, zstdProbe.CompressionKind);
        Assert.True(zstdProbe.CanRepack);

        var zstdAssess = AssetEditCapabilityRegistry.Default.Assess(
            ClassIDType.TextAsset,
            "6000.5.10f1",
            SerializedFileFormatVersion.ExtractableTypeTree,
            hasTypeTrees: true,
            zstdProbe.CompressionKind,
            zstdProbe.StorageKind,
            AssetEditCommandKind.ReplaceTextAsset);
        Assert.Equal(EditSupportLevel.Supported, zstdAssess.SupportLevel);

        // 2. LZHAM storage block (uncompressed blocksInfo + codec id 4 non-Zstd block) -> Lzham, ReadOnly (NOT Unknown).
        byte[] fakeLzham = [0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88];
        string lzhamBlockPath = Path.Combine(temp.Root, "lzham_blocks.bundle");
        WriteSyntheticUnityFsV7Bundle(
            lzhamBlockPath,
            blocks: [(64u, (uint)fakeLzham.Length, (ushort)CompressionType.Lzham)],
            nodes: [(0L, 64L, 4u, "CAB-lzham")],
            blocksInfoCodecId: (int)CompressionType.None,
            blocksInfoTransform: static raw => raw,
            rawBlockPayloads: [fakeLzham]);

        var lzhamProbe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(lzhamBlockPath);
        Assert.Equal(ContainerStorageKind.UnityFsBundle, lzhamProbe.StorageKind);
        Assert.Equal(ContainerCompressionKind.Lzham, lzhamProbe.CompressionKind);
        Assert.False(lzhamProbe.CanRepack);

        var lzhamAssess = AssetEditCapabilityRegistry.Default.Assess(
            ClassIDType.TextAsset,
            "6000.5.10f1",
            SerializedFileFormatVersion.ExtractableTypeTree,
            hasTypeTrees: true,
            lzhamProbe.CompressionKind,
            lzhamProbe.StorageKind,
            AssetEditCommandKind.ReplaceTextAsset);
        Assert.Equal(EditSupportLevel.ReadOnly, lzhamAssess.SupportLevel);

        // 3. LZHAM blocksInfo (header codec id 4, non-Zstd) -> Lzham, ReadOnly (NOT Unknown).
        string lzhamHeaderPath = Path.Combine(temp.Root, "lzham_header.bundle");
        WriteSyntheticUnityFsV7Bundle(
            lzhamHeaderPath,
            blocks: [(64u, (uint)fakeLzham.Length, (ushort)CompressionType.Lzham)],
            nodes: [(0L, 64L, 4u, "CAB-lzham-hdr")],
            blocksInfoCodecId: (int)CompressionType.Lzham,
            blocksInfoTransform: static raw => [0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF, 0x01, 0x02],
            rawBlockPayloads: [fakeLzham]);

        var lzhamHdrProbe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(lzhamHeaderPath);
        Assert.Equal(ContainerStorageKind.UnityFsBundle, lzhamHdrProbe.StorageKind);
        Assert.Equal(ContainerCompressionKind.Lzham, lzhamHdrProbe.CompressionKind);
        Assert.False(lzhamHdrProbe.CanRepack);
    }

    [Fact]
    public void CapabilityRegistry_BigEndianSupportedEditorsAndRefusedLegacyFormats()
    {
        var reg = AssetEditCapabilityRegistry.Default;
        (ClassIDType ClassId, AssetEditCommandKind Command)[] supportedBigEndianCases =
        [
            (ClassIDType.TextAsset, AssetEditCommandKind.ReplaceTextAsset),
            (ClassIDType.Transform, AssetEditCommandKind.ModifyTransform),
            (ClassIDType.RectTransform, AssetEditCommandKind.ModifyTransform),
            (ClassIDType.MonoBehaviour, AssetEditCommandKind.ModifyMonoBehaviourField),
            (ClassIDType.MonoBehaviour, AssetEditCommandKind.ModifyManagedReferences),
            (ClassIDType.GameObject, AssetEditCommandKind.GenericSerializedField),
            (ClassIDType.AudioClip, AssetEditCommandKind.ReplaceAudioClip),
            (ClassIDType.Material, AssetEditCommandKind.ModifyMaterialProperty),
            (ClassIDType.AnimationClip, AssetEditCommandKind.ModifyAnimationClip),
            (ClassIDType.Texture2D, AssetEditCommandKind.ReplaceTexture2D)
        ];

        foreach (var (classId, cmd) in supportedBigEndianCases)
        {
            var res = reg.Assess(
                classId,
                "6000.5.10f1",
                SerializedFileFormatVersion.ExtractableTypeTree,
                hasTypeTrees: true,
                ContainerCompressionKind.None,
                ContainerStorageKind.StandaloneSerializedFile,
                cmd,
                isLittleEndian: false);
            Assert.Equal(EditSupportLevel.Supported, res.SupportLevel);
        }

        // Class-only queries for Mesh and GameObject in BE
        Assert.Equal(EditSupportLevel.Supported, reg.Assess(
            ClassIDType.Mesh, "6000.5.10f1", SerializedFileFormatVersion.ExtractableTypeTree,
            true, ContainerCompressionKind.None, ContainerStorageKind.StandaloneSerializedFile,
            commandKind: null, isLittleEndian: false).SupportLevel);

        Assert.Equal(EditSupportLevel.Supported, reg.Assess(
            ClassIDType.GameObject, "6000.5.10f1", SerializedFileFormatVersion.ExtractableTypeTree,
            true, ContainerCompressionKind.None, ContainerStorageKind.StandaloneSerializedFile,
            commandKind: null, isLittleEndian: false).SupportLevel);

        // Supported legacy format (format 17) is editable in BE, while unsupported legacy formats (formats 1 and 4) remain ReadOnly
        var legacySupportedBe = reg.Assess(
            ClassIDType.Transform,
            "5.6.7f1",
            SerializedFileFormatVersion.RefactorTypeData,
            hasTypeTrees: true,
            ContainerCompressionKind.None,
            ContainerStorageKind.StandaloneSerializedFile,
            AssetEditCommandKind.ModifyTransform,
            isLittleEndian: false);
        Assert.Equal(EditSupportLevel.Supported, legacySupportedBe.SupportLevel);

        foreach (var unsupportedFormat in new[] { SerializedFileFormatVersion.Unsupported, (SerializedFileFormatVersion)4 })
        {
            var legacyUnsupportedBe = reg.Assess(
                ClassIDType.Transform,
                "2.0.0f1",
                unsupportedFormat,
                hasTypeTrees: true,
                ContainerCompressionKind.None,
                ContainerStorageKind.StandaloneSerializedFile,
                AssetEditCommandKind.ModifyTransform,
                isLittleEndian: false);
            Assert.Equal(EditSupportLevel.ReadOnly, legacyUnsupportedBe.SupportLevel);
        }
    }

    private static void VerifyBigEndianSceneFile(
        byte[] fileBytes,
        TransformEditSpec trSpec,
        GameObjectEditSpec goSpec,
        byte[] expectedSiblingBytes)
    {
        using var am = new AssetsManager { AutoLoadExternalDependencies = false };
        using var ms = new ReadOnlyMemoryStream(fileBytes);
        using var fr = FileReader.OpenPlain("verify_be.assets", ms);
        var sf = new SerializedFile(fr, am);
        Assert.Equal((byte)1, sf.header.m_Endianess);

        var trInfo = sf.ObjectInfoDic[100L];
        var trReader = new ObjectReader(fr, sf, trInfo);
        trReader.Reset();
        var tr = new Transform(trReader);
        TransformGameObjectEditor.VerifyTransformMatchesSpec(tr, trSpec, 100L);
        Assert.Equal(200L, tr.m_GameObject.m_PathID);
        Assert.Single(tr.m_Children);
        Assert.Equal(201L, tr.m_Children[0].m_PathID);
        Assert.Equal(50L, tr.m_Father.m_PathID);

        var goInfo = sf.ObjectInfoDic[200L];
        var goReader = new ObjectReader(fr, sf, goInfo);
        goReader.Reset();
        var go = new GameObject(goReader);
        TransformGameObjectEditor.VerifyGameObjectMatchesSpec(go, goSpec, 200L);
        Assert.Equal((ushort)9, go.m_Tag);
        Assert.Single(go.m_Components);
        Assert.Equal(100L, go.m_Components[0].m_PathID);

        var sibInfo = sf.ObjectInfoDic[300L];
        byte[] actualSibling = fileBytes.AsSpan(checked((int)sibInfo.byteStart), checked((int)sibInfo.byteSize)).ToArray();
        Assert.Equal(expectedSiblingBytes, actualSibling);
    }

    private static (SerializedFile File, ObjectInfo Info, OrderedDictionary Parsed) ReadBackObject(byte[] fileBytes, long pathId)
    {
        using var ms = new ReadOnlyMemoryStream(fileBytes);
        using var fr = FileReader.OpenPlain("readback.assets", ms);
        var sf = new SerializedFile(fr, new AssetsManager { AutoLoadExternalDependencies = false });
        var info = sf.m_Objects.Single(o => o.m_PathID == pathId);
        var tree = info.serializedType!.m_Type!;
        var reader = new ObjectReader(fr, sf, info);
        reader.Reset();
        var parsed = TypeTreeHelper.ReadType(tree, reader);
        Assert.Equal(info.byteSize, (uint)(reader.Position - info.byteStart));
        return (sf, info, parsed);
    }

    private static TypeTree BuildSimpleMonoBehaviourTypeTree()
    {
        var nodes = new List<TypeTreeNode> { new("MonoBehaviour", "Base", 0, false) };
        AddMonoBehaviourPrefixNodes(nodes);
        nodes.Add(new TypeTreeNode("int", "value", 1, false));
        AddStringField(nodes, "tag", 1);
        return new TypeTree { m_Nodes = nodes };
    }

    private static TypeTree BuildRichMonoBehaviourTypeTree()
    {
        var nodes = new List<TypeTreeNode> { new("MonoBehaviour", "Base", 0, false) };
        AddMonoBehaviourPrefixNodes(nodes);
        nodes.Add(new TypeTreeNode("SInt16", "shortVal", 1, false));
        nodes.Add(new TypeTreeNode("UInt16", "ushortVal", 1, false));
        nodes.Add(new TypeTreeNode("int", "intVal", 1, false));
        nodes.Add(new TypeTreeNode("UInt32", "uintVal", 1, false));
        nodes.Add(new TypeTreeNode("SInt64", "longVal", 1, false));
        nodes.Add(new TypeTreeNode("UInt64", "ulongVal", 1, false));
        nodes.Add(new TypeTreeNode("float", "floatVal", 1, false));
        nodes.Add(new TypeTreeNode("double", "doubleVal", 1, false));
        nodes.Add(new TypeTreeNode("bool", "flag", 1, align: true));
        AddStringField(nodes, "label", 1);

        nodes.Add(new TypeTreeNode("Vector3f", "pos", 1, false));
        nodes.Add(new TypeTreeNode("float", "x", 2, false));
        nodes.Add(new TypeTreeNode("float", "y", 2, false));
        nodes.Add(new TypeTreeNode("float", "z", 2, false));

        nodes.Add(new TypeTreeNode("PPtr<$GameObject>", "targetRef", 1, false));
        nodes.Add(new TypeTreeNode("int", "m_FileID", 2, false));
        nodes.Add(new TypeTreeNode("SInt64", "m_PathID", 2, false));

        nodes.Add(new TypeTreeNode("vector", "scores", 1, false));
        nodes.Add(new TypeTreeNode("Array", "Array", 2, align: true) { m_TypeFlags = 1 });
        nodes.Add(new TypeTreeNode("int", "size", 3, false));
        nodes.Add(new TypeTreeNode("int", "data", 3, false));

        return new TypeTree { m_Nodes = nodes };
    }

    private static TypeTree BuildSimpleGameObjectTypeTree()
    {
        var nodes = new List<TypeTreeNode>
        {
            new("GameObject", "Base", 0, false),
            new("vector", "m_Component", 1, false),
            new("Array", "Array", 2, align: false) { m_TypeFlags = 1 },
            new("int", "size", 3, false),
            new("ComponentPair", "data", 3, false),
            new("PPtr<Component>", "component", 4, false),
            new("int", "m_FileID", 5, false),
            new("SInt64", "m_PathID", 5, false),
            new("unsigned int", "m_Layer", 1, false)
        };
        AddStringField(nodes, "m_Name", 1);
        nodes.Add(new TypeTreeNode("UInt16", "m_Tag", 1, false));
        nodes.Add(new TypeTreeNode("bool", "m_IsActive", 1, false));
        return new TypeTree { m_Nodes = nodes };
    }

    private static TypeTree BuildV2ManagedRefHostTypeTree()
    {
        var nodes = new List<TypeTreeNode> { new("MonoBehaviour", "Base", 0, false) };
        AddMonoBehaviourPrefixNodes(nodes);
        nodes.Add(new TypeTreeNode("ManagedReference", "link", 1, false));
        nodes.Add(new TypeTreeNode("SInt64", "rid", 2, false));
        nodes.Add(new TypeTreeNode("ManagedReferencesRegistry", "references", 1, false));
        nodes.Add(new TypeTreeNode("int", "version", 2, false));
        nodes.Add(new TypeTreeNode("vector", "RefIds", 2, false));
        nodes.Add(new TypeTreeNode("Array", "Array", 3, align: false) { m_TypeFlags = 1 });
        nodes.Add(new TypeTreeNode("int", "size", 4, false));
        nodes.Add(new TypeTreeNode("ReferencedObject", "data", 4, false));
        nodes.Add(new TypeTreeNode("SInt64", "rid", 5, false));
        nodes.Add(new TypeTreeNode("ReferencedManagedType", "type", 5, false));
        AddStringField(nodes, "class", 6);
        AddStringField(nodes, "ns", 6);
        AddStringField(nodes, "asm", 6);
        nodes.Add(new TypeTreeNode("ReferencedObjectData", "data", 5, false));
        return new TypeTree { m_Nodes = nodes };
    }

    private static TypeTree BuildV3ManagedRefHostTypeTree()
    {
        var nodes = new List<TypeTreeNode> { new("MonoBehaviour", "Base", 0, false) };
        AddMonoBehaviourPrefixNodes(nodes);
        nodes.Add(new TypeTreeNode("bool", "trailingFlag", 1, align: true) { m_TypeFlags = TypeTreeHelper.RegistryFrameFlag });
        nodes.Add(new TypeTreeNode("int", "trailingInt", 1, false));
        nodes.Add(new TypeTreeNode("ManagedReference", "primaryLink", 1, false));
        nodes.Add(new TypeTreeNode("SInt64", "rid", 2, false));
        return new TypeTree { m_Nodes = nodes };
    }

    private static TypeTree BuildPayloadSchema(string typeName, params TypeTreeNode[] fields)
    {
        var nodes = new List<TypeTreeNode> { new(typeName, "Base", 0, false) };
        nodes.AddRange(fields);
        return new TypeTree { m_Nodes = nodes };
    }

    private static TypeTree BuildUnalignedByteBlobSchema()
    {
        return new TypeTree
        {
            m_Nodes =
            [
                new("ByteBlob", "Base", 0, align: false),
                new("vector", "bytes", 1, align: false),
                new("Array", "Array", 2, align: false) { m_TypeFlags = 1 },
                new("int", "size", 3, align: false),
                new("UInt8", "data", 3, align: false)
            ]
        };
    }

    private static TypeTree BuildAlignedRecordSchema()
    {
        var nodes = new List<TypeTreeNode>
        {
            new("AlignedRecord", "Base", 0, align: false),
            new("bool", "flag", 1, align: true),
            new("int", "value", 1, align: false)
        };
        AddStringField(nodes, "label", 1);
        return new TypeTree { m_Nodes = nodes };
    }

    private static void AddMonoBehaviourPrefixNodes(List<TypeTreeNode> nodes)
    {
        nodes.Add(new TypeTreeNode("PPtr<GameObject>", "m_GameObject", 1, false));
        nodes.Add(new TypeTreeNode("int", "m_FileID", 2, false));
        nodes.Add(new TypeTreeNode("SInt64", "m_PathID", 2, false));
        nodes.Add(new TypeTreeNode("UInt8", "m_Enabled", 1, align: true));
        nodes.Add(new TypeTreeNode("PPtr<MonoScript>", "m_Script", 1, false));
        nodes.Add(new TypeTreeNode("int", "m_FileID", 2, false));
        nodes.Add(new TypeTreeNode("SInt64", "m_PathID", 2, false));
        AddStringField(nodes, "m_Name", 1);
    }

    private static void AddStringField(List<TypeTreeNode> nodes, string name, int level)
    {
        nodes.Add(new TypeTreeNode("string", name, level, false));
        nodes.Add(new TypeTreeNode("Array", "Array", level + 1, align: true) { m_TypeFlags = 1 });
        nodes.Add(new TypeTreeNode("int", "size", level + 2, false));
        nodes.Add(new TypeTreeNode("char", "data", level + 2, false) { m_ByteSize = 1 });
    }

    private static void WriteMonoBehaviourPrefix(MemoryStream ms, string name, bool bigEndian)
    {
        WriteInt32(ms, 0, bigEndian);
        WriteInt64(ms, 0L, bigEndian);
        ms.WriteByte(1);
        Align4(ms, 0);
        WriteInt32(ms, 0, bigEndian);
        WriteInt64(ms, 0L, bigEndian);
        WriteAlignedString(ms, name, bigEndian, 0);
    }

    private static byte[] BuildV3HostObjectBytes(
        string prefixName,
        (string Class, string Ns, string Asm)[] types,
        (long Rid, int TypeIndex, byte[] Payload)[] records,
        bool trailingFlag,
        int trailingInt,
        long linkRid,
        bool bigEndian)
    {
        return BuildV3HostObjectBytesWithCustomPayloads(
            prefixName,
            types,
            (ms, _) =>
            {
                var list = new List<(long, int, uint)>(records.Length);
                foreach (var (rid, typeIdx, payload) in records)
                {
                    ms.Write(payload);
                    list.Add((rid, typeIdx, checked((uint)payload.Length)));
                }
                return list;
            },
            trailingFlag,
            trailingInt,
            linkRid,
            bigEndian);
    }

    private static byte[] BuildV3HostObjectBytesWithCustomPayloads(
        string prefixName,
        (string Class, string Ns, string Asm)[] types,
        Func<MemoryStream, long, List<(long Rid, int TypeIndex, uint Size)>> writeRecords,
        bool trailingFlag,
        int trailingInt,
        long linkRid,
        bool bigEndian)
    {
        return BuildObjectBytes(ms =>
        {
            WriteMonoBehaviourPrefix(ms, prefixName, bigEndian);
            long frameStart = ms.Position;
            WriteInt32(ms, 3, bigEndian); // version = 3
            long frameSizePos = ms.Position;
            WriteUInt32(ms, 0u, bigEndian); // placeholder frame size
            WriteInt32(ms, types.Length, bigEndian);
            foreach (var (cls, ns, asm) in types)
            {
                WriteAlignedString(ms, cls, bigEndian, 0);
                WriteAlignedString(ms, ns, bigEndian, 0);
                WriteAlignedString(ms, asm, bigEndian, 0);
            }

            // Write directory placeholder using a separate payload pass to determine entry count & exact alignment.
            using var dryRun = new MemoryStream();
            var dryMeta = writeRecords(dryRun, 0);
            int entryCount = dryMeta.Count;

            WriteInt32(ms, entryCount, bigEndian);
            long dirStart = ms.Position;
            for (int i = 0; i < entryCount; i++)
            {
                WriteInt64(ms, 0L, bigEndian);
                WriteInt32(ms, 0, bigEndian);
                WriteUInt32(ms, 0u, bigEndian);
            }

            var actualEntries = writeRecords(ms, 0);
            long frameEnd = ms.Position;

            ms.Position = dirStart;
            foreach (var (rid, typeIdx, size) in actualEntries)
            {
                WriteInt64(ms, rid, bigEndian);
                WriteInt32(ms, typeIdx, bigEndian);
                WriteUInt32(ms, size, bigEndian);
            }

            ms.Position = frameSizePos;
            WriteUInt32(ms, checked((uint)(frameEnd - frameStart - 8)), bigEndian);
            ms.Position = frameEnd;

            // Trailing host fields
            ms.WriteByte(trailingFlag ? (byte)1 : (byte)0);
            Align4(ms, 0);
            WriteInt32(ms, trailingInt, bigEndian);
            WriteInt64(ms, linkRid, bigEndian);
        });
    }

    private sealed record RefTypeSpec(string ClassName, string Namespace, string Assembly, TypeTree TypeTree);

    private static byte[] BuildSerializedFileV22WithoutTypeTrees(
        (long PathId, int ClassId, byte[] Bytes)[] objects,
        bool bigEndian)
    {
        int[] distinctClassIds = objects.Select(static o => o.ClassId).Distinct().ToArray();
        var typeIndexByClassId = new Dictionary<int, int>(distinctClassIds.Length);
        for (int i = 0; i < distinctClassIds.Length; i++)
        {
            typeIndexByClassId[distinctClassIds[i]] = i;
        }

        using var meta = new MemoryStream();
        WriteCString(meta, "2022.3.20f1");
        WriteInt32(meta, (int)BuildTarget.StandaloneWindows64, bigEndian);
        meta.WriteByte(0); // m_EnableTypeTree = false
        WriteInt32(meta, distinctClassIds.Length, bigEndian);
        foreach (int classId in distinctClassIds)
        {
            WriteInt32(meta, classId, bigEndian);
            meta.WriteByte(0);
            WriteInt16(meta, -1, bigEndian);
            if (classId == (int)ClassIDType.MonoBehaviour)
                meta.Write(new byte[16]);
            meta.Write(new byte[16]);
        }

        WriteInt32(meta, objects.Length, bigEndian);
        long start = 0;
        foreach (var obj in objects)
        {
            Align4(meta, 0);
            WriteInt64(meta, obj.PathId, bigEndian);
            WriteInt64(meta, start, bigEndian);
            WriteUInt32(meta, checked((uint)obj.Bytes.Length), bigEndian);
            WriteInt32(meta, typeIndexByClassId[obj.ClassId], bigEndian);
            start += (obj.Bytes.Length + 7L) & ~7L;
        }

        WriteInt32(meta, 0, bigEndian); // script types
        WriteInt32(meta, 0, bigEndian); // externals
        WriteInt32(meta, 0, bigEndian); // ref types
        WriteCString(meta, string.Empty);

        return WrapSerializedFile(meta.ToArray(), objects.Select(static o => o.Bytes).ToArray(), formatVersion: 22u, bigEndian);
    }

    private static byte[] BuildSerializedFileV22WithTypes(
        (int ClassId, TypeTree Tree)[] types,
        IReadOnlyList<RefTypeSpec> refTypes,
        (long PathId, int TypeIndex, byte[] Bytes)[] objects,
        bool bigEndian)
    {
        using var meta = new MemoryStream();
        WriteCString(meta, "2022.3.20f1");
        WriteInt32(meta, (int)BuildTarget.StandaloneWindows64, bigEndian);
        meta.WriteByte(1); // m_EnableTypeTree = true

        WriteInt32(meta, types.Length, bigEndian);
        foreach (var (classId, tree) in types)
        {
            WriteSerializedTypeV22(meta, classId, isRefType: false, tree, null, null, null, bigEndian);
        }

        WriteInt32(meta, objects.Length, bigEndian);
        long start = 0;
        foreach (var obj in objects)
        {
            Align4(meta, 0);
            WriteInt64(meta, obj.PathId, bigEndian);
            WriteInt64(meta, start, bigEndian);
            WriteUInt32(meta, checked((uint)obj.Bytes.Length), bigEndian);
            WriteInt32(meta, obj.TypeIndex, bigEndian);
            start += (obj.Bytes.Length + 7L) & ~7L;
        }

        WriteInt32(meta, 0, bigEndian); // script types
        WriteInt32(meta, 0, bigEndian); // externals

        WriteInt32(meta, refTypes.Count, bigEndian);
        foreach (var rt in refTypes)
        {
            WriteSerializedTypeV22(meta, (int)ClassIDType.MonoBehaviour, isRefType: true, rt.TypeTree, rt.ClassName, rt.Namespace, rt.Assembly, bigEndian);
        }

        WriteCString(meta, string.Empty);
        return WrapSerializedFile(meta.ToArray(), objects.Select(static o => o.Bytes).ToArray(), formatVersion: 22u, bigEndian);
    }

    private static byte[] BuildSerializedFileV26(
        TypeTree hostTree,
        IReadOnlyList<RefTypeSpec> refTypes,
        byte[] objectBytes,
        bool bigEndian)
    {
        using var meta = new MemoryStream();
        WriteCString(meta, "6000.7.0f1");
        WriteInt32(meta, (int)BuildTarget.StandaloneWindows64, bigEndian);
        meta.WriteByte(1); // m_EnableTypeTree = true

        WriteInt32(meta, 1, bigEndian);
        WriteSerializedTypeV26(meta, (int)ClassIDType.MonoBehaviour, isRefType: false, hostTree, null, null, null, bigEndian);

        WriteInt32(meta, 1, bigEndian);
        Align4(meta, 0);
        WriteInt64(meta, PrimaryPathId, bigEndian);
        WriteInt64(meta, 0L, bigEndian);
        WriteUInt32(meta, checked((uint)objectBytes.Length), bigEndian);
        WriteInt32(meta, 0, bigEndian);

        WriteInt32(meta, 0, bigEndian); // script types
        WriteInt32(meta, 0, bigEndian); // externals

        WriteInt32(meta, refTypes.Count, bigEndian);
        foreach (var rt in refTypes)
        {
            WriteSerializedTypeV26(meta, (int)ClassIDType.MonoBehaviour, isRefType: true, rt.TypeTree, rt.ClassName, rt.Namespace, rt.Assembly, bigEndian);
        }

        WriteInt32(meta, 0, bigEndian); // shared TypeTree definitions count = 0
        WriteCString(meta, string.Empty);

        return WrapSerializedFile(meta.ToArray(), [objectBytes], formatVersion: 26u, bigEndian);
    }

    private static byte[] WrapSerializedFile(byte[] metaBytes, byte[][] objectPayloads, uint formatVersion, bool bigEndian)
    {
        const int headerSize = 48;
        long dataOffset = (headerSize + metaBytes.Length + 7L) & ~7L;
        using var body = new MemoryStream();
        for (int i = 0; i < objectPayloads.Length; i++)
        {
            body.Write(objectPayloads[i]);
            if (i + 1 < objectPayloads.Length)
            {
                while ((body.Position & 7L) != 0)
                    body.WriteByte(0);
            }
        }
        byte[] dataBytes = body.ToArray();
        long totalFileSize = dataOffset + dataBytes.Length;

        using var file = new MemoryStream(checked((int)totalFileSize));
        WriteUInt32BE(file, 0u);
        WriteUInt32BE(file, 0u);
        WriteUInt32BE(file, formatVersion);
        WriteUInt32BE(file, 0u);
        file.WriteByte(bigEndian ? (byte)1 : (byte)0);
        file.Write(new byte[3]);
        WriteUInt32BE(file, checked((uint)metaBytes.Length));
        WriteInt64BE(file, totalFileSize);
        WriteInt64BE(file, dataOffset);
        WriteInt64BE(file, 0L);
        file.Write(metaBytes);
        while (file.Position < dataOffset)
            file.WriteByte(0);
        file.Write(dataBytes);
        return file.ToArray();
    }

    private static void WriteSerializedTypeV22(
        MemoryStream ms,
        int classId,
        bool isRefType,
        TypeTree tree,
        string? cls,
        string? ns,
        string? asm,
        bool bigEndian)
    {
        WriteInt32(ms, classId, bigEndian);
        ms.WriteByte(0);
        WriteInt16(ms, isRefType || classId != (int)ClassIDType.MonoBehaviour ? (short)-1 : (short)0, bigEndian);
        if (classId == (int)ClassIDType.MonoBehaviour)
            ms.Write(new byte[16]);
        ms.Write(new byte[16]);
        WriteTypeTreeBlob(ms, tree, bigEndian);
        if (isRefType)
        {
            WriteCString(ms, cls ?? string.Empty);
            WriteCString(ms, ns ?? string.Empty);
            WriteCString(ms, asm ?? string.Empty);
        }
        else
        {
            WriteInt32(ms, 0, bigEndian);
        }
    }

    private static void WriteSerializedTypeV26(
        MemoryStream ms,
        int classId,
        bool isRefType,
        TypeTree tree,
        string? cls,
        string? ns,
        string? asm,
        bool bigEndian)
    {
        WriteInt32(ms, classId, bigEndian);
        ms.WriteByte(0);
        WriteInt16(ms, isRefType || classId != (int)ClassIDType.MonoBehaviour ? (short)-1 : (short)0, bigEndian);
        if (classId == (int)ClassIDType.MonoBehaviour)
            ms.Write(new byte[16]);
        ms.Write(new byte[16]); // m_OldTypeHash
        ms.Write(new byte[16]); // m_TypeTreeHash

        using var tthm = new MemoryStream();
        WriteUInt32(tthm, 0x7474686Du, bigEndian); // 'tthm'
        WriteUInt32(tthm, 33u, bigEndian); // native format 26 dataVersion
        WriteTypeTreeBlob(tthm, tree, bigEndian);
        WriteInt32(tthm, 0, bigEndian); // shared hash count = 0

        byte[] block = tthm.ToArray();
        WriteUInt32(ms, checked((uint)block.Length), bigEndian);
        ms.Write(block);

        if (isRefType)
        {
            WriteCString(ms, cls ?? string.Empty);
            WriteCString(ms, ns ?? string.Empty);
            WriteCString(ms, asm ?? string.Empty);
        }
        else
        {
            WriteInt32(ms, 0, bigEndian);
        }
    }

    private static void WriteTypeTreeBlob(MemoryStream ms, TypeTree tree, bool bigEndian)
    {
        var nodes = tree.m_Nodes;
        var stringOffsets = new Dictionary<string, uint>(StringComparer.Ordinal);
        using var strBuf = new MemoryStream();
        uint GetOffset(string s)
        {
            if (stringOffsets.TryGetValue(s, out uint off))
                return off;
            off = checked((uint)strBuf.Position);
            byte[] bytes = Encoding.UTF8.GetBytes(s);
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

    private static int GetDefaultByteSize(string type) => type switch
    {
        "bool" or "UInt8" or "SInt8" or "char" => 1,
        "short" or "SInt16" or "UInt16" or "unsigned short" => 2,
        "int" or "SInt32" or "UInt32" or "unsigned int" or "float" => 4,
        "SInt64" or "UInt64" or "long long" or "double" => 8,
        _ => -1
    };

    private static byte[] EncodeTransformObject(
        int gameObjectFileId,
        long gameObjectPathId,
        Quaternion rotation,
        Vector3 position,
        Vector3 scale,
        (int FileId, long PathId)[] children,
        (int FileId, long PathId) father,
        bool bigEndian)
    {
        return BuildObjectBytes(ms =>
        {
            WriteInt32(ms, gameObjectFileId, bigEndian);
            WriteInt64(ms, gameObjectPathId, bigEndian);
            WriteSingle(ms, rotation.X, bigEndian);
            WriteSingle(ms, rotation.Y, bigEndian);
            WriteSingle(ms, rotation.Z, bigEndian);
            WriteSingle(ms, rotation.W, bigEndian);
            WriteSingle(ms, position.X, bigEndian);
            WriteSingle(ms, position.Y, bigEndian);
            WriteSingle(ms, position.Z, bigEndian);
            WriteSingle(ms, scale.X, bigEndian);
            WriteSingle(ms, scale.Y, bigEndian);
            WriteSingle(ms, scale.Z, bigEndian);
            WriteInt32(ms, children.Length, bigEndian);
            foreach (var (fid, pid) in children)
            {
                WriteInt32(ms, fid, bigEndian);
                WriteInt64(ms, pid, bigEndian);
            }
            WriteInt32(ms, father.FileId, bigEndian);
            WriteInt64(ms, father.PathId, bigEndian);
        });
    }

    private static byte[] EncodeGameObject(
        (int FileId, long PathId)[] components,
        int layer,
        string name,
        ushort tag,
        bool isActive,
        bool bigEndian)
    {
        return BuildObjectBytes(ms =>
        {
            WriteInt32(ms, components.Length, bigEndian);
            foreach (var (fid, pid) in components)
            {
                WriteInt32(ms, fid, bigEndian);
                WriteInt64(ms, pid, bigEndian);
            }
            WriteInt32(ms, layer, bigEndian);
            WriteAlignedString(ms, name, bigEndian, 0);
            WriteUInt16(ms, tag, bigEndian);
            ms.WriteByte(isActive ? (byte)1 : (byte)0);
        });
    }

    private static byte[] EncodeTextAsset(string name, string script, bool bigEndian)
    {
        return BuildObjectBytes(ms =>
        {
            WriteAlignedString(ms, name, bigEndian, 0);
            WriteAlignedString(ms, script, bigEndian, 0);
        });
    }

    private static void WriteUnityFsV7Bundle(
        string outputPath,
        (string Path, uint Flags, byte[] Data)[] entries,
        int blocksInfoCodecId,
        int dataBlockCodecId,
        byte[] payloadBytes)
    {
        var nodes = new List<(long Offset, long Size, uint Flags, string Path)>(entries.Length);
        long offset = 0;
        foreach (var (path, flags, data) in entries)
        {
            nodes.Add((offset, data.Length, flags, path));
            offset += data.Length;
        }
        WriteSyntheticUnityFsV7Bundle(
            outputPath,
            blocks: [((uint)payloadBytes.Length, (uint)payloadBytes.Length, (ushort)dataBlockCodecId)],
            nodes: nodes,
            blocksInfoCodecId: blocksInfoCodecId,
            blocksInfoTransform: static raw => raw,
            rawBlockPayloads: [payloadBytes]);
    }

    private static void WriteSyntheticUnityFsV7Bundle(
        string outputPath,
        IReadOnlyList<(uint Uncompressed, uint Compressed, ushort Flags)> blocks,
        IReadOnlyList<(long Offset, long Size, uint Flags, string Path)> nodes,
        int blocksInfoCodecId,
        Func<byte[], byte[]> blocksInfoTransform,
        IReadOnlyList<byte[]> rawBlockPayloads)
    {
        using var infoMs = new MemoryStream();
        infoMs.Write(new byte[16]); // UncompressedDataHash
        WriteInt32BE(infoMs, blocks.Count);
        foreach (var (uncomp, comp, flags) in blocks)
        {
            WriteUInt32BE(infoMs, uncomp);
            WriteUInt32BE(infoMs, comp);
            WriteUInt16BE(infoMs, flags);
        }
        WriteInt32BE(infoMs, nodes.Count);
        foreach (var (offset, size, flags, path) in nodes)
        {
            WriteInt64BE(infoMs, offset);
            WriteInt64BE(infoMs, size);
            WriteUInt32BE(infoMs, flags);
            WriteCString(infoMs, path);
        }

        byte[] blocksInfoRaw = infoMs.ToArray();
        byte[] blocksInfoEncoded = blocksInfoTransform(blocksInfoRaw);

        using var output = new FileStream(outputPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        output.Write("UnityFS\0"u8);
        WriteUInt32BE(output, 7u);
        output.Write("5.x.x\0"u8);
        output.Write("6000.5.10f1\0"u8);
        long sizePos = output.Position;
        WriteInt64BE(output, 0L);
        WriteUInt32BE(output, checked((uint)blocksInfoEncoded.Length));
        WriteUInt32BE(output, checked((uint)blocksInfoRaw.Length));
        uint archiveFlags = (uint)(blocksInfoCodecId & 0x3F)
            | (uint)ArchiveFlags.BlocksAndDirectoryInfoCombined
            | (uint)ArchiveFlags.BlockInfoNeedPaddingAtStart;
        WriteUInt32BE(output, archiveFlags);

        PadTo16(output);
        output.Write(blocksInfoEncoded);
        PadTo16(output);
        foreach (byte[] blockData in rawBlockPayloads)
        {
            output.Write(blockData);
        }

        long totalLength = output.Length;
        output.Position = sizePos;
        WriteInt64BE(output, totalLength);
    }

    private static byte[] CompressZstd(byte[] raw)
    {
        byte[] dst = new byte[checked((int)ZstandardEncoder.GetMaxCompressedLength(raw.Length))];
        Assert.True(ZstandardEncoder.TryCompress(raw, dst, out int written, quality: 3, windowLog2: ZstandardCompressionOptions.DefaultWindowLog2));
        return dst.AsSpan(0, written).ToArray();
    }

    private static void PadTo16(Stream s)
    {
        while ((s.Position & 15L) != 0)
            s.WriteByte(0);
    }

    private static byte[] BuildObjectBytes(Action<MemoryStream> write)
    {
        using var ms = new MemoryStream();
        write(ms);
        return ms.ToArray();
    }

    private static void WriteCString(Stream s, string text)
    {
        s.Write(Encoding.UTF8.GetBytes(text));
        s.WriteByte(0);
    }

    private static void WriteAlignedString(MemoryStream ms, string text, bool bigEndian, long alignBase)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        WriteInt32(ms, utf8.Length, bigEndian);
        if (utf8.Length > 0)
        {
            ms.Write(utf8);
            Align4(ms, alignBase);
        }
    }

    private static void Align4(MemoryStream ms, long alignBase)
    {
        while (((ms.Position - alignBase) & 3L) != 0)
            ms.WriteByte(0);
    }

    private static void WriteInt16(Stream s, short v, bool bigEndian)
    {
        Span<byte> b = stackalloc byte[2];
        if (bigEndian) BinaryPrimitives.WriteInt16BigEndian(b, v);
        else BinaryPrimitives.WriteInt16LittleEndian(b, v);
        s.Write(b);
    }

    private static void WriteUInt16(Stream s, ushort v, bool bigEndian)
    {
        Span<byte> b = stackalloc byte[2];
        if (bigEndian) BinaryPrimitives.WriteUInt16BigEndian(b, v);
        else BinaryPrimitives.WriteUInt16LittleEndian(b, v);
        s.Write(b);
    }

    private static void WriteUInt16BE(Stream s, ushort v) => WriteUInt16(s, v, bigEndian: true);

    private static void WriteInt32(Stream s, int v, bool bigEndian)
    {
        Span<byte> b = stackalloc byte[4];
        if (bigEndian) BinaryPrimitives.WriteInt32BigEndian(b, v);
        else BinaryPrimitives.WriteInt32LittleEndian(b, v);
        s.Write(b);
    }

    private static void WriteInt32BE(Stream s, int v) => WriteInt32(s, v, bigEndian: true);

    private static void WriteUInt32(Stream s, uint v, bool bigEndian)
    {
        Span<byte> b = stackalloc byte[4];
        if (bigEndian) BinaryPrimitives.WriteUInt32BigEndian(b, v);
        else BinaryPrimitives.WriteUInt32LittleEndian(b, v);
        s.Write(b);
    }

    private static void WriteUInt32BE(Stream s, uint v) => WriteUInt32(s, v, bigEndian: true);

    private static void WriteInt64(Stream s, long v, bool bigEndian)
    {
        Span<byte> b = stackalloc byte[8];
        if (bigEndian) BinaryPrimitives.WriteInt64BigEndian(b, v);
        else BinaryPrimitives.WriteInt64LittleEndian(b, v);
        s.Write(b);
    }

    private static void WriteInt64BE(Stream s, long v) => WriteInt64(s, v, bigEndian: true);

    private static void WriteUInt64(Stream s, ulong v, bool bigEndian)
    {
        Span<byte> b = stackalloc byte[8];
        if (bigEndian) BinaryPrimitives.WriteUInt64BigEndian(b, v);
        else BinaryPrimitives.WriteUInt64LittleEndian(b, v);
        s.Write(b);
    }

    private static void WriteSingle(Stream s, float v, bool bigEndian)
    {
        Span<byte> b = stackalloc byte[4];
        if (bigEndian) BinaryPrimitives.WriteSingleBigEndian(b, v);
        else BinaryPrimitives.WriteSingleLittleEndian(b, v);
        s.Write(b);
    }

    private static void WriteDouble(Stream s, double v, bool bigEndian)
    {
        Span<byte> b = stackalloc byte[8];
        if (bigEndian) BinaryPrimitives.WriteDoubleBigEndian(b, v);
        else BinaryPrimitives.WriteDoubleLittleEndian(b, v);
        s.Write(b);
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
