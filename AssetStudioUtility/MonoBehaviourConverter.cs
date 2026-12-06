using System;
using System.Collections.Generic;
using Mono.Cecil;

namespace AssetStudio
{
    public static class MonoBehaviourConverter
    {
        public static TypeTree ConvertToTypeTree(this MonoBehaviour m_MonoBehaviour, AssemblyLoader assemblyLoader)
        {
            m_MonoBehaviour.m_Script.TryGet(out var script);
            return m_MonoBehaviour.ConvertToTypeTree(script, assemblyLoader.GetTypeDefinition);
        }

        public static TypeTree ConvertToTypeTree(this MonoBehaviour m_MonoBehaviour, MonoScript? script,
            Func<string, string, TypeDefinition?> resolveType)
        {
            var m_Type = new TypeTree();
            m_Type.m_Nodes = new List<TypeTreeNode>();
            var helper = new SerializedTypeHelper(m_MonoBehaviour.version);
            helper.AddMonoBehaviour(m_Type.m_Nodes, 0);
            if (script != null)
            {
                var typeDef = resolveType(script.m_AssemblyName, string.IsNullOrEmpty(script.m_Namespace) ? script.m_ClassName : $"{script.m_Namespace}.{script.m_ClassName}");
                if (typeDef != null)
                {
                    var typeDefinitionConverter = new TypeDefinitionConverter(typeDef, helper, 1);
                    m_Type.m_Nodes.AddRange(typeDefinitionConverter.ConvertToTypeTreeNodes());
                }
            }
            var version = m_MonoBehaviour.version;
            var referencedTrees = new System.Collections.Concurrent.ConcurrentDictionary<(string, string, string), TypeTree?>();
            m_Type.ReferencedTypeResolver = (className, nsName, asmName) => referencedTrees.GetOrAdd(
                (className, nsName, asmName),
                key => ConvertReferencedTypeToTypeTree(resolveType, version, key.Item1, key.Item2, key.Item3));
            return m_Type;
        }

        // TypeTree of a [SerializeReference] class: a root node followed by the serialized fields, as Unity writes it.
        private static TypeTree? ConvertReferencedTypeToTypeTree(Func<string, string, TypeDefinition?> resolveType, int[] version, string className, string nsName, string asmName)
        {
            var typeDef = resolveType(asmName, string.IsNullOrEmpty(nsName) ? className : $"{nsName}.{className}");
            if (typeDef == null)
            {
                return null;
            }
            var tree = new TypeTree();
            tree.m_Nodes.Add(new TypeTreeNode(className, "Base", 0, false));
            tree.m_Nodes.AddRange(new TypeDefinitionConverter(typeDef, new SerializedTypeHelper(version), 1).ConvertToTypeTreeNodes());
            return tree;
        }
    }
}
