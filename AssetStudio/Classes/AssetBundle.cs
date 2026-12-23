using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace AssetStudio
{
    public class AssetInfo
    {
        public int preloadIndex;
        public int preloadSize;
        public PPtr<Object> asset;

        public AssetInfo(int preloadIndex, int preloadSize, PPtr<Object> asset)
        {
            this.preloadIndex = preloadIndex;
            this.preloadSize = preloadSize;
            this.asset = asset;
        }

        public AssetInfo(ObjectReader reader)
        {
            preloadIndex = reader.ReadInt32();
            preloadSize = reader.ReadInt32();
            asset = new PPtr<Object>(reader);
        }
    }

    public sealed class AssetBundle : NamedObject
    {
        public PPtr<Object>[] m_PreloadTable;
        public KeyValuePair<string, AssetInfo>[] m_Container;
        public AssetInfo? m_MainAsset;
        public uint m_RuntimeCompatibility;
        public string m_AssetBundleName = string.Empty;
        public string[] m_Dependencies = Array.Empty<string>();
        public bool m_IsStreamedSceneAssetBundle;
        public int m_ExplicitDataLayout;
        public int m_PathFlags;
        public KeyValuePair<string, string>[] m_SceneHashes = Array.Empty<KeyValuePair<string, string>>();

        public AssetBundle(ObjectReader reader) : base(reader)
        {
            var resolvedTypeTree = TypeTreeLayoutHelper.ResolveTypeTree(reader);
            if (TypeTreeLayoutHelper.HasCustomAssetBundleLayout(resolvedTypeTree))
            {
                m_PreloadTable = Array.Empty<PPtr<Object>>();
                m_Container = Array.Empty<KeyValuePair<string, AssetInfo>>();
                ReadFromTypeTree(reader, resolvedTypeTree!);
                return;
            }

            var m_PreloadTableSize = reader.ReadInt32();
            reader.CheckArrayLength(m_PreloadTableSize);
            m_PreloadTable = new PPtr<Object>[m_PreloadTableSize];
            for (int i = 0; i < m_PreloadTableSize; i++)
            {
                m_PreloadTable[i] = new PPtr<Object>(reader);
            }

            var m_ContainerSize = reader.ReadInt32();
            reader.CheckArrayLength(m_ContainerSize);
            m_Container = new KeyValuePair<string, AssetInfo>[m_ContainerSize];
            for (int i = 0; i < m_ContainerSize; i++)
            {
                m_Container[i] = new KeyValuePair<string, AssetInfo>(reader.ReadAlignedStringInterned(SessionStringCategory.Container), new AssetInfo(reader));
            }

            var remaining = reader.byteSize - (reader.Position - reader.byteStart);
            var nodes = resolvedTypeTree?.m_Nodes;
            var hasTypeTree = nodes is { Count: > 0 };
            if (remaining < 16 || (!hasTypeTree && version[0] < 5))
            {
                return;
            }

            try
            {
                bool hasMainAsset = hasTypeTree
                    ? HasTopLevelNode(nodes!, "m_MainAsset")
                    : (version[0] != 5 || version[1] != 4);
                bool hasRuntimeCompatibility = hasTypeTree
                    ? HasTopLevelNode(nodes!, "m_RuntimeCompatibility")
                    : true;
                bool hasAssetBundleName = hasTypeTree
                    ? HasTopLevelNode(nodes!, "m_AssetBundleName")
                    : version[0] >= 5;
                bool hasDependencies = hasTypeTree
                    ? HasTopLevelNode(nodes!, "m_Dependencies")
                    : version[0] >= 5;
                bool hasStreamedFlag = hasTypeTree
                    ? HasTopLevelNode(nodes!, "m_IsStreamedSceneAssetBundle")
                    : version[0] >= 5;
                bool hasExplicitDataLayout = hasTypeTree
                    ? HasTopLevelNode(nodes!, "m_ExplicitDataLayout")
                    : (version[0] > 2017 || (version[0] == 2017 && version[1] >= 3));
                bool hasPathFlags = hasTypeTree
                    ? HasTopLevelNode(nodes!, "m_PathFlags")
                    : version[0] >= 2017;
                bool hasSceneHashes = hasTypeTree
                    ? HasTopLevelNode(nodes!, "m_SceneHashes")
                    : (version[0] > 2017 || (version[0] == 2017 && version[1] >= 3));

                if (hasMainAsset)
                {
                    m_MainAsset = new AssetInfo(reader);
                }

                if (hasRuntimeCompatibility)
                {
                    m_RuntimeCompatibility = reader.ReadUInt32();
                }

                if (hasAssetBundleName)
                {
                    m_AssetBundleName = reader.ReadAlignedStringInterned(SessionStringCategory.FileIdentifier);
                }

                if (hasDependencies)
                {
                    var depCount = reader.ReadInt32();
                    reader.CheckArrayLength(depCount);
                    m_Dependencies = new string[depCount];
                    for (int i = 0; i < depCount; i++)
                    {
                        m_Dependencies[i] = reader.ReadAlignedStringInterned(SessionStringCategory.FileIdentifier);
                    }
                }

                if (hasStreamedFlag)
                {
                    m_IsStreamedSceneAssetBundle = reader.ReadBoolean();
                    reader.AlignStream();
                }

                if (hasExplicitDataLayout)
                {
                    m_ExplicitDataLayout = reader.ReadInt32();
                }

                if (hasPathFlags)
                {
                    m_PathFlags = reader.ReadInt32();
                }

                if (hasSceneHashes)
                {
                    var sceneHashCount = reader.ReadInt32();
                    reader.CheckArrayLength(sceneHashCount);
                    if (sceneHashCount > 0)
                    {
                        var pairs = new KeyValuePair<string, string>[sceneHashCount];
                        for (int i = 0; i < sceneHashCount; i++)
                        {
                            var sceneKey = reader.ReadAlignedStringInterned(SessionStringCategory.Path);
                            var cabName = reader.ReadAlignedStringInterned(SessionStringCategory.FileIdentifier);
                            pairs[i] = new KeyValuePair<string, string>(sceneKey, cabName);
                        }
                        m_SceneHashes = pairs;
                    }
                }
            }
            catch
            {
                // Keep m_PreloadTable and m_Container intact if trailing metadata is truncated or custom.
            }
        }

        private void ReadFromTypeTree(ObjectReader reader, TypeTree typeTree)
        {
            reader.Reset();
            var nodes = typeTree.m_Nodes;
            var nextSibling = TypeTreeLayoutHelper.GetNextSiblingTable(nodes);

            for (int i = 1; i < nodes.Count; i++)
            {
                switch (nodes[i].m_Name)
                {
                    case "m_Name":
                        m_Name = TypeTreeLayoutHelper.ReadString(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_PreloadTable":
                        m_PreloadTable = TypeTreeLayoutHelper.ReadPPtrArray<Object>(nodes, nextSibling, reader, ref i, assetsFile);
                        break;
                    case "m_Container":
                        m_Container = TypeTreeLayoutHelper.ReadArray(
                            nodes,
                            nextSibling,
                            reader,
                            ref i,
                            pairIdx =>
                            {
                                bool pairAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[pairIdx]);
                                int pStart = pairIdx + 1;
                                int pEnd = nextSibling[pairIdx];
                                string key = string.Empty;
                                AssetInfo? info = null;
                                for (int p = pStart; p < pEnd; p++)
                                {
                                    switch (nodes[p].m_Name)
                                    {
                                        case "first":
                                            key = reader.InternSessionString(TypeTreeLayoutHelper.ReadString(nodes, nextSibling, reader, ref p, depth: 2), SessionStringCategory.Container);
                                            break;
                                        case "second":
                                            info = ReadAssetInfoFromTypeTree(nodes, nextSibling, reader, ref p, assetsFile, depth: 2);
                                            break;
                                        default:
                                            TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref p, depth: 2);
                                            break;
                                    }
                                }
                                if (pairAlign) reader.AlignStream();
                                return new KeyValuePair<string, AssetInfo>(
                                    key,
                                    info ?? new AssetInfo(0, 0, new PPtr<Object>(0, 0, assetsFile)));
                            },
                            minElementBytes: 12);
                        break;
                    case "m_MainAsset":
                        m_MainAsset = ReadAssetInfoFromTypeTree(nodes, nextSibling, reader, ref i, assetsFile, depth: 1);
                        break;
                    case "m_RuntimeCompatibility":
                        m_RuntimeCompatibility = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_AssetBundleName":
                        m_AssetBundleName = reader.InternSessionString(TypeTreeLayoutHelper.ReadString(nodes, nextSibling, reader, ref i), SessionStringCategory.FileIdentifier);
                        break;
                    case "m_Dependencies":
                        m_Dependencies = TypeTreeLayoutHelper.ReadStringArray(nodes, nextSibling, reader, ref i);
                        for (int d = 0; d < m_Dependencies.Length; d++)
                        {
                            m_Dependencies[d] = reader.InternSessionString(m_Dependencies[d], SessionStringCategory.FileIdentifier);
                        }
                        break;
                    case "m_IsStreamedSceneAssetBundle":
                        m_IsStreamedSceneAssetBundle = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_ExplicitDataLayout":
                        m_ExplicitDataLayout = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_PathFlags":
                        m_PathFlags = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_SceneHashes":
                        m_SceneHashes = TypeTreeLayoutHelper.ReadStringPairArray(nodes, nextSibling, reader, ref i);
                        break;
                    default:
                        TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref i);
                        break;
                }
            }
        }

        private static AssetInfo ReadAssetInfoFromTypeTree(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            SerializedFile assetsFile,
            int depth)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            int preloadIndex = 0;
            int preloadSize = 0;
            PPtr<Object>? asset = null;

            for (int i = childStart; i < childEnd; i++)
            {
                switch (nodes[i].m_Name)
                {
                    case "preloadIndex":
                        preloadIndex = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref i, depth + 1);
                        break;
                    case "preloadSize":
                        preloadSize = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref i, depth + 1);
                        break;
                    case "asset":
                        asset = TypeTreeLayoutHelper.ReadPPtr<Object>(nodes, nextSibling, reader, ref i, assetsFile, depth + 1);
                        break;
                    default:
                        TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref i, depth + 1);
                        break;
                }
            }

            if (outerAlign) reader.AlignStream();
            return new AssetInfo(preloadIndex, preloadSize, asset ?? new PPtr<Object>(0, 0, assetsFile));
        }

        private static bool HasTopLevelNode(List<TypeTreeNode> nodes, string fieldName)
        {
            for (int i = 0; i < nodes.Count; i++)
            {
                var node = nodes[i];
                if (node.m_Level == 1 && string.Equals(node.m_Name, fieldName, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
