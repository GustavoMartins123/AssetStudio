#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AssetStudio.Editing;
using Xunit;

namespace AssetStudio.Tests
{
    public sealed class ExternalTypeTreeSchemaTests
    {
        private static readonly byte[] ScriptHashAlpha = Enumerable.Range(0x11, 16).Select(i => (byte)i).ToArray();
        private static readonly byte[] ScriptHashBeta = Enumerable.Range(0x41, 16).Select(i => (byte)i).ToArray();
        private static readonly byte[] TypeHashCustom = Enumerable.Range(0x81, 16).Select(i => (byte)i).ToArray();

        [Fact]
        public void GetExactTypeTree_RequiresTheSerializedLayoutForStrippedTypes()
        {
            var store = new TypeTreeStore();
            var tree = BuildHeroMonoBehaviourTypeTree();
            store.AddExternalSchemas([new ExternalTypeTreeEntry(114, tree, typeHash: TypeHashCustom)]);
            var type = new SerializedType
            {
                classID = 114,
                m_Type = BuildMarkerTypeTree("VersionMatchedSchema"),
                m_OldTypeHash = TypeHashCustom
            };

            Assert.Same(tree, store.GetExactTypeTree(type));
            type.m_OldTypeHash = ScriptHashBeta;
            Assert.Null(store.GetExactTypeTree(type));
            type.m_TypeTreeHash = TypeHashCustom;
            Assert.Same(tree, store.GetExactTypeTree(type));
            type.classID = 49;
            Assert.Null(store.GetExactTypeTree(type));
            type.HasEmbeddedTypeTree = true;
            Assert.Same(type.m_Type, store.GetExactTypeTree(type));

            var native = new SerializedType { classID = (int)ClassIDType.BoxCollider, m_OldTypeHash = ScriptHashBeta };
            var nativeTree = BuildMarkerTypeTree("BoxCollider");
            store.AddExternalSchemas([new ExternalTypeTreeEntry(native.classID, nativeTree,
                unityVersion: UnityVersionKey.Parse("2022.3.1f1"), isFromTpk: true)]);
            Assert.Same(nativeTree, store.GetExactTypeTree(native, [2022, 3, 1, 1]));
            Assert.Null(store.GetExactTypeTree(native, [2022, 3, 2, 1]));
            native.m_TypeTreeHash = ScriptHashBeta;
            Assert.Null(store.GetExactTypeTree(native, [2022, 3, 1, 1]));
        }

        [Fact]
        public void JsonSchema_WriteAndLoad_RoundtripsNodesAndMetadata()
        {
            var textTree = BuildTextAssetTypeTree();
            var monoTree = BuildHeroMonoBehaviourTypeTree();

            var doc = new ExternalTypeTreeSchemaDocument
            {
                SchemaVersion = JsonTypeTreeSchemaLoader.CurrentSchemaVersion,
                UnityVersion = "2022.3.62f2",
                Classes =
                {
                    JsonTypeTreeSchemaLoader.CreateEntryFromTypeTree(49, textTree, typeHash: TypeHashCustom),
                    JsonTypeTreeSchemaLoader.CreateEntryFromTypeTree(114, monoTree, scriptTypeIndex: 0, scriptHash: ScriptHashAlpha)
                }
            };

            string json = JsonTypeTreeSchemaLoader.WriteJson(doc);
            Assert.Contains("\"schemaVersion\": 1", json);
            Assert.Contains("\"unityVersion\": \"2022.3.62f2\"", json);
            Assert.Contains("\"scriptHashHex\"", json);
            Assert.Contains("\"typeHashHex\"", json);

            var entries = JsonTypeTreeSchemaLoader.LoadJson(json, "roundtrip.json");
            Assert.Equal(2, entries.Count);

            var loadedText = entries[0];
            Assert.Equal(49, loadedText.ClassId);
            Assert.Equal(UnityVersionKey.Parse("2022.3.62f2"), loadedText.UnityVersion);
            Assert.Equal(TypeHashCustom, loadedText.TypeHash);
            Assert.Null(loadedText.ScriptHash);
            AssertTypeTreesEqual(textTree, loadedText.GetTypeTree());

            var loadedMono = entries[1];
            Assert.Equal(114, loadedMono.ClassId);
            Assert.Equal((short)0, loadedMono.ScriptTypeIndex);
            Assert.Equal(ScriptHashAlpha, loadedMono.ScriptHash);
            Assert.Null(loadedMono.TypeHash);
            AssertTypeTreesEqual(monoTree, loadedMono.GetTypeTree());
        }

        [Fact]
        public void JsonSchema_VersionRangeAndPriorityMatching_SelectsBestSchema()
        {
            var store = new TypeTreeStore();

            // 1. Version-range schema [2022.3.0 .. 2022.3.99]
            var rangeDoc = new ExternalTypeTreeSchemaDocument
            {
                MinVersion = "2022.3.0",
                MaxVersion = "2022.3.99",
                Classes = { JsonTypeTreeSchemaLoader.CreateEntryFromTypeTree(49, BuildMarkerTypeTree("Range2022_3")) }
            };
            store.AddExternalSchemas(JsonTypeTreeSchemaLoader.LoadJson(JsonTypeTreeSchemaLoader.WriteJson(rangeDoc), "range.json"));

            // 2. Exact version schema 2022.3.62f2
            var exactDoc = new ExternalTypeTreeSchemaDocument
            {
                UnityVersion = "2022.3.62f2",
                Classes = { JsonTypeTreeSchemaLoader.CreateEntryFromTypeTree(49, BuildMarkerTypeTree("Exact2022_3_62")) }
            };
            store.AddExternalSchemas(JsonTypeTreeSchemaLoader.LoadJson(JsonTypeTreeSchemaLoader.WriteJson(exactDoc), "exact.json"));

            // 3. Exact typeHash schema
            var hashDoc = new ExternalTypeTreeSchemaDocument
            {
                UnityVersion = "2021.3.1f1",
                Classes = { JsonTypeTreeSchemaLoader.CreateEntryFromTypeTree(49, BuildMarkerTypeTree("ExactTypeHash"), typeHash: TypeHashCustom) }
            };
            store.AddExternalSchemas(JsonTypeTreeSchemaLoader.LoadJson(JsonTypeTreeSchemaLoader.WriteJson(hashDoc), "hash.json"));

            // 4. MonoBehaviour scriptHash schema for ScriptHashAlpha only
            var scriptDoc = new ExternalTypeTreeSchemaDocument
            {
                UnityVersion = "2022.3.62f2",
                Classes = { JsonTypeTreeSchemaLoader.CreateEntryFromTypeTree(114, BuildMarkerTypeTree("ScriptAlpha"), scriptHash: ScriptHashAlpha) }
            };
            store.AddExternalSchemas(JsonTypeTreeSchemaLoader.LoadJson(JsonTypeTreeSchemaLoader.WriteJson(scriptDoc), "script.json"));

            Assert.Equal(4, store.ExternalSchemaEntryCount);
            Assert.True(store.HasAnySchemas);

            // Priority 1: typeHash beats exact version & range
            Assert.True(store.TryGetForType(49, new[] { 2022, 3, 62, 2 }, TypeHashCustom, null, out var byHash));
            Assert.Equal("ExactTypeHash", byHash!.m_Nodes[0].m_Type);

            // Exact version beats range when hash does not match
            Assert.True(store.TryGetForType(49, new[] { 2022, 3, 62, 2 }, new byte[16], null, out var byExact));
            Assert.Equal("Exact2022_3_62", byExact!.m_Nodes[0].m_Type);

            // Within [2022.3.0 .. 2022.3.99] range
            Assert.True(store.TryGetForType(49, new[] { 2022, 3, 40, 1 }, null, null, out var byRange));
            Assert.Equal("Range2022_3", byRange!.m_Nodes[0].m_Type);

            // Outside declared range and different major version -> no match for non-TPK JSON schemas
            Assert.False(store.TryGetForType(49, new[] { 6000, 0, 10, 1 }, null, null, out _));

            // Priority 2: MonoBehaviour matched by scriptHash
            Assert.True(store.TryGetForType(114, new[] { 2022, 3, 62, 2 }, null, ScriptHashAlpha, out var byScript));
            Assert.Equal("ScriptAlpha", byScript!.m_Nodes[0].m_Type);

            // Different MonoBehaviour scriptHash must NOT receive ScriptAlpha's TypeTree
            Assert.False(store.TryGetForType(114, new[] { 2022, 3, 62, 2 }, null, ScriptHashBeta, out _));
        }

        [Fact]
        public void JsonSchema_MalformedInputs_ThrowClearDiagnostics()
        {
            Assert.Throws<InvalidDataException>(() => JsonTypeTreeSchemaLoader.LoadJson("", "empty.json"));
            Assert.Throws<InvalidDataException>(() => JsonTypeTreeSchemaLoader.LoadJson("{not valid json", "bad.json"));

            var unsupportedVersionJson = """{"schemaVersion": 99, "classes": []}""";
            Assert.Throws<NotSupportedException>(() => JsonTypeTreeSchemaLoader.LoadJson(unsupportedVersionJson, "future.json"));

            var badRangeJson = """{"schemaVersion": 1, "minVersion": "2023.1.0", "maxVersion": "2022.3.0", "classes": []}""";
            Assert.Throws<InvalidDataException>(() => JsonTypeTreeSchemaLoader.LoadJson(badRangeJson, "range.json"));

            var badHashJson = """{"schemaVersion": 1, "classes": [{"classId": 114, "scriptHashHex": "abcd", "nodes": [{"level": 0, "type": "MonoBehaviour", "name": "Base", "byteSize": -1, "version": 1, "metaFlag": 0}]}]}""";
            Assert.Throws<InvalidDataException>(() => JsonTypeTreeSchemaLoader.LoadJson(badHashJson, "badhash.json"));

            var emptyNodesJson = """{"schemaVersion": 1, "classes": [{"classId": 49, "nodes": []}]}""";
            Assert.Throws<InvalidDataException>(() => JsonTypeTreeSchemaLoader.LoadJson(emptyNodesJson, "empty-nodes.json"));
        }

        [Theory]
        [InlineData(TpkCompressionType.None)]
        [InlineData(TpkCompressionType.Lz4)]
        [InlineData(TpkCompressionType.Brotli)]
        public void Tpk_WriteAndLoad_RoundtripsAcrossCompressionModesAndEditorReleaseRoots(TpkCompressionType compression)
        {
            var releaseTextTree = BuildTextAssetTypeTree();
            var editorTextTree = BuildEditorTextAssetTypeTree();
            var monoTree = BuildHeroMonoBehaviourTypeTree();

            var entries = new[]
            {
                new TpkClassBuildEntry
                {
                    ClassId = 49,
                    ClassName = "TextAsset",
                    BaseClassName = "NamedObject",
                    UnityVersion = UnityVersionKey.Parse("2022.3.20f1"),
                    ReleaseTypeTree = releaseTextTree,
                    EditorTypeTree = editorTextTree
                },
                new TpkClassBuildEntry
                {
                    ClassId = 114,
                    ClassName = "MonoBehaviour",
                    BaseClassName = "Behaviour",
                    UnityVersion = UnityVersionKey.Parse("2022.3.20f1"),
                    ReleaseTypeTree = monoTree
                }
            };

            byte[] uncompressedBytes = TpkTypeTreeWriter.BuildTpkBytes(entries, TpkCompressionType.None, creationTimeTicks: 123456789L, commonStrings: new[] { "Base", "m_Name", "string" });
            byte[] tpkBytes = compression == TpkCompressionType.None
                ? uncompressedBytes
                : TpkTypeTreeWriter.BuildTpkBytes(entries, compression, creationTimeTicks: 123456789L, commonStrings: new[] { "Base", "m_Name", "string" });

            Assert.True(TpkTypeTreeLoader.HasTpkMagic(tpkBytes));
            Assert.Equal((byte)1, tpkBytes[4]);
            Assert.Equal((byte)compression, tpkBytes[5]);
            Assert.Equal((byte)0, tpkBytes[6]);
            if (compression != TpkCompressionType.None)
            {
                Assert.True(tpkBytes.Length < uncompressedBytes.Length,
                    $"Expected {compression} TPK ({tpkBytes.Length} bytes) to be smaller than uncompressed ({uncompressedBytes.Length} bytes).");
            }

            var package = TpkTypeTreeLoader.Load(tpkBytes, $"test_{compression}.tpk");
            Assert.Equal(123456789L, package.CreationTime);
            Assert.Equal(compression, package.CompressionType);
            Assert.Single(package.Versions);
            Assert.Equal(UnityVersionKey.Parse("2022.3.20f1"), package.Versions[0]);
            Assert.Equal(2, package.ClassInformation.Count);
            Assert.Equal(3, package.CommonString.StringBufferIndices.Count);

            // Verify node deduplication in NodeBuffer (two string fields share Array -> size + data subtrees)
            Assert.True(package.NodeBuffer.Count < releaseTextTree.m_Nodes.Count + editorTextTree.m_Nodes.Count + monoTree.m_Nodes.Count);

            // Release root
            Assert.True(package.TryBuildTypeTree(49, new[] { 2022, 3, 20, 1 }, out var decodedRelease, preferEditor: false));
            AssertTypeTreesEqual(releaseTextTree, decodedRelease!);

            // Editor root
            Assert.True(package.TryBuildTypeTree(49, new[] { 2022, 3, 20, 1 }, out var decodedEditor, preferEditor: true));
            AssertTypeTreesEqual(editorTextTree, decodedEditor!);

            // MonoBehaviour
            Assert.True(package.TryBuildTypeTree(114, new[] { 2022, 3, 20, 1 }, out var decodedMono));
            AssertTypeTreesEqual(monoTree, decodedMono!);
        }

        [Fact]
        public void Tpk_VersionSelection_PrefersExactThenClosestLessOrEqualThenFallback()
        {
            byte[] tpkBytes = TpkTypeTreeWriter.BuildTpkBytes(
                new[]
                {
                    new TpkClassBuildEntry
                    {
                        ClassId = 49,
                        ClassName = "TextAsset",
                        UnityVersion = UnityVersionKey.Parse("2020.3.0f1"),
                        ReleaseTypeTree = BuildMarkerTypeTree("Ver2020_3")
                    },
                    new TpkClassBuildEntry
                    {
                        ClassId = 49,
                        ClassName = "TextAsset",
                        UnityVersion = UnityVersionKey.Parse("2022.3.10f1"),
                        ReleaseTypeTree = BuildMarkerTypeTree("Ver2022_3_10")
                    },
                    new TpkClassBuildEntry
                    {
                        ClassId = 49,
                        ClassName = "TextAsset",
                        UnityVersion = UnityVersionKey.Parse("2023.1.0f1"),
                        ReleaseTypeTree = BuildMarkerTypeTree("Ver2023_1")
                    },
                    // Class 999 introduced in 2020.3.0f1 and removed in 2022.1.0f1 (null tombstone)
                    new TpkClassBuildEntry
                    {
                        ClassId = 999,
                        ClassName = "LegacyClass",
                        UnityVersion = UnityVersionKey.Parse("2020.3.0f1"),
                        ReleaseTypeTree = BuildMarkerTypeTree("Legacy2020")
                    },
                    new TpkClassBuildEntry
                    {
                        ClassId = 999,
                        ClassName = "LegacyClass",
                        UnityVersion = UnityVersionKey.Parse("2022.1.0f1"),
                        ReleaseTypeTree = null
                    }
                },
                TpkCompressionType.Lz4);

            var package = TpkTypeTreeLoader.Load(tpkBytes, "versions.tpk");

            // Direct package selection tests (including null removal tombstone)
            Assert.True(package.TryBuildTypeTree(999, UnityVersionKey.Parse("2021.3.5f1"), out var legacy));
            Assert.Equal("Legacy2020", legacy!.m_Nodes[0].m_Type);
            Assert.False(package.TryBuildTypeTree(999, UnityVersionKey.Parse("2022.3.0f1"), out _));

            // TypeTreeStore version matching tests
            var store = new TypeTreeStore();
            store.AddExternalSchemas(package.ToExternalEntries());

            // Exact match
            Assert.True(store.TryGetForType(49, new[] { 2022, 3, 10, 1 }, null, null, out var exact));
            Assert.Equal("Ver2022_3_10", exact!.m_Nodes[0].m_Type);

            // Closest <= target within same major line
            Assert.True(store.TryGetForType(49, new[] { 2022, 3, 62, 2 }, null, null, out var sameMajorLe));
            Assert.Equal("Ver2022_3_10", sameMajorLe!.m_Nodes[0].m_Type);

            // Closest <= target across earlier TPK versions
            Assert.True(store.TryGetForType(49, new[] { 2021, 3, 5, 1 }, null, null, out var crossMajorLe));
            Assert.Equal("Ver2020_3", crossMajorLe!.m_Nodes[0].m_Type);

            // Earlier than all versions in TPK -> closest available fallback
            Assert.True(store.TryGetForType(49, new[] { 2019, 4, 1, 1 }, null, null, out var earliestFallback));
            Assert.Equal("Ver2020_3", earliestFallback!.m_Nodes[0].m_Type);
        }

        [Fact]
        public void Tpk_MalformedAndUnsupportedInputs_ThrowClearExceptions()
        {
            // Truncated header
            Assert.Throws<InvalidDataException>(() => TpkTypeTreeLoader.Load(new byte[8], "short.tpk"));

            // Bad magic
            byte[] valid = TpkTypeTreeWriter.BuildTpkBytes(
                new[]
                {
                    new TpkClassBuildEntry
                    {
                        ClassId = 49,
                        UnityVersion = UnityVersionKey.Parse("2022.3.20f1"),
                        ReleaseTypeTree = BuildTextAssetTypeTree()
                    }
                },
                TpkCompressionType.None);

            byte[] badMagic = (byte[])valid.Clone();
            badMagic[0] = (byte)'X';
            Assert.Throws<InvalidDataException>(() => TpkTypeTreeLoader.Load(badMagic, "badmagic.tpk"));

            // Unsupported TPK version
            byte[] badVer = (byte[])valid.Clone();
            badVer[4] = 2;
            Assert.Throws<NotSupportedException>(() => TpkTypeTreeLoader.Load(badVer, "v2.tpk"));

            // Unsupported compression type
            byte[] badComp = (byte[])valid.Clone();
            badComp[5] = 99;
            Assert.Throws<NotSupportedException>(() => TpkTypeTreeLoader.Load(badComp, "badcomp.tpk"));

            // Unsupported data type
            byte[] badDataType = (byte[])valid.Clone();
            badDataType[6] = 1;
            Assert.Throws<NotSupportedException>(() => TpkTypeTreeLoader.Load(badDataType, "collection.tpk"));

            // Truncated payload
            byte[] truncated = valid.Take(valid.Length - 5).ToArray();
            Assert.Throws<InvalidDataException>(() => TpkTypeTreeLoader.Load(truncated, "truncated.tpk"));

            // Negative compressed size
            byte[] negSize = (byte[])valid.Clone();
            BinaryPrimitives.WriteInt32LittleEndian(negSize.AsSpan(8, 4), -1);
            Assert.Throws<InvalidDataException>(() => TpkTypeTreeLoader.Load(negSize, "neg.tpk"));

            // Corrupt LZ4 payload
            byte[] lz4Valid = TpkTypeTreeWriter.BuildTpkBytes(
                new[]
                {
                    new TpkClassBuildEntry
                    {
                        ClassId = 49,
                        UnityVersion = UnityVersionKey.Parse("2022.3.20f1"),
                        ReleaseTypeTree = BuildTextAssetTypeTree()
                    }
                },
                TpkCompressionType.Lz4);
            byte[] lz4Corrupt = (byte[])lz4Valid.Clone();
            for (int i = 16; i < lz4Corrupt.Length; i++) lz4Corrupt[i] ^= 0xFF;
            Assert.Throws<InvalidDataException>(() => TpkTypeTreeLoader.Load(lz4Corrupt, "corrupt_lz4.tpk"));

            // Corrupt Brotli payload
            byte[] brotliValid = TpkTypeTreeWriter.BuildTpkBytes(
                new[]
                {
                    new TpkClassBuildEntry
                    {
                        ClassId = 49,
                        UnityVersion = UnityVersionKey.Parse("2022.3.20f1"),
                        ReleaseTypeTree = BuildTextAssetTypeTree()
                    }
                },
                TpkCompressionType.Brotli);
            byte[] brotliCorrupt = (byte[])brotliValid.Clone();
            for (int i = 16; i < brotliCorrupt.Length; i++) brotliCorrupt[i] ^= 0xAA;
            Assert.Throws<InvalidDataException>(() => TpkTypeTreeLoader.Load(brotliCorrupt, "corrupt_brotli.tpk"));

            // Truncated / malformed LZMA payload (< 5 bytes properties)
            byte[] lzmaShort = new byte[19];
            BinaryPrimitives.WriteUInt32LittleEndian(lzmaShort.AsSpan(0, 4), TpkTypeTreeLoader.Magic);
            lzmaShort[4] = 1;
            lzmaShort[5] = (byte)TpkCompressionType.Lzma;
            lzmaShort[6] = 0;
            BinaryPrimitives.WriteInt32LittleEndian(lzmaShort.AsSpan(8, 4), 3);
            BinaryPrimitives.WriteInt32LittleEndian(lzmaShort.AsSpan(12, 4), 100);
            Assert.Throws<InvalidDataException>(() => TpkTypeTreeLoader.Load(lzmaShort, "short_lzma.tpk"));

            // Node graph cycle detection
            byte[] cyclicTpk = BuildCyclicNodeTpk();
            var cyclicPkg = TpkTypeTreeLoader.Load(cyclicTpk, "cyclic.tpk");
            var cycleEx = Assert.Throws<InvalidDataException>(() => cyclicPkg.BuildTypeTreeFromNode(0));
            Assert.Contains("Cycle detected", cycleEx.Message);
        }

        [Fact]
        public void TypeTreeStore_AutoDetectsFileFormatsAndLoadsSchemaDirectory()
        {
            var temp = Directory.CreateTempSubdirectory("as-ext-schemas-dir-");
            try
            {
                byte[] tpkBytes = TpkTypeTreeWriter.BuildTpkBytes(
                    new[]
                    {
                        new TpkClassBuildEntry
                        {
                            ClassId = 49,
                            UnityVersion = UnityVersionKey.Parse("2022.3.20f1"),
                            ReleaseTypeTree = BuildTextAssetTypeTree()
                        }
                    },
                    TpkCompressionType.Brotli);

                string jsonText = JsonTypeTreeSchemaLoader.WriteJson(new ExternalTypeTreeSchemaDocument
                {
                    UnityVersion = "2022.3.62f2",
                    Classes =
                    {
                        JsonTypeTreeSchemaLoader.CreateEntryFromTypeTree(114, BuildHeroMonoBehaviourTypeTree(), scriptHash: ScriptHashAlpha)
                    }
                });

                string tpkPath = Path.Combine(temp.FullName, "engine.tpk");
                string jsonPath = Path.Combine(temp.FullName, "scripts.json");
                string ignoredTxt = Path.Combine(temp.FullName, "notes.txt");
                string magicOnlyTpk = Path.Combine(temp.FullName, "package_no_ext.bin");

                File.WriteAllBytes(tpkPath, tpkBytes);
                File.WriteAllText(jsonPath, jsonText, Encoding.UTF8);
                File.WriteAllText(ignoredTxt, "not a schema", Encoding.UTF8);
                File.WriteAllBytes(magicOnlyTpk, tpkBytes);

                var dirStore = new TypeTreeStore();
                int loaded = dirStore.LoadExternalSchemaDirectory(temp.FullName);
                Assert.Equal(2, loaded);
                Assert.Equal(2, dirStore.ExternalSchemaEntryCount);
                Assert.True(dirStore.HasAnySchemas);
                Assert.True(dirStore.TryGetForType(49, new[] { 2022, 3, 62, 2 }, null, null, out _));
                Assert.True(dirStore.TryGetForType(114, new[] { 2022, 3, 62, 2 }, null, ScriptHashAlpha, out _));

                // Magic-based detection regardless of extension
                var magicStore = new TypeTreeStore();
                Assert.Equal(1, magicStore.LoadExternalSchemaFile(magicOnlyTpk));
                Assert.Throws<NotSupportedException>(() => magicStore.LoadExternalSchemaFile(ignoredTxt));
            }
            finally
            {
                temp.Delete(recursive: true);
            }
        }

        [Theory]
        [InlineData("json")]
        [InlineData("tpk")]
        [InlineData("directory")]
        public void EndToEnd_StrippedSerializedFile_ResolvesSchemasDumpsToTypeAndEditsMonoBehaviour(string schemaMode)
        {
            var temp = Directory.CreateTempSubdirectory($"as-e2e-schema-{schemaMode}-");
            try
            {
                string sourceAssetsPath = Path.Combine(temp.FullName, "stripped_build.assets");
                byte[] strippedBytes = BuildStrippedSerializedFile(
                    unityVersion: "2022.3.62f2",
                    textName: "readme",
                    textScript: "stripped build text payload",
                    mbScriptHash: ScriptHashAlpha,
                    mbName: "HeroConfig",
                    health: 100,
                    speed: 5.5f,
                    title: "Knight",
                    isActive: true);
                File.WriteAllBytes(sourceAssetsPath, strippedBytes);

                string schemaPath;
                if (schemaMode == "json")
                {
                    schemaPath = Path.Combine(temp.FullName, "unity_2022_3.json");
                    var doc = new ExternalTypeTreeSchemaDocument
                    {
                        MinVersion = "2022.3.0",
                        MaxVersion = "2022.3.99",
                        Classes =
                        {
                            JsonTypeTreeSchemaLoader.CreateEntryFromTypeTree(49, BuildTextAssetTypeTree()),
                            JsonTypeTreeSchemaLoader.CreateEntryFromTypeTree(114, BuildHeroMonoBehaviourTypeTree(), scriptTypeIndex: 0, scriptHash: ScriptHashAlpha)
                        }
                    };
                    File.WriteAllText(schemaPath, JsonTypeTreeSchemaLoader.WriteJson(doc), Encoding.UTF8);
                }
                else if (schemaMode == "tpk")
                {
                    schemaPath = Path.Combine(temp.FullName, "classdata.tpk");
                    byte[] tpkBytes = TpkTypeTreeWriter.BuildTpkBytes(
                        new[]
                        {
                            new TpkClassBuildEntry
                            {
                                ClassId = 49,
                                ClassName = "TextAsset",
                                BaseClassName = "NamedObject",
                                UnityVersion = UnityVersionKey.Parse("2022.3.20f1"),
                                ReleaseTypeTree = BuildTextAssetTypeTree()
                            },
                            new TpkClassBuildEntry
                            {
                                ClassId = 114,
                                ClassName = "MonoBehaviour",
                                BaseClassName = "Behaviour",
                                UnityVersion = UnityVersionKey.Parse("2022.3.20f1"),
                                ReleaseTypeTree = BuildHeroMonoBehaviourTypeTree()
                            }
                        },
                        TpkCompressionType.Brotli);
                    File.WriteAllBytes(schemaPath, tpkBytes);
                }
                else
                {
                    // Combined real-world directory mode: .tpk for built-in Unity TextAsset + .json for custom MonoBehaviour scriptHash
                    schemaPath = Path.Combine(temp.FullName, "schemas");
                    Directory.CreateDirectory(schemaPath);

                    byte[] tpkBytes = TpkTypeTreeWriter.BuildTpkBytes(
                        new[]
                        {
                            new TpkClassBuildEntry
                            {
                                ClassId = 49,
                                ClassName = "TextAsset",
                                BaseClassName = "NamedObject",
                                UnityVersion = UnityVersionKey.Parse("2022.3.20f1"),
                                ReleaseTypeTree = BuildTextAssetTypeTree()
                            }
                        },
                        TpkCompressionType.Lz4);
                    File.WriteAllBytes(Path.Combine(schemaPath, "builtin.tpk"), tpkBytes);

                    var scriptDoc = new ExternalTypeTreeSchemaDocument
                    {
                        UnityVersion = "2022.3.62f2",
                        Classes =
                        {
                            JsonTypeTreeSchemaLoader.CreateEntryFromTypeTree(114, BuildHeroMonoBehaviourTypeTree(), scriptTypeIndex: 0, scriptHash: ScriptHashAlpha)
                        }
                    };
                    File.WriteAllText(Path.Combine(schemaPath, "custom_scripts.json"), JsonTypeTreeSchemaLoader.WriteJson(scriptDoc), Encoding.UTF8);
                }

                TypeTree resolvedMonoTypeTree;
                using (var am = new AssetsManager())
                {
                    am.LoadFiles(sourceAssetsPath);
                    var sf = Assert.Single(am.assetsFileList);
                    Assert.Equal(0, sf.ExternalTypeTreeCount);

                    var textAsset = Assert.Single(sf.Objects.OfType<TextAsset>());
                    var monoBehaviour = Assert.Single(sf.Objects.OfType<MonoBehaviour>());

                    // Before loading external schemas, stripped file has no TypeTrees -> Dump() & ToType() return null
                    Assert.Null(textAsset.Dump());
                    Assert.Null(textAsset.ToType());
                    Assert.Null(monoBehaviour.Dump());
                    Assert.Null(monoBehaviour.ToType());

                    // Load external schemas after file is already loaded
                    int loadedSchemaEntries = am.LoadExternalTypeTreeSchema(schemaPath);
                    Assert.Equal(2, loadedSchemaEntries);
                    Assert.Equal(2, sf.ExternalSchemaAttachedCount);
                    Assert.Equal(0, sf.ExternalTypeTreeCount);

                    // TextAsset Dump() & ToType() now succeed
                    string? textDump = textAsset.Dump();
                    Assert.NotNull(textDump);
                    Assert.Contains("readme", textDump);
                    Assert.Contains("stripped build text payload", textDump);

                    var textDict = textAsset.ToType();
                    Assert.NotNull(textDict);
                    Assert.Equal("readme", textDict!["m_Name"]);
                    Assert.Equal("stripped build text payload", textDict["m_Script"]);

                    // MonoBehaviour Dump() & ToType() now succeed with exact field values
                    string? mbDump = monoBehaviour.Dump();
                    Assert.NotNull(mbDump);
                    Assert.Contains("HeroConfig", mbDump);
                    Assert.Contains("100", mbDump);
                    Assert.Contains("Knight", mbDump);

                    var mbDict = monoBehaviour.ToType();
                    Assert.NotNull(mbDict);
                    Assert.Equal("HeroConfig", mbDict!["m_Name"]);
                    Assert.Equal(100, mbDict["health"]);
                    Assert.Equal(5.5f, mbDict["speed"]);
                    Assert.Equal("Knight", mbDict["title"]);
                    Assert.Equal(true, mbDict["isActive"]);

                    resolvedMonoTypeTree = monoBehaviour.serializedType!.m_Type!;
                    Assert.NotNull(resolvedMonoTypeTree);
                }

                // Edit the stripped MonoBehaviour using the externally resolved TypeTree
                string editedAssetsPath = Path.Combine(temp.FullName, "edited_stripped_build.assets");
                var editResult = MonoBehaviourFieldEditor.WriteStandaloneEditedCopy(
                    sourceAssetsPath,
                    pathId: 2L,
                    patches: new[]
                    {
                        new MonoBehaviourFieldPatch("health", "250"),
                        new MonoBehaviourFieldPatch("speed", "9.25"),
                        new MonoBehaviourFieldPatch("title", "Paladin"),
                        new MonoBehaviourFieldPatch("isActive", "false")
                    },
                    editedAssetsPath,
                    externalTypeTree: resolvedMonoTypeTree);

                Assert.Equal(2L, editResult.PathId);
                Assert.Equal(4, editResult.PatchedFieldCount);
                Assert.True(File.Exists(editedAssetsPath));

                // Re-open the edited stripped file in a fresh AssetsManager with schemas loaded BEFORE LoadFiles
                using (var verifyAm = new AssetsManager())
                {
                    Assert.Equal(2, verifyAm.LoadExternalTypeTreeSchema(schemaPath));
                    verifyAm.LoadFiles(editedAssetsPath);
                    var verifiedSf = Assert.Single(verifyAm.assetsFileList);
                    Assert.Equal(2, verifiedSf.ExternalSchemaAttachedCount);
                    Assert.Equal(0, verifiedSf.ExternalTypeTreeCount);

                    var verifiedText = Assert.Single(verifiedSf.Objects.OfType<TextAsset>());
                    var verifiedTextDict = verifiedText.ToType();
                    Assert.NotNull(verifiedTextDict);
                    Assert.Equal("readme", verifiedTextDict!["m_Name"]);
                    Assert.Equal("stripped build text payload", verifiedTextDict["m_Script"]);

                    var verifiedMb = Assert.Single(verifiedSf.Objects.OfType<MonoBehaviour>());
                    var verifiedMbDict = verifiedMb.ToType();
                    Assert.NotNull(verifiedMbDict);
                    Assert.Equal("HeroConfig", verifiedMbDict!["m_Name"]);
                    Assert.Equal(250, verifiedMbDict["health"]);
                    Assert.Equal(9.25f, verifiedMbDict["speed"]);
                    Assert.Equal("Paladin", verifiedMbDict["title"]);
                    Assert.Equal(false, verifiedMbDict["isActive"]);
                }
            }
            finally
            {
                temp.Delete(recursive: true);
            }
        }

        private static TypeTree BuildTextAssetTypeTree() => new()
        {
            m_Nodes = new List<TypeTreeNode>
            {
                MakeNode(0, "TextAsset", "Base", -1, 0, 0, 1, 0x8000),
                MakeNode(1, "string", "m_Name", -1, 1, 0, 1, 0x8000),
                MakeNode(2, "Array", "Array", -1, 2, 1, 1, 0x4000),
                MakeNode(3, "int", "size", 4, 3, 0, 1, 0),
                MakeNode(3, "char", "data", 1, 4, 0, 1, 0),
                MakeNode(1, "string", "m_Script", -1, 5, 0, 1, 0x8000),
                MakeNode(2, "Array", "Array", -1, 6, 1, 1, 0x4000),
                MakeNode(3, "int", "size", 4, 7, 0, 1, 0),
                MakeNode(3, "char", "data", 1, 8, 0, 1, 0)
            }
        };

        private static TypeTree BuildEditorTextAssetTypeTree()
        {
            var tree = BuildTextAssetTypeTree();
            tree.m_Nodes.Insert(1, MakeNode(1, "unsigned int", "m_ObjectHideFlags", 4, 1, 0, 1, 0));
            for (int i = 0; i < tree.m_Nodes.Count; i++)
            {
                tree.m_Nodes[i].m_Index = i;
            }
            return tree;
        }

        private static TypeTree BuildHeroMonoBehaviourTypeTree() => new()
        {
            m_Nodes = new List<TypeTreeNode>
            {
                MakeNode(0, "MonoBehaviour", "Base", -1, 0, 0, 1, 0x8000),
                MakeNode(1, "PPtr<GameObject>", "m_GameObject", 12, 1, 0, 1, 0),
                MakeNode(2, "int", "m_FileID", 4, 2, 0, 1, 0),
                MakeNode(2, "SInt64", "m_PathID", 8, 3, 0, 1, 0),
                MakeNode(1, "UInt8", "m_Enabled", 1, 4, 0, 1, 0x4000),
                MakeNode(1, "PPtr<MonoScript>", "m_Script", 12, 5, 0, 1, 0),
                MakeNode(2, "int", "m_FileID", 4, 6, 0, 1, 0),
                MakeNode(2, "SInt64", "m_PathID", 8, 7, 0, 1, 0),
                MakeNode(1, "string", "m_Name", -1, 8, 0, 1, 0x8000),
                MakeNode(2, "Array", "Array", -1, 9, 1, 1, 0x4000),
                MakeNode(3, "int", "size", 4, 10, 0, 1, 0),
                MakeNode(3, "char", "data", 1, 11, 0, 1, 0),
                MakeNode(1, "int", "health", 4, 12, 0, 1, 0),
                MakeNode(1, "float", "speed", 4, 13, 0, 1, 0),
                MakeNode(1, "string", "title", -1, 14, 0, 1, 0x8000),
                MakeNode(2, "Array", "Array", -1, 15, 1, 1, 0x4000),
                MakeNode(3, "int", "size", 4, 16, 0, 1, 0),
                MakeNode(3, "char", "data", 1, 17, 0, 1, 0),
                MakeNode(1, "bool", "isActive", 1, 18, 0, 1, 0x4000)
            }
        };

        private static TypeTree BuildMarkerTypeTree(string markerTypeName) => new()
        {
            m_Nodes = new List<TypeTreeNode>
            {
                MakeNode(0, markerTypeName, "Base", -1, 0, 0, 1, 0)
            }
        };

        private static TypeTreeNode MakeNode(int level, string type, string name, int byteSize, int index, int typeFlags, int version, int metaFlag) => new()
        {
            m_Level = level,
            m_Type = type,
            m_Name = name,
            m_ByteSize = byteSize,
            m_Index = index,
            m_TypeFlags = typeFlags,
            m_Version = version,
            m_MetaFlag = metaFlag
        };

        private static void AssertTypeTreesEqual(TypeTree expected, TypeTree actual)
        {
            Assert.Equal(expected.m_Nodes.Count, actual.m_Nodes.Count);
            for (int i = 0; i < expected.m_Nodes.Count; i++)
            {
                var e = expected.m_Nodes[i];
                var a = actual.m_Nodes[i];
                Assert.Equal(e.m_Level, a.m_Level);
                Assert.Equal(e.m_Type, a.m_Type);
                Assert.Equal(e.m_Name, a.m_Name);
                Assert.Equal(e.m_ByteSize, a.m_ByteSize);
                Assert.Equal(e.m_Index, a.m_Index);
                Assert.Equal(e.m_TypeFlags, a.m_TypeFlags);
                Assert.Equal(e.m_Version, a.m_Version);
                Assert.Equal(e.m_MetaFlag, a.m_MetaFlag);
            }
        }

        private static byte[] BuildCyclicNodeTpk()
        {
            byte[] blob;
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                var ver = UnityVersionKey.Parse("2022.3.20f1");
                bw.Write(0L); // CreationTime
                bw.Write(1); // Versions count
                bw.Write(ver.PackedValue);
                bw.Write(1); // ClassInfo count
                bw.Write(49); // ClassId
                bw.Write(1); // Classes count
                bw.Write(ver.PackedValue);
                bw.Write(true);
                bw.Write((ushort)0); // Name
                bw.Write((ushort)0); // Base
                bw.Write((byte)TpkUnityClassFlags.HasReleaseRootNode);
                bw.Write((ushort)0); // ReleaseRootNode = 0

                bw.Write(0); // CommonString.VersionInformation count
                bw.Write(0); // CommonString.StringBufferIndices count

                // NodeBuffer: node 0 -> child 1 -> child 0 (cycle!)
                bw.Write(2);
                bw.Write((ushort)0); bw.Write((ushort)1); bw.Write(-1); bw.Write((short)1); bw.Write((byte)0); bw.Write(0u); bw.Write((ushort)1); bw.Write((ushort)1);
                bw.Write((ushort)0); bw.Write((ushort)1); bw.Write(-1); bw.Write((short)1); bw.Write((byte)0); bw.Write(0u); bw.Write((ushort)1); bw.Write((ushort)0);

                // StringBuffer
                bw.Write(2);
                bw.Write("Cyclic");
                bw.Write("Base");
                bw.Flush();
                blob = ms.ToArray();
            }

            byte[] tpk = new byte[16 + blob.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(tpk.AsSpan(0, 4), TpkTypeTreeLoader.Magic);
            tpk[4] = 1;
            tpk[5] = (byte)TpkCompressionType.None;
            tpk[6] = 0;
            BinaryPrimitives.WriteInt32LittleEndian(tpk.AsSpan(8, 4), blob.Length);
            BinaryPrimitives.WriteInt32LittleEndian(tpk.AsSpan(12, 4), blob.Length);
            blob.CopyTo(tpk.AsSpan(16));
            return tpk;
        }

        // Builds a Unity format-22 stripped (m_EnableTypeTree = false) SerializedFile containing
        // PathID 1 = TextAsset and PathID 2 = MonoBehaviour (with m_ScriptID = mbScriptHash).
        private static byte[] BuildStrippedSerializedFile(
            string unityVersion,
            string textName,
            string textScript,
            byte[] mbScriptHash,
            string mbName,
            int health,
            float speed,
            string title,
            bool isActive)
        {
            const int headerSize = 48;

            byte[] textBlob;
            using (var objMs = new MemoryStream())
            using (var objBw = new BinaryWriter(objMs, Encoding.UTF8, leaveOpen: true))
            {
                WriteAlignedString(objBw, objMs, textName);
                WriteAlignedString(objBw, objMs, textScript);
                objBw.Flush();
                textBlob = objMs.ToArray();
            }

            byte[] mbBlob;
            using (var objMs = new MemoryStream())
            using (var objBw = new BinaryWriter(objMs, Encoding.UTF8, leaveOpen: true))
            {
                // PPtr<GameObject>
                objBw.Write(0);
                objBw.Write(100L);
                // m_Enabled (UInt8 + align 4)
                objBw.Write((byte)1);
                Align4(objBw, objMs);
                // PPtr<MonoScript>
                objBw.Write(0);
                objBw.Write(200L);
                // m_Name
                WriteAlignedString(objBw, objMs, mbName);
                // Custom fields
                objBw.Write(health);
                objBw.Write(speed);
                WriteAlignedString(objBw, objMs, title);
                objBw.Write(isActive ? (byte)1 : (byte)0);
                Align4(objBw, objMs);
                objBw.Flush();
                mbBlob = objMs.ToArray();
            }

            long textStart = 0;
            long mbStart = (textBlob.Length + 7) & ~7;

            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            bw.Write(new byte[headerSize]);
            bw.Write(Encoding.ASCII.GetBytes(unityVersion + "\0"));
            bw.Write((int)BuildTarget.StandaloneWindows64);
            bw.Write(false); // m_EnableTypeTree == false (stripped build)

            // Types (2): [0] TextAsset (49), [1] MonoBehaviour (114)
            bw.Write(2);
            // Type 0: TextAsset
            bw.Write(49);
            bw.Write(false); // m_IsStrippedType
            bw.Write((short)-1); // m_ScriptTypeIndex
            bw.Write(new byte[16]); // m_OldTypeHash
            // Type 1: MonoBehaviour
            bw.Write(114);
            bw.Write(false); // m_IsStrippedType
            bw.Write((short)0); // m_ScriptTypeIndex
            bw.Write(mbScriptHash); // m_ScriptID (16 bytes)
            bw.Write(new byte[16]); // m_OldTypeHash

            // Objects (2)
            bw.Write(2);
            // Object 0: TextAsset (PathID 1)
            Align4(bw, ms);
            bw.Write(1L);
            bw.Write(textStart);
            bw.Write((uint)textBlob.Length);
            bw.Write(0); // type index
            // Object 1: MonoBehaviour (PathID 2)
            Align4(bw, ms);
            bw.Write(2L);
            bw.Write(mbStart);
            bw.Write((uint)mbBlob.Length);
            bw.Write(1); // type index

            // Script types (1)
            bw.Write(1);
            bw.Write(0); // localSerializedFileIndex
            Align4(bw, ms);
            bw.Write(200L); // localIdentifierInFile

            bw.Write(0); // externals
            bw.Write(0); // ref types
            bw.Write((byte)0); // userInformation

            uint metadataSize = (uint)(ms.Position - headerSize);
            while (ms.Position % 16 != 0) bw.Write((byte)0);
            long dataOffset = ms.Position;

            bw.Write(textBlob);
            while ((ms.Position - dataOffset) % 8 != 0) bw.Write((byte)0);
            bw.Write(mbBlob);
            while ((ms.Position - dataOffset) % 8 != 0) bw.Write((byte)0);

            bw.Flush();
            var bytes = ms.ToArray();
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8), 22);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), metadataSize);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24), bytes.Length);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32), dataOffset);
            return bytes;

            static void WriteAlignedString(BinaryWriter writer, MemoryStream stream, string text)
            {
                byte[] utf8 = Encoding.UTF8.GetBytes(text);
                writer.Write(utf8.Length);
                writer.Write(utf8);
                Align4(writer, stream);
            }

            static void Align4(BinaryWriter writer, MemoryStream stream)
            {
                while ((stream.Position & 3) != 0)
                {
                    writer.Write((byte)0);
                }
            }
        }
    }
}
