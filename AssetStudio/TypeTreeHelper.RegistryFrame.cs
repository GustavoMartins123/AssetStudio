using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Text;

namespace AssetStudio
{
    public static partial class TypeTreeHelper
    {
        // In formats 26 and 28 the marked field is preceded by a separate SerializeReference frame.
        internal const int RegistryFrameFlag = 0x10;

        private static bool HasRegistryFrame(ObjectReader reader, TypeTreeNode node) =>
            reader.HasSharedTypeTrees && (node.m_TypeFlags & RegistryFrameFlag) != 0;

        internal sealed record RegistryFrameDirectory(
            (string Class, string Namespace, string Assembly)[] Types,
            (long Rid, int Type, uint Size)[] Entries,
            long PayloadStart, long End);

        private static long ReadRegistryFrameEnd(ObjectReader reader)
        {
            CheckObjectBytesAvailable(reader, 8);
            int version = reader.ReadInt32();
            if (version != 3) throw new InvalidDataException($"Unsupported managed reference registry version {version}.");
            uint size = reader.ReadUInt32();
            CheckObjectBytesAvailable(reader, size);
            return reader.Position + size;
        }

        internal static RegistryFrameDirectory ReadRegistryFrameDirectory(ObjectReader reader)
        {
            long end = ReadRegistryFrameEnd(reader);
            var frame = BoundedRegistryReader(reader, end);
            int typeCount = ReadRegistryCount(frame, 12);
            var types = new (string Class, string Namespace, string Assembly)[typeCount];
            for (int i = 0; i < types.Length; i++)
            {
                CheckObjectBytesAvailable(frame, 12);
                string cls = frame.ReadAlignedString();
                CheckObjectBytesAvailable(frame, 4);
                string ns = frame.ReadAlignedString();
                CheckObjectBytesAvailable(frame, 4);
                string asm = frame.ReadAlignedString();
                types[i] = (cls, ns, asm);
            }

            int count = ReadRegistryCount(frame, 16);
            var entries = new (long Rid, int Type, uint Size)[count];
            for (int i = 0; i < entries.Length; i++)
                entries[i] = (frame.ReadInt64(), frame.ReadInt32(), frame.ReadUInt32());

            return new RegistryFrameDirectory(types, entries, frame.Position, end);
        }

        private static int ReadRegistryCount(ObjectReader input, int entrySize)
        {
            CheckObjectBytesAvailable(input, 4);
            int count = input.ReadInt32();
            ValidateCollectionCount(input, count, entrySize, "registry");
            return count;
        }

        // The nested readers share the cursor and retain the file's absolute alignment.
        private static ObjectReader BoundedRegistryReader(ObjectReader input, long endPosition)
        {
            long span = endPosition - input.Position;
            if (span < 0 || span > uint.MaxValue)
                throw new InvalidDataException($"Managed reference registry range ({input.Position}..{endPosition}) exceeds 32-bit object size.");
            return new(input, input.assetsFile, new ObjectInfo
            {
                byteStart = input.Position,
                byteSize = (uint)span,
                classID = (int)input.type,
                m_PathID = input.m_PathID
            });
        }

        private static OrderedDictionary ReadRegistryFrame(ObjectReader reader, int depth, StringBuilder? dump = null, int level = 0)
        {
            ValidateDepth(depth);
            var (types, entries, _, end) = ReadRegistryFrameDirectory(reader);
            var frame = BoundedRegistryReader(reader, end);
            List<object> objects = [with(capacity: Math.Min(entries.Length, MaxInitialCollectionCapacity))];
            dump?.Append('\t', level).Append("ManagedReferencesRegistry references (version 3)\r\n");
            foreach (var entry in entries)
            {
                CheckObjectBytesAvailable(frame, entry.Size);
                long objectEnd = frame.Position + entry.Size;
                var data = new OrderedDictionary();
                (string Class, string Namespace, string Assembly) type = ("", "", "");
                if (entry.Type != -1)
                {
                    if ((uint)entry.Type >= (uint)types.Length)
                        throw new InvalidDataException($"Invalid registry type index {entry.Type}.");
                    type = types[entry.Type];
                    var tree = ResolveReferencedType(reader.assetsFile, type.Class, type.Namespace, type.Assembly)?.m_Type;
                    if (tree == null || tree.m_Nodes == null || tree.m_Nodes.Count == 0)
                        throw new InvalidDataException($"Missing or empty registry TypeTree for {type.Class}.");
                    var payload = BoundedRegistryReader(frame, objectEnd);
                    var siblings = GetNextSiblingTable(tree.m_Nodes);
                    dump?.Append('\t', level + 1).Append("rid ").Append(entry.Rid).Append(' ').Append(type.Class).Append("\r\n");
                    for (int j = 1; j < tree.m_Nodes.Count; j++)
                    {
                        if (dump != null)
                            ReadStringValue(dump, tree.m_Nodes, siblings, payload, ref j, depth + 1, level + 1);
                        else
                            data[tree.m_Nodes[j].m_Name] = ReadValue(tree.m_Nodes, siblings, payload, ref j, depth + 1);
                    }
                    if ((tree.m_Nodes[0].m_MetaFlag & 0x4000) != 0) payload.AlignStream();
                }
                else if (entry.Rid != -2 || entry.Size != 0)
                    throw new InvalidDataException($"Invalid untyped registry entry {entry.Rid}.");
                else
                    dump?.Append('\t', level + 1).Append("rid -2 (null)\r\n");

                if (frame.Position != objectEnd)
                    throw new InvalidDataException($"Managed reference {entry.Rid} did not consume its declared size.");
                if (dump == null)
                    objects.Add(new OrderedDictionary
                    {
                        ["rid"] = entry.Rid,
                        ["type"] = new OrderedDictionary { ["class"] = type.Class, ["ns"] = type.Namespace, ["asm"] = type.Assembly },
                        ["data"] = data
                    });
            }
            if (frame.Position != end) throw new InvalidDataException("Unexpected bytes in managed reference registry.");
            return new OrderedDictionary { ["version"] = 3, ["RefIds"] = objects };
        }
    }
}
