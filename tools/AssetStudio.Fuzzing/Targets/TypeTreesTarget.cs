using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AssetStudio.Fuzzing.Engine;
using AssetStudio.Fuzzing.Formats;
using AssetStudio.Scripting;

namespace AssetStudio.Fuzzing.Targets
{
    /// <summary>
    /// Binary TypeTree blobs (embedded in SerializedFiles, formats 10-23 + legacy recursive), deep/cyclic trees,
    /// TypeTreeHelper read/dump/skip, schema diff, script reconstruction, and external .tpk / JSON schemas.
    /// Input dispatch: "TPK*" magic → TPK package; leading '{' → JSON schema; otherwise a SerializedFile with TypeTrees.
    /// </summary>
    public sealed class TypeTreesTarget : IFuzzTarget
    {
        public string Name => "typetrees";
        public string Description => "TypeTree blobs, deep/cyclic trees, TypeTreeHelper, stripped fallbacks, .tpk and JSON schemas";

        public MutationHints Hints { get; } = new()
        {
            ProtectedPrefix = 4,
            PreferBigEndian = false,
            MaxInputBytes = 256 * 1024,
            Dictionary = Dictionaries.TypeTrees
        };

        public IEnumerable<NamedSeed> BuiltinSeeds()
        {
            foreach (int v in new[] { 9, 10, 13, 17, 19, 21, 22, 23 })
            {
                yield return new NamedSeed($"tt_sf_v{v:D2}_monobehaviour", SeedFactory.SerializedMonoBehaviour(v, bigEndian: v == 17));
            }
            yield return new NamedSeed("tt_sf_v22_textasset_be", SeedFactory.SerializedTextAssets(22, true, typeTrees: true));
            yield return new NamedSeed("tt_sf_v22_deep_bomb_300", WrapTree(22, DeepTree(300), new byte[64]));
            yield return new NamedSeed("tt_sf_v22_multi_root_cyclic", WrapTree(22, MultiRootTree(), new byte[32]));
            yield return new NamedSeed("tt_sf_v22_registry", WrapTree(22, SeedFactory.RandomTypeTree(new FuzzRng(3), out _), new byte[48]));
            yield return new NamedSeed("tt_sf_v22_stripped_no_tree", SeedFactory.SerializedTextAssets(22, false, typeTrees: false));
            yield return new NamedSeed("tt_json_textasset", Encoding.UTF8.GetBytes(JsonSchema(TypeTreeSpec.TextAsset(), 49)));
            yield return new NamedSeed("tt_json_monobehaviour", Encoding.UTF8.GetBytes(JsonSchema(TypeTreeSpec.RichMonoBehaviour(), 114)));
            yield return new NamedSeed("tt_tpk_none", Tpk(TpkCompressionType.None));
            yield return new NamedSeed("tt_tpk_lz4", Tpk(TpkCompressionType.Lz4));
            yield return new NamedSeed("tt_tpk_brotli", Tpk(TpkCompressionType.Brotli));
        }

        public byte[] Generate(FuzzRng rng)
        {
            var tree = SeedFactory.RandomTypeTree(rng, out _);
            int pick = rng.Next(10);
            if (pick < 6)
            {
                int version = rng.Pick(new[] { 9, 10, 12, 13, 15, 17, 19, 20, 21, 22, 23 });
                var payload = rng.Chance(30) ? SeedFactory.RichMonoBehaviourPayload(false, rng.Next(0, 5), rng.Next(0, 3)) : SeedFactory.RandomPayload(rng, false);
                return WrapTree(version, tree, payload, rng.Chance(20));
            }
            if (pick < 8)
            {
                return Encoding.UTF8.GetBytes(JsonSchema(tree, rng.Pick(SeedFactory.InterestingClassIds)));
            }
            return Tpk(rng.Pick(new[] { TpkCompressionType.None, TpkCompressionType.Lz4, TpkCompressionType.Brotli }), tree);
        }

        public string Execute(byte[] data, FuzzContext context)
        {
            var fb = new Feedback();
            int first = 0;
            while (first < data.Length && first < 16 && data[first] is (byte)' ' or (byte)'\n' or (byte)'\r' or (byte)'\t' or 0xEF or 0xBB or 0xBF)
            {
                first++;
            }

            if (TpkTypeTreeLoader.HasTpkMagic(data))
            {
                fb.Add("tpk");
                var package = TpkTypeTreeLoader.Load(data, "fuzz.tpk");
                fb.Add($"classes={Fz.Bucket(package.ClassInformation.Count)}:versions={Fz.Bucket(package.Versions.Count)}");
                var payload = data.AsSpan(Math.Max(0, data.Length - 256)).ToArray();
                foreach (var info in package.ClassInformation.Take(8))
                {
                    foreach (var version in package.Versions.Take(3))
                    {
                        int[] ver = { version.Major, version.Minor, version.Build, version.TypeNumber };
                        foreach (bool editor in new[] { false, true })
                        {
                            TypeTree? tree = null;
                            if (Fz.Controlled(() => package.TryBuildTypeTree(info.Id, ver, out tree, preferEditor: editor), fb, "tpkbuild") && tree != null)
                            {
                                ExerciseDetachedTree(tree, info.Id, payload, context, fb);
                            }
                        }
                    }
                }
                Fz.Controlled(() => TpkTypeTreeLoader.LoadEntries(data, "fuzz.tpk").Take(16).Select(e => e.GetTypeTree()).ToList(), fb, "tpkentries");
                return fb.ToString();
            }

            if (first < data.Length && data[first] is (byte)'{' or (byte)'[')
            {
                fb.Add("json");
                string text = Encoding.UTF8.GetString(data);
                var entries = JsonTypeTreeSchemaLoader.LoadJson(text, "fuzz.json");
                fb.Add("entries=" + Fz.Bucket(entries.Count));
                var payload = data.AsSpan(Math.Max(0, data.Length - 128)).ToArray();
                foreach (var entry in entries.Take(8))
                {
                    TypeTree? tree = Fz.Controlled(() => entry.GetTypeTree(), fb, "jsontree");
                    if (tree != null)
                    {
                        ExerciseDetachedTree(tree, entry.ClassId, payload, context, fb);
                    }
                }
                return fb.ToString();
            }

            fb.Add("sf");
            using var ms = new MemoryStream(data, writable: false);
            using var reader = new FileReader("fuzz-typetrees.assets", ms);
            reader.Position = 0;
            var sf = new SerializedFile(reader, context.Manager);
            fb.Add($"v{(int)sf.header.m_Version}:types={Fz.Bucket(sf.m_Types.Count)}");
            int objects = 0;
            foreach (var info in sf.m_Objects)
            {
                if (objects++ >= 16)
                {
                    break;
                }
                var tree = info.serializedType?.m_Type;
                if (tree?.m_Nodes is not { Count: > 0 })
                {
                    fb.Add("notree");
                    continue;
                }
                var objectReader = new ObjectReader(sf.reader, sf, info);
                ExerciseTree(tree, objectReader, context, fb);
            }
            foreach (var refType in (sf.m_RefTypes ?? new List<SerializedType>()).Take(8))
            {
                if (refType.m_Type?.m_Nodes is { Count: > 0 })
                {
                    ExerciseStructural(refType.m_Type, refType.classID, context, fb);
                }
            }
            if (sf.m_Types.Count >= 2 && sf.m_Types[0].m_Type != null && sf.m_Types[1].m_Type != null)
            {
                Fz.Controlled(() => TypeTreeSchemaDiff.Compare(sf.m_Types[0].m_Type, sf.m_Types[1].m_Type, "a", "b"), fb, "diff2");
            }
            return fb.ToString();
        }

        /// <summary>Every TypeTreeHelper entry point against one object payload, plus the structural utilities.</summary>
        public static void ExerciseTree(TypeTree tree, ObjectReader objectReader, FuzzContext context, Feedback fb)
        {
            var nodes = tree.m_Nodes;
            fb.Add("nodes=" + Fz.Bucket(nodes.Count));
            int[]? next = Fz.Controlled(() => TypeTreeHelper.GetNextSiblingTable(nodes), fb, "siblings");
            Fz.Controlled(() => { objectReader.Reset(); TypeTreeHelper.ReadType(tree, objectReader, context.Limits); }, fb, "read");
            Fz.Controlled(() => { objectReader.Reset(); TypeTreeHelper.ReadTypeString(tree, objectReader, context.Limits); }, fb, "dump");
            Fz.Controlled(() =>
            {
                objectReader.Reset();
                TypeTreeHelper.TryReadType(tree, objectReader, context.Limits, out _, out _);
            }, fb, "tryread");
            if (next != null)
            {
                Fz.Controlled(() =>
                {
                    objectReader.Reset();
                    int index = 0;
                    TypeTreeHelper.SkipNode(nodes, next, objectReader, ref index, context.Limits);
                }, fb, "skip");
            }
            ExerciseStructural(tree, (int)objectReader.type, context, fb);
        }

        private static void ExerciseStructural(TypeTree tree, int classId, FuzzContext context, Feedback fb)
        {
            Fz.Controlled(() => TypeTreeSchemaDiff.Flatten(tree), fb, "flatten");
            Fz.Controlled(() => TypeTreeSchemaDiff.Compare(tree, tree, "l", "r", classId), fb, "diff");
            Fz.Controlled(() => { TypeTreeScriptReconstructor.TryReconstruct(new ScriptLookupRequest { ClassName = "FuzzBehaviour", Namespace = "Fuzz" }, tree); }, fb, "script");
            Fz.Controlled(() => TypeTreeScriptReconstructor.ExtractTopLevelFieldTypes(tree), fb, "fields");
            Fz.Controlled(() =>
            {
                var entry = JsonTypeTreeSchemaLoader.CreateEntryFromTypeTree(Math.Max(0, classId), tree);
                var json = JsonTypeTreeSchemaLoader.WriteJson(new ExternalTypeTreeSchemaDocument { UnityVersion = "2022.3.20f1", Classes = { entry } });
                foreach (var reloaded in JsonTypeTreeSchemaLoader.LoadJson(json, "roundtrip.json"))
                {
                    reloaded.GetTypeTree();
                }
            }, fb, "jsonroundtrip");
        }

        /// <summary>Runs a schema-provided tree against a synthetic object payload (stripped-TypeTree fallback path).</summary>
        private static void ExerciseDetachedTree(TypeTree tree, int classId, byte[] payload, FuzzContext context, Feedback fb)
        {
            var sfBytes = SerializedFileBuilder.Build(new SfSpec
            {
                Version = 22,
                EnableTypeTree = false,
                Types = { new SfType { ClassId = classId is > 0 and < 0xFFFF ? classId : 114 } },
                Objects = { new SfObject(1, 0, payload) }
            });
            using var ms = new MemoryStream(sfBytes, writable: false);
            using var reader = new FileReader("detached.assets", ms);
            reader.Position = 0;
            var sf = new SerializedFile(reader, context.Manager);
            foreach (var info in sf.m_Objects)
            {
                var objectReader = new ObjectReader(sf.reader, sf, info);
                ExerciseTree(tree, objectReader, context, fb);
            }
        }

        // ------------------------------------------------------------------------------------------------
        // Seed helpers
        // ------------------------------------------------------------------------------------------------

        public static byte[] WrapTree(int version, TypeTreeSpec tree, byte[] payload, bool bigEndian = false)
        {
            var spec = new SfSpec
            {
                Version = version,
                BigEndian = bigEndian,
                UnityVersion = SerializedFileBuilder.UnityVersionForFormat(version),
                EnableTypeTree = true,
                Types = { new SfType { ClassId = 114, ScriptTypeIndex = 0, Tree = tree } },
                ScriptTypes = { (0, 1L) },
                Objects = { new SfObject(5, 0, payload) }
            };
            return SerializedFileBuilder.Build(spec);
        }

        public static TypeTreeSpec DeepTree(int depth)
        {
            var t = new TypeTreeSpec();
            for (int d = 0; d <= depth && d < 255; d++) t.Add(d, "Nested" + d, d == 0 ? "Base" : "child", -1);
            t.Add(Math.Min(depth + 1, 255), "int", "leaf", 4);
            return t;
        }

        public static TypeTreeSpec MultiRootTree()
        {
            var t = new TypeTreeSpec();
            t.Add(0, "Base", "Base", -1).Add(2, "int", "jump", 4).Add(0, "Base", "SecondRoot", -1).Add(1, "Array", "Array", -1, 1)
             .Add(1, "int", "size", 4).Add(3, "float", "orphan", 4).Add(1, "vector", "v", -1, 0, 0x4000);
            return t;
        }

        public static string JsonSchema(TypeTreeSpec tree, int classId)
        {
            var entry = JsonTypeTreeSchemaLoader.CreateEntryFromTypeTree(Math.Max(0, classId), tree.ToTypeTree());
            return JsonTypeTreeSchemaLoader.WriteJson(new ExternalTypeTreeSchemaDocument { UnityVersion = "2022.3.20f1", Classes = { entry } });
        }

        public static byte[] Tpk(TpkCompressionType compression, TypeTreeSpec? extra = null)
        {
            var entries = new List<TpkClassBuildEntry>
            {
                new()
                {
                    ClassId = 49, ClassName = "TextAsset", BaseClassName = "NamedObject",
                    UnityVersion = UnityVersionKey.Parse("2022.3.20f1"),
                    ReleaseTypeTree = TypeTreeSpec.TextAsset().ToTypeTree(),
                    EditorTypeTree = TypeTreeSpec.TextAsset().ToTypeTree()
                },
                new()
                {
                    ClassId = 114, ClassName = "MonoBehaviour", BaseClassName = "Behaviour",
                    UnityVersion = UnityVersionKey.Parse("2019.4.40f1"),
                    ReleaseTypeTree = (extra ?? TypeTreeSpec.RichMonoBehaviour()).ToTypeTree()
                }
            };
            return TpkTypeTreeWriter.BuildTpkBytes(entries, compression, creationTimeTicks: 1234L, commonStrings: new[] { "Base", "m_Name", "string", "Array", "int" });
        }
    }
}
