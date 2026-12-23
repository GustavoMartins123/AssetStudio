#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;

namespace AssetStudio
{
    /// <summary>
    /// Shared, zero-allocation TypeTree layout probing and streaming field-reading helpers for
    /// modified Unity class schemas. Results of layout probes are cached per canonical
    /// <see cref="List{T}"/> instance (shared via <see cref="TypeTreeCanonicalPool"/>),
    /// ensuring stock Unity builds incur O(1) probe overhead and stay on direct binary fast paths.
    /// </summary>
    public static class TypeTreeLayoutHelper
    {
        private sealed class LayoutProbeCache
        {
            public int AssetBundleState;      // 0 = unknown, 1 = stock, 2 = custom
            public int MeshState;
            public int ShaderState;
            public int AnimationClipState;
            public int AnimatorControllerState;
            public int RendererState;
            public int SkinnedMeshRendererState;
        }

        private static readonly ConditionalWeakTable<List<TypeTreeNode>, LayoutProbeCache> ProbeCache = new();

        private static readonly HashSet<string> StandardAssetBundleFields = new(StringComparer.Ordinal)
        {
            "m_Name",
            "m_PreloadTable",
            "m_Container",
            "m_MainAsset",
            "m_RuntimeCompatibility",
            "m_AssetBundleName",
            "m_Dependencies",
            "m_IsStreamedSceneAssetBundle",
            "m_ExplicitDataLayout",
            "m_PathFlags",
            "m_SceneHashes",
            "m_ClassCompatibility",
            "m_AssetBundleInfos",
            "m_ScriptCompatibility"
        };

        private static readonly HashSet<string> StandardAssetInfoFields = new(StringComparer.Ordinal)
        {
            "preloadIndex",
            "preloadSize",
            "asset"
        };

        private static readonly HashSet<string> StandardMeshFields = new(StringComparer.Ordinal)
        {
            "m_Name",
            "m_SubMeshes",
            "m_Shapes",
            "m_BindPose",
            "m_BoneNameHashes",
            "m_RootBoneNameHash",
            "m_BonesAABB",
            "m_VariableBoneCountWeights",
            "m_MeshCompression",
            "m_StreamCompression",
            "m_IsReadable",
            "m_KeepVertices",
            "m_KeepIndices",
            "m_IndexFormat",
            "m_IndexBuffer",
            "m_VertexData",
            "m_CompressedMesh",
            "m_LocalAABB",
            "m_MeshUsageFlags",
            "m_CookingOptions",
            "m_PreBakeConvexCollisionMesh",
            "m_PreBakeTriangleCollisionMesh",
            "m_BakedConvexCollisionMesh",
            "m_BakedTriangleCollisionMesh",
            "m_MeshMetrics[0]",
            "m_MeshMetrics[1]",
            "m_StreamData",
            "m_Skin",
            "m_Vertices",
            "m_UV",
            "m_UV1",
            "m_Tangents",
            "m_Normals",
            "m_Colors",
            "m_Use16BitIndices",
            "m_CollisionTriangles",
            "m_CollisionVertexCount",
            "m_MeshOptimized",
            "m_MeshLodInfo",
            "m_MeshLodSlope",
            "m_MeshLodBias",
            "m_MeshLodNumLevels",
            "m_LodSubMeshes"
        };

        private static readonly HashSet<string> StandardSubMeshFields = new(StringComparer.Ordinal)
        {
            "firstByte",
            "indexCount",
            "topology",
            "triangleCount",
            "baseVertex",
            "firstVertex",
            "vertexCount",
            "localAABB",
            "isTriStrip"
        };

        private static readonly HashSet<string> StandardVertexDataFields = new(StringComparer.Ordinal)
        {
            "m_CurrentChannels",
            "m_VertexCount",
            "m_Channels",
            "m_Streams",
            "m_Streams[0]",
            "m_Streams[1]",
            "m_Streams[2]",
            "m_Streams[3]",
            "m_DataSize"
        };

        private static readonly HashSet<string> StandardChannelInfoFields = new(StringComparer.Ordinal)
        {
            "stream",
            "offset",
            "format",
            "dimension"
        };

        private static readonly HashSet<string> StandardStreamingInfoFields = new(StringComparer.Ordinal)
        {
            "offset",
            "size",
            "path"
        };

        private static readonly HashSet<string> StandardShaderFields = new(StringComparer.Ordinal)
        {
            "m_Name",
            "m_ParsedForm",
            "platforms",
            "offsets",
            "compressedLengths",
            "decompressedLengths",
            "compressedBlob",
            "stageCounts",
            "m_Dependencies",
            "m_NonModifiableTextures",
            "m_ShaderIsBaked",
            "m_AssetGUID",
            "m_AssetLocalIdentifierInFile",
            "m_Script",
            "m_PathName",
            "decompressedSize",
            "m_SubProgramBlob"
        };

        private static readonly HashSet<string> StandardSerializedShaderFields = new(StringComparer.Ordinal)
        {
            "m_PropInfo",
            "m_SubShaders",
            "m_KeywordNames",
            "m_KeywordFlags",
            "m_Name",
            "m_CustomEditorName",
            "m_FallbackName",
            "m_Dependencies",
            "m_CustomEditorForRenderPipelines",
            "m_DisableNoSubshadersMessage"
        };

        private static readonly HashSet<string> StandardSerializedSubShaderFields = new(StringComparer.Ordinal)
        {
            "m_Passes",
            "m_Tags",
            "m_LOD",
            "version"
        };

        private static readonly HashSet<string> StandardSerializedPassFields = new(StringComparer.Ordinal)
        {
            "m_EditorDataHash",
            "m_Platforms",
            "m_LocalKeywordMask",
            "m_GlobalKeywordMask",
            "m_NameIndices",
            "m_Type",
            "m_State",
            "m_ProgramMask",
            "progVertex",
            "progFragment",
            "progGeometry",
            "progHull",
            "progDomain",
            "progRayTracing",
            "m_HasInstancingVariant",
            "m_HasProceduralInstancingVariant",
            "m_UseName",
            "m_Name",
            "m_TextureName",
            "m_Tags",
            "m_SerializedDynamicBranchKeywordMask",
            "m_SerializedKeywordStateMask",
            "m_PackageRequirements"
        };

        private static readonly HashSet<string> StandardSerializedProgramFields = new(StringComparer.Ordinal)
        {
            "m_SubPrograms",
            "m_PlayerSubPrograms",
            "m_ParameterBlobIndices",
            "m_CommonParameters",
            "m_SerializedKeywordStateMask"
        };

        private static readonly HashSet<string> StandardSerializedSubProgramFields = new(StringComparer.Ordinal)
        {
            "m_BlobIndex",
            "m_Channels",
            "m_KeywordIndices",
            "m_GlobalKeywordIndices",
            "m_LocalKeywordIndices",
            "m_ShaderHardwareTier",
            "m_GpuProgramType",
            "m_Parameters",
            "m_VectorParams",
            "m_MatrixParams",
            "m_TextureParams",
            "m_BufferParams",
            "m_ConstantBuffers",
            "m_ConstantBufferBindings",
            "m_UAVParams",
            "m_Samplers",
            "m_ShaderRequirements"
        };

        private static readonly HashSet<string> StandardSerializedProgramParametersFields = new(StringComparer.Ordinal)
        {
            "m_SpecializationConstantParams",
            "m_VectorParams",
            "m_MatrixParams",
            "m_TextureParams",
            "m_BufferParams",
            "m_ConstantBuffers",
            "m_ConstantBufferBindings",
            "m_UAVParams",
            "m_Samplers"
        };

        private static readonly HashSet<string> StandardSerializedShaderStateFields = new(StringComparer.Ordinal)
        {
            "m_Name",
            "rtBlend0",
            "rtBlend1",
            "rtBlend2",
            "rtBlend3",
            "rtBlend4",
            "rtBlend5",
            "rtBlend6",
            "rtBlend7",
            "rtBlend",
            "rtSeparateBlend",
            "zClip",
            "zTest",
            "zWrite",
            "culling",
            "conservative",
            "offsetFactor",
            "offsetUnits",
            "alphaToMask",
            "stencilOp",
            "stencilOpFront",
            "stencilOpBack",
            "stencilReadMask",
            "stencilWriteMask",
            "stencilRef",
            "fogStart",
            "fogEnd",
            "fogDensity",
            "fogColor",
            "fogMode",
            "gpuProgramID",
            "m_Tags",
            "m_LOD",
            "lighting"
        };

        private static readonly HashSet<string> StandardAnimationClipFields = new(StringComparer.Ordinal)
        {
            "m_Name",
            "m_Legacy",
            "m_AnimationType",
            "m_Compressed",
            "m_UseHighQualityCurve",
            "m_RotationCurves",
            "m_CompressedRotationCurves",
            "m_EulerCurves",
            "m_PositionCurves",
            "m_ScaleCurves",
            "m_FloatCurves",
            "m_PPtrCurves",
            "m_DiscreteCurves",
            "m_SampleRate",
            "m_WrapMode",
            "m_Bounds",
            "m_MuscleClipSize",
            "m_MuscleClip",
            "m_ClipBindingConstant",
            "m_HasGenericRootTransform",
            "m_HasMotionFloatCurves",
            "m_Events",
            "m_EditorCurves",
            "m_EulerEditorCurves",
            "m_AnimationClipSettings",
            "m_GenerateMotionCurves",
            "m_IsEmpty",
            "m_Flags"
        };

        private static readonly HashSet<string> StandardClipMuscleConstantFields = new(StringComparer.Ordinal)
        {
            "m_DeltaPose",
            "m_StartX",
            "m_StopX",
            "m_LeftFootStartX",
            "m_RightFootStartX",
            "m_MotionStartX",
            "m_MotionStopX",
            "m_AverageSpeed",
            "m_Clip",
            "m_StartTime",
            "m_StopTime",
            "m_OrientationOffsetY",
            "m_Level",
            "m_CycleOffset",
            "m_AverageAngularSpeed",
            "m_IndexArray",
            "m_AdditionalCurveIndexArray",
            "m_ValueArrayDelta",
            "m_ValueArrayReferencePose",
            "m_Mirror",
            "m_LoopTime",
            "m_LoopBlend",
            "m_LoopBlendOrientation",
            "m_LoopBlendPositionY",
            "m_LoopBlendPositionXZ",
            "m_StartAtOrigin",
            "m_KeepOriginalOrientation",
            "m_KeepOriginalPositionY",
            "m_KeepOriginalPositionXZ",
            "m_HeightFromFeet",
            "m_ClipData"
        };

        private static readonly HashSet<string> StandardClipFields = new(StringComparer.Ordinal)
        {
            "m_StreamedClip",
            "m_DenseClip",
            "m_ConstantClip",
            "m_Binding"
        };

        private static readonly HashSet<string> StandardDenseClipFields = new(StringComparer.Ordinal)
        {
            "m_FrameCount",
            "m_CurveCount",
            "m_SampleRate",
            "m_BeginTime",
            "m_SampleArray"
        };

        private static readonly HashSet<string> StandardAnimationEventFields = new(StringComparer.Ordinal)
        {
            "time",
            "functionName",
            "data",
            "objectReferenceParameter",
            "floatParameter",
            "intParameter",
            "messageOptions"
        };

        private static readonly HashSet<string> StandardGenericBindingFields = new(StringComparer.Ordinal)
        {
            "path",
            "attribute",
            "script",
            "typeID",
            "classID",
            "customType",
            "isPPtrCurve",
            "isIntCurve",
            "isSerializeReferenceCurve",
            "metaData"
        };

        private static readonly HashSet<string> StandardAnimatorControllerFields = new(StringComparer.Ordinal)
        {
            "m_Name",
            "m_ControllerFlags",
            "m_ControllerSize",
            "m_Controller",
            "m_TOS",
            "m_AnimationClips",
            "m_StateMachineBehaviourVectorDescription",
            "m_StateMachineBehaviours",
            "m_MultiThreadedStateMachine"
        };

        private static readonly HashSet<string> StandardControllerConstantFields = new(StringComparer.Ordinal)
        {
            "m_LayerArray",
            "m_StateMachineArray",
            "m_Values",
            "m_DefaultValues"
        };

        private static readonly HashSet<string> StandardLayerConstantFields = new(StringComparer.Ordinal)
        {
            "m_StateMachineIndex",
            "m_StateMachineMotionSetIndex",
            "m_BodyMask",
            "m_SkeletonMask",
            "m_Binding",
            "m_LayerBlendingMode",
            "m_DefaultWeight",
            "m_IKPass",
            "m_SyncedLayerAffectsTiming"
        };

        private static readonly HashSet<string> StandardStateMachineConstantFields = new(StringComparer.Ordinal)
        {
            "m_StateConstantArray",
            "m_AnyStateTransitionConstantArray",
            "m_SelectorStateConstantArray",
            "m_DefaultState",
            "m_MotionSetCount",
            "m_EvaluateTransitionsOnStart"
        };

        private static readonly HashSet<string> StandardStateConstantFields = new(StringComparer.Ordinal)
        {
            "m_TransitionConstantArray",
            "m_BlendTreeConstantIndexArray",
            "m_LeafInfoArray",
            "m_BlendTreeConstantArray",
            "m_NameID",
            "m_PathID",
            "m_FullPathID",
            "m_TagID",
            "m_SpeedParamID",
            "m_MirrorParamID",
            "m_CycleOffsetParamID",
            "m_TimeParamID",
            "m_Speed",
            "m_CycleOffset",
            "m_IKOnFeet",
            "m_WriteDefaultValues",
            "m_Loop",
            "m_Mirror"
        };

        private static readonly HashSet<string> StandardTransitionConstantFields = new(StringComparer.Ordinal)
        {
            "m_ConditionConstantArray",
            "m_DestinationState",
            "m_FullPathID",
            "m_ID",
            "m_UserID",
            "m_TransitionDuration",
            "m_TransitionOffset",
            "m_ExitTime",
            "m_HasExitTime",
            "m_HasFixedDuration",
            "m_InterruptionSource",
            "m_OrderedInterruption",
            "m_Atomic",
            "m_CanTransitionToSelf"
        };

        private static readonly HashSet<string> StandardBlendTreeNodeConstantFields = new(StringComparer.Ordinal)
        {
            "m_BlendType",
            "m_BlendEventID",
            "m_BlendEventYID",
            "m_ChildIndices",
            "m_ChildThresholdArray",
            "m_Blend1dData",
            "m_Blend2dData",
            "m_BlendDirectData",
            "m_ClipID",
            "m_ClipIndex",
            "m_Duration",
            "m_CycleOffset",
            "m_Mirror"
        };

        private static readonly HashSet<string> StandardBlendDirectDataConstantFields = new(StringComparer.Ordinal)
        {
            "m_ChildBlendEventIDArray",
            "m_NormalizedBlendValues"
        };

        private static readonly HashSet<string> StandardSelectorTransitionConstantFields = new(StringComparer.Ordinal)
        {
            "m_Destination",
            "m_ConditionConstantArray"
        };

        private static readonly HashSet<string> StandardRendererFields = new(StringComparer.Ordinal)
        {
            "m_GameObject",
            "m_Enabled",
            "m_CastShadows",
            "m_ReceiveShadows",
            "m_DynamicOccludee",
            "m_StaticShadowCaster",
            "m_MotionVectors",
            "m_LightProbeUsage",
            "m_ReflectionProbeUsage",
            "m_RayTracingMode",
            "m_RayTraceProcedural",
            "m_RayTracingAccelStructBuildFlagsOverride",
            "m_RayTracingAccelStructBuildFlags",
            "m_SmallMeshCulling",
            "m_RenderingLayerMask",
            "m_RendererPriority",
            "m_LightmapIndex",
            "m_LightmapIndexDynamic",
            "m_LightmapTilingOffset",
            "m_LightmapTilingOffsetDynamic",
            "m_Materials",
            "m_StaticBatchInfo",
            "m_StaticBatchRoot",
            "m_ProbeAnchor",
            "m_LightProbeVolumeOverride",
            "m_ScaleInLightmap",
            "m_ReceiveGI",
            "m_PreserveUVs",
            "m_IgnoreNormalsForChartDetection",
            "m_ImportantGI",
            "m_StitchLightmapSeams",
            "m_SelectedEditorRenderState",
            "m_MinimumChartSize",
            "m_AutoUVMaxDistance",
            "m_AutoUVMaxAngle",
            "m_LightmapParameters",
            "m_SortingLayerID",
            "m_SortingLayer",
            "m_SortingOrder",
            "m_AdditionalVertexStreams",
            "m_EnlightenVertexStream",
            "m_SubsetIndices",
            "m_UseLightProbes",
            "m_VirtualGeometry",
            "m_ShadingRate",
            "m_ForceDisableGRD",
            "m_ForceDisableSmallMeshCull",
            "m_ForceMeshLod",
            "m_MeshLodSelectionBias",
            "m_GlobalIlluminationMeshLod",
            "m_MaskInteraction"
        };

        private static readonly HashSet<string> StandardSkinnedMeshRendererFields = new(StandardRendererFields, StringComparer.Ordinal)
        {
            "m_Quality",
            "m_UpdateWhenOffscreen",
            "m_SkinnedMotionVectors",
            "m_SkinNormals",
            "m_DisableAnimationWhenOffscreen",
            "m_Mesh",
            "m_Bones",
            "m_BlendShapeWeights",
            "m_RootBone",
            "m_AABB",
            "m_DirtyAABB"
        };

        /// <summary>
        /// Resolves the active <see cref="TypeTree"/> for <paramref name="reader"/>, lazily attaching
        /// any project-learned TypeTree matching <c>(classID, m_OldTypeHash)</c> when the serialized
        /// file had embedded TypeTrees stripped.
        /// </summary>
        public static TypeTree? ResolveTypeTree(ObjectReader reader)
        {
            var st = reader.serializedType;
            if (st == null)
            {
                return null;
            }

            var existing = st.m_Type;
            if (existing?.m_Nodes is { Count: > 0 })
            {
                return existing;
            }

            if (st.HasEmbeddedTypeTree || reader.assetsFile?.IsTypeTreeEnabled == true)
            {
                return null;
            }

            if (st.m_OldTypeHash is { Length: 16 } hash
                && reader.assetsFile?.assetsManager?.TypeTreeStore is { LearnedTypeTreeCount: > 0 } store
                && store.TryGetLearnedTypeTree(st.classID, hash, TypeTreeSchemaContext.FromSerializedFile(reader.assetsFile), out var learned))
            {
                Interlocked.CompareExchange(ref st.m_Type, learned, null);
                return st.m_Type ?? learned;
            }

            return null;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int[] GetNextSiblingTable(List<TypeTreeNode> nodes) => TypeTreeHelper.GetNextSiblingTable(nodes);

        /// <summary>
        /// Unwraps a Unity <c>OffsetPtr</c> wrapper node (single child <c>data</c>) so callers inspect
        /// or iterate the pointed-to struct's real fields regardless of whether the TypeTree wraps it.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int UnwrapOffsetPtr(List<TypeTreeNode> nodes, int[] nextSibling, int index)
        {
            if (index < 0 || index >= nodes.Count)
            {
                return index;
            }

            if (nodes[index].m_Type == "OffsetPtr")
            {
                int child = index + 1;
                int end = nextSibling[index];
                if (child < end && nextSibling[child] == end)
                {
                    return child;
                }
            }

            return index;
        }

        public static int FindDirectChild(List<TypeTreeNode> nodes, int[] nextSibling, int parentIndex, string fieldName)
        {
            if (parentIndex < 0 || parentIndex >= nodes.Count)
            {
                return -1;
            }

            int end = nextSibling[parentIndex];
            for (int i = parentIndex + 1; i < end; i = nextSibling[i])
            {
                if (string.Equals(nodes[i].m_Name, fieldName, StringComparison.Ordinal))
                {
                    return i;
                }
            }

            return -1;
        }

        public static bool HasDirectChild(List<TypeTreeNode> nodes, int[] nextSibling, int parentIndex, string fieldName) =>
            FindDirectChild(nodes, nextSibling, parentIndex, fieldName) >= 0;

        public static int GetDirectChildOrder(List<TypeTreeNode> nodes, int[] nextSibling, int parentIndex, string firstFieldName, string secondFieldName)
        {
            int first = FindDirectChild(nodes, nextSibling, parentIndex, firstFieldName);
            int second = FindDirectChild(nodes, nextSibling, parentIndex, secondFieldName);
            if (first < 0 || second < 0)
            {
                return 0;
            }

            return first.CompareTo(second);
        }

        public static bool HasUnknownDirectChild(List<TypeTreeNode> nodes, int[] nextSibling, int parentIndex, HashSet<string> knownNames)
        {
            if (parentIndex < 0 || parentIndex >= nodes.Count)
            {
                return false;
            }

            int end = nextSibling[parentIndex];
            for (int i = parentIndex + 1; i < end; i = nextSibling[i])
            {
                var name = nodes[i].m_Name;
                if (!string.IsNullOrEmpty(name) && !knownNames.Contains(name))
                {
                    return true;
                }
            }

            return false;
        }

        public static bool TryGetArrayElementNode(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            int fieldIndex,
            out int arrayNodeIndex,
            out int elementNodeIndex)
        {
            arrayNodeIndex = -1;
            elementNodeIndex = -1;
            if (fieldIndex < 0 || fieldIndex >= nodes.Count)
            {
                return false;
            }

            int fieldEnd = nextSibling[fieldIndex];
            int firstChild = fieldIndex + 1;
            if (firstChild >= fieldEnd)
            {
                return false;
            }

            int containerIdx = fieldIndex;
            if (nodes[firstChild].m_Type == "Array")
            {
                containerIdx = firstChild;
                arrayNodeIndex = firstChild;
            }
            else if (nodes[fieldIndex].m_Type is "Array" or "TypelessData")
            {
                containerIdx = fieldIndex;
                arrayNodeIndex = fieldIndex;
            }
            else
            {
                return false;
            }

            int containerEnd = nextSibling[containerIdx];
            int sizeIdx = containerIdx + 1;
            if (sizeIdx >= containerEnd)
            {
                return false;
            }

            int dataIdx = nextSibling[sizeIdx];
            if (dataIdx >= containerEnd)
            {
                return false;
            }

            elementNodeIndex = dataIdx;
            return true;
        }

        #region Cached Layout Probes

        public static bool HasCustomAssetBundleLayout(TypeTree? typeTree)
        {
            if (typeTree?.m_Nodes is not { Count: > 1 } nodes)
            {
                return false;
            }

            var cache = ProbeCache.GetOrCreateValue(nodes);
            int state = Volatile.Read(ref cache.AssetBundleState);
            if (state != 0)
            {
                return state == 2;
            }

            bool isCustom = ComputeHasCustomAssetBundleLayout(nodes);
            Volatile.Write(ref cache.AssetBundleState, isCustom ? 2 : 1);
            return isCustom;
        }

        private static bool ComputeHasCustomAssetBundleLayout(List<TypeTreeNode> nodes)
        {
            var nextSibling = GetNextSiblingTable(nodes);
            if (HasUnknownDirectChild(nodes, nextSibling, 0, StandardAssetBundleFields))
            {
                return true;
            }

            int preloadIdx = FindDirectChild(nodes, nextSibling, 0, "m_PreloadTable");
            int containerIdx = FindDirectChild(nodes, nextSibling, 0, "m_Container");
            int pathFlagsIdx = FindDirectChild(nodes, nextSibling, 0, "m_PathFlags");

            if (pathFlagsIdx >= 0 && ((preloadIdx >= 0 && pathFlagsIdx < preloadIdx) || (containerIdx >= 0 && pathFlagsIdx < containerIdx)))
            {
                return true;
            }

            // Verify standard prefix order: m_Name -> m_PreloadTable -> m_Container
            int nameIdx = FindDirectChild(nodes, nextSibling, 0, "m_Name");
            if (nameIdx >= 0 && preloadIdx >= 0 && nextSibling[nameIdx] != preloadIdx)
            {
                return true;
            }

            if (preloadIdx >= 0 && containerIdx >= 0 && nextSibling[preloadIdx] != containerIdx)
            {
                return true;
            }

            // Check AssetInfo layout inside m_Container or m_MainAsset
            int mainAssetIdx = FindDirectChild(nodes, nextSibling, 0, "m_MainAsset");
            if (mainAssetIdx >= 0 && HasUnknownDirectChild(nodes, nextSibling, mainAssetIdx, StandardAssetInfoFields))
            {
                return true;
            }

            if (containerIdx >= 0 && TryGetArrayElementNode(nodes, nextSibling, containerIdx, out _, out int pairIdx))
            {
                int secondIdx = FindDirectChild(nodes, nextSibling, pairIdx, "second");
                if (secondIdx >= 0 && HasUnknownDirectChild(nodes, nextSibling, secondIdx, StandardAssetInfoFields))
                {
                    return true;
                }
            }

            return false;
        }

        public static bool HasCustomMeshLayout(TypeTree? typeTree)
        {
            if (typeTree?.m_Nodes is not { Count: > 1 } nodes)
            {
                return false;
            }

            var cache = ProbeCache.GetOrCreateValue(nodes);
            int state = Volatile.Read(ref cache.MeshState);
            if (state != 0)
            {
                return state == 2;
            }

            bool isCustom = ComputeHasCustomMeshLayout(nodes);
            Volatile.Write(ref cache.MeshState, isCustom ? 2 : 1);
            return isCustom;
        }

        private static bool ComputeHasCustomMeshLayout(List<TypeTreeNode> nodes)
        {
            var nextSibling = GetNextSiblingTable(nodes);
            if (HasUnknownDirectChild(nodes, nextSibling, 0, StandardMeshFields))
            {
                return true;
            }

            int subMeshesIdx = FindDirectChild(nodes, nextSibling, 0, "m_SubMeshes");
            if (subMeshesIdx >= 0 && TryGetArrayElementNode(nodes, nextSibling, subMeshesIdx, out _, out int subMeshElem))
            {
                if (HasUnknownDirectChild(nodes, nextSibling, subMeshElem, StandardSubMeshFields))
                {
                    return true;
                }
            }

            int vertexDataIdx = FindDirectChild(nodes, nextSibling, 0, "m_VertexData");
            if (vertexDataIdx >= 0)
            {
                if (HasUnknownDirectChild(nodes, nextSibling, vertexDataIdx, StandardVertexDataFields))
                {
                    return true;
                }

                int channelsIdx = FindDirectChild(nodes, nextSibling, vertexDataIdx, "m_Channels");
                if (channelsIdx >= 0 && TryGetArrayElementNode(nodes, nextSibling, channelsIdx, out _, out int chElem))
                {
                    if (HasUnknownDirectChild(nodes, nextSibling, chElem, StandardChannelInfoFields))
                    {
                        return true;
                    }
                }
            }

            int streamDataIdx = FindDirectChild(nodes, nextSibling, 0, "m_StreamData");
            if (streamDataIdx >= 0 && HasUnknownDirectChild(nodes, nextSibling, streamDataIdx, StandardStreamingInfoFields))
            {
                return true;
            }

            return false;
        }

        public static bool HasCustomShaderLayout(TypeTree? typeTree)
        {
            if (typeTree?.m_Nodes is not { Count: > 1 } nodes)
            {
                return false;
            }

            var cache = ProbeCache.GetOrCreateValue(nodes);
            int state = Volatile.Read(ref cache.ShaderState);
            if (state != 0)
            {
                return state == 2;
            }

            bool isCustom = ComputeHasCustomShaderLayout(nodes);
            Volatile.Write(ref cache.ShaderState, isCustom ? 2 : 1);
            return isCustom;
        }

        private static bool ComputeHasCustomShaderLayout(List<TypeTreeNode> nodes)
        {
            var nextSibling = GetNextSiblingTable(nodes);
            if (HasUnknownDirectChild(nodes, nextSibling, 0, StandardShaderFields))
            {
                return true;
            }

            int parsedFormIdx = FindDirectChild(nodes, nextSibling, 0, "m_ParsedForm");
            if (parsedFormIdx < 0)
            {
                return false;
            }

            if (HasUnknownDirectChild(nodes, nextSibling, parsedFormIdx, StandardSerializedShaderFields))
            {
                return true;
            }

            int subShadersIdx = FindDirectChild(nodes, nextSibling, parsedFormIdx, "m_SubShaders");
            if (subShadersIdx >= 0 && TryGetArrayElementNode(nodes, nextSibling, subShadersIdx, out _, out int subShaderElem))
            {
                if (HasUnknownDirectChild(nodes, nextSibling, subShaderElem, StandardSerializedSubShaderFields))
                {
                    return true;
                }

                int passesIdx = FindDirectChild(nodes, nextSibling, subShaderElem, "m_Passes");
                if (passesIdx >= 0 && TryGetArrayElementNode(nodes, nextSibling, passesIdx, out _, out int passElem))
                {
                    if (HasUnknownDirectChild(nodes, nextSibling, passElem, StandardSerializedPassFields))
                    {
                        return true;
                    }

                    int stateIdx = FindDirectChild(nodes, nextSibling, passElem, "m_State");
                    if (stateIdx >= 0 && HasUnknownDirectChild(nodes, nextSibling, stateIdx, StandardSerializedShaderStateFields))
                    {
                        return true;
                    }

                    int progVertexIdx = FindDirectChild(nodes, nextSibling, passElem, "progVertex");
                    if (progVertexIdx >= 0 && HasCustomSerializedProgram(nodes, nextSibling, progVertexIdx))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool HasCustomSerializedProgram(List<TypeTreeNode> nodes, int[] nextSibling, int programIndex)
        {
            if (HasUnknownDirectChild(nodes, nextSibling, programIndex, StandardSerializedProgramFields))
            {
                return true;
            }

            int commonParamsIdx = FindDirectChild(nodes, nextSibling, programIndex, "m_CommonParameters");
            if (commonParamsIdx >= 0 && HasUnknownDirectChild(nodes, nextSibling, commonParamsIdx, StandardSerializedProgramParametersFields))
            {
                return true;
            }

            int subProgsIdx = FindDirectChild(nodes, nextSibling, programIndex, "m_SubPrograms");
            if (subProgsIdx >= 0 && TryGetArrayElementNode(nodes, nextSibling, subProgsIdx, out _, out int subProgElem))
            {
                if (HasUnknownDirectChild(nodes, nextSibling, subProgElem, StandardSerializedSubProgramFields))
                {
                    return true;
                }

                int paramsIdx = FindDirectChild(nodes, nextSibling, subProgElem, "m_Parameters");
                if (paramsIdx >= 0 && HasUnknownDirectChild(nodes, nextSibling, paramsIdx, StandardSerializedProgramParametersFields))
                {
                    return true;
                }
            }

            return false;
        }

        public static bool HasCustomAnimationClipLayout(TypeTree? typeTree)
        {
            if (typeTree?.m_Nodes is not { Count: > 1 } nodes)
            {
                return false;
            }

            var cache = ProbeCache.GetOrCreateValue(nodes);
            int state = Volatile.Read(ref cache.AnimationClipState);
            if (state != 0)
            {
                return state == 2;
            }

            bool isCustom = ComputeHasCustomAnimationClipLayout(nodes);
            Volatile.Write(ref cache.AnimationClipState, isCustom ? 2 : 1);
            return isCustom;
        }

        private static bool ComputeHasCustomAnimationClipLayout(List<TypeTreeNode> nodes)
        {
            var nextSibling = GetNextSiblingTable(nodes);
            if (HasUnknownDirectChild(nodes, nextSibling, 0, StandardAnimationClipFields))
            {
                return true;
            }

            int muscleIdx = FindDirectChild(nodes, nextSibling, 0, "m_MuscleClip");
            if (muscleIdx >= 0)
            {
                muscleIdx = UnwrapOffsetPtr(nodes, nextSibling, muscleIdx);
                if (HasUnknownDirectChild(nodes, nextSibling, muscleIdx, StandardClipMuscleConstantFields))
                {
                    return true;
                }

                int clipIdx = FindDirectChild(nodes, nextSibling, muscleIdx, "m_Clip");
                if (clipIdx >= 0)
                {
                    clipIdx = UnwrapOffsetPtr(nodes, nextSibling, clipIdx);
                    if (HasUnknownDirectChild(nodes, nextSibling, clipIdx, StandardClipFields))
                    {
                        return true;
                    }

                    int denseIdx = FindDirectChild(nodes, nextSibling, clipIdx, "m_DenseClip");
                    if (denseIdx >= 0 && HasUnknownDirectChild(nodes, nextSibling, UnwrapOffsetPtr(nodes, nextSibling, denseIdx), StandardDenseClipFields))
                    {
                        return true;
                    }
                }
            }

            int bindingsIdx = FindDirectChild(nodes, nextSibling, 0, "m_ClipBindingConstant");
            if (bindingsIdx >= 0)
            {
                int genericIdx = FindDirectChild(nodes, nextSibling, bindingsIdx, "genericBindings");
                if (genericIdx >= 0 && TryGetArrayElementNode(nodes, nextSibling, genericIdx, out _, out int gbElem))
                {
                    if (HasUnknownDirectChild(nodes, nextSibling, gbElem, StandardGenericBindingFields))
                    {
                        return true;
                    }
                }
            }

            int eventsIdx = FindDirectChild(nodes, nextSibling, 0, "m_Events");
            if (eventsIdx >= 0 && TryGetArrayElementNode(nodes, nextSibling, eventsIdx, out _, out int eventElem))
            {
                if (HasUnknownDirectChild(nodes, nextSibling, eventElem, StandardAnimationEventFields))
                {
                    return true;
                }
            }

            return false;
        }

        public static bool HasCustomAnimatorControllerLayout(TypeTree? typeTree)
        {
            if (typeTree?.m_Nodes is not { Count: > 1 } nodes)
            {
                return false;
            }

            var cache = ProbeCache.GetOrCreateValue(nodes);
            int state = Volatile.Read(ref cache.AnimatorControllerState);
            if (state != 0)
            {
                return state == 2;
            }

            bool isCustom = ComputeHasCustomAnimatorControllerLayout(nodes);
            Volatile.Write(ref cache.AnimatorControllerState, isCustom ? 2 : 1);
            return isCustom;
        }

        private static bool ComputeHasCustomAnimatorControllerLayout(List<TypeTreeNode> nodes)
        {
            var nextSibling = GetNextSiblingTable(nodes);
            if (HasUnknownDirectChild(nodes, nextSibling, 0, StandardAnimatorControllerFields))
            {
                return true;
            }

            int controllerIdx = FindDirectChild(nodes, nextSibling, 0, "m_Controller");
            if (controllerIdx < 0)
            {
                return false;
            }

            controllerIdx = UnwrapOffsetPtr(nodes, nextSibling, controllerIdx);
            if (HasUnknownDirectChild(nodes, nextSibling, controllerIdx, StandardControllerConstantFields))
            {
                return true;
            }

            int layersIdx = FindDirectChild(nodes, nextSibling, controllerIdx, "m_LayerArray");
            if (layersIdx >= 0 && TryGetArrayElementNode(nodes, nextSibling, layersIdx, out _, out int layerElem))
            {
                if (HasUnknownDirectChild(nodes, nextSibling, UnwrapOffsetPtr(nodes, nextSibling, layerElem), StandardLayerConstantFields))
                {
                    return true;
                }
            }

            int smArrayIdx = FindDirectChild(nodes, nextSibling, controllerIdx, "m_StateMachineArray");
            if (smArrayIdx >= 0 && TryGetArrayElementNode(nodes, nextSibling, smArrayIdx, out _, out int smElem))
            {
                smElem = UnwrapOffsetPtr(nodes, nextSibling, smElem);
                if (HasUnknownDirectChild(nodes, nextSibling, smElem, StandardStateMachineConstantFields))
                {
                    return true;
                }

                int statesIdx = FindDirectChild(nodes, nextSibling, smElem, "m_StateConstantArray");
                if (statesIdx >= 0 && TryGetArrayElementNode(nodes, nextSibling, statesIdx, out _, out int stateElem))
                {
                    stateElem = UnwrapOffsetPtr(nodes, nextSibling, stateElem);
                    if (HasUnknownDirectChild(nodes, nextSibling, stateElem, StandardStateConstantFields))
                    {
                        return true;
                    }

                    int transIdx = FindDirectChild(nodes, nextSibling, stateElem, "m_TransitionConstantArray");
                    if (transIdx >= 0 && TryGetArrayElementNode(nodes, nextSibling, transIdx, out _, out int transElem))
                    {
                        if (HasUnknownDirectChild(nodes, nextSibling, UnwrapOffsetPtr(nodes, nextSibling, transElem), StandardTransitionConstantFields))
                        {
                            return true;
                        }
                    }

                    int btArrIdx = FindDirectChild(nodes, nextSibling, stateElem, "m_BlendTreeConstantArray");
                    if (btArrIdx >= 0 && TryGetArrayElementNode(nodes, nextSibling, btArrIdx, out _, out int btElem))
                    {
                        btElem = UnwrapOffsetPtr(nodes, nextSibling, btElem);
                        int nodeArrIdx = FindDirectChild(nodes, nextSibling, btElem, "m_NodeArray");
                        if (nodeArrIdx >= 0 && TryGetArrayElementNode(nodes, nextSibling, nodeArrIdx, out _, out int btNodeElem))
                        {
                            btNodeElem = UnwrapOffsetPtr(nodes, nextSibling, btNodeElem);
                            if (HasUnknownDirectChild(nodes, nextSibling, btNodeElem, StandardBlendTreeNodeConstantFields))
                            {
                                return true;
                            }

                            int directIdx = FindDirectChild(nodes, nextSibling, btNodeElem, "m_BlendDirectData");
                            if (directIdx >= 0 && HasUnknownDirectChild(nodes, nextSibling, UnwrapOffsetPtr(nodes, nextSibling, directIdx), StandardBlendDirectDataConstantFields))
                            {
                                return true;
                            }
                        }
                    }
                }

                int anyTransIdx = FindDirectChild(nodes, nextSibling, smElem, "m_AnyStateTransitionConstantArray");
                if (anyTransIdx >= 0 && TryGetArrayElementNode(nodes, nextSibling, anyTransIdx, out _, out int anyTransElem))
                {
                    if (HasUnknownDirectChild(nodes, nextSibling, UnwrapOffsetPtr(nodes, nextSibling, anyTransElem), StandardTransitionConstantFields))
                    {
                        return true;
                    }
                }

                int selIdx = FindDirectChild(nodes, nextSibling, smElem, "m_SelectorStateConstantArray");
                if (selIdx >= 0 && TryGetArrayElementNode(nodes, nextSibling, selIdx, out _, out int selElem))
                {
                    selElem = UnwrapOffsetPtr(nodes, nextSibling, selElem);
                    int selTransIdx = FindDirectChild(nodes, nextSibling, selElem, "m_TransitionConstantArray");
                    if (selTransIdx >= 0 && TryGetArrayElementNode(nodes, nextSibling, selTransIdx, out _, out int selTransElem))
                    {
                        if (HasUnknownDirectChild(nodes, nextSibling, UnwrapOffsetPtr(nodes, nextSibling, selTransElem), StandardSelectorTransitionConstantFields))
                        {
                            return true;
                        }
                    }
                }
            }

            return false;
        }

        public static bool HasCustomRendererLayout(TypeTree? typeTree, bool isSkinnedMeshRenderer)
        {
            if (typeTree?.m_Nodes is not { Count: > 1 } nodes)
            {
                return false;
            }

            var cache = ProbeCache.GetOrCreateValue(nodes);
            int state = isSkinnedMeshRenderer
                ? Volatile.Read(ref cache.SkinnedMeshRendererState)
                : Volatile.Read(ref cache.RendererState);
            if (state != 0)
            {
                return state == 2;
            }

            var nextSibling = GetNextSiblingTable(nodes);
            var allowed = isSkinnedMeshRenderer ? StandardSkinnedMeshRendererFields : StandardRendererFields;
            bool isCustom = HasUnknownDirectChild(nodes, nextSibling, 0, allowed);

            if (isSkinnedMeshRenderer)
            {
                Volatile.Write(ref cache.SkinnedMeshRendererState, isCustom ? 2 : 1);
            }
            else
            {
                Volatile.Write(ref cache.RendererState, isCustom ? 2 : 1);
            }

            return isCustom;
        }

        #endregion

        #region Streaming TypeTree Primitives & Containers

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool ShouldAlign(TypeTreeNode node) => (node.m_MetaFlag & 0x4000) != 0;

        public static void SkipNode(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth = 0)
        {
            TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref index, depth);
        }

        public static string ReadString(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth = 0)
        {
            if (TypeTreeHelper.TryReadString(nodes, nextSibling, reader, ref index, out string value, depth))
            {
                return value;
            }

            SkipNode(nodes, nextSibling, reader, ref index, depth);
            return string.Empty;
        }

        public static bool ReadBoolean(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth = 0)
        {
            if (TypeTreeHelper.TryReadBoolean(nodes, nextSibling, reader, ref index, out bool value, depth))
            {
                return value;
            }

            SkipNode(nodes, nextSibling, reader, ref index, depth);
            return false;
        }

        public static byte ReadByte(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth = 0)
        {
            var node = nodes[index];
            bool align = ShouldAlign(node);
            byte val;
            switch (node.m_Type)
            {
                case "UInt8":
                case "char":
                case "bool":
                    val = reader.ReadByte();
                    break;
                case "SInt8":
                    val = unchecked((byte)reader.ReadSByte());
                    break;
                case "int":
                case "SInt32":
                case "UInt32":
                case "unsigned int":
                    val = unchecked((byte)reader.ReadInt32());
                    break;
                case "short":
                case "SInt16":
                case "UInt16":
                case "unsigned short":
                    val = unchecked((byte)reader.ReadInt16());
                    break;
                default:
                    SkipNode(nodes, nextSibling, reader, ref index, depth);
                    return 0;
            }

            if (align) reader.AlignStream();
            index = nextSibling[index] - 1;
            return val;
        }

        public static sbyte ReadSByte(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth = 0)
        {
            var node = nodes[index];
            bool align = ShouldAlign(node);
            sbyte val;
            switch (node.m_Type)
            {
                case "SInt8":
                    val = reader.ReadSByte();
                    break;
                case "UInt8":
                case "char":
                case "bool":
                    val = unchecked((sbyte)reader.ReadByte());
                    break;
                case "int":
                case "SInt32":
                case "UInt32":
                case "unsigned int":
                    val = unchecked((sbyte)reader.ReadInt32());
                    break;
                default:
                    SkipNode(nodes, nextSibling, reader, ref index, depth);
                    return 0;
            }

            if (align) reader.AlignStream();
            index = nextSibling[index] - 1;
            return val;
        }

        public static short ReadInt16(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth = 0)
        {
            var node = nodes[index];
            bool align = ShouldAlign(node);
            short val;
            switch (node.m_Type)
            {
                case "short":
                case "SInt16":
                    val = reader.ReadInt16();
                    break;
                case "UInt16":
                case "unsigned short":
                    val = unchecked((short)reader.ReadUInt16());
                    break;
                case "int":
                case "SInt32":
                case "UInt32":
                case "unsigned int":
                    val = unchecked((short)reader.ReadInt32());
                    break;
                default:
                    SkipNode(nodes, nextSibling, reader, ref index, depth);
                    return 0;
            }

            if (align) reader.AlignStream();
            index = nextSibling[index] - 1;
            return val;
        }

        public static ushort ReadUInt16(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth = 0)
        {
            var node = nodes[index];
            bool align = ShouldAlign(node);
            ushort val;
            switch (node.m_Type)
            {
                case "UInt16":
                case "unsigned short":
                    val = reader.ReadUInt16();
                    break;
                case "short":
                case "SInt16":
                    val = unchecked((ushort)reader.ReadInt16());
                    break;
                case "int":
                case "SInt32":
                case "UInt32":
                case "unsigned int":
                    val = unchecked((ushort)reader.ReadUInt32());
                    break;
                default:
                    SkipNode(nodes, nextSibling, reader, ref index, depth);
                    return 0;
            }

            if (align) reader.AlignStream();
            index = nextSibling[index] - 1;
            return val;
        }

        public static int ReadInt32(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth = 0)
        {
            if (TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref index, out int value, depth))
            {
                return value;
            }

            SkipNode(nodes, nextSibling, reader, ref index, depth);
            return 0;
        }

        public static uint ReadUInt32(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth = 0)
        {
            var node = nodes[index];
            bool align = ShouldAlign(node);
            uint val;
            switch (node.m_Type)
            {
                case "UInt32":
                case "unsigned int":
                case "Type*":
                    val = reader.ReadUInt32();
                    break;
                case "int":
                case "SInt32":
                    val = unchecked((uint)reader.ReadInt32());
                    break;
                case "UInt16":
                case "unsigned short":
                    val = reader.ReadUInt16();
                    break;
                case "SInt16":
                case "short":
                    val = unchecked((uint)reader.ReadInt16());
                    break;
                case "UInt8":
                case "char":
                    val = reader.ReadByte();
                    break;
                case "SInt8":
                    val = unchecked((uint)reader.ReadSByte());
                    break;
                default:
                    if (TypeTreeHelper.TryReadUInt32(nodes, nextSibling, reader, ref index, out uint fallback, depth))
                    {
                        return fallback;
                    }
                    SkipNode(nodes, nextSibling, reader, ref index, depth);
                    return 0;
            }

            if (align) reader.AlignStream();
            index = nextSibling[index] - 1;
            return val;
        }

        public static long ReadInt64(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth = 0)
        {
            if (TypeTreeHelper.TryReadInt64(nodes, nextSibling, reader, ref index, out long value, depth))
            {
                return value;
            }

            SkipNode(nodes, nextSibling, reader, ref index, depth);
            return 0;
        }

        public static ulong ReadUInt64(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth = 0)
        {
            var node = nodes[index];
            bool align = ShouldAlign(node);
            ulong val;
            switch (node.m_Type)
            {
                case "UInt64":
                case "unsigned long long":
                case "FileSize":
                    val = reader.ReadUInt64();
                    break;
                case "SInt64":
                case "long long":
                    val = unchecked((ulong)reader.ReadInt64());
                    break;
                case "UInt32":
                case "unsigned int":
                case "Type*":
                    val = reader.ReadUInt32();
                    break;
                case "int":
                case "SInt32":
                    val = unchecked((ulong)reader.ReadInt32());
                    break;
                default:
                    SkipNode(nodes, nextSibling, reader, ref index, depth);
                    return 0;
            }

            if (align) reader.AlignStream();
            index = nextSibling[index] - 1;
            return val;
        }

        public static float ReadSingle(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth = 0)
        {
            if (TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref index, out float value, depth))
            {
                return value;
            }

            SkipNode(nodes, nextSibling, reader, ref index, depth);
            return 0f;
        }

        public static PPtr<T> ReadPPtr<T>(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            SerializedFile assetsFile,
            int depth = 0) where T : Object
        {
            bool outerAlign = ShouldAlign(nodes[index]);
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            int fileId = 0;
            long pathId = 0;
            for (int i = childStart; i < childEnd; i++)
            {
                var child = nodes[i];
                if (child.m_Name == "m_FileID")
                {
                    fileId = ReadInt32(nodes, nextSibling, reader, ref i, depth + 1);
                }
                else if (child.m_Name == "m_PathID")
                {
                    pathId = ReadInt64(nodes, nextSibling, reader, ref i, depth + 1);
                }
                else
                {
                    SkipNode(nodes, nextSibling, reader, ref i, depth + 1);
                }
            }

            if (outerAlign) reader.AlignStream();
            return new PPtr<T>(fileId, pathId, assetsFile);
        }

        public static T[] ReadArray<T>(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            Func<int, T> readElement,
            int minElementBytes = 1,
            int depth = 0)
        {
            bool outerAlign = ShouldAlign(nodes[index]);
            if (!TryGetArrayElementNode(nodes, nextSibling, index, out int arrayIdx, out int elemIdx))
            {
                SkipNode(nodes, nextSibling, reader, ref index, depth);
                return Array.Empty<T>();
            }

            bool arrayAlign = ShouldAlign(nodes[arrayIdx]);
            int end = nextSibling[index];
            index = end - 1;

            int count = reader.ReadInt32();
            reader.CheckArrayLength(count, minElementBytes);
            if (count == 0)
            {
                if (arrayAlign || outerAlign) reader.AlignStream();
                return Array.Empty<T>();
            }

            var result = new T[count];
            for (int i = 0; i < count; i++)
            {
                result[i] = readElement(elemIdx);
            }

            if (arrayAlign || outerAlign) reader.AlignStream();
            return result;
        }

        public static T[][] ReadNestedArray<T>(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            Func<int, T> readLeafElement,
            int minLeafBytes = 1,
            int depth = 0)
        {
            return ReadArray(
                nodes,
                nextSibling,
                reader,
                ref index,
                outerElemIdx =>
                {
                    int idx = outerElemIdx;
                    return ReadArray(nodes, nextSibling, reader, ref idx, readLeafElement, minLeafBytes, depth + 1);
                },
                minElementBytes: 4,
                depth: depth);
        }

        public static PPtr<T>[] ReadPPtrArray<T>(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            SerializedFile assetsFile,
            int depth = 0) where T : Object
        {
            return ReadArray(
                nodes,
                nextSibling,
                reader,
                ref index,
                elemIdx =>
                {
                    int idx = elemIdx;
                    return ReadPPtr<T>(nodes, nextSibling, reader, ref idx, assetsFile, depth + 1);
                },
                minElementBytes: 8,
                depth: depth);
        }

        public static string[] ReadStringArray(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth = 0)
        {
            return ReadArray(
                nodes,
                nextSibling,
                reader,
                ref index,
                elemIdx =>
                {
                    int idx = elemIdx;
                    return ReadString(nodes, nextSibling, reader, ref idx, depth + 1);
                },
                minElementBytes: 4,
                depth: depth);
        }

        public static byte[] ReadByteArray(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth = 0)
        {
            bool outerAlign = ShouldAlign(nodes[index]);
            if (nodes[index].m_Type == "TypelessData")
            {
                int end = nextSibling[index];
                index = end - 1;
                int count = reader.ReadInt32();
                reader.CheckArrayLength(count);
                byte[] data = count > 0 ? reader.ReadBytes(count) : Array.Empty<byte>();
                if (outerAlign) reader.AlignStream();
                return data;
            }

            if (!TryGetArrayElementNode(nodes, nextSibling, index, out int arrayIdx, out int elemIdx))
            {
                SkipNode(nodes, nextSibling, reader, ref index, depth);
                return Array.Empty<byte>();
            }

            bool arrayAlign = ShouldAlign(nodes[arrayIdx]);
            bool elemAlign = ShouldAlign(nodes[elemIdx]);
            int fieldEnd = nextSibling[index];
            index = fieldEnd - 1;

            int len = reader.ReadInt32();
            reader.CheckArrayLength(len);
            if (len == 0)
            {
                if (arrayAlign || outerAlign) reader.AlignStream();
                return Array.Empty<byte>();
            }

            byte[] result;
            if (!elemAlign && nodes[elemIdx].m_Type is "UInt8" or "SInt8" or "char" or "bool")
            {
                result = reader.ReadBytes(len);
            }
            else
            {
                result = new byte[len];
                for (int i = 0; i < len; i++)
                {
                    int idx = elemIdx;
                    result[i] = ReadByte(nodes, nextSibling, reader, ref idx, depth + 1);
                }
            }

            if (arrayAlign || outerAlign) reader.AlignStream();
            return result;
        }

        public static bool[] ReadBooleanArray(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth = 0)
        {
            bool outerAlign = ShouldAlign(nodes[index]);
            if (!TryGetArrayElementNode(nodes, nextSibling, index, out int arrayIdx, out int elemIdx))
            {
                SkipNode(nodes, nextSibling, reader, ref index, depth);
                return Array.Empty<bool>();
            }

            bool arrayAlign = ShouldAlign(nodes[arrayIdx]);
            bool elemAlign = ShouldAlign(nodes[elemIdx]);
            index = nextSibling[index] - 1;

            int count = reader.ReadInt32();
            reader.CheckArrayLength(count);
            if (count == 0)
            {
                if (arrayAlign || outerAlign) reader.AlignStream();
                return Array.Empty<bool>();
            }

            bool[] result;
            if (!elemAlign && nodes[elemIdx].m_Type == "bool")
            {
                result = reader.ReadBooleanArray(count);
            }
            else
            {
                result = new bool[count];
                for (int i = 0; i < count; i++)
                {
                    int idx = elemIdx;
                    result[i] = ReadBoolean(nodes, nextSibling, reader, ref idx, depth + 1);
                }
            }

            if (arrayAlign || outerAlign) reader.AlignStream();
            return result;
        }

        public static ushort[] ReadUInt16Array(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth = 0)
        {
            bool outerAlign = ShouldAlign(nodes[index]);
            if (!TryGetArrayElementNode(nodes, nextSibling, index, out int arrayIdx, out int elemIdx))
            {
                SkipNode(nodes, nextSibling, reader, ref index, depth);
                return Array.Empty<ushort>();
            }

            bool arrayAlign = ShouldAlign(nodes[arrayIdx]);
            bool elemAlign = ShouldAlign(nodes[elemIdx]);
            index = nextSibling[index] - 1;

            int count = reader.ReadInt32();
            reader.CheckArrayLength(count, 2);
            if (count == 0)
            {
                if (arrayAlign || outerAlign) reader.AlignStream();
                return Array.Empty<ushort>();
            }

            ushort[] result;
            if (!elemAlign && nodes[elemIdx].m_Type is "UInt16" or "unsigned short" or "SInt16" or "short")
            {
                result = reader.ReadUInt16Array(count);
            }
            else
            {
                result = new ushort[count];
                for (int i = 0; i < count; i++)
                {
                    int idx = elemIdx;
                    result[i] = ReadUInt16(nodes, nextSibling, reader, ref idx, depth + 1);
                }
            }

            if (arrayAlign || outerAlign) reader.AlignStream();
            return result;
        }

        public static int[] ReadInt32Array(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth = 0)
        {
            bool outerAlign = ShouldAlign(nodes[index]);
            if (!TryGetArrayElementNode(nodes, nextSibling, index, out int arrayIdx, out int elemIdx))
            {
                SkipNode(nodes, nextSibling, reader, ref index, depth);
                return Array.Empty<int>();
            }

            bool arrayAlign = ShouldAlign(nodes[arrayIdx]);
            index = nextSibling[index] - 1;

            int count = reader.ReadInt32();
            reader.CheckArrayLength(count, 4);
            int[] result = count > 0 ? reader.ReadInt32Array(count) : Array.Empty<int>();
            if (arrayAlign || outerAlign) reader.AlignStream();
            return result;
        }

        public static uint[] ReadUInt32Array(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth = 0)
        {
            bool outerAlign = ShouldAlign(nodes[index]);
            if (!TryGetArrayElementNode(nodes, nextSibling, index, out int arrayIdx, out int elemIdx))
            {
                SkipNode(nodes, nextSibling, reader, ref index, depth);
                return Array.Empty<uint>();
            }

            bool arrayAlign = ShouldAlign(nodes[arrayIdx]);
            index = nextSibling[index] - 1;

            int count = reader.ReadInt32();
            reader.CheckArrayLength(count, 4);
            uint[] result = count > 0 ? reader.ReadUInt32Array(count) : Array.Empty<uint>();
            if (arrayAlign || outerAlign) reader.AlignStream();
            return result;
        }

        public static uint[][] ReadUInt32ArrayArray(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth = 0)
        {
            return ReadArray(
                nodes,
                nextSibling,
                reader,
                ref index,
                elemIdx =>
                {
                    int idx = elemIdx;
                    return ReadUInt32Array(nodes, nextSibling, reader, ref idx, depth + 1);
                },
                minElementBytes: 4,
                depth: depth);
        }

        public static float[] ReadSingleArray(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth = 0)
        {
            bool outerAlign = ShouldAlign(nodes[index]);
            if (!TryGetArrayElementNode(nodes, nextSibling, index, out int arrayIdx, out _))
            {
                SkipNode(nodes, nextSibling, reader, ref index, depth);
                return Array.Empty<float>();
            }

            bool arrayAlign = ShouldAlign(nodes[arrayIdx]);
            index = nextSibling[index] - 1;

            int count = reader.ReadInt32();
            reader.CheckArrayLength(count, 4);
            float[] result = count > 0 ? reader.ReadSingleArray(count) : Array.Empty<float>();
            if (arrayAlign || outerAlign) reader.AlignStream();
            return result;
        }

        public static Vector2 ReadVector2(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth = 0)
        {
            bool outerAlign = ShouldAlign(nodes[index]);
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            float x = 0f, y = 0f;
            for (int i = childStart; i < childEnd; i++)
            {
                switch (nodes[i].m_Name)
                {
                    case "x": x = ReadSingle(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "y": y = ReadSingle(nodes, nextSibling, reader, ref i, depth + 1); break;
                    default: SkipNode(nodes, nextSibling, reader, ref i, depth + 1); break;
                }
            }

            if (outerAlign) reader.AlignStream();
            return new Vector2(x, y);
        }

        public static Vector3 ReadVector3(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth = 0)
        {
            bool outerAlign = ShouldAlign(nodes[index]);
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            float x = 0f, y = 0f, z = 0f;
            for (int i = childStart; i < childEnd; i++)
            {
                switch (nodes[i].m_Name)
                {
                    case "x": x = ReadSingle(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "y": y = ReadSingle(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "z": z = ReadSingle(nodes, nextSibling, reader, ref i, depth + 1); break;
                    default: SkipNode(nodes, nextSibling, reader, ref i, depth + 1); break;
                }
            }

            if (outerAlign) reader.AlignStream();
            return new Vector3(x, y, z);
        }

        public static Vector4 ReadVector4(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth = 0)
        {
            bool outerAlign = ShouldAlign(nodes[index]);
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            float x = 0f, y = 0f, z = 0f, w = 0f;
            for (int i = childStart; i < childEnd; i++)
            {
                switch (nodes[i].m_Name)
                {
                    case "x": x = ReadSingle(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "y": y = ReadSingle(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "z": z = ReadSingle(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "w": w = ReadSingle(nodes, nextSibling, reader, ref i, depth + 1); break;
                    default: SkipNode(nodes, nextSibling, reader, ref i, depth + 1); break;
                }
            }

            if (outerAlign) reader.AlignStream();
            return new Vector4(x, y, z, w);
        }

        public static Quaternion ReadQuaternion(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth = 0)
        {
            var v = ReadVector4(nodes, nextSibling, reader, ref index, depth);
            return new Quaternion(v.X, v.Y, v.Z, v.W);
        }

        public static Matrix4x4 ReadMatrix4x4(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth = 0)
        {
            bool outerAlign = ShouldAlign(nodes[index]);
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            var values = new float[16];
            int k = 0;
            for (int i = childStart; i < childEnd; i++)
            {
                if (k < 16 && nodes[i].m_Type == "float")
                {
                    values[k++] = ReadSingle(nodes, nextSibling, reader, ref i, depth + 1);
                }
                else
                {
                    SkipNode(nodes, nextSibling, reader, ref i, depth + 1);
                }
            }

            if (outerAlign) reader.AlignStream();
            return new Matrix4x4(values);
        }

        public static Matrix4x4[] ReadMatrix4x4Array(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth = 0)
        {
            return ReadArray(
                nodes,
                nextSibling,
                reader,
                ref index,
                elemIdx =>
                {
                    int idx = elemIdx;
                    return ReadMatrix4x4(nodes, nextSibling, reader, ref idx, depth + 1);
                },
                minElementBytes: 64,
                depth: depth);
        }

        public static Vector2[] ReadVector2Array(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth = 0)
        {
            return ReadArray(
                nodes,
                nextSibling,
                reader,
                ref index,
                elemIdx =>
                {
                    int idx = elemIdx;
                    return ReadVector2(nodes, nextSibling, reader, ref idx, depth + 1);
                },
                minElementBytes: 8,
                depth: depth);
        }

        public static Vector3[] ReadVector3Array(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth = 0)
        {
            return ReadArray(
                nodes,
                nextSibling,
                reader,
                ref index,
                elemIdx =>
                {
                    int idx = elemIdx;
                    return ReadVector3(nodes, nextSibling, reader, ref idx, depth + 1);
                },
                minElementBytes: 12,
                depth: depth);
        }

        public static Vector4[] ReadVector4Array(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth = 0)
        {
            return ReadArray(
                nodes,
                nextSibling,
                reader,
                ref index,
                elemIdx =>
                {
                    int idx = elemIdx;
                    return ReadVector4(nodes, nextSibling, reader, ref idx, depth + 1);
                },
                minElementBytes: 16,
                depth: depth);
        }

        public static AABB ReadAABB(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth = 0)
        {
            bool outerAlign = ShouldAlign(nodes[index]);
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            Vector3 center = Vector3.Zero;
            Vector3 extent = Vector3.Zero;
            for (int i = childStart; i < childEnd; i++)
            {
                switch (nodes[i].m_Name)
                {
                    case "m_Center": center = ReadVector3(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "m_Extent": extent = ReadVector3(nodes, nextSibling, reader, ref i, depth + 1); break;
                    default: SkipNode(nodes, nextSibling, reader, ref i, depth + 1); break;
                }
            }

            if (outerAlign) reader.AlignStream();
            return new AABB { m_Center = center, m_Extent = extent };
        }

        public static MinMaxAABB ReadMinMaxAABB(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth = 0)
        {
            bool outerAlign = ShouldAlign(nodes[index]);
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            Vector3 min = Vector3.Zero;
            Vector3 max = Vector3.Zero;
            for (int i = childStart; i < childEnd; i++)
            {
                switch (nodes[i].m_Name)
                {
                    case "m_Min": min = ReadVector3(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "m_Max": max = ReadVector3(nodes, nextSibling, reader, ref i, depth + 1); break;
                    default: SkipNode(nodes, nextSibling, reader, ref i, depth + 1); break;
                }
            }

            if (outerAlign) reader.AlignStream();
            var aabb = (MinMaxAABB)RuntimeHelpers.GetUninitializedObject(typeof(MinMaxAABB));
            aabb.m_Min = min;
            aabb.m_Max = max;
            return aabb;
        }

        public static Hash128 ReadHash128(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth = 0)
        {
            bool outerAlign = ShouldAlign(nodes[index]);
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            var bytes = new byte[16];
            int k = 0;
            for (int i = childStart; i < childEnd; i++)
            {
                if (k < 16 && nodes[i].m_Type is "UInt8" or "SInt8" or "char")
                {
                    bytes[k++] = ReadByte(nodes, nextSibling, reader, ref i, depth + 1);
                }
                else
                {
                    SkipNode(nodes, nextSibling, reader, ref i, depth + 1);
                }
            }

            if (outerAlign) reader.AlignStream();
            var hash = (Hash128)RuntimeHelpers.GetUninitializedObject(typeof(Hash128));
            hash.bytes = bytes;
            return hash;
        }

        public static StreamingInfo ReadStreamingInfo(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth = 0)
        {
            bool outerAlign = ShouldAlign(nodes[index]);
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            long offset = 0;
            uint size = 0;
            string path = string.Empty;
            for (int i = childStart; i < childEnd; i++)
            {
                switch (nodes[i].m_Name)
                {
                    case "offset": offset = unchecked((long)ReadUInt64(nodes, nextSibling, reader, ref i, depth + 1)); break;
                    case "size": size = ReadUInt32(nodes, nextSibling, reader, ref i, depth + 1); break;
                    case "path": path = ReadString(nodes, nextSibling, reader, ref i, depth + 1); break;
                    default: SkipNode(nodes, nextSibling, reader, ref i, depth + 1); break;
                }
            }

            if (outerAlign) reader.AlignStream();
            return new StreamingInfo { offset = offset, size = size, path = path };
        }

        public static KeyValuePair<string, string>[] ReadStringPairArray(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            int depth = 0)
        {
            return ReadArray(
                nodes,
                nextSibling,
                reader,
                ref index,
                pairIdx =>
                {
                    bool pairAlign = ShouldAlign(nodes[pairIdx]);
                    int pStart = pairIdx + 1;
                    int pEnd = nextSibling[pairIdx];
                    string first = string.Empty;
                    string second = string.Empty;
                    for (int p = pStart; p < pEnd; p++)
                    {
                        switch (nodes[p].m_Name)
                        {
                            case "first": first = ReadString(nodes, nextSibling, reader, ref p, depth + 2); break;
                            case "second": second = ReadString(nodes, nextSibling, reader, ref p, depth + 2); break;
                            default: SkipNode(nodes, nextSibling, reader, ref p, depth + 2); break;
                        }
                    }
                    if (pairAlign) reader.AlignStream();
                    return new KeyValuePair<string, string>(first, second);
                },
                minElementBytes: 8,
                depth: depth);
        }

        public static KeyValuePair<string, int>[] ReadStringIntPairArray(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            int depth = 0)
        {
            return ReadArray(
                nodes,
                nextSibling,
                reader,
                ref index,
                pairIdx =>
                {
                    bool pairAlign = ShouldAlign(nodes[pairIdx]);
                    int pStart = pairIdx + 1;
                    int pEnd = nextSibling[pairIdx];
                    string first = string.Empty;
                    int second = 0;
                    for (int p = pStart; p < pEnd; p++)
                    {
                        switch (nodes[p].m_Name)
                        {
                            case "first": first = ReadString(nodes, nextSibling, reader, ref p, depth + 2); break;
                            case "second": second = ReadInt32(nodes, nextSibling, reader, ref p, depth + 2); break;
                            default: SkipNode(nodes, nextSibling, reader, ref p, depth + 2); break;
                        }
                    }
                    if (pairAlign) reader.AlignStream();
                    return new KeyValuePair<string, int>(first, second);
                },
                minElementBytes: 8,
                depth: depth);
        }

        public static KeyValuePair<uint, string>[] ReadUIntStringPairArray(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            int depth = 0)
        {
            return ReadArray(
                nodes,
                nextSibling,
                reader,
                ref index,
                pairIdx =>
                {
                    bool pairAlign = ShouldAlign(nodes[pairIdx]);
                    int pStart = pairIdx + 1;
                    int pEnd = nextSibling[pairIdx];
                    uint first = 0;
                    string second = string.Empty;
                    for (int p = pStart; p < pEnd; p++)
                    {
                        switch (nodes[p].m_Name)
                        {
                            case "first": first = ReadUInt32(nodes, nextSibling, reader, ref p, depth + 2); break;
                            case "second": second = ReadString(nodes, nextSibling, reader, ref p, depth + 2); break;
                            default: SkipNode(nodes, nextSibling, reader, ref p, depth + 2); break;
                        }
                    }
                    if (pairAlign) reader.AlignStream();
                    return new KeyValuePair<uint, string>(first, second);
                },
                minElementBytes: 8,
                depth: depth);
        }

        #endregion
    }
}
