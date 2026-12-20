#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using K4os.Compression.LZ4;
using SkiaSharp;
using Xunit;

namespace AssetStudio.Tests
{
    public sealed class TypeTreeSchemaAndLargeFileTests
    {
        // =========================================================================
        // 1. TypeTree Schema Inspection & Version Diffing
        // =========================================================================

        [Fact]
        public void TypeTreeSchemaDiff_SyntheticChanges_DetectsAddedRemovedReorderedTypeSizeAndAlignment()
        {
            var left = BuildTypeTree(
                (0, "Texture2D", "Base", -1, 0, 0x8000),
                (1, "string", "m_Name", -1, 0, 0x8000),
                (1, "int", "m_Width", 4, 0, 0),
                (1, "int", "m_Height", 4, 0, 0),
                (1, "bool", "m_IsReadable", 1, 0, 0),
                (1, "GLTextureSettings", "m_TextureSettings", 24, 0, 0),
                (2, "int", "m_FilterMode", 4, 0, 0),
                (2, "int", "m_WrapU", 4, 0, 0),
                (2, "int", "m_WrapV", 4, 0, 0),
                (1, "int", "m_RemovedLegacyFlag", 4, 0, 0));

            var right = BuildTypeTree(
                (0, "Texture2D", "Base", -1, 0, 0x8000),
                (1, "string", "m_Name", -1, 0, 0x8000),
                (1, "int", "m_InsertedBeforeDims", 4, 0, 0), // insertion must not mark unchanged siblings as reordered
                (1, "UInt32", "m_Width", 4, 0, 0),            // type change only
                (1, "SInt64", "m_Height", 8, 0, 0),           // type + byte size change
                (1, "bool", "m_IsReadable", 1, 0, 0x4000),    // alignment + meta flag change
                (1, "GLTextureSettings", "m_TextureSettings", 24, 0, 0),
                (2, "int", "m_FilterMode", 4, 0, 0),
                (2, "int", "m_WrapV", 4, 0, 0),               // reordered with m_WrapU
                (2, "int", "m_WrapU", 4, 0, 0),
                (1, "bool", "m_IgnoreMipmapLimit", 1, 0, 0x4000));

            var report = TypeTreeSchemaDiff.Compare(left, right, "left", "right", classId: (int)ClassIDType.Texture2D);

            Assert.True(report.HasDifferences);
            Assert.Equal(ClassIDType.Texture2D, report.ClassType);
            Assert.Equal("Texture2D", report.RootTypeName);

            Assert.Equal(
                new[] { "Base.m_InsertedBeforeDims", "Base.m_IgnoreMipmapLimit" },
                report.AddedFields.Select(f => f.Path).ToArray());

            Assert.Equal(
                new[] { "Base.m_RemovedLegacyFlag" },
                report.RemovedFields.Select(f => f.Path).ToArray());

            // Only m_WrapU and m_WrapV swapped relative order; m_Width/m_Height/m_IsReadable/m_TextureSettings were shifted only by insertion.
            Assert.Equal(
                new[] { "Base.m_TextureSettings.m_WrapU", "Base.m_TextureSettings.m_WrapV" },
                report.ReorderedFields.Select(r => r.Path).OrderBy(p => p, StringComparer.Ordinal).ToArray());

            var widthMod = Assert.Single(report.ModifiedFields, m => m.Path == "Base.m_Width");
            Assert.True(widthMod.TypeChanged);
            Assert.False(widthMod.ByteSizeChanged);
            Assert.False(widthMod.Reordered);
            Assert.Equal("int", widthMod.Before.Type);
            Assert.Equal("UInt32", widthMod.After.Type);

            var heightMod = Assert.Single(report.ModifiedFields, m => m.Path == "Base.m_Height");
            Assert.True(heightMod.TypeChanged);
            Assert.True(heightMod.ByteSizeChanged);
            Assert.Equal(4, heightMod.Before.ByteSize);
            Assert.Equal(8, heightMod.After.ByteSize);

            var readableMod = Assert.Single(report.ModifiedFields, m => m.Path == "Base.m_IsReadable");
            Assert.True(readableMod.AlignmentChanged);
            Assert.True(readableMod.MetaFlagChanged);
            Assert.False(readableMod.Before.IsAligned);
            Assert.True(readableMod.After.IsAligned);

            var summary = report.ToSummaryString();
            Assert.Contains("Base.m_TextureSettings.m_WrapV", summary, StringComparison.Ordinal);
            Assert.Contains("Base.m_IgnoreMipmapLimit", summary, StringComparison.Ordinal);
            Assert.Contains("Base.m_RemovedLegacyFlag", summary, StringComparison.Ordinal);

            var json = report.ToJson();
            using var doc = JsonDocument.Parse(json);
            Assert.Equal("Texture2D", doc.RootElement.GetProperty("rootTypeName").GetString());
            Assert.Equal(2, doc.RootElement.GetProperty("addedFields").GetArrayLength());
            Assert.Equal(1, doc.RootElement.GetProperty("removedFields").GetArrayLength());
            Assert.Equal(2, doc.RootElement.GetProperty("reorderedFields").GetArrayLength());

            // Self-comparison must yield zero differences.
            var selfDiff = TypeTreeSchemaDiff.Compare(left, left, "left", "left", classId: (int)ClassIDType.Texture2D);
            Assert.False(selfDiff.HasDifferences);
            Assert.Empty(selfDiff.AddedFields);
            Assert.Empty(selfDiff.RemovedFields);
            Assert.Empty(selfDiff.ReorderedFields);
            Assert.Empty(selfDiff.ModifiedFields);
        }

        [Fact]
        public void ResolveReferencedType_NamedRefTypes_UsesExternalResolverOnlyWhenEmbeddedTreeIsNullAndFailsClosedOnMissing()
        {
            var sfBytes = BuildFormat22SerializedFile("6000.5.10f1", Array.Empty<(long, int, byte[])>());
            using var ms = new MemoryStream(sfBytes, writable: false);
            using var reader = new FileReader("ref_types_test.assets", ms);
            var sf = new SerializedFile(reader, new AssetsManager());

            var embeddedTree = BuildTypeTree(
                (0, "EmbeddedNode", "Base", -1, 0, 0),
                (1, "int", "value", 4, 0, 0));
            var externalTree = BuildTypeTree(
                (0, "ExtractedNode", "Base", -1, 0, 0),
                (1, "int", "value", 4, 0, 0));

            byte[] scriptId = Convert.FromHexString("0102030405060708090A0B0C0D0E0F10");
            byte[] oldHash = Convert.FromHexString("1112131415161718191A1B1C1D1E1F20");
            byte[] typeTreeHash = Convert.FromHexString("2122232425262728292A2B2C2D2E2F30");

            var embeddedEntry = new SerializedType
            {
                classID = 114,
                m_ScriptTypeIndex = 0,
                m_Type = embeddedTree,
                m_KlassName = "EmbeddedNode",
                m_NameSpace = "Demo",
                m_AsmName = "Demo.dll"
            };
            var extractedNullTreeEntry = new SerializedType
            {
                classID = 114,
                m_ScriptTypeIndex = 1,
                m_Type = null,
                m_ScriptID = scriptId,
                m_OldTypeHash = oldHash,
                m_TypeTreeHash = typeTreeHash,
                m_KlassName = "ExtractedNode",
                m_NameSpace = "Demo",
                m_AsmName = "Demo.dll"
            };
            sf.m_RefTypes = new List<SerializedType> { embeddedEntry, extractedNullTreeEntry };

            // 1. Embedded TypeTree present: returns exact entry without invoking externalResolver.
            bool resolverCalled = false;
            var resolvedEmbedded = TypeTreeHelper.ResolveReferencedType(
                sf, "EmbeddedNode", "Demo", "Demo.dll",
                (_, _, _) => { resolverCalled = true; return externalTree; });
            Assert.Same(embeddedEntry, resolvedEmbedded);
            Assert.False(resolverCalled);

            // 2. Named entry with null m_Type (Unity 6000.5+ ExtractableTypeTree): resolves via externalResolver and preserves metadata.
            resolverCalled = false;
            var resolvedExtracted = TypeTreeHelper.ResolveReferencedType(
                sf, "ExtractedNode", "Demo", "Demo.dll",
                (_, _, _) => { resolverCalled = true; return externalTree; });
            Assert.True(resolverCalled);
            Assert.NotNull(resolvedExtracted);
            Assert.Same(externalTree, resolvedExtracted!.m_Type);
            Assert.Equal(114, resolvedExtracted.classID);
            Assert.Equal((short)1, resolvedExtracted.m_ScriptTypeIndex);
            Assert.Equal(scriptId, resolvedExtracted.m_ScriptID);
            Assert.Equal(oldHash, resolvedExtracted.m_OldTypeHash);
            Assert.Equal(typeTreeHash, resolvedExtracted.m_TypeTreeHash);
            Assert.Equal("ExtractedNode", resolvedExtracted.m_KlassName);
            Assert.Equal("Demo", resolvedExtracted.m_NameSpace);
            Assert.Equal("Demo.dll", resolvedExtracted.m_AsmName);
            Assert.Null(extractedNullTreeEntry.m_Type);

            // 3. Named entry with null m_Type when externalResolver returns null: returns exact entry unchanged.
            var resolvedUnresolved = TypeTreeHelper.ResolveReferencedType(
                sf, "ExtractedNode", "Demo", "Demo.dll",
                (_, _, _) => null);
            Assert.Same(extractedNullTreeEntry, resolvedUnresolved);
            Assert.Null(resolvedUnresolved!.m_Type);

            // 4. Absent type while hasScriptNames is true: fails closed by returning null without invoking externalResolver.
            resolverCalled = false;
            var resolvedMissing = TypeTreeHelper.ResolveReferencedType(
                sf, "MissingNode", "Demo", "Demo.dll",
                (_, _, _) => { resolverCalled = true; return externalTree; });
            Assert.Null(resolvedMissing);
            Assert.False(resolverCalled);
        }

        [Theory]
        [InlineData("5.6/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("2017.4/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("2018.4/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("2019.4/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("2020.3/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("2021.3/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("2022.3/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("2022.3/fixture/Android/lz4/fixture")]
        [InlineData("2022.3/fixture/iOS/lz4/fixture")]
        [InlineData("2022.3/fixture/StandaloneLinux64/lz4/fixture")]
        [InlineData("2022.3/fixture/StandaloneOSX/lz4/fixture")]
        [InlineData("2022.3/fixture/WebGL/lz4/fixture")]
        [InlineData("6000.0/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("6000.3/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("6000.5/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture")]
        public void TypeTreeSchemaDiff_RealUnityFixtures_SelfComparisonHasZeroDiff(string fixtureRelativePath)
        {
            using var manager = new AssetsManager();
            manager.LoadFiles(UnityFixtureCorpus.File(fixtureRelativePath));
            var sf = Assert.Single(manager.assetsFileList);

            var diff = TypeTreeSchemaDiff.Compare(sf, sf);

            Assert.False(diff.HasDifferences, $"{fixtureRelativePath} self-diff reported unexpected changes:\n{diff.ToSummaryString()}");
            Assert.Empty(diff.AddedTypes);
            Assert.Empty(diff.RemovedTypes);
            Assert.Empty(diff.TypeDiffs);
            Assert.NotEmpty(diff.UnchangedTypes);

            using var jsonDoc = JsonDocument.Parse(diff.ToJson());
            Assert.False(jsonDoc.RootElement.GetProperty("hasDifferences").GetBoolean());
            Assert.Equal(sf.unityVersion, jsonDoc.RootElement.GetProperty("leftUnityVersion").GetString());
            Assert.Equal(sf.unityVersion, jsonDoc.RootElement.GetProperty("rightUnityVersion").GetString());
        }

        [Fact]
        public void TypeTreeSchemaDiff_AcrossAllCommittedUnityGenerations_SurfacesConcreteSchemaEvolutionsAndValidJson()
        {
            var generationPaths = new[]
            {
                ("5.6", "5.6/fixture/StandaloneWindows64/lz4/fixture"),
                ("2017.4", "2017.4/fixture/StandaloneWindows64/lz4/fixture"),
                ("2018.4", "2018.4/fixture/StandaloneWindows64/lz4/fixture"),
                ("2019.4", "2019.4/fixture/StandaloneWindows64/lz4/fixture"),
                ("2020.3", "2020.3/fixture/StandaloneWindows64/lz4/fixture"),
                ("2021.3", "2021.3/fixture/StandaloneWindows64/lz4/fixture"),
                ("2022.3", "2022.3/fixture/StandaloneWindows64/lz4/fixture"),
                ("6000.0", "6000.0/fixture/StandaloneWindows64/lz4/fixture"),
                ("6000.3", "6000.3/fixture/StandaloneWindows64/lz4/fixture"),
                ("6000.5", "6000.5/fixture/StandaloneWindows64/lz4/fixture"),
                ("7000.0.0a22", "7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture")
            };

            var loadedManagers = new List<AssetsManager>();
            var filesByGen = new Dictionary<string, SerializedFile>(StringComparer.Ordinal);
            try
            {
                foreach (var (gen, relPath) in generationPaths)
                {
                    var manager = new AssetsManager();
                    loadedManagers.Add(manager);
                    manager.LoadFiles(UnityFixtureCorpus.File(relPath));
                    filesByGen[gen] = Assert.Single(manager.assetsFileList);
                }

                // Compare every consecutive pair in the generation chain and validate deterministic summary + JSON roundtrip.
                for (int i = 0; i < generationPaths.Length - 1; i++)
                {
                    var leftGen = generationPaths[i].Item1;
                    var rightGen = generationPaths[i + 1].Item1;
                    var report = TypeTreeSchemaDiff.Compare(filesByGen[leftGen], filesByGen[rightGen]);

                    Assert.True(report.HasDifferences, $"Expected real Unity schema differences between {leftGen} and {rightGen}.");
                    Assert.NotEmpty(report.TypeDiffs);

                    var summary1 = report.ToSummaryString();
                    var summary2 = report.ToSummaryString();
                    Assert.Equal(summary1, summary2);
                    Assert.Contains(filesByGen[leftGen].unityVersion, summary1, StringComparison.Ordinal);
                    Assert.Contains(filesByGen[rightGen].unityVersion, summary1, StringComparison.Ordinal);

                    var json = report.ToJson();
                    using var doc = JsonDocument.Parse(json);
                    Assert.True(doc.RootElement.GetProperty("hasDifferences").GetBoolean());
                    Assert.Equal(report.TypeDiffs.Count, doc.RootElement.GetProperty("typeDiffs").GetArrayLength());
                }

                // Concrete real schema evolution #0: 5.6 -> 2017.4 removed TextAsset.m_PathName and expanded GLTextureSettings wrap axes.
                var diff56To2017 = TypeTreeSchemaDiff.Compare(filesByGen["5.6"], filesByGen["2017.4"]);
                var textAssetDiff = diff56To2017.FindTypeDiff(ClassIDType.TextAsset);
                Assert.NotNull(textAssetDiff);
                Assert.Contains(textAssetDiff!.RemovedFields, f => f.Path == "Base.m_PathName");
                var tex2dDiff56 = diff56To2017.FindTypeDiff(ClassIDType.Texture2D);
                Assert.NotNull(tex2dDiff56);
                Assert.Contains(tex2dDiff56!.RemovedFields, f => f.Path == "Base.m_TextureSettings.m_WrapMode");
                Assert.Contains(tex2dDiff56.AddedFields, f => f.Path == "Base.m_TextureSettings.m_WrapU");

                // Concrete real schema evolution #1: 2022.3 -> 6000.0 Texture2DArray added mipmap limit fields.
                var diff2022To6000 = TypeTreeSchemaDiff.Compare(filesByGen["2022.3"], filesByGen["6000.0"]);
                var tex2DArrayDiff = diff2022To6000.FindTypeDiff(ClassIDType.Texture2DArray);
                Assert.NotNull(tex2DArrayDiff);
                Assert.Contains(tex2DArrayDiff!.AddedFields, f => f.Path == "Base.m_IgnoreMipmapLimit");
                Assert.Contains(tex2DArrayDiff.AddedFields, f => f.Path == "Base.m_MipmapLimitGroupName");
                Assert.DoesNotContain(tex2DArrayDiff.RemovedFields, f => f.Path == "Base.m_IgnoreMipmapLimit");

                // Concrete real schema evolution #2: 6000.0 -> 6000.3 Mesh added m_MeshLodInfo.
                var diff6000To60003 = TypeTreeSchemaDiff.Compare(filesByGen["6000.0"], filesByGen["6000.3"]);
                var meshDiff = diff6000To60003.FindTypeDiff(ClassIDType.Mesh);
                Assert.NotNull(meshDiff);
                Assert.Contains(meshDiff!.AddedFields, f => f.Path.Contains("m_MeshLodInfo", StringComparison.Ordinal));

                // Concrete real schema evolution #3: 2019.4 -> 6000.5 MeshRenderer and Shader evolved across versions.
                var diff2019To60005 = TypeTreeSchemaDiff.Compare(filesByGen["2019.4"], filesByGen["6000.5"]);
                var meshRendererDiff = diff2019To60005.FindTypeDiff(ClassIDType.MeshRenderer);
                var shaderDiff = diff2019To60005.FindTypeDiff(ClassIDType.Shader);
                Assert.NotNull(meshRendererDiff);
                Assert.NotNull(shaderDiff);
                Assert.True(meshRendererDiff!.AddedFields.Count > 0 || meshRendererDiff.RemovedFields.Count > 0 || meshRendererDiff.ModifiedFields.Count > 0);
                Assert.True(shaderDiff!.AddedFields.Count > 0 || shaderDiff.RemovedFields.Count > 0 || shaderDiff.ModifiedFields.Count > 0);

                // Concrete real schema evolution #4: 6000.5 -> 7000.0.0a22 expanded Format 28 shared TypeTrees diff cleanly.
                var diff60005To7000 = TypeTreeSchemaDiff.Compare(filesByGen["6000.5"], filesByGen["7000.0.0a22"]);
                Assert.Equal(SerializedFileFormatVersion.ExtractableTypeTree, diff60005To7000.LeftFormatVersion);
                Assert.Equal(SerializedFileFormatVersion.SharedTypeTrees, diff60005To7000.RightFormatVersion);
                Assert.NotNull(diff60005To7000.FindTypeDiff(ClassIDType.AnimationClip));
            }
            finally
            {
                foreach (var manager in loadedManagers)
                {
                    manager.Dispose();
                }
            }
        }

        // =========================================================================
        // 2. Conservative Unknown-Version Fallback & Undecoded Raw Inspection
        // =========================================================================

        [Theory]
        [InlineData(21u, AssetReadClassification.Supported)]
        [InlineData(22u, AssetReadClassification.Supported)]
        [InlineData(23u, AssetReadClassification.Supported)]
        [InlineData(28u, AssetReadClassification.Supported)]
        [InlineData(24u, AssetReadClassification.VersionIncompatible)]
        [InlineData(25u, AssetReadClassification.VersionIncompatible)]
        [InlineData(27u, AssetReadClassification.VersionIncompatible)]
        [InlineData(29u, AssetReadClassification.VersionIncompatible)]
        [InlineData(99u, AssetReadClassification.VersionIncompatible)]
        [InlineData(0u, AssetReadClassification.CorruptData)]
        [InlineData(100u, AssetReadClassification.CorruptData)]
        [InlineData(0x7F7F7F7Fu, AssetReadClassification.CorruptData)]
        [InlineData(0xDEADBEEFu, AssetReadClassification.CorruptData)]
        public void SerializedFile_ClassifyFormatVersion_SeparatesSupportedVersionIncompatibleAndCorruptData(
            uint rawVersion,
            AssetReadClassification expected)
        {
            Assert.Equal(expected, SerializedFile.ClassifyFormatVersion(rawVersion));
            Assert.Equal(expected, UnknownFormatFallback.ClassifyFormatVersion(rawVersion));

            bool isSupported = SerializedFile.TryClassifyFormatVersion(rawVersion, out var actual, out var reason);
            Assert.Equal(expected == AssetReadClassification.Supported, isSupported);
            Assert.Equal(expected, actual);
            Assert.False(string.IsNullOrWhiteSpace(reason));
        }

        [Fact]
        public void SerializedFile_ConstructorAndHeaderClassification_DistinguishFutureFormatFromCorruptGarbage()
        {
            var baseBytes = SyntheticSerializedFile.BuildTextAssets(new[] { (1L, "sample", "hello") }, out _);

            // Plausible unrecognized future format (format 29) -> VersionIncompatible + NotSupportedException
            var futureBytes = (byte[])baseBytes.Clone();
            BinaryPrimitives.WriteUInt32BigEndian(futureBytes.AsSpan(8, 4), 29u);
            Assert.Equal(
                AssetReadClassification.VersionIncompatible,
                UnknownFormatFallback.ClassifySerializedFileHeader(futureBytes, futureBytes.Length, out uint futureVer, out var futureReason));
            Assert.Equal(29u, futureVer);
            Assert.Contains("29", futureReason, StringComparison.Ordinal);

            using (var ms = new MemoryStream(futureBytes))
            using (var reader = new FileReader("future_v29.assets", ms))
            {
                var ex = Assert.Throws<NotSupportedException>(() => new SerializedFile(reader, new AssetsManager()));
                Assert.Contains("29", ex.Message, StringComparison.Ordinal);
            }

            // Garbage format (0x7F7F7F7F) -> CorruptData + InvalidDataException
            var garbageBytes = (byte[])baseBytes.Clone();
            BinaryPrimitives.WriteUInt32BigEndian(garbageBytes.AsSpan(8, 4), 0x7F7F7F7Fu);
            Assert.Equal(
                AssetReadClassification.CorruptData,
                UnknownFormatFallback.ClassifySerializedFileHeader(garbageBytes, garbageBytes.Length, out uint garbageVer, out var garbageReason));
            Assert.Equal(0x7F7F7F7Fu, garbageVer);
            Assert.Contains("7F7F7F7F", garbageReason, StringComparison.OrdinalIgnoreCase);

            using (var ms = new MemoryStream(garbageBytes))
            using (var reader = new FileReader("corrupt_garbage.assets", ms))
            {
                var ex = Assert.Throws<InvalidDataException>(() => new SerializedFile(reader, new AssetsManager()));
                Assert.Contains("7F7F7F7F", ex.Message, StringComparison.OrdinalIgnoreCase);
            }
        }

        [Fact]
        public void UnknownFormatFallback_InspectObject_UndecodedHugeObjectCapsPreviewAndInventsZeroFields()
        {
            const int unknownClassId = 999999;
            const int payloadSize = 1024 * 1024; // 1 MiB
            var payload = new byte[payloadSize];
            for (int i = 0; i < payload.Length; i++)
            {
                payload[i] = (byte)((i * 31 + 7) & 0xFF);
            }

            var sfBytes = BuildFormat22SerializedFile(
                "2022.3.42f1",
                new[] { (PathId: 4242L, ClassId: unknownClassId, Payload: payload) });

            using var ms = new MemoryStream(sfBytes, writable: false);
            using var reader = new FileReader("unknown_class.assets", ms);
            var sf = new SerializedFile(reader, new AssetsManager());
            var info = Assert.Single(sf.m_Objects);

            // Warm up once before allocation measurement to eliminate one-time static init noise.
            _ = UnknownFormatFallback.InspectObject(sf, info, maxPreviewBytes: 64);

            long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
            var inspection = UnknownFormatFallback.InspectObject(sf, info, maxPreviewBytes: 64);
            long allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;

            Assert.Equal(4242L, inspection.PathId);
            Assert.Equal(unknownClassId, inspection.ClassId);
            Assert.Equal(ClassIDType.UnknownType, inspection.Type);
            Assert.Equal("2022.3.42f1", inspection.EngineVersion);
            Assert.Equal(info.byteStart, inspection.ByteStart);
            Assert.Equal((uint)payloadSize, inspection.ByteSize);
            Assert.Equal(AssetReadClassification.UndecodedType, inspection.Classification);
            Assert.False(inspection.HasTypeTree);
            Assert.Null(inspection.ParsedTypeTreeFields);
            Assert.Equal(64, inspection.PreviewBytes.Length);
            Assert.True(inspection.IsTruncatedPreview);
            Assert.Equal(payload.AsSpan(0, 64).ToArray(), inspection.PreviewBytes);
            Assert.Equal(Convert.ToHexStringLower(payload.AsSpan(0, 64)), inspection.HexPreview);
            Assert.Equal(Convert.ToBase64String(payload.AsSpan(0, 64)), inspection.Base64Preview);
            Assert.True(allocDelta < 64 * 1024, $"Expected bounded allocation << 1 MiB, allocated {allocDelta:N0} bytes.");

            // Verify summary & JSON export contain no fabricated fields.
            Assert.Contains("UndecodedType", inspection.ToSummaryString(), StringComparison.Ordinal);
            using var doc = JsonDocument.Parse(inspection.ToJson());
            Assert.Equal("UndecodedType", doc.RootElement.GetProperty("classification").GetString());
            Assert.True(doc.RootElement.GetProperty("isTruncatedPreview").GetBoolean());
            Assert.False(doc.RootElement.TryGetProperty("parsedTypeTreeFields", out _));

            // Out-of-bounds corrupt ObjectInfo must classify as CorruptData without throwing.
            var corruptInfo = new ObjectInfo
            {
                m_PathID = 9999L,
                classID = unknownClassId,
                byteStart = sf.reader.BaseStream.Length + 1024,
                byteSize = 128
            };
            var corruptInspection = UnknownFormatFallback.InspectObject(sf, corruptInfo, maxPreviewBytes: 64);
            Assert.Equal(AssetReadClassification.CorruptData, corruptInspection.Classification);
            Assert.Empty(corruptInspection.PreviewBytes);
            Assert.Null(corruptInspection.ParsedTypeTreeFields);
        }

        [Fact]
        public void UnknownFormatFallback_InspectTrailingUnknownBytes_PreservesExactTrailingSliceWithoutAdvancingReader()
        {
            var textPayload = EncodeTextAsset("partial_note", "known body");
            var trailingBytes = new byte[32];
            for (int i = 0; i < trailingBytes.Length; i++)
            {
                trailingBytes[i] = (byte)(0xA0 + i);
            }

            var combinedPayload = new byte[textPayload.Length + trailingBytes.Length];
            Buffer.BlockCopy(textPayload, 0, combinedPayload, 0, textPayload.Length);
            Buffer.BlockCopy(trailingBytes, 0, combinedPayload, textPayload.Length, trailingBytes.Length);

            var sfBytes = BuildFormat22SerializedFile(
                "2022.3.42f1",
                new[] { (PathId: 77L, ClassId: (int)ClassIDType.TextAsset, Payload: combinedPayload) });

            using var ms = new MemoryStream(sfBytes, writable: false);
            using var fileReader = new FileReader("trailing_bytes.assets", ms);
            var sf = new SerializedFile(fileReader, new AssetsManager());
            var info = Assert.Single(sf.m_Objects);
            var objReader = new ObjectReader(sf.reader, sf, info);
            objReader.Reset();

            var textAsset = new TextAsset(objReader);
            Assert.Equal("partial_note", textAsset.m_Name);
            Assert.Equal("known body", Encoding.UTF8.GetString(textAsset.m_Script));

            long posAfterBinaryRead = objReader.Position;
            Assert.Equal(info.byteStart + textPayload.Length, posAfterBinaryRead);

            // Capped preview (16 of 32 trailing bytes)
            var capped = UnknownFormatFallback.InspectTrailingUnknownBytes(objReader, info, maxPreviewBytes: 16);
            Assert.Equal(posAfterBinaryRead, objReader.Position); // reader position preserved
            Assert.True(capped.HasTrailingUnknownBytes);
            Assert.Equal(AssetReadClassification.UndecodedType, capped.Classification);
            Assert.Equal(textPayload.Length, capped.ConsumedBytes);
            Assert.Equal(posAfterBinaryRead, capped.SliceOffset);
            Assert.Equal(trailingBytes.Length, capped.SliceLength);
            Assert.True(capped.IsTruncatedPreview);
            Assert.Null(capped.ParsedTypeTreeFields);
            Assert.Equal(trailingBytes.AsSpan(0, 16).ToArray(), capped.PreviewBytes);
            Assert.Equal(Convert.ToHexStringLower(trailingBytes.AsSpan(0, 16)), capped.HexPreview);

            // Full preview (64 cap >= 32 trailing bytes)
            var full = UnknownFormatFallback.InspectTrailingUnknownBytes(objReader, info, maxPreviewBytes: 64);
            Assert.Equal(posAfterBinaryRead, objReader.Position);
            Assert.False(full.IsTruncatedPreview);
            Assert.Equal(trailingBytes, full.PreviewBytes);
            Assert.Equal(Convert.ToBase64String(trailingBytes), full.Base64Preview);

            // When positioned at exact object end, no trailing bytes remain.
            objReader.Position = info.byteStart + info.byteSize;
            var exact = UnknownFormatFallback.InspectTrailingUnknownBytes(objReader, info);
            Assert.False(exact.HasTrailingUnknownBytes);
            Assert.Equal(AssetReadClassification.Supported, exact.Classification);
            Assert.Equal(0, exact.SliceLength);
            Assert.Empty(exact.PreviewBytes);
        }

        // =========================================================================
        // 3. Split Files (.split0, .split1, .split2)
        // =========================================================================

        [Fact]
        public void SplitFiles_LoadFilesAndLoadFolder_ReassembleAndExportTextAndTexturePixelExact()
        {
            const string expectedScript = "Split archive payload verified across three segments.";
            var expectedRgba = BuildDistinctRgba4x4Pixels();

            var sfBytes = BuildFormat22SerializedFile(
                "2022.3.42f1",
                new[]
                {
                    (PathId: 101L, ClassId: (int)ClassIDType.TextAsset, Payload: EncodeTextAsset("split_doc", expectedScript)),
                    (PathId: 102L, ClassId: (int)ClassIDType.Texture2D, Payload: EncodeRgba32Texture2D_2022_3("split_tex", 4, 4, expectedRgba))
                });

            // Split into 3 non-uniform parts (.split0, .split1, .split2)
            int cut1 = sfBytes.Length / 3;
            int cut2 = (sfBytes.Length * 2) / 3;
            byte[] part0 = sfBytes.AsSpan(0, cut1).ToArray();
            byte[] part1 = sfBytes.AsSpan(cut1, cut2 - cut1).ToArray();
            byte[] part2 = sfBytes.AsSpan(cut2).ToArray();

            // 1) LoadFiles
            using (var dir1 = new TempDir())
            {
                string p0 = Path.Combine(dir1.Path, "level0.assets.split0");
                string p1 = Path.Combine(dir1.Path, "level0.assets.split1");
                string p2 = Path.Combine(dir1.Path, "level0.assets.split2");
                File.WriteAllBytes(p0, part0);
                File.WriteAllBytes(p1, part1);
                File.WriteAllBytes(p2, part2);

                using var manager = new AssetsManager();
                manager.LoadFiles(p0, p1, p2);
                AssertSplitAssetsExact(manager, expectedScript, expectedRgba);
            }

            // 2) LoadFolder
            using (var dir2 = new TempDir())
            {
                File.WriteAllBytes(Path.Combine(dir2.Path, "level1.assets.split0"), part0);
                File.WriteAllBytes(Path.Combine(dir2.Path, "level1.assets.split1"), part1);
                File.WriteAllBytes(Path.Combine(dir2.Path, "level1.assets.split2"), part2);

                using var manager = new AssetsManager();
                manager.LoadFolder(dir2.Path);
                AssertSplitAssetsExact(manager, expectedScript, expectedRgba);
            }
        }

        private static void AssertSplitAssetsExact(AssetsManager manager, string expectedScript, byte[] expectedRgba)
        {
            var sf = Assert.Single(manager.assetsFileList);

            var text = Assert.Single(sf.Objects.OfType<TextAsset>());
            Assert.Equal("split_doc", text.m_Name);
            Assert.Equal(expectedScript, Encoding.UTF8.GetString(text.m_Script));

            var texture = Assert.Single(sf.Objects.OfType<Texture2D>());
            Assert.Equal("split_tex", texture.m_Name);
            Assert.Equal(4, texture.m_Width);
            Assert.Equal(4, texture.m_Height);
            Assert.Equal(TextureFormat.RGBA32, texture.m_TextureFormat);
            Assert.Equal(expectedRgba, texture.image_data.GetData());

            using var pngStream = texture.ConvertToStream(ImageFormat.Png, flip: false, unpackNormalMap: false);
            Assert.NotNull(pngStream);
            AssertPngMatchesRgbaPixels(pngStream!.ToArray(), 4, 4, expectedRgba);
        }

        // =========================================================================
        // 4. Large > 4 GiB 64-bit Offsets (Format 22 SerializedFile & UnityFS BundleFile)
        // =========================================================================

        [Theory]
        [InlineData(0x1_0000_1000L, 0x200L)]   // m_DataOffset > 4 GiB, small relative byteStart
        [InlineData(0x100L, 0x1_0000_1000L)]   // small m_DataOffset, relative byteStart > 4 GiB
        public void SerializedFile_Format22_OffsetsAbove4GiB_SeekAndReadExactPayloadWithoutOverflow(
            long dataOffset,
            long relativeByteStart)
        {
            const string expectedText = "64-bit SerializedFile payload above 4 GiB boundary";
            var objectPayload = EncodeTextAsset("large_offset_doc", expectedText);
            long absoluteObjectOffset = dataOffset + relativeByteStart;
            long totalVirtualLength = absoluteObjectOffset + objectPayload.Length + 64L;
            Assert.True(absoluteObjectOffset > 0x1_0000_0000L);

            byte[] headerAndMetadata = BuildFormat22LargeOffsetHeaderAndMetadata(
                unityVersion: "2022.3.42f1",
                totalFileSize: totalVirtualLength,
                dataOffset: dataOffset,
                pathId: 9001L,
                classId: (int)ClassIDType.TextAsset,
                relativeByteStart: relativeByteStart,
                objectByteSize: (uint)objectPayload.Length);

            using var sparse = new SparseVirtualStream(
                totalVirtualLength,
                new (long Offset, byte[] Data)[]
                {
                    (0L, headerAndMetadata),
                    (absoluteObjectOffset, objectPayload)
                });

            long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
            using var fileReader = new FileReader("large_v22.assets", sparse);
            Assert.Equal(FileType.AssetsFile, fileReader.FileType);

            var sf = new SerializedFile(fileReader, new AssetsManager());
            Assert.Equal(SerializedFileFormatVersion.LargeFilesSupport, sf.header.m_Version);
            Assert.Equal(totalVirtualLength, sf.header.m_FileSize);
            Assert.Equal(dataOffset, sf.header.m_DataOffset);

            var info = Assert.Single(sf.m_Objects);
            Assert.Equal(9001L, info.m_PathID);
            Assert.Equal(absoluteObjectOffset, info.byteStart);
            Assert.Equal((uint)objectPayload.Length, info.byteSize);

            var objReader = new ObjectReader(sf.reader, sf, info);
            objReader.Reset();
            var textAsset = Assert.IsType<TextAsset>(AssetsManager.CreateObjectFromReader(objReader));
            Assert.Equal("large_offset_doc", textAsset.m_Name);
            Assert.Equal(expectedText, Encoding.UTF8.GetString(textAsset.m_Script));
            Assert.Equal(info.byteSize, objReader.Position - info.byteStart);

            // Conservative raw inspection must also work at > 4 GiB without cloning the sparse stream.
            var inspected = UnknownFormatFallback.InspectObject(sf, info, maxPreviewBytes: 32);
            Assert.Equal(AssetReadClassification.Supported, inspected.Classification);
            Assert.Equal(absoluteObjectOffset, inspected.ByteStart);
            Assert.Equal(objectPayload.AsSpan(0, 32).ToArray(), inspected.PreviewBytes);

            long allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
            Assert.True(sparse.MaxSeekOffset >= absoluteObjectOffset, $"Expected 64-bit seek >= 0x{absoluteObjectOffset:X}, got 0x{sparse.MaxSeekOffset:X}.");
            Assert.True(sparse.TotalBytesRead < 64 * 1024, $"Expected sparse read < 64 KiB, read {sparse.TotalBytesRead:N0} bytes.");
            Assert.True(allocDelta < 4 * 1024 * 1024, $"Expected low RAM allocation, allocated {allocDelta:N0} bytes.");
        }

        [Theory]
        [InlineData(6u)] // UnityFS v6 with sequential block offsets totaling > 4 GiB + BlocksInfoAtTheEnd
        [InlineData(9u)] // UnityFS v9 with explicit 64-bit compressedOffset > 4 GiB
        public void BundleFile_UnityFs_DirectoryAndBlockOffsetsAbove4GiB_ReadExactSerializedFileWithoutOverflow(uint bundleVersion)
        {
            const long fourGiBPlus4KiB = 0x1_0000_1000L; // 4,294,971,392 bytes
            const uint block256MiB = 0x1000_0000u;       // 256 MiB (within per-block decompression limit)
            const uint fourKiB = 0x1000u;

            string expectedText = $"UnityFS v{bundleVersion} payload at directory offset > 4 GiB";
            byte[] sfPayload = SyntheticSerializedFile.BuildTextAssets(
                new[] { (5001L, "bundle_large_doc", expectedText) },
                out _);

            // Compress the target SerializedFile block with LZ4 so decompression is also verified at > 4 GiB.
            byte[] compressedTargetBlock = new byte[LZ4Codec.MaximumOutputSize(sfPayload.Length)];
            int lz4Len = LZ4Codec.Encode(sfPayload, 0, sfPayload.Length, compressedTargetBlock, 0, compressedTargetBlock.Length);
            Assert.True(lz4Len > 0);
            Array.Resize(ref compressedTargetBlock, lz4Len);

            // Build 16 x 256 MiB + 4 KiB padding blocks summing to 4 GiB + 4 KiB, followed by the LZ4 target block at offset 0x1_0000_1000.
            var blockList = new List<(uint UncompressedSize, uint CompressedSize, ushort Flags, long CompressedOffset)>(18);
            long runningOffset = 0;
            for (int i = 0; i < 16; i++)
            {
                blockList.Add((block256MiB, block256MiB, (ushort)CompressionType.None, runningOffset));
                runningOffset += block256MiB;
            }
            blockList.Add((fourKiB, fourKiB, (ushort)CompressionType.None, runningOffset));
            runningOffset += fourKiB;
            Assert.Equal(fourGiBPlus4KiB, runningOffset);
            blockList.Add(((uint)sfPayload.Length, (uint)compressedTargetBlock.Length, (ushort)CompressionType.Lz4, fourGiBPlus4KiB));
            var blocks = blockList.ToArray();

            byte[] blocksInfoBytes = BuildUnityFsBlocksAndDirectoryInfo(
                bundleVersion,
                blocks,
                new (long Offset, long Size, uint Flags, string Path)[]
                {
                    (0L, fourGiBPlus4KiB, 0u, "CAB-large64/padding.resS"),
                    (fourGiBPlus4KiB, sfPayload.Length, 4u, "CAB-large64/data.assets")
                });

            // Header with BlocksInfoAtTheEnd so blocksInfo itself sits beyond 4 GiB at the tail of the virtual bundle!
            ArchiveFlags flags = ArchiveFlags.BlocksAndDirectoryInfoCombined | ArchiveFlags.BlocksInfoAtTheEnd;
            byte[] headerPrefix = BuildUnityFsHeaderPrefix(
                bundleVersion,
                unityVersion: "5.x.x",
                unityRevision: "2022.3.42f1",
                totalSizePlaceholder: 0L,
                compressedBlocksInfoSize: (uint)blocksInfoBytes.Length,
                uncompressedBlocksInfoSize: (uint)blocksInfoBytes.Length,
                flags: flags,
                out int sizeFieldOffset);

            long dataStartOffset = headerPrefix.Length;
            long targetBlockFileOffset = dataStartOffset + fourGiBPlus4KiB;
            long blocksInfoFileOffset = targetBlockFileOffset + compressedTargetBlock.Length;
            long totalBundleSize = blocksInfoFileOffset + blocksInfoBytes.Length;
            BinaryPrimitives.WriteInt64BigEndian(headerPrefix.AsSpan(sizeFieldOffset, 8), totalBundleSize);

            using var sparse = new SparseVirtualStream(
                totalBundleSize,
                new (long Offset, byte[] Data)[]
                {
                    (0L, headerPrefix),
                    (targetBlockFileOffset, compressedTargetBlock),
                    (blocksInfoFileOffset, blocksInfoBytes)
                });

            long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
            using var fileReader = new FileReader($"large_v{bundleVersion}.bundle", sparse);
            Assert.Equal(FileType.BundleFile, fileReader.FileType);

            using var bundle = new BundleFile(
                fileReader,
                decompressionCache: null,
                allowParallelDecompression: false,
                lowMemoryThresholdOverride: null,
                serializedFilesOnly: true,
                lazyBlockDecompression: false);

            Assert.Equal(totalBundleSize, bundle.m_Header.size);
            Assert.True(bundle.UsedPartialDecompression);
            Assert.Equal(1, bundle.DecompressedBlockCount);

            var entry = Assert.Single(bundle.fileList);
            Assert.Equal("CAB-large64/data.assets", entry.path);
            Assert.Equal(sfPayload.Length, entry.stream.Length);

            using var entryReader = new FileReader(entry.fileName, entry.stream);
            var sf = new SerializedFile(entryReader, new AssetsManager());
            var info = Assert.Single(sf.m_Objects);
            var objReader = new ObjectReader(sf.reader, sf, info);
            var textAsset = Assert.IsType<TextAsset>(AssetsManager.CreateObjectFromReader(objReader));
            Assert.Equal("bundle_large_doc", textAsset.m_Name);
            Assert.Equal(expectedText, Encoding.UTF8.GetString(textAsset.m_Script));

            long allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
            Assert.True(sparse.MaxSeekOffset >= blocksInfoFileOffset, $"Expected 64-bit seek >= 0x{blocksInfoFileOffset:X}, got 0x{sparse.MaxSeekOffset:X}.");
            Assert.True(sparse.TotalBytesRead < 64 * 1024, $"Expected sparse read < 64 KiB, read {sparse.TotalBytesRead:N0} bytes.");
            Assert.True(allocDelta < 4 * 1024 * 1024, $"Expected low RAM allocation, allocated {allocDelta:N0} bytes.");
        }

        // =========================================================================
        // 5. Compressed Mesh & Humanoid AnimationClip Edge Cases
        // =========================================================================

        [Fact]
        public void Mesh_CompressedMeshWithPackedAttributesVertexColorsAndFourBoneSkin_DecompressesAccurately()
        {
            // 3 vertices forming one triangle
            float[] expectedVertices =
            {
                0.0f, 0.0f, 0.0f,
                2.0f, 0.5f, -1.0f,
                -1.0f, 3.0f, 1.5f
            };
            float[] expectedUv0 =
            {
                0.0f, 0.0f,
                1.0f, 0.25f,
                0.5f, 1.0f
            };
            // Normals: (0,0,+1), (0.6,0,-0.8), (0,-0.6,+0.8) -> stored as (x,y) + zSign (1, 0, 1)
            float[] expectedNormalXY = { 0.0f, 0.0f, 0.6f, 0.0f, 0.0f, -0.6f };
            int[] normalSigns = { 1, 0, 1 };
            // Tangents: (1,0,0,+1), (0,1,0,-1), (0.6,0,-0.8,+1) -> stored as (x,y) + (zSign, wSign)
            float[] expectedTangentXY = { 1.0f, 0.0f, 0.0f, 1.0f, 0.6f, 0.0f };
            int[] tangentSigns = { 1, 1, 1, 0, 0, 1 };
            // RGBA float vertex colors (3 vertices * 4 channels = 12 floats)
            float[] expectedColors =
            {
                1.0f, 0.0f, 0.0f, 1.0f,
                0.0f, 1.0f, 0.0f, 0.5f,
                0.0f, 0.0f, 1.0f, 1.0f
            };
            // Skinning weights quantized in 1/31 units:
            //   v0: 1-bone sum == 31 -> [31] with bone [0]
            //   v1: 2-bone sum == 31 -> [20, 11] with bones [1, 2]
            //   v2: 4-bone (j==3 implicit 4th weight = 31 - (10+8+7) = 6) -> [10, 8, 7] with bones [0, 1, 2, 3]
            int[] packedWeights = { 31, 20, 11, 10, 8, 7 };
            int[] packedBoneIndices = { 0, 1, 2, 0, 1, 2, 3 };
            int[] packedTriangles = { 0, 1, 2 };

            byte[] meshPayload = EncodeCompressedMesh_2022_3(
                name: "compressed_skinned_tri",
                vertices: expectedVertices,
                uv0: expectedUv0,
                normalXY: expectedNormalXY,
                normalSigns: normalSigns,
                tangentXY: expectedTangentXY,
                tangentSigns: tangentSigns,
                floatColors: expectedColors,
                weights: packedWeights,
                boneIndices: packedBoneIndices,
                triangles: packedTriangles);

            var sfBytes = BuildFormat22SerializedFile(
                "2022.3.42f1",
                new[] { (PathId: 301L, ClassId: (int)ClassIDType.Mesh, Payload: meshPayload) });

            using var ms = new MemoryStream(sfBytes, writable: false);
            using var fileReader = new FileReader("compressed_mesh.assets", ms);
            var sf = new SerializedFile(fileReader, new AssetsManager());
            var info = Assert.Single(sf.m_Objects);
            var objReader = new ObjectReader(sf.reader, sf, info);
            objReader.Reset();

            var mesh = new Mesh(objReader);
            Assert.Equal(info.byteSize, objReader.Position - info.byteStart);
            mesh.EnsureProcessed();

            Assert.Equal("compressed_skinned_tri", mesh.m_Name);
            Assert.Equal(3, mesh.m_VertexCount);
            Assert.NotNull(mesh.m_Vertices);
            Assert.Equal(9, mesh.m_Vertices!.Length);
            for (int i = 0; i < expectedVertices.Length; i++)
            {
                Assert.InRange(MathF.Abs(mesh.m_Vertices[i] - expectedVertices[i]), 0f, 1e-3f);
            }

            Assert.Equal(6, mesh.m_UV0.Length);
            for (int i = 0; i < expectedUv0.Length; i++)
            {
                Assert.InRange(MathF.Abs(mesh.m_UV0[i] - expectedUv0[i]), 0f, 1e-3f);
            }

            Assert.NotNull(mesh.m_Normals);
            Assert.Equal(9, mesh.m_Normals!.Length);
            AssertVector3Near(new Vector3(0f, 0f, 1f), mesh.m_Normals, 0, 1e-3f);
            AssertVector3Near(new Vector3(0.6f, 0f, -0.8f), mesh.m_Normals, 3, 1e-3f);
            AssertVector3Near(new Vector3(0f, -0.6f, 0.8f), mesh.m_Normals, 6, 1e-3f);

            Assert.NotNull(mesh.m_Tangents);
            Assert.Equal(12, mesh.m_Tangents!.Length);
            Assert.Equal(1f, mesh.m_Tangents[3]);
            Assert.Equal(-1f, mesh.m_Tangents[7]);
            Assert.InRange(MathF.Abs(mesh.m_Tangents[10] - (-0.8f)), 0f, 1e-3f);
            Assert.Equal(1f, mesh.m_Tangents[11]);

            Assert.NotNull(mesh.m_Colors);
            Assert.Equal(12, mesh.m_Colors!.Length);
            for (int i = 0; i < expectedColors.Length; i++)
            {
                Assert.InRange(MathF.Abs(mesh.m_Colors[i] - expectedColors[i]), 0f, 1e-2f);
            }

            Assert.NotNull(mesh.m_Skin);
            Assert.Equal(3, mesh.m_Skin!.Length);

            // Vertex 0: 1-bone weight = 1.0
            Assert.Equal(new[] { 0, 0, 0, 0 }, mesh.m_Skin[0].boneIndex);
            Assert.InRange(MathF.Abs(mesh.m_Skin[0].weight[0] - 1.0f), 0f, 1e-5f);
            Assert.Equal(0f, mesh.m_Skin[0].weight[1]);

            // Vertex 1: 2-bone weights = 20/31 and 11/31
            Assert.Equal(new[] { 1, 2, 0, 0 }, mesh.m_Skin[1].boneIndex);
            Assert.InRange(MathF.Abs(mesh.m_Skin[1].weight[0] - 20f / 31f), 0f, 1e-5f);
            Assert.InRange(MathF.Abs(mesh.m_Skin[1].weight[1] - 11f / 31f), 0f, 1e-5f);
            Assert.Equal(0f, mesh.m_Skin[1].weight[2]);

            // Vertex 2: 4-bone weights with implicit 4th weight = 6/31
            Assert.Equal(new[] { 0, 1, 2, 3 }, mesh.m_Skin[2].boneIndex);
            Assert.InRange(MathF.Abs(mesh.m_Skin[2].weight[0] - 10f / 31f), 0f, 1e-5f);
            Assert.InRange(MathF.Abs(mesh.m_Skin[2].weight[1] - 8f / 31f), 0f, 1e-5f);
            Assert.InRange(MathF.Abs(mesh.m_Skin[2].weight[2] - 7f / 31f), 0f, 1e-5f);
            Assert.InRange(MathF.Abs(mesh.m_Skin[2].weight[3] - 6f / 31f), 0f, 1e-5f);

            Assert.Equal(new uint[] { 0, 1, 2 }, mesh.m_Indices.ToArray());
        }

        [Fact]
        public void AnimationClip_StreamedDenseConstantCurvesAndHumanoidEdgeCases_ExportValidYamlWithoutNaNOrInfinity()
        {
            // Known bone hash + intentionally missing/out-of-range bone hash
            const uint knownBoneHash = 0x11223344u;
            const uint unknownBoneHash = 0xCAFEBABEu;
            const uint blendShapeHash = 0x55667788u;

            // Curve slots layout:
            //   0..2: StreamedClip (Transform Position of knownBoneHash, with stepped tangent coeff=[0,0,0,v] and smooth cubic)
            //   3..5: DenseClip    (Transform Scale of unknownBoneHash, 2 frames)
            //   6:    ConstantClip (SkinnedMeshRenderer blendShape on unknownBoneHash)
            //   7:    StreamedClip (Humanoid Spine Z muscle curve with stepped tangent)
            //   8:    DenseClip    (Humanoid Spine Y muscle curve, 2 frames)
            //   9:    ConstantClip (Humanoid Spine X muscle curve)
            // Also includes:
            //   - a zero-keyframe legacy m_PositionCurves entry
            //   - Humanoid m_IndexArray entries with -1 (unanimated) and out-of-range curve index 999
            byte[] clipPayload = EncodeSyntheticAnimationClip_2022_3(
                name: "edge_case_humanoid_clip",
                knownBoneHash: knownBoneHash,
                unknownBoneHash: unknownBoneHash,
                blendShapeHash: blendShapeHash,
                includeEmptyClipVariant: false);

            byte[] emptyClipPayload = EncodeSyntheticAnimationClip_2022_3(
                name: "zero_keyframe_clip",
                knownBoneHash: knownBoneHash,
                unknownBoneHash: unknownBoneHash,
                blendShapeHash: blendShapeHash,
                includeEmptyClipVariant: true);

            byte[] avatarPayload = EncodeMinimalHumanoidAvatar_2022_3("edge_case_avatar", knownBoneHash);

            var sfBytes = BuildFormat22SerializedFile(
                "2022.3.42f1",
                new[]
                {
                    (PathId: 401L, ClassId: (int)ClassIDType.AnimationClip, Payload: clipPayload),
                    (PathId: 402L, ClassId: (int)ClassIDType.AnimationClip, Payload: emptyClipPayload),
                    (PathId: 403L, ClassId: (int)ClassIDType.Avatar, Payload: avatarPayload)
                });

            using var ms = new MemoryStream(sfBytes, writable: false);
            using var fileReader = new FileReader("anim_edge_cases.assets", ms);
            var sf = new SerializedFile(fileReader, new AssetsManager());

            var clipInfo = sf.m_Objects[0];
            var clipReader = new ObjectReader(sf.reader, sf, clipInfo);
            clipReader.Reset();
            var clip = new AnimationClip(clipReader);
            Assert.Equal(clipInfo.byteSize, clipReader.Position - clipInfo.byteStart);

            var emptyInfo = sf.m_Objects[1];
            var emptyReader = new ObjectReader(sf.reader, sf, emptyInfo);
            emptyReader.Reset();
            var emptyClip = new AnimationClip(emptyReader);
            Assert.Equal(emptyInfo.byteSize, emptyReader.Position - emptyInfo.byteStart);

            var avatarInfo = sf.m_Objects[2];
            var avatarReader = new ObjectReader(sf.reader, sf, avatarInfo);
            avatarReader.Reset();
            var avatar = new Avatar(avatarReader);
            Assert.Equal(avatarInfo.byteSize, avatarReader.Position - avatarInfo.byteStart);

            // Verify StreamedClip stepped tangent calculation yields +Infinity internally without crashing evaluator or YAML exporter.
            var streamedFrames = clip.m_MuscleClip!.m_Clip.m_StreamedClip.ReadData();
            Assert.Equal(4, streamedFrames.Count);
            Assert.True(float.IsPositiveInfinity(streamedFrames[2].keyList[0].inSlope));

            // Verify HumanoidMuscleDecoder handles stepped/streamed + dense + constant + out-of-range m_IndexArray cleanly.
            var decodedTracks = HumanoidMuscleDecoder.DecodeHumanoidClip(clip, avatar);
            var spineTrack = Assert.Single(decodedTracks);
            Assert.Equal("Hips/Spine", spineTrack.BonePath);
            Assert.NotEmpty(spineTrack.Rotations);
            foreach (var kf in spineTrack.Rotations)
            {
                Assert.True(float.IsFinite(kf.time));
                Assert.True(float.IsFinite(kf.value.X) && float.IsFinite(kf.value.Y) && float.IsFinite(kf.value.Z) && float.IsFinite(kf.value.W));
                float normSq = kf.value.X * kf.value.X + kf.value.Y * kf.value.Y + kf.value.Z * kf.value.Z + kf.value.W * kf.value.W;
                Assert.InRange(normSq, 0.999f, 1.001f);
            }

            // Zero-keyframe Humanoid clip must decode cleanly with zero tracks and no exceptions.
            Assert.Empty(HumanoidMuscleDecoder.DecodeHumanoidClip(emptyClip, avatar));

            // Verify .anim YAML export for BOTH the combined clip and the zero-keyframe clip.
            using var temp = new TempDir();
            var boneHashes = new Dictionary<uint, string> { [knownBoneHash] = "Hips/Spine" };
            var morphNames = new Dictionary<uint, string>();

            string animPath = Path.Combine(temp.Path, "edge_case_humanoid_clip.anim");
            Assert.True(AssetExportHelper.ExportAnimationClipToFile(clip, animPath, boneHashes, morphNames));
            string yaml = File.ReadAllText(animPath, Encoding.UTF8);

            Assert.StartsWith("%YAML 1.1", yaml, StringComparison.Ordinal);
            Assert.Contains("AnimationClip:", yaml, StringComparison.Ordinal);
            Assert.Contains("m_Name: edge_case_humanoid_clip", yaml, StringComparison.Ordinal);
            Assert.Contains("path: Hips/Spine", yaml, StringComparison.Ordinal);
            Assert.Contains($"path: unknown_{unknownBoneHash}", yaml, StringComparison.Ordinal);
            Assert.Contains($"attribute: blendShape.unknown_{blendShapeHash}", yaml, StringComparison.Ordinal);
            AssertYamlContainsNoNonFiniteNumbers(yaml);

            string emptyAnimPath = Path.Combine(temp.Path, "zero_keyframe_clip.anim");
            Assert.True(AssetExportHelper.ExportAnimationClipToFile(emptyClip, emptyAnimPath, boneHashes, morphNames));
            string emptyYaml = File.ReadAllText(emptyAnimPath, Encoding.UTF8);
            Assert.StartsWith("%YAML 1.1", emptyYaml, StringComparison.Ordinal);
            Assert.Contains("m_Name: zero_keyframe_clip", emptyYaml, StringComparison.Ordinal);
            AssertYamlContainsNoNonFiniteNumbers(emptyYaml);
        }

        private static void AssertYamlContainsNoNonFiniteNumbers(string yaml)
        {
            Assert.DoesNotContain("∞", yaml, StringComparison.Ordinal);
            var match = System.Text.RegularExpressions.Regex.Match(
                yaml,
                @"(?<![A-Za-z_])(?:NaN|[-+]?Infinity|[-+]?\.inf|\.nan)(?![A-Za-z_])",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
            Assert.False(match.Success, $"Found non-finite numeric token '{match.Value}' in exported .anim YAML.");
        }

        // =========================================================================
        // Synthetic Builders & Helpers
        // =========================================================================

        private static TypeTree BuildTypeTree(params (int Level, string Type, string Name, int ByteSize, int TypeFlags, int MetaFlag)[] nodes)
        {
            var tree = new TypeTree();
            for (int i = 0; i < nodes.Length; i++)
            {
                var n = nodes[i];
                tree.m_Nodes.Add(new TypeTreeNode
                {
                    m_Level = n.Level,
                    m_Type = n.Type,
                    m_Name = n.Name,
                    m_ByteSize = n.ByteSize,
                    m_Index = i,
                    m_TypeFlags = n.TypeFlags,
                    m_Version = 1,
                    m_MetaFlag = n.MetaFlag
                });
            }
            return tree;
        }

        private static byte[] EncodeTextAsset(string name, string script)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            WriteAlignedString(bw, name);
            WriteAlignedString(bw, script);
            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] EncodeRgba32Texture2D_2022_3(string name, int width, int height, byte[] rgbaBytes)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            // NamedObject
            WriteAlignedString(bw, name);
            // Texture (2022.3: m_ForcedFallbackFormat, m_DownscaleFallback, m_IsAlphaChannelOptional, align)
            bw.Write(4);     // m_ForcedFallbackFormat
            bw.Write(false); // m_DownscaleFallback
            bw.Write(false); // m_IsAlphaChannelOptional
            Align4(bw);
            // Texture2D (2022.3)
            bw.Write(width);
            bw.Write(height);
            bw.Write(rgbaBytes.Length); // m_CompleteImageSize
            bw.Write(0);                // m_MipsStripped
            bw.Write((int)TextureFormat.RGBA32);
            bw.Write(1);     // m_MipCount
            bw.Write(true);  // m_IsReadable
            bw.Write(false); // m_IsPreProcessed
            bw.Write(false); // m_IgnoreMipmapLimit
            Align4(bw);
            WriteAlignedString(bw, string.Empty); // m_MipmapLimitGroupName
            bw.Write(false); // m_StreamingMipmaps
            Align4(bw);
            bw.Write(0);     // m_StreamingMipmapsPriority
            bw.Write(1);     // m_ImageCount
            bw.Write(2);     // m_TextureDimension (2D)
            // GLTextureSettings (2017+)
            bw.Write(1);     // m_FilterMode
            bw.Write(1);     // m_Aniso
            bw.Write(0f);    // m_MipBias
            bw.Write(0);     // m_WrapU
            bw.Write(0);     // m_WrapV
            bw.Write(0);     // m_WrapW
            bw.Write(0);     // m_LightmapFormat
            bw.Write(1);     // m_ColorSpace
            bw.Write(0);     // m_PlatformBlob length
            Align4(bw);
            bw.Write(rgbaBytes.Length);
            bw.Write(rgbaBytes);
            Align4(bw);
            // StreamingInfo (2020+: int64 offset, uint32 size, aligned string path)
            bw.Write(0L);
            bw.Write(0u);
            WriteAlignedString(bw, string.Empty);
            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] BuildDistinctRgba4x4Pixels()
        {
            var pixels = new byte[4 * 4 * 4];
            for (int y = 0; y < 4; y++)
            {
                for (int x = 0; x < 4; x++)
                {
                    int idx = (y * 4 + x) * 4;
                    pixels[idx + 0] = (byte)(30 + x * 60);
                    pixels[idx + 1] = (byte)(25 + y * 65);
                    pixels[idx + 2] = (byte)(200 - (x + y) * 20);
                    pixels[idx + 3] = 255;
                }
            }
            return pixels;
        }

        private static void AssertPngMatchesRgbaPixels(byte[] pngBytes, int width, int height, byte[] expectedRgba)
        {
            using var bitmap = SKBitmap.Decode(pngBytes);
            Assert.NotNull(bitmap);
            Assert.Equal(width, bitmap!.Width);
            Assert.Equal(height, bitmap.Height);
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    var px = bitmap.GetPixel(x, y);
                    int idx = (y * width + x) * 4;
                    Assert.Equal(expectedRgba[idx + 0], px.Red);
                    Assert.Equal(expectedRgba[idx + 1], px.Green);
                    Assert.Equal(expectedRgba[idx + 2], px.Blue);
                    Assert.Equal(expectedRgba[idx + 3], px.Alpha);
                }
            }
        }

        private static byte[] BuildFormat22SerializedFile(
            string unityVersion,
            IReadOnlyList<(long PathId, int ClassId, byte[] Payload)> objects)
        {
            const int headerSize = 48;
            var distinctClasses = objects.Select(o => o.ClassId).Distinct().ToList();
            var classToTypeIndex = distinctClasses
                .Select((cid, idx) => (cid, idx))
                .ToDictionary(x => x.cid, x => x.idx);

            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            bw.Write(new byte[headerSize]);
            bw.Write(Encoding.ASCII.GetBytes(unityVersion + "\0"));
            bw.Write((int)BuildTarget.StandaloneWindows64);
            bw.Write(false); // m_EnableTypeTree

            bw.Write(distinctClasses.Count);
            foreach (int classId in distinctClasses)
            {
                bw.Write(classId);
                bw.Write(false);     // m_IsStrippedType
                bw.Write((short)-1); // m_ScriptTypeIndex
                if (classId == 114)
                {
                    bw.Write(new byte[16]); // m_ScriptID
                }
                bw.Write(new byte[16]); // m_OldTypeHash
            }

            bw.Write(objects.Count);
            long relStart = 0;
            foreach (var obj in objects)
            {
                Align4(bw);
                bw.Write(obj.PathId);
                bw.Write(relStart);
                bw.Write((uint)obj.Payload.Length);
                bw.Write(classToTypeIndex[obj.ClassId]);
                relStart += (obj.Payload.Length + 7L) & ~7L;
            }

            bw.Write(0); // m_ScriptTypes
            bw.Write(0); // m_Externals
            bw.Write(0); // m_RefTypes
            bw.Write((byte)0); // userInformation
            uint metadataSize = (uint)(ms.Position - headerSize);

            while (ms.Position % 16 != 0)
            {
                bw.Write((byte)0);
            }
            long dataOffset = ms.Position;

            foreach (var obj in objects)
            {
                bw.Write(obj.Payload);
                while ((ms.Position - dataOffset) % 8 != 0)
                {
                    bw.Write((byte)0);
                }
            }

            bw.Flush();
            var bytes = ms.ToArray();
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8, 4), (uint)SerializedFileFormatVersion.LargeFilesSupport);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20, 4), metadataSize);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24, 8), bytes.Length);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32, 8), dataOffset);
            return bytes;
        }

        private static byte[] BuildFormat22LargeOffsetHeaderAndMetadata(
            string unityVersion,
            long totalFileSize,
            long dataOffset,
            long pathId,
            int classId,
            long relativeByteStart,
            uint objectByteSize)
        {
            const int headerSize = 48;
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            bw.Write(new byte[headerSize]);
            bw.Write(Encoding.ASCII.GetBytes(unityVersion + "\0"));
            bw.Write((int)BuildTarget.StandaloneWindows64);
            bw.Write(false); // m_EnableTypeTree

            bw.Write(1); // type count
            bw.Write(classId);
            bw.Write(false);
            bw.Write((short)-1);
            bw.Write(new byte[16]); // m_OldTypeHash

            bw.Write(1); // object count
            Align4(bw);
            bw.Write(pathId);
            bw.Write(relativeByteStart);
            bw.Write(objectByteSize);
            bw.Write(0); // type index

            bw.Write(0); // script types
            bw.Write(0); // externals
            bw.Write(0); // ref types
            bw.Write((byte)0); // userInformation
            uint metadataSize = (uint)(ms.Position - headerSize);
            bw.Flush();

            var bytes = ms.ToArray();
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8, 4), (uint)SerializedFileFormatVersion.LargeFilesSupport);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20, 4), metadataSize);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24, 8), totalFileSize);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32, 8), dataOffset);
            return bytes;
        }

        private static byte[] BuildUnityFsBlocksAndDirectoryInfo(
            uint bundleVersion,
            IReadOnlyList<(uint UncompressedSize, uint CompressedSize, ushort Flags, long CompressedOffset)> blocks,
            IReadOnlyList<(long Offset, long Size, uint Flags, string Path)> nodes)
        {
            using var ms = new MemoryStream();
            ms.Write(new byte[16]); // uncompressedDataHash
            WriteInt32BE(ms, blocks.Count);
            foreach (var b in blocks)
            {
                WriteUInt32BE(ms, b.UncompressedSize);
                WriteUInt32BE(ms, b.CompressedSize);
                WriteUInt16BE(ms, b.Flags);
                if (bundleVersion == 9)
                {
                    WriteInt64BE(ms, b.CompressedOffset);
                }
            }
            WriteInt32BE(ms, nodes.Count);
            foreach (var n in nodes)
            {
                WriteInt64BE(ms, n.Offset);
                WriteInt64BE(ms, n.Size);
                WriteUInt32BE(ms, n.Flags);
                ms.Write(Encoding.UTF8.GetBytes(n.Path));
                ms.WriteByte(0);
            }
            return ms.ToArray();
        }

        private static byte[] BuildUnityFsHeaderPrefix(
            uint bundleVersion,
            string unityVersion,
            string unityRevision,
            long totalSizePlaceholder,
            uint compressedBlocksInfoSize,
            uint uncompressedBlocksInfoSize,
            ArchiveFlags flags,
            out int sizeFieldOffset)
        {
            using var ms = new MemoryStream();
            ms.Write(Encoding.ASCII.GetBytes("UnityFS\0"));
            WriteUInt32BE(ms, bundleVersion);
            ms.Write(Encoding.ASCII.GetBytes(unityVersion + "\0"));
            ms.Write(Encoding.ASCII.GetBytes(unityRevision + "\0"));
            sizeFieldOffset = (int)ms.Position;
            WriteInt64BE(ms, totalSizePlaceholder);
            WriteUInt32BE(ms, compressedBlocksInfoSize);
            WriteUInt32BE(ms, uncompressedBlocksInfoSize);
            WriteUInt32BE(ms, (uint)flags);
            if (bundleVersion >= 7)
            {
                while (ms.Position % 16 != 0)
                {
                    ms.WriteByte(0);
                }
            }
            return ms.ToArray();
        }

        private static byte[] EncodeCompressedMesh_2022_3(
            string name,
            float[] vertices,
            float[] uv0,
            float[] normalXY,
            int[] normalSigns,
            float[] tangentXY,
            int[] tangentSigns,
            float[] floatColors,
            int[] weights,
            int[] boneIndices,
            int[] triangles)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

            WriteAlignedString(bw, name);

            // m_SubMeshes (1 triangle submesh)
            bw.Write(1);
            bw.Write(0u); // firstByte
            bw.Write((uint)triangles.Length); // indexCount
            bw.Write((int)GfxPrimitiveType.Triangles);
            bw.Write(0u); // baseVertex
            bw.Write(0u); // firstVertex
            bw.Write((uint)(vertices.Length / 3)); // vertexCount
            WriteAabb(bw, Vector3.Zero, Vector3.One);

            // m_Shapes (empty BlendShapeData)
            bw.Write(0); // vertices
            bw.Write(0); // shapes
            bw.Write(0); // channels
            bw.Write(0); // fullWeights

            // m_BindPose (empty), m_BoneNameHashes (empty), m_RootBoneNameHash
            bw.Write(0);
            bw.Write(0);
            bw.Write(0u);

            // 2019+: m_BonesAABB (empty), m_VariableBoneCountWeights (empty)
            bw.Write(0);
            bw.Write(0);

            // m_MeshCompression, m_IsReadable, m_KeepVertices, m_KeepIndices + align
            bw.Write((byte)1);
            bw.Write(true);
            bw.Write(true);
            bw.Write(true);
            Align4(bw);

            // m_IndexFormat (16-bit), empty m_IndexBuffer (indices come from m_CompressedMesh.m_Triangles)
            bw.Write(0);
            bw.Write(0);

            // m_VertexData (empty; data comes from m_CompressedMesh)
            bw.Write(0u); // m_VertexCount
            bw.Write(0);  // m_ChannelsSize
            bw.Write(0);  // m_DataSize length
            Align4(bw);

            // m_CompressedMesh (Unity 5+)
            WritePackedFloatVector(bw, vertices, bitSize: 16);
            WritePackedFloatVector(bw, uv0, bitSize: 16);
            WritePackedFloatVector(bw, normalXY, bitSize: 16);
            WritePackedFloatVector(bw, tangentXY, bitSize: 16);
            WritePackedIntVector(bw, weights, bitSize: 5);
            WritePackedIntVector(bw, normalSigns, bitSize: 1);
            WritePackedIntVector(bw, tangentSigns, bitSize: 1);
            WritePackedFloatVector(bw, floatColors, bitSize: 8);
            WritePackedIntVector(bw, boneIndices, bitSize: 4);
            WritePackedIntVector(bw, triangles, bitSize: 2);
            bw.Write(0x05u); // m_UVInfo: channel 0 exists (4) | dim 2 (2 - 1 = 1) => 5

            // m_LocalAABB, m_MeshUsageFlags, m_CookingOptions (2022.1+)
            WriteAabb(bw, Vector3.Zero, Vector3.One);
            bw.Write(0); // m_MeshUsageFlags
            bw.Write(0); // m_CookingOptions

            // m_BakedConvexCollisionMesh, m_BakedTriangleCollisionMesh
            bw.Write(0);
            Align4(bw);
            bw.Write(0);
            Align4(bw);

            // m_MeshMetrics (2018.2+), align, m_StreamData (2020+)
            bw.Write(1f);
            bw.Write(1f);
            Align4(bw);
            bw.Write(0L);
            bw.Write(0u);
            WriteAlignedString(bw, string.Empty);

            bw.Flush();
            return ms.ToArray();
        }

        private static void WritePackedFloatVector(BinaryWriter bw, float[] values, byte bitSize)
        {
            if (values.Length == 0)
            {
                bw.Write(0u);
                bw.Write(0f);
                bw.Write(0f);
                bw.Write(0);
                Align4(bw);
                bw.Write((byte)0);
                Align4(bw);
                return;
            }

            float min = values.Min();
            float max = values.Max();
            float range = Math.Max(max - min, 1e-4f);
            uint maxQuant = bitSize == 32 ? uint.MaxValue : (1u << bitSize) - 1u;

            var quantized = new int[values.Length];
            for (int i = 0; i < values.Length; i++)
            {
                double normalized = Math.Clamp((values[i] - min) / range, 0.0, 1.0);
                quantized[i] = (int)Math.Round(normalized * maxQuant);
            }

            byte[] packed = PackUnsignedBits(quantized, bitSize);
            bw.Write((uint)values.Length);
            bw.Write(range);
            bw.Write(min);
            bw.Write(packed.Length);
            bw.Write(packed);
            Align4(bw);
            bw.Write(bitSize);
            Align4(bw);
        }

        private static void WritePackedIntVector(BinaryWriter bw, int[] values, byte bitSize)
        {
            byte[] packed = PackUnsignedBits(values, bitSize);
            bw.Write((uint)values.Length);
            bw.Write(packed.Length);
            bw.Write(packed);
            Align4(bw);
            bw.Write(bitSize);
            Align4(bw);
        }

        private static byte[] PackUnsignedBits(int[] values, int bitSize)
        {
            if (values.Length == 0 || bitSize == 0)
            {
                return Array.Empty<byte>();
            }

            int byteCount = (values.Length * bitSize + 7) / 8;
            var data = new byte[byteCount];
            int bytePos = 0;
            int bitPos = 0;

            foreach (int raw in values)
            {
                uint val = (uint)raw;
                int bitsWritten = 0;
                while (bitsWritten < bitSize)
                {
                    int chunk = Math.Min(bitSize - bitsWritten, 8 - bitPos);
                    uint mask = (1u << chunk) - 1u;
                    data[bytePos] |= (byte)(((val >> bitsWritten) & mask) << bitPos);
                    bitPos += chunk;
                    bitsWritten += chunk;
                    if (bitPos == 8)
                    {
                        bytePos++;
                        bitPos = 0;
                    }
                }
            }

            return data;
        }

        private static byte[] EncodeSyntheticAnimationClip_2022_3(
            string name,
            uint knownBoneHash,
            uint unknownBoneHash,
            uint blendShapeHash,
            bool includeEmptyClipVariant)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

            WriteAlignedString(bw, name);
            bw.Write(false); // m_Legacy
            bw.Write(false); // m_Compressed
            bw.Write(true);  // m_UseHighQualityCurve
            Align4(bw);

            bw.Write(0); // m_RotationCurves
            bw.Write(0); // m_CompressedRotationCurves
            bw.Write(0); // m_EulerCurves

            // Include a zero-keyframe legacy m_PositionCurves entry to test empty-curve handling.
            bw.Write(1);
            bw.Write(0); // 0 keyframes
            bw.Write(2); // m_PreInfinity
            bw.Write(2); // m_PostInfinity
            bw.Write(4); // m_RotationOrder
            WriteAlignedString(bw, "EmptyTrack");

            bw.Write(0); // m_ScaleCurves
            bw.Write(0); // m_FloatCurves
            bw.Write(0); // m_PPtrCurves

            bw.Write(30f); // m_SampleRate
            bw.Write(0);   // m_WrapMode
            WriteAabb(bw, Vector3.Zero, Vector3.One);

            // m_MuscleClipSize (placeholder) + ClipMuscleConstant
            bw.Write(0u);
            WriteDefaultHumanPose(bw);
            WriteIdentityXForm(bw); // m_StartX
            WriteIdentityXForm(bw); // m_StopX
            WriteIdentityXForm(bw); // m_LeftFootStartX
            WriteIdentityXForm(bw); // m_RightFootStartX
            WriteVector3(bw, Vector3.Zero); // m_AverageSpeed

            if (includeEmptyClipVariant)
            {
                // Empty StreamedClip, DenseClip (0 frames), ConstantClip (empty)
                bw.Write(0);  // streamed data count
                bw.Write(0u); // streamed curveCount
                bw.Write(0);  // dense frameCount
                bw.Write(0u); // dense curveCount
                bw.Write(30f);
                bw.Write(0f);
                bw.Write(0);  // dense sampleArray
                bw.Write(0);  // constant data count
            }
            else
            {
                // StreamedClip: 4 curves (0,1,2 = Transform pos; 3 = Spine Z muscle)
                // 4 frames: sentinel(-3.4e38), t=0.0 (stepped coeff=[0,0,0,v]), t=0.5 (smooth), sentinel(+Infinity)
                uint[] streamedWords = BuildStreamedClipWords(
                    new (float Time, (int Index, float C0, float C1, float C2, float C3)[] Keys)[]
                    {
                        (-3.4028235e38f, new[]
                        {
                            (0, 0f, 0f, 0f, 0f),
                            (1, 0f, 0f, 0f, 0f),
                            (2, 0f, 0f, 0f, 0f),
                            (3, 0f, 0f, 0f, 0f)
                        }),
                        (0.0f, new[]
                        {
                            (0, 0f, 0f, 0f, 1.0f), // stepped (c0=c1=c2=0 -> CalculateNextInSlope returns +Infinity)
                            (1, 0f, 0f, 0f, 2.0f),
                            (2, 0f, 0f, 0f, 3.0f),
                            (3, 0f, 0f, 0f, 0.25f) // stepped Spine Z muscle
                        }),
                        (0.5f, new[]
                        {
                            (0, 0f, 0f, 0.5f, 4.0f),
                            (1, 0f, 0f, 0.5f, 5.0f),
                            (2, 0f, 0f, 0.5f, 6.0f),
                            (3, 0f, 0f, 0.2f, 0.5f)
                        }),
                        (float.PositiveInfinity, new[]
                        {
                            (0, 0f, 0f, 0f, 4.0f),
                            (1, 0f, 0f, 0f, 5.0f),
                            (2, 0f, 0f, 0f, 6.0f),
                            (3, 0f, 0f, 0f, 0.5f)
                        })
                    });
                bw.Write(streamedWords.Length);
                foreach (uint w in streamedWords)
                {
                    bw.Write(w);
                }
                bw.Write(4u); // m_StreamedClip.curveCount

                // DenseClip: 4 curves (slots 4,5,6 = Transform scale of unknown bone; slot 7 = Spine Y muscle), 2 frames
                bw.Write(2);   // m_FrameCount
                bw.Write(4u);  // m_CurveCount
                bw.Write(30f); // m_SampleRate
                bw.Write(0f);  // m_BeginTime
                float[] denseSamples =
                {
                    1.0f, 1.0f, 1.0f, 0.1f,
                    2.0f, 2.0f, 2.0f, 0.3f
                };
                bw.Write(denseSamples.Length);
                foreach (float s in denseSamples)
                {
                    bw.Write(s);
                }

                // ConstantClip: 2 curves (slot 8 = blendShape weight; slot 9 = Spine X muscle)
                float[] constSamples = { 50.0f, -0.15f };
                bw.Write(constSamples.Length);
                foreach (float c in constSamples)
                {
                    bw.Write(c);
                }
            }

            bw.Write(0f);  // m_StartTime
            bw.Write(includeEmptyClipVariant ? 0f : 0.5f); // m_StopTime
            bw.Write(0f);  // m_OrientationOffsetY
            bw.Write(0f);  // m_Level
            bw.Write(0f);  // m_CycleOffset
            bw.Write(0f);  // m_AverageAngularSpeed

            // m_IndexArray (200 slots; default -1; populate Spine muscles m0..m2 at slots 42, 43, 44 and an out-of-range slot 45)
            var indexArray = new int[200];
            Array.Fill(indexArray, -1);
            if (!includeEmptyClipVariant)
            {
                indexArray[HumanoidMuscleDecoder.MuscleSlotOffset + 0] = 3;   // StreamedClip slot 3
                indexArray[HumanoidMuscleDecoder.MuscleSlotOffset + 1] = 7;   // DenseClip slot 7
                indexArray[HumanoidMuscleDecoder.MuscleSlotOffset + 2] = 9;   // ConstantClip slot 9
                indexArray[HumanoidMuscleDecoder.MuscleSlotOffset + 3] = 999; // intentionally out-of-range curve index
            }
            bw.Write(indexArray.Length);
            foreach (int idx in indexArray)
            {
                bw.Write(idx);
            }

            bw.Write(0); // m_ValueArrayDelta
            bw.Write(0); // m_ValueArrayReferencePose

            // 11 boolean flags in ClipMuscleConstant (5.5+) + align
            for (int i = 0; i < 11; i++)
            {
                bw.Write(false);
            }
            Align4(bw);

            // m_ClipBindingConstant
            if (includeEmptyClipVariant)
            {
                bw.Write(0); // genericBindings
                bw.Write(0); // pptrCurveMapping
            }
            else
            {
                // Binding curve counts must match slots 0..9:
                //   0..2 -> Transform position on knownBoneHash (3 curves)
                //   3    -> Animator muscle (1 curve)
                //   4..6 -> Transform scale on unknownBoneHash (3 curves)
                //   7    -> Animator muscle (1 curve)
                //   8    -> SkinnedMeshRenderer blendShape on unknownBoneHash (1 curve)
                //   9    -> Animator muscle (1 curve)
                bw.Write(6);
                WriteGenericBinding_2022_3(bw, knownBoneHash, attribute: 1u, ClassIDType.Transform);
                WriteGenericBinding_2022_3(bw, 0u, attribute: 1000u, ClassIDType.Animator);
                WriteGenericBinding_2022_3(bw, unknownBoneHash, attribute: 3u, ClassIDType.Transform);
                WriteGenericBinding_2022_3(bw, 0u, attribute: 1001u, ClassIDType.Animator);
                WriteGenericBinding_2022_3(bw, unknownBoneHash, attribute: blendShapeHash, ClassIDType.SkinnedMeshRenderer);
                WriteGenericBinding_2022_3(bw, 0u, attribute: 1002u, ClassIDType.Animator);
                bw.Write(0); // pptrCurveMapping
            }

            // 2018.3+: m_HasGenericRootTransform, m_HasMotionFloatCurves + align
            bw.Write(false);
            bw.Write(false);
            Align4(bw);

            bw.Write(0); // m_Events
            Align4(bw);

            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] EncodeMinimalHumanoidAvatar_2022_3(string name, uint spineBoneHash)
        {
            const uint hipsBoneHash = 0x0A0B0C0Du;
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

            WriteAlignedString(bw, name);
            bw.Write(0u); // m_AvatarSize

            // AvatarConstant
            // m_AvatarSkeleton (2 nodes: 0=Hips, 1=Spine)
            WriteSkeleton_2022_3(bw,
                nodes: new[] { (-1, -1), (0, 0) },
                ids: new[] { hipsBoneHash, spineBoneHash },
                axesCount: 1);
            // m_AvatarSkeletonPose (2 identity XForms)
            WriteSkeletonPose(bw, 2);
            // m_DefaultPose (2 identity XForms)
            WriteSkeletonPose(bw, 2);
            // m_SkeletonNameIDArray (2 hashes)
            bw.Write(2);
            bw.Write(hipsBoneHash);
            bw.Write(spineBoneHash);

            // m_Human
            WriteIdentityXForm(bw); // m_RootX
            WriteSkeleton_2022_3(bw,
                nodes: new[] { (-1, -1), (0, 0) },
                ids: new[] { hipsBoneHash, spineBoneHash },
                axesCount: 1);
            WriteSkeletonPose(bw, 2); // m_SkeletonPose
            bw.Write(0); // m_LeftHand.m_HandBoneIndex
            bw.Write(0); // m_RightHand.m_HandBoneIndex

            // m_HumanBoneIndex (25 entries: 0=Hips->0, 7=Spine->1, rest=-1)
            var humanBoneIndex = new int[25];
            Array.Fill(humanBoneIndex, -1);
            humanBoneIndex[0] = 0; // Hips
            humanBoneIndex[7] = 1; // Spine
            bw.Write(humanBoneIndex.Length);
            foreach (int hbi in humanBoneIndex)
            {
                bw.Write(hbi);
            }

            bw.Write(0); // m_HumanBoneMass
            bw.Write(1f); // m_Scale
            bw.Write(0.5f); // m_ArmTwist
            bw.Write(0.5f); // m_ForeArmTwist
            bw.Write(0.5f); // m_UpperLegTwist
            bw.Write(0.5f); // m_LegTwist
            bw.Write(0.05f); // m_ArmStretch
            bw.Write(0.05f); // m_LegStretch
            bw.Write(0f); // m_FeetSpacing
            bw.Write(false); // m_HasLeftHand
            bw.Write(false); // m_HasRightHand
            bw.Write(false); // m_HasTDoF
            Align4(bw);

            // m_HumanSkeletonIndexArray (maps human skeleton index -> avatar skeleton index)
            bw.Write(2);
            bw.Write(0);
            bw.Write(1);

            // m_HumanSkeletonReverseIndexArray
            bw.Write(2);
            bw.Write(0);
            bw.Write(1);

            bw.Write(-1); // m_RootMotionBoneIndex
            WriteIdentityXForm(bw); // m_RootMotionBoneX
            WriteSkeleton_2022_3(bw, Array.Empty<(int, int)>(), Array.Empty<uint>(), 0); // m_RootMotionSkeleton
            WriteSkeletonPose(bw, 0); // m_RootMotionSkeletonPose
            bw.Write(0); // m_RootMotionSkeletonIndexArray

            // m_TOS (map<uint, string>)
            bw.Write(2);
            bw.Write(hipsBoneHash);
            WriteAlignedString(bw, "Hips");
            bw.Write(spineBoneHash);
            WriteAlignedString(bw, "Hips/Spine");

            // m_HumanDescription (Unity 2019+)
            bw.Write(0);    // m_Human count
            bw.Write(0);    // m_Skeleton count
            bw.Write(0.5f); // m_ArmTwist
            bw.Write(0.5f); // m_ForeArmTwist
            bw.Write(0.5f); // m_UpperLegTwist
            bw.Write(0.5f); // m_LegTwist
            bw.Write(0.05f);// m_ArmStretch
            bw.Write(0.05f);// m_LegStretch
            bw.Write(0f);   // m_FeetSpacing
            bw.Write(1f);   // m_GlobalScale
            WriteAlignedString(bw, string.Empty); // m_RootMotionBoneName
            bw.Write(false); // m_HasTranslationDoF
            bw.Write(false); // m_HasExtraRoot
            bw.Write(true);  // m_SkeletonHasParents
            Align4(bw);

            bw.Flush();
            return ms.ToArray();
        }

        private static void WriteSkeleton_2022_3(BinaryWriter bw, (int ParentId, int AxesId)[] nodes, uint[] ids, int axesCount)
        {
            bw.Write(nodes.Length);
            foreach (var (parentId, axesId) in nodes)
            {
                bw.Write(parentId);
                bw.Write(axesId);
            }
            bw.Write(ids.Length);
            foreach (uint id in ids)
            {
                bw.Write(id);
            }
            bw.Write(axesCount);
            for (int i = 0; i < axesCount; i++)
            {
                // m_PreQ (identity), m_PostQ (identity), m_Sgn (1,1,1), m_Limit (min=-1, max=+1), m_Length, m_Type
                WriteVector4(bw, new Vector4(0f, 0f, 0f, 1f));
                WriteVector4(bw, new Vector4(0f, 0f, 0f, 1f));
                WriteVector3(bw, Vector3.One);
                WriteVector3(bw, new Vector3(-0.7f, -0.7f, -0.7f));
                WriteVector3(bw, new Vector3(0.7f, 0.7f, 0.7f));
                bw.Write(1f);
                bw.Write(0u);
            }
        }

        private static void WriteSkeletonPose(BinaryWriter bw, int count)
        {
            bw.Write(count);
            for (int i = 0; i < count; i++)
            {
                WriteIdentityXForm(bw);
            }
        }

        private static uint[] BuildStreamedClipWords(
            (float Time, (int Index, float C0, float C1, float C2, float C3)[] Keys)[] frames)
        {
            var words = new List<uint>();
            foreach (var frame in frames)
            {
                words.Add(BitConverter.SingleToUInt32Bits(frame.Time));
                words.Add((uint)frame.Keys.Length);
                foreach (var key in frame.Keys)
                {
                    words.Add((uint)key.Index);
                    words.Add(BitConverter.SingleToUInt32Bits(key.C0));
                    words.Add(BitConverter.SingleToUInt32Bits(key.C1));
                    words.Add(BitConverter.SingleToUInt32Bits(key.C2));
                    words.Add(BitConverter.SingleToUInt32Bits(key.C3));
                }
            }
            return words.ToArray();
        }

        private static void WriteGenericBinding_2022_3(BinaryWriter bw, uint pathHash, uint attribute, ClassIDType typeId)
        {
            bw.Write(pathHash);
            bw.Write(attribute);
            bw.Write(0);  // PPtr.m_FileID
            bw.Write(0L); // PPtr.m_PathID (Format 14+)
            bw.Write((int)typeId);
            bw.Write((byte)0); // customType
            bw.Write((byte)0); // isPPtrCurve
            bw.Write((byte)0); // isIntCurve (2022.1+)
            bw.Write((byte)0); // isSerializeReferenceCurve (2022.2+)
            Align4(bw);
        }

        private static void WriteDefaultHumanPose(BinaryWriter bw)
        {
            WriteIdentityXForm(bw); // m_RootX
            WriteVector3(bw, Vector3.Zero); // m_LookAtPosition
            WriteVector4(bw, Vector4.Zero); // m_LookAtWeight
            bw.Write(0); // m_GoalArray
            WriteDefaultHandPose(bw); // m_LeftHandPose
            WriteDefaultHandPose(bw); // m_RightHandPose
            bw.Write(0); // m_DoFArray
            bw.Write(0); // m_TDoFArray
        }

        private static void WriteDefaultHandPose(BinaryWriter bw)
        {
            WriteIdentityXForm(bw);
            bw.Write(0);  // m_DoFArray
            bw.Write(0f); // m_Override
            bw.Write(0f); // m_CloseOpen
            bw.Write(0f); // m_InOut
            bw.Write(0f); // m_Grab
        }

        private static void WriteIdentityXForm(BinaryWriter bw)
        {
            WriteVector3(bw, Vector3.Zero);
            WriteVector4(bw, new Vector4(0f, 0f, 0f, 1f));
            WriteVector3(bw, Vector3.One);
        }

        private static void WriteAabb(BinaryWriter bw, Vector3 center, Vector3 extent)
        {
            WriteVector3(bw, center);
            WriteVector3(bw, extent);
        }

        private static void WriteVector3(BinaryWriter bw, Vector3 v)
        {
            bw.Write(v.X);
            bw.Write(v.Y);
            bw.Write(v.Z);
        }

        private static void WriteVector4(BinaryWriter bw, Vector4 v)
        {
            bw.Write(v.X);
            bw.Write(v.Y);
            bw.Write(v.Z);
            bw.Write(v.W);
        }

        private static void WriteAlignedString(BinaryWriter bw, string value)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(value);
            bw.Write(utf8.Length);
            bw.Write(utf8);
            Align4(bw);
        }

        private static void Align4(BinaryWriter bw)
        {
            long rem = bw.BaseStream.Position % 4;
            if (rem != 0)
            {
                for (long i = 0; i < 4 - rem; i++)
                {
                    bw.Write((byte)0);
                }
            }
        }

        private static void AssertVector3Near(Vector3 expected, float[] buffer, int offset, float tolerance)
        {
            Assert.InRange(MathF.Abs(buffer[offset + 0] - expected.X), 0f, tolerance);
            Assert.InRange(MathF.Abs(buffer[offset + 1] - expected.Y), 0f, tolerance);
            Assert.InRange(MathF.Abs(buffer[offset + 2] - expected.Z), 0f, tolerance);
        }

        private static void WriteUInt16BE(Stream s, ushort v)
        {
            Span<byte> b = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(b, v);
            s.Write(b);
        }

        private static void WriteInt32BE(Stream s, int v)
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(b, v);
            s.Write(b);
        }

        private static void WriteUInt32BE(Stream s, uint v)
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(b, v);
            s.Write(b);
        }

        private static void WriteInt64BE(Stream s, long v)
        {
            Span<byte> b = stackalloc byte[8];
            BinaryPrimitives.WriteInt64BigEndian(b, v);
            s.Write(b);
        }

        /// <summary>
        /// Seekable virtual stream exposing multi-gigabyte 64-bit offsets backed by only a few kilobytes
        /// of mapped byte segments in RAM (unmapped regions read as zeroes).
        /// </summary>
        private sealed class SparseVirtualStream : Stream
        {
            private readonly long _length;
            private readonly (long Offset, byte[] Data)[] _segments;
            private long _position;

            public long MaxSeekOffset { get; private set; }
            public long TotalBytesRead { get; private set; }

            public SparseVirtualStream(long length, (long Offset, byte[] Data)[] segments)
            {
                _length = length;
                _segments = segments.OrderBy(static s => s.Offset).ToArray();
            }

            public override bool CanRead => true;
            public override bool CanSeek => true;
            public override bool CanWrite => false;
            public override long Length => _length;

            public override long Position
            {
                get => _position;
                set
                {
                    if (value < 0 || value > _length)
                    {
                        throw new ArgumentOutOfRangeException(nameof(value));
                    }
                    _position = value;
                    if (value > MaxSeekOffset)
                    {
                        MaxSeekOffset = value;
                    }
                }
            }

            public override int Read(byte[] buffer, int offset, int count)
                => Read(buffer.AsSpan(offset, count));

            public override int Read(Span<byte> buffer)
            {
                if (_position >= _length || buffer.IsEmpty)
                {
                    return 0;
                }

                int toRead = (int)Math.Min(buffer.Length, _length - _position);
                var slice = buffer.Slice(0, toRead);
                slice.Clear();

                long readStart = _position;
                long readEnd = readStart + toRead;
                for (int i = 0; i < _segments.Length; i++)
                {
                    var (segStart, segData) = _segments[i];
                    long segEnd = segStart + segData.Length;
                    if (segEnd <= readStart)
                    {
                        continue;
                    }
                    if (segStart >= readEnd)
                    {
                        break;
                    }

                    long overlapStart = Math.Max(readStart, segStart);
                    long overlapEnd = Math.Min(readEnd, segEnd);
                    int copyLen = (int)(overlapEnd - overlapStart);
                    segData.AsSpan((int)(overlapStart - segStart), copyLen)
                        .CopyTo(slice.Slice((int)(overlapStart - readStart), copyLen));
                }

                _position += toRead;
                TotalBytesRead += toRead;
                if (_position > MaxSeekOffset)
                {
                    MaxSeekOffset = _position;
                }
                return toRead;
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                long target = origin switch
                {
                    SeekOrigin.Begin => offset,
                    SeekOrigin.Current => _position + offset,
                    SeekOrigin.End => _length + offset,
                    _ => throw new ArgumentOutOfRangeException(nameof(origin))
                };
                Position = target;
                return target;
            }

            public override void Flush() { }
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        private sealed class TempDir : IDisposable
        {
            public string Path { get; }

            public TempDir()
            {
                Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "as_p2_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(Path);
            }

            public void Dispose()
            {
                try
                {
                    if (Directory.Exists(Path))
                    {
                        Directory.Delete(Path, recursive: true);
                    }
                }
                catch
                {
                    // Best-effort cleanup
                }
            }
        }
    }
}
