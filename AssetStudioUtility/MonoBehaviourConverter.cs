using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Mono.Cecil;

namespace AssetStudio
{
    public static class MonoBehaviourConverter
    {
        private readonly record struct TypeTreeCacheKey(
            string AssemblyName,
            string FullTypeName,
            int V0,
            int V1,
            int V2,
            int V3);

        private static readonly ConditionalWeakTable<AssemblyLoader, ConcurrentDictionary<TypeTreeCacheKey, TypeTree>> s_typeTreeCache = new();

        public static void ClearCache(AssemblyLoader? assemblyLoader)
        {
            if (assemblyLoader != null && s_typeTreeCache.TryGetValue(assemblyLoader, out var dict))
            {
                dict.Clear();
            }
        }

        public static TypeTree ConvertToTypeTree(this MonoBehaviour m_MonoBehaviour, AssemblyLoader assemblyLoader)
        {
            m_MonoBehaviour.m_Script.TryGet(out var script);
            return m_MonoBehaviour.ConvertToTypeTree(script, assemblyLoader);
        }

        public static TypeTree ConvertToTypeTree(this MonoBehaviour m_MonoBehaviour, MonoScript? script, AssemblyLoader assemblyLoader)
        {
            if (script == null || assemblyLoader == null || !assemblyLoader.Loaded)
            {
                return m_MonoBehaviour.ConvertToTypeTree(script, assemblyLoader != null ? assemblyLoader.GetTypeDefinition : static (_, _) => null);
            }

            var ver = m_MonoBehaviour.version;
            int v0 = ver is { Length: > 0 } ? ver[0] : 0;
            int v1 = ver is { Length: > 1 } ? ver[1] : 0;
            int v2 = ver is { Length: > 2 } ? ver[2] : 0;
            int v3 = ver is { Length: > 3 } ? ver[3] : 0;
            string asmName = script.m_AssemblyName ?? string.Empty;
            string fullType = string.IsNullOrEmpty(script.m_Namespace)
                ? (script.m_ClassName ?? string.Empty)
                : $"{script.m_Namespace}.{script.m_ClassName}";

            var key = new TypeTreeCacheKey(asmName, fullType, v0, v1, v2, v3);
            var cache = s_typeTreeCache.GetOrCreateValue(assemblyLoader);
            if (cache.TryGetValue(key, out var cached))
            {
                return cached;
            }

            TypeTree built;
            lock (assemblyLoader)
            {
                if (cache.TryGetValue(key, out cached))
                {
                    return cached;
                }

                built = m_MonoBehaviour.ConvertToTypeTree(script, assemblyLoader.GetTypeDefinition);
                cache[key] = built;
            }
            return built;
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
            var referencedTrees = new ConcurrentDictionary<(string, string, string), TypeTree?>();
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
