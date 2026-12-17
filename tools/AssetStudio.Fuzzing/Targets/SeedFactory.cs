using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using AssetStudio.Fuzzing.Engine;
using AssetStudio.Fuzzing.Formats;

namespace AssetStudio.Fuzzing.Targets
{
    /// <summary>Structure-aware seed builders and randomized generators shared by all targets.</summary>
    public static class SeedFactory
    {
        public static byte[] TextAssetPayload(string name, string script)
        {
            var w = new BinWriter(false);
            w.AlignedString(name).AlignedString(script);
            return w.ToArray();
        }

        public static byte[] SerializedTextAssets(int version, bool bigEndian, bool typeTrees, bool bigId = false)
        {
            var spec = new SfSpec
            {
                Version = version,
                BigEndian = bigEndian,
                UnityVersion = SerializedFileBuilder.UnityVersionForFormat(version),
                EnableTypeTree = typeTrees,
                BigIdEnabled = bigId,
                Types = { new SfType { ClassId = (int)ClassIDType.TextAsset, Tree = TypeTreeSpec.TextAsset() } },
                Externals = { new SfExternal("library/unity default resources", Guid.Parse("0000000000000000e000000000000000"), 0) },
                UserInformation = string.Empty
            };
            var w1 = new BinWriter(bigEndian);
            w1.AlignedString("SeedText").AlignedString("hello fuzzing world");
            var w2 = new BinWriter(bigEndian);
            w2.AlignedString("Second").AlignedString(new string('x', 37));
            spec.Objects.Add(new SfObject(1, 0, w1.ToArray()));
            spec.Objects.Add(new SfObject(2, 0, w2.ToArray()));
            return SerializedFileBuilder.Build(spec);
        }

        public static byte[] SerializedMonoBehaviour(int version, bool bigEndian)
        {
            var tree = TypeTreeSpec.RichMonoBehaviour();
            var spec = new SfSpec
            {
                Version = version,
                BigEndian = bigEndian,
                UnityVersion = SerializedFileBuilder.UnityVersionForFormat(version),
                EnableTypeTree = true,
                Types = { new SfType { ClassId = (int)ClassIDType.MonoBehaviour, ScriptTypeIndex = 0, Tree = tree } },
                ScriptTypes = { (0, 77L) },
                Externals = { new SfExternal("Assembly-CSharp.dll", Guid.NewGuid()) }
            };
            if (version >= 20)
            {
                spec.RefTypes.Add(new SfType { ClassId = 0, ScriptTypeIndex = 0, Tree = new TypeTreeSpec().Add(0, "Payload", "Base", -1).Add(1, "int", "value", 4), KlassName = "Payload" });
            }
            spec.Objects.Add(new SfObject(10, 0, RichMonoBehaviourPayload(bigEndian, 3, 2)));
            return SerializedFileBuilder.Build(spec);
        }

        public static byte[] RichMonoBehaviourPayload(bool bigEndian, int valueCount, int mapCount)
        {
            var w = new BinWriter(bigEndian);
            w.I32(0).I64(1);              // m_GameObject
            w.U8(1).Align(4);             // m_Enabled
            w.I32(1).I64(77);             // m_Script
            w.AlignedString("Hero");      // m_Name
            w.F32(1.5f).I64(BitConverter.DoubleToInt64Bits(0.25)).U8(1).Align(4);
            w.F32(1).F32(2).F32(3);
            w.I32(valueCount);
            for (int i = 0; i < valueCount; i++) w.I32(i * 7);
            w.Align(4);
            w.I32(mapCount);
            for (int i = 0; i < mapCount; i++)
            {
                w.AlignedString("k" + i);
                w.I32(i);
            }
            w.Align(4);
            w.AlignedBytes(new byte[] { 1, 2, 3, 4, 5 });
            return w.ToArray();
        }

        public static byte[] SerializedManyObjects(int version, bool bigEndian, int count)
        {
            var spec = new SfSpec
            {
                Version = version,
                BigEndian = bigEndian,
                UnityVersion = SerializedFileBuilder.UnityVersionForFormat(version),
                EnableTypeTree = false,
                Types = { new SfType { ClassId = (int)ClassIDType.TextAsset } }
            };
            for (int i = 0; i < count; i++)
            {
                var w = new BinWriter(bigEndian);
                w.AlignedString("obj" + i).AlignedString("payload-" + i);
                spec.Objects.Add(new SfObject(1000 + i, 0, w.ToArray()));
            }
            return SerializedFileBuilder.Build(spec);
        }

        /// <summary>Random but structurally coherent SerializedFile (random format, endianness, types, objects).</summary>
        public static byte[] RandomSerializedFile(FuzzRng rng)
        {
            int version = rng.Pick(SerializedFileBuilder.SupportedVersions);
            bool be = rng.Chance(30);
            bool typeTrees = version < 13 || rng.Chance(70);
            var spec = new SfSpec
            {
                Version = version,
                BigEndian = be,
                UnityVersion = rng.Chance(85) ? SerializedFileBuilder.UnityVersionForFormat(version) : RandomUnityVersion(rng),
                Platform = rng.Pick(Platforms),
                EnableTypeTree = typeTrees,
                BigIdEnabled = version >= 7 && version < 14 && rng.Chance(30)
            };

            int typeCount = rng.Next(1, 5);
            for (int t = 0; t < typeCount; t++)
            {
                var tree = rng.Chance(50) ? RandomTypeTree(rng, out _) : (rng.NextBool() ? TypeTreeSpec.TextAsset() : TypeTreeSpec.RichMonoBehaviour());
                int classId = rng.Chance(60) ? (int)ClassIDType.TextAsset : rng.Pick(InterestingClassIds);
                spec.Types.Add(new SfType
                {
                    ClassId = classId,
                    Stripped = rng.Chance(10),
                    ScriptTypeIndex = (short)(classId == 114 ? 0 : -1),
                    Tree = tree,
                    Dependencies = rng.Chance(20) ? new[] { rng.Next(-2, 8) } : Array.Empty<int>()
                });
            }

            int objectCount = rng.Chance(10) ? rng.Next(32, 80) : rng.Next(0, 6);
            for (int o = 0; o < objectCount; o++)
            {
                int typeIndex = rng.Next(typeCount);
                byte[] payload = spec.Types[typeIndex].ClassId == (int)ClassIDType.TextAsset && rng.Chance(70)
                    ? TextAssetPayloadFor(be, "o" + o, new string('a', rng.Next(0, 64)))
                    : RandomPayload(rng, be);
                spec.Objects.Add(new SfObject(rng.Chance(10) ? -rng.Next(1, 1000) : o + 1, typeIndex, payload));
            }

            int externals = rng.Next(0, 3);
            for (int e = 0; e < externals; e++)
            {
                spec.Externals.Add(new SfExternal(rng.Pick(ExternalPaths), Guid.Empty, rng.Next(0, 4)));
            }
            if (version >= 11 && rng.Chance(30))
            {
                spec.ScriptTypes.Add((rng.Next(0, 3), rng.Next(-5, 100)));
            }
            if (version >= 20 && rng.Chance(30))
            {
                spec.RefTypes.Add(new SfType { ClassId = 0, ScriptTypeIndex = (short)rng.Next(-1, 2), Tree = RandomTypeTree(rng, out _) });
            }
            return SerializedFileBuilder.Build(spec);
        }

        public static byte[] TextAssetPayloadFor(bool bigEndian, string name, string script)
        {
            var w = new BinWriter(bigEndian);
            w.AlignedString(name).AlignedString(script);
            return w.ToArray();
        }

        public static byte[] RandomPayload(FuzzRng rng, bool bigEndian)
        {
            var w = new BinWriter(bigEndian);
            int fields = rng.Next(0, 24);
            for (int i = 0; i < fields; i++)
            {
                switch (rng.Next(6))
                {
                    case 0: w.I32(rng.Next(0, 8)); break;              // plausible small count
                    case 1: w.I32(rng.Pick(BoundaryInts)); break;      // hostile count
                    case 2: w.AlignedString("s" + rng.Next(1000)); break;
                    case 3: w.F32((float)rng.Next(-100, 100)); break;
                    case 4: w.I64(rng.Next(-3, 300)); break;
                    default: w.U8((byte)rng.Next(256)).Align(4); break;
                }
            }
            return w.ToArray();
        }

        // ------------------------------------------------------------------------------------------------
        // Random TypeTrees: deep chains, multiple roots, level jumps, hostile array/map/registry layouts.
        // ------------------------------------------------------------------------------------------------

        public static TypeTreeSpec RandomTypeTree(FuzzRng rng, out bool hostile)
        {
            var t = new TypeTreeSpec();
            hostile = false;
            int mode = rng.Next(10);
            t.Add(0, rng.Pick(new[] { "MonoBehaviour", "TextAsset", "Base", "GameObject" }), "Base", -1);
            switch (mode)
            {
                case 0:
                    {
                        // Deep nesting bomb (beyond the TypeTreeHelper recursion guard).
                        hostile = true;
                        int depth = rng.Pick(new[] { 64, 129, 300, 1200 });
                        for (int d = 1; d <= depth && d < 255; d++) t.Add(d, "Nested" + d, "child", -1);
                        t.Add(Math.Min(depth + 1, 255), "int", "leaf", 4);
                        break;
                    }
                case 1:
                    {
                        // Level jumps / multiple roots / "cyclic" sibling tables.
                        hostile = true;
                        int n = rng.Next(4, 40);
                        for (int i = 0; i < n; i++) t.Add(rng.Next(0, 12), rng.Pick(TypeNames), "f" + i, rng.Pick(ByteSizes), (byte)(rng.Chance(10) ? 1 : 0), rng.Chance(30) ? 0x4000 : 0);
                        break;
                    }
                case 2:
                    {
                        // Nested arrays of arrays / maps of maps.
                        int depth = rng.Next(1, 8);
                        int level = 1;
                        for (int d = 0; d < depth; d++)
                        {
                            t.Add(level, rng.NextBool() ? "vector" : "map", "nest" + d, -1, 0, 0x4000);
                            t.Add(level + 1, "Array", "Array", -1, 1, 0x4000);
                            t.Add(level + 2, "int", "size", 4);
                            t.Add(level + 2, d == depth - 1 ? "int" : "pair", "data", d == depth - 1 ? 4 : -1);
                            level += 3;
                        }
                        break;
                    }
                case 3:
                    {
                        // ManagedReferencesRegistry (SerializeReference) layouts.
                        t.Add(1, "ManagedReferencesRegistry", "references", -1, 0, 0x4000);
                        t.Add(2, "int", "version", 4);
                        t.Add(2, "vector", "RefIds", -1, 0, 0x4000);
                        t.Add(3, "Array", "Array", -1, 1, 0x4000);
                        t.Add(4, "int", "size", 4);
                        t.Add(4, "ReferencedObject", "data", -1);
                        t.Add(5, "SInt64", "rid", 8);
                        t.Add(5, "ReferencedManagedType", "type", -1);
                        t.AddString(6, "class");
                        t.AddString(6, "ns");
                        t.AddString(6, "asm");
                        t.Add(5, "ReferencedObjectData", "data", -1);
                        break;
                    }
                default:
                    {
                        int n = rng.Next(1, 30);
                        int level = 1;
                        for (int i = 0; i < n; i++)
                        {
                            int kind = rng.Next(5);
                            if (kind == 0) { t.AddString(level, "s" + i); }
                            else if (kind == 1) { t.AddArray(level, "a" + i, rng.Pick(new[] { "int", "float", "UInt8", "SInt64", "char" }), rng.Pick(new[] { 1, 4, 8 })); }
                            else if (kind == 2) { t.Add(level, "TypelessData", "t" + i, -1, 0, 0x4000); t.Add(level + 1, "int", "size", 4); t.Add(level + 1, "UInt8", "data", 1); }
                            else if (kind == 3) { t.Add(level, "PPtr<Object>", "p" + i, 12); t.Add(level + 1, "int", "m_FileID", 4); t.Add(level + 1, "SInt64", "m_PathID", 8); }
                            else { t.Add(level, rng.Pick(TypeNames), "f" + i, rng.Pick(ByteSizes), 0, rng.Chance(25) ? 0x4000 : 0); }
                        }
                        break;
                    }
            }
            return t;
        }

        public static string RandomUnityVersion(FuzzRng rng) => rng.Pick(new[]
        {
            "5.6.7f1", "2017.4.40f1", "2018.4.36f1", "2019.4.40f1", "2020.3.48f1", "2021.3.45f1", "2022.3.20f1",
            "6000.0.30f1", "6000.5.0f1", "7000.0.0a22", "2022.3.62t19", "0.0.0", "", "9999.99.99x255", "2022.3.20f1\u0001\u00ff", "1.2", "abc"
        });

        public static readonly int[] Platforms =
        {
            (int)BuildTarget.StandaloneWindows64, (int)BuildTarget.Android, (int)BuildTarget.iOS, (int)BuildTarget.Switch,
            (int)BuildTarget.PS4, (int)BuildTarget.WebGL, (int)BuildTarget.XboxOne, (int)BuildTarget.StandaloneOSX, -2, 9999
        };

        public static readonly int[] InterestingClassIds =
        {
            1, 4, 21, 23, 25, 28, 33, 43, 48, 49, 74, 83, 89, 91, 114, 115, 117, 128, 137, 142, 150, 152, 187, 212, 213, 221, 329, 687078895, -1
        };

        public static readonly int[] BoundaryInts = { 0, 1, -1, 255, 65536, 0x7FFF_FFFF, int.MinValue, 0x4000_0000, 10_000_001 };

        private static readonly string[] TypeNames =
        {
            "int", "unsigned int", "UInt8", "SInt8", "UInt16", "SInt16", "SInt64", "UInt64", "float", "double", "bool", "char",
            "string", "Array", "vector", "map", "pair", "TypelessData", "PPtr<Object>", "Vector3f", "Quaternionf", "ManagedReferencesRegistry",
            "ReferencedObject", "ReferencedObjectData", "Hash128", "GUID", "staticvector", "set"
        };

        private static readonly int[] ByteSizes = { -1, 0, 1, 2, 4, 8, 12, 16, 0x7FFF_FFFF, -2 };

        private static readonly string[] ExternalPaths =
        {
            "library/unity default resources", "Resources/unity_builtin_extra", "archive:/CAB-123/CAB-123", "../../../etc/passwd",
            "C:\\Windows\\system.ini", "sharedassets0.assets", ""
        };

        // ------------------------------------------------------------------------------------------------
        // Raw format seeds used by the assets target.
        // ------------------------------------------------------------------------------------------------

        public static byte[] Fsb5Pcm16(int sampleCount = 64, bool loop = true)
        {
            var sampleData = new byte[sampleCount * 2];
            for (int i = 0; i < sampleData.Length; i++) sampleData[i] = (byte)(i * 13);
            var sh = new BinWriter(false);
            ulong packed = (loop ? 1UL : 0UL) | (8UL << 1) | (0UL << 5) | ((ulong)(sampleCount & 0x3FFFFFFF) << 34);
            sh.U64(packed);
            if (loop)
            {
                sh.U32((3u << 25) | (8u << 1));
                sh.U32(4).U32((uint)sampleCount - 4);
            }
            var sampleHeaders = sh.ToArray();
            var nameBytes = Encoding.UTF8.GetBytes("tone\0");
            var nameTable = new byte[4 + nameBytes.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(nameTable, 4);
            nameBytes.CopyTo(nameTable, 4);
            var header = new byte[60];
            "FSB5"u8.CopyTo(header);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), (uint)sampleHeaders.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), (uint)nameTable.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20), (uint)sampleData.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24), (uint)UnityAudioCodec.Pcm16);
            return header.Concat(sampleHeaders).Concat(nameTable).Concat(sampleData).ToArray();
        }

        /// <summary>Hand-encoded SMOL-V module: header + a handful of instructions (Capability, MemoryModel, Nop, Decorate).</summary>
        public static byte[] Smolv()
        {
            var w = new BinWriter(false);
            w.U32(0x534D4F4C).U32(0x00010300).U32(0).I32(16).U32(0);
            long decodedSizePos = w.Position;
            w.I32(0);
            // Each instruction: varint (len/op packed), then operands. Keep it simple: OpCapability (17), len 2, raw word.
            // Encoded length/op: len-1 = 1 -> ((1>>4)<<20)|((op>>4)<<4... rely on decoder for exact semantics; mutations explore the rest.
            byte[] body = { 0x11, 0x01, 0x00, 0x00, 0x00, 0x0E, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00 };
            w.Bytes(body);
            var bytes = w.ToArray();
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan((int)decodedSizePos), 20 + 8 + 12);
            return bytes;
        }

        public static byte[] SpirV()
        {
            var w = new BinWriter(false);
            w.U32(0x07230203).U32(0x00010000).U32(0).U32(8).U32(0);
            w.U32((2u << 16) | 17).U32(1);          // OpCapability Shader
            w.U32((3u << 16) | 14).U32(0).U32(1);   // OpMemoryModel Logical GLSL450
            w.U32((4u << 16) | 15).U32(4).U32(1).U32(0x6E69616D); // truncated OpEntryPoint
            return w.ToArray();
        }

        /// <summary>Minimal IL2CPP global-metadata.dat header (sanity + version + section table) with a tiny string table.</summary>
        public static byte[] Il2CppMetadata(int version = 29)
        {
            var w = new BinWriter(false);
            w.U32(0xFAB11BAF).I32(version);
            const int sectionPairs = 32;
            int tableEnd = 8 + sectionPairs * 8;
            var strings = Encoding.UTF8.GetBytes("Assembly-CSharp\0Game\0Hero\0Update\0");
            for (int i = 0; i < sectionPairs; i++)
            {
                if (i == 1)
                {
                    w.I32(tableEnd).I32(strings.Length); // string data
                }
                else
                {
                    w.I32(tableEnd + strings.Length).I32(0);
                }
            }
            w.Bytes(strings);
            w.Zeros(64);
            return w.ToArray();
        }

        public static byte[] RiffWav()
        {
            var w = new BinWriter(false);
            w.Bytes("RIFF"u8).U32(36 + 16).Bytes("WAVE"u8).Bytes("fmt "u8).U32(16).U16(1).U16(1).U32(8000).U32(16000).U16(2).U16(16);
            w.Bytes("data"u8).U32(16).Zeros(16);
            return w.ToArray();
        }

        public static byte[] OggPage()
        {
            var w = new BinWriter(false);
            w.Bytes("OggS"u8).U8(0).U8(2).U64(0).U32(1).U32(0).U32(0).U8(1).U8(30);
            w.U8(1).Bytes("vorbis"u8).U32(0).U8(2).U32(44100).U32(0).U32(128000).U32(0).U8(0xB8).U8(1);
            return w.ToArray();
        }
    }
}
