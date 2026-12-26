#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;

namespace AssetStudio
{
    /// <summary>
    /// Lightweight binary/streaming readers used exclusively during semantic graph indexing
    /// (<c>SemanticGraphService</c>). Extracts the exact PPtrs, bindings, and metadata required
    /// for relation graphs while skipping heavy irrelevant arrays (material float/int/keyword tables,
    /// SkinnedMeshRenderer blendshape weights, AnimationClip muscle/dense/streamed keyframe blobs).
    /// Any unexpected layout automatically resets the reader and falls back to full deserialization.
    /// </summary>
    public static class SemanticLightweightObjectFactory
    {
        private static readonly Dictionary<string, string> KnownSlotNames = new(StringComparer.Ordinal)
        {
            ["_MainTex"] = "_MainTex",
            ["_BaseMap"] = "_BaseMap",
            ["_BaseColorMap"] = "_BaseColorMap",
            ["_BaseColor"] = "_BaseColor",
            ["_Color"] = "_Color",
            ["_BumpMap"] = "_BumpMap",
            ["_NormalMap"] = "_NormalMap",
            ["_MaskMap"] = "_MaskMap",
            ["_MetallicGlossMap"] = "_MetallicGlossMap",
            ["_OcclusionMap"] = "_OcclusionMap",
            ["_EmissionMap"] = "_EmissionMap",
            ["_DetailAlbedoMap"] = "_DetailAlbedoMap",
            ["_DetailNormalMap"] = "_DetailNormalMap",
            ["_DetailMap"] = "_DetailMap",
            ["_SpecGlossMap"] = "_SpecGlossMap",
            ["_ParallaxMap"] = "_ParallaxMap",
            ["_SurfaceInputs"] = "_SurfaceInputs",
            ["_MainTexture"] = "_MainTexture",
            ["_AlbedoTex"] = "_AlbedoTex",
            ["_DiffuseMap"] = "_DiffuseMap"
        };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static string InternSlotName(string name)
            => KnownSlotNames.TryGetValue(name, out var canonical) ? canonical : name;

        /// <summary>
        /// Materializes an ephemeral object for semantic graph extraction, using lightweight binary
        /// skipping for <see cref="Material"/>, <see cref="SkinnedMeshRenderer"/>, and
        /// <see cref="AnimationClip"/> when safe, falling back to full deserialization otherwise.
        /// </summary>
        public static Object CreateForSemanticGraph(ObjectReader reader)
        {
            ArgumentNullException.ThrowIfNull(reader);

            switch (reader.type)
            {
                case ClassIDType.Material:
                    if (TryReadLightweightMaterial(reader, out var mat))
                    {
                        return mat!;
                    }
                    reader.Reset();
                    return new Material(reader);

                case ClassIDType.SkinnedMeshRenderer:
                    if (TryReadLightweightSkinnedMeshRenderer(reader, out var smr))
                    {
                        return smr!;
                    }
                    reader.Reset();
                    return new SkinnedMeshRenderer(reader);

                case ClassIDType.AnimationClip:
                    if (TryReadLightweightAnimationClip(reader, out var clip))
                    {
                        return clip!;
                    }
                    reader.Reset();
                    return new AnimationClip(reader);

                default:
                    return AssetsManager.CreateObjectFromReader(reader);
            }
        }

        internal static bool TryReadLightweightMaterial(ObjectReader reader, out Material? material)
        {
            material = null;
            try
            {
                reader.Reset();
                var version = reader.version;
                var typeTree = TypeTreeLayoutHelper.ResolveTypeTree(reader);

                string name;
                PPtr<Shader> shader;
                PPtr<Material> parent;
                UnityPropertySheet savedProperties;

                if (typeTree != null && typeTree.m_Nodes.Count > 0)
                {
                    if (!TryReadMaterialFromTypeTreeLightweight(reader, typeTree, out name, out shader, out parent, out savedProperties))
                    {
                        return false;
                    }
                }
                else
                {
                    if (!TryReadMaterialBinaryLightweight(reader, version, out name, out shader, out parent, out savedProperties))
                    {
                        return false;
                    }
                }

                var mat = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
                InitializeNamedObjectBase(mat, reader, name);
                mat.m_Shader = shader;
                mat.m_Parent = parent;
                mat.m_ValidKeywords = Array.Empty<string>();
                mat.m_InvalidKeywords = Array.Empty<string>();
                mat.m_ModifiedSerializedProperties = Array.Empty<string>();
                mat.m_LockedProperties = Array.Empty<string>();
                mat.stringTagMap = Array.Empty<KeyValuePair<string, string>>();
                mat.disabledShaderPasses = Array.Empty<string>();
                mat.m_BuildTextureStacks = Array.Empty<BuildTextureStackReference>();
                mat.m_SavedProperties = savedProperties;
                material = mat;
                return true;
            }
            catch
            {
                material = null;
                return false;
            }
        }

        private static bool TryReadMaterialFromTypeTreeLightweight(
            ObjectReader reader,
            TypeTree typeTree,
            out string name,
            out PPtr<Shader> shader,
            out PPtr<Material> parent,
            out UnityPropertySheet savedProperties)
        {
            name = string.Empty;
            shader = new PPtr<Shader>(0, 0, reader.assetsFile);
            parent = new PPtr<Material>(0, 0, reader.assetsFile);
            savedProperties = new UnityPropertySheet();

            var nodes = typeTree.m_Nodes;
            var nextSibling = TypeTreeHelper.GetNextSiblingTable(nodes);
            UnityPropertySheet? parsedProps = null;

            for (int i = 1; i < nodes.Count; i++)
            {
                switch (nodes[i].m_Name)
                {
                    case "m_Name":
                        if (!TypeTreeHelper.TryReadString(nodes, nextSibling, reader, ref i, out name, depth: 0))
                        {
                            return false;
                        }
                        break;
                    case "m_Shader":
                        shader = ReadPPtrFromTypeTree<Shader>(nodes, nextSibling, reader, ref i, reader.assetsFile);
                        break;
                    case "m_Parent":
                        parent = ReadPPtrFromTypeTree<Material>(nodes, nextSibling, reader, ref i, reader.assetsFile);
                        break;
                    case "m_SavedProperties":
                        parsedProps = ReadPropertySheetFromTypeTreeLightweight(nodes, nextSibling, reader, ref i, reader.assetsFile);
                        break;
                    case "m_ValidKeywords":
                    case "m_InvalidKeywords":
                    case "disabledShaderPasses":
                        SkipStringVectorFromTypeTree(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_ShaderKeywords" when nodes[i].m_Type == "string":
                        SkipStringNodeFromTypeTree(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_StringTagMap":
                        SkipStringPairMapFromTypeTree(nodes, nextSibling, reader, ref i);
                        break;
                    default:
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i, depth: 0);
                        break;
                }
            }

            if (parsedProps == null)
            {
                return false;
            }

            savedProperties = parsedProps;
            return true;
        }

        private static UnityPropertySheet? ReadPropertySheetFromTypeTreeLightweight(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            SerializedFile assetsFile)
        {
            if (!TypeTreeHelper.IsClassNode(nodes, index))
            {
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref index, depth: 1);
                return null;
            }

            bool outerAlign = (nodes[index].m_MetaFlag & 0x4000) != 0;
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            var sheet = new UnityPropertySheet();
            for (int i = childStart; i < childEnd; i++)
            {
                switch (nodes[i].m_Name)
                {
                    case "m_TexEnvs":
                        sheet.m_TexEnvs = ReadTexEnvsFromTypeTree(nodes, nextSibling, reader, ref i, assetsFile);
                        break;
                    case "m_Colors":
                        sheet.m_Colors = ReadColorsFromTypeTree(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_Ints":
                    case "m_Floats":
                        SkipScalar4MapFromTypeTree(nodes, nextSibling, reader, ref i);
                        break;
                    default:
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i, depth: 1);
                        break;
                }
            }

            if (outerAlign)
            {
                reader.AlignStream();
            }

            return sheet;
        }

        private static void SkipStringNodeFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index)
        {
            bool outerAlign = (nodes[index].m_MetaFlag & 0x4000) != 0;
            index = nextSibling[index] - 1;
            SkipAlignedString(reader);
            if (outerAlign) reader.AlignStream();
        }

        private static void SkipStringVectorFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index)
        {
            bool outerAlign = (nodes[index].m_MetaFlag & 0x4000) != 0;
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            if (childStart >= childEnd || nodes[childStart].m_Type != "Array")
            {
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref index, depth: 0);
                return;
            }
            bool arrayAlign = (nodes[childStart].m_MetaFlag & 0x4000) != 0;
            index = childEnd - 1;
            int count = reader.ReadInt32();
            reader.CheckArrayLength(count);
            for (int k = 0; k < count; k++)
            {
                SkipAlignedString(reader);
            }
            if (arrayAlign || outerAlign) reader.AlignStream();
        }

        private static void SkipStringPairMapFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index)
        {
            bool outerAlign = (nodes[index].m_MetaFlag & 0x4000) != 0;
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            if (childStart >= childEnd || nodes[childStart].m_Type != "Array")
            {
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref index, depth: 0);
                return;
            }
            bool arrayAlign = (nodes[childStart].m_MetaFlag & 0x4000) != 0;
            index = childEnd - 1;
            int count = reader.ReadInt32();
            reader.CheckArrayLength(count);
            for (int k = 0; k < count; k++)
            {
                SkipAlignedString(reader);
                SkipAlignedString(reader);
            }
            if (arrayAlign || outerAlign) reader.AlignStream();
        }

        private static void SkipScalar4MapFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index)
        {
            bool outerAlign = (nodes[index].m_MetaFlag & 0x4000) != 0;
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            if (childStart >= childEnd || nodes[childStart].m_Type != "Array")
            {
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref index, depth: 1);
                return;
            }
            bool arrayAlign = (nodes[childStart].m_MetaFlag & 0x4000) != 0;
            index = childEnd - 1;
            int count = reader.ReadInt32();
            reader.CheckArrayLength(count);
            for (int k = 0; k < count; k++)
            {
                SkipAlignedString(reader);
                SkipBytes(reader, 4);
            }
            if (arrayAlign || outerAlign) reader.AlignStream();
        }

        private static KeyValuePair<string, UnityTexEnv>[] ReadTexEnvsFromTypeTree(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            SerializedFile assetsFile)
        {
            bool outerAlign = (nodes[index].m_MetaFlag & 0x4000) != 0;
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            if (childStart >= childEnd || nodes[childStart].m_Type != "Array")
            {
                throw new InvalidDataException("Invalid Material.m_TexEnvs node.");
            }

            bool arrayAlign = (nodes[childStart].m_MetaFlag & 0x4000) != 0;
            int count = reader.ReadInt32();
            reader.CheckArrayLength(count);
            if (count == 0)
            {
                if (arrayAlign || outerAlign) reader.AlignStream();
                return Array.Empty<KeyValuePair<string, UnityTexEnv>>();
            }

            int pairIndex = childStart + 2; // Array -> size -> data (pair)
            if (pairIndex >= childEnd)
            {
                throw new InvalidDataException("Invalid Material.m_TexEnvs pair node.");
            }

            bool pairAlign = (nodes[pairIndex].m_MetaFlag & 0x4000) != 0;
            int pairChildStart = pairIndex + 1;
            int pairChildEnd = nextSibling[pairIndex];
            var result = new KeyValuePair<string, UnityTexEnv>[count];

            for (int k = 0; k < count; k++)
            {
                string key = string.Empty;
                PPtr<Texture>? tex = null;
                Vector2 scale = new Vector2(1f, 1f);
                Vector2 offset = Vector2.Zero;

                for (int p = pairChildStart; p < pairChildEnd; p++)
                {
                    if (nodes[p].m_Name == "first")
                    {
                        if (!TypeTreeHelper.TryReadString(nodes, nextSibling, reader, ref p, out key, depth: 2))
                        {
                            throw new InvalidDataException("Invalid m_TexEnvs key.");
                        }
                    }
                    else if (nodes[p].m_Name == "second")
                    {
                        bool secAlign = (nodes[p].m_MetaFlag & 0x4000) != 0;
                        int sStart = p + 1;
                        int sEnd = nextSibling[p];
                        p = sEnd - 1;
                        for (int s = sStart; s < sEnd; s++)
                        {
                            switch (nodes[s].m_Name)
                            {
                                case "m_Texture":
                                    tex = ReadPPtrFromTypeTree<Texture>(nodes, nextSibling, reader, ref s, assetsFile);
                                    break;
                                case "m_Scale":
                                    scale = reader.ReadVector2();
                                    if ((nodes[s].m_MetaFlag & 0x4000) != 0) reader.AlignStream();
                                    s = nextSibling[s] - 1;
                                    break;
                                case "m_Offset":
                                    offset = reader.ReadVector2();
                                    if ((nodes[s].m_MetaFlag & 0x4000) != 0) reader.AlignStream();
                                    s = nextSibling[s] - 1;
                                    break;
                                default:
                                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref s, depth: 3);
                                    break;
                            }
                        }
                        if (secAlign) reader.AlignStream();
                    }
                    else
                    {
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref p, depth: 2);
                    }
                }

                if (pairAlign) reader.AlignStream();
                result[k] = new KeyValuePair<string, UnityTexEnv>(
                    InternSlotName(key),
                    new UnityTexEnv(tex ?? new PPtr<Texture>(0, 0, assetsFile), scale, offset));
            }

            if (arrayAlign || outerAlign) reader.AlignStream();
            return result;
        }

        private static KeyValuePair<string, Color>[] ReadColorsFromTypeTree(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index)
        {
            bool outerAlign = (nodes[index].m_MetaFlag & 0x4000) != 0;
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            if (childStart >= childEnd || nodes[childStart].m_Type != "Array")
            {
                throw new InvalidDataException("Invalid Material.m_Colors node.");
            }

            bool arrayAlign = (nodes[childStart].m_MetaFlag & 0x4000) != 0;
            int count = reader.ReadInt32();
            reader.CheckArrayLength(count);
            if (count == 0)
            {
                if (arrayAlign || outerAlign) reader.AlignStream();
                return Array.Empty<KeyValuePair<string, Color>>();
            }

            int pairIndex = childStart + 2;
            bool pairAlign = (nodes[pairIndex].m_MetaFlag & 0x4000) != 0;
            int pairChildStart = pairIndex + 1;
            int pairChildEnd = nextSibling[pairIndex];
            var result = new KeyValuePair<string, Color>[count];

            for (int k = 0; k < count; k++)
            {
                string key = string.Empty;
                Color col = new Color(1f, 1f, 1f, 1f);
                for (int p = pairChildStart; p < pairChildEnd; p++)
                {
                    if (nodes[p].m_Name == "first")
                    {
                        if (!TypeTreeHelper.TryReadString(nodes, nextSibling, reader, ref p, out key, depth: 2))
                        {
                            throw new InvalidDataException("Invalid m_Colors key.");
                        }
                    }
                    else if (nodes[p].m_Name == "second")
                    {
                        col = reader.ReadColor4();
                        if ((nodes[p].m_MetaFlag & 0x4000) != 0) reader.AlignStream();
                        p = nextSibling[p] - 1;
                    }
                    else
                    {
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref p, depth: 2);
                    }
                }
                if (pairAlign) reader.AlignStream();
                result[k] = new KeyValuePair<string, Color>(InternSlotName(key), col);
            }

            if (arrayAlign || outerAlign) reader.AlignStream();
            return result;
        }

        private static PPtr<T> ReadPPtrFromTypeTree<T>(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            SerializedFile assetsFile) where T : Object
        {
            bool outerAlign = (nodes[index].m_MetaFlag & 0x4000) != 0;
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            int fileId = 0;
            long pathId = 0;
            for (int i = childStart; i < childEnd; i++)
            {
                var node = nodes[i];
                if (node.m_Name == "m_FileID")
                {
                    fileId = reader.ReadInt32();
                    if ((node.m_MetaFlag & 0x4000) != 0) reader.AlignStream();
                }
                else if (node.m_Name == "m_PathID")
                {
                    pathId = node.m_Type is "SInt64" or "UInt64" or "long" ? reader.ReadInt64() : reader.ReadInt32();
                    if ((node.m_MetaFlag & 0x4000) != 0) reader.AlignStream();
                }
                else
                {
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i, depth: 2);
                    continue;
                }
                i = nextSibling[i] - 1;
            }

            if (outerAlign) reader.AlignStream();
            return new PPtr<T>(fileId, pathId, assetsFile);
        }

        private static bool TryReadMaterialBinaryLightweight(
            ObjectReader reader,
            int[] version,
            out string name,
            out PPtr<Shader> shader,
            out PPtr<Material> parent,
            out UnityPropertySheet savedProperties)
        {
            name = reader.ReadAlignedString();
            shader = new PPtr<Shader>(reader);
            parent = new PPtr<Material>(0, 0, reader.assetsFile);

            if (version[0] == 4 && version[1] >= 1)
            {
                SkipStringArray(reader);
            }

            if (version[0] >= 2021)
            {
                if (version[0] > 2021 || (version[0] == 2021 && version[1] >= 3))
                {
                    SkipStringArray(reader); // m_ValidKeywords
                    SkipStringArray(reader); // m_InvalidKeywords
                }
                else
                {
                    SkipAlignedString(reader); // m_ShaderKeywords
                }
            }
            else if (version[0] >= 5 && version[0] < 2021)
            {
                SkipAlignedString(reader); // m_ShaderKeywords
            }

            if (version[0] >= 5)
            {
                SkipBytes(reader, 4); // m_LightmapFlags
            }

            if (version[0] > 5 || (version[0] == 5 && version[1] >= 6))
            {
                SkipBytes(reader, version[0] >= 2017 ? 2 : 1);
                reader.AlignStream();
            }

            if (version[0] > 4 || (version[0] == 4 && version[1] >= 3))
            {
                SkipBytes(reader, 4); // m_CustomRenderQueue
            }

            if (version[0] > 5 || (version[0] == 5 && version[1] >= 1))
            {
                int tagCount = reader.ReadInt32();
                reader.CheckArrayLength(tagCount);
                for (int i = 0; i < tagCount; i++)
                {
                    SkipAlignedString(reader);
                    SkipAlignedString(reader);
                }
            }

            if (version[0] > 5 || (version[0] == 5 && version[1] >= 6))
            {
                SkipStringArray(reader); // disabledShaderPasses
            }

            // UnityPropertySheet: read m_TexEnvs + m_Colors, SKIP m_Ints and m_Floats!
            int texCount = reader.ReadInt32();
            reader.CheckArrayLength(texCount);
            var texEnvs = texCount == 0 ? Array.Empty<KeyValuePair<string, UnityTexEnv>>() : new KeyValuePair<string, UnityTexEnv>[texCount];
            for (int i = 0; i < texCount; i++)
            {
                string key = InternSlotName(reader.ReadAlignedString());
                texEnvs[i] = new KeyValuePair<string, UnityTexEnv>(key, new UnityTexEnv(reader));
            }

            if (version[0] >= 2021)
            {
                int intCount = reader.ReadInt32();
                reader.CheckArrayLength(intCount);
                for (int i = 0; i < intCount; i++)
                {
                    SkipAlignedString(reader);
                    SkipBytes(reader, 4);
                }
            }

            int floatCount = reader.ReadInt32();
            reader.CheckArrayLength(floatCount);
            for (int i = 0; i < floatCount; i++)
            {
                SkipAlignedString(reader);
                SkipBytes(reader, 4);
            }

            int colorCount = reader.ReadInt32();
            reader.CheckArrayLength(colorCount);
            var colors = colorCount == 0 ? Array.Empty<KeyValuePair<string, Color>>() : new KeyValuePair<string, Color>[colorCount];
            for (int i = 0; i < colorCount; i++)
            {
                colors[i] = new KeyValuePair<string, Color>(InternSlotName(reader.ReadAlignedString()), reader.ReadColor4());
            }

            savedProperties = new UnityPropertySheet
            {
                m_TexEnvs = texEnvs,
                m_Colors = colors
            };
            return true;
        }

        internal static bool TryReadLightweightSkinnedMeshRenderer(ObjectReader reader, out SkinnedMeshRenderer? result)
        {
            result = null;
            try
            {
                var resolvedTypeTree = TypeTreeLayoutHelper.ResolveTypeTree(reader);
                if (TypeTreeLayoutHelper.HasCustomRendererLayout(resolvedTypeTree, isSkinnedMeshRenderer: true))
                {
                    return TryReadSkinnedMeshRendererFromTypeTreeLightweight(reader, resolvedTypeTree!, out result);
                }

                var probe = TypeTreeHelper.ProbeRendererBinaryLayout(reader, isSkinnedMeshRenderer: true);
                if (!probe.UseDirectBinary)
                {
                    if (resolvedTypeTree?.m_Nodes is { Count: > 1 })
                    {
                        return TryReadSkinnedMeshRendererFromTypeTreeLightweight(reader, resolvedTypeTree, out result);
                    }
                    return false;
                }

                // Read Renderer base directly into a lightweight SkinnedMeshRenderer?
                // Even cleaner: only skip m_BlendShapeWeights and m_AABB on direct binary layout using a
                // lightweight proxy read, or use a dedicated SkinnedMeshRenderer helper constructor!
                var smr = SkinnedMeshRenderer.TryReadLightweightForSemanticGraph(reader);
                if (smr != null)
                {
                    result = smr;
                    return true;
                }
                return false;
            }
            catch
            {
                result = null;
                return false;
            }
        }

        private static bool TryReadSkinnedMeshRendererFromTypeTreeLightweight(
            ObjectReader reader,
            TypeTree typeTree,
            out SkinnedMeshRenderer? result)
        {
            result = null;
            reader.Reset();
            var nodes = typeTree.m_Nodes;
            var nextSibling = TypeTreeLayoutHelper.GetNextSiblingTable(nodes);

            PPtr<GameObject> gameObject = new PPtr<GameObject>(0, 0, reader.assetsFile);
            bool enabled = true;
            PPtr<Material>[] materials = Array.Empty<PPtr<Material>>();
            StaticBatchInfo? staticBatchInfo = null;
            uint[]? subsetIndices = null;
            PPtr<Mesh> mesh = new PPtr<Mesh>(0, 0, reader.assetsFile);
            PPtr<Transform>[] bones = Array.Empty<PPtr<Transform>>();
            PPtr<Transform>? rootBone = null;

            for (int i = 1; i < nodes.Count; i++)
            {
                switch (nodes[i].m_Name)
                {
                    case "m_GameObject":
                        gameObject = TypeTreeLayoutHelper.ReadPPtr<GameObject>(nodes, nextSibling, reader, ref i, reader.assetsFile);
                        break;
                    case "m_Enabled":
                        enabled = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_Materials":
                        materials = TypeTreeLayoutHelper.ReadPPtrArray<Material>(nodes, nextSibling, reader, ref i, reader.assetsFile);
                        break;
                    case "m_StaticBatchInfo":
                        staticBatchInfo = ReadStaticBatchInfoFromTypeTree(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_SubsetIndices":
                        subsetIndices = TypeTreeLayoutHelper.ReadUInt32Array(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_Mesh":
                        mesh = TypeTreeLayoutHelper.ReadPPtr<Mesh>(nodes, nextSibling, reader, ref i, reader.assetsFile);
                        break;
                    case "m_Bones":
                        bones = TypeTreeLayoutHelper.ReadPPtrArray<Transform>(nodes, nextSibling, reader, ref i, reader.assetsFile);
                        break;
                    case "m_RootBone":
                        rootBone = TypeTreeLayoutHelper.ReadPPtr<Transform>(nodes, nextSibling, reader, ref i, reader.assetsFile);
                        break;
                    default:
                        TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref i);
                        break;
                }
            }

            var smr = (SkinnedMeshRenderer)RuntimeHelpers.GetUninitializedObject(typeof(SkinnedMeshRenderer));
            smr.assetsFile = reader.assetsFile;
            smr.reader = reader;
            smr.m_PathID = reader.m_PathID;
            smr.version = reader.version;
            smr.platform = reader.platform;
            smr.type = reader.type;
            smr.serializedType = reader.serializedType;
            smr.byteSize = reader.byteSize;
            smr.m_GameObject = gameObject;
            smr.m_Enabled = enabled;
            smr.m_CastShadows = Renderer.ShadowCastingModeOn;
            smr.m_ReceiveShadows = 1;
            smr.m_LightProbeUsage = 1;
            smr.m_ReflectionProbeUsage = 1;
            smr.m_LightmapIndex = 0xFFFF;
            smr.m_LightmapIndexDynamic = 0xFFFF;
            smr.m_LightmapTilingOffset = new Vector4(1f, 1f, 0f, 0f);
            smr.m_LightmapTilingOffsetDynamic = new Vector4(1f, 1f, 0f, 0f);
            smr.m_RenderingLayerMask = 1;
            smr.m_Materials = materials;
            smr.m_StaticBatchInfo = staticBatchInfo;
            smr.m_SubsetIndices = subsetIndices;
            smr.m_Mesh = mesh;
            smr.m_Bones = bones;
            smr.m_BlendShapeWeights = Array.Empty<float>();
            smr.m_RootBone = rootBone;
            result = smr;
            return true;
        }

        private static StaticBatchInfo ReadStaticBatchInfoFromTypeTree(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            int cStart = index + 1;
            int cEnd = nextSibling[index];
            index = cEnd - 1;

            ushort firstSubMesh = 0;
            ushort subMeshCount = 0;
            for (int c = cStart; c < cEnd; c++)
            {
                switch (nodes[c].m_Name)
                {
                    case "firstSubMesh": firstSubMesh = TypeTreeLayoutHelper.ReadUInt16(nodes, nextSibling, reader, ref c, depth: 2); break;
                    case "subMeshCount": subMeshCount = TypeTreeLayoutHelper.ReadUInt16(nodes, nextSibling, reader, ref c, depth: 2); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 2); break;
                }
            }
            if (outerAlign) reader.AlignStream();
            var info = (StaticBatchInfo)RuntimeHelpers.GetUninitializedObject(typeof(StaticBatchInfo));
            info.firstSubMesh = firstSubMesh;
            info.subMeshCount = subMeshCount;
            return info;
        }

        internal static bool TryReadLightweightAnimationClip(ObjectReader reader, out AnimationClip? result)
        {
            result = null;
            try
            {
                var version = reader.version;
                // Only apply direct keyframe-skipping fast path on modern Unity 5.5+ non-Tuanjie, non-SharedTypeTrees clips.
                if (version == null || version.Length < 2
                    || !(version[0] > 5 || (version[0] == 5 && version[1] >= 5))
                    || reader.IsTuanjie
                    || reader.m_Version == SerializedFileFormatVersion.SharedTypeTrees)
                {
                    return false;
                }

                var resolvedTypeTree = TypeTreeLayoutHelper.ResolveTypeTree(reader);
                if (TypeTreeLayoutHelper.HasCustomAnimationClipLayout(resolvedTypeTree))
                {
                    return TryReadAnimationClipFromTypeTreeLightweight(reader, resolvedTypeTree!, out result);
                }

                reader.Reset();
                string name = reader.ReadAlignedString();
                bool isLegacy = reader.ReadBoolean();
                bool isCompressed = reader.ReadBoolean();
                bool useHq = reader.ReadBoolean();
                reader.AlignStream();

                // Check legacy curves + PPtr curves: if ANY are non-empty, fall back to full AnimationClip constructor
                // (99% of modern Generic/Humanoid clips have 0 legacy/PPtr curves and store everything in m_ClipBindingConstant).
                int numR = reader.ReadInt32();
                if (numR != 0) return false;
                int numCR = reader.ReadInt32();
                if (numCR != 0) return false;
                int numEuler = reader.ReadInt32();
                if (numEuler != 0) return false;
                int numP = reader.ReadInt32();
                if (numP != 0) return false;
                int numS = reader.ReadInt32();
                if (numS != 0) return false;
                int numF = reader.ReadInt32();
                if (numF != 0) return false;
                int numPtr = reader.ReadInt32();
                if (numPtr != 0) return false;

                // m_SampleRate (4B) + m_WrapMode (4B) + m_Bounds (24B) = 32 bytes
                SkipBytes(reader, 32);

                // Skip m_MuscleClipSize + ClipMuscleConstant (all megabytes of StreamedClip/DenseClip/ConstantClip keyframes!)
                uint muscleClipSize = reader.ReadUInt32();
                if (!TrySkipClipMuscleConstant55Plus(reader))
                {
                    return false;
                }

                // Read ONLY m_ClipBindingConstant (the bone path hashes needed by SemanticGraphService!)
                var bindingConstant = new AnimationClipBindingConstant(reader);

                var clip = (AnimationClip)RuntimeHelpers.GetUninitializedObject(typeof(AnimationClip));
                InitializeNamedObjectBase(clip, reader, name);
                clip.m_Legacy = isLegacy;
                clip.m_Compressed = isCompressed;
                clip.m_UseHighQualityCurve = useHq;
                clip.m_RotationCurves = Array.Empty<QuaternionCurve>();
                clip.m_CompressedRotationCurves = Array.Empty<CompressedAnimationCurve>();
                clip.m_EulerCurves = Array.Empty<Vector3Curve>();
                clip.m_PositionCurves = Array.Empty<Vector3Curve>();
                clip.m_ScaleCurves = Array.Empty<Vector3Curve>();
                clip.m_FloatCurves = Array.Empty<FloatCurve>();
                clip.m_PPtrCurves = Array.Empty<PPtrCurve>();
                clip.m_MuscleClipSize = muscleClipSize;
                clip.m_ClipBindingConstant = bindingConstant;
                result = clip;
                return true;
            }
            catch
            {
                result = null;
                return false;
            }
        }

        private static bool TryReadAnimationClipFromTypeTreeLightweight(
            ObjectReader reader,
            TypeTree typeTree,
            out AnimationClip? result)
        {
            result = null;
            reader.Reset();
            var nodes = typeTree.m_Nodes;
            var nextSibling = TypeTreeLayoutHelper.GetNextSiblingTable(nodes);

            string name = string.Empty;
            bool isLegacy = false;
            bool isCompressed = false;
            bool useHq = false;
            uint muscleClipSize = 0;
            AnimationClipBindingConstant? bindingConstant = null;

            for (int i = 1; i < nodes.Count; i++)
            {
                switch (nodes[i].m_Name)
                {
                    case "m_Name":
                        name = TypeTreeLayoutHelper.ReadString(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_Legacy":
                        isLegacy = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_Compressed":
                        isCompressed = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_UseHighQualityCurve":
                        useHq = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_RotationCurves":
                    case "m_CompressedRotationCurves":
                    case "m_EulerCurves":
                    case "m_PositionCurves":
                    case "m_ScaleCurves":
                    case "m_FloatCurves":
                    case "m_PPtrCurves":
                    {
                        bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[i]);
                        bool arrayAlign = TypeTreeLayoutHelper.TryGetArrayElementNode(nodes, nextSibling, i, out int arrIdx, out _)
                            && TypeTreeLayoutHelper.ShouldAlign(nodes[arrIdx]);
                        int count = reader.ReadInt32();
                        if (count != 0)
                        {
                            return false;
                        }
                        if (arrayAlign || outerAlign) reader.AlignStream();
                        i = nextSibling[i] - 1;
                        break;
                    }
                    case "m_MuscleClipSize":
                        muscleClipSize = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_ClipBindingConstant":
                        bindingConstant = AnimationClip.ReadBindingConstantFromTypeTree(nodes, nextSibling, reader, ref i, reader.assetsFile);
                        break;
                    default:
                        TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref i);
                        break;
                }
            }

            if (bindingConstant == null)
            {
                return false;
            }

            var clip = (AnimationClip)RuntimeHelpers.GetUninitializedObject(typeof(AnimationClip));
            InitializeNamedObjectBase(clip, reader, name);
            clip.m_Legacy = isLegacy;
            clip.m_Compressed = isCompressed;
            clip.m_UseHighQualityCurve = useHq;
            clip.m_RotationCurves = Array.Empty<QuaternionCurve>();
            clip.m_CompressedRotationCurves = Array.Empty<CompressedAnimationCurve>();
            clip.m_EulerCurves = Array.Empty<Vector3Curve>();
            clip.m_PositionCurves = Array.Empty<Vector3Curve>();
            clip.m_ScaleCurves = Array.Empty<Vector3Curve>();
            clip.m_FloatCurves = Array.Empty<FloatCurve>();
            clip.m_PPtrCurves = Array.Empty<PPtrCurve>();
            clip.m_MuscleClipSize = muscleClipSize;
            clip.m_ClipBindingConstant = bindingConstant;
            result = clip;
            return true;
        }

        private static bool TrySkipClipMuscleConstant55Plus(ObjectReader reader)
        {
            // 1) HumanPose:
            //    m_RootX (XForm = 40B) + m_LookAtPosition (Vec3 = 12B) + m_LookAtWeight (Vec4 = 16B) = 68B
            SkipBytes(reader, 68);
            int numGoals = reader.ReadInt32();
            reader.CheckArrayLength(numGoals, 64);
            SkipBytes(reader, (long)numGoals * 64L); // HumanGoal = XForm(40) + 4 + 4 + Vec3(12) + 4 = 64B

            //    m_LeftHandPose + m_RightHandPose: each = XForm(40B) + float[] DoF + 4 floats(16B)
            for (int h = 0; h < 2; h++)
            {
                SkipBytes(reader, 40);
                SkipUInt32OrFloatArray(reader);
                SkipBytes(reader, 16);
            }

            //    m_DoFArray (float[]) + m_TDoFArray (Vector3[])
            SkipUInt32OrFloatArray(reader);
            int numTDof = reader.ReadInt32();
            reader.CheckArrayLength(numTDof, 12);
            SkipBytes(reader, (long)numTDof * 12L);

            // 2) m_StartX + m_StopX + m_LeftFootStartX + m_RightFootStartX (4 * 40B = 160B) + m_AverageSpeed (12B)
            SkipBytes(reader, 172);

            // 3) Clip (5.5+ non-Tuanjie):
            //    StreamedClip: uint[] data + uint curveCount (4B)
            SkipUInt32OrFloatArray(reader);
            SkipBytes(reader, 4);
            //    DenseClip: int frameCount + uint curveCount + float sampleRate + float beginTime (16B) + float[] sampleArray
            SkipBytes(reader, 16);
            SkipUInt32OrFloatArray(reader);
            //    ConstantClip: float[] data
            SkipUInt32OrFloatArray(reader);

            // 4) 6 floats (startTime..averageAngularSpeed = 24B) + int[] m_IndexArray
            SkipBytes(reader, 24);
            SkipUInt32OrFloatArray(reader);

            // 5) ValueDelta[] (numDeltas * 8B) + float[] m_ValueArrayReferencePose
            int numDeltas = reader.ReadInt32();
            reader.CheckArrayLength(numDeltas, 8);
            SkipBytes(reader, (long)numDeltas * 8L);
            SkipUInt32OrFloatArray(reader);

            // 6) 11 booleans (m_Mirror..m_HeightFromFeet) + AlignStream
            SkipBytes(reader, 11);
            reader.AlignStream();
            return true;
        }

        private static void InitializeNamedObjectBase(NamedObject obj, ObjectReader reader, string name)
        {
            obj.assetsFile = reader.assetsFile;
            obj.reader = reader;
            obj.m_PathID = reader.m_PathID;
            obj.version = reader.version;
            obj.platform = reader.platform;
            obj.type = reader.type;
            obj.serializedType = reader.serializedType;
            obj.byteSize = reader.byteSize;
            obj.m_Name = name ?? string.Empty;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void SkipBytes(ObjectReader reader, long count)
        {
            if (count < 0 || reader.RemainingBytes < count)
            {
                throw new EndOfStreamException($"Cannot skip {count} bytes.");
            }
            reader.Position += count;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void SkipAlignedString(ObjectReader reader)
        {
            int len = reader.ReadInt32();
            reader.CheckArrayLength(len);
            if (len > 0)
            {
                SkipBytes(reader, len);
                reader.AlignStream();
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void SkipStringArray(ObjectReader reader)
        {
            int count = reader.ReadInt32();
            reader.CheckArrayLength(count);
            for (int i = 0; i < count; i++)
            {
                SkipAlignedString(reader);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void SkipUInt32OrFloatArray(ObjectReader reader)
        {
            int count = reader.ReadInt32();
            reader.CheckArrayLength(count, 4);
            SkipBytes(reader, (long)count * 4L);
        }
    }
}
