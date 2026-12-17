using System;
using System.Collections.Generic;

namespace AssetStudio.Fuzzing.Formats
{
    public sealed class SfType
    {
        public int ClassId { get; init; }
        public bool Stripped { get; init; }
        public short ScriptTypeIndex { get; init; } = -1;
        public TypeTreeSpec? Tree { get; init; }
        public int[] Dependencies { get; init; } = Array.Empty<int>();
        public string KlassName { get; init; } = "Payload";
        public string Namespace { get; init; } = "Game";
        public string Assembly { get; init; } = "Assembly-CSharp";
    }

    public sealed record SfObject(long PathId, int TypeIndex, byte[] Data);

    public sealed record SfExternal(string Path, Guid Guid, int Type = 0);

    public sealed class SfSpec
    {
        public int Version { get; init; } = 22;
        public bool BigEndian { get; init; }
        public string UnityVersion { get; init; } = "2022.3.20f1";
        public int Platform { get; init; } = (int)BuildTarget.StandaloneWindows64;
        public bool EnableTypeTree { get; init; }
        public List<SfType> Types { get; init; } = new();
        public List<SfObject> Objects { get; init; } = new();
        public List<SfExternal> Externals { get; init; } = new();
        public List<SfType> RefTypes { get; init; } = new();
        public List<(int FileIndex, long PathId)> ScriptTypes { get; init; } = new();
        public string UserInformation { get; init; } = string.Empty;
        public bool BigIdEnabled { get; init; }
    }

    /// <summary>
    /// Writes Unity SerializedFiles for formats 5..23 in either endianness, with or without embedded TypeTrees
    /// (legacy recursive, blob, or format-23 'tthm' blocks). Mirrors <see cref="SerializedFile"/>'s reader so
    /// generated seeds are valid before mutation.
    /// </summary>
    public static class SerializedFileBuilder
    {
        public static readonly int[] SupportedVersions = { 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 19, 20, 21, 22, 23 };

        public static byte[] Build(SfSpec spec)
        {
            int v = spec.Version;
            var w = new BinWriter(bigEndian: true);

            if (v < 9)
            {
                w.U32(0).U32(0).U32((uint)v).U32(16);
                long dataStart = w.Position;
                var offsets = WriteObjectData(w, spec, dataStart);
                long metaStart = w.Position;
                w.U8(spec.BigEndian ? (byte)1 : (byte)0);
                w.BigEndian = spec.BigEndian;
                WriteMetadata(w, spec, offsets);
                long end = w.Position;
                w.PatchU32BE(0, (uint)(end - metaStart));
                w.PatchU32BE(4, (uint)end);
                return w.ToArray();
            }

            if (v < 22)
            {
                w.U32(0).U32(0).U32((uint)v).U32(0);
                w.U8(spec.BigEndian ? (byte)1 : (byte)0).Zeros(3);
            }
            else
            {
                w.U32(0).U32(0).U32((uint)v).U32(0);
                w.U8(spec.BigEndian ? (byte)1 : (byte)0).Zeros(3);
                w.U32(0).I64(0).I64(0).I64(0);
            }

            long headerEnd = w.Position;
            // Two passes: offsets inside the data area do not depend on metadata size (byteStart is relative).
            var relOffsets = ComputeRelativeOffsets(spec);
            w.BigEndian = spec.BigEndian;
            WriteMetadata(w, spec, relOffsets);
            long metadataSize = w.Position - headerEnd;
            w.Align(16);
            long dataOffset = w.Position;
            foreach (var obj in spec.Objects)
            {
                while ((w.Position - dataOffset) % 8 != 0) w.U8(0);
                w.Bytes(obj.Data);
            }
            long fileSize = w.Position;

            if (v < 22)
            {
                w.PatchU32BE(0, (uint)metadataSize);
                w.PatchU32BE(4, (uint)fileSize);
                w.PatchU32BE(12, (uint)dataOffset);
            }
            else
            {
                w.PatchU32BE(20, (uint)metadataSize);
                w.PatchI64BE(24, fileSize);
                w.PatchI64BE(32, dataOffset);
            }
            return w.ToArray();
        }

        private static List<long> ComputeRelativeOffsets(SfSpec spec)
        {
            var list = new List<long>(spec.Objects.Count);
            long pos = 0;
            foreach (var obj in spec.Objects)
            {
                pos = (pos + 7) & ~7L;
                list.Add(pos);
                pos += obj.Data.Length;
            }
            return list;
        }

        private static List<long> WriteObjectData(BinWriter w, SfSpec spec, long dataStart)
        {
            var list = new List<long>(spec.Objects.Count);
            foreach (var obj in spec.Objects)
            {
                while ((w.Position - dataStart) % 8 != 0) w.U8(0);
                list.Add(w.Position - dataStart);
                w.Bytes(obj.Data);
            }
            return list;
        }

        private static void WriteMetadata(BinWriter w, SfSpec spec, List<long> relOffsets)
        {
            int v = spec.Version;
            if (v >= 7) w.CString(spec.UnityVersion);
            if (v >= 8) w.I32(spec.Platform);
            if (v >= 13) w.Bool(spec.EnableTypeTree);
            bool typeTrees = v < 13 || spec.EnableTypeTree;

            w.I32(spec.Types.Count);
            foreach (var t in spec.Types)
            {
                WriteSerializedType(w, v, t, isRefType: false, typeTrees);
            }

            if (v >= 7 && v < 14) w.I32(spec.BigIdEnabled ? 1 : 0);

            w.I32(spec.Objects.Count);
            for (int i = 0; i < spec.Objects.Count; i++)
            {
                var obj = spec.Objects[i];
                var type = obj.TypeIndex >= 0 && obj.TypeIndex < spec.Types.Count ? spec.Types[obj.TypeIndex] : null;
                if (spec.BigIdEnabled && v >= 7 && v < 14) w.I64(obj.PathId);
                else if (v < 14) w.I32((int)obj.PathId);
                else { w.Align(4); w.I64(obj.PathId); }

                if (v >= 22) w.I64(relOffsets[i]); else w.U32((uint)relOffsets[i]);
                w.U32((uint)obj.Data.Length);
                if (v < 16)
                {
                    int classId = type?.ClassId ?? obj.TypeIndex;
                    w.I32(classId);
                    w.U16((ushort)classId);
                }
                else
                {
                    w.I32(obj.TypeIndex);
                }
                if (v < 11) w.U16(0);
                if (v >= 11 && v < 17) w.I16(type?.ScriptTypeIndex ?? -1);
                if (v == 15 || v == 16) w.U8(0);
            }

            if (v >= 11)
            {
                w.I32(spec.ScriptTypes.Count);
                foreach (var (fileIndex, pathId) in spec.ScriptTypes)
                {
                    w.I32(fileIndex);
                    if (v < 14) w.I32((int)pathId);
                    else { w.Align(4); w.I64(pathId); }
                }
            }

            w.I32(spec.Externals.Count);
            foreach (var ext in spec.Externals)
            {
                if (v >= 6) w.CString(string.Empty);
                if (v >= 5)
                {
                    w.Bytes(ext.Guid.ToByteArray());
                    w.I32(ext.Type);
                }
                w.CString(ext.Path);
            }

            if (v >= 20)
            {
                w.I32(spec.RefTypes.Count);
                foreach (var t in spec.RefTypes)
                {
                    WriteSerializedType(w, v, t, isRefType: true, typeTrees);
                }
            }

            if (v >= 5) w.CString(spec.UserInformation);
        }

        private static void WriteSerializedType(BinWriter w, int v, SfType t, bool isRefType, bool typeTrees)
        {
            w.I32(t.ClassId);
            if (v >= 16) w.Bool(t.Stripped);
            if (v >= 17) w.I16(t.ScriptTypeIndex);
            if (v >= 13)
            {
                if (isRefType && t.ScriptTypeIndex >= 0) w.Zeros(16);
                else if ((v < 16 && t.ClassId < 0) || (v >= 16 && t.ClassId == 114)) w.Zeros(16);
                w.Zeros(16); // old type hash
            }

            if (!typeTrees)
            {
                return;
            }

            var tree = t.Tree ?? new TypeTreeSpec().Add(0, "Base", "Base", -1);
            if (v >= 23)
            {
                w.Zeros(16); // TypeTree hash
                tree.WriteTthmBlock(w);
            }
            else if (v >= 12 || v == 10)
            {
                tree.WriteBlob(w, withRefTypeHash: v >= 19);
            }
            else
            {
                tree.WriteLegacyRecursive(w, v);
            }

            if (v >= 21)
            {
                if (isRefType)
                {
                    w.CString(t.KlassName).CString(t.Namespace).CString(t.Assembly);
                }
                else
                {
                    w.I32(t.Dependencies.Length);
                    foreach (int d in t.Dependencies) w.I32(d);
                }
            }
        }

        /// <summary>Unity version string that matches a serialized format (used by the version matrix seeds).</summary>
        public static string UnityVersionForFormat(int v) => v switch
        {
            <= 6 => "2.6.1f3",
            7 => "3.0.0b7",
            8 => "3.4.2f1",
            9 => "4.7.2f1",
            <= 14 => "5.0.0f4",
            15 => "5.4.6f3",
            16 => "5.5.0f3",
            17 => "2018.4.36f1",
            <= 19 => "2019.1.14f1",
            20 => "2019.2.21f1",
            21 => "2019.4.40f1",
            22 => "2022.3.20f1",
            _ => "6000.5.0f1"
        };
    }
}
