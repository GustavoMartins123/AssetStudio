using System;
using System.Collections.Generic;
using System.IO;

namespace AssetStudio
{
    public partial class SerializedFile
    {
        private const int SharedSubtreeFlag = 0x20;
        private Dictionary<TypeTree, Guid[]>? sharedTreeReferences;
        internal bool HasMismatchedSharedTreeVersion { get; private set; }

        private void ReadSharedTreeBlock(uint size, TypeTree tree)
        {
            // The extended SerializedFile header occupies 48 bytes.
            if (size > 48L + header.m_MetadataSize - reader.Position)
                throw new InvalidDataException($"Shared TypeTree block exceeds the metadata in {fileName}.");
            var hashes = ReadTypeTreeData(reader, size, tree, fileName, shared: true, out uint dataVersion, canonicalPool: assetsManager?.TypeTreePool);
            // Reading recognizes both encodings. Writes require the native encoding for each format.
            uint nativeVersion = header.m_Version == SerializedFileFormatVersion.SharedTypeTreesFormat26 ? 33u : 35u;
            HasMismatchedSharedTreeVersion |= dataVersion != nativeVersion;
            (sharedTreeReferences ??= new()).Add(tree, hashes);
        }

        private void ReadSharedTypeTrees()
        {
            int count = reader.ReadInt32();
            if (count < 0 || (long)count * 20 > 48L + header.m_MetadataSize - reader.Position)
                throw new InvalidDataException($"Invalid shared TypeTree count {count} in {fileName}.");
            SharedTypeTreeDefinitionCount = count;
            Dictionary<Guid, TypeTree> definitions = [with(capacity: count)];
            Span<byte> hashBytes = stackalloc byte[16];
            for (int i = 0; i < count; i++)
            {
                reader.ReadExactly(hashBytes);
                var hash = new Guid(hashBytes);
                var tree = new TypeTree();
                ReadSharedTreeBlock(reader.ReadUInt32(), tree);
                if (tree.m_Nodes.Count == 0 || tree.m_Nodes[0].m_Level != 0 ||
                    (tree.m_Nodes[0].m_TypeFlags & SharedSubtreeFlag) != 0 || !definitions.TryAdd(hash, tree))
                    throw new InvalidDataException($"Invalid shared TypeTree definition {hash} in {fileName}.");
            }

            // A small graph can otherwise expand exponentially by reusing the same children.
            int remainingNodes = 4_000_000;
            foreach (var types in new[] { m_Types, m_RefTypes })
            {
                if (types == null) continue;
                foreach (var type in types)
                {
                    if (type.m_Type is not { } tree) continue;
                    List<TypeTreeNode> nodes = [with(capacity: tree.m_Nodes.Count)];
                    long stringOffset = 0;
                    Dictionary<TypeTree, uint> stringOffsets = [with(capacity: 1)];
                    HashSet<TypeTree> activeTrees = [with(capacity: 1)];
                    AppendNodes(tree, 0, 0, 0);
                    tree.m_Nodes = assetsManager != null && nodes.Count > 0
                        ? assetsManager.GetOrInternCanonicalTypeTreeNodes(nodes, TypeTreeSchemaContext.FromSerializedFile(this))
                        : nodes;
                    // All node strings are already resolved on m_Type / m_Name; drop dead raw buffer to keep RAM minimal.
                    tree.m_StringBuffer = Array.Empty<byte>();

                    void AppendNodes(TypeTree source, int start, int levelOffset, int indexOffset)
                    {
                        if (!activeTrees.Add(source))
                            throw new InvalidDataException($"Circular shared TypeTree reference in {fileName}.");
                        try
                        {
                            if (!stringOffsets.TryGetValue(source, out uint bufferOffset))
                            {
                                if (stringOffset > uint.MaxValue)
                                    throw new InvalidDataException($"Expanded TypeTree string buffer overflow in {fileName}.");
                                bufferOffset = (uint)stringOffset;
                                stringOffset += source.m_StringBuffer.Length;
                                stringOffsets.Add(source, bufferOffset);
                            }
                            for (int j = start; j < source.m_Nodes.Count; j++)
                            {
                                var original = source.m_Nodes[j];
                                if (--remainingNodes < 0 || (j > 0 && original.m_Level == 0))
                                    throw new InvalidDataException($"Invalid expanded TypeTree in {fileName}.");
                                var node = original.Copy();
                                long expandedLevel = (long)node.m_Level + levelOffset;
                                if (expandedLevel < 0 || expandedLevel > MaxTypeTreeDepth)
                                    throw new InvalidDataException($"Shared TypeTree exceeds the maximum depth in {fileName}.");
                                node.m_Level = (int)expandedLevel;
                                long expandedIndex = (long)node.m_Index + indexOffset;
                                if (expandedIndex < int.MinValue || expandedIndex > int.MaxValue)
                                    throw new InvalidDataException($"Expanded TypeTree node index overflow in {fileName}.");
                                node.m_Index = (int)expandedIndex;
                                if ((node.m_TypeStrOffset & 0x80000000) == 0) node.m_TypeStrOffset += bufferOffset;
                                if ((node.m_NameStrOffset & 0x80000000) == 0) node.m_NameStrOffset += bufferOffset;
                                nodes.Add(node);
                                if ((node.m_TypeFlags & SharedSubtreeFlag) == 0) continue;
                                if (sharedTreeReferences == null || !sharedTreeReferences.TryGetValue(source, out var hashes) ||
                                    node.m_RefTypeHash >= (ulong)hashes.Length ||
                                    !definitions.TryGetValue(hashes[(int)node.m_RefTypeHash], out var children))
                                    throw new InvalidDataException($"Unresolved shared TypeTree for {node.m_Name} in {fileName}.");
                                node.m_TypeFlags &= ~SharedSubtreeFlag;
                                node.m_RefTypeHash = children.m_Nodes[0].m_RefTypeHash;
                                AppendNodes(children, 1, node.m_Level, node.m_Index);
                            }
                        }
                        finally
                        {
                            activeTrees.Remove(source);
                        }
                    }
                }
            }
            sharedTreeReferences = null;
        }
    }
}
