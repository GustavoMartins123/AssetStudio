#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Editing;
using Xunit;

namespace AssetStudio.Tests;

public sealed class LegacySyntheticFormatCorpusTests
{
    [Theory]
    [InlineData(SerializedFileFormatVersion.Unknown_2, false, false)]
    [InlineData(SerializedFileFormatVersion.Unknown_2, true, false)]
    [InlineData(SerializedFileFormatVersion.Unknown_3, false, false)]
    [InlineData(SerializedFileFormatVersion.Unknown_3, true, false)]
    [InlineData(SerializedFileFormatVersion.Unknown_5, false, false)]
    [InlineData(SerializedFileFormatVersion.Unknown_5, true, false)]
    [InlineData(SerializedFileFormatVersion.Unknown_6, false, false)]
    [InlineData(SerializedFileFormatVersion.Unknown_6, true, false)]
    [InlineData(SerializedFileFormatVersion.Unknown_7, false, false)]
    [InlineData(SerializedFileFormatVersion.Unknown_7, true, false)]
    [InlineData(SerializedFileFormatVersion.Unknown_8, false, false)]
    [InlineData(SerializedFileFormatVersion.Unknown_8, true, false)]
    [InlineData(SerializedFileFormatVersion.Unknown_7, false, true)]
    [InlineData(SerializedFileFormatVersion.Unknown_7, true, true)]
    [InlineData(SerializedFileFormatVersion.Unknown_8, false, true)]
    [InlineData(SerializedFileFormatVersion.Unknown_8, true, true)]
    public void FormatsBelow9_MetadataAtEnd_LeAndBe_32And64BitPathIds_RoundTripSmallerLargerEqual(
        SerializedFileFormatVersion format,
        bool bigEndian,
        bool bigIdEnabled)
    {
        string unityVersion = format switch
        {
            SerializedFileFormatVersion.Unknown_7 => "3.0.0b5",
            SerializedFileFormatVersion.Unknown_8 => "3.4.2f1",
            _ => "2.5.0f5"
        };

        long pathId0 = bigIdEnabled ? 0x0000_0001_1111_0001L : 101L;
        long pathIdTarget = bigIdEnabled ? 0x0000_0001_2222_0002L : 202L;
        long pathId2 = bigIdEnabled ? 0x0000_0001_3333_0003L : 303L;

        byte[] obj0Bytes = EncodeTextAsset("alpha", "untouched-first-text", bigEndian, includePathName: true, "Assets/alpha.txt");
        byte[] objTargetBytes = EncodeTextAsset("middle", "baseline-payload-16b", bigEndian, includePathName: true, "Assets/middle.txt");
        byte[] obj2Bytes = EncodeTextAsset("omega", "untouched-third-text", bigEndian, includePathName: true, "Assets/omega.txt");

        byte[] gapAfter0 = [0xDE, 0xAD, 0xBE, 0xEF, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88];
        byte[] gapAfterTarget = [0xCA, 0xFE, 0xBA, 0xBE, 0x99, 0xAA, 0xBB, 0xCC];
        byte[] gapBeforeMeta = [0xFE, 0xED, 0xFA, 0xCE, 0x01, 0x02, 0x03, 0x04];

        var textTree = BuildTextAssetTypeTree(includePathName: true);
        var externals = new[]
        {
            new SyntheticExternalSpec(new Guid("11223344-5566-7788-99aa-bbccddeeff00"), 1, "sharedassets0.assets")
        };

        uint legacyDataOffset = ((uint)format & 1u) == 0u ? 0u : 16u;
        byte[] originalFile = BuildHistoricalSerializedFile(
            format: format,
            bigEndian: bigEndian,
            unityVersion: unityVersion,
            targetPlatform: BuildTarget.StandaloneWindows,
            enableTypeTree: true,
            bigIdEnabled: bigIdEnabled,
            types: [new SyntheticTypeSpec((int)ClassIDType.TextAsset, Tree: textTree)],
            objects:
            [
                new SyntheticObjectSpec(pathId0, (int)ClassIDType.TextAsset, (int)ClassIDType.TextAsset, obj0Bytes, IsDestroyed: 0, TrailingGap: gapAfter0),
                new SyntheticObjectSpec(pathIdTarget, (int)ClassIDType.TextAsset, (int)ClassIDType.TextAsset, objTargetBytes, IsDestroyed: 0, TrailingGap: gapAfterTarget),
                new SyntheticObjectSpec(pathId2, (int)ClassIDType.TextAsset, (int)ClassIDType.TextAsset, obj2Bytes, IsDestroyed: 1, TrailingGap: gapBeforeMeta)
            ],
            scriptTypes: [],
            externals: externals,
            refTypes: [],
            userInformation: "legacy-metadata-at-end",
            legacyDataOffsetOverride: legacyDataOffset);

        uint origMetaSize = BinaryPrimitives.ReadUInt32BigEndian(originalFile.AsSpan(0, 4));
        uint origFileSize = BinaryPrimitives.ReadUInt32BigEndian(originalFile.AsSpan(4, 4));
        Assert.Equal((uint)originalFile.Length, origFileSize);
        long origMetaStart = origFileSize - origMetaSize;
        Assert.Equal(bigEndian ? (byte)1 : (byte)0, originalFile[origMetaStart]);

        using var temp = new TempTestDir("as-fmt-lt9-");
        string srcPath = Path.Combine(temp.Root, $"legacy_{(uint)format}_{(bigEndian ? "be" : "le")}.assets");
        File.WriteAllBytes(srcPath, originalFile);

        (string Tag, string Replacement)[] edits =
        [
            ("smaller", "tiny"),
            ("equal", "equal-size-edit-16bb"),
            ("larger", "this-is-a-significantly-larger-historical-text-asset-payload-to-shift-trailing-metadata")
        ];

        foreach (var (tag, replacementText) in edits)
        {
            string outPath = Path.Combine(temp.Root, $"edited_{tag}.assets");
            TextAssetEditor.WriteEditedCopy(srcPath, pathIdTarget, Encoding.UTF8.GetBytes(replacementText).AsSpan(), outPath);

            byte[] patchedBytes = File.ReadAllBytes(outPath);
            uint patchedMetaSize = BinaryPrimitives.ReadUInt32BigEndian(patchedBytes.AsSpan(0, 4));
            uint patchedFileSize = BinaryPrimitives.ReadUInt32BigEndian(patchedBytes.AsSpan(4, 4));
            uint patchedFormatRaw = BinaryPrimitives.ReadUInt32BigEndian(patchedBytes.AsSpan(8, 4));
            uint patchedDataOffset = BinaryPrimitives.ReadUInt32BigEndian(patchedBytes.AsSpan(12, 4));

            Assert.Equal((uint)format, patchedFormatRaw);
            Assert.Equal(origMetaSize, patchedMetaSize);
            Assert.Equal((uint)patchedBytes.Length, patchedFileSize);
            Assert.Equal(legacyDataOffset, patchedDataOffset);

            long patchedMetaStart = patchedFileSize - patchedMetaSize;
            Assert.Equal(bigEndian ? (byte)1 : (byte)0, patchedBytes[patchedMetaStart]);

            using (var am = new AssetsManager { AutoLoadExternalDependencies = false })
            {
                am.LoadFiles(outPath);
                var sf = Assert.Single(am.assetsFileList);
                Assert.Equal(format, sf.header.m_Version);
                Assert.Equal(bigEndian ? (byte)1 : (byte)0, sf.header.m_Endianess);
                Assert.Equal(bigIdEnabled ? 1 : 0, sf.bigIDEnabled);
                Assert.Equal(3, sf.m_Objects.Count);

                var info0 = sf.ObjectInfoDic[pathId0];
                var infoTarget = sf.ObjectInfoDic[pathIdTarget];
                var info2 = sf.ObjectInfoDic[pathId2];

                Assert.Equal((ushort)1, info2.isDestroyed);
                Assert.Equal(obj0Bytes, patchedBytes.AsSpan(checked((int)info0.byteStart), checked((int)info0.byteSize)).ToArray());
                Assert.Equal(obj2Bytes, patchedBytes.AsSpan(checked((int)info2.byteStart), checked((int)info2.byteSize)).ToArray());

                Assert.Equal(gapAfter0, patchedBytes.AsSpan(checked((int)(info0.byteStart + info0.byteSize)), gapAfter0.Length).ToArray());
                Assert.Equal(gapAfterTarget, patchedBytes.AsSpan(checked((int)(infoTarget.byteStart + infoTarget.byteSize)), gapAfterTarget.Length).ToArray());
                Assert.Equal(gapBeforeMeta, patchedBytes.AsSpan(checked((int)(info2.byteStart + info2.byteSize)), gapBeforeMeta.Length).ToArray());
                Assert.Equal(patchedMetaStart, info2.byteStart + info2.byteSize + gapBeforeMeta.Length);

                var ext = Assert.Single(sf.m_Externals);
                Assert.Equal("sharedassets0.assets", ext.pathName);
                if (format >= SerializedFileFormatVersion.Unknown_5)
                {
                    Assert.Equal("legacy-metadata-at-end", sf.userInformation);
                    Assert.Equal(new Guid("11223344-5566-7788-99aa-bbccddeeff00"), ext.guid);
                    Assert.Equal(1, ext.type);
                }

                var editedText = sf.Objects.OfType<TextAsset>().Single(t => t.m_PathID == pathIdTarget);
                Assert.Equal(replacementText, Encoding.UTF8.GetString(editedText.m_Script));
                Assert.Equal("Assets/middle.txt", editedText.m_PathName);

                var firstText = sf.Objects.OfType<TextAsset>().Single(t => t.m_PathID == pathId0);
                Assert.Equal("untouched-first-text", Encoding.UTF8.GetString(firstText.m_Script));
            }

            var report = EditRoundTripVerifier.VerifyRoundTrip(
                srcPath,
                outPath,
                [new EditedObjectExpectation { PathId = pathIdTarget, ExpectedClassId = ClassIDType.TextAsset }]);
            Assert.True(report.Passed, report.ToSummaryString());
        }
    }

    [Theory]
    [InlineData(SerializedFileFormatVersion.Unknown_9, false)]
    [InlineData(SerializedFileFormatVersion.Unknown_9, true)]
    [InlineData(SerializedFileFormatVersion.Unknown_10, false)]
    [InlineData(SerializedFileFormatVersion.Unknown_10, true)]
    [InlineData(SerializedFileFormatVersion.HasScriptTypeIndex, false)]
    [InlineData(SerializedFileFormatVersion.HasScriptTypeIndex, true)]
    [InlineData(SerializedFileFormatVersion.Unknown_12, false)]
    [InlineData(SerializedFileFormatVersion.Unknown_12, true)]
    [InlineData(SerializedFileFormatVersion.HasTypeTreeHashes, false)]
    [InlineData(SerializedFileFormatVersion.HasTypeTreeHashes, true)]
    [InlineData(SerializedFileFormatVersion.Unknown_14, false)]
    [InlineData(SerializedFileFormatVersion.Unknown_14, true)]
    [InlineData(SerializedFileFormatVersion.SupportsStrippedObject, false)]
    [InlineData(SerializedFileFormatVersion.SupportsStrippedObject, true)]
    [InlineData(SerializedFileFormatVersion.RefactoredClassId, false)]
    [InlineData(SerializedFileFormatVersion.RefactoredClassId, true)]
    [InlineData(SerializedFileFormatVersion.RefactorTypeData, false)]
    [InlineData(SerializedFileFormatVersion.RefactorTypeData, true)]
    [InlineData(SerializedFileFormatVersion.RefactorShareableTypeTreeData, false)]
    [InlineData(SerializedFileFormatVersion.RefactorShareableTypeTreeData, true)]
    [InlineData(SerializedFileFormatVersion.TypeTreeNodeWithTypeFlags, false)]
    [InlineData(SerializedFileFormatVersion.TypeTreeNodeWithTypeFlags, true)]
    [InlineData(SerializedFileFormatVersion.SupportsRefObject, false)]
    [InlineData(SerializedFileFormatVersion.SupportsRefObject, true)]
    [InlineData(SerializedFileFormatVersion.StoresTypeDependencies, false)]
    [InlineData(SerializedFileFormatVersion.StoresTypeDependencies, true)]
    public void Formats9To21_20ByteHeader_LeAndBe_PreservesFormatMetadataAndPPtrs(
        SerializedFileFormatVersion format,
        bool bigEndian)
    {
        string unityVersion = format switch
        {
            SerializedFileFormatVersion.Unknown_9 => "4.6.9f1",
            SerializedFileFormatVersion.Unknown_10 => "5.0.0f4",
            SerializedFileFormatVersion.HasScriptTypeIndex => "5.0.0f4",
            SerializedFileFormatVersion.Unknown_12 => "5.0.0f4",
            SerializedFileFormatVersion.HasTypeTreeHashes => "5.0.0f4",
            SerializedFileFormatVersion.Unknown_14 => "5.0.0f4",
            SerializedFileFormatVersion.SupportsStrippedObject => "5.3.8f1",
            SerializedFileFormatVersion.RefactoredClassId => "5.5.0a6",
            SerializedFileFormatVersion.RefactorTypeData => "5.6.7f1",
            SerializedFileFormatVersion.RefactorShareableTypeTreeData => "2019.1.0a12",
            SerializedFileFormatVersion.TypeTreeNodeWithTypeFlags => "2019.1.14f1",
            SerializedFileFormatVersion.SupportsRefObject => "2019.2.21f1",
            SerializedFileFormatVersion.StoresTypeDependencies => "2019.4.40f1",
            _ => throw new ArgumentOutOfRangeException(nameof(format))
        };

        var profile = new UnityFormatProfile(format, ParseVersionParts(unityVersion), BuildTarget.StandaloneWindows64, bigEndian);
        bool pathId64 = profile.HasPPtr64BitPathId;
        bool includePathName = profile.HasTextAssetPathName;
        bool componentPair = profile.HasGameObjectComponentPair;

        long textTargetId = pathId64 ? 0x0000_0002_0000_0010L : 10L;
        long textSiblingId = pathId64 ? 0x0000_0002_0000_0020L : 20L;
        long gameObjectId = pathId64 ? 0x0000_0002_0000_0030L : 30L;
        long transformId = pathId64 ? 0x0000_0002_0000_0040L : 40L;

        byte[] targetTextBytes = EncodeTextAsset("doc_main", "original-historical-text", bigEndian, includePathName, "Assets/doc.txt");
        byte[] siblingTextBytes = EncodeTextAsset("doc_side", "untouched-sibling", bigEndian, includePathName, "Assets/side.txt");
        byte[] goBytes = EncodeGameObject([(0, transformId)], layer: 4, name: "LegacyNode", tag: 2, isActive: true, bigEndian, pathId64, componentPair);
        byte[] trBytes = EncodeTransform(0, gameObjectId, new Quaternion(0f, 0f, 0f, 1f), new Vector3(1f, 2f, 3f), new Vector3(1f, 1f, 1f), [], (0, 0L), bigEndian, pathId64);

        var textTree = BuildTextAssetTypeTree(includePathName);
        var goTree = BuildGameObjectTypeTree(pathId64, componentPair);
        var trTree = BuildTransformTypeTree(pathId64);

        SyntheticTypeSpec[] types =
        [
            new SyntheticTypeSpec((int)ClassIDType.TextAsset, ScriptTypeIndex: 0, Tree: textTree, TypeDependencies: [1, 2]),
            new SyntheticTypeSpec((int)ClassIDType.GameObject, ScriptTypeIndex: -1, Tree: goTree, TypeDependencies: [2]),
            new SyntheticTypeSpec((int)ClassIDType.Transform, ScriptTypeIndex: -1, Tree: trTree, TypeDependencies: [])
        ];

        bool usesTypeIndex = format >= SerializedFileFormatVersion.RefactoredClassId;
        byte strippedFlag = format is SerializedFileFormatVersion.SupportsStrippedObject or SerializedFileFormatVersion.RefactoredClassId
            ? (byte)1
            : (byte)0;

        SyntheticObjectSpec[] objects =
        [
            new SyntheticObjectSpec(textTargetId, usesTypeIndex ? 0 : (int)ClassIDType.TextAsset, (int)ClassIDType.TextAsset, targetTextBytes, ScriptTypeIndex: 0, Stripped: 0),
            new SyntheticObjectSpec(textSiblingId, usesTypeIndex ? 0 : (int)ClassIDType.TextAsset, (int)ClassIDType.TextAsset, siblingTextBytes, ScriptTypeIndex: 0, Stripped: strippedFlag),
            new SyntheticObjectSpec(gameObjectId, usesTypeIndex ? 1 : (int)ClassIDType.GameObject, (int)ClassIDType.GameObject, goBytes, ScriptTypeIndex: -1, Stripped: 0),
            new SyntheticObjectSpec(transformId, usesTypeIndex ? 2 : (int)ClassIDType.Transform, (int)ClassIDType.Transform, trBytes, ScriptTypeIndex: -1, Stripped: 0)
        ];

        (int FileIndex, long LocalId)[] scriptTypes = format >= SerializedFileFormatVersion.HasScriptTypeIndex
            ? [(0, pathId64 ? 0x0000_0003_0000_0123L : 123L)]
            : [];

        SyntheticTypeSpec[] refTypes = format >= SerializedFileFormatVersion.SupportsRefObject
            ?
            [
                new SyntheticTypeSpec(
                    ClassId: -1,
                    ScriptTypeIndex: 0,
                    Tree: BuildRefPayloadTypeTree(),
                    KlassName: "HistoricalRefPayload",
                    NameSpace: "Corpus.Tests",
                    AsmName: "CorpusAsm")
            ]
            : [];

        byte[] originalFile = BuildHistoricalSerializedFile(
            format: format,
            bigEndian: bigEndian,
            unityVersion: unityVersion,
            targetPlatform: BuildTarget.StandaloneWindows64,
            enableTypeTree: true,
            bigIdEnabled: false,
            types: types,
            objects: objects,
            scriptTypes: scriptTypes,
            externals: [new SyntheticExternalSpec(new Guid("aabbccdd-1122-3344-5566-77889900aabb"), 0, "resources.assets")],
            refTypes: refTypes,
            userInformation: "historical-corpus-user-info");

        uint origMetaSize = BinaryPrimitives.ReadUInt32BigEndian(originalFile.AsSpan(0, 4));
        uint origDataOffset = BinaryPrimitives.ReadUInt32BigEndian(originalFile.AsSpan(12, 4));

        using var temp = new TempTestDir("as-fmt-9-21-");
        string srcPath = Path.Combine(temp.Root, $"fmt_{(uint)format}_{(bigEndian ? "be" : "le")}.assets");
        string outPath = Path.Combine(temp.Root, $"fmt_{(uint)format}_{(bigEndian ? "be" : "le")}_edited.assets");
        File.WriteAllBytes(srcPath, originalFile);

        const string updatedText = "updated-payload-preserving-original-format-version-without-upgrading-to-v22";
        TextAssetEditor.WriteEditedCopy(srcPath, textTargetId, Encoding.UTF8.GetBytes(updatedText).AsSpan(), outPath);

        byte[] patchedBytes = File.ReadAllBytes(outPath);
        Assert.Equal(origMetaSize, BinaryPrimitives.ReadUInt32BigEndian(patchedBytes.AsSpan(0, 4)));
        Assert.Equal((uint)patchedBytes.Length, BinaryPrimitives.ReadUInt32BigEndian(patchedBytes.AsSpan(4, 4)));
        Assert.Equal((uint)format, BinaryPrimitives.ReadUInt32BigEndian(patchedBytes.AsSpan(8, 4)));
        Assert.Equal(origDataOffset, BinaryPrimitives.ReadUInt32BigEndian(patchedBytes.AsSpan(12, 4)));
        Assert.Equal(bigEndian ? (byte)1 : (byte)0, patchedBytes[16]);

        using (var am = new AssetsManager { AutoLoadExternalDependencies = false })
        {
            am.LoadFiles(outPath);
            var sf = Assert.Single(am.assetsFileList);
            Assert.Equal(format, sf.header.m_Version);
            Assert.NotEqual(SerializedFileFormatVersion.LargeFilesSupport, sf.header.m_Version);
            Assert.Equal(origMetaSize, sf.header.m_MetadataSize);
            Assert.Equal((long)origDataOffset, sf.header.m_DataOffset);
            Assert.Equal(bigEndian ? (byte)1 : (byte)0, sf.header.m_Endianess);
            Assert.Equal("historical-corpus-user-info", sf.userInformation);

            if (format is SerializedFileFormatVersion.SupportsStrippedObject or SerializedFileFormatVersion.RefactoredClassId)
            {
                Assert.Equal((byte)1, sf.ObjectInfoDic[textSiblingId].stripped);
            }

            if (format >= SerializedFileFormatVersion.HasScriptTypeIndex)
            {
                Assert.Equal((short)0, sf.m_Types[0].m_ScriptTypeIndex);
                Assert.Equal((short)-1, sf.m_Types[1].m_ScriptTypeIndex);
            }

            if (format >= SerializedFileFormatVersion.SupportsRefObject)
            {
                Assert.NotNull(sf.m_RefTypes);
                var rt = Assert.Single(sf.m_RefTypes!);
                Assert.Equal(-1, rt.classID);
                if (format >= SerializedFileFormatVersion.StoresTypeDependencies)
                {
                    Assert.Equal("HistoricalRefPayload", rt.m_KlassName);
                    Assert.Equal("Corpus.Tests", rt.m_NameSpace);
                    Assert.Equal("CorpusAsm", rt.m_AsmName);
                    Assert.Equal(new[] { 1, 2 }, sf.m_Types[0].m_TypeDependencies);
                }
            }

            var edited = sf.Objects.OfType<TextAsset>().Single(t => t.m_PathID == textTargetId);
            Assert.Equal(updatedText, Encoding.UTF8.GetString(edited.m_Script));

            var go = sf.Objects.OfType<GameObject>().Single(g => g.m_PathID == gameObjectId);
            Assert.Equal(transformId, Assert.Single(go.m_Components).m_PathID);
            var tr = sf.Objects.OfType<Transform>().Single(t => t.m_PathID == transformId);
            Assert.Equal(gameObjectId, tr.m_GameObject.m_PathID);
        }

        var report = EditRoundTripVerifier.VerifyRoundTrip(
            srcPath,
            outPath,
            [new EditedObjectExpectation { PathId = textTargetId, ExpectedClassId = ClassIDType.TextAsset }]);
        Assert.True(report.Passed, report.ToSummaryString());
        Assert.True(report.UntouchedPPtrReferencesVerified > 0);
    }

    [Theory]
    [InlineData(SerializedFileFormatVersion.Unknown_2, false)]
    [InlineData(SerializedFileFormatVersion.Unknown_2, true)]
    [InlineData(SerializedFileFormatVersion.Unknown_3, false)]
    [InlineData(SerializedFileFormatVersion.Unknown_3, true)]
    [InlineData(SerializedFileFormatVersion.Unknown_5, false)]
    [InlineData(SerializedFileFormatVersion.Unknown_5, true)]
    [InlineData(SerializedFileFormatVersion.Unknown_6, false)]
    [InlineData(SerializedFileFormatVersion.Unknown_6, true)]
    [InlineData(SerializedFileFormatVersion.Unknown_7, false)]
    [InlineData(SerializedFileFormatVersion.Unknown_7, true)]
    [InlineData(SerializedFileFormatVersion.Unknown_8, false)]
    [InlineData(SerializedFileFormatVersion.Unknown_8, true)]
    [InlineData(SerializedFileFormatVersion.Unknown_9, false)]
    [InlineData(SerializedFileFormatVersion.Unknown_9, true)]
    [InlineData(SerializedFileFormatVersion.Unknown_10, false)]
    [InlineData(SerializedFileFormatVersion.Unknown_10, true)]
    [InlineData(SerializedFileFormatVersion.HasScriptTypeIndex, false)]
    [InlineData(SerializedFileFormatVersion.HasScriptTypeIndex, true)]
    [InlineData(SerializedFileFormatVersion.Unknown_12, false)]
    [InlineData(SerializedFileFormatVersion.Unknown_12, true)]
    [InlineData(SerializedFileFormatVersion.HasTypeTreeHashes, false)]
    [InlineData(SerializedFileFormatVersion.HasTypeTreeHashes, true)]
    [InlineData(SerializedFileFormatVersion.Unknown_14, false)]
    [InlineData(SerializedFileFormatVersion.Unknown_14, true)]
    [InlineData(SerializedFileFormatVersion.SupportsStrippedObject, false)]
    [InlineData(SerializedFileFormatVersion.SupportsStrippedObject, true)]
    [InlineData(SerializedFileFormatVersion.RefactoredClassId, false)]
    [InlineData(SerializedFileFormatVersion.RefactoredClassId, true)]
    [InlineData(SerializedFileFormatVersion.RefactorTypeData, false)]
    [InlineData(SerializedFileFormatVersion.RefactorTypeData, true)]
    [InlineData(SerializedFileFormatVersion.RefactorShareableTypeTreeData, false)]
    [InlineData(SerializedFileFormatVersion.RefactorShareableTypeTreeData, true)]
    [InlineData(SerializedFileFormatVersion.TypeTreeNodeWithTypeFlags, false)]
    [InlineData(SerializedFileFormatVersion.TypeTreeNodeWithTypeFlags, true)]
    [InlineData(SerializedFileFormatVersion.SupportsRefObject, false)]
    [InlineData(SerializedFileFormatVersion.SupportsRefObject, true)]
    [InlineData(SerializedFileFormatVersion.StoresTypeDependencies, false)]
    [InlineData(SerializedFileFormatVersion.StoresTypeDependencies, true)]
    [InlineData(SerializedFileFormatVersion.LargeFilesSupport, false)]
    [InlineData(SerializedFileFormatVersion.LargeFilesSupport, true)]
    public void TypeTreeSerializer_RecursiveLegacyAndBlobFormats_LeAndBe_BitExactRoundTrip(
        SerializedFileFormatVersion format,
        bool bigEndian)
    {
        var tree = BuildComplexHistoricalTypeTree();
        bool ok = TypeTreeSerializer.VerifyRoundTrip(tree, format, bigEndian, out string? failureReason);
        Assert.True(ok, failureReason);

        byte[] serialized = TypeTreeSerializer.SerializeToBytes(tree, format, bigEndian);
        using var ms = new MemoryStream(serialized, writable: false);
        using var reader = new EndianBinaryReader(ms, bigEndian ? EndianType.BigEndian : EndianType.LittleEndian);
        TypeTree reparsed = TypeTreeSerializer.ReadTypeTree(reader, format);
        Assert.Equal(serialized.Length, reader.Position);
        Assert.Equal(tree.m_Nodes.Count, reparsed.m_Nodes.Count);

        if (TypeTreeSerializer.UsesBlobFormat(format))
        {
            int expectedNodeStride = format >= SerializedFileFormatVersion.TypeTreeNodeWithTypeFlags ? 32 : 24;
            int expectedTotalSize = 8 + (reparsed.m_Nodes.Count * expectedNodeStride) + reparsed.m_StringBuffer.Length;
            Assert.Equal(expectedTotalSize, serialized.Length);

            var rootNode = reparsed.m_Nodes[0];
            Assert.NotEqual(0u, rootNode.m_TypeStrOffset & 0x80000000u);
            Assert.NotEqual(0u, rootNode.m_NameStrOffset & 0x80000000u);

            var customNode = reparsed.m_Nodes.Single(n => n.m_Name == "customLegacyBlobField");
            Assert.Equal(0u, customNode.m_NameStrOffset & 0x80000000u);
            Assert.NotEmpty(reparsed.m_StringBuffer);

            if (format >= SerializedFileFormatVersion.TypeTreeNodeWithTypeFlags)
            {
                Assert.Equal(0x1122334455667788UL, customNode.m_RefTypeHash);
            }

            // Re-serializing reparsed blob preserves string buffer and bit-31 offsets verbatim.
            byte[] reserialized = TypeTreeSerializer.SerializeToBytes(reparsed, format, bigEndian);
            Assert.Equal(serialized, reserialized);
        }
        else
        {
            Assert.True(TypeTreeSerializer.UsesRecursiveFormat(format));
            byte[] reserialized = TypeTreeSerializer.SerializeToBytes(reparsed, format, bigEndian);
            Assert.Equal(serialized, reserialized);
        }
    }

    [Fact]
    public void TypeTreeSerializer_UnsupportedFormats_ThrowNotSupportedException()
    {
        var tree = BuildComplexHistoricalTypeTree();
        Assert.Throws<NotSupportedException>(() =>
            TypeTreeSerializer.SerializeToBytes(tree, SerializedFileFormatVersion.Unsupported, bigEndian: false));
        Assert.Throws<NotSupportedException>(() =>
            TypeTreeSerializer.SerializeToBytes(tree, SerializedFileFormatVersion.ExtractableTypeTree, bigEndian: false));
    }

    [Fact]
    public void SevenZipHelper_StreamingLzmaAndLzmaAlone_PayloadsAndCancellation()
    {
        byte[] emptyPayload = [];
        byte[] tinyPayload = "17-byte-payload!!"u8.ToArray();
        Assert.Equal(17, tinyPayload.Length);

        byte[] repetitivePayload = new byte[256 * 1024];
        byte[] repeatPattern = Encoding.ASCII.GetBytes("UNITY_LEGACY_LZMA_CORPUS_BLOCK_0123456789ABCDEF");
        for (int i = 0; i < repetitivePayload.Length; i++)
        {
            repetitivePayload[i] = repeatPattern[i % repeatPattern.Length];
        }

        byte[] randomPayload = new byte[64 * 1024];
        new Random(20260419).NextBytes(randomPayload);

        byte[] structuredPayload = BuildStructuredBinaryPayload(32 * 1024);

        (string Name, byte[] Data, bool ExpectHighRatio)[] cases =
        [
            ("empty", emptyPayload, false),
            ("tiny17", tinyPayload, false),
            ("repetitive256k", repetitivePayload, true),
            ("random64k", randomPayload, false),
            ("structured32k", structuredPayload, true)
        ];

        foreach (var (_, data, expectHighRatio) in cases)
        {
            // 1) StreamCompress with explicit known size
            using (var src = new MemoryStream(data, writable: false))
            using (var comp = new MemoryStream())
            {
                long written = SevenZipHelper.StreamCompress(src, comp, inSize: data.Length);
                Assert.Equal(comp.Length, written);
                if (expectHighRatio)
                {
                    Assert.True(written < data.Length / 10, $"Expected strong compression ratio, got {written}/{data.Length}.");
                }

                comp.Position = 0;
                using var decomp = new MemoryStream();
                SevenZipHelper.StreamDecompress(comp, decomp, written, data.Length);
                Assert.Equal(data, decomp.ToArray());
            }

            // 2) StreamCompress with unknown size (-1, end-of-stream marker)
            using (var src = new MemoryStream(data, writable: false))
            using (var comp = new MemoryStream())
            {
                long written = SevenZipHelper.StreamCompress(src, comp, inSize: -1);
                Assert.Equal(comp.Length, written);

                comp.Position = 0;
                using var decomp = new MemoryStream();
                SevenZipHelper.StreamDecompress(comp, decomp, written, data.Length);
                Assert.Equal(data, decomp.ToArray());
            }

            // 3) StreamCompressAlone -> both StreamDecompress(MemoryStream) and StreamDecompressAlone
            using (var src = new MemoryStream(data, writable: false))
            using (var comp = new MemoryStream())
            {
                long written = SevenZipHelper.StreamCompressAlone(src, comp, inSize: data.Length);
                Assert.Equal(comp.Length, written);
                Assert.True(written >= 13);

                comp.Position = 0;
                using (var memDecomp = SevenZipHelper.StreamDecompress(comp))
                {
                    Assert.Equal(data, memDecomp.ToArray());
                }

                comp.Position = 0;
                using (var streamDecomp = new MemoryStream())
                {
                    long outLen = SevenZipHelper.StreamDecompressAlone(
                        comp,
                        streamDecomp,
                        compressedSize: written,
                        maxDecompressedBytes: Math.Max(1024L, data.LongLength),
                        expectedUncompressedSize: data.LongLength);
                    Assert.Equal(data.LongLength, outLen);
                    Assert.Equal(data, streamDecomp.ToArray());
                }
            }
        }

        // 4) Pre-canceled CancellationToken throws OperationCanceledException immediately
        using (var preCanceled = new CancellationTokenSource())
        {
            preCanceled.Cancel();
            using var src1 = new MemoryStream(tinyPayload, writable: false);
            using var dst1 = new MemoryStream();
            Assert.Throws<OperationCanceledException>(() =>
                SevenZipHelper.StreamCompress(src1, dst1, tinyPayload.Length, cancellationToken: preCanceled.Token));

            using var src2 = new MemoryStream(tinyPayload, writable: false);
            using var dst2 = new MemoryStream();
            Assert.Throws<OperationCanceledException>(() =>
                SevenZipHelper.StreamCompressAlone(src2, dst2, tinyPayload.Length, cancellationToken: preCanceled.Token));
        }

        // 5) Mid-stream CancellationToken throws OperationCanceledException during encoding
        using (var midCts = new CancellationTokenSource())
        using (var src = new CancelAfterBytesStream(repetitivePayload, cancelAfterBytes: 8192, midCts))
        using (var dst = new MemoryStream())
        {
            Assert.Throws<OperationCanceledException>(() =>
                SevenZipHelper.StreamCompress(src, dst, repetitivePayload.Length, cancellationToken: midCts.Token));
        }

        using (var midCtsAlone = new CancellationTokenSource())
        using (var src = new CancelAfterBytesStream(repetitivePayload, cancelAfterBytes: 8192, midCtsAlone))
        using (var dst = new MemoryStream())
        {
            Assert.Throws<OperationCanceledException>(() =>
                SevenZipHelper.StreamCompressAlone(src, dst, repetitivePayload.Length, cancellationToken: midCtsAlone.Token));
        }
    }

    [Theory]
    [InlineData("UnityRaw", 1u)]
    [InlineData("UnityRaw", 2u)]
    [InlineData("UnityRaw", 3u)]
    [InlineData("UnityRaw", 4u)]
    [InlineData("UnityWeb", 1u)]
    [InlineData("UnityWeb", 2u)]
    [InlineData("UnityWeb", 3u)]
    [InlineData("UnityWeb", 4u)]
    public void LegacyBundles_UnityRawAndUnityWeb_V1ToV4_PreserveSignatureVersionAndRejectIncompatibleCompression(
        string signature,
        uint bundleVersion)
    {
        byte[] cabBytes = BuildSimpleLegacyTextCab(
            format: SerializedFileFormatVersion.Unknown_9,
            unityVersion: "4.6.9f1",
            bigEndian: false,
            text1: "original-legacy-bundle-entry",
            text2: "untouched-legacy-bundle-entry");

        byte[] bundleBytes = BuildLegacyBundleV1ToV4(
            signature: signature,
            version: bundleVersion,
            unityVersion: "3.x.x",
            unityRevision: "4.6.9f1",
            entries: [("CAB-legacy01", cabBytes)]);

        using var temp = new TempTestDir("as-legacy-bundle-");
        string srcBundle = Path.Combine(temp.Root, $"{signature}_v{bundleVersion}.unity3d");
        string outBundle = Path.Combine(temp.Root, $"{signature}_v{bundleVersion}_edited.unity3d");
        File.WriteAllBytes(srcBundle, bundleBytes);

        const string updatedText = "repacked-legacy-bundle-preserving-signature-and-version";
        UnityFsRepackResult repack = BundleTextAssetEditor.WriteRepackedCopy(
            srcBundle,
            "CAB-legacy01",
            101L,
            Encoding.UTF8.GetBytes(updatedText).AsSpan(),
            outBundle,
            (UnityFsCompressionMode?)null);

        Assert.Equal(signature, repack.ContainerSignature);
        Assert.Equal(bundleVersion, repack.ContainerFormatVersion);
        Assert.Equal(signature == "UnityWeb" ? UnityFsCompressionMode.Lzma : UnityFsCompressionMode.None, repack.CompressionMode);

        // Verify signature and version directly on repacked container metadata
        Assert.True(BundleFile.TryProbeBundleMetadata(outBundle, out var probed, out string? probeErr), probeErr);
        using (probed)
        {
            Assert.Equal(signature, probed!.m_Header.signature);
            Assert.NotEqual("UnityFS", probed.m_Header.signature);
            Assert.Equal(bundleVersion, probed.m_Header.version);
            Assert.True(probed.IsLegacyWebOrRawBundle);
            if (bundleVersion >= 4u)
            {
                Assert.NotNull(probed.LegacyEditLayout);
                Assert.True(probed.LegacyEditLayout!.HasHashAndCrc);
                Assert.Equal(16, probed.LegacyEditLayout.Hash.Length);
                Assert.NotEqual(0u, probed.LegacyEditLayout.Crc);
            }
        }

        using (var am = new AssetsManager { AutoLoadExternalDependencies = false })
        {
            am.LoadFiles(outBundle);
            var sf = Assert.Single(am.assetsFileList);
            var edited = sf.Objects.OfType<TextAsset>().Single(t => t.m_PathID == 101L);
            var untouched = sf.Objects.OfType<TextAsset>().Single(t => t.m_PathID == 102L);
            Assert.Equal(updatedText, Encoding.UTF8.GetString(edited.m_Script));
            Assert.Equal("untouched-legacy-bundle-entry", Encoding.UTF8.GetString(untouched.m_Script));
        }

        var report = EditRoundTripVerifier.VerifyRoundTrip(
            srcBundle,
            outBundle,
            [new EditedObjectExpectation { SerializedFileName = "CAB-legacy01", PathId = 101L, ExpectedClassId = ClassIDType.TextAsset }]);
        Assert.True(report.Passed, report.ToSummaryString());

        // Incompatible compression overrides MUST throw NotSupportedException without creating output
        UnityFsCompressionMode[] badModes = signature == "UnityRaw"
            ? [UnityFsCompressionMode.Lz4, UnityFsCompressionMode.Lzma]
            : [UnityFsCompressionMode.None, UnityFsCompressionMode.Lz4];

        foreach (var badMode in badModes)
        {
            string badOut = Path.Combine(temp.Root, $"bad_{signature}_v{bundleVersion}_{badMode}.unity3d");
            Assert.Throws<NotSupportedException>(() =>
                BundleTextAssetEditor.WriteRepackedCopy(
                    srcBundle,
                    "CAB-legacy01",
                    101L,
                    Encoding.UTF8.GetBytes("should-fail").AsSpan(),
                    badOut,
                    badMode));
            Assert.False(File.Exists(badOut));
        }
    }

    [Theory]
    [InlineData("UnityWeb", 6u, UnityFsCompressionMode.Lz4)]
    [InlineData("UnityRaw", 6u, UnityFsCompressionMode.None)]
    [InlineData("UnityFS", 6u, UnityFsCompressionMode.None)]
    [InlineData("UnityFS", 6u, UnityFsCompressionMode.Lzma)]
    [InlineData("UnityFS", 7u, UnityFsCompressionMode.Lz4)]
    [InlineData("UnityFS", 7u, UnityFsCompressionMode.Lz4HC)]
    [InlineData("UnityFS", 8u, UnityFsCompressionMode.Zstd)]
    public void LegacyV6AndUnityFsContainers_AllVersionsAndCompressionModes_PreserveSignatureVersionAndCodec(
        string signature,
        uint bundleVersion,
        UnityFsCompressionMode targetCompression)
    {
        byte[] cabBytes = BuildSimpleLegacyTextCab(
            format: SerializedFileFormatVersion.RefactorTypeData,
            unityVersion: "5.6.7f1",
            bigEndian: false,
            text1: "initial-v6-v8-payload",
            text2: "untouched-sibling-payload");

        byte[] initialBundle = BuildUnityFsOrLegacyV6Bundle(
            signature: signature,
            version: bundleVersion,
            unityRevision: "5.6.7f1",
            entries: [("CAB-container01", cabBytes, 4u)],
            trailingV6HeaderByte: 0x2A);

        using var temp = new TempTestDir("as-v6-v8-");
        string srcBundle = Path.Combine(temp.Root, $"{signature}_v{bundleVersion}_{targetCompression}_src.bundle");
        string pass1Bundle = Path.Combine(temp.Root, $"{signature}_v{bundleVersion}_{targetCompression}_pass1.bundle");
        string pass2Bundle = Path.Combine(temp.Root, $"{signature}_v{bundleVersion}_{targetCompression}_pass2.bundle");
        File.WriteAllBytes(srcBundle, initialBundle);

        const string pass1Text = "pass-one-repacked-text-asset-payload";
        var res1 = BundleTextAssetEditor.WriteRepackedCopy(
            srcBundle,
            "CAB-container01",
            101L,
            Encoding.UTF8.GetBytes(pass1Text).AsSpan(),
            pass1Bundle,
            targetCompression);
        Assert.Equal(targetCompression, res1.CompressionMode);

        // Pass 2 edits the compressed bundle with compression: null, verifying default preservation of signature, version, and codec.
        const string pass2Text = "pass-two-preserving-signature-version-and-compression-automatically";
        var res2 = BundleTextAssetEditor.WriteRepackedCopy(
            pass1Bundle,
            "CAB-container01",
            101L,
            Encoding.UTF8.GetBytes(pass2Text).AsSpan(),
            pass2Bundle,
            (UnityFsCompressionMode?)null);
        Assert.Equal(targetCompression, res2.CompressionMode);

        Assert.True(BundleFile.TryProbeBundleMetadata(pass2Bundle, out var probed, out string? probeErr), probeErr);
        using (probed)
        {
            Assert.Equal(signature, probed!.m_Header.signature);
            Assert.Equal(bundleVersion, probed.m_Header.version);
            Assert.Equal(targetCompression, BundleRepackDispatcher.ResolveDefaultCompression(probed));
            if (signature != "UnityFS")
            {
                Assert.True(probed.IsLegacyWebOrRawV6Bundle);
                Assert.Equal((byte)0x2A, probed.EditLayout!.TrailingHeaderByte);
            }
        }

        using (var am = new AssetsManager { AutoLoadExternalDependencies = false })
        {
            am.LoadFiles(pass2Bundle);
            var sf = Assert.Single(am.assetsFileList);
            Assert.Equal(pass2Text, Encoding.UTF8.GetString(sf.Objects.OfType<TextAsset>().Single(t => t.m_PathID == 101L).m_Script));
            Assert.Equal("untouched-sibling-payload", Encoding.UTF8.GetString(sf.Objects.OfType<TextAsset>().Single(t => t.m_PathID == 102L).m_Script));
        }

        var report = EditRoundTripVerifier.VerifyRoundTrip(
            pass1Bundle,
            pass2Bundle,
            [new EditedObjectExpectation { SerializedFileName = "CAB-container01", PathId = 101L, ExpectedClassId = ClassIDType.TextAsset }]);
        Assert.True(report.Passed, report.ToSummaryString());
    }

    [Fact]
    public void MultiCabBundle_WithSharedResS_EditsTwoCabsAtomicallyAndPreservesSharedResourcePrefix()
    {
        using var temp = new TempTestDir("as-multicab-");

        // Shared .resS holds initial pixel data for CAB-beta (offset 0, 16 bytes) and CAB-alpha (offset 16, 16 bytes) + 5 unaligned bytes
        byte[] betaOrigPixels = Enumerable.Range(0, 16).Select(i => (byte)(0x10 + i)).ToArray();
        byte[] alphaOrigPixels = Enumerable.Range(0, 16).Select(i => (byte)(0x50 + i)).ToArray();
        byte[] sharedResS = [.. betaOrigPixels, .. alphaOrigPixels, 0xAA, 0xBB, 0xCC, 0xDD, 0xEE];

        byte[] cabAlpha = BuildHistoricalSerializedFile(
            format: SerializedFileFormatVersion.RefactorTypeData,
            bigEndian: false,
            unityVersion: "5.6.7f1",
            targetPlatform: BuildTarget.StandaloneWindows64,
            enableTypeTree: false,
            bigIdEnabled: false,
            types:
            [
                new SyntheticTypeSpec((int)ClassIDType.TextAsset),
                new SyntheticTypeSpec((int)ClassIDType.Texture2D)
            ],
            objects:
            [
                new SyntheticObjectSpec(101L, 0, (int)ClassIDType.TextAsset, EncodeTextAsset("alpha_txt", "alpha-before", bigEndian: false, includePathName: true, "Assets/a.txt")),
                new SyntheticObjectSpec(102L, 1, (int)ClassIDType.Texture2D, BuildTexture2D56Binary("alpha_tex", 2, 2, TextureFormat.RGBA32, 1, [], streamOffset: 16u, streamSize: 16u, streamPath: "archive:/CAB-alpha/shared.resS"))
            ],
            scriptTypes: [],
            externals: [],
            refTypes: [],
            userInformation: string.Empty);

        byte[] cabBeta = BuildHistoricalSerializedFile(
            format: SerializedFileFormatVersion.RefactorTypeData,
            bigEndian: false,
            unityVersion: "5.6.7f1",
            targetPlatform: BuildTarget.StandaloneWindows64,
            enableTypeTree: false,
            bigIdEnabled: false,
            types:
            [
                new SyntheticTypeSpec((int)ClassIDType.TextAsset),
                new SyntheticTypeSpec((int)ClassIDType.Texture2D)
            ],
            objects:
            [
                new SyntheticObjectSpec(201L, 0, (int)ClassIDType.TextAsset, EncodeTextAsset("beta_txt", "beta-before", bigEndian: false, includePathName: true, "Assets/b.txt")),
                new SyntheticObjectSpec(202L, 1, (int)ClassIDType.Texture2D, BuildTexture2D56Binary("beta_tex", 2, 2, TextureFormat.RGBA32, 1, [], streamOffset: 0u, streamSize: 16u, streamPath: "archive:/CAB-beta/shared.resS"))
            ],
            scriptTypes: [],
            externals: [],
            refTypes: [],
            userInformation: string.Empty);

        string srcBundle = Path.Combine(temp.Root, "multi_shared.bundle");
        File.WriteAllBytes(srcBundle, BuildUnityFsOrLegacyV6Bundle(
            signature: "UnityFS",
            version: 6u,
            unityRevision: "5.6.7f1",
            entries:
            [
                ("CAB-alpha", cabAlpha, 4u),
                ("CAB-beta", cabBeta, 4u),
                ("shared.resS", sharedResS, 0u)
            ]));

        byte[] newAlphaPixels = Enumerable.Range(0, 64).Select(i => (byte)(0x90 + (i % 64))).ToArray();
        List<AssetEditCommand> commands;
        using (var am = new AssetsManager { AutoLoadExternalDependencies = false })
        {
            am.LoadFiles(srcBundle);
            var alphaFile = am.assetsFileList.Single(f => f.fileName == "CAB-alpha");
            var betaFile = am.assetsFileList.Single(f => f.fileName == "CAB-beta");

            var alphaText = alphaFile.Objects.OfType<TextAsset>().Single(t => t.m_PathID == 101L);
            var alphaTex = alphaFile.Objects.OfType<Texture2D>().Single(t => t.m_PathID == 102L);
            var betaText = betaFile.Objects.OfType<TextAsset>().Single(t => t.m_PathID == 201L);

            commands =
            [
                AssetEditCommand.CreateReplaceTextAsset(alphaText, "alpha-after-multicab", containerFilePath: srcBundle),
                AssetEditCommand.CreateReplaceTexture2D(
                    alphaTex,
                    new Texture2DReplacementSpec(4, 4, TextureFormat.RGBA32, newAlphaPixels, mipCount: 1, writeToStreamedResS: true, resSFileName: "shared.resS"),
                    containerFilePath: srcBundle),
                AssetEditCommand.CreateReplaceTextAsset(betaText, "beta-after-multicab", containerFilePath: srcBundle)
            ];
        }

        string outBundle = Path.Combine(temp.Root, "multi_shared_edited.bundle");
        using (var staged = EditRoundTripVerifier.BuildPatchedContainerToFile(srcBundle, commands, UnityFsCompressionMode.Lz4))
        {
            File.Copy(staged.ContainerFilePath, outBundle);
        }

        using (var am = new AssetsManager { AutoLoadExternalDependencies = false })
        {
            am.LoadFiles(outBundle);
            Assert.Equal(2, am.assetsFileList.Count);

            var alphaFile = am.assetsFileList.Single(f => f.fileName == "CAB-alpha");
            var betaFile = am.assetsFileList.Single(f => f.fileName == "CAB-beta");

            Assert.Equal("alpha-after-multicab", Encoding.UTF8.GetString(alphaFile.Objects.OfType<TextAsset>().Single(t => t.m_PathID == 101L).m_Script));
            Assert.Equal("beta-after-multicab", Encoding.UTF8.GetString(betaFile.Objects.OfType<TextAsset>().Single(t => t.m_PathID == 201L).m_Script));

            var alphaTex = alphaFile.Objects.OfType<Texture2D>().Single(t => t.m_PathID == 102L);
            Assert.Equal(4, alphaTex.m_Width);
            Assert.Equal(4, alphaTex.m_Height);
            Assert.Equal(48L, alphaTex.m_StreamData!.offset);
            Assert.Equal(64u, alphaTex.m_StreamData.size);
            Assert.Equal(newAlphaPixels, alphaTex.image_data.GetData());

            var betaTex = betaFile.Objects.OfType<Texture2D>().Single(t => t.m_PathID == 202L);
            Assert.Equal(0L, betaTex.m_StreamData!.offset);
            Assert.Equal(16u, betaTex.m_StreamData.size);
            Assert.Equal(betaOrigPixels, betaTex.image_data.GetData());
        }

        var report = EditRoundTripVerifier.VerifyRoundTrip(
            srcBundle,
            outBundle,
            [
                new EditedObjectExpectation { SerializedFileName = "CAB-alpha", PathId = 101L, ExpectedClassId = ClassIDType.TextAsset },
                new EditedObjectExpectation { SerializedFileName = "CAB-alpha", PathId = 102L, ExpectedClassId = ClassIDType.Texture2D },
                new EditedObjectExpectation { SerializedFileName = "CAB-beta", PathId = 201L, ExpectedClassId = ClassIDType.TextAsset }
            ]);
        Assert.True(report.Passed, report.ToSummaryString());

        // Also verify multi-CAB editing inside a legacy UnityRaw v3 bundle
        byte[] legacyCab1 = BuildSimpleLegacyTextCab(SerializedFileFormatVersion.Unknown_9, "4.6.9f1", false, "cab1-old", "cab1-keep");
        byte[] legacyCab2 = BuildSimpleLegacyTextCab(SerializedFileFormatVersion.Unknown_9, "4.6.9f1", false, "cab2-old", "cab2-keep");
        string legacyMultiSrc = Path.Combine(temp.Root, "multi_raw_v3.unity3d");
        string legacyMultiOut = Path.Combine(temp.Root, "multi_raw_v3_edited.unity3d");
        File.WriteAllBytes(legacyMultiSrc, BuildLegacyBundleV1ToV4("UnityRaw", 3u, "3.x.x", "4.6.9f1", [("CAB-one", legacyCab1), ("CAB-two", legacyCab2)]));

        byte[] legacyCab1Edited = TextAssetEditor.ReplacePayload(legacyCab1, 101L, Encoding.UTF8.GetBytes("cab1-new"));
        byte[] legacyCab2Edited = TextAssetEditor.ReplacePayload(legacyCab2, 101L, Encoding.UTF8.GetBytes("cab2-new"));

        var legacyRepack = LegacyBundleRepacker.RepackBundleStreaming(
            legacyMultiSrc,
            legacyMultiOut,
            [
                UnityFsStreamEntryMutation.FromBytes("CAB-one", legacyCab1Edited),
                UnityFsStreamEntryMutation.FromBytes("CAB-two", legacyCab2Edited)
            ]);
        Assert.Equal("UnityRaw", legacyRepack.ContainerSignature);
        Assert.Equal(3u, legacyRepack.ContainerFormatVersion);

        using (var am = new AssetsManager { AutoLoadExternalDependencies = false })
        {
            am.LoadFiles(legacyMultiOut);
            Assert.Equal(2, am.assetsFileList.Count);
            Assert.Equal("cab1-new", Encoding.UTF8.GetString(am.assetsFileList.Single(f => f.fileName == "CAB-one").Objects.OfType<TextAsset>().Single(t => t.m_PathID == 101L).m_Script));
            Assert.Equal("cab2-new", Encoding.UTF8.GetString(am.assetsFileList.Single(f => f.fileName == "CAB-two").Objects.OfType<TextAsset>().Single(t => t.m_PathID == 101L).m_Script));
        }
    }

    [Theory]
    [InlineData("UnityWeb", 3u)]
    [InlineData("UnityRaw", 3u)]
    [InlineData("UnityFS", 6u)]
    public async Task SplitArchive_WrappingUnityWebV3_UnityRawV3_AndUnityFsV6_RoundTripsAndPreservesInnerContainer(
        string innerSignature,
        uint innerVersion)
    {
        byte[] cabBytes = BuildSimpleLegacyTextCab(
            format: innerVersion >= 6u ? SerializedFileFormatVersion.RefactorTypeData : SerializedFileFormatVersion.Unknown_9,
            unityVersion: innerVersion >= 6u ? "5.6.7f1" : "4.6.9f1",
            bigEndian: false,
            text1: "split-archive-before",
            text2: "split-archive-untouched");

        byte[] innerBundleBytes = innerSignature == "UnityFS"
            ? BuildUnityFsOrLegacyV6Bundle("UnityFS", innerVersion, "5.6.7f1", [("CAB-split", cabBytes, 4u)])
            : BuildLegacyBundleV1ToV4(innerSignature, innerVersion, "3.x.x", "4.6.9f1", [("CAB-split", cabBytes)]);

        using var temp = new TempTestDir("as-split-legacy-");
        string srcDir = Path.Combine(temp.Root, "src");
        string outDir = Path.Combine(temp.Root, "out");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(outDir);

        string srcStem = Path.Combine(srcDir, "archive.bundle");
        int partLen = Math.Max(1, innerBundleBytes.Length / 3);
        File.WriteAllBytes(srcStem + ".split0", innerBundleBytes.AsSpan(0, partLen).ToArray());
        File.WriteAllBytes(srcStem + ".split1", innerBundleBytes.AsSpan(partLen, partLen).ToArray());
        File.WriteAllBytes(srcStem + ".split2", innerBundleBytes.AsSpan(partLen * 2).ToArray());

        string srcSplit0 = srcStem + ".split0";
        string outSplit0 = Path.Combine(outDir, "archive.bundle.split0");

        using var split = UnitySplitArchive.Open(srcSplit0);
        Assert.Equal(3, split.PartCount);

        var probe = split.Probe();
        Assert.Equal(ContainerStorageKind.SplitArchive, probe.StorageKind);
        Assert.Equal(innerSignature, probe.BundleSignature);
        Assert.Equal(innerVersion, probe.BundleFormatVersion);
        Assert.True(probe.CanRepack);

        const string updatedText = "split-archive-after-transactional-commit-with-longer-payload";
        AssetEditCommand cmd;
        using (var am = new AssetsManager { AutoLoadExternalDependencies = false })
        {
            am.LoadFiles(split.LogicalPath);
            var sf = Assert.Single(am.assetsFileList);
            var target = sf.Objects.OfType<TextAsset>().Single(t => t.m_PathID == 101L);
            cmd = AssetEditCommand.CreateReplaceTextAsset(target, updatedText, containerFilePath: srcSplit0);
        }

        var txOptions = new AssetEditTransactionOptions
        {
            JournalDirectory = Path.Combine(temp.Root, "journal"),
            BackupPolicy = TransactionBackupPolicy.DisabledTransientOnly
        };

        var txResult = await split.CommitAsync([cmd], outSplit0, txOptions, inPlace: false);
        Assert.Equal(TransactionStatus.Committed, txResult.Status);

        using var reopenedSplit = UnitySplitArchive.Open(outSplit0);
        var reopenedProbe = reopenedSplit.Probe();
        Assert.Equal(innerSignature, reopenedProbe.BundleSignature);
        Assert.Equal(innerVersion, reopenedProbe.BundleFormatVersion);

        using var verifyAm = new AssetsManager { AutoLoadExternalDependencies = false };
        verifyAm.LoadFiles(reopenedSplit.LogicalPath);
        var verifySf = Assert.Single(verifyAm.assetsFileList);
        Assert.Equal(updatedText, Encoding.UTF8.GetString(verifySf.Objects.OfType<TextAsset>().Single(t => t.m_PathID == 101L).m_Script));
        Assert.Equal("split-archive-untouched", Encoding.UTF8.GetString(verifySf.Objects.OfType<TextAsset>().Single(t => t.m_PathID == 102L).m_Script));
    }

    [Fact]
    public void Checked32BitOverflowGuards_FailClosedBeforeWriting()
    {
        using var temp = new TempTestDir("as-overflow-guards-");

        // 1) SerializedFileObjectPatcher on format 8 (metadata-at-end) and format 17 (formats 9..21)
        (SerializedFileFormatVersion Format, string UnityVersion)[] legacyFormats =
        [
            (SerializedFileFormatVersion.Unknown_8, "3.4.2f1"),
            (SerializedFileFormatVersion.RefactorTypeData, "5.6.7f1")
        ];

        foreach (var (format, unityVersion) in legacyFormats)
        {
            string fmtDir = Path.Combine(temp.Root, $"sf_{(uint)format}");
            Directory.CreateDirectory(fmtDir);
            string srcPath = Path.Combine(fmtDir, "source.assets");
            string outPath = Path.Combine(fmtDir, "overflow_out.assets");
            File.WriteAllBytes(srcPath, BuildSimpleLegacyTextCab(format, unityVersion, bigEndian: false, "first", "second"));

            var fakeOverflowStream = new FakeLengthFailOnReadStream(uint.MaxValue - 16L);
            Assert.Throws<OverflowException>(() =>
                SerializedFileObjectPatcher.PatchSingleObjectFile(
                    srcPath,
                    outPath,
                    101L,
                    ClassIDType.TextAsset,
                    _ => fakeOverflowStream));
            Assert.False(fakeOverflowStream.ReadWasCalled);
            Assert.False(File.Exists(outPath));
            Assert.Empty(Directory.GetFiles(fmtDir, "*.tmp"));

            var fakeTooLargeObjectStream = new FakeLengthFailOnReadStream((long)uint.MaxValue + 1L);
            Assert.Throws<NotSupportedException>(() =>
                SerializedFileObjectPatcher.PatchSingleObjectFile(
                    srcPath,
                    outPath,
                    101L,
                    ClassIDType.TextAsset,
                    _ => fakeTooLargeObjectStream));
            Assert.False(fakeTooLargeObjectStream.ReadWasCalled);
            Assert.False(File.Exists(outPath));
            Assert.Empty(Directory.GetFiles(fmtDir, "*.tmp"));
        }

        // 2) ExternalResourceStreamPatcher uint.MaxValue (< 2020 StreamingInfo.offset) overflow guards
        string resDir = Path.Combine(temp.Root, "ress");
        Directory.CreateDirectory(resDir);
        string batchOut = Path.Combine(resDir, "overflow_batch.resS");
        bool factoryCalled = false;
        ExternalResourceBatchOperation[] overflowOps =
        [
            new ExternalResourceBatchOperation
            {
                Key = "op0",
                PayloadStreamFactory = () => { factoryCalled = true; throw new InvalidOperationException("Must fail before opening stream."); },
                ExpectedPayloadLength = uint.MaxValue,
                AssetKind = ExternalResourceAssetKind.Texture2D,
                Alignment = 16
            },
            new ExternalResourceBatchOperation
            {
                Key = "op1",
                PayloadStreamFactory = () => { factoryCalled = true; throw new InvalidOperationException("Must fail before opening stream."); },
                ExpectedPayloadLength = 64L,
                AssetKind = ExternalResourceAssetKind.Texture2D,
                Alignment = 16
            }
        ];

        Assert.Throws<OverflowException>(() =>
            ExternalResourceStreamPatcher.PatchResourceBatch(
                sourceResourcePath: null,
                outputResourcePath: batchOut,
                operations: overflowOps,
                maxOffset: uint.MaxValue));
        Assert.False(factoryCalled);
        Assert.False(File.Exists(batchOut));
        Assert.Empty(Directory.GetFiles(resDir, "*.tmp"));

        string singleSrcRes = Path.Combine(resDir, "existing.resS");
        string singleOutRes = Path.Combine(resDir, "single_overflow.resS");
        File.WriteAllBytes(singleSrcRes, new byte[48]);
        Assert.Throws<OverflowException>(() =>
            ExternalResourceStreamPatcher.PatchResource(
                ExternalResourcePatchRequest.FromBytes(
                    singleSrcRes,
                    singleOutRes,
                    [1, 2, 3, 4],
                    ExternalResourceAssetKind.Texture2D,
                    maxOffset: 32L),
                maxOffset: 32L));
        Assert.False(File.Exists(singleOutRes));

        var overflowDescriptor = new ExternalResourceDescriptor(
            Offset: (long)uint.MaxValue + 16L,
            Size: 64L,
            Path: "shared.resS",
            AssetKind: ExternalResourceAssetKind.Texture2D);
        Assert.Throws<OverflowException>(() => overflowDescriptor.ToStreamingInfo(use64BitOffset: false));
        var ok64 = overflowDescriptor.ToStreamingInfo(use64BitOffset: true);
        Assert.Equal((long)uint.MaxValue + 16L, ok64.offset);

        // 3) LegacyBundleRepacker 32-bit overflow guards (entry end, entry size, and complete file size)
        string bundleDir = Path.Combine(temp.Root, "legacy_bundle");
        Directory.CreateDirectory(bundleDir);
        byte[] cabBytes = BuildSimpleLegacyTextCab(SerializedFileFormatVersion.Unknown_9, "4.6.9f1", false, "a", "b");

        foreach (string sig in new[] { "UnityRaw", "UnityWeb" })
        {
            string srcBundle = Path.Combine(bundleDir, $"{sig}_v3.unity3d");
            string outBundle = Path.Combine(bundleDir, $"{sig}_v3_overflow.unity3d");
            File.WriteAllBytes(srcBundle, BuildLegacyBundleV1ToV4(sig, 3u, "3.x.x", "4.6.9f1", [("CAB-legacy", cabBytes)]));

            long[] overflowingLengths =
            [
                uint.MaxValue - 16L,       // offset + size > uint.MaxValue
                (long)uint.MaxValue + 1L   // size > uint.MaxValue
            ];

            foreach (long badLen in overflowingLengths)
            {
                bool mutationOpened = false;
                var mut = UnityFsStreamEntryMutation.FromStreamFactory(
                    "CAB-legacy",
                    badLen,
                    () => { mutationOpened = true; throw new InvalidOperationException("Must fail before opening stream."); });

                Assert.Throws<OverflowException>(() =>
                    LegacyBundleRepacker.RepackBundleStreaming(srcBundle, outBundle, [mut]));
                Assert.False(mutationOpened);
                Assert.False(File.Exists(outBundle));
            }
        }

        // Complete file size (header + uncompressed payload > uint.MaxValue) on UnityRaw v3
        {
            string rawSrc = Path.Combine(bundleDir, "UnityRaw_v3.unity3d");
            string rawOut = Path.Combine(bundleDir, "UnityRaw_v3_complete_overflow.unity3d");
            bool opened = false;
            var mut = UnityFsStreamEntryMutation.FromStreamFactory(
                "CAB-legacy",
                uint.MaxValue - 48L,
                () => { opened = true; throw new InvalidOperationException("Must fail before opening stream."); });
            Assert.Throws<OverflowException>(() =>
                LegacyBundleRepacker.RepackBundleStreaming(rawSrc, rawOut, [mut]));
            Assert.False(opened);
            Assert.False(File.Exists(rawOut));
            Assert.Empty(Directory.GetFiles(bundleDir, "*.tmp"));
        }
    }

    [Fact]
    public void LegacyAudioClip_Pre50_Unity46And35_InlineAndExternalResS_AndFsb5Refusal()
    {
        using var temp = new TempTestDir("as-legacy-audio-");

        // 1) Unity 4.6.9f1 inline AudioClip (m_3D=true, m_UseHardware=true, m_Stream=1)
        byte[] origWav = BuildPcm16Wav(sampleRate: 22050, channels: 1, frameCount: 200);
        byte[] inlineClip46 = BuildLegacyPre5AudioClipBinary(
            "legacy_sfx_46",
            format: 20,
            soundType: FMODSoundType.WAV,
            is3D: true,
            useHardware: true,
            streamMode: 1,
            inlineAudioBytes: origWav,
            externalOffset: null,
            externalSize: null);
        byte[] sibling46 = EncodeTextAsset("audio_sib", "keep-46", bigEndian: false, includePathName: true, "Assets/sib.txt");

        byte[] cab46 = BuildHistoricalSerializedFile(
            format: SerializedFileFormatVersion.Unknown_9,
            bigEndian: false,
            unityVersion: "4.6.9f1",
            targetPlatform: BuildTarget.StandaloneWindows,
            enableTypeTree: false,
            bigIdEnabled: false,
            types: [],
            objects:
            [
                new SyntheticObjectSpec(101L, (int)ClassIDType.AudioClip, (int)ClassIDType.AudioClip, inlineClip46),
                new SyntheticObjectSpec(102L, (int)ClassIDType.TextAsset, (int)ClassIDType.TextAsset, sibling46)
            ],
            scriptTypes: [],
            externals: [],
            refTypes: [],
            userInformation: string.Empty);

        string src46 = Path.Combine(temp.Root, "audio46.assets");
        File.WriteAllBytes(src46, cab46);

        // 1a) Replace inline 4.6 AudioClip with OGG bytes via FromLegacyAudioBytes
        byte[] oggPayload = [.. "OggS"u8, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77];
        var oggSpec = AudioClipReplacementSpec.FromLegacyAudioBytes(oggPayload, writeToStreamedResource: false);
        string out46Ogg = Path.Combine(temp.Root, "audio46_ogg.assets");
        var res46Ogg = AudioClipEditor.WriteStandaloneEditedCopy(src46, 101L, oggSpec, out46Ogg);
        Assert.False(res46Ogg.IsStreamed);
        Assert.Null(res46Ogg.SidecarResourcePath);

        using (var am = new AssetsManager { AutoLoadExternalDependencies = false })
        {
            am.LoadFiles(out46Ogg);
            var sf = Assert.Single(am.assetsFileList);
            var clip = sf.Objects.OfType<AudioClip>().Single(a => a.m_PathID == 101L);
            Assert.Equal(FMODSoundType.OGGVORBIS, clip.m_Type);
            Assert.True(clip.m_3D);
            Assert.True(clip.m_UseHardware);
            Assert.Empty(clip.m_Source);
            Assert.Equal(oggPayload, clip.m_AudioData.GetData());
            Assert.Equal(1, ReadLegacyAudioStreamField(sf, sf.ObjectInfoDic[101L]));
        }

        // 1b) Replace inline 4.6 AudioClip via FromWavBytes (writes raw WAV on < 5.0, NOT FSB5!)
        byte[] newWav = BuildPcm16Wav(sampleRate: 44100, channels: 2, frameCount: 300);
        var wavSpec = AudioClipReplacementSpec.FromWavBytes(newWav, writeToStreamedResource: false);
        string out46Wav = Path.Combine(temp.Root, "audio46_wav.assets");
        AudioClipEditor.WriteStandaloneEditedCopy(src46, 101L, wavSpec, out46Wav);

        using (var am = new AssetsManager { AutoLoadExternalDependencies = false })
        {
            am.LoadFiles(out46Wav);
            var sf = Assert.Single(am.assetsFileList);
            var clip = sf.Objects.OfType<AudioClip>().Single(a => a.m_PathID == 101L);
            Assert.Equal(FMODSoundType.WAV, clip.m_Type);
            Assert.True(clip.m_3D);
            Assert.True(clip.m_UseHardware);
            byte[] readBack = clip.m_AudioData.GetData();
            Assert.Equal(newWav, readBack);
            Assert.True(readBack.AsSpan().StartsWith("RIFF"u8));
            Assert.Equal(1, ReadLegacyAudioStreamField(sf, sf.ObjectInfoDic[101L]));
        }

        // 1c) FSB5-only spec MUST throw NotSupportedException on Unity < 5.0
        byte[] fsb5Bytes = AudioClipReplacementSpec.FromWavBytes(newWav).PayloadBytes;
        Assert.True(fsb5Bytes.AsSpan().StartsWith("FSB5"u8));
        Assert.Throws<NotSupportedException>(() => AudioClipReplacementSpec.FromLegacyAudioBytes(fsb5Bytes));

        var fsb5OnlySpec = AudioClipReplacementSpec.FromFsb5Bytes(fsb5Bytes, writeToStreamedResource: false);
        string out46Rejected = Path.Combine(temp.Root, "audio46_fsb5_rejected.assets");
        Assert.Throws<NotSupportedException>(() =>
            AudioClipEditor.WriteStandaloneEditedCopy(src46, 101L, fsb5OnlySpec, out46Rejected));
        Assert.False(File.Exists(out46Rejected));

        // 2) Unity 3.5.7f6 external .resS AudioClip (uint32 m_Offset, m_3D=false, m_UseHardware=true, m_Stream=2)
        string dir35 = Path.Combine(temp.Root, "u35_src");
        string outDir35 = Path.Combine(temp.Root, "u35_out");
        Directory.CreateDirectory(dir35);
        Directory.CreateDirectory(outDir35);

        byte[] existingResSPrefix = Enumerable.Range(0, 16).Select(i => (byte)(0xA0 + i)).ToArray();
        byte[] initialResS = [.. existingResSPrefix, .. origWav];

        byte[] streamedClip35 = BuildLegacyPre5AudioClipBinary(
            "legacy_stream_35",
            format: 20,
            soundType: FMODSoundType.WAV,
            is3D: false,
            useHardware: true,
            streamMode: 2,
            inlineAudioBytes: null,
            externalOffset: 16u,
            externalSize: origWav.Length);

        byte[] cab35 = BuildHistoricalSerializedFile(
            format: SerializedFileFormatVersion.Unknown_9,
            bigEndian: false,
            unityVersion: "3.5.7f6",
            targetPlatform: BuildTarget.StandaloneWindows,
            enableTypeTree: false,
            bigIdEnabled: false,
            types: [],
            objects: [new SyntheticObjectSpec(201L, (int)ClassIDType.AudioClip, (int)ClassIDType.AudioClip, streamedClip35)],
            scriptTypes: [],
            externals: [],
            refTypes: [],
            userInformation: string.Empty);

        string src35 = Path.Combine(dir35, "audio35.assets");
        File.WriteAllBytes(src35, cab35);
        File.WriteAllBytes(src35 + ".resS", initialResS);

        string out35 = Path.Combine(outDir35, "audio35_edited.assets");
        var legacyStreamSpec = AudioClipReplacementSpec.FromLegacyAudioBytes(newWav, writeToStreamedResource: true);
        var res35 = AudioClipEditor.WriteStandaloneEditedCopy(src35, 201L, legacyStreamSpec, out35);
        Assert.True(res35.IsStreamed);
        Assert.Equal(out35 + ".resS", res35.SidecarResourcePath);

        long expectedAppendedOffset = AlignUp(initialResS.LongLength, 16);
        byte[] writtenResS = File.ReadAllBytes(res35.SidecarResourcePath!);
        Assert.Equal(initialResS, writtenResS.AsSpan(0, initialResS.Length).ToArray());
        Assert.Equal(newWav, writtenResS.AsSpan(checked((int)expectedAppendedOffset), newWav.Length).ToArray());

        using (var am = new AssetsManager { AutoLoadExternalDependencies = false })
        {
            am.LoadFiles(out35);
            var sf = Assert.Single(am.assetsFileList);
            var clip = sf.Objects.OfType<AudioClip>().Single(a => a.m_PathID == 201L);
            Assert.Equal(FMODSoundType.WAV, clip.m_Type);
            Assert.False(clip.m_3D);
            Assert.True(clip.m_UseHardware);
            Assert.Equal(expectedAppendedOffset, clip.m_Offset);
            Assert.Equal(newWav.LongLength, clip.m_Size);
            Assert.Equal(newWav, clip.m_AudioData.GetData());
            Assert.Equal(2, ReadLegacyAudioStreamField(sf, sf.ObjectInfoDic[201L]));
        }
    }

    [Fact]
    public void LegacyTexture2D_Pre52_MipMapBool_PartialMipAndResSRefusal_UnalignedRgb24Tail_AndPlatformBlob()
    {
        using var temp = new TempTestDir("as-legacy-tex-");

        (string Tag, SerializedFileFormatVersion Format, string UnityVersion)[] pre52Cases =
        [
            ("u46", SerializedFileFormatVersion.Unknown_9, "4.6.9f1"),
            ("u51", SerializedFileFormatVersion.SupportsStrippedObject, "5.1.5f1")
        ];

        foreach (var (tag, format, unityVersion) in pre52Cases)
        {
            byte[] origPixels = new byte[2 * 2 * 4];
            for (int i = 0; i < origPixels.Length; i++) origPixels[i] = (byte)(0x20 + i);

            byte[] texObj = BuildTexture2DPre52Binary("legacy_tex", 2, 2, TextureFormat.RGBA32, mipMap: false, origPixels);
            byte[] sibObj = EncodeTextAsset("tex_sib", "preserve-me", bigEndian: false, includePathName: true, "Assets/sib.txt");

            SyntheticTypeSpec[] types = format >= SerializedFileFormatVersion.HasTypeTreeHashes
                ? [new SyntheticTypeSpec((int)ClassIDType.Texture2D), new SyntheticTypeSpec((int)ClassIDType.TextAsset)]
                : [];

            byte[] cab = BuildHistoricalSerializedFile(
                format: format,
                bigEndian: false,
                unityVersion: unityVersion,
                targetPlatform: BuildTarget.StandaloneWindows,
                enableTypeTree: false,
                bigIdEnabled: false,
                types: types,
                objects:
                [
                    new SyntheticObjectSpec(101L, (int)ClassIDType.Texture2D, (int)ClassIDType.Texture2D, texObj),
                    new SyntheticObjectSpec(102L, (int)ClassIDType.TextAsset, (int)ClassIDType.TextAsset, sibObj)
                ],
                scriptTypes: [],
                externals: [],
                refTypes: [],
                userInformation: string.Empty);

            string srcPath = Path.Combine(temp.Root, $"{tag}_src.assets");
            File.WriteAllBytes(srcPath, cab);

            byte[] rgba4x4 = Enumerable.Range(0, 4 * 4 * 4).Select(i => (byte)(0x40 + i)).ToArray();

            // Single-mip (m_MipMap = false)
            var singleMipSpec = Texture2DReplacementSpec.FromRgba32(4, 4, rgba4x4, generateMipmaps: false, flipVerticalForUnity: false);
            string outSingle = Path.Combine(temp.Root, $"{tag}_single.assets");
            Texture2DEditor.WriteStandaloneEditedCopy(srcPath, 101L, singleMipSpec, outSingle);

            using (var am = new AssetsManager { AutoLoadExternalDependencies = false })
            {
                am.LoadFiles(outSingle);
                var sf = Assert.Single(am.assetsFileList);
                var tex = sf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == 101L);
                Assert.False(tex.m_MipMap);
                Assert.Equal(4, tex.m_Width);
                Assert.Equal(4, tex.m_Height);
                Assert.Equal(singleMipSpec.ImageData, tex.image_data.GetData());
            }

            // Full mip-chain (4x4 -> 3 levels -> m_MipMap = true)
            var fullMipSpec = Texture2DReplacementSpec.FromRgba32(4, 4, rgba4x4, generateMipmaps: true, flipVerticalForUnity: false);
            Assert.Equal(3, fullMipSpec.MipCount);
            string outFull = Path.Combine(temp.Root, $"{tag}_fullmip.assets");
            Texture2DEditor.WriteStandaloneEditedCopy(srcPath, 101L, fullMipSpec, outFull);

            using (var am = new AssetsManager { AutoLoadExternalDependencies = false })
            {
                am.LoadFiles(outFull);
                var sf = Assert.Single(am.assetsFileList);
                var tex = sf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == 101L);
                Assert.True(tex.m_MipMap);
                Assert.Equal(fullMipSpec.ImageData, tex.image_data.GetData());
            }

            // Reject partial mip chain (mipCount = 2 on 4x4, where maxMips = 3)
            var partialMipSpec = new Texture2DReplacementSpec(4, 4, TextureFormat.RGBA32, new byte[4 * 4 * 4 + 2 * 2 * 4], mipCount: 2);
            string outPartial = Path.Combine(temp.Root, $"{tag}_partial_rejected.assets");
            Assert.Throws<NotSupportedException>(() => Texture2DEditor.WriteStandaloneEditedCopy(srcPath, 101L, partialMipSpec, outPartial));
            Assert.False(File.Exists(outPartial));

            // Reject < 5.3 .resS streaming
            var streamedRejectedSpec = Texture2DReplacementSpec.FromRgba32(4, 4, rgba4x4, generateMipmaps: false, flipVerticalForUnity: false, writeToStreamedResS: true);
            string outStreamed = Path.Combine(temp.Root, $"{tag}_stream_rejected.assets");
            Assert.Throws<NotSupportedException>(() => Texture2DEditor.WriteStandaloneEditedCopy(srcPath, 101L, streamedRejectedSpec, outStreamed));
            Assert.False(File.Exists(outStreamed));

            // Unaligned inline tail: RGB24 3x3 = 27 bytes (27 % 4 == 3)
            byte[] rgb24Pixels = Enumerable.Range(0, 3 * 3 * 3).Select(i => (byte)(0x70 + i)).ToArray();
            var rgb24Spec = new Texture2DReplacementSpec(3, 3, TextureFormat.RGB24, rgb24Pixels, mipCount: 1);
            string outRgb24 = Path.Combine(temp.Root, $"{tag}_rgb24_3x3.assets");
            Texture2DEditor.WriteStandaloneEditedCopy(srcPath, 101L, rgb24Spec, outRgb24);

            using (var am = new AssetsManager { AutoLoadExternalDependencies = false })
            {
                am.LoadFiles(outRgb24);
                var sf = Assert.Single(am.assetsFileList);
                var tex = sf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == 101L);
                Assert.Equal(3, tex.m_Width);
                Assert.Equal(3, tex.m_Height);
                Assert.Equal(TextureFormat.RGB24, tex.m_TextureFormat);
                Assert.Equal(rgb24Pixels, tex.image_data.GetData());
                Assert.Equal("preserve-me", Encoding.UTF8.GetString(sf.Objects.OfType<TextAsset>().Single(t => t.m_PathID == 102L).m_Script));
            }
        }

        // m_PlatformBlob preserved on same dimensions/format, cleared on resize (Unity 2020.3 format 22)
        byte[] platformBlob = [0x50, 0x4C, 0x41, 0x54, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08];
        byte[] orig2x2 = new byte[2 * 2 * 4];
        byte[] tex2020 = BuildTexture2D2020WithPlatformBlobBinary("plat_tex", 2, 2, TextureFormat.RGBA32, 1, platformBlob, orig2x2);
        byte[] cab2020 = BuildHistoricalSerializedFile(
            format: SerializedFileFormatVersion.LargeFilesSupport,
            bigEndian: false,
            unityVersion: "2020.3.48f1",
            targetPlatform: BuildTarget.StandaloneWindows64,
            enableTypeTree: false,
            bigIdEnabled: false,
            types: [new SyntheticTypeSpec((int)ClassIDType.Texture2D)],
            objects: [new SyntheticObjectSpec(501L, 0, (int)ClassIDType.Texture2D, tex2020)],
            scriptTypes: [],
            externals: [],
            refTypes: [],
            userInformation: string.Empty);

        string src2020 = Path.Combine(temp.Root, "tex2020_src.assets");
        string outSameSize = Path.Combine(temp.Root, "tex2020_same.assets");
        string outResized = Path.Combine(temp.Root, "tex2020_resized.assets");
        File.WriteAllBytes(src2020, cab2020);

        byte[] sameSizePixels = Enumerable.Range(0, 2 * 2 * 4).Select(i => (byte)(0xC0 + i)).ToArray();
        Texture2DEditor.WriteStandaloneEditedCopy(
            src2020,
            501L,
            new Texture2DReplacementSpec(2, 2, TextureFormat.RGBA32, sameSizePixels, mipCount: 1, writeToStreamedResS: false),
            outSameSize);

        using (var am = new AssetsManager { AutoLoadExternalDependencies = false })
        {
            am.LoadFiles(outSameSize);
            var tex = Assert.Single(am.assetsFileList).Objects.OfType<Texture2D>().Single(t => t.m_PathID == 501L);
            Assert.Equal(platformBlob, tex.m_PlatformBlob);
            Assert.Equal(sameSizePixels, tex.image_data.GetData());
        }

        byte[] resizedPixels = Enumerable.Range(0, 4 * 4 * 4).Select(i => (byte)(0xD0 + (i % 32))).ToArray();
        Texture2DEditor.WriteStandaloneEditedCopy(
            src2020,
            501L,
            new Texture2DReplacementSpec(4, 4, TextureFormat.RGBA32, resizedPixels, mipCount: 1, writeToStreamedResS: false),
            outResized);

        using (var am = new AssetsManager { AutoLoadExternalDependencies = false })
        {
            am.LoadFiles(outResized);
            var tex = Assert.Single(am.assetsFileList).Objects.OfType<Texture2D>().Single(t => t.m_PathID == 501L);
            Assert.True(tex.m_PlatformBlob == null || tex.m_PlatformBlob.Length == 0);
            Assert.Equal(4, tex.m_Width);
            Assert.Equal(4, tex.m_Height);
            Assert.Equal(resizedPixels, tex.image_data.GetData());
        }
    }

    [Fact]
    public void LegacyMaterial_Unity45StringArrayKeywordsTypeTreeAndBinary_AndUnity35NoKeywords()
    {
        using var temp = new TempTestDir("as-legacy-mat-");

        // 1) Unity 4.5.5f1 (format 9) in BOTH TypeTree mode AND stripped Binary mode
        byte[] mat45Bytes = BuildMaterial45Binary(
            name: "LegacyMat45",
            shaderFileId: 0,
            shaderPathId: 50,
            shaderKeywords: ["OLD_KW", "KEEP_KW"],
            customRenderQueue: 2000,
            texKey: "_MainTex",
            texFileId: 0,
            texPathId: 60,
            floatKey: "_Shininess",
            floatVal: 0.25f,
            colorKey: "_Color",
            colorVal: new Color(1f, 0.5f, 0.25f, 1f));

        var mat45Edit = new MaterialEditSpec
        {
            ShaderPPtr = (0, 55L),
            CustomRenderQueue = 2450,
            AddValidKeywords = ["NEW_KW"],
            RemoveValidKeywords = ["OLD_KW"],
            Floats = new Dictionary<string, float> { ["_Shininess"] = 0.75f, ["_Cutoff"] = 0.5f },
            Colors = new Dictionary<string, Color> { ["_Color"] = new Color(0.125f, 0.25f, 0.5f, 1f) },
            Textures = [new MaterialTexturePatch("_MainTex", FileId: 0, PathId: 66L, Scale: new Vector2(2f, 3f), Offset: new Vector2(0.5f, -0.25f))]
        };

        foreach (bool withTypeTree in new[] { true, false })
        {
            SyntheticTypeSpec[] types = withTypeTree
                ? [new SyntheticTypeSpec((int)ClassIDType.Material, Tree: BuildMaterial45TypeTree())]
                : [];

            byte[] cab45 = BuildHistoricalSerializedFile(
                format: SerializedFileFormatVersion.Unknown_9,
                bigEndian: false,
                unityVersion: "4.5.5f1",
                targetPlatform: BuildTarget.StandaloneWindows,
                enableTypeTree: withTypeTree,
                bigIdEnabled: false,
                types: types,
                objects: [new SyntheticObjectSpec(101L, (int)ClassIDType.Material, (int)ClassIDType.Material, mat45Bytes)],
                scriptTypes: [],
                externals: [],
                refTypes: [],
                userInformation: string.Empty);

            string modeTag = withTypeTree ? "tt" : "bin";
            string src45 = Path.Combine(temp.Root, $"mat45_{modeTag}_src.assets");
            string out45 = Path.Combine(temp.Root, $"mat45_{modeTag}_out.assets");
            File.WriteAllBytes(src45, cab45);

            var res45 = MaterialEditor.WriteStandaloneEditedCopy(src45, 101L, mat45Edit, out45);
            Assert.True(res45.PatchedPropertyCount > 0);

            using var am = new AssetsManager { AutoLoadExternalDependencies = false };
            am.LoadFiles(out45);
            var sf = Assert.Single(am.assetsFileList);
            var mat = sf.Objects.OfType<Material>().Single(m => m.m_PathID == 101L);
            Assert.Equal(55L, mat.m_Shader.m_PathID);
            Assert.Equal(2450, mat.m_CustomRenderQueue);
            Assert.Equal(new[] { "KEEP_KW", "NEW_KW" }, mat.m_ValidKeywords);
            Assert.Equal(0.75f, mat.m_SavedProperties.m_Floats.Single(kv => kv.Key == "_Shininess").Value);
            Assert.Equal(0.5f, mat.m_SavedProperties.m_Floats.Single(kv => kv.Key == "_Cutoff").Value);
            Assert.Equal(new Color(0.125f, 0.25f, 0.5f, 1f), mat.m_SavedProperties.m_Colors.Single(kv => kv.Key == "_Color").Value);
            var mainTex = mat.m_SavedProperties.m_TexEnvs.Single(kv => kv.Key == "_MainTex").Value;
            Assert.Equal(66L, mainTex.m_Texture.m_PathID);
            Assert.Equal(new Vector2(2f, 3f), mainTex.m_Scale);
            Assert.Equal(new Vector2(0.5f, -0.25f), mainTex.m_Offset);
        }

        // 2) Unity 3.5.7f6 (format 9) Material without keywords or CustomRenderQueue
        byte[] mat35Bytes = BuildMaterial35Binary(
            name: "LegacyMat35",
            shaderFileId: 0,
            shaderPathId: 12,
            texKey: "_MainTex",
            texFileId: 0,
            texPathId: 22,
            floatKey: "_Gloss",
            floatVal: 0.5f,
            colorKey: "_Color",
            colorVal: new Color(1f, 1f, 1f, 1f));

        byte[] cab35 = BuildHistoricalSerializedFile(
            format: SerializedFileFormatVersion.Unknown_9,
            bigEndian: false,
            unityVersion: "3.5.7f6",
            targetPlatform: BuildTarget.StandaloneWindows,
            enableTypeTree: false,
            bigIdEnabled: false,
            types: [],
            objects: [new SyntheticObjectSpec(201L, (int)ClassIDType.Material, (int)ClassIDType.Material, mat35Bytes)],
            scriptTypes: [],
            externals: [],
            refTypes: [],
            userInformation: string.Empty);

        string src35 = Path.Combine(temp.Root, "mat35_src.assets");
        string out35 = Path.Combine(temp.Root, "mat35_out.assets");
        File.WriteAllBytes(src35, cab35);

        MaterialEditor.WriteStandaloneEditedCopy(
            src35,
            201L,
            new MaterialEditSpec
            {
                ShaderPPtr = (0, 19L),
                Floats = new Dictionary<string, float> { ["_Gloss"] = 0.875f },
                Colors = new Dictionary<string, Color> { ["_Color"] = new Color(0.5f, 0.25f, 0.75f, 1f) },
                Textures = [new MaterialTexturePatch("_MainTex", FileId: 0, PathId: 29L)]
            },
            out35);

        using (var am = new AssetsManager { AutoLoadExternalDependencies = false })
        {
            am.LoadFiles(out35);
            var mat = Assert.Single(am.assetsFileList).Objects.OfType<Material>().Single(m => m.m_PathID == 201L);
            Assert.Equal(19L, mat.m_Shader.m_PathID);
            Assert.Empty(mat.m_ValidKeywords);
            Assert.Equal(0.875f, mat.m_SavedProperties.m_Floats.Single(kv => kv.Key == "_Gloss").Value);
            Assert.Equal(29L, mat.m_SavedProperties.m_TexEnvs.Single(kv => kv.Key == "_MainTex").Value.m_Texture.m_PathID);
        }

        string out35BadKw = Path.Combine(temp.Root, "mat35_badkw.assets");
        Assert.Throws<NotSupportedException>(() =>
            MaterialEditor.WriteStandaloneEditedCopy(src35, 201L, new MaterialEditSpec { AddValidKeywords = ["_EMISSION"] }, out35BadKw));
        Assert.False(File.Exists(out35BadKw));

        string out35BadQueue = Path.Combine(temp.Root, "mat35_badq.assets");
        Assert.Throws<NotSupportedException>(() =>
            MaterialEditor.WriteStandaloneEditedCopy(src35, 201L, new MaterialEditSpec { CustomRenderQueue = 3000 }, out35BadQueue));
        Assert.False(File.Exists(out35BadQueue));
    }

    [Fact]
    public void LegacyAnimationClip_Unity45And55_AnimationType_GenericBindingClassId_EulerRefusal_32BitPPtr_AndCompressedRotations()
    {
        using var temp = new TempTestDir("as-legacy-anim-");

        // 1) Unity 4.5.5f1 (format 9, binary): m_AnimationType, 32-bit PPtr, CompressedRotationCurves preservation, < 5.3 Euler refusal
        byte[] anim45Bytes = BuildAnimationClip45Binary(
            clipName: "Walk45",
            animationType: AnimationType.Generic,
            sampleRate: 30f,
            compressedRotationPath: "Root/Spine",
            pptrMappingPathId32: 777,
            eventObjectRefPathId32: 888);

        byte[] cab45 = BuildHistoricalSerializedFile(
            format: SerializedFileFormatVersion.Unknown_9,
            bigEndian: false,
            unityVersion: "4.5.5f1",
            targetPlatform: BuildTarget.StandaloneWindows,
            enableTypeTree: false,
            bigIdEnabled: false,
            types: [],
            objects: [new SyntheticObjectSpec(101L, (int)ClassIDType.AnimationClip, (int)ClassIDType.AnimationClip, anim45Bytes)],
            scriptTypes: [],
            externals: [],
            refTypes: [],
            userInformation: string.Empty);

        string src45 = Path.Combine(temp.Root, "anim45_src.assets");
        string out45 = Path.Combine(temp.Root, "anim45_out.assets");
        File.WriteAllBytes(src45, cab45);

        // Omit rotationCurves & eulerCurves so CompressedRotationCurves are preserved; toggle legacy=true and loopTime=true.
        var edit45Spec = new AnimationClipReplacementSpec(
            clipName: "Walk45_Edited",
            sampleRate: 60f,
            wrapMode: 2,
            legacy: true,
            loopTime: true,
            positionCurves:
            [
                new AnimationVector3Curve(
                    "Root",
                    [
                        new AnimationKeyframe<Vector3>(0f, new Vector3(0f, 0f, 0f)),
                        new AnimationKeyframe<Vector3>(1f, new Vector3(1f, 2f, 3f))
                    ])
            ],
            rotationCurves: null,
            eulerCurves: null,
            floatCurves:
            [
                new AnimationFloatCurve(
                    "Body",
                    "blendShape.Blink",
                    ClassIDType.SkinnedMeshRenderer,
                    [new AnimationKeyframe<float>(0f, 0f), new AnimationKeyframe<float>(1f, 100f)])
            ]);

        AnimationClipEditor.WriteStandaloneEditedCopy(src45, 101L, edit45Spec, out45);

        using (var am = new AssetsManager { AutoLoadExternalDependencies = false })
        {
            am.LoadFiles(out45);
            var sf = Assert.Single(am.assetsFileList);
            var clip = sf.Objects.OfType<AnimationClip>().Single(a => a.m_PathID == 101L);
            Assert.Equal("Walk45_Edited", clip.m_Name);
            Assert.Equal(AnimationType.Legacy, clip.m_AnimationType);
            Assert.True(clip.m_Legacy);
            Assert.True(clip.m_Compressed);
            Assert.Equal("Root/Spine", Assert.Single(clip.m_CompressedRotationCurves).m_Path);
            Assert.True(clip.m_MuscleClip!.m_LoopTime);
            Assert.Equal(777L, Assert.Single(clip.m_ClipBindingConstant!.pptrCurveMapping).m_PathID);
            Assert.Equal(888L, Assert.Single(clip.m_Events).objectReferenceParameter.m_PathID);
            Assert.Contains(clip.m_ClipBindingConstant.genericBindings, b => b.typeID == ClassIDType.Transform);
            Assert.Contains(clip.m_ClipBindingConstant.genericBindings, b => b.typeID == ClassIDType.SkinnedMeshRenderer);
        }

        // < 5.3 non-empty EulerCurves MUST be rejected
        var euler45RejectedSpec = new AnimationClipReplacementSpec(
            eulerCurves:
            [
                new AnimationVector3Curve("Root", [new AnimationKeyframe<Vector3>(0f, new Vector3(0f, 90f, 0f))])
            ]);
        string out45Euler = Path.Combine(temp.Root, "anim45_euler_rejected.assets");
        Assert.Throws<NotSupportedException>(() =>
            AnimationClipEditor.WriteStandaloneEditedCopy(src45, 101L, euler45RejectedSpec, out45Euler));
        Assert.False(File.Exists(out45Euler));

        // 2) Unity 5.5.6f1 (format 17, TypeTree): GenericBinding.classID (UInt16) MUST be preserved, NOT zeroed!
        var anim55Tree = BuildAnimationClip55TypeTree();
        byte[] anim55Bytes = BuildAnimationClip55Binary("Idle55", sampleRate: 30f);
        byte[] cab55 = BuildHistoricalSerializedFile(
            format: SerializedFileFormatVersion.RefactorTypeData,
            bigEndian: false,
            unityVersion: "5.5.6f1",
            targetPlatform: BuildTarget.StandaloneWindows64,
            enableTypeTree: true,
            bigIdEnabled: false,
            types: [new SyntheticTypeSpec((int)ClassIDType.AnimationClip, Tree: anim55Tree)],
            objects: [new SyntheticObjectSpec(201L, 0, (int)ClassIDType.AnimationClip, anim55Bytes)],
            scriptTypes: [],
            externals: [],
            refTypes: [],
            userInformation: string.Empty);

        string src55 = Path.Combine(temp.Root, "anim55_src.assets");
        string out55 = Path.Combine(temp.Root, "anim55_out.assets");
        File.WriteAllBytes(src55, cab55);

        var edit55Spec = new AnimationClipReplacementSpec(
            clipName: "Idle55_Edited",
            sampleRate: 60f,
            eulerCurves:
            [
                new AnimationVector3Curve("Arm", [new AnimationKeyframe<Vector3>(0f, new Vector3(15f, 30f, 45f))])
            ],
            floatCurves:
            [
                new AnimationFloatCurve("MeshNode", "material._Glossiness", ClassIDType.MeshRenderer, [new AnimationKeyframe<float>(0f, 0.5f)])
            ]);

        AnimationClipEditor.WriteStandaloneEditedCopy(src55, 201L, edit55Spec, out55);

        using (var am = new AssetsManager { AutoLoadExternalDependencies = false })
        {
            am.LoadFiles(out55);
            var sf = Assert.Single(am.assetsFileList);
            var clip = sf.Objects.OfType<AnimationClip>().Single(a => a.m_PathID == 201L);
            Assert.Equal(2, clip.m_ClipBindingConstant!.genericBindings.Length);
            Assert.Equal(ClassIDType.Transform, clip.m_ClipBindingConstant.genericBindings[0].typeID);
            Assert.Equal(ClassIDType.MeshRenderer, clip.m_ClipBindingConstant.genericBindings[1].typeID);
            Assert.Single(clip.m_EulerCurves);

            // Also verify directly through TypeTreeHelper.ReadType that GenericBinding.classID was written non-zero
            var info = sf.ObjectInfoDic[201L];
            var objReader = new ObjectReader(sf.reader, sf, info);
            objReader.Reset();
            var parsed = TypeTreeHelper.ReadType(info.serializedType!.m_Type!, objReader);
            Assert.Equal(info.byteSize, (uint)(objReader.Position - info.byteStart));

            var bindingConst = Assert.IsType<OrderedDictionary>(parsed["m_ClipBindingConstant"]);
            var bindingsList = Assert.IsAssignableFrom<IList>(bindingConst["genericBindings"]);
            Assert.Equal(2, bindingsList.Count);
            var gb0 = Assert.IsType<OrderedDictionary>(bindingsList[0]);
            var gb1 = Assert.IsType<OrderedDictionary>(bindingsList[1]);
            Assert.Equal((ushort)ClassIDType.Transform, Convert.ToUInt16(gb0["classID"], System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal((ushort)ClassIDType.MeshRenderer, Convert.ToUInt16(gb1["classID"], System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    [Fact]
    public void LegacyMesh_Unity35To20181_ChannelsStreamsSubMeshesSkinBlendShapesCompressedMeshAndRefusals()
    {
        using var temp = new TempTestDir("as-legacy-mesh-");

        // 1) Unity 3.5.7f6 (format 9): 6 implicit channels, 4 fixed 16B m_Streams, m_CurrentChannels, 48B submeshes (triangleCount), < 5.0 m_CompressedMesh
        {
            byte[] mesh35 = BuildLegacyMeshBinary(
                unityVersion: "3.5.7f6",
                format: SerializedFileFormatVersion.Unknown_9,
                withSkin: false,
                withBlendShapeV41: false,
                withUv4: false);
            string src = Path.Combine(temp.Root, "mesh35_src.assets");
            string dst = Path.Combine(temp.Root, "mesh35_out.assets");
            File.WriteAllBytes(src, WrapSingleMeshCab(SerializedFileFormatVersion.Unknown_9, "3.5.7f6", mesh35));

            var spec = CreateTriangleMeshSpec(withNormals: true, withUv0: true);
            var res = MeshEditor.WriteStandaloneEditedCopy(src, 101L, spec, dst);
            Assert.Equal(3, res.VertexCount);
            Assert.Equal(1, res.TriangleCount);

            using var am = new AssetsManager { AutoLoadExternalDependencies = false };
            am.LoadFiles(dst);
            var mesh = Assert.Single(am.assetsFileList).Objects.OfType<Mesh>().Single(m => m.m_PathID == 101L);
            mesh.EnsureProcessed();
            Assert.Equal(4, mesh.m_VertexData!.m_Streams.Length);
            Assert.Equal(6, mesh.m_VertexData.m_Channels.Length);
            Assert.Equal(9, mesh.m_Vertices!.Length);
            Assert.Equal(1u, Assert.Single(mesh.m_SubMeshes).triangleCount);
            Assert.NotEqual(0u, mesh.m_VertexData.m_CurrentChannels);
            Assert.NotNull(mesh.m_CompressedMesh!.m_BindPoses);
            Assert.NotNull(mesh.m_CompressedMesh.m_Colors);
        }

        // 2) Unity 4.2.2f1 (format 9): 6 explicit channels (VertexChannelFormat), 12B m_Streams, 44B submeshes, 4.1-4.2 2-array blend shapes
        {
            byte[] mesh42 = BuildLegacyMeshBinary(
                unityVersion: "4.2.2f1",
                format: SerializedFileFormatVersion.Unknown_9,
                withSkin: false,
                withBlendShapeV41: true,
                withUv4: false);
            string src = Path.Combine(temp.Root, "mesh42_src.assets");
            string dst = Path.Combine(temp.Root, "mesh42_out.assets");
            File.WriteAllBytes(src, WrapSingleMeshCab(SerializedFileFormatVersion.Unknown_9, "4.2.2f1", mesh42));

            var spec = CreateTriangleMeshSpec(
                withNormals: true,
                withUv0: true,
                blendShapes:
                [
                    new BlendShapeReplacementSpec(
                        "Smile42",
                        Positions: [0.25f, 0.5f, 0f, 0f, 0f, 0f, 0f, 0f, 0f],
                        Normals: null,
                        Tangents: null)
                ]);
            MeshEditor.WriteStandaloneEditedCopy(src, 101L, spec, dst);

            using var am = new AssetsManager { AutoLoadExternalDependencies = false };
            am.LoadFiles(dst);
            var mesh = Assert.Single(am.assetsFileList).Objects.OfType<Mesh>().Single(m => m.m_PathID == 101L);
            Assert.Equal(6, mesh.m_VertexData!.m_Channels.Length);
            Assert.Single(mesh.m_VertexData.m_Streams);
            Assert.NotNull(mesh.m_Shapes);
        }

        // 3) Unity 4.6.9f1 (format 9): 6 channels (VertexChannelFormat), 12B m_Streams, 4.3+ 4-array blend shapes, < 5.0 m_CompressedMesh
        {
            byte[] mesh46 = BuildLegacyMeshBinary(
                unityVersion: "4.6.9f1",
                format: SerializedFileFormatVersion.Unknown_9,
                withSkin: false,
                withBlendShapeV41: false,
                withUv4: false);
            string src = Path.Combine(temp.Root, "mesh46_src.assets");
            string dst = Path.Combine(temp.Root, "mesh46_out.assets");
            File.WriteAllBytes(src, WrapSingleMeshCab(SerializedFileFormatVersion.Unknown_9, "4.6.9f1", mesh46));

            var spec = CreateTriangleMeshSpec(
                withNormals: true,
                withUv0: true,
                blendShapes:
                [
                    new BlendShapeReplacementSpec(
                        "Morph46",
                        Positions: [0f, 0.5f, 0f, 0f, 0f, 0f, 0f, 0f, 0f],
                        Normals: null,
                        Tangents: null)
                ]);
            MeshEditor.WriteStandaloneEditedCopy(src, 101L, spec, dst);

            using var am = new AssetsManager { AutoLoadExternalDependencies = false };
            am.LoadFiles(dst);
            var mesh = Assert.Single(am.assetsFileList).Objects.OfType<Mesh>().Single(m => m.m_PathID == 101L);
            Assert.Equal(6, mesh.m_VertexData!.m_Channels.Length);
            Assert.Equal("Morph46", Assert.Single(mesh.m_Shapes!.channels).name);
        }

        // 4) Unity 5.6.7f1 (format 17): 8 channels (VertexChannelFormat), top-level m_Skin + m_BindPose + m_BoneNameHashes
        {
            byte[] mesh56 = BuildLegacyMeshBinary(
                unityVersion: "5.6.7f1",
                format: SerializedFileFormatVersion.RefactorTypeData,
                withSkin: true,
                withBlendShapeV41: false,
                withUv4: false);
            string src = Path.Combine(temp.Root, "mesh56_src.assets");
            string dst = Path.Combine(temp.Root, "mesh56_out.assets");
            File.WriteAllBytes(src, WrapSingleMeshCab(SerializedFileFormatVersion.RefactorTypeData, "5.6.7f1", mesh56));

            var spec = CreateTriangleMeshSpec(withNormals: true, withUv0: true, withSkin: true);
            MeshEditor.WriteStandaloneEditedCopy(src, 101L, spec, dst);

            using var am = new AssetsManager { AutoLoadExternalDependencies = false };
            am.LoadFiles(dst);
            var mesh = Assert.Single(am.assetsFileList).Objects.OfType<Mesh>().Single(m => m.m_PathID == 101L);
            Assert.Equal(8, mesh.m_VertexData!.m_Channels.Length);
            Assert.Equal(3, mesh.m_Skin!.Length);
            Assert.Equal(2, mesh.m_BindPose!.Length);
            Assert.Equal(0.75f, mesh.m_Skin[0].weight[0]);
            Assert.Equal(0.25f, mesh.m_Skin[0].weight[1]);
        }

        // 5) Unity 2017.2.5f1 (format 17): 8 channels (VertexFormat2017), 44B submeshes, < 2017.3 32-bit index refusal
        {
            byte[] mesh2017 = BuildLegacyMeshBinary(
                unityVersion: "2017.2.5f1",
                format: SerializedFileFormatVersion.RefactorTypeData,
                withSkin: false,
                withBlendShapeV41: false,
                withUv4: false);
            string src = Path.Combine(temp.Root, "mesh2017_src.assets");
            string dst = Path.Combine(temp.Root, "mesh2017_out.assets");
            File.WriteAllBytes(src, WrapSingleMeshCab(SerializedFileFormatVersion.RefactorTypeData, "2017.2.5f1", mesh2017));

            MeshEditor.WriteStandaloneEditedCopy(src, 101L, CreateTriangleMeshSpec(withNormals: true, withUv0: true), dst);

            using (var am = new AssetsManager { AutoLoadExternalDependencies = false })
            {
                am.LoadFiles(dst);
                var mesh = Assert.Single(am.assetsFileList).Objects.OfType<Mesh>().Single(m => m.m_PathID == 101L);
                Assert.Equal(8, mesh.m_VertexData!.m_Channels.Length);
            }

            // 32-bit indices (> 65535 vertices) MUST be refused on < 2017.3
            const int vCount32 = 65537;
            var spec32Bit = new MeshReplacementSpec
            {
                Name = "TooManyVerts",
                VertexCount = vCount32,
                Positions = new float[vCount32 * 3],
                Indices = [0u, 1u, 65536u],
                SubMeshes = [new SubMeshReplacementSpec(0u, 3u, 0u, (uint)vCount32, Vector3.Zero, Vector3.One)],
                LocalAabbCenter = Vector3.Zero,
                LocalAabbExtent = Vector3.One
            };
            string dst32 = Path.Combine(temp.Root, "mesh2017_32bit_rejected.assets");
            Assert.Throws<NotSupportedException>(() => MeshEditor.WriteStandaloneEditedCopy(src, 101L, spec32Bit, dst32));
            Assert.False(File.Exists(dst32));
        }

        // 6) Unity 2018.1.9f2 (format 17): 14 channels (VertexFormat2017), 48B submeshes (baseVertex), top-level m_Skin (< 2018.2), < 2018.3 .resS refusal
        {
            byte[] mesh2018 = BuildLegacyMeshBinary(
                unityVersion: "2018.1.9f2",
                format: SerializedFileFormatVersion.RefactorTypeData,
                withSkin: true,
                withBlendShapeV41: false,
                withUv4: true);
            string src = Path.Combine(temp.Root, "mesh2018_src.assets");
            string dst = Path.Combine(temp.Root, "mesh2018_out.assets");
            File.WriteAllBytes(src, WrapSingleMeshCab(SerializedFileFormatVersion.RefactorTypeData, "2018.1.9f2", mesh2018));

            var spec14 = CreateTriangleMeshSpec(withNormals: true, withUv0: true, withSkin: true, withUv4: true);
            MeshEditor.WriteStandaloneEditedCopy(src, 101L, spec14, dst);

            using (var am = new AssetsManager { AutoLoadExternalDependencies = false })
            {
                am.LoadFiles(dst);
                var mesh = Assert.Single(am.assetsFileList).Objects.OfType<Mesh>().Single(m => m.m_PathID == 101L);
                mesh.EnsureProcessed();
                Assert.Equal(14, mesh.m_VertexData!.m_Channels.Length);
                Assert.Equal(3, mesh.m_Skin!.Length);
                Assert.NotNull(mesh.m_UV4);
                Assert.Equal(6, mesh.m_UV4!.Length);
            }

            // .resS streaming MUST be refused on < 2018.3
            var streamedSpec = CreateTriangleMeshSpec(withNormals: true, withUv0: true, withSkin: true, writeToStreamedResS: true);
            string dstStreamed = Path.Combine(temp.Root, "mesh2018_ress_rejected.assets");
            Assert.Throws<NotSupportedException>(() => MeshEditor.WriteStandaloneEditedCopy(src, 101L, streamedSpec, dstStreamed));
            Assert.False(File.Exists(dstStreamed));
        }

        // 7) Unity 3.4.2f1 (format 8): <= 3.4 Mesh without m_VertexData MUST be refused
        {
            byte[] mesh34 = BuildMesh34Binary("LegacyMesh34");
            string src = Path.Combine(temp.Root, "mesh34_src.assets");
            string dst = Path.Combine(temp.Root, "mesh34_rejected.assets");
            File.WriteAllBytes(src, WrapSingleMeshCab(SerializedFileFormatVersion.Unknown_8, "3.4.2f1", mesh34));

            Assert.Throws<NotSupportedException>(() =>
                MeshEditor.WriteStandaloneEditedCopy(src, 101L, CreateTriangleMeshSpec(withNormals: true, withUv0: false), dst));
            Assert.False(File.Exists(dst));
        }
    }

    [Theory]
    [InlineData(SerializedFileFormatVersion.Unknown_9, "4.6.9f1")]
    [InlineData(SerializedFileFormatVersion.HasScriptTypeIndex, "5.0.0f4")]
    public void TypeTreeLessPreFormat13MonoBehaviour_MissingSchemaDiagnosticAndExternalTypeTreeSuccess(
        SerializedFileFormatVersion format,
        string unityVersion)
    {
        using var temp = new TempTestDir("as-mono-lt13-");

        // Format < 13 uses 32-bit PPtr.m_PathID and has no m_OldTypeHash or m_ScriptID hashes
        byte[] monoBytes = BuildObjectBytes(ms =>
        {
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false);   // m_GameObject.m_FileID
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false);   // m_GameObject.m_PathID (32-bit)
            ms.WriteByte(1);                                          // m_Enabled
            EndianWriteHelper.WriteAlign4(ms);
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false);   // m_Script.m_FileID
            EndianWriteHelper.WriteInt32(ms, 99, bigEndian: false);  // m_Script.m_PathID (32-bit)
            EndianWriteHelper.WriteAlignedString(ms, "LegacyScriptObj", bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, 42, bigEndian: false);  // health
            EndianWriteHelper.WriteAlignedString(ms, "initial-note", bigEndian: false); // note
        });
        byte[] siblingBytes = EncodeTextAsset("mono_sib", "stay-intact", bigEndian: false, includePathName: true, "Assets/sib.txt");

        byte[] cab = BuildHistoricalSerializedFile(
            format: format,
            bigEndian: false,
            unityVersion: unityVersion,
            targetPlatform: BuildTarget.StandaloneWindows,
            enableTypeTree: true,
            bigIdEnabled: false,
            types: [], // TypeTree-less pre-format-13 file: m_Types omits the MonoBehaviour schema
            objects:
            [
                new SyntheticObjectSpec(101L, -1, (int)ClassIDType.MonoBehaviour, monoBytes, ScriptTypeIndex: 0),
                new SyntheticObjectSpec(102L, (int)ClassIDType.TextAsset, (int)ClassIDType.TextAsset, siblingBytes, ScriptTypeIndex: -1)
            ],
            scriptTypes: format >= SerializedFileFormatVersion.HasScriptTypeIndex ? [(0, 99L)] : [],
            externals: [],
            refTypes: [],
            userInformation: string.Empty);

        string srcPath = Path.Combine(temp.Root, $"mono_{(uint)format}_src.assets");
        string failOut = Path.Combine(temp.Root, $"mono_{(uint)format}_fail.assets");
        string okOut = Path.Combine(temp.Root, $"mono_{(uint)format}_ok.assets");
        File.WriteAllBytes(srcPath, cab);

        MonoBehaviourFieldPatch[] patches =
        [
            new("health", "9001"),
            new("note", "patched-via-external-typetree")
        ];

        // 1) Without external TypeTree -> detailed diagnostic naming ClassID, SerializedFileFormatVersion, and absence of m_OldTypeHash/m_ScriptID
        var ex = Assert.Throws<NotSupportedException>(() =>
            MonoBehaviourFieldEditor.WriteStandaloneEditedCopy(srcPath, 101L, patches, failOut));
        Assert.Contains("MonoBehaviour", ex.Message, StringComparison.Ordinal);
        Assert.Contains("ClassID 114", ex.Message, StringComparison.Ordinal);
        Assert.Contains(format.ToString(), ex.Message, StringComparison.Ordinal);
        Assert.Contains("m_OldTypeHash", ex.Message, StringComparison.Ordinal);
        Assert.Contains("m_ScriptID", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(failOut));

        // 2) Supplying an explicit external TypeTree succeeds cleanly and preserves original format
        var externalTree = BuildPreFormat14MonoBehaviourTypeTree();
        var editRes = MonoBehaviourFieldEditor.WriteStandaloneEditedCopy(srcPath, 101L, patches, okOut, externalTypeTree: externalTree);
        Assert.Equal(2, editRes.PatchedFieldCount);

        using var am = new AssetsManager { AutoLoadExternalDependencies = false };
        am.LoadFiles(okOut);
        var sf = Assert.Single(am.assetsFileList);
        Assert.Equal(format, sf.header.m_Version);

        var info = sf.ObjectInfoDic[101L];
        var reader = new ObjectReader(sf.reader, sf, info);
        reader.Reset();
        var parsed = TypeTreeHelper.ReadType(externalTree, reader);
        Assert.Equal(info.byteSize, (uint)(reader.Position - info.byteStart));
        Assert.Equal(9001, parsed["health"]);
        Assert.Equal("patched-via-external-typetree", parsed["note"]);

        var sibling = sf.Objects.OfType<TextAsset>().Single(t => t.m_PathID == 102L);
        Assert.Equal("stay-intact", Encoding.UTF8.GetString(sibling.m_Script));
    }

    private sealed record SyntheticTypeSpec(
        int ClassId,
        bool IsStrippedType = false,
        short ScriptTypeIndex = -1,
        byte[]? ScriptId = null,
        byte[]? OldTypeHash = null,
        TypeTree? Tree = null,
        int[]? TypeDependencies = null,
        string? KlassName = null,
        string? NameSpace = null,
        string? AsmName = null);

    private sealed record SyntheticObjectSpec(
        long PathId,
        int TypeId,
        int ClassId,
        byte[] Payload,
        ushort IsDestroyed = 0,
        short ScriptTypeIndex = -1,
        byte Stripped = 0,
        byte[]? TrailingGap = null);

    private sealed record SyntheticExternalSpec(Guid Guid, int Type, string PathName);

    private static byte[] BuildHistoricalSerializedFile(
        SerializedFileFormatVersion format,
        bool bigEndian,
        string unityVersion,
        BuildTarget targetPlatform,
        bool enableTypeTree,
        bool bigIdEnabled,
        IReadOnlyList<SyntheticTypeSpec> types,
        IReadOnlyList<SyntheticObjectSpec> objects,
        IReadOnlyList<(int FileIndex, long LocalId)> scriptTypes,
        IReadOnlyList<SyntheticExternalSpec> externals,
        IReadOnlyList<SyntheticTypeSpec> refTypes,
        string userInformation,
        uint? legacyDataOffsetOverride = null)
    {
        bool metadataAtEnd = format < SerializedFileFormatVersion.Unknown_9;
        bool uses64Bit = format >= SerializedFileFormatVersion.LargeFilesSupport;
        int objAlign = uses64Bit ? 8 : 4;
        uint legacyDataOffset = legacyDataOffsetOverride ?? 16u;

        // 1) Pack object data region (objects + optional opaque inter-object gaps)
        var relativeOffsets = new long[objects.Count];
        byte[] dataRegion;
        using (var dataMs = new MemoryStream())
        {
            for (int i = 0; i < objects.Count; i++)
            {
                if (i > 0 && objects[i - 1].TrailingGap == null)
                {
                    EndianWriteHelper.WriteAlign(dataMs, objAlign);
                }

                long localPos = dataMs.Position;
                relativeOffsets[i] = metadataAtEnd && legacyDataOffset == 0u
                    ? 16L + localPos
                    : localPos;

                dataMs.Write(objects[i].Payload);
                if (objects[i].TrailingGap is { Length: > 0 } gap)
                {
                    dataMs.Write(gap);
                }
            }
            dataRegion = dataMs.ToArray();
        }

        // 2) Build metadata body in file endianness
        bool effectiveEnableTypeTree = format < SerializedFileFormatVersion.HasTypeTreeHashes || enableTypeTree;
        byte[] metaBody;
        using (var meta = new MemoryStream())
        {
            if (format >= SerializedFileFormatVersion.Unknown_7)
            {
                EndianWriteHelper.WriteNullTerminatedUtf8(meta, unityVersion);
            }
            if (format >= SerializedFileFormatVersion.Unknown_8)
            {
                EndianWriteHelper.WriteInt32(meta, (int)targetPlatform, bigEndian);
            }
            if (format >= SerializedFileFormatVersion.HasTypeTreeHashes)
            {
                meta.WriteByte(enableTypeTree ? (byte)1 : (byte)0);
            }

            EndianWriteHelper.WriteInt32(meta, types.Count, bigEndian);
            for (int i = 0; i < types.Count; i++)
            {
                WriteSerializedType(meta, types[i], format, isRefType: false, effectiveEnableTypeTree, bigEndian, salt: i + 1);
            }

            if (format is >= SerializedFileFormatVersion.Unknown_7 and < SerializedFileFormatVersion.Unknown_14)
            {
                EndianWriteHelper.WriteInt32(meta, bigIdEnabled ? 1 : 0, bigEndian);
            }

            EndianWriteHelper.WriteInt32(meta, objects.Count, bigEndian);
            for (int i = 0; i < objects.Count; i++)
            {
                var obj = objects[i];
                if (bigIdEnabled)
                {
                    EndianWriteHelper.WriteInt64(meta, obj.PathId, bigEndian);
                }
                else if (format < SerializedFileFormatVersion.Unknown_14)
                {
                    EndianWriteHelper.WriteInt32(meta, checked((int)obj.PathId), bigEndian);
                }
                else
                {
                    EndianWriteHelper.WriteAlign4(meta);
                    EndianWriteHelper.WriteInt64(meta, obj.PathId, bigEndian);
                }

                if (uses64Bit)
                {
                    EndianWriteHelper.WriteInt64(meta, relativeOffsets[i], bigEndian);
                }
                else
                {
                    EndianWriteHelper.WriteUInt32(meta, checked((uint)relativeOffsets[i]), bigEndian);
                }

                EndianWriteHelper.WriteUInt32(meta, checked((uint)obj.Payload.Length), bigEndian);
                EndianWriteHelper.WriteInt32(meta, obj.TypeId, bigEndian);

                if (format < SerializedFileFormatVersion.RefactoredClassId)
                {
                    EndianWriteHelper.WriteUInt16(meta, checked((ushort)obj.ClassId), bigEndian);
                }
                if (format < SerializedFileFormatVersion.HasScriptTypeIndex)
                {
                    EndianWriteHelper.WriteUInt16(meta, obj.IsDestroyed, bigEndian);
                }
                if (format is >= SerializedFileFormatVersion.HasScriptTypeIndex and < SerializedFileFormatVersion.RefactorTypeData)
                {
                    EndianWriteHelper.WriteInt16(meta, obj.ScriptTypeIndex, bigEndian);
                }
                if (format is SerializedFileFormatVersion.SupportsStrippedObject or SerializedFileFormatVersion.RefactoredClassId)
                {
                    meta.WriteByte(obj.Stripped);
                }
            }

            if (format >= SerializedFileFormatVersion.HasScriptTypeIndex)
            {
                EndianWriteHelper.WriteInt32(meta, scriptTypes.Count, bigEndian);
                foreach (var (fileIndex, localId) in scriptTypes)
                {
                    EndianWriteHelper.WriteInt32(meta, fileIndex, bigEndian);
                    if (format < SerializedFileFormatVersion.Unknown_14)
                    {
                        EndianWriteHelper.WriteInt32(meta, checked((int)localId), bigEndian);
                    }
                    else
                    {
                        EndianWriteHelper.WriteAlign4(meta);
                        EndianWriteHelper.WriteInt64(meta, localId, bigEndian);
                    }
                }
            }

            EndianWriteHelper.WriteInt32(meta, externals.Count, bigEndian);
            foreach (var ext in externals)
            {
                if (format >= SerializedFileFormatVersion.Unknown_6)
                {
                    EndianWriteHelper.WriteNullTerminatedUtf8(meta, string.Empty);
                }
                if (format >= SerializedFileFormatVersion.Unknown_5)
                {
                    meta.Write(ext.Guid.ToByteArray());
                    EndianWriteHelper.WriteInt32(meta, ext.Type, bigEndian);
                }
                EndianWriteHelper.WriteNullTerminatedUtf8(meta, ext.PathName);
            }

            if (format >= SerializedFileFormatVersion.SupportsRefObject)
            {
                EndianWriteHelper.WriteInt32(meta, refTypes.Count, bigEndian);
                for (int i = 0; i < refTypes.Count; i++)
                {
                    WriteSerializedType(meta, refTypes[i], format, isRefType: true, effectiveEnableTypeTree, bigEndian, salt: 100 + i);
                }
            }

            if (format >= SerializedFileFormatVersion.Unknown_5)
            {
                EndianWriteHelper.WriteNullTerminatedUtf8(meta, userInformation);
            }

            metaBody = meta.ToArray();
        }

        // 3) Assemble header + metadata + data region
        using var output = new MemoryStream();
        if (metadataAtEnd)
        {
            uint metaSize = checked((uint)(1 + metaBody.Length));
            uint fileSize = checked((uint)(16 + dataRegion.Length + metaSize));
            EndianWriteHelper.WriteUInt32(output, metaSize, bigEndian: true);
            EndianWriteHelper.WriteUInt32(output, fileSize, bigEndian: true);
            EndianWriteHelper.WriteUInt32(output, (uint)format, bigEndian: true);
            EndianWriteHelper.WriteUInt32(output, legacyDataOffset, bigEndian: true);
            output.Write(dataRegion);
            output.WriteByte(bigEndian ? (byte)1 : (byte)0);
            output.Write(metaBody);
            return output.ToArray();
        }

        if (!uses64Bit)
        {
            uint metaSize = checked((uint)metaBody.Length);
            uint dataOffset = checked((uint)AlignUp(20L + metaSize, 16));
            uint fileSize = checked((uint)(dataOffset + dataRegion.Length));

            EndianWriteHelper.WriteUInt32(output, metaSize, bigEndian: true);
            EndianWriteHelper.WriteUInt32(output, fileSize, bigEndian: true);
            EndianWriteHelper.WriteUInt32(output, (uint)format, bigEndian: true);
            EndianWriteHelper.WriteUInt32(output, dataOffset, bigEndian: true);
            output.WriteByte(bigEndian ? (byte)1 : (byte)0);
            output.Write([0, 0, 0]);
            output.Write(metaBody);
            EndianWriteHelper.WriteZeroBytes(output, dataOffset - output.Position);
            output.Write(dataRegion);
            return output.ToArray();
        }
        else
        {
            uint metaSize = checked((uint)metaBody.Length);
            long dataOffset = AlignUp(48L + metaSize, 16);
            long fileSize = checked(dataOffset + dataRegion.Length);

            EndianWriteHelper.WriteUInt32(output, 0u, bigEndian: true);
            EndianWriteHelper.WriteUInt32(output, 0u, bigEndian: true);
            EndianWriteHelper.WriteUInt32(output, (uint)format, bigEndian: true);
            EndianWriteHelper.WriteUInt32(output, 0u, bigEndian: true);
            output.WriteByte(bigEndian ? (byte)1 : (byte)0);
            output.Write([0, 0, 0]);
            EndianWriteHelper.WriteUInt32(output, metaSize, bigEndian: true);
            EndianWriteHelper.WriteInt64(output, fileSize, bigEndian: true);
            EndianWriteHelper.WriteInt64(output, dataOffset, bigEndian: true);
            EndianWriteHelper.WriteInt64(output, 0L, bigEndian: true);
            output.Write(metaBody);
            EndianWriteHelper.WriteZeroBytes(output, dataOffset - output.Position);
            output.Write(dataRegion);
            return output.ToArray();
        }
    }

    private static void WriteSerializedType(
        Stream meta,
        SyntheticTypeSpec type,
        SerializedFileFormatVersion format,
        bool isRefType,
        bool effectiveEnableTypeTree,
        bool bigEndian,
        int salt)
    {
        EndianWriteHelper.WriteInt32(meta, type.ClassId, bigEndian);

        if (format >= SerializedFileFormatVersion.RefactoredClassId)
        {
            meta.WriteByte(type.IsStrippedType ? (byte)1 : (byte)0);
        }

        if (format >= SerializedFileFormatVersion.RefactorTypeData)
        {
            EndianWriteHelper.WriteInt16(meta, type.ScriptTypeIndex, bigEndian);
        }

        if (format >= SerializedFileFormatVersion.HasTypeTreeHashes)
        {
            bool hasScriptId =
                (isRefType && type.ScriptTypeIndex >= 0)
                || (format < SerializedFileFormatVersion.RefactoredClassId && type.ClassId < 0)
                || (format >= SerializedFileFormatVersion.RefactoredClassId && type.ClassId == 114);
            if (hasScriptId)
            {
                meta.Write(type.ScriptId ?? MakeDeterministicHash16(type.ClassId, salt + 1000));
            }
            meta.Write(type.OldTypeHash ?? MakeDeterministicHash16(type.ClassId, salt));
        }

        if (effectiveEnableTypeTree)
        {
            var tree = type.Tree ?? new TypeTree { m_Nodes = [new TypeTreeNode("Object", "Base", 0, false)] };
            TypeTreeSerializer.WriteTypeTree(meta, tree, format, bigEndian);

            if (format >= SerializedFileFormatVersion.StoresTypeDependencies)
            {
                if (isRefType)
                {
                    EndianWriteHelper.WriteNullTerminatedUtf8(meta, type.KlassName ?? string.Empty);
                    EndianWriteHelper.WriteNullTerminatedUtf8(meta, type.NameSpace ?? string.Empty);
                    EndianWriteHelper.WriteNullTerminatedUtf8(meta, type.AsmName ?? string.Empty);
                }
                else
                {
                    int[] deps = type.TypeDependencies ?? [];
                    EndianWriteHelper.WriteInt32(meta, deps.Length, bigEndian);
                    foreach (int dep in deps)
                    {
                        EndianWriteHelper.WriteInt32(meta, dep, bigEndian);
                    }
                }
            }
        }
    }

    private static byte[] BuildSimpleLegacyTextCab(
        SerializedFileFormatVersion format,
        string unityVersion,
        bool bigEndian,
        string text1,
        string text2)
    {
        bool includePathName = ParseVersionParts(unityVersion)[0] < 2017;
        bool useTypeIndex = format >= SerializedFileFormatVersion.RefactoredClassId;
        var tree = BuildTextAssetTypeTree(includePathName);
        byte[] obj1 = EncodeTextAsset("text_a", text1, bigEndian, includePathName, "Assets/a.txt");
        byte[] obj2 = EncodeTextAsset("text_b", text2, bigEndian, includePathName, "Assets/b.txt");

        return BuildHistoricalSerializedFile(
            format: format,
            bigEndian: bigEndian,
            unityVersion: unityVersion,
            targetPlatform: BuildTarget.StandaloneWindows64,
            enableTypeTree: true,
            bigIdEnabled: false,
            types: [new SyntheticTypeSpec((int)ClassIDType.TextAsset, Tree: tree)],
            objects:
            [
                new SyntheticObjectSpec(101L, useTypeIndex ? 0 : (int)ClassIDType.TextAsset, (int)ClassIDType.TextAsset, obj1),
                new SyntheticObjectSpec(102L, useTypeIndex ? 0 : (int)ClassIDType.TextAsset, (int)ClassIDType.TextAsset, obj2)
            ],
            scriptTypes: [],
            externals: [],
            refTypes: [],
            userInformation: string.Empty);
    }

    private static byte[] BuildLegacyBundleV1ToV4(
        string signature,
        uint version,
        string unityVersion,
        string unityRevision,
        IReadOnlyList<(string Path, byte[] Data)> entries)
    {
        // Build uncompressed payload: directory table + 16-byte aligned entries
        long dirTableSize = 4L;
        foreach (var (path, _) in entries)
        {
            dirTableSize += Encoding.UTF8.GetByteCount(path) + 1L + 8L;
        }
        long firstEntryOffset = AlignUp(dirTableSize, 16);

        var planned = new List<(string Path, uint Offset, uint Size)>(entries.Count);
        byte[] uncompressedPayload;
        using (var payloadMs = new MemoryStream())
        {
            EndianWriteHelper.WriteZeroBytes(payloadMs, firstEntryOffset);
            foreach (var (path, data) in entries)
            {
                EndianWriteHelper.WriteAlign(payloadMs, 16);
                uint offset = checked((uint)payloadMs.Position);
                payloadMs.Write(data);
                planned.Add((path, offset, checked((uint)data.Length)));
            }

            payloadMs.Position = 0;
            EndianWriteHelper.WriteInt32(payloadMs, planned.Count, bigEndian: true);
            foreach (var (path, offset, size) in planned)
            {
                EndianWriteHelper.WriteNullTerminatedUtf8(payloadMs, path);
                EndianWriteHelper.WriteUInt32(payloadMs, offset, bigEndian: true);
                EndianWriteHelper.WriteUInt32(payloadMs, size, bigEndian: true);
            }

            uncompressedPayload = payloadMs.ToArray();
        }

        byte[] blockPayload;
        if (signature == "UnityWeb")
        {
            using var src = new MemoryStream(uncompressedPayload, writable: false);
            using var dst = new MemoryStream();
            _ = SevenZipHelper.StreamCompressAlone(src, dst, uncompressedPayload.Length);
            blockPayload = dst.ToArray();
        }
        else
        {
            blockPayload = uncompressedPayload;
        }

        byte[] v4Hash = version >= 4u ? MD5.HashData(blockPayload) : [];
        uint v4Crc = version >= 4u ? SevenZip.CRC.CalculateDigest(blockPayload) : 0u;

        long rawHeaderLen =
            Encoding.UTF8.GetByteCount(signature) + 1L
            + 4L
            + Encoding.UTF8.GetByteCount(unityVersion) + 1L
            + Encoding.UTF8.GetByteCount(unityRevision) + 1L
            + (version >= 4u ? 20L : 0L)
            + 4L + 4L + 4L + 4L + 8L
            + (version >= 2u ? 4L : 0L)
            + (version >= 3u ? 4L : 0L);

        uint headerSize = checked((uint)AlignUp(rawHeaderLen, 4));
        uint completeFileSize = checked((uint)(headerSize + blockPayload.Length));

        using var outMs = new MemoryStream();
        EndianWriteHelper.WriteNullTerminatedUtf8(outMs, signature);
        EndianWriteHelper.WriteUInt32(outMs, version, bigEndian: true);
        EndianWriteHelper.WriteNullTerminatedUtf8(outMs, unityVersion);
        EndianWriteHelper.WriteNullTerminatedUtf8(outMs, unityRevision);
        if (version >= 4u)
        {
            outMs.Write(v4Hash);
            EndianWriteHelper.WriteUInt32(outMs, v4Crc, bigEndian: true);
        }
        EndianWriteHelper.WriteUInt32(outMs, completeFileSize, bigEndian: true); // minimumStreamedBytes
        EndianWriteHelper.WriteUInt32(outMs, headerSize, bigEndian: true);
        EndianWriteHelper.WriteUInt32(outMs, 1u, bigEndian: true); // numberOfLevelsToDownloadBeforeStreaming
        EndianWriteHelper.WriteInt32(outMs, 1, bigEndian: true); // levelCount
        EndianWriteHelper.WriteUInt32(outMs, checked((uint)blockPayload.Length), bigEndian: true);
        EndianWriteHelper.WriteUInt32(outMs, checked((uint)uncompressedPayload.Length), bigEndian: true);
        if (version >= 2u)
        {
            EndianWriteHelper.WriteUInt32(outMs, completeFileSize, bigEndian: true);
        }
        if (version >= 3u)
        {
            EndianWriteHelper.WriteUInt32(outMs, checked((uint)dirTableSize), bigEndian: true);
        }
        EndianWriteHelper.WriteZeroBytes(outMs, headerSize - outMs.Position);
        outMs.Write(blockPayload);
        return outMs.ToArray();
    }

    private static byte[] BuildUnityFsOrLegacyV6Bundle(
        string signature,
        uint version,
        string unityRevision,
        IReadOnlyList<(string Path, byte[] Data, uint Flags)> entries,
        byte trailingV6HeaderByte = 0)
    {
        byte[] payload;
        var nodes = new List<(long Offset, long Size, uint Flags, string Path)>(entries.Count);
        using (var dataMs = new MemoryStream())
        {
            foreach (var (path, data, flags) in entries)
            {
                long offset = dataMs.Position;
                dataMs.Write(data);
                nodes.Add((offset, data.LongLength, flags, path));
            }
            payload = dataMs.ToArray();
        }

        byte[] blocksInfo;
        using (var bi = new MemoryStream())
        {
            bi.Write(new byte[16]); // uncompressed data hash
            EndianWriteHelper.WriteInt32(bi, 1, bigEndian: true); // 1 uncompressed storage block
            EndianWriteHelper.WriteUInt32(bi, checked((uint)payload.Length), bigEndian: true);
            EndianWriteHelper.WriteUInt32(bi, checked((uint)payload.Length), bigEndian: true);
            EndianWriteHelper.WriteUInt16(bi, 0, bigEndian: true); // flags = None
            EndianWriteHelper.WriteInt32(bi, nodes.Count, bigEndian: true);
            foreach (var (offset, size, flags, path) in nodes)
            {
                EndianWriteHelper.WriteInt64(bi, offset, bigEndian: true);
                EndianWriteHelper.WriteInt64(bi, size, bigEndian: true);
                EndianWriteHelper.WriteUInt32(bi, flags, bigEndian: true);
                EndianWriteHelper.WriteNullTerminatedUtf8(bi, path);
            }
            blocksInfo = bi.ToArray();
        }

        using var headerMs = new MemoryStream();
        EndianWriteHelper.WriteNullTerminatedUtf8(headerMs, signature);
        EndianWriteHelper.WriteUInt32(headerMs, version, bigEndian: true);
        EndianWriteHelper.WriteNullTerminatedUtf8(headerMs, "5.x.x");
        EndianWriteHelper.WriteNullTerminatedUtf8(headerMs, unityRevision);
        long sizePos = headerMs.Position;
        EndianWriteHelper.WriteInt64(headerMs, 0L, bigEndian: true);
        EndianWriteHelper.WriteUInt32(headerMs, checked((uint)blocksInfo.Length), bigEndian: true);
        EndianWriteHelper.WriteUInt32(headerMs, checked((uint)blocksInfo.Length), bigEndian: true);
        EndianWriteHelper.WriteUInt32(headerMs, (uint)ArchiveFlags.BlocksAndDirectoryInfoCombined, bigEndian: true);
        if (signature != "UnityFS")
        {
            headerMs.WriteByte(trailingV6HeaderByte);
        }
        if (version >= 7u)
        {
            EndianWriteHelper.WriteAlign(headerMs, 16);
        }

        long totalSize = headerMs.Length + blocksInfo.Length + payload.Length;
        headerMs.Position = sizePos;
        EndianWriteHelper.WriteInt64(headerMs, totalSize, bigEndian: true);
        headerMs.Position = headerMs.Length;
        headerMs.Write(blocksInfo);
        headerMs.Write(payload);
        return headerMs.ToArray();
    }

    private static byte[] EncodeTextAsset(
        string name,
        string script,
        bool bigEndian,
        bool includePathName,
        string pathName = "")
    {
        return BuildObjectBytes(ms =>
        {
            EndianWriteHelper.WriteAlignedString(ms, name, bigEndian);
            EndianWriteHelper.WriteAlignedBytes(ms, Encoding.UTF8.GetBytes(script), bigEndian);
            if (includePathName)
            {
                EndianWriteHelper.WriteAlignedString(ms, pathName, bigEndian);
            }
        });
    }

    private static byte[] EncodeGameObject(
        IReadOnlyList<(int FileId, long PathId)> components,
        int layer,
        string name,
        ushort tag,
        bool isActive,
        bool bigEndian,
        bool pathId64,
        bool componentPair)
    {
        return BuildObjectBytes(ms =>
        {
            EndianWriteHelper.WriteInt32(ms, components.Count, bigEndian);
            foreach (var (fileId, pathId) in components)
            {
                if (componentPair)
                {
                    EndianWriteHelper.WriteInt32(ms, (int)ClassIDType.Transform, bigEndian);
                }
                WritePPtr(ms, fileId, pathId, pathId64, bigEndian);
            }
            EndianWriteHelper.WriteInt32(ms, layer, bigEndian);
            EndianWriteHelper.WriteAlignedString(ms, name, bigEndian);
            EndianWriteHelper.WriteUInt16(ms, tag, bigEndian);
            ms.WriteByte(isActive ? (byte)1 : (byte)0);
        });
    }

    private static byte[] EncodeTransform(
        int goFileId,
        long goPathId,
        Quaternion rotation,
        Vector3 position,
        Vector3 scale,
        IReadOnlyList<(int FileId, long PathId)> children,
        (int FileId, long PathId) father,
        bool bigEndian,
        bool pathId64)
    {
        return BuildObjectBytes(ms =>
        {
            WritePPtr(ms, goFileId, goPathId, pathId64, bigEndian);
            WriteQuaternion(ms, rotation, bigEndian);
            WriteVector3(ms, position, bigEndian);
            WriteVector3(ms, scale, bigEndian);
            EndianWriteHelper.WriteInt32(ms, children.Count, bigEndian);
            foreach (var (fileId, pathId) in children)
            {
                WritePPtr(ms, fileId, pathId, pathId64, bigEndian);
            }
            WritePPtr(ms, father.FileId, father.PathId, pathId64, bigEndian);
        });
    }

    private static byte[] BuildLegacyPre5AudioClipBinary(
        string name,
        int format,
        FMODSoundType soundType,
        bool is3D,
        bool useHardware,
        int streamMode,
        byte[]? inlineAudioBytes,
        uint? externalOffset,
        int? externalSize)
    {
        return BuildObjectBytes(ms =>
        {
            EndianWriteHelper.WriteAlignedString(ms, name, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, format, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, (int)soundType, bigEndian: false);
            ms.WriteByte(is3D ? (byte)1 : (byte)0);
            ms.WriteByte(useHardware ? (byte)1 : (byte)0);
            EndianWriteHelper.WriteAlign4(ms);
            EndianWriteHelper.WriteInt32(ms, streamMode, bigEndian: false);

            if (inlineAudioBytes != null)
            {
                EndianWriteHelper.WriteInt32(ms, inlineAudioBytes.Length, bigEndian: false);
                ms.Write(inlineAudioBytes);
                EndianWriteHelper.WriteAlign4(ms);
            }
            else
            {
                EndianWriteHelper.WriteInt32(ms, externalSize!.Value, bigEndian: false);
                EndianWriteHelper.WriteUInt32(ms, externalOffset!.Value, bigEndian: false);
            }
        });
    }

    private static int ReadLegacyAudioStreamField(SerializedFile sf, ObjectInfo info)
    {
        var reader = new ObjectReader(sf.reader, sf, info);
        reader.Reset();
        _ = reader.ReadAlignedString();
        _ = reader.ReadInt32();
        _ = reader.ReadInt32();
        _ = reader.ReadBoolean();
        _ = reader.ReadBoolean();
        reader.AlignStream();
        return reader.ReadInt32();
    }

    private static byte[] BuildPcm16Wav(int sampleRate, short channels, int frameCount)
    {
        int dataBytes = frameCount * channels * 2;
        using var ms = new MemoryStream(44 + dataBytes);
        ms.Write("RIFF"u8);
        EndianWriteHelper.WriteUInt32(ms, checked((uint)(36 + dataBytes)), bigEndian: false);
        ms.Write("WAVE"u8);
        ms.Write("fmt "u8);
        EndianWriteHelper.WriteUInt32(ms, 16u, bigEndian: false);
        EndianWriteHelper.WriteUInt16(ms, 1, bigEndian: false); // PCM
        EndianWriteHelper.WriteUInt16(ms, (ushort)channels, bigEndian: false);
        EndianWriteHelper.WriteUInt32(ms, checked((uint)sampleRate), bigEndian: false);
        EndianWriteHelper.WriteUInt32(ms, checked((uint)(sampleRate * channels * 2)), bigEndian: false);
        EndianWriteHelper.WriteUInt16(ms, (ushort)(channels * 2), bigEndian: false);
        EndianWriteHelper.WriteUInt16(ms, 16, bigEndian: false);
        ms.Write("data"u8);
        EndianWriteHelper.WriteUInt32(ms, checked((uint)dataBytes), bigEndian: false);
        for (int i = 0; i < frameCount * channels; i++)
        {
            short sample = (short)((i * 137) % 10000);
            EndianWriteHelper.WriteInt16(ms, sample, bigEndian: false);
        }
        return ms.ToArray();
    }

    private static byte[] BuildTexture2DPre52Binary(
        string name,
        int width,
        int height,
        TextureFormat format,
        bool mipMap,
        byte[] inlinePixels)
    {
        return BuildObjectBytes(ms =>
        {
            EndianWriteHelper.WriteAlignedString(ms, name, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, width, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, height, bigEndian: false);
            EndianWriteHelper.WriteUInt32(ms, checked((uint)inlinePixels.Length), bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, (int)format, bigEndian: false);
            ms.WriteByte(mipMap ? (byte)1 : (byte)0);
            ms.WriteByte(1); // m_IsReadable
            ms.WriteByte(1); // m_ReadAllowed
            EndianWriteHelper.WriteAlign4(ms);
            EndianWriteHelper.WriteInt32(ms, 1, bigEndian: false); // m_ImageCount
            EndianWriteHelper.WriteInt32(ms, 2, bigEndian: false); // m_TextureDimension
            // GLTextureSettings (< 2017: 4 fields)
            EndianWriteHelper.WriteInt32(ms, 1, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, 1, bigEndian: false);
            EndianWriteHelper.WriteSingle(ms, 0f, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_LightmapFormat
            EndianWriteHelper.WriteInt32(ms, 1, bigEndian: false); // m_ColorSpace
            EndianWriteHelper.WriteInt32(ms, inlinePixels.Length, bigEndian: false);
            ms.Write(inlinePixels);
        });
    }

    private static byte[] BuildTexture2D56Binary(
        string name,
        int width,
        int height,
        TextureFormat format,
        int mipCount,
        byte[] inlinePixels,
        uint streamOffset,
        uint streamSize,
        string streamPath)
    {
        return BuildObjectBytes(ms =>
        {
            EndianWriteHelper.WriteAlignedString(ms, name, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, width, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, height, bigEndian: false);
            EndianWriteHelper.WriteUInt32(ms, streamSize > 0 ? streamSize : checked((uint)inlinePixels.Length), bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, (int)format, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, mipCount, bigEndian: false);
            ms.WriteByte(1); // m_IsReadable
            EndianWriteHelper.WriteAlign4(ms);
            EndianWriteHelper.WriteInt32(ms, 1, bigEndian: false); // m_ImageCount
            EndianWriteHelper.WriteInt32(ms, 2, bigEndian: false); // m_TextureDimension
            EndianWriteHelper.WriteInt32(ms, 1, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, 1, bigEndian: false);
            EndianWriteHelper.WriteSingle(ms, 0f, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_LightmapFormat
            EndianWriteHelper.WriteInt32(ms, 1, bigEndian: false); // m_ColorSpace
            EndianWriteHelper.WriteInt32(ms, inlinePixels.Length, bigEndian: false);
            if (inlinePixels.Length > 0)
            {
                ms.Write(inlinePixels);
                EndianWriteHelper.WriteAlign4(ms);
            }
            EndianWriteHelper.WriteUInt32(ms, streamOffset, bigEndian: false);
            EndianWriteHelper.WriteUInt32(ms, streamSize, bigEndian: false);
            EndianWriteHelper.WriteAlignedString(ms, streamPath, bigEndian: false);
        });
    }

    private static byte[] BuildTexture2D2020WithPlatformBlobBinary(
        string name,
        int width,
        int height,
        TextureFormat format,
        int mipCount,
        byte[] platformBlob,
        byte[] inlinePixels)
    {
        return BuildObjectBytes(ms =>
        {
            EndianWriteHelper.WriteAlignedString(ms, name, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, 4, bigEndian: false); // m_ForcedFallbackFormat
            ms.WriteByte(0); // m_DownscaleFallback
            ms.WriteByte(0); // m_IsAlphaChannelOptional
            EndianWriteHelper.WriteAlign4(ms);
            EndianWriteHelper.WriteInt32(ms, width, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, height, bigEndian: false);
            EndianWriteHelper.WriteUInt32(ms, checked((uint)inlinePixels.Length), bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_MipsStripped
            EndianWriteHelper.WriteInt32(ms, (int)format, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, mipCount, bigEndian: false);
            ms.WriteByte(1); // m_IsReadable
            ms.WriteByte(0); // m_IsPreProcessed
            ms.WriteByte(0); // m_IgnoreMasterTextureLimit
            ms.WriteByte(0); // m_StreamingMipmaps
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_StreamingMipmapsPriority
            EndianWriteHelper.WriteInt32(ms, 1, bigEndian: false); // m_ImageCount
            EndianWriteHelper.WriteInt32(ms, 2, bigEndian: false); // m_TextureDimension
            // GLTextureSettings (2017+: 6 fields)
            EndianWriteHelper.WriteInt32(ms, 1, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, 1, bigEndian: false);
            EndianWriteHelper.WriteSingle(ms, 0f, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_LightmapFormat
            EndianWriteHelper.WriteInt32(ms, 1, bigEndian: false); // m_ColorSpace
            EndianWriteHelper.WriteAlignedBytes(ms, platformBlob, bigEndian: false);
            EndianWriteHelper.WriteAlignedBytes(ms, inlinePixels, bigEndian: false);
            EndianWriteHelper.WriteUInt64(ms, 0UL, bigEndian: false);
            EndianWriteHelper.WriteUInt32(ms, 0u, bigEndian: false);
            EndianWriteHelper.WriteAlignedString(ms, string.Empty, bigEndian: false);
        });
    }

    private static byte[] BuildMaterial45Binary(
        string name,
        int shaderFileId,
        int shaderPathId,
        IReadOnlyList<string> shaderKeywords,
        int customRenderQueue,
        string texKey,
        int texFileId,
        int texPathId,
        string floatKey,
        float floatVal,
        string colorKey,
        Color colorVal)
    {
        return BuildObjectBytes(ms =>
        {
            EndianWriteHelper.WriteAlignedString(ms, name, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, shaderFileId, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, shaderPathId, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, shaderKeywords.Count, bigEndian: false);
            foreach (string kw in shaderKeywords)
            {
                EndianWriteHelper.WriteAlignedString(ms, kw, bigEndian: false);
            }
            EndianWriteHelper.WriteInt32(ms, customRenderQueue, bigEndian: false);
            // m_SavedProperties: m_TexEnvs, m_Floats, m_Colors
            EndianWriteHelper.WriteInt32(ms, 1, bigEndian: false);
            EndianWriteHelper.WriteAlignedString(ms, texKey, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, texFileId, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, texPathId, bigEndian: false);
            EndianWriteHelper.WriteSingle(ms, 1f, bigEndian: false);
            EndianWriteHelper.WriteSingle(ms, 1f, bigEndian: false);
            EndianWriteHelper.WriteSingle(ms, 0f, bigEndian: false);
            EndianWriteHelper.WriteSingle(ms, 0f, bigEndian: false);

            EndianWriteHelper.WriteInt32(ms, 1, bigEndian: false);
            EndianWriteHelper.WriteAlignedString(ms, floatKey, bigEndian: false);
            EndianWriteHelper.WriteSingle(ms, floatVal, bigEndian: false);

            EndianWriteHelper.WriteInt32(ms, 1, bigEndian: false);
            EndianWriteHelper.WriteAlignedString(ms, colorKey, bigEndian: false);
            EndianWriteHelper.WriteSingle(ms, colorVal.R, bigEndian: false);
            EndianWriteHelper.WriteSingle(ms, colorVal.G, bigEndian: false);
            EndianWriteHelper.WriteSingle(ms, colorVal.B, bigEndian: false);
            EndianWriteHelper.WriteSingle(ms, colorVal.A, bigEndian: false);
        });
    }

    private static byte[] BuildMaterial35Binary(
        string name,
        int shaderFileId,
        int shaderPathId,
        string texKey,
        int texFileId,
        int texPathId,
        string floatKey,
        float floatVal,
        string colorKey,
        Color colorVal)
    {
        return BuildObjectBytes(ms =>
        {
            EndianWriteHelper.WriteAlignedString(ms, name, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, shaderFileId, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, shaderPathId, bigEndian: false);
            // No keywords, no customRenderQueue on Unity 3.5
            EndianWriteHelper.WriteInt32(ms, 1, bigEndian: false);
            EndianWriteHelper.WriteAlignedString(ms, texKey, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, texFileId, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, texPathId, bigEndian: false);
            EndianWriteHelper.WriteSingle(ms, 1f, bigEndian: false);
            EndianWriteHelper.WriteSingle(ms, 1f, bigEndian: false);
            EndianWriteHelper.WriteSingle(ms, 0f, bigEndian: false);
            EndianWriteHelper.WriteSingle(ms, 0f, bigEndian: false);

            EndianWriteHelper.WriteInt32(ms, 1, bigEndian: false);
            EndianWriteHelper.WriteAlignedString(ms, floatKey, bigEndian: false);
            EndianWriteHelper.WriteSingle(ms, floatVal, bigEndian: false);

            EndianWriteHelper.WriteInt32(ms, 1, bigEndian: false);
            EndianWriteHelper.WriteAlignedString(ms, colorKey, bigEndian: false);
            EndianWriteHelper.WriteSingle(ms, colorVal.R, bigEndian: false);
            EndianWriteHelper.WriteSingle(ms, colorVal.G, bigEndian: false);
            EndianWriteHelper.WriteSingle(ms, colorVal.B, bigEndian: false);
            EndianWriteHelper.WriteSingle(ms, colorVal.A, bigEndian: false);
        });
    }

    private static byte[] BuildAnimationClip45Binary(
        string clipName,
        AnimationType animationType,
        float sampleRate,
        string compressedRotationPath,
        int pptrMappingPathId32,
        int eventObjectRefPathId32)
    {
        return BuildObjectBytes(ms =>
        {
            EndianWriteHelper.WriteAlignedString(ms, clipName, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, (int)animationType, bigEndian: false);
            ms.WriteByte(1); // m_Compressed = true
            ms.WriteByte(1); // m_UseHighQualityCurve = true
            EndianWriteHelper.WriteAlign4(ms);

            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_RotationCurves
            // 1 CompressedAnimationCurve
            EndianWriteHelper.WriteInt32(ms, 1, bigEndian: false);
            EndianWriteHelper.WriteAlignedString(ms, compressedRotationPath, bigEndian: false);
            // m_Times: PackedIntVector (2 items, 8-bit)
            EndianWriteHelper.WriteUInt32(ms, 2u, bigEndian: false);
            EndianWriteHelper.WriteAlignedBytes(ms, [0x00, 0x64], bigEndian: false);
            ms.WriteByte(8);
            EndianWriteHelper.WriteAlign4(ms);
            // m_Values: PackedQuatVector (2 items = 8 bytes)
            EndianWriteHelper.WriteUInt32(ms, 2u, bigEndian: false);
            EndianWriteHelper.WriteAlignedBytes(ms, new byte[8], bigEndian: false);
            // m_Slopes: PackedFloatVector (empty)
            WriteEmptyPackedFloatVector(ms);
            EndianWriteHelper.WriteInt32(ms, 2, bigEndian: false); // m_PreInfinity
            EndianWriteHelper.WriteInt32(ms, 2, bigEndian: false); // m_PostInfinity

            // No m_EulerCurves on < 5.3
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_PositionCurves
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_ScaleCurves
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_FloatCurves
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_PPtrCurves
            EndianWriteHelper.WriteSingle(ms, sampleRate, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_WrapMode
            WriteAabb(ms, Vector3.Zero, Vector3.One); // m_Bounds

            // m_MuscleClipSize + m_MuscleClip (Unity 4.5 layout)
            EndianWriteHelper.WriteUInt32(ms, 0u, bigEndian: false);
            WriteHumanPose(ms, vec4XForm: true, hasTDof: false);
            WriteXForm(ms, vec4: true); // m_StartX
            WriteXForm(ms, vec4: true); // m_LeftFootStartX
            WriteXForm(ms, vec4: true); // m_RightFootStartX
            WriteXForm(ms, vec4: true); // m_MotionStartX (< 5.0)
            WriteXForm(ms, vec4: true); // m_MotionStopX (< 5.0)
            WriteVector4Zeros(ms); // m_AverageSpeed (Vector4 on < 5.4)
            WriteEmptyClip(ms, sampleRate);
            EndianWriteHelper.WriteSingle(ms, 0f, bigEndian: false); // m_StartTime
            EndianWriteHelper.WriteSingle(ms, 1f, bigEndian: false); // m_StopTime
            EndianWriteHelper.WriteSingle(ms, 0f, bigEndian: false); // m_OrientationOffsetY
            EndianWriteHelper.WriteSingle(ms, 0f, bigEndian: false); // m_Level
            EndianWriteHelper.WriteSingle(ms, 0f, bigEndian: false); // m_CycleOffset
            EndianWriteHelper.WriteSingle(ms, 0f, bigEndian: false); // m_AverageAngularSpeed
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_IndexArray
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_ValueArrayDelta
            // 10 bools on 4.5 (m_LoopTime present, no m_StartAtOrigin) + 2 pad bytes
            ms.Write(new byte[10]);
            EndianWriteHelper.WriteAlign4(ms);

            // m_ClipBindingConstant with 1 32-bit PPtr mapping
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // genericBindings
            EndianWriteHelper.WriteInt32(ms, 1, bigEndian: false); // pptrCurveMapping
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, pptrMappingPathId32, bigEndian: false);

            // 1 AnimationEvent with 32-bit PPtr
            EndianWriteHelper.WriteInt32(ms, 1, bigEndian: false);
            EndianWriteHelper.WriteSingle(ms, 0.5f, bigEndian: false);
            EndianWriteHelper.WriteAlignedString(ms, "OnStep", bigEndian: false);
            EndianWriteHelper.WriteAlignedString(ms, string.Empty, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, eventObjectRefPathId32, bigEndian: false);
            EndianWriteHelper.WriteSingle(ms, 1f, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, 2, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false);
        });
    }

    private static byte[] BuildAnimationClip55Binary(string clipName, float sampleRate)
    {
        return BuildObjectBytes(ms =>
        {
            EndianWriteHelper.WriteAlignedString(ms, clipName, bigEndian: false);
            ms.WriteByte(0); // m_Legacy
            ms.WriteByte(0); // m_Compressed
            ms.WriteByte(1); // m_UseHighQualityCurve
            EndianWriteHelper.WriteAlign4(ms);

            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_RotationCurves
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_CompressedRotationCurves
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_EulerCurves
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_PositionCurves
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_ScaleCurves
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_FloatCurves
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_PPtrCurves
            EndianWriteHelper.WriteSingle(ms, sampleRate, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_WrapMode
            WriteAabb(ms, Vector3.Zero, Vector3.One);

            EndianWriteHelper.WriteUInt32(ms, 0u, bigEndian: false); // m_MuscleClipSize
            WriteHumanPose(ms, vec4XForm: false, hasTDof: true);
            WriteXForm(ms, vec4: false); // m_StartX
            WriteXForm(ms, vec4: false); // m_StopX (5.5+)
            WriteXForm(ms, vec4: false); // m_LeftFootStartX
            WriteXForm(ms, vec4: false); // m_RightFootStartX
            WriteVector3(ms, Vector3.Zero, bigEndian: false); // m_AverageSpeed (Vector3 on 5.4+)
            WriteEmptyClip(ms, sampleRate);
            EndianWriteHelper.WriteSingle(ms, 0f, bigEndian: false); // m_StartTime
            EndianWriteHelper.WriteSingle(ms, 0f, bigEndian: false); // m_StopTime
            EndianWriteHelper.WriteSingle(ms, 0f, bigEndian: false); // m_OrientationOffsetY
            EndianWriteHelper.WriteSingle(ms, 0f, bigEndian: false); // m_Level
            EndianWriteHelper.WriteSingle(ms, 0f, bigEndian: false); // m_CycleOffset
            EndianWriteHelper.WriteSingle(ms, 0f, bigEndian: false); // m_AverageAngularSpeed
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_IndexArray
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_ValueArrayDelta
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_ValueArrayReferencePose (5.3+)
            // 11 bools on 5.5 (includes m_StartAtOrigin) + 1 pad byte
            ms.Write(new byte[11]);
            EndianWriteHelper.WriteAlign4(ms);

            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // genericBindings
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // pptrCurveMapping
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_Events
        });
    }

    private static byte[] WrapSingleMeshCab(SerializedFileFormatVersion format, string unityVersion, byte[] meshBytes)
    {
        bool useTypeIndex = format >= SerializedFileFormatVersion.RefactoredClassId;
        SyntheticTypeSpec[] types = format >= SerializedFileFormatVersion.HasTypeTreeHashes
            ? [new SyntheticTypeSpec((int)ClassIDType.Mesh)]
            : [];

        return BuildHistoricalSerializedFile(
            format: format,
            bigEndian: false,
            unityVersion: unityVersion,
            targetPlatform: BuildTarget.StandaloneWindows64,
            enableTypeTree: false,
            bigIdEnabled: false,
            types: types,
            objects: [new SyntheticObjectSpec(101L, useTypeIndex ? 0 : (int)ClassIDType.Mesh, (int)ClassIDType.Mesh, meshBytes)],
            scriptTypes: [],
            externals: [],
            refTypes: [],
            userInformation: string.Empty);
    }

    private static byte[] BuildLegacyMeshBinary(
        string unityVersion,
        SerializedFileFormatVersion format,
        bool withSkin,
        bool withBlendShapeV41,
        bool withUv4)
    {
        var profile = new UnityFormatProfile(format, ParseVersionParts(unityVersion), BuildTarget.StandaloneWindows64, isBigEndian: false);

        return BuildObjectBytes(ms =>
        {
            EndianWriteHelper.WriteAlignedString(ms, "LegacyMesh", bigEndian: false);

            // 1 SubMesh (3 indices, 3 vertices)
            EndianWriteHelper.WriteInt32(ms, 1, bigEndian: false);
            EndianWriteHelper.WriteUInt32(ms, 0u, bigEndian: false); // firstByte
            EndianWriteHelper.WriteUInt32(ms, 3u, bigEndian: false); // indexCount
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false);   // topology = Triangles
            if (profile.HasMeshSubMeshTriangleCount)
            {
                EndianWriteHelper.WriteUInt32(ms, 1u, bigEndian: false);
            }
            if (profile.HasMeshSubMeshBaseVertex)
            {
                EndianWriteHelper.WriteUInt32(ms, 0u, bigEndian: false);
            }
            EndianWriteHelper.WriteUInt32(ms, 0u, bigEndian: false); // firstVertex
            EndianWriteHelper.WriteUInt32(ms, 3u, bigEndian: false); // vertexCount
            WriteAabb(ms, Vector3.Zero, Vector3.One);

            // m_Shapes (4.1+)
            if (profile.HasMeshBlendShapes)
            {
                if (profile.HasMeshBlendShapesV43)
                {
                    EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // vertices
                    EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // shapes
                    EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // channels
                    EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // fullWeights
                }
                else
                {
                    if (withBlendShapeV41)
                    {
                        EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_Shapes
                        EndianWriteHelper.WriteAlign4(ms);
                        EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_ShapeVertices
                    }
                    else
                    {
                        EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false);
                        EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false);
                    }
                }
            }

            // m_BindPose, m_BoneNameHashes, m_RootBoneNameHash (4.3+)
            if (profile.HasMeshBindPoseHashes)
            {
                WriteBindPoseSection(ms, withSkin);
            }

            // Compression & flags
            ms.WriteByte(0); // m_MeshCompression
            if (profile.Major >= 4)
            {
                if (profile.HasMeshStreamCompression)
                {
                    ms.WriteByte(0); // m_StreamCompression
                }
                ms.WriteByte(1); // m_IsReadable
                ms.WriteByte(1); // m_KeepVertices
                ms.WriteByte(1); // m_KeepIndices
            }
            EndianWriteHelper.WriteAlign4(ms);

            // m_IndexFormat (2017.3+)
            if (profile.HasMeshIndexFormat)
            {
                EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // 16-bit
            }

            // m_IndexBuffer (3 uint16 indices = 6 bytes + 2 pad)
            EndianWriteHelper.WriteInt32(ms, 6, bigEndian: false);
            EndianWriteHelper.WriteUInt16(ms, 0, bigEndian: false);
            EndianWriteHelper.WriteUInt16(ms, 1, bigEndian: false);
            EndianWriteHelper.WriteUInt16(ms, 2, bigEndian: false);
            EndianWriteHelper.WriteAlign4(ms);

            // Top-level m_Skin (< 2018.2)
            if (profile.HasMeshTopLevelSkin)
            {
                if (withSkin)
                {
                    EndianWriteHelper.WriteInt32(ms, 3, bigEndian: false);
                    for (int v = 0; v < 3; v++)
                    {
                        EndianWriteHelper.WriteSingle(ms, 1f, bigEndian: false);
                        EndianWriteHelper.WriteSingle(ms, 0f, bigEndian: false);
                        EndianWriteHelper.WriteSingle(ms, 0f, bigEndian: false);
                        EndianWriteHelper.WriteSingle(ms, 0f, bigEndian: false);
                        EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false);
                        EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false);
                        EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false);
                        EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false);
                    }
                }
                else
                {
                    EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false);
                }
            }

            // Legacy m_BindPose (3.5..4.2)
            if (!profile.HasMeshBindPoseHashes)
            {
                EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false);
            }

            // m_VertexData (3 vertices: Pos 12B + Norm 12B + UV0 8B [+ UV4 8B on 2018.1])
            bool is14Channel = profile.MeshChannelSchema == MeshChannelSchema.Channels14_2018Plus;
            int channelCount = profile.MeshChannelSchema switch
            {
                MeshChannelSchema.Channels6_4x => 6,
                MeshChannelSchema.Channels8_5xTo2017 => 8,
                _ => 14
            };
            uint stride = (uint)(12 + 12 + 8 + (is14Channel && withUv4 ? 8 : 0));
            uint mask = is14Channel
                ? (1u << 0) | (1u << 1) | (1u << 4) | (withUv4 ? (1u << 8) : 0u)
                : (1u << 0) | (1u << 1) | (1u << 3);

            if (profile.HasMeshCurrentChannels)
            {
                EndianWriteHelper.WriteUInt32(ms, mask, bigEndian: false);
            }
            EndianWriteHelper.WriteUInt32(ms, 3u, bigEndian: false); // m_VertexCount

            if (profile.Major >= 4)
            {
                EndianWriteHelper.WriteInt32(ms, channelCount, bigEndian: false);
                for (int c = 0; c < channelCount; c++)
                {
                    if (c == 0) ms.Write([0, 0, 0, 3]);           // Pos: stream 0, off 0, Float, dim 3
                    else if (c == 1) ms.Write([0, 12, 0, 3]);     // Norm: stream 0, off 12, Float, dim 3
                    else if ((is14Channel && c == 4) || (!is14Channel && c == 3))
                        ms.Write([0, 24, 0, 2]);                  // UV0: stream 0, off 24, Float, dim 2
                    else if (is14Channel && withUv4 && c == 8)
                        ms.Write([0, 32, 0, 2]);                  // UV4: stream 0, off 32, Float, dim 2
                    else
                        ms.Write([0, 0, 0, 0]);
                }
            }

            if (profile.HasMeshStreams)
            {
                if (profile.Major < 4)
                {
                    // 4 fixed 16B StreamInfo slots (Unity 3.5)
                    EndianWriteHelper.WriteUInt32(ms, mask, bigEndian: false);
                    EndianWriteHelper.WriteUInt32(ms, 0u, bigEndian: false);
                    EndianWriteHelper.WriteUInt32(ms, stride, bigEndian: false);
                    EndianWriteHelper.WriteUInt32(ms, 4u, bigEndian: false);
                    EndianWriteHelper.WriteZeroBytes(ms, 3 * 16);
                }
                else
                {
                    EndianWriteHelper.WriteInt32(ms, 1, bigEndian: false);
                    EndianWriteHelper.WriteUInt32(ms, mask, bigEndian: false);
                    EndianWriteHelper.WriteUInt32(ms, 0u, bigEndian: false);
                    ms.WriteByte(checked((byte)stride));
                    ms.WriteByte(0);
                    EndianWriteHelper.WriteUInt16(ms, 0, bigEndian: false);
                }
            }

            // Vertex buffer bytes
            byte[] vb = new byte[checked((int)(3u * stride))];
            EndianWriteHelper.WriteAlignedBytes(ms, vb, bigEndian: false);

            // m_CompressedMesh (version-aware)
            WriteEmptyCompressedMesh(ms, isPre5: profile.Major < 5, hasPre35OmitColor: false);

            // m_LocalAABB + m_MeshUsageFlags
            WriteAabb(ms, Vector3.Zero, Vector3.One);
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false);

            if (profile.HasMeshBakedCollision)
            {
                EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_BakedConvexCollisionMesh
                EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_BakedTriangleCollisionMesh
            }
        });
    }

    private static byte[] BuildMesh34Binary(string name)
    {
        return BuildObjectBytes(ms =>
        {
            EndianWriteHelper.WriteAlignedString(ms, name, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, 1, bigEndian: false); // m_Use16BitIndices
            // 1 SubMesh (48B with triangleCount)
            EndianWriteHelper.WriteInt32(ms, 1, bigEndian: false);
            EndianWriteHelper.WriteUInt32(ms, 0u, bigEndian: false);
            EndianWriteHelper.WriteUInt32(ms, 3u, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false);
            EndianWriteHelper.WriteUInt32(ms, 1u, bigEndian: false);
            EndianWriteHelper.WriteUInt32(ms, 0u, bigEndian: false);
            EndianWriteHelper.WriteUInt32(ms, 3u, bigEndian: false);
            WriteAabb(ms, Vector3.Zero, Vector3.One);

            ms.WriteByte(0); // m_MeshCompression
            EndianWriteHelper.WriteAlign4(ms);
            EndianWriteHelper.WriteInt32(ms, 6, bigEndian: false);
            EndianWriteHelper.WriteUInt16(ms, 0, bigEndian: false);
            EndianWriteHelper.WriteUInt16(ms, 1, bigEndian: false);
            EndianWriteHelper.WriteUInt16(ms, 2, bigEndian: false);
            EndianWriteHelper.WriteAlign4(ms);

            // Legacy pre-3.5 vertex arrays
            EndianWriteHelper.WriteInt32(ms, 3, bigEndian: false);
            EndianWriteHelper.WriteZeroBytes(ms, 3 * 12); // m_Vertices
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_Skin
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_BindPose
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_UV0
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_UV1
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_Tangents
            EndianWriteHelper.WriteInt32(ms, 3, bigEndian: false);
            EndianWriteHelper.WriteZeroBytes(ms, 3 * 12); // m_Normals

            WriteEmptyCompressedMesh(ms, isPre5: true, hasPre35OmitColor: true);
            WriteAabb(ms, Vector3.Zero, Vector3.One);
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_Colors
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_CollisionTriangles
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_CollisionVertexCount
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_MeshUsageFlags
        });
    }

    private static MeshReplacementSpec CreateTriangleMeshSpec(
        bool withNormals,
        bool withUv0,
        bool withSkin = false,
        bool withUv4 = false,
        BlendShapeReplacementSpec[]? blendShapes = null,
        bool? writeToStreamedResS = null)
    {
        Matrix4x4[] bindPoses = withSkin
            ? [Matrix4x4.Translate(new Vector3(0f, 1f, 0f)), Matrix4x4.Translate(new Vector3(0f, -1f, 0f))]
            : [];
        string[] bonePaths = withSkin ? ["RootBone", "TipBone"] : [];
        float[]? weights = withSkin
            ? [0.75f, 0.25f, 0f, 0f, 0.5f, 0.5f, 0f, 0f, 0.25f, 0.75f, 0f, 0f]
            : null;
        uint[]? boneIndices = withSkin
            ? [0u, 1u, 0u, 0u, 0u, 1u, 0u, 0u, 0u, 1u, 0u, 0u]
            : null;

        return new MeshReplacementSpec
        {
            Name = "EditedLegacyMesh",
            VertexCount = 3,
            Positions = [0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f],
            Normals = withNormals ? [0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f] : null,
            UV0 = withUv0 ? [0f, 0f, 1f, 0f, 0f, 1f] : null,
            UV4 = withUv4 ? [0.25f, 0.25f, 0.75f, 0.25f, 0.25f, 0.75f] : null,
            BlendShapes = blendShapes ?? [],
            BindPoses = bindPoses,
            BonePaths = bonePaths,
            RootBonePath = withSkin ? "RootBone" : null,
            InfluencesPerVertex = 4,
            BoneWeights = weights,
            BoneIndices = boneIndices,
            Indices = [0u, 1u, 2u],
            SubMeshes = [new SubMeshReplacementSpec(0u, 3u, 0u, 3u, new Vector3(0.5f, 0.5f, 0f), new Vector3(0.5f, 0.5f, 0f))],
            LocalAabbCenter = new Vector3(0.5f, 0.5f, 0f),
            LocalAabbExtent = new Vector3(0.5f, 0.5f, 0f),
            WriteToStreamedResS = writeToStreamedResS
        };
    }

    private static void WriteBindPoseSection(Stream ms, bool withSkin)
    {
        if (!withSkin)
        {
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false);
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false);
            EndianWriteHelper.WriteUInt32(ms, 0u, bigEndian: false);
            return;
        }

        Matrix4x4[] poses = [Matrix4x4.Translate(new Vector3(0f, 1f, 0f)), Matrix4x4.Translate(new Vector3(0f, -1f, 0f))];
        EndianWriteHelper.WriteInt32(ms, poses.Length, bigEndian: false);
        foreach (var pose in poses)
        {
            for (int r = 0; r < 4; r++)
            {
                for (int c = 0; c < 4; c++)
                {
                    EndianWriteHelper.WriteSingle(ms, pose[r, c], bigEndian: false);
                }
            }
        }

        uint h0 = MeshPayloadBuilder.UnityHash("RootBone");
        uint h1 = MeshPayloadBuilder.UnityHash("TipBone");
        EndianWriteHelper.WriteInt32(ms, 2, bigEndian: false);
        EndianWriteHelper.WriteUInt32(ms, h0, bigEndian: false);
        EndianWriteHelper.WriteUInt32(ms, h1, bigEndian: false);
        EndianWriteHelper.WriteUInt32(ms, h0, bigEndian: false);
    }

    private static void WriteEmptyCompressedMesh(Stream ms, bool isPre5, bool hasPre35OmitColor)
    {
        WriteEmptyPackedFloatVector(ms); // m_Vertices
        WriteEmptyPackedFloatVector(ms); // m_UV
        if (isPre5)
        {
            WriteEmptyPackedFloatVector(ms); // m_BindPoses
        }
        WriteEmptyPackedFloatVector(ms); // m_Normals
        WriteEmptyPackedFloatVector(ms); // m_Tangents
        WriteEmptyPackedIntVector(ms);   // m_Weights
        WriteEmptyPackedIntVector(ms);   // m_NormalSigns
        WriteEmptyPackedIntVector(ms);   // m_TangentSigns
        if (!isPre5)
        {
            WriteEmptyPackedFloatVector(ms); // m_FloatColors
        }
        WriteEmptyPackedIntVector(ms);   // m_BoneIndices
        WriteEmptyPackedIntVector(ms);   // m_Triangles
        if (!hasPre35OmitColor)
        {
            if (isPre5)
            {
                WriteEmptyPackedIntVector(ms); // m_Colors
            }
            else
            {
                EndianWriteHelper.WriteUInt32(ms, 0u, bigEndian: false); // m_UVInfo
            }
        }
    }

    private static void WriteEmptyPackedFloatVector(Stream ms)
    {
        EndianWriteHelper.WriteUInt32(ms, 0u, bigEndian: false);
        EndianWriteHelper.WriteSingle(ms, 0f, bigEndian: false);
        EndianWriteHelper.WriteSingle(ms, 0f, bigEndian: false);
        EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false);
        ms.WriteByte(0);
        EndianWriteHelper.WriteAlign4(ms);
    }

    private static void WriteEmptyPackedIntVector(Stream ms)
    {
        EndianWriteHelper.WriteUInt32(ms, 0u, bigEndian: false);
        EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false);
        ms.WriteByte(0);
        EndianWriteHelper.WriteAlign4(ms);
    }

    private static void WriteHumanPose(Stream ms, bool vec4XForm, bool hasTDof)
    {
        WriteXForm(ms, vec4XForm); // m_RootX
        if (vec4XForm) WriteVector4Zeros(ms);
        else WriteVector3(ms, Vector3.Zero, bigEndian: false); // m_LookAtPosition
        WriteVector4Zeros(ms); // m_LookAtWeight
        EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_GoalArray
        WriteHandPose(ms, vec4XForm); // m_LeftHandPose
        WriteHandPose(ms, vec4XForm); // m_RightHandPose
        EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_DoFArray
        if (hasTDof)
        {
            EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_TDoFArray
        }
    }

    private static void WriteHandPose(Stream ms, bool vec4XForm)
    {
        WriteXForm(ms, vec4XForm);
        EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_DoFArray
        EndianWriteHelper.WriteSingle(ms, 0f, bigEndian: false);
        EndianWriteHelper.WriteSingle(ms, 0f, bigEndian: false);
        EndianWriteHelper.WriteSingle(ms, 0f, bigEndian: false);
        EndianWriteHelper.WriteSingle(ms, 0f, bigEndian: false);
    }

    private static void WriteXForm(Stream ms, bool vec4)
    {
        if (vec4) WriteVector4Zeros(ms);
        else WriteVector3(ms, Vector3.Zero, bigEndian: false);
        WriteQuaternion(ms, new Quaternion(0f, 0f, 0f, 1f), bigEndian: false);
        if (vec4)
        {
            EndianWriteHelper.WriteSingle(ms, 1f, bigEndian: false);
            EndianWriteHelper.WriteSingle(ms, 1f, bigEndian: false);
            EndianWriteHelper.WriteSingle(ms, 1f, bigEndian: false);
            EndianWriteHelper.WriteSingle(ms, 1f, bigEndian: false);
        }
        else
        {
            WriteVector3(ms, Vector3.One, bigEndian: false);
        }
    }

    private static void WriteEmptyClip(Stream ms, float sampleRate)
    {
        EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_StreamedClip.data
        EndianWriteHelper.WriteUInt32(ms, 0u, bigEndian: false); // m_StreamedClip.curveCount
        EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_DenseClip.m_FrameCount
        EndianWriteHelper.WriteUInt32(ms, 0u, bigEndian: false); // m_DenseClip.m_CurveCount
        EndianWriteHelper.WriteSingle(ms, sampleRate, bigEndian: false);
        EndianWriteHelper.WriteSingle(ms, 0f, bigEndian: false); // m_BeginTime
        EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_DenseClip.m_SampleArray
        EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_ConstantClip.data
        EndianWriteHelper.WriteInt32(ms, 0, bigEndian: false); // m_Binding.m_ValueArray
    }

    private static TypeTree BuildTextAssetTypeTree(bool includePathName)
    {
        var nodes = new List<TypeTreeNode>
        {
            new("TextAsset", "Base", 0, false) { m_ByteSize = -1, m_Version = 1 }
        };
        AddStringNodes(nodes, "m_Name", 1);
        AddStringNodes(nodes, "m_Script", 1);
        if (includePathName)
        {
            AddStringNodes(nodes, "m_PathName", 1);
        }
        AssignIndices(nodes);
        return new TypeTree { m_Nodes = nodes };
    }

    private static TypeTree BuildGameObjectTypeTree(bool pathId64, bool componentPair)
    {
        var nodes = new List<TypeTreeNode>
        {
            new("GameObject", "Base", 0, false) { m_ByteSize = -1, m_Version = 4 },
            new("vector", "m_Component", 1, false) { m_ByteSize = -1 },
            new("Array", "Array", 2, false) { m_TypeFlags = 1, m_ByteSize = -1 },
            new("int", "size", 3, false) { m_ByteSize = 4 }
        };
        if (componentPair)
        {
            nodes.Add(new TypeTreeNode("pair", "data", 3, false) { m_ByteSize = -1 });
            nodes.Add(new TypeTreeNode("int", "first", 4, false) { m_ByteSize = 4 });
            AddPPtrNodes(nodes, "PPtr<Component>", "second", 4, pathId64);
        }
        else
        {
            nodes.Add(new TypeTreeNode("ComponentPair", "data", 3, false) { m_ByteSize = -1 });
            AddPPtrNodes(nodes, "PPtr<Component>", "component", 4, pathId64);
        }
        nodes.Add(new TypeTreeNode("unsigned int", "m_Layer", 1, false) { m_ByteSize = 4 });
        AddStringNodes(nodes, "m_Name", 1);
        nodes.Add(new TypeTreeNode("UInt16", "m_Tag", 1, false) { m_ByteSize = 2 });
        nodes.Add(new TypeTreeNode("bool", "m_IsActive", 1, false) { m_ByteSize = 1 });
        AssignIndices(nodes);
        return new TypeTree { m_Nodes = nodes };
    }

    private static TypeTree BuildTransformTypeTree(bool pathId64)
    {
        var nodes = new List<TypeTreeNode>
        {
            new("Transform", "Base", 0, false) { m_ByteSize = -1, m_Version = 1 }
        };
        AddPPtrNodes(nodes, "PPtr<GameObject>", "m_GameObject", 1, pathId64);
        AddQuaternionNodes(nodes, "m_LocalRotation", 1);
        AddVector3Nodes(nodes, "m_LocalPosition", 1);
        AddVector3Nodes(nodes, "m_LocalScale", 1);
        nodes.Add(new TypeTreeNode("vector", "m_Children", 1, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("Array", "Array", 2, false) { m_TypeFlags = 1, m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("int", "size", 3, false) { m_ByteSize = 4 });
        AddPPtrNodes(nodes, "PPtr<Transform>", "data", 3, pathId64);
        AddPPtrNodes(nodes, "PPtr<Transform>", "m_Father", 1, pathId64);
        AssignIndices(nodes);
        return new TypeTree { m_Nodes = nodes };
    }

    private static TypeTree BuildRefPayloadTypeTree()
    {
        var nodes = new List<TypeTreeNode>
        {
            new("HistoricalRefPayload", "Base", 0, false) { m_ByteSize = -1, m_Version = 1 },
            new("int", "m_RefValue", 1, false) { m_ByteSize = 4, m_Version = 1 }
        };
        AssignIndices(nodes);
        return new TypeTree { m_Nodes = nodes };
    }

    private static TypeTree BuildComplexHistoricalTypeTree()
    {
        var nodes = new List<TypeTreeNode>
        {
            new("MonoBehaviour", "Base", 0, false) { m_ByteSize = -1, m_Version = 1 },
        };
        AddPPtrNodes(nodes, "PPtr<GameObject>", "m_GameObject", 1, pathId64: true);
        nodes.Add(new TypeTreeNode("UInt8", "m_Enabled", 1, align: true) { m_ByteSize = 1, m_Version = 1 });
        AddPPtrNodes(nodes, "PPtr<MonoScript>", "m_Script", 1, pathId64: true);
        AddStringNodes(nodes, "m_Name", 1);
        nodes.Add(new TypeTreeNode("CustomNestedStruct", "customLegacyBlobField", 1, false)
        {
            m_ByteSize = -1,
            m_Version = 2,
            m_RefTypeHash = 0x1122334455667788UL
        });
        AddVector3Nodes(nodes, "offset", 2);
        nodes.Add(new TypeTreeNode("vector", "entries", 2, false) { m_ByteSize = -1, m_Version = 1 });
        nodes.Add(new TypeTreeNode("Array", "Array", 3, align: true) { m_TypeFlags = 1, m_ByteSize = -1, m_Version = 1 });
        nodes.Add(new TypeTreeNode("int", "size", 4, false) { m_ByteSize = 4, m_Version = 1 });
        nodes.Add(new TypeTreeNode("float", "data", 4, false) { m_ByteSize = 4, m_Version = 1 });
        AssignIndices(nodes);
        return new TypeTree { m_Nodes = nodes };
    }

    private static TypeTree BuildPreFormat14MonoBehaviourTypeTree()
    {
        var nodes = new List<TypeTreeNode>
        {
            new("MonoBehaviour", "Base", 0, false) { m_ByteSize = -1, m_Version = 1 }
        };
        AddPPtrNodes(nodes, "PPtr<GameObject>", "m_GameObject", 1, pathId64: false);
        nodes.Add(new TypeTreeNode("UInt8", "m_Enabled", 1, align: true) { m_ByteSize = 1 });
        AddPPtrNodes(nodes, "PPtr<MonoScript>", "m_Script", 1, pathId64: false);
        AddStringNodes(nodes, "m_Name", 1);
        nodes.Add(new TypeTreeNode("int", "health", 1, false) { m_ByteSize = 4 });
        AddStringNodes(nodes, "note", 1);
        AssignIndices(nodes);
        return new TypeTree { m_Nodes = nodes };
    }

    private static TypeTree BuildMaterial45TypeTree()
    {
        var nodes = new List<TypeTreeNode>
        {
            new("Material", "Base", 0, false) { m_ByteSize = -1, m_Version = 3 }
        };
        AddStringNodes(nodes, "m_Name", 1);
        AddPPtrNodes(nodes, "PPtr<Shader>", "m_Shader", 1, pathId64: false);
        nodes.Add(new TypeTreeNode("vector", "m_ShaderKeywords", 1, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("Array", "Array", 2, align: true) { m_TypeFlags = 1, m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("int", "size", 3, false) { m_ByteSize = 4 });
        AddStringNodes(nodes, "data", 3);
        nodes.Add(new TypeTreeNode("int", "m_CustomRenderQueue", 1, false) { m_ByteSize = 4 });

        nodes.Add(new TypeTreeNode("UnityPropertySheet", "m_SavedProperties", 1, false) { m_ByteSize = -1 });
        // m_TexEnvs map
        nodes.Add(new TypeTreeNode("map", "m_TexEnvs", 2, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("Array", "Array", 3, false) { m_TypeFlags = 1, m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("int", "size", 4, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("pair", "data", 4, false) { m_ByteSize = -1 });
        AddStringNodes(nodes, "first", 5);
        nodes.Add(new TypeTreeNode("UnityTexEnv", "second", 5, false) { m_ByteSize = -1 });
        AddPPtrNodes(nodes, "PPtr<Texture>", "m_Texture", 6, pathId64: false);
        AddVector2Nodes(nodes, "m_Scale", 6);
        AddVector2Nodes(nodes, "m_Offset", 6);

        // m_Floats map
        nodes.Add(new TypeTreeNode("map", "m_Floats", 2, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("Array", "Array", 3, false) { m_TypeFlags = 1, m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("int", "size", 4, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("pair", "data", 4, false) { m_ByteSize = -1 });
        AddStringNodes(nodes, "first", 5);
        nodes.Add(new TypeTreeNode("float", "second", 5, false) { m_ByteSize = 4 });

        // m_Colors map
        nodes.Add(new TypeTreeNode("map", "m_Colors", 2, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("Array", "Array", 3, false) { m_TypeFlags = 1, m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("int", "size", 4, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("pair", "data", 4, false) { m_ByteSize = -1 });
        AddStringNodes(nodes, "first", 5);
        nodes.Add(new TypeTreeNode("ColorRGBA", "second", 5, false) { m_ByteSize = 16 });
        nodes.Add(new TypeTreeNode("float", "r", 6, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("float", "g", 6, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("float", "b", 6, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("float", "a", 6, false) { m_ByteSize = 4 });

        AssignIndices(nodes);
        return new TypeTree { m_Nodes = nodes };
    }

    private static TypeTree BuildAnimationClip55TypeTree()
    {
        var nodes = new List<TypeTreeNode>
        {
            new("AnimationClip", "Base", 0, false) { m_ByteSize = -1, m_Version = 6 }
        };
        AddStringNodes(nodes, "m_Name", 1);
        nodes.Add(new TypeTreeNode("bool", "m_Legacy", 1, false) { m_ByteSize = 1 });
        nodes.Add(new TypeTreeNode("bool", "m_Compressed", 1, false) { m_ByteSize = 1 });
        nodes.Add(new TypeTreeNode("bool", "m_UseHighQualityCurve", 1, align: true) { m_ByteSize = 1 });

        // m_RotationCurves
        AddQuaternionCurveVectorNodes(nodes, "m_RotationCurves", 1);
        // m_CompressedRotationCurves
        nodes.Add(new TypeTreeNode("vector", "m_CompressedRotationCurves", 1, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("Array", "Array", 2, false) { m_TypeFlags = 1, m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("int", "size", 3, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("CompressedAnimationCurve", "data", 3, false) { m_ByteSize = -1 });
        AddStringNodes(nodes, "m_Path", 4);
        AddPackedIntVectorNodes(nodes, "m_Times", 4);
        AddPackedQuatVectorNodes(nodes, "m_Values", 4);
        AddPackedFloatVectorNodes(nodes, "m_Slopes", 4);
        nodes.Add(new TypeTreeNode("int", "m_PreInfinity", 4, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("int", "m_PostInfinity", 4, false) { m_ByteSize = 4 });

        AddVector3CurveVectorNodes(nodes, "m_EulerCurves", 1);
        AddVector3CurveVectorNodes(nodes, "m_PositionCurves", 1);
        AddVector3CurveVectorNodes(nodes, "m_ScaleCurves", 1);
        AddFloatCurveVectorNodes(nodes, "m_FloatCurves", 1, pathId64: true);

        // m_PPtrCurves
        nodes.Add(new TypeTreeNode("vector", "m_PPtrCurves", 1, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("Array", "Array", 2, false) { m_TypeFlags = 1, m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("int", "size", 3, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("PPtrCurve", "data", 3, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("vector", "curve", 4, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("Array", "Array", 5, false) { m_TypeFlags = 1, m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("int", "size", 6, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("PPtrKeyframe", "data", 6, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("float", "time", 7, false) { m_ByteSize = 4 });
        AddPPtrNodes(nodes, "PPtr<Object>", "value", 7, pathId64: true);
        AddStringNodes(nodes, "attribute", 4);
        AddStringNodes(nodes, "path", 4);
        nodes.Add(new TypeTreeNode("int", "classID", 4, false) { m_ByteSize = 4 });
        AddPPtrNodes(nodes, "PPtr<MonoScript>", "script", 4, pathId64: true);

        nodes.Add(new TypeTreeNode("float", "m_SampleRate", 1, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("int", "m_WrapMode", 1, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("AABB", "m_Bounds", 1, false) { m_ByteSize = 24 });
        AddVector3Nodes(nodes, "m_Center", 2);
        AddVector3Nodes(nodes, "m_Extent", 2);

        nodes.Add(new TypeTreeNode("unsigned int", "m_MuscleClipSize", 1, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("ClipMuscleConstant", "m_MuscleClip", 1, false) { m_ByteSize = -1 });
        AddHumanPose55Nodes(nodes, "m_DeltaPose", 2);
        AddXForm55Nodes(nodes, "m_StartX", 2);
        AddXForm55Nodes(nodes, "m_StopX", 2);
        AddXForm55Nodes(nodes, "m_LeftFootStartX", 2);
        AddXForm55Nodes(nodes, "m_RightFootStartX", 2);
        AddVector3Nodes(nodes, "m_AverageSpeed", 2);

        nodes.Add(new TypeTreeNode("OffsetPtr", "m_Clip", 2, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("Clip", "data", 3, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("StreamedClip", "m_StreamedClip", 4, false) { m_ByteSize = -1 });
        AddPrimitiveVectorNodes(nodes, "data", "unsigned int", 4, 5);
        nodes.Add(new TypeTreeNode("unsigned int", "curveCount", 5, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("DenseClip", "m_DenseClip", 4, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("int", "m_FrameCount", 5, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("unsigned int", "m_CurveCount", 5, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("float", "m_SampleRate", 5, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("float", "m_BeginTime", 5, false) { m_ByteSize = 4 });
        AddPrimitiveVectorNodes(nodes, "m_SampleArray", "float", 4, 5);
        nodes.Add(new TypeTreeNode("ConstantClip", "m_ConstantClip", 4, false) { m_ByteSize = -1 });
        AddPrimitiveVectorNodes(nodes, "data", "float", 4, 5);
        nodes.Add(new TypeTreeNode("ValueArrayConstant", "m_Binding", 4, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("vector", "m_ValueArray", 5, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("Array", "Array", 6, false) { m_TypeFlags = 1, m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("int", "size", 7, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("ValueConstant", "data", 7, false) { m_ByteSize = 16 });
        nodes.Add(new TypeTreeNode("unsigned int", "m_ID", 8, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("unsigned int", "m_TypeID", 8, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("unsigned int", "m_Type", 8, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("unsigned int", "m_Index", 8, false) { m_ByteSize = 4 });

        nodes.Add(new TypeTreeNode("float", "m_StartTime", 2, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("float", "m_StopTime", 2, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("float", "m_OrientationOffsetY", 2, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("float", "m_Level", 2, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("float", "m_CycleOffset", 2, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("float", "m_AverageAngularSpeed", 2, false) { m_ByteSize = 4 });
        AddPrimitiveVectorNodes(nodes, "m_IndexArray", "int", 4, 2);
        nodes.Add(new TypeTreeNode("vector", "m_ValueArrayDelta", 2, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("Array", "Array", 3, false) { m_TypeFlags = 1, m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("int", "size", 4, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("ValueDelta", "data", 4, false) { m_ByteSize = 8 });
        nodes.Add(new TypeTreeNode("float", "m_Start", 5, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("float", "m_Stop", 5, false) { m_ByteSize = 4 });
        AddPrimitiveVectorNodes(nodes, "m_ValueArrayReferencePose", "float", 4, 2);
        nodes.Add(new TypeTreeNode("bool", "m_Mirror", 2, false) { m_ByteSize = 1 });
        nodes.Add(new TypeTreeNode("bool", "m_LoopTime", 2, false) { m_ByteSize = 1 });
        nodes.Add(new TypeTreeNode("bool", "m_LoopBlend", 2, false) { m_ByteSize = 1 });
        nodes.Add(new TypeTreeNode("bool", "m_LoopBlendOrientation", 2, false) { m_ByteSize = 1 });
        nodes.Add(new TypeTreeNode("bool", "m_LoopBlendPositionY", 2, false) { m_ByteSize = 1 });
        nodes.Add(new TypeTreeNode("bool", "m_LoopBlendPositionXZ", 2, false) { m_ByteSize = 1 });
        nodes.Add(new TypeTreeNode("bool", "m_StartAtOrigin", 2, false) { m_ByteSize = 1 });
        nodes.Add(new TypeTreeNode("bool", "m_KeepOriginalOrientation", 2, false) { m_ByteSize = 1 });
        nodes.Add(new TypeTreeNode("bool", "m_KeepOriginalPositionY", 2, false) { m_ByteSize = 1 });
        nodes.Add(new TypeTreeNode("bool", "m_KeepOriginalPositionXZ", 2, false) { m_ByteSize = 1 });
        nodes.Add(new TypeTreeNode("bool", "m_HeightFromFeet", 2, align: true) { m_ByteSize = 1 });

        // m_ClipBindingConstant with Unity 4.3-5.5 UInt16 GenericBinding.classID
        nodes.Add(new TypeTreeNode("AnimationClipBindingConstant", "m_ClipBindingConstant", 1, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("vector", "genericBindings", 2, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("Array", "Array", 3, false) { m_TypeFlags = 1, m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("int", "size", 4, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("GenericBinding", "data", 4, align: true) { m_ByteSize = 24 });
        nodes.Add(new TypeTreeNode("unsigned int", "path", 5, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("unsigned int", "attribute", 5, false) { m_ByteSize = 4 });
        AddPPtrNodes(nodes, "PPtr<Object>", "script", 5, pathId64: true);
        nodes.Add(new TypeTreeNode("UInt16", "classID", 5, false) { m_ByteSize = 2 });
        nodes.Add(new TypeTreeNode("UInt8", "customType", 5, false) { m_ByteSize = 1 });
        nodes.Add(new TypeTreeNode("UInt8", "isPPtrCurve", 5, align: true) { m_ByteSize = 1 });
        nodes.Add(new TypeTreeNode("vector", "pptrCurveMapping", 2, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("Array", "Array", 3, false) { m_TypeFlags = 1, m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("int", "size", 4, false) { m_ByteSize = 4 });
        AddPPtrNodes(nodes, "PPtr<Object>", "data", 4, pathId64: true);

        // m_Events
        nodes.Add(new TypeTreeNode("vector", "m_Events", 1, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("Array", "Array", 2, false) { m_TypeFlags = 1, m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("int", "size", 3, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("AnimationEvent", "data", 3, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("float", "time", 4, false) { m_ByteSize = 4 });
        AddStringNodes(nodes, "functionName", 4);
        AddStringNodes(nodes, "data", 4);
        AddPPtrNodes(nodes, "PPtr<Object>", "objectReferenceParameter", 4, pathId64: true);
        nodes.Add(new TypeTreeNode("float", "floatParameter", 4, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("int", "intParameter", 4, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("int", "messageOptions", 4, false) { m_ByteSize = 4 });

        AssignIndices(nodes);
        return new TypeTree { m_Nodes = nodes };
    }

    private static void AddQuaternionCurveVectorNodes(List<TypeTreeNode> nodes, string name, int level)
    {
        nodes.Add(new TypeTreeNode("vector", name, level, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("Array", "Array", level + 1, false) { m_TypeFlags = 1, m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("int", "size", level + 2, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("QuaternionCurve", "data", level + 2, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("AnimationCurve", "curve", level + 3, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("vector", "m_Curve", level + 4, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("Array", "Array", level + 5, false) { m_TypeFlags = 1, m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("int", "size", level + 6, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("Keyframe", "data", level + 6, false) { m_ByteSize = 52 });
        nodes.Add(new TypeTreeNode("float", "time", level + 7, false) { m_ByteSize = 4 });
        AddQuaternionNodes(nodes, "value", level + 7);
        AddQuaternionNodes(nodes, "inSlope", level + 7);
        AddQuaternionNodes(nodes, "outSlope", level + 7);
        nodes.Add(new TypeTreeNode("int", "m_PreInfinity", level + 4, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("int", "m_PostInfinity", level + 4, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("int", "m_RotationOrder", level + 4, false) { m_ByteSize = 4 });
        AddStringNodes(nodes, "path", level + 3);
    }

    private static void AddVector3CurveVectorNodes(List<TypeTreeNode> nodes, string name, int level)
    {
        nodes.Add(new TypeTreeNode("vector", name, level, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("Array", "Array", level + 1, false) { m_TypeFlags = 1, m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("int", "size", level + 2, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("Vector3Curve", "data", level + 2, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("AnimationCurve", "curve", level + 3, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("vector", "m_Curve", level + 4, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("Array", "Array", level + 5, false) { m_TypeFlags = 1, m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("int", "size", level + 6, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("Keyframe", "data", level + 6, false) { m_ByteSize = 40 });
        nodes.Add(new TypeTreeNode("float", "time", level + 7, false) { m_ByteSize = 4 });
        AddVector3Nodes(nodes, "value", level + 7);
        AddVector3Nodes(nodes, "inSlope", level + 7);
        AddVector3Nodes(nodes, "outSlope", level + 7);
        nodes.Add(new TypeTreeNode("int", "m_PreInfinity", level + 4, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("int", "m_PostInfinity", level + 4, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("int", "m_RotationOrder", level + 4, false) { m_ByteSize = 4 });
        AddStringNodes(nodes, "path", level + 3);
    }

    private static void AddFloatCurveVectorNodes(List<TypeTreeNode> nodes, string name, int level, bool pathId64)
    {
        nodes.Add(new TypeTreeNode("vector", name, level, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("Array", "Array", level + 1, false) { m_TypeFlags = 1, m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("int", "size", level + 2, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("FloatCurve", "data", level + 2, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("AnimationCurve", "curve", level + 3, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("vector", "m_Curve", level + 4, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("Array", "Array", level + 5, false) { m_TypeFlags = 1, m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("int", "size", level + 6, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("Keyframe", "data", level + 6, false) { m_ByteSize = 16 });
        nodes.Add(new TypeTreeNode("float", "time", level + 7, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("float", "value", level + 7, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("float", "inSlope", level + 7, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("float", "outSlope", level + 7, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("int", "m_PreInfinity", level + 4, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("int", "m_PostInfinity", level + 4, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("int", "m_RotationOrder", level + 4, false) { m_ByteSize = 4 });
        AddStringNodes(nodes, "attribute", level + 3);
        AddStringNodes(nodes, "path", level + 3);
        nodes.Add(new TypeTreeNode("int", "classID", level + 3, false) { m_ByteSize = 4 });
        AddPPtrNodes(nodes, "PPtr<MonoScript>", "script", level + 3, pathId64);
    }

    private static void AddHumanPose55Nodes(List<TypeTreeNode> nodes, string name, int level)
    {
        nodes.Add(new TypeTreeNode("HumanPose", name, level, false) { m_ByteSize = -1 });
        AddXForm55Nodes(nodes, "m_RootX", level + 1);
        AddVector3Nodes(nodes, "m_LookAtPosition", level + 1);
        AddVector4Nodes(nodes, "m_LookAtWeight", level + 1);
        nodes.Add(new TypeTreeNode("vector", "m_GoalArray", level + 1, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("Array", "Array", level + 2, false) { m_TypeFlags = 1, m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("int", "size", level + 3, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("HumanGoal", "data", level + 3, false) { m_ByteSize = 64 });
        AddXForm55Nodes(nodes, "m_X", level + 4);
        nodes.Add(new TypeTreeNode("float", "m_WeightT", level + 4, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("float", "m_WeightR", level + 4, false) { m_ByteSize = 4 });
        AddVector3Nodes(nodes, "m_HintT", level + 4);
        nodes.Add(new TypeTreeNode("float", "m_HintWeightT", level + 4, false) { m_ByteSize = 4 });
        AddHandPose55Nodes(nodes, "m_LeftHandPose", level + 1);
        AddHandPose55Nodes(nodes, "m_RightHandPose", level + 1);
        AddPrimitiveVectorNodes(nodes, "m_DoFArray", "float", 4, level + 1);
        nodes.Add(new TypeTreeNode("vector", "m_TDoFArray", level + 1, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("Array", "Array", level + 2, false) { m_TypeFlags = 1, m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("int", "size", level + 3, false) { m_ByteSize = 4 });
        AddVector3Nodes(nodes, "data", level + 3);
    }

    private static void AddHandPose55Nodes(List<TypeTreeNode> nodes, string name, int level)
    {
        nodes.Add(new TypeTreeNode("HandPose", name, level, false) { m_ByteSize = -1 });
        AddXForm55Nodes(nodes, "m_GrabX", level + 1);
        AddPrimitiveVectorNodes(nodes, "m_DoFArray", "float", 4, level + 1);
        nodes.Add(new TypeTreeNode("float", "m_Override", level + 1, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("float", "m_CloseOpen", level + 1, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("float", "m_InOut", level + 1, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("float", "m_Grab", level + 1, false) { m_ByteSize = 4 });
    }

    private static void AddXForm55Nodes(List<TypeTreeNode> nodes, string name, int level)
    {
        nodes.Add(new TypeTreeNode("xform", name, level, false) { m_ByteSize = 40 });
        AddVector3Nodes(nodes, "t", level + 1);
        AddQuaternionNodes(nodes, "q", level + 1);
        AddVector3Nodes(nodes, "s", level + 1);
    }

    private static void AddPackedIntVectorNodes(List<TypeTreeNode> nodes, string name, int level)
    {
        nodes.Add(new TypeTreeNode("PackedBitVector", name, level, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("unsigned int", "m_NumItems", level + 1, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("vector", "m_Data", level + 1, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("Array", "Array", level + 2, align: true) { m_TypeFlags = 1, m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("int", "size", level + 3, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("UInt8", "data", level + 3, false) { m_ByteSize = 1 });
        nodes.Add(new TypeTreeNode("UInt8", "m_BitSize", level + 1, align: true) { m_ByteSize = 1 });
    }

    private static void AddPackedQuatVectorNodes(List<TypeTreeNode> nodes, string name, int level)
    {
        nodes.Add(new TypeTreeNode("PackedBitVector", name, level, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("unsigned int", "m_NumItems", level + 1, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("vector", "m_Data", level + 1, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("Array", "Array", level + 2, align: true) { m_TypeFlags = 1, m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("int", "size", level + 3, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("UInt8", "data", level + 3, false) { m_ByteSize = 1 });
    }

    private static void AddPackedFloatVectorNodes(List<TypeTreeNode> nodes, string name, int level)
    {
        nodes.Add(new TypeTreeNode("PackedBitVector", name, level, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("unsigned int", "m_NumItems", level + 1, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("float", "m_Range", level + 1, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("float", "m_Start", level + 1, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("vector", "m_Data", level + 1, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("Array", "Array", level + 2, align: true) { m_TypeFlags = 1, m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("int", "size", level + 3, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode("UInt8", "data", level + 3, false) { m_ByteSize = 1 });
        nodes.Add(new TypeTreeNode("UInt8", "m_BitSize", level + 1, align: true) { m_ByteSize = 1 });
    }

    private static void AddPrimitiveVectorNodes(List<TypeTreeNode> nodes, string name, string elemType, int elemSize, int level)
    {
        nodes.Add(new TypeTreeNode("vector", name, level, false) { m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("Array", "Array", level + 1, false) { m_TypeFlags = 1, m_ByteSize = -1 });
        nodes.Add(new TypeTreeNode("int", "size", level + 2, false) { m_ByteSize = 4 });
        nodes.Add(new TypeTreeNode(elemType, "data", level + 2, false) { m_ByteSize = elemSize });
    }

    private static void AddStringNodes(List<TypeTreeNode> nodes, string name, int level)
    {
        nodes.Add(new TypeTreeNode("string", name, level, false) { m_ByteSize = -1, m_Version = 1 });
        nodes.Add(new TypeTreeNode("Array", "Array", level + 1, align: true) { m_TypeFlags = 1, m_ByteSize = -1, m_Version = 1 });
        nodes.Add(new TypeTreeNode("int", "size", level + 2, false) { m_ByteSize = 4, m_Version = 1 });
        nodes.Add(new TypeTreeNode("char", "data", level + 2, false) { m_ByteSize = 1, m_Version = 1 });
    }

    private static void AddPPtrNodes(List<TypeTreeNode> nodes, string type, string name, int level, bool pathId64)
    {
        nodes.Add(new TypeTreeNode(type, name, level, false) { m_ByteSize = pathId64 ? 12 : 8, m_Version = 1 });
        nodes.Add(new TypeTreeNode("int", "m_FileID", level + 1, false) { m_ByteSize = 4, m_Version = 1 });
        nodes.Add(new TypeTreeNode(pathId64 ? "SInt64" : "int", "m_PathID", level + 1, false) { m_ByteSize = pathId64 ? 8 : 4, m_Version = 1 });
    }

    private static void AddVector2Nodes(List<TypeTreeNode> nodes, string name, int level)
    {
        nodes.Add(new TypeTreeNode("Vector2f", name, level, false) { m_ByteSize = 8, m_Version = 1 });
        nodes.Add(new TypeTreeNode("float", "x", level + 1, false) { m_ByteSize = 4, m_Version = 1 });
        nodes.Add(new TypeTreeNode("float", "y", level + 1, false) { m_ByteSize = 4, m_Version = 1 });
    }

    private static void AddVector3Nodes(List<TypeTreeNode> nodes, string name, int level)
    {
        nodes.Add(new TypeTreeNode("Vector3f", name, level, false) { m_ByteSize = 12, m_Version = 1 });
        nodes.Add(new TypeTreeNode("float", "x", level + 1, false) { m_ByteSize = 4, m_Version = 1 });
        nodes.Add(new TypeTreeNode("float", "y", level + 1, false) { m_ByteSize = 4, m_Version = 1 });
        nodes.Add(new TypeTreeNode("float", "z", level + 1, false) { m_ByteSize = 4, m_Version = 1 });
    }

    private static void AddVector4Nodes(List<TypeTreeNode> nodes, string name, int level)
    {
        nodes.Add(new TypeTreeNode("Vector4f", name, level, false) { m_ByteSize = 16, m_Version = 1 });
        nodes.Add(new TypeTreeNode("float", "x", level + 1, false) { m_ByteSize = 4, m_Version = 1 });
        nodes.Add(new TypeTreeNode("float", "y", level + 1, false) { m_ByteSize = 4, m_Version = 1 });
        nodes.Add(new TypeTreeNode("float", "z", level + 1, false) { m_ByteSize = 4, m_Version = 1 });
        nodes.Add(new TypeTreeNode("float", "w", level + 1, false) { m_ByteSize = 4, m_Version = 1 });
    }

    private static void AddQuaternionNodes(List<TypeTreeNode> nodes, string name, int level)
    {
        nodes.Add(new TypeTreeNode("Quaternionf", name, level, false) { m_ByteSize = 16, m_Version = 1 });
        nodes.Add(new TypeTreeNode("float", "x", level + 1, false) { m_ByteSize = 4, m_Version = 1 });
        nodes.Add(new TypeTreeNode("float", "y", level + 1, false) { m_ByteSize = 4, m_Version = 1 });
        nodes.Add(new TypeTreeNode("float", "z", level + 1, false) { m_ByteSize = 4, m_Version = 1 });
        nodes.Add(new TypeTreeNode("float", "w", level + 1, false) { m_ByteSize = 4, m_Version = 1 });
    }

    private static void AssignIndices(List<TypeTreeNode> nodes)
    {
        for (int i = 0; i < nodes.Count; i++)
        {
            nodes[i].m_Index = i;
        }
    }

    private static void WritePPtr(Stream ms, int fileId, long pathId, bool pathId64, bool bigEndian)
    {
        EndianWriteHelper.WriteInt32(ms, fileId, bigEndian);
        if (pathId64) EndianWriteHelper.WriteInt64(ms, pathId, bigEndian);
        else EndianWriteHelper.WriteInt32(ms, checked((int)pathId), bigEndian);
    }

    private static void WriteVector3(Stream ms, Vector3 v, bool bigEndian)
    {
        EndianWriteHelper.WriteSingle(ms, v.X, bigEndian);
        EndianWriteHelper.WriteSingle(ms, v.Y, bigEndian);
        EndianWriteHelper.WriteSingle(ms, v.Z, bigEndian);
    }

    private static void WriteVector4Zeros(Stream ms)
    {
        EndianWriteHelper.WriteZeroBytes(ms, 16);
    }

    private static void WriteQuaternion(Stream ms, Quaternion q, bool bigEndian)
    {
        EndianWriteHelper.WriteSingle(ms, q.X, bigEndian);
        EndianWriteHelper.WriteSingle(ms, q.Y, bigEndian);
        EndianWriteHelper.WriteSingle(ms, q.Z, bigEndian);
        EndianWriteHelper.WriteSingle(ms, q.W, bigEndian);
    }

    private static void WriteAabb(Stream ms, Vector3 center, Vector3 extent)
    {
        WriteVector3(ms, center, bigEndian: false);
        WriteVector3(ms, extent, bigEndian: false);
    }

    private static byte[] BuildStructuredBinaryPayload(int length)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < length; i += 32)
        {
            int rem = Math.Min(32, length - i);
            if (rem >= 16)
            {
                BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(i, 4), i / 32);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(i + 4, 4), 0x554E4954u);
                BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(i + 8, 4), (i / 32) * 0.25f);
                BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(i + 12, 4), 0x00010002);
            }
            for (int k = 16; k < rem; k++)
            {
                data[i + k] = (byte)((i + k) & 0xFF);
            }
        }
        return data;
    }

    private static byte[] MakeDeterministicHash16(int classId, int salt)
    {
        Span<byte> input = stackalloc byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(input.Slice(0, 4), classId);
        BinaryPrimitives.WriteInt32LittleEndian(input.Slice(4, 4), salt);
        return MD5.HashData(input);
    }

    private static int[] ParseVersionParts(string version)
    {
        var nums = new List<int>(4);
        int i = 0;
        while (i < version.Length && nums.Count < 4)
        {
            if (version[i] is < '0' or > '9')
            {
                i++;
                continue;
            }
            int start = i;
            while (i < version.Length && version[i] is >= '0' and <= '9') i++;
            nums.Add(int.Parse(version.AsSpan(start, i - start), System.Globalization.CultureInfo.InvariantCulture));
        }
        var result = new int[4];
        for (int k = 0; k < nums.Count; k++) result[k] = nums[k];
        return result;
    }

    private static byte[] BuildObjectBytes(Action<MemoryStream> write)
    {
        using var ms = new MemoryStream();
        write(ms);
        return ms.ToArray();
    }

    private static long AlignUp(long value, int alignment)
    {
        long mask = alignment - 1;
        return checked((value + mask) & ~mask);
    }

    private sealed class FakeLengthFailOnReadStream : Stream
    {
        private readonly long _length;
        private long _position;

        public FakeLengthFailOnReadStream(long length) => _length = length;

        public bool ReadWasCalled { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _length;
        public override long Position
        {
            get => _position;
            set => _position = value;
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ReadWasCalled = true;
            throw new InvalidOperationException("Overflow guard must fail before reading payload bytes.");
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            _position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => _length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            return _position;
        }

        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class CancelAfterBytesStream : Stream
    {
        private readonly byte[] _data;
        private readonly int _cancelAfterBytes;
        private readonly CancellationTokenSource _cts;
        private int _pos;

        public CancelAfterBytesStream(byte[] data, int cancelAfterBytes, CancellationTokenSource cts)
        {
            _data = data;
            _cancelAfterBytes = cancelAfterBytes;
            _cts = cts;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int remaining = _data.Length - _pos;
            if (remaining <= 0) return 0;
            int toRead = Math.Min(Math.Min(count, 4096), remaining);
            Buffer.BlockCopy(_data, _pos, buffer, offset, toRead);
            _pos += toRead;
            if (_pos >= _cancelAfterBytes && !_cts.IsCancellationRequested)
            {
                _cts.Cancel();
            }
            return toRead;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class TempTestDir : IDisposable
    {
        private readonly DirectoryInfo _dir;

        public TempTestDir(string prefix)
        {
            _dir = Directory.CreateTempSubdirectory(prefix);
        }

        public string Root => _dir.FullName;

        public void Dispose()
        {
            try
            {
                if (_dir.Exists)
                {
                    _dir.Delete(recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}
