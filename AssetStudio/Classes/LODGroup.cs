using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Runtime.CompilerServices;

namespace AssetStudio
{
    public sealed class LOD
    {
        public float screenRelativeHeight;
        public float fadeTransitionWidth;
        public PPtr<Renderer>[] renderers = Array.Empty<PPtr<Renderer>>();
    }

    public sealed class LODGroup : Component
    {
        private const int MaxReasonableLodLevels = 64;
        private const int MaxReasonableRenderersPerLod = 65_536;
        private const int TypeTreeAlignFlag = 0x4000;

        private sealed class LodGroupBinarySchema
        {
            public static readonly LodGroupBinarySchema Invalid = new(
                isStandard: false,
                typeTree: null,
                nodeCount: 0,
                expect64BitPathId: true,
                hasFadeMode: false,
                hasAnimateCrossFading: false,
                alignAfterAnimateCrossFading: false,
                hasLastLodIsBillboard: false,
                alignAfterLastLodIsBillboard: false,
                hasFadeTransitionWidth: false,
                hasEnabled: false,
                alignAfterEnabled: false);

            public static readonly LodGroupBinarySchema DefaultUnity4 = new(
                isStandard: true,
                typeTree: null,
                nodeCount: 0,
                expect64BitPathId: false,
                hasFadeMode: false,
                hasAnimateCrossFading: false,
                alignAfterAnimateCrossFading: false,
                hasLastLodIsBillboard: false,
                alignAfterLastLodIsBillboard: false,
                hasFadeTransitionWidth: false,
                hasEnabled: true,
                alignAfterEnabled: true);

            public static readonly LodGroupBinarySchema DefaultUnity5To2018_2 = new(
                isStandard: true,
                typeTree: null,
                nodeCount: 0,
                expect64BitPathId: true,
                hasFadeMode: true,
                hasAnimateCrossFading: true,
                alignAfterAnimateCrossFading: true,
                hasLastLodIsBillboard: false,
                alignAfterLastLodIsBillboard: false,
                hasFadeTransitionWidth: true,
                hasEnabled: true,
                alignAfterEnabled: true);

            public static readonly LodGroupBinarySchema DefaultUnity2018_3Plus = new(
                isStandard: true,
                typeTree: null,
                nodeCount: 0,
                expect64BitPathId: true,
                hasFadeMode: true,
                hasAnimateCrossFading: true,
                alignAfterAnimateCrossFading: false,
                hasLastLodIsBillboard: true,
                alignAfterLastLodIsBillboard: true,
                hasFadeTransitionWidth: true,
                hasEnabled: true,
                alignAfterEnabled: true);

            public readonly bool IsStandard;
            public readonly TypeTree? TypeTree;
            public readonly int NodeCount;
            public readonly bool Expect64BitPathId;
            public readonly bool HasFadeMode;
            public readonly bool HasAnimateCrossFading;
            public readonly bool AlignAfterAnimateCrossFading;
            public readonly bool HasLastLodIsBillboard;
            public readonly bool AlignAfterLastLodIsBillboard;
            public readonly bool HasFadeTransitionWidth;
            public readonly bool HasEnabled;
            public readonly bool AlignAfterEnabled;

            public LodGroupBinarySchema(
                bool isStandard,
                TypeTree? typeTree,
                int nodeCount,
                bool expect64BitPathId,
                bool hasFadeMode,
                bool hasAnimateCrossFading,
                bool alignAfterAnimateCrossFading,
                bool hasLastLodIsBillboard,
                bool alignAfterLastLodIsBillboard,
                bool hasFadeTransitionWidth,
                bool hasEnabled,
                bool alignAfterEnabled)
            {
                IsStandard = isStandard;
                TypeTree = typeTree;
                NodeCount = nodeCount;
                Expect64BitPathId = expect64BitPathId;
                HasFadeMode = hasFadeMode;
                HasAnimateCrossFading = hasAnimateCrossFading;
                AlignAfterAnimateCrossFading = alignAfterAnimateCrossFading;
                HasLastLodIsBillboard = hasLastLodIsBillboard;
                AlignAfterLastLodIsBillboard = alignAfterLastLodIsBillboard;
                HasFadeTransitionWidth = hasFadeTransitionWidth;
                HasEnabled = hasEnabled;
                AlignAfterEnabled = alignAfterEnabled;
            }
        }

        private static readonly ConditionalWeakTable<SerializedType, LodGroupBinarySchema> BinarySchemaCache = new();

        public Vector3 m_LocalReferencePoint;
        public float m_Size;
        public int m_FadeMode;
        public bool m_AnimateCrossFading;
        public bool m_LastLODIsBillboard;
        public LOD[] m_LODs = Array.Empty<LOD>();
        public bool m_Enabled = true;
        public bool IsTruncated { get; private set; }
        internal bool UsedFastBinaryReader { get; private set; }

        public LODGroup(ObjectReader reader) : base(reader)
        {
            var typeTree = serializedType?.m_Type;
            if (typeTree?.m_Nodes != null && typeTree.m_Nodes.Count > 0)
            {
                var schema = GetOrValidateBinarySchema(serializedType!, typeTree);
                bool readerUses64BitPathId = reader.m_Version >= SerializedFileFormatVersion.Unknown_14;
                if (schema.IsStandard
                    && platform != BuildTarget.NoTarget
                    && schema.Expect64BitPathId == readerUses64BitPathId)
                {
                    UsedFastBinaryReader = true;
                    ReadBinary(reader, schema);
                    return;
                }

                if (TryReadFromTypeTree(reader))
                {
                    return;
                }
            }

            UsedFastBinaryReader = true;
            ReadBinary(reader, ResolveVersionBinarySchema());
        }

        private LodGroupBinarySchema ResolveVersionBinarySchema()
        {
            bool isUnity5OrUp = version != null && version.Length > 0 && version[0] >= 5;
            if (!isUnity5OrUp)
            {
                return LodGroupBinarySchema.DefaultUnity4;
            }

            bool hasLastLodBillboard = version![0] > 2018
                || (version[0] == 2018 && version.Length > 1 && version[1] >= 3);
            return hasLastLodBillboard
                ? LodGroupBinarySchema.DefaultUnity2018_3Plus
                : LodGroupBinarySchema.DefaultUnity5To2018_2;
        }

        private void ReadBinary(ObjectReader reader, LodGroupBinarySchema schema)
        {
            try
            {
                EnsureRemainingBytes(reader, 16); // Vector3 (12) + float (4)
                m_LocalReferencePoint = reader.ReadVector3();
                m_Size = reader.ReadSingle();

                if (schema.HasFadeMode)
                {
                    EnsureRemainingBytes(reader, 4);
                    m_FadeMode = reader.ReadInt32();
                }

                if (schema.HasAnimateCrossFading)
                {
                    EnsureRemainingBytes(reader, 1);
                    m_AnimateCrossFading = reader.ReadBoolean();
                    if (schema.AlignAfterAnimateCrossFading)
                    {
                        reader.AlignStream();
                    }
                }

                if (schema.HasLastLodIsBillboard)
                {
                    EnsureRemainingBytes(reader, 1);
                    m_LastLODIsBillboard = reader.ReadBoolean();
                    if (schema.AlignAfterLastLodIsBillboard)
                    {
                        reader.AlignStream();
                    }
                }

                EnsureRemainingBytes(reader, 4);
                int lodCount = reader.ReadInt32();
                if (lodCount < 0 || lodCount > MaxReasonableLodLevels)
                {
                    throw new OverflowException($"Invalid LODGroup.m_LODs length: {lodCount}.");
                }

                int minLodBytes = schema.HasFadeTransitionWidth ? 12 : 8; // screenRelativeHeight + [fadeTransitionWidth] + renderersCount
                reader.CheckArrayLength(lodCount, minLodBytes);

                int pptrBytes = reader.m_Version < SerializedFileFormatVersion.Unknown_14 ? 8 : 12;
                var lods = lodCount == 0 ? Array.Empty<LOD>() : new LOD[lodCount];
                for (int i = 0; i < lodCount; i++)
                {
                    EnsureRemainingBytes(reader, minLodBytes);
                    var lod = new LOD
                    {
                        screenRelativeHeight = reader.ReadSingle(),
                        fadeTransitionWidth = schema.HasFadeTransitionWidth ? reader.ReadSingle() : 0f
                    };

                    int rendererCount = reader.ReadInt32();
                    if (rendererCount < 0 || rendererCount > MaxReasonableRenderersPerLod)
                    {
                        throw new OverflowException($"Invalid LOD.renderers length: {rendererCount}.");
                    }

                    reader.CheckArrayLength(rendererCount, pptrBytes);
                    var renderers = rendererCount == 0
                        ? Array.Empty<PPtr<Renderer>>()
                        : new PPtr<Renderer>[rendererCount];
                    for (int r = 0; r < rendererCount; r++)
                    {
                        EnsureRemainingBytes(reader, pptrBytes);
                        renderers[r] = new PPtr<Renderer>(reader);
                    }

                    lod.renderers = renderers;
                    lods[i] = lod;
                }

                m_LODs = lods;

                if (schema.HasEnabled && RemainingObjectBytes(reader) >= 1)
                {
                    m_Enabled = reader.ReadBoolean();
                    if (schema.AlignAfterEnabled)
                    {
                        reader.AlignStream();
                    }
                }
            }
            catch (Exception ex) when (ex is EndOfStreamException or OverflowException or InvalidDataException or ArgumentOutOfRangeException)
            {
                IsTruncated = true;
                m_LODs ??= Array.Empty<LOD>();
                Logger.Warning($"LODGroup (PathID {m_PathID}): failed to read LOD levels ({ex.GetType().Name}: {ex.Message}).");
            }
        }

        private static LodGroupBinarySchema GetOrValidateBinarySchema(SerializedType serializedType, TypeTree typeTree)
        {
            if (BinarySchemaCache.TryGetValue(serializedType, out var cached)
                && ReferenceEquals(cached.TypeTree, typeTree)
                && cached.NodeCount == typeTree.m_Nodes.Count)
            {
                return cached;
            }

            var validated = ValidateTypeTreeSchema(typeTree);
            BinarySchemaCache.AddOrUpdate(serializedType, validated);
            return validated;
        }

        private static LodGroupBinarySchema ValidateTypeTreeSchema(TypeTree typeTree)
        {
            var nodes = typeTree.m_Nodes;
            if (nodes == null || nodes.Count < 2 || nodes[0].m_Level != 0)
            {
                return LodGroupBinarySchema.Invalid;
            }

            var nextSibling = TypeTreeHelper.GetNextSiblingTable(nodes);
            int idx = 1;
            int end = nodes.Count;

            // 1. m_GameObject (PPtr<GameObject>) - consumed by Component base constructor
            if (idx >= end || nodes[idx].m_Level != 1 || nodes[idx].m_Name != "m_GameObject"
                || !TryValidatePPtr(nodes, nextSibling, idx, out bool expect64BitPathId))
            {
                return new LodGroupBinarySchema(false, typeTree, nodes.Count, true, false, false, false, false, false, false, false, false);
            }
            idx = nextSibling[idx];

            // 2. m_LocalReferencePoint (Vector3f)
            if (idx >= end || nodes[idx].m_Level != 1 || nodes[idx].m_Name != "m_LocalReferencePoint"
                || !TryValidateVector3(nodes, nextSibling, idx))
            {
                return new LodGroupBinarySchema(false, typeTree, nodes.Count, expect64BitPathId, false, false, false, false, false, false, false, false);
            }
            idx = nextSibling[idx];

            // 3. m_Size (float)
            if (idx >= end || nodes[idx].m_Level != 1 || nodes[idx].m_Name != "m_Size"
                || !IsFloatType(nodes[idx].m_Type) || nextSibling[idx] != idx + 1)
            {
                return new LodGroupBinarySchema(false, typeTree, nodes.Count, expect64BitPathId, false, false, false, false, false, false, false, false);
            }
            idx = nextSibling[idx];

            // 4. Optional m_FadeMode (int)
            bool hasFadeMode = false;
            if (idx < end && nodes[idx].m_Level == 1 && nodes[idx].m_Name == "m_FadeMode")
            {
                if (!IsInt32Type(nodes[idx].m_Type) || nextSibling[idx] != idx + 1)
                {
                    return new LodGroupBinarySchema(false, typeTree, nodes.Count, expect64BitPathId, false, false, false, false, false, false, false, false);
                }
                hasFadeMode = true;
                idx = nextSibling[idx];
            }

            // 5. Optional m_AnimateCrossFading (bool)
            bool hasAnimateCrossFading = false;
            bool alignAfterAnimateCrossFading = false;
            if (idx < end && nodes[idx].m_Level == 1 && nodes[idx].m_Name == "m_AnimateCrossFading")
            {
                if (!IsBoolType(nodes[idx].m_Type) || nextSibling[idx] != idx + 1)
                {
                    return new LodGroupBinarySchema(false, typeTree, nodes.Count, expect64BitPathId, false, false, false, false, false, false, false, false);
                }
                hasAnimateCrossFading = true;
                alignAfterAnimateCrossFading = (nodes[idx].m_MetaFlag & TypeTreeAlignFlag) != 0;
                idx = nextSibling[idx];
            }

            // 6. Optional m_LastLODIsBillboard (bool)
            bool hasLastLodIsBillboard = false;
            bool alignAfterLastLodIsBillboard = false;
            if (idx < end && nodes[idx].m_Level == 1 && nodes[idx].m_Name == "m_LastLODIsBillboard")
            {
                if (!IsBoolType(nodes[idx].m_Type) || nextSibling[idx] != idx + 1)
                {
                    return new LodGroupBinarySchema(false, typeTree, nodes.Count, expect64BitPathId, false, false, false, false, false, false, false, false);
                }
                hasLastLodIsBillboard = true;
                alignAfterLastLodIsBillboard = (nodes[idx].m_MetaFlag & TypeTreeAlignFlag) != 0;
                idx = nextSibling[idx];
            }

            // Ensure bool block ends 4-byte aligned before m_LODs vector.
            if (hasLastLodIsBillboard)
            {
                if (!alignAfterLastLodIsBillboard)
                {
                    return new LodGroupBinarySchema(false, typeTree, nodes.Count, expect64BitPathId, false, false, false, false, false, false, false, false);
                }
            }
            else if (hasAnimateCrossFading && !alignAfterAnimateCrossFading)
            {
                return new LodGroupBinarySchema(false, typeTree, nodes.Count, expect64BitPathId, false, false, false, false, false, false, false, false);
            }

            // 7. m_LODs (vector<LOD>)
            if (idx >= end || nodes[idx].m_Level != 1 || nodes[idx].m_Name != "m_LODs"
                || !TryValidateLodsVector(nodes, nextSibling, idx, expect64BitPathId, out bool hasFadeTransitionWidth))
            {
                return new LodGroupBinarySchema(false, typeTree, nodes.Count, expect64BitPathId, false, false, false, false, false, false, false, false);
            }
            idx = nextSibling[idx];

            // 8. Optional m_Enabled (bool)
            bool hasEnabled = false;
            bool alignAfterEnabled = false;
            if (idx < end && nodes[idx].m_Level == 1 && nodes[idx].m_Name == "m_Enabled")
            {
                if (!IsBoolType(nodes[idx].m_Type) || nextSibling[idx] != idx + 1)
                {
                    return new LodGroupBinarySchema(false, typeTree, nodes.Count, expect64BitPathId, false, false, false, false, false, false, false, false);
                }
                hasEnabled = true;
                alignAfterEnabled = (nodes[idx].m_MetaFlag & TypeTreeAlignFlag) != 0;
                idx = nextSibling[idx];
            }

            // Any extra trailing fields must fall back to TypeTree parsing.
            if (idx != end)
            {
                return new LodGroupBinarySchema(false, typeTree, nodes.Count, expect64BitPathId, false, false, false, false, false, false, false, false);
            }

            return new LodGroupBinarySchema(
                isStandard: true,
                typeTree: typeTree,
                nodeCount: nodes.Count,
                expect64BitPathId: expect64BitPathId,
                hasFadeMode: hasFadeMode,
                hasAnimateCrossFading: hasAnimateCrossFading,
                alignAfterAnimateCrossFading: alignAfterAnimateCrossFading,
                hasLastLodIsBillboard: hasLastLodIsBillboard,
                alignAfterLastLodIsBillboard: alignAfterLastLodIsBillboard,
                hasFadeTransitionWidth: hasFadeTransitionWidth,
                hasEnabled: hasEnabled,
                alignAfterEnabled: alignAfterEnabled);
        }

        private static bool TryValidateLodsVector(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            int vectorIdx,
            bool expect64BitPathId,
            out bool hasFadeTransitionWidth)
        {
            hasFadeTransitionWidth = false;
            int vecEnd = nextSibling[vectorIdx];
            int arrayIdx = vectorIdx + 1;
            if (arrayIdx >= vecEnd || nextSibling[arrayIdx] != vecEnd)
            {
                return false;
            }

            var arrayNode = nodes[arrayIdx];
            if (arrayNode.m_Type != "Array" && (arrayNode.m_TypeFlags & 1) == 0)
            {
                return false;
            }

            int sizeIdx = arrayIdx + 1;
            if (sizeIdx >= vecEnd || nodes[sizeIdx].m_Name != "size"
                || !IsInt32Type(nodes[sizeIdx].m_Type) || nextSibling[sizeIdx] != sizeIdx + 1)
            {
                return false;
            }

            int dataIdx = nextSibling[sizeIdx];
            if (dataIdx >= vecEnd || nextSibling[dataIdx] != vecEnd)
            {
                return false;
            }

            // Inside LOD struct: screenRelativeHeight, [fadeTransitionWidth], renderers
            int fieldIdx = dataIdx + 1;
            int dataEnd = nextSibling[dataIdx];
            int fieldLevel = nodes[dataIdx].m_Level + 1;

            if (fieldIdx >= dataEnd || nodes[fieldIdx].m_Level != fieldLevel
                || nodes[fieldIdx].m_Name != "screenRelativeHeight"
                || !IsFloatType(nodes[fieldIdx].m_Type) || nextSibling[fieldIdx] != fieldIdx + 1)
            {
                return false;
            }
            fieldIdx = nextSibling[fieldIdx];

            if (fieldIdx < dataEnd && nodes[fieldIdx].m_Level == fieldLevel
                && nodes[fieldIdx].m_Name == "fadeTransitionWidth")
            {
                if (!IsFloatType(nodes[fieldIdx].m_Type) || nextSibling[fieldIdx] != fieldIdx + 1)
                {
                    return false;
                }
                hasFadeTransitionWidth = true;
                fieldIdx = nextSibling[fieldIdx];
            }

            if (fieldIdx >= dataEnd || nodes[fieldIdx].m_Level != fieldLevel
                || nodes[fieldIdx].m_Name != "renderers"
                || !TryValidateRenderersVector(nodes, nextSibling, fieldIdx, expect64BitPathId))
            {
                return false;
            }
            fieldIdx = nextSibling[fieldIdx];

            return fieldIdx == dataEnd;
        }

        private static bool TryValidateRenderersVector(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            int vectorIdx,
            bool expect64BitPathId)
        {
            int vecEnd = nextSibling[vectorIdx];
            int arrayIdx = vectorIdx + 1;
            if (arrayIdx >= vecEnd || nextSibling[arrayIdx] != vecEnd)
            {
                return false;
            }

            var arrayNode = nodes[arrayIdx];
            if (arrayNode.m_Type != "Array" && (arrayNode.m_TypeFlags & 1) == 0)
            {
                return false;
            }

            int sizeIdx = arrayIdx + 1;
            if (sizeIdx >= vecEnd || nodes[sizeIdx].m_Name != "size"
                || !IsInt32Type(nodes[sizeIdx].m_Type) || nextSibling[sizeIdx] != sizeIdx + 1)
            {
                return false;
            }

            int dataIdx = nextSibling[sizeIdx];
            if (dataIdx >= vecEnd || nextSibling[dataIdx] != vecEnd)
            {
                return false;
            }

            // Standard Unity wraps PPtr<Renderer> inside LODRenderer { PPtr<Renderer> renderer },
            // while older or flattened schemas may place PPtr<Renderer> directly as data.
            if (TryValidatePPtr(nodes, nextSibling, dataIdx, out bool directPathId64))
            {
                return directPathId64 == expect64BitPathId;
            }

            int childIdx = dataIdx + 1;
            int dataEnd = nextSibling[dataIdx];
            if (childIdx >= dataEnd || nextSibling[childIdx] != dataEnd
                || nodes[childIdx].m_Name != "renderer")
            {
                return false;
            }

            return TryValidatePPtr(nodes, nextSibling, childIdx, out bool wrappedPathId64)
                && wrappedPathId64 == expect64BitPathId;
        }

        private static bool TryValidatePPtr(List<TypeTreeNode> nodes, int[] nextSibling, int pptrIdx, out bool is64BitPathId)
        {
            is64BitPathId = false;
            int pptrEnd = nextSibling[pptrIdx];
            int fileIdIdx = pptrIdx + 1;
            if (fileIdIdx >= pptrEnd || nodes[fileIdIdx].m_Name != "m_FileID"
                || !IsInt32Type(nodes[fileIdIdx].m_Type) || nextSibling[fileIdIdx] != fileIdIdx + 1)
            {
                return false;
            }

            int pathIdIdx = nextSibling[fileIdIdx];
            if (pathIdIdx >= pptrEnd || nodes[pathIdIdx].m_Name != "m_PathID"
                || nextSibling[pathIdIdx] != pptrEnd || nextSibling[pathIdIdx] != pathIdIdx + 1)
            {
                return false;
            }

            string pathIdType = nodes[pathIdIdx].m_Type;
            if (IsInt64Type(pathIdType))
            {
                is64BitPathId = true;
                return true;
            }
            if (IsInt32Type(pathIdType))
            {
                is64BitPathId = false;
                return true;
            }

            return false;
        }

        private static bool TryValidateVector3(List<TypeTreeNode> nodes, int[] nextSibling, int vecIdx)
        {
            int vecEnd = nextSibling[vecIdx];
            int xIdx = vecIdx + 1;
            if (xIdx >= vecEnd || nodes[xIdx].m_Name != "x" || !IsFloatType(nodes[xIdx].m_Type) || nextSibling[xIdx] != xIdx + 1)
            {
                return false;
            }

            int yIdx = nextSibling[xIdx];
            if (yIdx >= vecEnd || nodes[yIdx].m_Name != "y" || !IsFloatType(nodes[yIdx].m_Type) || nextSibling[yIdx] != yIdx + 1)
            {
                return false;
            }

            int zIdx = nextSibling[yIdx];
            return zIdx < vecEnd && nodes[zIdx].m_Name == "z" && IsFloatType(nodes[zIdx].m_Type)
                && nextSibling[zIdx] == vecEnd && nextSibling[zIdx] == zIdx + 1;
        }

        private static bool IsFloatType(string type) => type == "float";
        private static bool IsBoolType(string type) => type == "bool";
        private static bool IsInt32Type(string type) => type is "int" or "SInt32" or "unsigned int" or "UInt32";
        private static bool IsInt64Type(string type) => type is "SInt64" or "long long" or "UInt64" or "unsigned long long";

        private bool TryReadFromTypeTree(ObjectReader reader)
        {
            var typeTree = serializedType?.m_Type;
            if (typeTree?.m_Nodes == null || typeTree.m_Nodes.Count == 0)
            {
                return false;
            }

            var savedPosition = reader.Position;
            try
            {
                var dict = TypeTreeHelper.ReadType(typeTree, reader);
                if (dict == null)
                {
                    reader.Position = savedPosition;
                    return false;
                }

                if (TryReadVector3(dict, "m_LocalReferencePoint", out var refPt))
                {
                    m_LocalReferencePoint = refPt;
                }

                if (TryReadFloat(dict, "m_Size", out var size))
                {
                    m_Size = size;
                }

                if (TryReadInt(dict, "m_FadeMode", out var fadeMode))
                {
                    m_FadeMode = fadeMode;
                }

                if (TryReadBool(dict, "m_AnimateCrossFading", out var animateCrossFading))
                {
                    m_AnimateCrossFading = animateCrossFading;
                }

                if (TryReadBool(dict, "m_LastLODIsBillboard", out var lastLodBillboard))
                {
                    m_LastLODIsBillboard = lastLodBillboard;
                }

                if (TryReadBool(dict, "m_Enabled", out var enabled))
                {
                    m_Enabled = enabled;
                }

                if (dict.Contains("m_LODs") && dict["m_LODs"] is IEnumerable lodItems && dict["m_LODs"] is not string)
                {
                    var lods = new List<LOD>();
                    foreach (var lodObj in lodItems)
                    {
                        if (lods.Count >= MaxReasonableLodLevels)
                        {
                            break;
                        }

                        if (lodObj is not IDictionary lodDict)
                        {
                            continue;
                        }

                        var lod = new LOD();
                        if (TryReadFloat(lodDict, "screenRelativeHeight", out var screenHeight))
                        {
                            lod.screenRelativeHeight = screenHeight;
                        }
                        if (TryReadFloat(lodDict, "fadeTransitionWidth", out var fadeWidth))
                        {
                            lod.fadeTransitionWidth = fadeWidth;
                        }

                        var renderers = new List<PPtr<Renderer>>();
                        if (lodDict.Contains("renderers") && lodDict["renderers"] is IEnumerable rendItems && lodDict["renderers"] is not string)
                        {
                            foreach (var rendObj in rendItems)
                            {
                                if (renderers.Count >= MaxReasonableRenderersPerLod)
                                {
                                    break;
                                }

                                if (rendObj is not IDictionary rendEntry)
                                {
                                    continue;
                                }

                                IDictionary? pptrDict = rendEntry.Contains("renderer") && rendEntry["renderer"] is IDictionary inner
                                    ? inner
                                    : rendEntry;

                                if (TryReadPPtr(pptrDict, out int fileId, out long pathId))
                                {
                                    renderers.Add(new PPtr<Renderer>(fileId, pathId, assetsFile));
                                }
                            }
                        }

                        lod.renderers = renderers.ToArray();
                        lods.Add(lod);
                    }

                    m_LODs = lods.ToArray();
                }

                return true;
            }
            catch (Exception ex) when (ex is EndOfStreamException or OverflowException or InvalidDataException or ArgumentOutOfRangeException)
            {
                IsTruncated = true;
                m_LODs ??= Array.Empty<LOD>();
                Logger.Warning($"LODGroup (PathID {m_PathID}): TypeTree read failed ({ex.GetType().Name}: {ex.Message}).");
                return true;
            }
        }

        private static bool TryReadPPtr(IDictionary dict, out int fileId, out long pathId)
        {
            fileId = 0;
            pathId = 0;
            if (!dict.Contains("m_FileID") || !dict.Contains("m_PathID"))
            {
                return false;
            }

            if (!TryConvertInt(dict["m_FileID"], out fileId) || !TryConvertLong(dict["m_PathID"], out pathId))
            {
                return false;
            }

            return true;
        }

        private static bool TryReadVector3(IDictionary dict, string key, out Vector3 value)
        {
            value = Vector3.Zero;
            if (!dict.Contains(key) || dict[key] is not IDictionary vecDict)
            {
                return false;
            }

            TryReadFloat(vecDict, "x", out float x);
            TryReadFloat(vecDict, "y", out float y);
            TryReadFloat(vecDict, "z", out float z);
            value = new Vector3(x, y, z);
            return true;
        }

        private static bool TryReadFloat(IDictionary dict, string key, out float value)
        {
            value = 0f;
            if (!dict.Contains(key) || dict[key] is not IConvertible convertible)
            {
                return false;
            }

            try
            {
                value = Convert.ToSingle(convertible);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryReadInt(IDictionary dict, string key, out int value)
        {
            value = 0;
            return dict.Contains(key) && TryConvertInt(dict[key], out value);
        }

        private static bool TryReadBool(IDictionary dict, string key, out bool value)
        {
            value = false;
            if (!dict.Contains(key) || dict[key] is not IConvertible convertible)
            {
                return false;
            }

            try
            {
                value = Convert.ToBoolean(convertible);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryConvertInt(object? raw, out int value)
        {
            value = 0;
            if (raw is not IConvertible convertible) return false;
            try
            {
                value = Convert.ToInt32(convertible);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryConvertLong(object? raw, out long value)
        {
            value = 0;
            if (raw is not IConvertible convertible) return false;
            try
            {
                value = Convert.ToInt64(convertible);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void EnsureRemainingBytes(ObjectReader reader, long required)
        {
            if (RemainingObjectBytes(reader) < required)
            {
                throw new EndOfStreamException($"LODGroup requires {required} bytes, but only {RemainingObjectBytes(reader)} remain.");
            }
        }

        private static long RemainingObjectBytes(ObjectReader reader)
        {
            var remainingInObject = (long)reader.byteSize - (reader.Position - reader.byteStart);
            var remainingInStream = reader.BaseStream.CanSeek
                ? reader.BaseStream.Length - reader.Position
                : remainingInObject;
            return Math.Min(remainingInObject, remainingInStream);
        }
    }
}
