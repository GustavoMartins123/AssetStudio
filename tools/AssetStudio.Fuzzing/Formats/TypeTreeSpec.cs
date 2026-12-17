using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace AssetStudio.Fuzzing.Formats
{
    public sealed record TypeNodeSpec(int Level, string Type, string Name, int ByteSize, byte TypeFlags = 0, int MetaFlag = 0, ushort Version = 1);

    /// <summary>Flat TypeTree description (pre-order with levels, exactly like Unity's serialized node list).</summary>
    public sealed class TypeTreeSpec
    {
        public List<TypeNodeSpec> Nodes { get; } = new();

        public TypeTreeSpec Add(int level, string type, string name, int byteSize, byte typeFlags = 0, int metaFlag = 0)
        {
            Nodes.Add(new TypeNodeSpec(level, type, name, byteSize, typeFlags, metaFlag));
            return this;
        }

        public TypeTreeSpec AddString(int level, string name)
        {
            Add(level, "string", name, -1, 0, 0x4000);
            Add(level + 1, "Array", "Array", -1, 1, 0x4000);
            Add(level + 2, "int", "size", 4);
            Add(level + 2, "char", "data", 1);
            return this;
        }

        public TypeTreeSpec AddArray(int level, string name, string elementType, int elementSize, int metaFlag = 0x4000)
        {
            Add(level, "vector", name, -1, 0, metaFlag);
            Add(level + 1, "Array", "Array", -1, 1, metaFlag);
            Add(level + 2, "int", "size", 4);
            Add(level + 2, elementType, "data", elementSize);
            return this;
        }

        public TypeTree ToTypeTree()
        {
            var tree = new TypeTree { m_Nodes = new List<TypeTreeNode>(Nodes.Count) };
            for (int i = 0; i < Nodes.Count; i++)
            {
                var n = Nodes[i];
                tree.m_Nodes.Add(new TypeTreeNode
                {
                    m_Level = n.Level,
                    m_Type = n.Type,
                    m_Name = n.Name,
                    m_ByteSize = n.ByteSize,
                    m_TypeFlags = n.TypeFlags,
                    m_MetaFlag = n.MetaFlag,
                    m_Version = n.Version,
                    m_Index = i
                });
            }
            return tree;
        }

        /// <summary>TextAsset tree: m_Name + m_Script.</summary>
        public static TypeTreeSpec TextAsset()
        {
            var t = new TypeTreeSpec();
            t.Add(0, "TextAsset", "Base", -1, 0, 0x8000);
            t.AddString(1, "m_Name");
            t.AddString(1, "m_Script");
            return t;
        }

        /// <summary>A MonoBehaviour-ish tree mixing primitives, nested structs, arrays, maps and a PPtr.</summary>
        public static TypeTreeSpec RichMonoBehaviour()
        {
            var t = new TypeTreeSpec();
            t.Add(0, "MonoBehaviour", "Base", -1);
            t.Add(1, "PPtr<GameObject>", "m_GameObject", 12);
            t.Add(2, "int", "m_FileID", 4);
            t.Add(2, "SInt64", "m_PathID", 8);
            t.Add(1, "UInt8", "m_Enabled", 1, 0, 0x4000);
            t.Add(1, "PPtr<MonoScript>", "m_Script", 12);
            t.Add(2, "int", "m_FileID", 4);
            t.Add(2, "SInt64", "m_PathID", 8);
            t.AddString(1, "m_Name");
            t.Add(1, "float", "speed", 4);
            t.Add(1, "double", "ratio", 8);
            t.Add(1, "bool", "flag", 1, 0, 0x4000);
            t.Add(1, "Vector3f", "position", 12);
            t.Add(2, "float", "x", 4);
            t.Add(2, "float", "y", 4);
            t.Add(2, "float", "z", 4);
            t.AddArray(1, "values", "int", 4);
            t.Add(1, "map", "lookup", -1, 0, 0x4000);
            t.Add(2, "Array", "Array", -1, 1, 0x4000);
            t.Add(3, "int", "size", 4);
            t.Add(3, "pair", "data", -1);
            t.AddString(4, "first");
            t.Add(4, "int", "second", 4);
            t.Add(1, "TypelessData", "blob", -1, 0, 0x4000);
            t.Add(2, "int", "size", 4);
            t.Add(2, "UInt8", "data", 1);
            return t;
        }

        // ---------------------------------------------------------------------------------------
        // Encoders
        // ---------------------------------------------------------------------------------------

        public void WriteBlob(BinWriter w, bool withRefTypeHash)
        {
            var (strings, offsets) = BuildStringTable();
            w.I32(Nodes.Count);
            w.I32(strings.Length);
            WriteBlobNodes(w, offsets, withRefTypeHash);
            w.Bytes(strings);
        }

        /// <summary>Format 23 'tthm' self-describing TypeTree block, prefixed with its u32 size.</summary>
        public void WriteTthmBlock(BinWriter w)
        {
            var (strings, offsets) = BuildStringTable();
            int blockSize = 16 + Nodes.Count * 32 + strings.Length;
            w.U32((uint)blockSize);
            w.U32(0x7474686D);
            w.U32(23);
            w.I32(Nodes.Count);
            w.I32(strings.Length);
            WriteBlobNodes(w, offsets, withRefTypeHash: true);
            w.Bytes(strings);
        }

        /// <summary>Pre-format-10 recursive layout.</summary>
        public void WriteLegacyRecursive(BinWriter w, int formatVersion)
        {
            if (Nodes.Count == 0)
            {
                // Emit a single empty root so the structure stays parseable.
                WriteLegacyNode(w, new TypeNodeSpec(0, "Base", "Base", -1), formatVersion, 0, 0);
                return;
            }
            int index = 0;
            WriteLegacySubtree(w, ref index, formatVersion);
        }

        private void WriteLegacySubtree(BinWriter w, ref int index, int formatVersion)
        {
            var node = Nodes[index];
            int myIndex = index;
            var children = new List<int>();
            int j = index + 1;
            while (j < Nodes.Count && Nodes[j].Level > node.Level)
            {
                if (Nodes[j].Level == node.Level + 1)
                {
                    children.Add(j);
                }
                j++;
            }
            WriteLegacyNode(w, node, formatVersion, myIndex, children.Count);
            foreach (int child in children)
            {
                int c = child;
                WriteLegacySubtree(w, ref c, formatVersion);
            }
            index = j;
        }

        private static void WriteLegacyNode(BinWriter w, TypeNodeSpec node, int formatVersion, int index, int childCount)
        {
            w.CString(node.Type);
            w.CString(node.Name);
            w.I32(node.ByteSize);
            if (formatVersion == 2) w.I32(0);
            if (formatVersion != 3) w.I32(index);
            w.I32(node.TypeFlags);
            w.I32(node.Version);
            if (formatVersion != 3) w.I32(node.MetaFlag);
            w.I32(childCount);
        }

        private void WriteBlobNodes(BinWriter w, Dictionary<string, int> offsets, bool withRefTypeHash)
        {
            for (int i = 0; i < Nodes.Count; i++)
            {
                var n = Nodes[i];
                w.U16(n.Version);
                w.U8((byte)Math.Clamp(n.Level, 0, 255));
                w.U8(n.TypeFlags);
                w.U32((uint)offsets[n.Type]);
                w.U32((uint)offsets[n.Name]);
                w.I32(n.ByteSize);
                w.I32(i);
                w.I32(n.MetaFlag);
                if (withRefTypeHash) w.U64(0);
            }
        }

        private (byte[] Strings, Dictionary<string, int> Offsets) BuildStringTable()
        {
            var offsets = new Dictionary<string, int>(StringComparer.Ordinal);
            var sb = new List<byte>();
            foreach (var s in Nodes.SelectMany(n => new[] { n.Type, n.Name }))
            {
                if (!offsets.ContainsKey(s))
                {
                    offsets[s] = sb.Count;
                    sb.AddRange(Encoding.UTF8.GetBytes(s));
                    sb.Add(0);
                }
            }
            return (sb.ToArray(), offsets);
        }
    }
}
