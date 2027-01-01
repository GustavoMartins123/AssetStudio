#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.Vulkan;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private readonly record struct InstancedBufferBindingPlanKey(
            ShaderContentDigest BufferLayoutDigest,
            ShaderPreviewProgramKind StageKind,
            int UnusedVertexParamOffset,
            string UnusedVertexParamName,
            bool IsSrp,
            bool IsForwardBase,
            bool IsForwardAdd,
            bool AllowSoft,
            RenderPipelineKind PipelineKind,
            bool HasHeightFogVolumes,
            ShaderContentDigest DynamicContextDigest);

        private sealed class InstancedArrayPlanTemplate(
            int baseOffset,
            int elementStride,
            int maxInstances,
            bool fullyOverwritten,
            InstancedFieldSlot[] dynamicFields)
        {
            public int BaseOffset { get; } = baseOffset;
            public int ElementStride { get; } = elementStride;
            public int MaxInstances { get; } = maxInstances;
            public bool FullyOverwritten { get; } = fullyOverwritten;
            public InstancedFieldSlot[] DynamicFields { get; } = dynamicFields;

            public CompiledInstancedArrayPlan Instantiate() =>
                new(BaseOffset, ElementStride, MaxInstances, new byte[ElementStride], FullyOverwritten, DynamicFields);
        }

        private sealed class InstancedBufferBindingPlan(
            bool rejected,
            int alignedSize,
            int maxBatchInstances,
            bool vertexHasInstancedTransform,
            bool hasPerInstanceRenderingLayer,
            bool hasPerInstanceLightmapST,
            bool hasPerInstanceDynamicLightmapST,
            bool hasPerInstanceLightProbeSh,
            bool hasScalarRenderingLayer,
            bool hasScalarLightmapST,
            bool hasScalarDynamicLightmapST,
            bool hasScalarProbeSh,
            bool hasScalarProbesOcclusion,
            bool hasScalarUrpLightIndices,
            bool hasScalarBuiltInVertexLights,
            InstancedArrayPlanTemplate[]? dynamicArrayTemplates,
            InstancedArrayPlanTemplate[]? uniformArrayTemplates,
            PerDrawMatrixSlot[]? matrixSlots,
            PerDrawVectorSlot[]? vectorSlots,
            FramePatchSlot[]? framePatchSlots,
            ShaderPreviewBuffer? unifiedBindBuffer,
            DrawCallInstanceCountSlot? instanceCountSlot,
            int staticPrefixEnd,
            bool needsFrameRefresh,
            bool needsInverseWorld,
            bool needsModelView,
            bool needsItmv)
        {
            public static readonly InstancedBufferBindingPlan RejectedPlan = new(
                rejected: true, 0, int.MaxValue, false, false, false, false, false, false, false, false, false, false, false, false,
                null, null, null, null, null, null, null, 0, false, false, false, false);

            public bool Rejected { get; } = rejected;
            public int AlignedSize { get; } = alignedSize;
            public int MaxBatchInstances { get; } = maxBatchInstances;
            public bool VertexHasInstancedTransform { get; } = vertexHasInstancedTransform;
            public bool HasPerInstanceRenderingLayer { get; } = hasPerInstanceRenderingLayer;
            public bool HasPerInstanceLightmapST { get; } = hasPerInstanceLightmapST;
            public bool HasPerInstanceDynamicLightmapST { get; } = hasPerInstanceDynamicLightmapST;
            public bool HasPerInstanceLightProbeSh { get; } = hasPerInstanceLightProbeSh;
            public bool HasScalarRenderingLayer { get; } = hasScalarRenderingLayer;
            public bool HasScalarLightmapST { get; } = hasScalarLightmapST;
            public bool HasScalarDynamicLightmapST { get; } = hasScalarDynamicLightmapST;
            public bool HasScalarProbeSh { get; } = hasScalarProbeSh;
            public bool HasScalarProbesOcclusion { get; } = hasScalarProbesOcclusion;
            public bool HasScalarUrpLightIndices { get; } = hasScalarUrpLightIndices;
            public bool HasScalarBuiltInVertexLights { get; } = hasScalarBuiltInVertexLights;
            public InstancedArrayPlanTemplate[]? DynamicArrayTemplates { get; } = dynamicArrayTemplates;
            public InstancedArrayPlanTemplate[]? UniformArrayTemplates { get; } = uniformArrayTemplates;
            public PerDrawMatrixSlot[]? MatrixSlots { get; } = matrixSlots;
            public PerDrawVectorSlot[]? VectorSlots { get; } = vectorSlots;
            public FramePatchSlot[]? FramePatchSlots { get; } = framePatchSlots;
            public ShaderPreviewBuffer? UnifiedBindBuffer { get; } = unifiedBindBuffer;
            public DrawCallInstanceCountSlot? InstanceCountSlot { get; } = instanceCountSlot;
            public int StaticPrefixEnd { get; } = staticPrefixEnd;
            public bool NeedsFrameRefresh { get; } = needsFrameRefresh;
            public bool NeedsInverseWorld { get; } = needsInverseWorld;
            public bool NeedsModelView { get; } = needsModelView;
            public bool NeedsItmv { get; } = needsItmv;
        }

        private static readonly SingleFlightCache<InstancedBufferBindingPlanKey, InstancedBufferBindingPlan> SharedInstancedBufferBindingPlans = new();

        private static void PrewarmInstancedStageBuffers(
            ShaderPreviewStage stage,
            ShaderPreviewScene scene,
            ShaderPreviewDraw draw,
            ShaderPreviewParameter? unusedVertexParameter,
            bool isSrp,
            bool isForwardBase,
            bool isForwardAdd,
            bool allowSoft,
            ShaderPreviewProgramKind stageKind,
            IReadOnlySet<string>? grabTextures)
        {
            var buffers = stage.Buffers;
            for (int i = 0; i < buffers.Length; i++)
            {
                var plan = GetOrBuildInstancedBufferBindingPlan(
                    buffers[i], scene, draw, unusedVertexParameter, isSrp, isForwardBase, isForwardAdd, allowSoft, stageKind, grabTextures);
                if (plan.Rejected)
                {
                    return;
                }
            }
        }

        private static InstancedBufferBindingPlan GetOrBuildInstancedBufferBindingPlan(
            ShaderPreviewBuffer buffer,
            ShaderPreviewScene scene,
            ShaderPreviewDraw draw,
            ShaderPreviewParameter? unusedVertexParameter,
            bool isSrp,
            bool isForwardBase,
            bool isForwardAdd,
            bool allowSoft,
            ShaderPreviewProgramKind stageKind,
            IReadOnlySet<string>? grabTextures)
        {
            var key = new InstancedBufferBindingPlanKey(
                GetBufferLayoutDigest(buffer),
                stageKind,
                unusedVertexParameter?.Offset ?? -1,
                unusedVertexParameter?.Name ?? string.Empty,
                isSrp,
                isForwardBase,
                isForwardAdd,
                allowSoft,
                scene.PipelineKind,
                scene.HasHeightFogVolumes,
                ComputeDynamicBufferContextDigest(buffer, scene, draw, grabTextures));

            return SharedInstancedBufferBindingPlans.GetOrAdd(key, _ =>
                BuildInstancedBufferBindingPlan(buffer, scene, draw, unusedVertexParameter, isSrp, isForwardBase, isForwardAdd, allowSoft, stageKind, grabTextures));
        }

        private static InstancedBufferBindingPlan BuildInstancedBufferBindingPlan(
            ShaderPreviewBuffer buffer,
            ShaderPreviewScene scene,
            ShaderPreviewDraw draw,
            ShaderPreviewParameter? unusedVertexParameter,
            bool isSrp,
            bool isForwardBase,
            bool isForwardAdd,
            bool allowSoft,
            ShaderPreviewProgramKind stageKind,
            IReadOnlySet<string>? grabTextures)
        {
            int alignedSize = (buffer.Size + 15) & ~15;
            var rawInstArrays = buffer.InstancedArrays;
            bool hasRawInstArrays = rawInstArrays is { Length: > 0 };

            if (hasRawInstArrays && alignedSize > CbRingMaxSliceBytes)
            {
                return InstancedBufferBindingPlan.RejectedPlan;
            }

            List<InstancedArrayPlanTemplate>? dynamicArrayTemplates = null;
            List<InstancedArrayPlanTemplate>? uniformArrayTemplates = null;
            bool cbNeedsInverseWorld = false;
            bool cbNeedsModelView = false;
            bool cbNeedsItmv = false;
            int cbMaxBatch = int.MaxValue;
            bool vertexHasInstancedTransform = false;
            bool hasPerInstanceRenderingLayer = false;
            bool hasPerInstanceLightmapST = false;
            bool hasPerInstanceDynamicLightmapST = false;
            bool hasPerInstanceLightProbeSh = false;
            bool hasScalarRenderingLayer = false;
            bool hasScalarLightmapST = false;
            bool hasScalarDynamicLightmapST = false;
            bool hasScalarProbeSh = false;
            bool hasScalarProbesOcclusion = false;
            bool hasScalarUrpLightIndices = false;
            bool hasScalarBuiltInVertexLights = false;

            if (hasRawInstArrays)
            {
                for (int a = 0; a < rawInstArrays.Length; a++)
                {
                    var arr = rawInstArrays[a];
                    if (arr.BaseOffset < 0 || arr.ElementStride <= 0 || arr.MaxInstances < 2 || arr.BaseOffset + arr.ElementStride > alignedSize)
                    {
                        return InstancedBufferBindingPlan.RejectedPlan;
                    }

                    int maxForArr = Math.Min(arr.MaxInstances, (Math.Min(alignedSize, CbRingMaxSliceBytes) - arr.BaseOffset) / arr.ElementStride);
                    if (maxForArr < 2)
                    {
                        return InstancedBufferBindingPlan.RejectedPlan;
                    }
                    if (maxForArr < cbMaxBatch) cbMaxBatch = maxForArr;

                    List<InstancedFieldSlot>? fields = null;
                    int coveredBytes = 0;
                    bool contiguousCoverage = true;
                    int expectedNextOffset = 0;

                    for (int m = 0; m < arr.Members.Length; m++)
                    {
                        var member = arr.Members[m];
                        ShaderPreviewService.TryUnwrapInstancedParameterName(member.Name, out string canonical, out _);

                        if (member.IsMatrix)
                        {
                            InstancedFieldKind matKind;
                            switch (canonical)
                            {
                                case "_Object2World":
                                case "unity_ObjectToWorld":
                                    matKind = InstancedFieldKind.ObjectToWorld;
                                    break;
                                case "unity_MatrixPreviousM":
                                    matKind = InstancedFieldKind.PreviousModel;
                                    break;
                                case "_World2Object":
                                case "unity_WorldToObject":
                                    matKind = InstancedFieldKind.WorldToObject;
                                    cbNeedsInverseWorld = true;
                                    break;
                                case "unity_MatrixPreviousMI":
                                    matKind = InstancedFieldKind.PreviousInverseModel;
                                    cbNeedsInverseWorld = true;
                                    break;
                                case "glstate_matrix_modelview0":
                                case "unity_MatrixMV":
                                    matKind = InstancedFieldKind.ModelView;
                                    cbNeedsModelView = true;
                                    break;
                                case "glstate_matrix_transpose_modelview0":
                                case "unity_MatrixT_MV":
                                    matKind = InstancedFieldKind.TransposeModelView;
                                    cbNeedsModelView = true;
                                    break;
                                case "glstate_matrix_mvp":
                                case "unity_MatrixMVP":
                                    matKind = InstancedFieldKind.ModelViewProjection;
                                    cbNeedsModelView = true;
                                    break;
                                case "glstate_matrix_invtrans_modelview0":
                                case "unity_MatrixITMV":
                                    matKind = InstancedFieldKind.InverseTransposeModelView;
                                    cbNeedsModelView = true;
                                    cbNeedsItmv = true;
                                    break;
                                default:
                                    return InstancedBufferBindingPlan.RejectedPlan;
                            }

                            if (member.ArraySize != 1 || member.Type is not (0 or 3)
                                || member.Rows is < 1 or > 4 || member.Columns is < 1 or > 4
                                || (!allowSoft && (member.Rows != 4 || member.Columns != 4))
                                || member.RelativeOffset < 0 || member.RelativeOffset + member.Rows * 16 > arr.ElementStride)
                            {
                                return InstancedBufferBindingPlan.RejectedPlan;
                            }

                            if (stageKind == ShaderPreviewProgramKind.Vertex)
                            {
                                vertexHasInstancedTransform = true;
                            }

                            fields ??= [];
                            fields.Add(new InstancedFieldSlot(member.RelativeOffset, (byte)member.Rows, (byte)member.Columns, (byte)member.Type, matKind));
                            if (member.RelativeOffset == expectedNextOffset && member.Columns == 4)
                            {
                                int sz = member.Rows * 16;
                                coveredBytes += sz;
                                expectedNextOffset += sz;
                            }
                            else
                            {
                                contiguousCoverage = false;
                            }
                        }
                        else
                        {
                            if (canonical is "unity_LightData" or "unity_LightIndices"
                                or "unity_4LightPosX0" or "unity_4LightPosY0" or "unity_4LightPosZ0" or "unity_4LightAtten0"
                                or "unity_LightColor" or "unity_LightColor0" or "unity_LightColor1" or "unity_LightColor2" or "unity_LightColor3"
                                or "unity_SpecCube0_HDR" or "unity_SpecCube0_BoxMin" or "unity_SpecCube0_BoxMax"
                                or "unity_SpecCube0_ProbePosition" or "unity_SpecCube0_Rotation" or "unity_SpecCube0_ProbeRotation"
                                or "unity_SpecCube1_HDR" or "unity_SpecCube1_BoxMin" or "unity_SpecCube1_BoxMax"
                                or "unity_SpecCube1_ProbePosition" or "unity_SpecCube1_Rotation" or "unity_SpecCube1_ProbeRotation"
                                or "unity_Lightmap_HDR" or "_MainLightShadowParams"
                                or HdrpRenderPipelineProvider.DecalLayerMaskFromDecalUniform
                                or "_WorldSpaceLightPos0" or "_LightColor0")
                            {
                                return InstancedBufferBindingPlan.RejectedPlan;
                            }

                            InstancedFieldKind? vecKind = canonical switch
                            {
                                "unity_WorldTransformParams" => InstancedFieldKind.WorldTransformParams,
                                "unity_RenderingLayer" when isSrp => InstancedFieldKind.RenderingLayer,
                                "unity_LightmapST" => InstancedFieldKind.LightmapST,
                                "unity_DynamicLightmapST" => InstancedFieldKind.DynamicLightmapST,
                                "unity_SHAr" => InstancedFieldKind.ShAr,
                                "unity_SHAg" => InstancedFieldKind.ShAg,
                                "unity_SHAb" => InstancedFieldKind.ShAb,
                                "unity_SHBr" => InstancedFieldKind.ShBr,
                                "unity_SHBg" => InstancedFieldKind.ShBg,
                                "unity_SHBb" => InstancedFieldKind.ShBb,
                                "unity_SHC" => InstancedFieldKind.ShC,
                                "unity_ProbesOcclusion" => InstancedFieldKind.ProbesOcclusion,
                                _ => null
                            };

                            if (vecKind is { } vk)
                            {
                                if (member.ArraySize != 1 || member.Rows != 1 || member.Columns is < 1 or > 4
                                    || member.RelativeOffset < 0 || member.RelativeOffset + member.Columns * 4 > arr.ElementStride)
                                {
                                    return InstancedBufferBindingPlan.RejectedPlan;
                                }

                                if (vk == InstancedFieldKind.RenderingLayer) hasPerInstanceRenderingLayer = true;
                                else if (vk == InstancedFieldKind.LightmapST) hasPerInstanceLightmapST = true;
                                else if (vk == InstancedFieldKind.DynamicLightmapST) hasPerInstanceDynamicLightmapST = true;
                                else if (vk is >= InstancedFieldKind.ShAr and <= InstancedFieldKind.ProbesOcclusion) hasPerInstanceLightProbeSh = true;

                                fields ??= [];
                                fields.Add(new InstancedFieldSlot(member.RelativeOffset, 1, (byte)member.Columns, (byte)member.Type, vk));
                                if (member.RelativeOffset == expectedNextOffset && member.Columns == 4)
                                {
                                    coveredBytes += 16;
                                    expectedNextOffset += 16;
                                }
                                else
                                {
                                    contiguousCoverage = false;
                                }
                            }
                            else
                            {
                                contiguousCoverage = false;
                            }
                        }
                    }

                    if (fields is { Count: > 0 })
                    {
                        bool fullyOverwritten = contiguousCoverage && coveredBytes == arr.ElementStride;
                        dynamicArrayTemplates ??= [];
                        dynamicArrayTemplates.Add(new InstancedArrayPlanTemplate(
                            arr.BaseOffset, arr.ElementStride, maxForArr, fullyOverwritten, fields.ToArray()));
                    }
                    else
                    {
                        uniformArrayTemplates ??= [];
                        uniformArrayTemplates.Add(new InstancedArrayPlanTemplate(
                            arr.BaseOffset, arr.ElementStride, maxForArr, fullyOverwritten: false, Array.Empty<InstancedFieldSlot>()));
                    }
                }
            }

            List<PerDrawMatrixSlot>? matrixSlots = null;
            List<PerDrawVectorSlot>? vectorSlots = null;
            List<FramePatchSlot>? framePatchSlots = null;
            List<ShaderPreviewParameter>? unpatchedParams = null;
            DrawCallInstanceCountSlot? instanceCountSlot = null;
            bool anyPatched = false;
            bool needsFrameRefresh = false;
            int staticPrefixEnd = 0;

            var bufferParams = buffer.Parameters;
            for (int pIdx = 0; pIdx < bufferParams.Length; pIdx++)
            {
                var param = bufferParams[pIdx];
                if (IsSameUnusedVertexParameter(param, unusedVertexParameter))
                {
                    continue;
                }

                if (hasRawInstArrays && IsParamInsideInstancedArrays(param, rawInstArrays))
                {
                    if (!IsHandledDynamicInstancedParam(param, dynamicArrayTemplates)
                        && IsFrameDependentParameter(param, scene, draw, grabTextures))
                    {
                        needsFrameRefresh = true;
                    }
                    if (anyPatched) unpatchedParams!.Add(param);
                    continue;
                }

                int paramEnd = param.Offset + (param.IsMatrix ? param.Rows * 16 * param.ArraySize : 16 * (param.ArraySize - 1) + param.Columns * 4);
                if (paramEnd > staticPrefixEnd) staticPrefixEnd = Math.Min(alignedSize, paramEnd);

                if (param.Name == "unity_InstanceCount" && !param.IsMatrix && param.ArraySize == 1 && param.Offset >= 0 && param.Offset + 4 <= alignedSize)
                {
                    instanceCountSlot = new DrawCallInstanceCountSlot(param.Offset, (byte)param.Type);
                    if (anyPatched) unpatchedParams!.Add(param);
                    continue;
                }

                bool isFramePatched = false;
                if (TryClassifyPerDrawMatrix(param, alignedSize, allowSoft, isForwardAdd, out var matrixKind))
                {
                    if (matrixKind != PerDrawMatrixKind.WorldToLight)
                    {
                        return InstancedBufferBindingPlan.RejectedPlan;
                    }
                    matrixSlots ??= [];
                    matrixSlots.Add(new PerDrawMatrixSlot(param.Offset, (byte)param.Rows, (byte)param.Columns, matrixKind));
                }
                else if (TryClassifyPerDrawVector(param, alignedSize, isSrp, isForwardBase, isForwardAdd, out var vectorKind))
                {
                    vectorSlots ??= [];
                    vectorSlots.Add(new PerDrawVectorSlot(param.Offset, (byte)param.Columns, param.ArraySize, vectorKind));
                    switch (vectorKind)
                    {
                        case PerDrawVectorKind.RenderingLayer:
                            hasScalarRenderingLayer = true;
                            break;
                        case PerDrawVectorKind.LightmapST:
                            hasScalarLightmapST = true;
                            break;
                        case PerDrawVectorKind.DynamicLightmapST:
                            hasScalarDynamicLightmapST = true;
                            break;
                        case PerDrawVectorKind.ShAr:
                        case PerDrawVectorKind.ShAg:
                        case PerDrawVectorKind.ShAb:
                        case PerDrawVectorKind.ShBr:
                        case PerDrawVectorKind.ShBg:
                        case PerDrawVectorKind.ShBb:
                        case PerDrawVectorKind.ShC:
                            hasScalarProbeSh = true;
                            break;
                        case PerDrawVectorKind.ProbesOcclusion:
                            hasScalarProbesOcclusion = true;
                            break;
                        case PerDrawVectorKind.LightData:
                        case PerDrawVectorKind.LightIndices:
                            hasScalarUrpLightIndices = true;
                            break;
                        case PerDrawVectorKind.BuiltIn4LightPosX0:
                        case PerDrawVectorKind.BuiltIn4LightPosY0:
                        case PerDrawVectorKind.BuiltIn4LightPosZ0:
                        case PerDrawVectorKind.BuiltIn4LightAtten0:
                        case PerDrawVectorKind.BuiltInLightColorArray:
                        case PerDrawVectorKind.BuiltInLightColor0:
                        case PerDrawVectorKind.BuiltInLightColor1:
                        case PerDrawVectorKind.BuiltInLightColor2:
                        case PerDrawVectorKind.BuiltInLightColor3:
                            hasScalarBuiltInVertexLights = true;
                            break;
                    }
                }
                else
                {
                    if (TryClassifyFramePatch(param, alignedSize, scene, out var patchKind))
                    {
                        framePatchSlots ??= [];
                        framePatchSlots.Add(new FramePatchSlot(param, patchKind));
                        needsFrameRefresh = true;
                        isFramePatched = true;
                    }
                    else if (IsFrameDependentParameter(param, scene, draw, grabTextures))
                    {
                        needsFrameRefresh = true;
                    }
                }

                if (isFramePatched)
                {
                    if (!anyPatched)
                    {
                        anyPatched = true;
                        unpatchedParams = new List<ShaderPreviewParameter>(bufferParams.Length);
                        for (int prev = 0; prev < pIdx; prev++)
                        {
                            if (!IsSameUnusedVertexParameter(bufferParams[prev], unusedVertexParameter))
                            {
                                unpatchedParams.Add(bufferParams[prev]);
                            }
                        }
                    }
                }
                else if (anyPatched)
                {
                    unpatchedParams!.Add(param);
                }
            }

            ShaderPreviewBuffer? unifiedBindBuffer = anyPatched
                ? buffer with { Parameters = unpatchedParams!.Count == 0 ? Array.Empty<ShaderPreviewParameter>() : unpatchedParams.ToArray() }
                : null;

            return new InstancedBufferBindingPlan(
                rejected: false,
                alignedSize,
                cbMaxBatch,
                vertexHasInstancedTransform,
                hasPerInstanceRenderingLayer,
                hasPerInstanceLightmapST,
                hasPerInstanceDynamicLightmapST,
                hasPerInstanceLightProbeSh,
                hasScalarRenderingLayer,
                hasScalarLightmapST,
                hasScalarDynamicLightmapST,
                hasScalarProbeSh,
                hasScalarProbesOcclusion,
                hasScalarUrpLightIndices,
                hasScalarBuiltInVertexLights,
                dynamicArrayTemplates?.ToArray(),
                uniformArrayTemplates?.ToArray(),
                matrixSlots?.ToArray(),
                vectorSlots?.ToArray(),
                framePatchSlots?.ToArray(),
                unifiedBindBuffer,
                instanceCountSlot,
                staticPrefixEnd,
                needsFrameRefresh,
                cbNeedsInverseWorld,
                cbNeedsModelView,
                cbNeedsItmv);
        }

        private static bool IsHandledDynamicInstancedParam(ShaderPreviewParameter param, List<InstancedArrayPlanTemplate>? dynamicArrayTemplates)
        {
            if (dynamicArrayTemplates == null)
            {
                return false;
            }
            for (int a = 0; a < dynamicArrayTemplates.Count; a++)
            {
                var plan = dynamicArrayTemplates[a];
                long start = plan.BaseOffset;
                long end = start + (long)plan.MaxInstances * plan.ElementStride;
                if (param.Offset < start || param.Offset >= end)
                {
                    continue;
                }
                int relOff = (param.Offset - plan.BaseOffset) % plan.ElementStride;
                var fields = plan.DynamicFields;
                for (int f = 0; f < fields.Length; f++)
                {
                    if (fields[f].RelativeOffset == relOff)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static CompiledInstancedArrayPlan[]? InstantiateArrayPlans(InstancedArrayPlanTemplate[]? templates)
        {
            if (templates == null || templates.Length == 0)
            {
                return null;
            }
            var plans = new CompiledInstancedArrayPlan[templates.Length];
            for (int i = 0; i < templates.Length; i++)
            {
                plans[i] = templates[i].Instantiate();
            }
            return plans;
        }

        private CompiledStage CompileInstancedStage(
            ShaderPreviewScene scene,
            ShaderPreviewDraw draw,
            ShaderPreviewDraw probeDraw,
            ShaderPreviewStage stage,
            ShaderPreviewParameter? unusedVertexParameter,
            (int Slot, int Stride)[] declaredStructured,
            bool isSrp,
            Dictionary<string, ShaderPreviewRenderer.GpuTexture> materialTextures,
            List<GpuBufferHandle> ownedConstantBuffers,
            bool isForwardBase,
            bool isForwardAdd,
            IReadOnlySet<string>? grabTextures,
            ShaderPreviewProgramKind stageKind,
            PerFramePassDomain passDomain,
            bool isLinear,
            ref InstancedPassAnalysis analysis)
        {
            if (stage.StructuredBuffers.Length != 0 && !isSrp)
            {
                analysis.Rejected = true;
                return null!;
            }

            var activeCaptures = grabTextures ?? NoCapturedTextures;
            var compiledBuffers = new CompiledConstantBuffer[stage.Buffers.Length];
            var perDrawList = new List<CompiledConstantBuffer>();
            bool anyNeedsFrameRefresh = false;
            bool anyNeedsInverseWorld = false;
            bool anyNeedsModelView = false;
            bool anyNeedsItmv = false;
            bool allowSoft = scene.PipelineProvider?.AllowSoftUniformFallbacks == true || scene.UniversalPipeline;

            for (int i = 0; i < stage.Buffers.Length; i++)
            {
                var buffer = stage.Buffers[i];
                var plan = GetOrBuildInstancedBufferBindingPlan(
                    buffer, scene, draw, unusedVertexParameter, isSrp, isForwardBase, isForwardAdd, allowSoft, stageKind, grabTextures);
                if (plan.Rejected)
                {
                    analysis.Rejected = true;
                    return null!;
                }

                if (plan.MaxBatchInstances < analysis.MaxBatchInstances)
                {
                    analysis.MaxBatchInstances = plan.MaxBatchInstances;
                }
                analysis.VertexHasInstancedTransform |= plan.VertexHasInstancedTransform;
                analysis.HasPerInstanceRenderingLayer |= plan.HasPerInstanceRenderingLayer;
                analysis.HasPerInstanceLightmapST |= plan.HasPerInstanceLightmapST;
                analysis.HasPerInstanceDynamicLightmapST |= plan.HasPerInstanceDynamicLightmapST;
                analysis.HasPerInstanceLightProbeSh |= plan.HasPerInstanceLightProbeSh;
                analysis.HasScalarRenderingLayer |= plan.HasScalarRenderingLayer;
                analysis.HasScalarLightmapST |= plan.HasScalarLightmapST;
                analysis.HasScalarDynamicLightmapST |= plan.HasScalarDynamicLightmapST;
                analysis.HasScalarProbeSh |= plan.HasScalarProbeSh;
                analysis.HasScalarProbesOcclusion |= plan.HasScalarProbesOcclusion;
                analysis.HasScalarUrpLightIndices |= plan.HasScalarUrpLightIndices;
                analysis.HasScalarBuiltInVertexLights |= plan.HasScalarBuiltInVertexLights;

                int alignedSize = plan.AlignedSize;
                int cbMaxBatch = plan.MaxBatchInstances;
                int staticPrefixEnd = plan.StaticPrefixEnd;
                bool needsFrameRefresh = plan.NeedsFrameRefresh;
                bool cbNeedsInverseWorld = plan.NeedsInverseWorld;
                bool cbNeedsModelView = plan.NeedsModelView;
                bool cbNeedsItmv = plan.NeedsItmv;
                var unifiedBindBuffer = plan.UnifiedBindBuffer;
                var instanceCountSlot = plan.InstanceCountSlot;
                var dynArrs = InstantiateArrayPlans(plan.DynamicArrayTemplates);
                var uniArrs = InstantiateArrayPlans(plan.UniformArrayTemplates);
                var matSlotArr = plan.MatrixSlots;
                var vecSlotArr = plan.VectorSlots;
                var patchSlotArr = plan.FramePatchSlots;

                CompiledConstantBuffer compiled;
                if (dynArrs is { Length: > 0 })
                {
                    byte[]? prefixBase = staticPrefixEnd > 0 ? new byte[staticPrefixEnd] : null;
                    if (!needsFrameRefresh)
                    {
                        var scratch = _instancedCompileScratch.AsSpan(0, alignedSize);
                        ShaderPreviewService.BindConstantsInto(
                            scratch, scene, probeDraw, buffer,
                            NumericsMatrix4x4.Identity, ProbeProjection, NumericsVector3.Zero, ProbeTargetSize,
                            activeCaptures, 0f, 0f, null, null, null, null, unusedVertexParameter);
                        if (prefixBase != null)
                        {
                            scratch[..staticPrefixEnd].CopyTo(prefixBase);
                        }
                        for (int a = 0; a < dynArrs.Length; a++)
                        {
                            scratch.Slice(dynArrs[a].BaseOffset, dynArrs[a].ElementStride).CopyTo(dynArrs[a].Element0Template);
                        }
                        if (uniArrs != null)
                        {
                            for (int a = 0; a < uniArrs.Length; a++)
                            {
                                scratch.Slice(uniArrs[a].BaseOffset, uniArrs[a].ElementStride).CopyTo(uniArrs[a].Element0Template);
                            }
                        }
                    }

                    var gpuBuf = GetOrCreateSharedDynamicPerDrawBuffer(stageKind, buffer.Slot, alignedSize);
                    compiled = new CompiledConstantBuffer(
                        buffer, buffer.Slot, BufferUpdateFrequency.PerDraw, needsFrameRefresh,
                        gpuBuf, prefixBase, scratchData: null, matSlotArr, vecSlotArr, patchSlotArr,
                        cbNeedsInverseWorld, cbNeedsModelView, cbNeedsItmv, unifiedBindBuffer,
                        instancedArrays: dynArrs, uniformInstancedArrays: uniArrs,
                        instanceCountSlot: instanceCountSlot, instancedAlignedSize: alignedSize,
                        instancedStaticPrefixEnd: staticPrefixEnd, maxBatchInstances: cbMaxBatch);
                    perDrawList.Add(compiled);
                }
                else if (instanceCountSlot.HasValue || matSlotArr is { Length: > 0 } || vecSlotArr is { Length: > 0 })
                {
                    var baseData = new byte[alignedSize];
                    if (!needsFrameRefresh)
                    {
                        ShaderPreviewService.BindConstantsInto(
                            baseData, scene, probeDraw, buffer,
                            NumericsMatrix4x4.Identity, ProbeProjection, NumericsVector3.Zero, ProbeTargetSize,
                            activeCaptures, 0f, 0f, null, null, null, null, unusedVertexParameter);
                        if (uniArrs != null)
                        {
                            ReplicateUniformInstancedArrays(baseData, uniArrs);
                        }
                    }
                    var gpuBuf = GetOrCreateSharedDynamicPerDrawBuffer(stageKind, buffer.Slot, alignedSize);
                    compiled = new CompiledConstantBuffer(
                        buffer, buffer.Slot, BufferUpdateFrequency.PerDraw, needsFrameRefresh,
                        gpuBuf, baseData, new byte[alignedSize], matSlotArr, vecSlotArr, patchSlotArr,
                        cbNeedsInverseWorld, cbNeedsModelView, cbNeedsItmv, unifiedBindBuffer,
                        uniformInstancedArrays: uniArrs, instanceCountSlot: instanceCountSlot,
                        instancedAlignedSize: alignedSize, instancedStaticPrefixEnd: alignedSize, maxBatchInstances: cbMaxBatch);
                    perDrawList.Add(compiled);
                }
                else if (needsFrameRefresh)
                {
                    var pureGlobalKey = uniArrs == null
                        ? TryBuildPureGlobalKey(buffer, alignedSize, scene, draw, unusedVertexParameter,
                            passDomain, isLinear, isForwardBase, isForwardAdd, allowSoft, grabTextures)
                        : null;
                    if (pureGlobalKey != null)
                    {
                        if (!_sharedPerFrameBuffers.TryGetValue(pureGlobalKey, out var sharedEntry))
                        {
                            var scratchData = new byte[alignedSize];
                            var gpuBuf = _device.CreateBuffer<byte>(scratchData, PreviewBufferKind.Constant, mutable: true);
                            sharedEntry = new SharedPerFrameBufferEntry(gpuBuf, scratchData);
                            _sharedPerFrameBuffers.Add(pureGlobalKey, sharedEntry);
                        }
                        compiled = new CompiledConstantBuffer(
                            buffer, buffer.Slot, BufferUpdateFrequency.PerFrame, needsFrameRefresh: true,
                            sharedEntry.GpuBuffer, baseData: null, sharedEntry.ScratchData,
                            null, null, patchSlotArr, false, false, false, unifiedBindBuffer,
                            sharedPerFrame: sharedEntry);
                    }
                    else
                    {
                        var scratchData = new byte[alignedSize];
                        var gpuBuf = _device.CreateBuffer<byte>(scratchData, PreviewBufferKind.Constant, mutable: true);
                        ownedConstantBuffers.Add(gpuBuf);
                        compiled = new CompiledConstantBuffer(
                            buffer, buffer.Slot, BufferUpdateFrequency.PerFrame, needsFrameRefresh: true,
                            gpuBuf, baseData: null, scratchData,
                            null, null, patchSlotArr, false, false, false, unifiedBindBuffer,
                            uniformInstancedArrays: uniArrs, instancedAlignedSize: alignedSize);
                    }
                }
                else
                {
                    var staticData = ShaderPreviewService.BindConstants(
                        scene, probeDraw, buffer,
                        NumericsMatrix4x4.Identity, ProbeProjection, NumericsVector3.Zero, ProbeTargetSize,
                        activeCaptures, 0f, 0f, null, null, null, null, unusedVertexParameter);
                    if (uniArrs != null)
                    {
                        ReplicateUniformInstancedArrays(staticData, uniArrs);
                    }
                    var gpuBuf = GetOrCreateSharedStaticConstantBuffer(staticData);
                    compiled = new CompiledConstantBuffer(
                        buffer, buffer.Slot, BufferUpdateFrequency.Static, needsFrameRefresh: false,
                        gpuBuf, null, null, null, null, null, false, false, false,
                        uniformInstancedArrays: uniArrs, instancedAlignedSize: alignedSize);
                }

                compiledBuffers[i] = compiled;
                anyNeedsFrameRefresh |= needsFrameRefresh;
                anyNeedsInverseWorld |= cbNeedsInverseWorld;
                anyNeedsModelView |= cbNeedsModelView;
                anyNeedsItmv |= cbNeedsItmv;
            }

            // Compile texture, inline sampler, and structured buffer bindings identically to CompileStage.
            bool usesDynamicPerDrawTextures = false;
            var compiledTextures = new CompiledTextureBinding[stage.Textures.Length];
            for (int i = 0; i < stage.Textures.Length; i++)
            {
                var binding = stage.Textures[i];
                string name = draw.TextureSource(binding.Name);
                if (grabTextures != null && grabTextures.Contains(name))
                {
                    compiledTextures[i] = new CompiledTextureBinding(binding.Slot, binding.SamplerSlot, DynamicTextureKind.CameraOpaque, default);
                }
                else if (scene.CameraTextures.Contains(name))
                {
                    if (!isSrp) { analysis.Rejected = true; return null!; }
                    var hdrpKind = scene.PipelineKind == RenderPipelineKind.Hdrp
                        ? ClassifyDynamicTexture(name, binding.Dimension, scene.PipelineKind)
                        : DynamicTextureKind.None;
                    var kind = hdrpKind is DynamicTextureKind.HdrpColorPyramid
                            or DynamicTextureKind.HdrpColorPyramidArray
                            or DynamicTextureKind.HdrpDepthPyramid
                            or DynamicTextureKind.HdrpDepthPyramidArray
                            or DynamicTextureKind.HdrpNormalBuffer
                            or DynamicTextureKind.HdrpNormalBufferArray
                            or DynamicTextureKind.HdrpMotionVectors
                            or DynamicTextureKind.HdrpMotionVectorsArray
                        ? hdrpKind
                        : !ShaderPreviewService.IsCameraDepthInput(name) ? DynamicTextureKind.CameraOpaque
                        : binding.Dimension == ShaderPreviewTextureDimension.Texture2DArray ? DynamicTextureKind.CameraDepthArray
                        : DynamicTextureKind.CameraDepth;
                    compiledTextures[i] = new(binding.Slot, binding.SamplerSlot, kind, default);
                }
                else if (scene.HdrpSettings is { Decals: true } && binding.Dimension == ShaderPreviewTextureDimension.Texture2DArray
                    && name is "_DBufferTexture0" or "_DBufferTexture1" or "_DBufferTexture2" or "_DBufferTexture3")
                {
                    var kind = (DynamicTextureKind)((int)DynamicTextureKind.HdrpDBuffer0 + name[^1] - '0');
                    compiledTextures[i] = new(binding.Slot, binding.SamplerSlot, kind, default);
                }
                else if (scene.UniversalPipeline && TryMapUrpStageTexture(name, binding.Dimension, out var urpDynKind))
                {
                    if (urpDynKind is >= DynamicTextureKind.UrpDBuffer0 and <= DynamicTextureKind.UrpDBuffer2)
                    {
                        _decalInputs.Add(urpDynKind);
                        compiledTextures[i] = new(binding.Slot, binding.SamplerSlot, urpDynKind, default);
                    }
                    else
                    {
                        ShaderPreviewRenderer.GpuTexture gpuTex = default;
                        if (materialTextures.TryGetValue(name, out var existingTex))
                        {
                            gpuTex = existingTex;
                        }
                        else if (scene.Textures.TryGetValue(name, out var texture))
                        {
                            gpuTex = GetOrUploadSharedTexture(texture, name);
                            materialTextures.Add(name, gpuTex);
                        }
                        if (urpDynKind is DynamicTextureKind.SpecCube0 or DynamicTextureKind.SpecCube1)
                        {
                            usesDynamicPerDrawTextures = true;
                        }
                        compiledTextures[i] = new CompiledTextureBinding(binding.Slot, binding.SamplerSlot, urpDynKind, gpuTex);
                    }
                }
                else
                {
                    var dynKind = ClassifyDynamicTexture(name, binding.Dimension, scene.PipelineKind);
                    ShaderPreviewRenderer.GpuTexture gpuTex = default;
                    if (!materialTextures.TryGetValue(name, out gpuTex))
                    {
                        if (scene.Textures.TryGetValue(name, out var texture))
                        {
                            gpuTex = GetOrUploadSharedTexture(texture, name);
                            materialTextures.Add(name, gpuTex);
                        }
                        else if (dynKind is not DynamicTextureKind.SpecCube1)
                        {
                            analysis.Rejected = true;
                            return null!;
                        }
                    }
                    if (dynKind is DynamicTextureKind.SpecCube0 or DynamicTextureKind.SpecCube1
                        or DynamicTextureKind.Lightmap or DynamicTextureKind.LightmapDir or DynamicTextureKind.ShadowMask)
                    {
                        usesDynamicPerDrawTextures = true;
                    }
                    compiledTextures[i] = new CompiledTextureBinding(binding.Slot, binding.SamplerSlot, dynKind, gpuTex);
                }
            }

            var compiledSamplers = new CompiledSamplerBinding[stage.InlineSamplers.Length];
            for (int i = 0; i < stage.InlineSamplers.Length; i++)
            {
                var binding = stage.InlineSamplers[i];
                var settings = (binding.Filter, binding.Wrap, binding.IsComparison);
                if (!_inlineSamplers.TryGetValue(settings, out var sampler))
                {
                    sampler = _device.CreateSampler(new PreviewSamplerDesc(
                        binding.Filter, binding.Wrap,
                        Comparison: binding.IsComparison,
                        ComparisonFunc: binding.IsComparison ? ShaderPreviewDepth.GEqual : ShaderPreviewDepth.LEqual,
                        BorderZero: binding.IsComparison));
                    _inlineSamplers.Add(settings, sampler);
                }
                compiledSamplers[i] = new CompiledSamplerBinding(binding.Slot, sampler);
            }

            bool usesForwardPlusBuffers = false;
            var structuredList = new List<CompiledStructuredBinding>(stage.StructuredBuffers.Length + declaredStructured.Length);
            HashSet<int>? boundSbSlots = null;
            for (int i = 0; i < stage.StructuredBuffers.Length; i++)
            {
                var binding = stage.StructuredBuffers[i];
                boundSbSlots ??= [];
                if (!boundSbSlots.Add(binding.Slot)) continue;

                int declaredStride = SceneStructuredBufferReflection.FindStructuredStride(declaredStructured, binding.Slot);
                GpuBufferHandle sbHandle;
                if ((draw.StructuredBuffers?.TryGetValue(binding.Name, out var sbData) == true ||
                     scene.StructuredBuffers?.TryGetValue(binding.Name, out sbData) == true) &&
                    sbData != null)
                {
                    SceneStructuredBufferReflection.ValidateUpload(stage, declaredStride, sbData);
                    sbHandle = GetOrCreateNamedStructuredBuffer(binding.Name, sbData, declaredStride);
                }
                else
                {
                    if (PreviewSpirv.IsModule(stage.Bytecode) && declaredStride > 0 &&
                        ClassifyDynamicStructuredBuffer(binding.Name, scene.PipelineKind, declaredStride) == DynamicStructuredKind.None)
                        throw new InvalidDataException($"Missing SPIR-V structured buffer '{binding.Name}'.");
                    sbHandle = GetOrCreateDefaultStructuredBuffer(declaredStride > 0 ? declaredStride : 16);
                }

                var dynSbKind = ClassifyDynamicStructuredBuffer(binding.Name, scene.PipelineKind, declaredStride);
                if (dynSbKind is DynamicStructuredKind.AdditionalLights
                    or DynamicStructuredKind.ForwardPlusZBins
                    or DynamicStructuredKind.ForwardPlusTiles)
                {
                    usesForwardPlusBuffers = true;
                }
                structuredList.Add(new CompiledStructuredBinding(binding.Slot, declaredStride, dynSbKind, sbHandle));
            }

            if (isSrp && declaredStructured.Length > 0)
            {
                for (int i = 0; i < declaredStructured.Length; i++)
                {
                    var decl = declaredStructured[i];
                    boundSbSlots ??= [];
                    if (boundSbSlots.Add(decl.Slot))
                    {
                        structuredList.Add(new CompiledStructuredBinding(
                            decl.Slot, decl.Stride, DynamicStructuredKind.None,
                            GetOrCreateDefaultStructuredBuffer(decl.Stride > 0 ? decl.Stride : 16)));
                    }
                }
            }

            return new CompiledStage(
                compiledBuffers, perDrawList.ToArray(), compiledTextures, compiledSamplers,
                structuredList.ToArray(), anyNeedsFrameRefresh, anyNeedsInverseWorld,
                anyNeedsModelView, anyNeedsItmv, usesDynamicPerDrawTextures, usesForwardPlusBuffers);
        }
    }
}
