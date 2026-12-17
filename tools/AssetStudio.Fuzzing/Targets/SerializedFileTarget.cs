using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AssetStudio.Fuzzing.Engine;
using AssetStudio.Fuzzing.Formats;

namespace AssetStudio.Fuzzing.Targets
{
    /// <summary>
    /// SerializedFile headers (formats 5..23, both endiannesses), metadata, type table, object table, externals,
    /// reference types, ObjectReader and per-class object construction.
    /// </summary>
    public sealed class SerializedFileTarget : IFuzzTarget
    {
        public string Name => "serialized-file";
        public string Description => "SerializedFile header/metadata/object table/ObjectReader across formats 5-23, LE/BE";

        public MutationHints Hints { get; } = new()
        {
            ProtectedPrefix = 0,
            PreferBigEndian = false,
            MaxInputBytes = 256 * 1024,
            Dictionary = Dictionaries.SerializedFile
        };

        public IEnumerable<NamedSeed> BuiltinSeeds()
        {
            foreach (int v in SerializedFileBuilder.SupportedVersions)
            {
                foreach (bool be in new[] { false, true })
                {
                    if (be && v % 3 != 0 && v < 21)
                    {
                        continue; // keep the matrix small: every format LE, a spread of formats BE
                    }
                    yield return new NamedSeed($"sf_v{v:D2}_{(be ? "be" : "le")}_textassets", SeedFactory.SerializedTextAssets(v, be, typeTrees: v >= 13));
                }
            }
            yield return new NamedSeed("sf_v22_le_notypetree_stripped", SeedFactory.SerializedTextAssets(22, false, typeTrees: false));
            yield return new NamedSeed("sf_v21_le_reftypes_monobehaviour", SeedFactory.SerializedMonoBehaviour(21, false));
            yield return new NamedSeed("sf_v22_be_reftypes_monobehaviour", SeedFactory.SerializedMonoBehaviour(22, true));
            yield return new NamedSeed("sf_v23_le_tthm_monobehaviour", SeedFactory.SerializedMonoBehaviour(23, false));
            yield return new NamedSeed("sf_v17_le_bulk_object_table", SeedFactory.SerializedManyObjects(17, false, 48));
            yield return new NamedSeed("sf_v22_be_bulk_object_table", SeedFactory.SerializedManyObjects(22, true, 40));
            yield return new NamedSeed("sf_v09_le_bigid", SeedFactory.SerializedTextAssets(9, false, typeTrees: true, bigId: true));
        }

        public byte[] Generate(FuzzRng rng) => SeedFactory.RandomSerializedFile(rng);

        public string Execute(byte[] data, FuzzContext context)
        {
            var fb = new Feedback();
            using var ms = new MemoryStream(data, writable: false);
            using var reader = new FileReader("fuzz.assets", ms);
            fb.Add(reader.FileType.ToString());
            reader.Position = 0;
            var sf = new SerializedFile(reader, context.Manager);
            Walk(sf, context, fb, maxObjects: 24);
            return fb.ToString();
        }

        /// <summary>Parses objects of an already-opened SerializedFile through every reader layer.</summary>
        public static void Walk(SerializedFile sf, FuzzContext context, Feedback fb, int maxObjects)
        {
            fb.Add($"sf:v{(int)sf.header.m_Version}:{(sf.reader.Endian == EndianType.BigEndian ? "be" : "le")}:objs={Fz.Bucket(sf.m_Objects.Count)}:types={Fz.Bucket(sf.m_Types.Count)}");
            Fz.Controlled(() => sf.GetCapabilityReport(), fb, "caps");

            int index = 0;
            foreach (var info in sf.m_Objects)
            {
                if (index++ >= maxObjects)
                {
                    break;
                }

                var objectReader = new ObjectReader(sf.reader, sf, info);
                Object? obj = Fz.Controlled(() =>
                {
                    objectReader.Reset();
                    return AssetsManager.CreateObjectFromReader(objectReader);
                }, fb, "obj" + (int)objectReader.type);

                if (obj != null)
                {
                    AssetDeepProcessor.Process(obj, context, fb);
                }

                var tree = info.serializedType?.m_Type;
                if (tree?.m_Nodes is { Count: > 0 })
                {
                    TypeTreesTarget.ExerciseTree(tree, objectReader, context, fb);
                }
            }
        }
    }
}
