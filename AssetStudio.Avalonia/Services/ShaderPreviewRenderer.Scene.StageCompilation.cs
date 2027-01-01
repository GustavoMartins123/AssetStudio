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
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private readonly record struct BufferBindingPlanKey(
            ShaderContentDigest BufferLayoutDigest,
            int UnusedVertexParamOffset,
            string UnusedVertexParamName,
            bool IsSrp,
            bool IsForwardBase,
            bool IsForwardAdd,
            bool AllowSoft,
            RenderPipelineKind PipelineKind,
            bool HasHeightFogVolumes,
            ShaderContentDigest DynamicContextDigest);

        private sealed class BufferBindingPlan(
            int alignedSize,
            PerDrawMatrixSlot[]? matrixSlots,
            PerDrawVectorSlot[]? vectorSlots,
            FramePatchSlot[]? framePatchSlots,
            ShaderPreviewBuffer? unifiedBindBuffer,
            bool needsFrameRefresh,
            bool needsInverseWorld,
            bool needsModelView,
            bool needsItmv,
            bool isShadowOrLayerOnly,
            bool isPureRenderingLayerOnly)
        {
            public int AlignedSize { get; } = alignedSize;
            public PerDrawMatrixSlot[]? MatrixSlots { get; } = matrixSlots;
            public PerDrawVectorSlot[]? VectorSlots { get; } = vectorSlots;
            public FramePatchSlot[]? FramePatchSlots { get; } = framePatchSlots;
            public ShaderPreviewBuffer? UnifiedBindBuffer { get; } = unifiedBindBuffer;
            public bool NeedsFrameRefresh { get; } = needsFrameRefresh;
            public bool NeedsInverseWorld { get; } = needsInverseWorld;
            public bool NeedsModelView { get; } = needsModelView;
            public bool NeedsItmv { get; } = needsItmv;
            public bool IsShadowOrLayerOnly { get; } = isShadowOrLayerOnly;
            public bool IsPureRenderingLayerOnly { get; } = isPureRenderingLayerOnly;
        }

        private static readonly ConditionalWeakTable<ShaderPreviewBuffer, ContentDigestBox> BufferLayoutDigestCache = new();
        private static readonly SingleFlightCache<BufferBindingPlanKey, BufferBindingPlan> SharedBufferBindingPlans = new();

        private static ShaderContentDigest GetBufferLayoutDigest(ShaderPreviewBuffer buffer)
        {
            if (BufferLayoutDigestCache.TryGetValue(buffer, out var cached))
            {
                return cached.Value;
            }

            using var builder = ShaderDigestBuilder.Create();
            builder.AppendUtf8(buffer.Name);
            builder.AppendInt32(buffer.Slot);
            builder.AppendInt32(buffer.Size);
            var parameters = buffer.Parameters;
            builder.AppendInt32(parameters.Length);
            for (int i = 0; i < parameters.Length; i++)
            {
                var p = parameters[i];
                builder.AppendUtf8(p.Name);
                builder.AppendInt32(p.Type);
                builder.AppendInt32(p.Rows);
                builder.AppendInt32(p.Columns);
                builder.AppendBool(p.IsMatrix);
                builder.AppendInt32(p.ArraySize);
                builder.AppendInt32(p.Offset);
                builder.AppendBool(p.IsRowMajor);
                builder.AppendInt32(p.ElementStrideBytes);
            }
            var instArrays = buffer.InstancedArrays;
            if (instArrays != null && instArrays.Length > 0)
            {
                builder.AppendInt32(instArrays.Length);
                for (int a = 0; a < instArrays.Length; a++)
                {
                    var arr = instArrays[a];
                    builder.AppendUtf8(arr.Name);
                    builder.AppendInt32(arr.BaseOffset);
                    builder.AppendInt32(arr.ElementStride);
                    builder.AppendInt32(arr.MaxInstances);
                    builder.AppendInt32(arr.Members.Length);
                    for (int m = 0; m < arr.Members.Length; m++)
                    {
                        var mem = arr.Members[m];
                        builder.AppendUtf8(mem.Name);
                        builder.AppendInt32(mem.Type);
                        builder.AppendInt32(mem.Rows);
                        builder.AppendInt32(mem.Columns);
                        builder.AppendBool(mem.IsMatrix);
                        builder.AppendInt32(mem.ArraySize);
                        builder.AppendInt32(mem.RelativeOffset);
                    }
                }
            }
            else
            {
                builder.AppendInt32(0);
            }

            var computed = builder.Finish();
            BufferLayoutDigestCache.AddOrUpdate(buffer, new ContentDigestBox(computed));
            return computed;
        }

        private static ShaderContentDigest ComputeDynamicBufferContextDigest(
            ShaderPreviewBuffer buffer,
            ShaderPreviewScene scene,
            ShaderPreviewDraw draw,
            IReadOnlySet<string>? grabTextures)
        {
            var parameters = buffer.Parameters;
            bool checkCustomSrpValues = scene.PipelineKind is RenderPipelineKind.CustomSrp or RenderPipelineKind.Hdrp;
            bool anyTexelOrSt = false;
            bool anyHeuristicCandidate = false;
            for (int i = 0; i < parameters.Length; i++)
            {
                ShaderPreviewService.TryUnwrapInstancedParameterName(parameters[i].Name, out string unwrapped, out _);
                if (unwrapped.EndsWith("_TexelSize", StringComparison.Ordinal) || unwrapped.EndsWith("_ST", StringComparison.Ordinal))
                {
                    anyTexelOrSt = true;
                }
                if (checkCustomSrpValues
                    && (unwrapped.Contains("Camera", StringComparison.OrdinalIgnoreCase)
                        || unwrapped.Contains("EyePos", StringComparison.OrdinalIgnoreCase)
                        || unwrapped.Contains("ViewPos", StringComparison.OrdinalIgnoreCase)
                        || unwrapped.Contains("Screen", StringComparison.OrdinalIgnoreCase)
                        || unwrapped.Contains("Resolution", StringComparison.OrdinalIgnoreCase)
                        || unwrapped.Contains("Time", StringComparison.OrdinalIgnoreCase)
                        || unwrapped.EndsWith("_TexelSize", StringComparison.OrdinalIgnoreCase)))
                {
                    anyHeuristicCandidate = true;
                }
                if (anyTexelOrSt && (!checkCustomSrpValues || anyHeuristicCandidate))
                {
                    break;
                }
            }

            if (!anyTexelOrSt && !anyHeuristicCandidate)
            {
                return ShaderContentDigest.Zero;
            }

            using var builder = ShaderDigestBuilder.Create();
            builder.AppendInt32(parameters.Length);
            for (int i = 0; i < parameters.Length; i++)
            {
                ShaderPreviewService.TryUnwrapInstancedParameterName(parameters[i].Name, out string unwrapped, out _);
                if (unwrapped.EndsWith("_TexelSize", StringComparison.Ordinal))
                {
                    string slot = unwrapped[..^"_TexelSize".Length];
                    string textureName = draw.TextureSource(slot);
                    builder.AppendInt32(i);
                    builder.AppendBool(scene.CameraTextures.Contains(textureName) || (grabTextures != null && grabTextures.Contains(textureName)));
                }
                else if (unwrapped.EndsWith("_ST", StringComparison.Ordinal))
                {
                    string baseName = unwrapped[..^3];
                    builder.AppendInt32(i);
                    builder.AppendBool(scene.CameraTextures.Contains(baseName) || (grabTextures != null && grabTextures.Contains(baseName)));
                }
                if (anyHeuristicCandidate)
                {
                    builder.AppendBool(scene.Values.ContainsKey(unwrapped));
                }
            }
            return builder.Finish();
        }

        private static BufferBindingPlan GetOrBuildBufferBindingPlan(
            ShaderPreviewBuffer buffer,
            ShaderPreviewScene scene,
            ShaderPreviewDraw draw,
            ShaderPreviewParameter? unusedVertexParameter,
            bool isSrp,
            bool isForwardBase,
            bool isForwardAdd,
            bool allowSoft,
            IReadOnlySet<string>? grabTextures)
        {
            var key = new BufferBindingPlanKey(
                GetBufferLayoutDigest(buffer),
                unusedVertexParameter?.Offset ?? -1,
                unusedVertexParameter?.Name ?? string.Empty,
                isSrp,
                isForwardBase,
                isForwardAdd,
                allowSoft,
                scene.PipelineKind,
                scene.HasHeightFogVolumes,
                ComputeDynamicBufferContextDigest(buffer, scene, draw, grabTextures));

            return SharedBufferBindingPlans.GetOrAdd(key, _ =>
                BuildBufferBindingPlan(buffer, scene, draw, unusedVertexParameter, isSrp, isForwardBase, isForwardAdd, allowSoft, grabTextures));
        }

        private static BufferBindingPlan BuildBufferBindingPlan(
            ShaderPreviewBuffer buffer,
            ShaderPreviewScene scene,
            ShaderPreviewDraw draw,
            ShaderPreviewParameter? unusedVertexParameter,
            bool isSrp,
            bool isForwardBase,
            bool isForwardAdd,
            bool allowSoft,
            IReadOnlySet<string>? grabTextures)
        {
            int alignedSize = (buffer.Size + 15) & ~15;
            List<PerDrawMatrixSlot>? matrixSlots = null;
            List<PerDrawVectorSlot>? vectorSlots = null;
            List<FramePatchSlot>? framePatchSlots = null;
            List<ShaderPreviewParameter>? unpatchedParams = null;
            bool anyPatched = false;
            bool needsFrameRefresh = false;
            bool needsInverseWorld = false;
            bool needsModelView = false;
            bool needsItmv = false;

            var bufferParams = buffer.Parameters;
            for (int pIdx = 0; pIdx < bufferParams.Length; pIdx++)
            {
                var param = bufferParams[pIdx];
                if (IsSameUnusedVertexParameter(param, unusedVertexParameter))
                {
                    continue;
                }

                bool isFramePatched = false;
                if (TryClassifyPerDrawMatrix(param, alignedSize, allowSoft, isForwardAdd, out var matrixKind))
                {
                    matrixSlots ??= [];
                    matrixSlots.Add(new PerDrawMatrixSlot(param.Offset, (byte)param.Rows, (byte)param.Columns, matrixKind));
                    needsInverseWorld |= matrixKind == PerDrawMatrixKind.WorldToObject;
                    needsModelView |= matrixKind is PerDrawMatrixKind.ModelView or PerDrawMatrixKind.ModelViewProjection or PerDrawMatrixKind.InverseTransposeModelView;
                    needsItmv |= matrixKind == PerDrawMatrixKind.InverseTransposeModelView;
                }
                else if (TryClassifyPerDrawVector(param, alignedSize, isSrp, isForwardBase, isForwardAdd, out var vectorKind))
                {
                    vectorSlots ??= [];
                    vectorSlots.Add(new PerDrawVectorSlot(param.Offset, (byte)param.Columns, param.ArraySize, vectorKind));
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
            var matrixSlotArray = matrixSlots?.ToArray();
            var vectorSlotArray = vectorSlots?.ToArray();
            var framePatchArray = framePatchSlots?.ToArray();
            bool isShadowOrLayerOnly = (matrixSlotArray == null || matrixSlotArray.Length == 0)
                && vectorSlotArray is { Length: > 0 }
                && vectorSlotArray.All(static v => v.Kind is PerDrawVectorKind.MainLightShadowParams or PerDrawVectorKind.RenderingLayer);
            bool isPureRenderingLayerOnly = !needsFrameRefresh
                && (matrixSlotArray == null || matrixSlotArray.Length == 0)
                && vectorSlotArray is { Length: > 0 }
                && vectorSlotArray.All(static v => v.Kind == PerDrawVectorKind.RenderingLayer);

            return new BufferBindingPlan(
                alignedSize,
                matrixSlotArray,
                vectorSlotArray,
                framePatchArray,
                unifiedBindBuffer,
                needsFrameRefresh,
                needsInverseWorld,
                needsModelView,
                needsItmv,
                isShadowOrLayerOnly,
                isPureRenderingLayerOnly);
        }

        private static ShaderPreviewParameter? FindMatchingParam(ShaderPreviewParameter[] parameters, int offset, bool isMatrix)
        {
            for (int i = 0; i < parameters.Length; i++)
            {
                if (parameters[i].Offset == offset && parameters[i].IsMatrix == isMatrix)
                {
                    return parameters[i];
                }
            }
            return null;
        }

        private static bool IsSameUnusedVertexParameter(ShaderPreviewParameter param, ShaderPreviewParameter? unusedVertexParameter) =>
            unusedVertexParameter != null
            && (ReferenceEquals(param, unusedVertexParameter)
                || (param.Offset == unusedVertexParameter.Offset && string.Equals(param.Name, unusedVertexParameter.Name, StringComparison.Ordinal)));

        internal static void PrewarmMaterialBindingPlans(ShaderPreviewScene scene, CancellationToken cancellationToken = default)
        {
            if (scene == null)
            {
                return;
            }

            bool isSrp = scene.UniversalPipeline || scene.PipelineKind != RenderPipelineKind.BuiltIn;
            bool allowSoft = scene.PipelineProvider?.AllowSoftUniformFallbacks == true || scene.UniversalPipeline;

            if (scene.Operations != null)
            {
                for (int i = 0; i < scene.Operations.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (scene.Operations[i] is ShaderPreviewDraw draw)
                    {
                        bool isForwardBase = draw.Pass.LightMode.Equals("ForwardBase", StringComparison.OrdinalIgnoreCase);
                        PrewarmDrawBindingPlans(scene, draw, isSrp, isForwardBase, isForwardAdd: false, allowSoft, grabTextures: null);
                    }
                }
            }

            if (scene.ShadowCasterDraw is { } shadowDraw)
            {
                cancellationToken.ThrowIfCancellationRequested();
                PrewarmDrawBindingPlans(scene, shadowDraw, isSrp, isForwardBase: false, isForwardAdd: false, allowSoft, grabTextures: null);
            }
            if (!isSrp)
            {
                if (scene.ForwardAddDraw is { } addDraw)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    PrewarmDrawBindingPlans(scene, addDraw, isSrp: false, isForwardBase: false, isForwardAdd: true, allowSoft, grabTextures: null);
                }
                if (scene.ForwardAddSpotDraw is { } addSpotDraw)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    PrewarmDrawBindingPlans(scene, addSpotDraw, isSrp: false, isForwardBase: false, isForwardAdd: true, allowSoft, grabTextures: null);
                }
                if (scene.ForwardAddDirectionalDraw is { } addDirDraw)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    PrewarmDrawBindingPlans(scene, addDirDraw, isSrp: false, isForwardBase: false, isForwardAdd: true, allowSoft, grabTextures: null);
                }
                if (scene.TypedAdditionalForwardAddDraws is { Count: > 0 } typedAddDraws)
                {
                    for (int i = 0; i < typedAddDraws.Count; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        PrewarmDrawBindingPlans(scene, typedAddDraws[i].Draw, isSrp: false, isForwardBase: false, isForwardAdd: true, allowSoft, grabTextures: null);
                    }
                }
                else if (scene.AdditionalForwardAddDraws is { Count: > 0 } extraAddDraws)
                {
                    for (int i = 0; i < extraAddDraws.Count; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        PrewarmDrawBindingPlans(scene, extraAddDraws[i], isSrp: false, isForwardBase: false, isForwardAdd: true, allowSoft, grabTextures: null);
                    }
                }
            }
            if (scene.HdrpDepthDraw is { } hdrpDepth)
            {
                cancellationToken.ThrowIfCancellationRequested();
                PrewarmDrawBindingPlans(scene, hdrpDepth, isSrp, isForwardBase: false, isForwardAdd: false, allowSoft, grabTextures: null);
            }
            if (scene.HdrpDistortionDraw is { } hdrpDist)
            {
                cancellationToken.ThrowIfCancellationRequested();
                PrewarmDrawBindingPlans(scene, hdrpDist, isSrp, isForwardBase: false, isForwardAdd: false, allowSoft, grabTextures: null);
            }
            if (scene.UrpDepthNormalsDraw is { } urpDn)
            {
                cancellationToken.ThrowIfCancellationRequested();
                PrewarmDrawBindingPlans(scene, urpDn, isSrp, isForwardBase: false, isForwardAdd: false, allowSoft, grabTextures: null);
            }
        }

        private static void PrewarmDrawBindingPlans(
            ShaderPreviewScene scene,
            ShaderPreviewDraw draw,
            bool isSrp,
            bool isForwardBase,
            bool isForwardAdd,
            bool allowSoft,
            IReadOnlySet<string>? grabTextures)
        {
            var unusedParam = ShaderPreviewRenderer.FindUnusedVertexTransform(draw.Pass);
            PrewarmStageBuffers(draw.Pass.Vertex, scene, draw, unusedParam, isSrp, isForwardBase, isForwardAdd, allowSoft, grabTextures);
            PrewarmStageBuffers(draw.Pass.Fragment, scene, draw, null, isSrp, isForwardBase, isForwardAdd, allowSoft, grabTextures);
            if (draw.Pass.Geometry != null)
            {
                PrewarmStageBuffers(draw.Pass.Geometry, scene, draw, null, isSrp, isForwardBase, isForwardAdd, allowSoft, grabTextures);
            }
            if (draw.Pass.Hull != null)
            {
                PrewarmStageBuffers(draw.Pass.Hull, scene, draw, null, isSrp, isForwardBase, isForwardAdd, allowSoft, grabTextures);
            }
            if (draw.Pass.Domain != null)
            {
                PrewarmStageBuffers(draw.Pass.Domain, scene, draw, null, isSrp, isForwardBase, isForwardAdd, allowSoft, grabTextures);
            }
            if (draw.InstancedPass is { } rawInst && rawInst.Hull == null && rawInst.Domain == null)
            {
                var instVertex = TryExpandInstancedStageBytecodeCore(rawInst.Vertex);
                var instFragment = TryExpandInstancedStageBytecodeCore(rawInst.Fragment);
                var instGeometry = rawInst.Geometry != null ? TryExpandInstancedStageBytecodeCore(rawInst.Geometry) : null;
                var instUnused = ShaderPreviewRenderer.FindUnusedVertexTransform(rawInst with { Vertex = instVertex, Fragment = instFragment, Geometry = instGeometry });
                PrewarmInstancedStageBuffers(instVertex, scene, draw, instUnused, isSrp, isForwardBase, isForwardAdd, allowSoft, ShaderPreviewProgramKind.Vertex, grabTextures);
                PrewarmInstancedStageBuffers(instFragment, scene, draw, null, isSrp, isForwardBase, isForwardAdd, allowSoft, ShaderPreviewProgramKind.Pixel, grabTextures);
                if (instGeometry != null)
                {
                    PrewarmInstancedStageBuffers(instGeometry, scene, draw, null, isSrp, isForwardBase, isForwardAdd, allowSoft, ShaderPreviewProgramKind.Geometry, grabTextures);
                }
            }
        }

        private static void PrewarmStageBuffers(
            ShaderPreviewStage stage,
            ShaderPreviewScene scene,
            ShaderPreviewDraw draw,
            ShaderPreviewParameter? unusedVertexParameter,
            bool isSrp,
            bool isForwardBase,
            bool isForwardAdd,
            bool allowSoft,
            IReadOnlySet<string>? grabTextures)
        {
            var buffers = GetRdefEnrichedBuffers(stage);
            for (int i = 0; i < buffers.Length; i++)
            {
                _ = GetOrBuildBufferBindingPlan(buffers[i], scene, draw, unusedVertexParameter, isSrp, isForwardBase, isForwardAdd, allowSoft, grabTextures);
            }
        }

        private CompiledStage CompileStage(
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
            bool isForwardAdd = false,
            IReadOnlySet<string>? grabTextures = null,
            ShaderPreviewProgramKind stageKind = ShaderPreviewProgramKind.Vertex,
            PerFramePassDomain passDomain = PerFramePassDomain.Private,
            bool? isLinear = null)
        {
            if (stage.StructuredBuffers.Length != 0 && !isSrp)
            {
                throw new NotSupportedException($"pass '{draw.Pass.PassName}' reads structured buffers");
            }

            bool effectiveLinear = isLinear ?? scene.LinearColorSpace;
            var activeCaptures = grabTextures ?? NoCapturedTextures;
            var stageBuffers = GetRdefEnrichedBuffers(stage);
            var compiledBuffers = new CompiledConstantBuffer[stageBuffers.Length];
            var perDrawList = new List<CompiledConstantBuffer>();
            bool anyNeedsFrameRefresh = false;
            bool anyNeedsInverseWorld = false;
            bool anyNeedsModelView = false;
            bool anyNeedsItmv = false;
            bool allowSoft = scene.PipelineProvider?.AllowSoftUniformFallbacks == true || scene.UniversalPipeline;
            StageCbReadInfo? stageCbReads = null;
            if (stage.Bytecode is { Length: >= 32 } && TryCollectStageCbReadInfo(stage.Bytecode, out var parsedReads))
            {
                stageCbReads = parsedReads;
            }

            for (int i = 0; i < stageBuffers.Length; i++)
            {
                var buffer = stageBuffers[i];
                var plan = GetOrBuildBufferBindingPlan(
                    buffer,
                    scene,
                    draw,
                    unusedVertexParameter,
                    isSrp,
                    isForwardBase,
                    isForwardAdd,
                    allowSoft,
                    grabTextures);
                int alignedSize = plan.AlignedSize;
                var matrixSlotArray = plan.MatrixSlots;
                var vectorSlotArray = plan.VectorSlots;
                var framePatchArray = plan.FramePatchSlots;
                ShaderPreviewBuffer? unifiedBindBuffer = plan.UnifiedBindBuffer;
                bool needsFrameRefresh = plan.NeedsFrameRefresh;
                bool needsInverseWorld = plan.NeedsInverseWorld;
                bool needsModelView = plan.NeedsModelView;
                bool needsItmv = plan.NeedsItmv;
                bool isShadowOrLayerOnly = plan.IsShadowOrLayerOnly;
                bool isPureRenderingLayerOnly = plan.IsPureRenderingLayerOnly;
                // Unity may supply a shared layout for a slot missing from this stage's bytecode.
                // Only prune individual ranges when the stage declares the slot itself.
                if (stageCbReads != null && (matrixSlotArray is { Length: > 0 } || vectorSlotArray is { Length: > 0 })
                    && stageCbReads.IsSlotDeclared(buffer.Slot)
                    && !stageCbReads.IsSlotPotentiallyUnbounded(buffer.Slot))
                {
                    if (matrixSlotArray is { Length: > 0 })
                    {
                        List<PerDrawMatrixSlot>? liveMats = null;
                        bool filteredAny = false;
                        for (int s = 0; s < matrixSlotArray.Length; s++)
                        {
                            var ms = matrixSlotArray[s];
                            bool keep = true;
                            var matParam = FindMatchingParam(buffer.Parameters, ms.Offset, isMatrix: true);
                            if (matParam != null && TryComputeParameterVec4Span(matParam, alignedSize, out int firstV, out int lastV))
                            {
                                keep = stageCbReads.IsRangeRead(buffer.Slot, firstV, lastV);
                            }
                            if (keep)
                            {
                                liveMats?.Add(ms);
                            }
                            else if (!filteredAny)
                            {
                                filteredAny = true;
                                liveMats = new List<PerDrawMatrixSlot>(matrixSlotArray.Length - 1);
                                for (int prev = 0; prev < s; prev++) liveMats.Add(matrixSlotArray[prev]);
                            }
                        }
                        if (filteredAny)
                        {
                            matrixSlotArray = liveMats!.Count == 0 ? null : liveMats.ToArray();
                        }
                    }

                    if (vectorSlotArray is { Length: > 0 })
                    {
                        List<PerDrawVectorSlot>? liveVecs = null;
                        bool filteredAny = false;
                        for (int s = 0; s < vectorSlotArray.Length; s++)
                        {
                            var vs = vectorSlotArray[s];
                            int firstV = vs.Offset >> 4;
                            int lastV = (vs.Offset + 16 * Math.Max(0, vs.ArraySize - 1) + Math.Max(1, (int)vs.Columns) * 4 - 1) >> 4;
                            bool keep = stageCbReads.IsRangeRead(buffer.Slot, firstV, lastV);
                            if (keep)
                            {
                                liveVecs?.Add(vs);
                            }
                            else if (!filteredAny)
                            {
                                filteredAny = true;
                                liveVecs = new List<PerDrawVectorSlot>(vectorSlotArray.Length - 1);
                                for (int prev = 0; prev < s; prev++) liveVecs.Add(vectorSlotArray[prev]);
                            }
                        }
                        if (filteredAny)
                        {
                            vectorSlotArray = liveVecs!.Count == 0 ? null : liveVecs.ToArray();
                        }
                    }

                    needsInverseWorld = false;
                    needsModelView = false;
                    needsItmv = false;
                    if (matrixSlotArray != null)
                    {
                        for (int s = 0; s < matrixSlotArray.Length; s++)
                        {
                            var mk = matrixSlotArray[s].Kind;
                            needsInverseWorld |= mk == PerDrawMatrixKind.WorldToObject;
                            needsModelView |= mk is PerDrawMatrixKind.ModelView or PerDrawMatrixKind.ModelViewProjection or PerDrawMatrixKind.InverseTransposeModelView;
                            needsItmv |= mk == PerDrawMatrixKind.InverseTransposeModelView;
                        }
                    }
                    isShadowOrLayerOnly = (matrixSlotArray == null || matrixSlotArray.Length == 0)
                        && vectorSlotArray is { Length: > 0 }
                        && vectorSlotArray.All(static v => v.Kind is PerDrawVectorKind.MainLightShadowParams or PerDrawVectorKind.RenderingLayer);
                    isPureRenderingLayerOnly = !needsFrameRefresh
                        && (matrixSlotArray == null || matrixSlotArray.Length == 0)
                        && vectorSlotArray is { Length: > 0 }
                        && vectorSlotArray.All(static v => v.Kind == PerDrawVectorKind.RenderingLayer);
                }
                var bufferParams = buffer.Parameters;

                CompiledConstantBuffer compiled;
                if (matrixSlotArray is { Length: > 0 } || vectorSlotArray is { Length: > 0 })
                {
                    var pureGlobalKey = isShadowOrLayerOnly
                        ? TryBuildPureGlobalKey(buffer, alignedSize, scene, draw, unusedVertexParameter,
                            passDomain, effectiveLinear, isForwardBase, isForwardAdd, allowSoft, grabTextures)
                        : null;

                    if (isShadowOrLayerOnly && pureGlobalKey != null)
                    {
                        if (!_sharedShadowLayerGroups.TryGetValue(pureGlobalKey, out var slGroup))
                        {
                            var slBase = new byte[alignedSize];
                            var slScratch = new byte[alignedSize];
                            if (!needsFrameRefresh)
                            {
                                ShaderPreviewService.BindConstantsInto(
                                    slBase,
                                    scene,
                                    probeDraw,
                                    buffer,
                                    NumericsMatrix4x4.Identity,
                                    ProbeProjection,
                                    NumericsVector3.Zero,
                                    ProbeTargetSize,
                                    activeCaptures,
                                    0f,
                                    0f,
                                    null,
                                    null,
                                    null,
                                    null,
                                    unusedVertexParameter);
                            }
                            slGroup = new SharedShadowLayerBufferGroup(slBase, slScratch);
                            _sharedShadowLayerGroups.Add(pureGlobalKey, slGroup);
                        }

                        compiled = new CompiledConstantBuffer(
                            buffer,
                            buffer.Slot,
                            BufferUpdateFrequency.PerDraw,
                            needsFrameRefresh,
                            gpuBuffer: default,
                            slGroup.BaseData,
                            slGroup.ScratchData,
                            matrixSlotArray,
                            vectorSlotArray,
                            framePatchArray,
                            needsInverseWorld,
                            needsModelView,
                            needsItmv,
                            unifiedBindBuffer,
                            sharedShadowLayer: slGroup);
                        perDrawList.Add(compiled);
                    }
                    else if (!isShadowOrLayerOnly && TryExtractPureGlobalSpecs(buffer, scene, draw, unusedVertexParameter, passDomain, grabTextures,
                        out var spSpecs, out bool spHasCamOrGrabTex, out bool spHasUnusedVertex))
                    {
                        var lightsArray = scene.Lights.Count == 0
                            ? Array.Empty<ShaderPreviewLight>()
                            : scene.Lights as ShaderPreviewLight[] ?? scene.Lights.ToArray();
                        var bucketKey = new SharedPerDrawBucketKey(
                            passDomain,
                            buffer.Name,
                            alignedSize,
                            scene.PipelineKind,
                            scene.PipelineProvider?.GetType(),
                            scene.Geometry,
                            scene.UniversalPipeline,
                            effectiveLinear,
                            scene.SerializedShader,
                            isForwardBase,
                            isForwardAdd,
                            allowSoft,
                            scene.AmbientLinear,
                            draw.Light,
                            lightsArray);

                        bool canMergeSubsets = !spHasCamOrGrabTex && !spHasUnusedVertex;
                        var paramEntries = new List<SharedPerDrawParamEntry>(spSpecs.Length);
                        int specIdx = 0;
                        for (int pIdx = 0; pIdx < bufferParams.Length; pIdx++)
                        {
                            var param = bufferParams[pIdx];
                            if (ReferenceEquals(param, unusedVertexParameter))
                            {
                                continue;
                            }
                            var spec = spSpecs[specIdx++];
                            if (!TryGetParamByteRange(in spec, alignedSize, out int pStart, out int pEnd))
                            {
                                canMergeSubsets = false;
                            }
                            PerDrawMatrixSlot? pMatrix = null;
                            PerDrawVectorSlot? pVector = null;
                            FramePatchSlot? pPatch = null;
                            bool pIsPatched = false;
                            if (TryClassifyPerDrawMatrix(param, alignedSize, allowSoft, isForwardAdd, out var mKind))
                            {
                                pMatrix = new PerDrawMatrixSlot(param.Offset, (byte)param.Rows, (byte)param.Columns, mKind);
                            }
                            else if (TryClassifyPerDrawVector(param, alignedSize, isSrp, isForwardBase, isForwardAdd, out var vKind))
                            {
                                pVector = new PerDrawVectorSlot(param.Offset, (byte)param.Columns, param.ArraySize, vKind);
                            }
                            else if (TryClassifyFramePatch(param, alignedSize, scene, out var fpKind))
                            {
                                pPatch = new FramePatchSlot(param, fpKind);
                                pIsPatched = true;
                            }

                            if (canMergeSubsets)
                            {
                                for (int prev = 0; prev < paramEntries.Count; prev++)
                                {
                                    var prevEntry = paramEntries[prev];
                                    if (pStart < prevEntry.End && prevEntry.Start < pEnd && spec != prevEntry.Spec)
                                    {
                                        canMergeSubsets = false;
                                        break;
                                    }
                                }
                            }
                            paramEntries.Add(new SharedPerDrawParamEntry(spec, param, pStart, pEnd, pMatrix, pVector, pPatch, pIsPatched));
                        }

                        if (!_sharedPerDrawBuffers.TryGetValue(bucketKey, out var bucketList))
                        {
                            bucketList = [];
                            _sharedPerDrawBuffers.Add(bucketKey, bucketList);
                        }

                        SharedPerDrawBufferEntry? sharedPerDraw = null;
                        if (canMergeSubsets)
                        {
                            for (int bIdx = 0; bIdx < bucketList.Count; bIdx++)
                            {
                                if (bucketList[bIdx].IsCompatibleWith(paramEntries))
                                {
                                    sharedPerDraw = bucketList[bIdx];
                                    break;
                                }
                            }
                        }
                        else
                        {
                            for (int bIdx = 0; bIdx < bucketList.Count; bIdx++)
                            {
                                if (!bucketList[bIdx].CanMerge && bucketList[bIdx].HasExactSpecs(paramEntries))
                                {
                                    sharedPerDraw = bucketList[bIdx];
                                    break;
                                }
                            }
                        }

                        if (sharedPerDraw != null)
                        {
                            if (canMergeSubsets && sharedPerDraw.MergeFrom(paramEntries, needsFrameRefresh))
                            {
                                sharedPerDraw.LastUploadedDrawSeq = 0;
                                if (sharedPerDraw.NeedsFrameRefresh)
                                {
                                    sharedPerDraw.BaseLastUpdatedFrameId = 0;
                                }
                                else
                                {
                                    ShaderPreviewService.BindConstantsInto(
                                        sharedPerDraw.BaseData,
                                        scene,
                                        probeDraw,
                                        sharedPerDraw.MergedBuffer,
                                        NumericsMatrix4x4.Identity,
                                        ProbeProjection,
                                        NumericsVector3.Zero,
                                        ProbeTargetSize,
                                        activeCaptures,
                                        0f,
                                        0f,
                                        null,
                                        null,
                                        null,
                                        null,
                                        unusedVertexParameter: null);
                                }
                            }
                        }
                        else
                        {
                            var spBase = new byte[alignedSize];
                            var spScratch = new byte[alignedSize];
                            sharedPerDraw = new SharedPerDrawBufferEntry(
                                buffer.Name,
                                buffer.Slot,
                                alignedSize,
                                spBase,
                                spScratch,
                                gpuBuffer: default,
                                canMergeSubsets,
                                needsFrameRefresh,
                                paramEntries);
                            if (!needsFrameRefresh)
                            {
                                ShaderPreviewService.BindConstantsInto(
                                    spBase,
                                    scene,
                                    probeDraw,
                                    sharedPerDraw.MergedBuffer,
                                    NumericsMatrix4x4.Identity,
                                    ProbeProjection,
                                    NumericsVector3.Zero,
                                    ProbeTargetSize,
                                    activeCaptures,
                                    0f,
                                    0f,
                                    null,
                                    null,
                                    null,
                                    null,
                                    unusedVertexParameter: null);
                            }
                            sharedPerDraw.GpuBuffer = _device.CreateBuffer<byte>(spBase, PreviewBufferKind.Constant, mutable: true);
                            bucketList.Add(sharedPerDraw);
                        }

                        compiled = new CompiledConstantBuffer(
                            buffer,
                            buffer.Slot,
                            BufferUpdateFrequency.PerDraw,
                            needsFrameRefresh,
                            sharedPerDraw.GpuBuffer,
                            sharedPerDraw.BaseData,
                            sharedPerDraw.ScratchData,
                            matrixSlotArray,
                            vectorSlotArray,
                            framePatchArray,
                            needsInverseWorld,
                            needsModelView,
                            needsItmv,
                            unifiedBindBuffer,
                            sharedPerDraw: sharedPerDraw);
                        perDrawList.Add(compiled);
                    }
                    else
                    {
                        var baseData = new byte[alignedSize];
                        if (!needsFrameRefresh)
                        {
                            ShaderPreviewService.BindConstantsInto(
                                baseData,
                                scene,
                                probeDraw,
                                buffer,
                                NumericsMatrix4x4.Identity,
                                ProbeProjection,
                                NumericsVector3.Zero,
                                ProbeTargetSize,
                                activeCaptures,
                                0f,
                                0f,
                                null,
                                null,
                                null,
                                null,
                                unusedVertexParameter);
                        }

                        var scratchData = new byte[alignedSize];
                        if (isPureRenderingLayerOnly)
                        {
                            for (int s = 0; s < vectorSlotArray!.Length; s++)
                            {
                                WriteUInt32VectorRaw(baseData, vectorSlotArray[s].Offset, vectorSlotArray[s].Columns, 1u);
                            }
                        }

                        GpuBufferHandle gpuBuf;
                        if (!isShadowOrLayerOnly && passDomain != PerFramePassDomain.Private)
                        {
                            gpuBuf = GetOrCreateSharedDynamicPerDrawBuffer(stageKind, buffer.Slot, alignedSize);
                        }
                        else
                        {
                            gpuBuf = _device.CreateBuffer<byte>(baseData, PreviewBufferKind.Constant, mutable: true);
                            ownedConstantBuffers.Add(gpuBuf);
                        }

                        compiled = new CompiledConstantBuffer(
                            buffer,
                            buffer.Slot,
                            BufferUpdateFrequency.PerDraw,
                            needsFrameRefresh,
                            gpuBuf,
                            baseData,
                            scratchData,
                            matrixSlotArray,
                            vectorSlotArray,
                            framePatchArray,
                            needsInverseWorld,
                            needsModelView,
                            needsItmv,
                            unifiedBindBuffer);
                        if (isPureRenderingLayerOnly)
                        {
                            compiled.HasUploadedStaticState = true;
                            compiled.LastUploadedRenderingLayerMask = 1u;
                        }
                        perDrawList.Add(compiled);
                    }
                }
                else if (needsFrameRefresh)
                {
                    var pureGlobalKey = TryBuildPureGlobalKey(buffer, alignedSize, scene, draw, unusedVertexParameter,
                        passDomain, effectiveLinear, isForwardBase, isForwardAdd, allowSoft, grabTextures);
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
                            buffer,
                            buffer.Slot,
                            BufferUpdateFrequency.PerFrame,
                            needsFrameRefresh: true,
                            sharedEntry.GpuBuffer,
                            baseData: null,
                            sharedEntry.ScratchData,
                            perDrawMatrices: null,
                            perDrawVectors: null,
                            framePatchArray,
                            needsInverseWorld: false,
                            needsModelView: false,
                            needsInverseTransposeModelView: false,
                            unifiedBindBuffer,
                            sharedPerFrame: sharedEntry);
                    }
                    else
                    {
                        var scratchData = new byte[alignedSize];
                        var gpuBuf = _device.CreateBuffer<byte>(scratchData, PreviewBufferKind.Constant, mutable: true);
                        ownedConstantBuffers.Add(gpuBuf);
                        compiled = new CompiledConstantBuffer(
                            buffer,
                            buffer.Slot,
                            BufferUpdateFrequency.PerFrame,
                            needsFrameRefresh: true,
                            gpuBuf,
                            baseData: null,
                            scratchData,
                            perDrawMatrices: null,
                            perDrawVectors: null,
                            framePatchArray,
                            needsInverseWorld: false,
                            needsModelView: false,
                            needsInverseTransposeModelView: false,
                            unifiedBindBuffer);
                    }
                }
                else
                {
                    var staticData = ShaderPreviewService.BindConstants(
                        scene,
                        probeDraw,
                        buffer,
                        NumericsMatrix4x4.Identity,
                        ProbeProjection,
                        NumericsVector3.Zero,
                        ProbeTargetSize,
                        activeCaptures,
                        0f,
                        0f,
                        null,
                        null,
                        null,
                        null,
                        unusedVertexParameter);
                    var gpuBuf = GetOrCreateSharedStaticConstantBuffer(staticData);
                    compiled = new CompiledConstantBuffer(
                        buffer,
                        buffer.Slot,
                        BufferUpdateFrequency.Static,
                        needsFrameRefresh: false,
                        gpuBuf,
                        baseData: null,
                        scratchData: null,
                        perDrawMatrices: null,
                        perDrawVectors: null,
                        framePatches: null,
                        needsInverseWorld: false,
                        needsModelView: false,
                        needsInverseTransposeModelView: false);
                }

                compiledBuffers[i] = compiled;
                anyNeedsFrameRefresh |= needsFrameRefresh;
                anyNeedsInverseWorld |= needsInverseWorld;
                anyNeedsModelView |= needsModelView;
                anyNeedsItmv |= needsItmv;
            }

            bool usesDynamicPerDrawTextures = false;
            var compiledTextures = new CompiledTextureBinding[stage.Textures.Length];
            for (int i = 0; i < stage.Textures.Length; i++)
            {
                var binding = stage.Textures[i];
                string name = draw.TextureSource(binding.Name);
                if (grabTextures != null && grabTextures.Contains(name))
                {
                    compiledTextures[i] = new CompiledTextureBinding(
                        binding.Slot,
                        binding.SamplerSlot,
                        DynamicTextureKind.CameraOpaque,
                        StaticTexture: default);
                }
                else if (scene.CameraTextures.Contains(name))
                {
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
                        : name.Equals("_CameraDepthNormalsTexture", StringComparison.Ordinal)
                            ? DynamicTextureKind.BuiltInCameraDepthNormals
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
                        compiledTextures[i] = new CompiledTextureBinding(
                            binding.Slot,
                            binding.SamplerSlot,
                            urpDynKind,
                            StaticTexture: gpuTex);
                    }
                }
                else
                {
                    var dynKind = ClassifyDynamicTexture(name, binding.Dimension, scene.PipelineKind);
                    if (isForwardAdd && !isSrp && binding.Dimension == ShaderPreviewTextureDimension.Texture2D)
                    {
                        if (string.Equals(name, "_LightTexture0", StringComparison.Ordinal))
                        {
                            dynKind = DynamicTextureKind.ForwardAddLightCookie;
                        }
                        else if (string.Equals(name, "_LightTextureB0", StringComparison.Ordinal))
                        {
                            dynKind = DynamicTextureKind.ForwardAddRadialLut;
                        }
                    }
                    ShaderPreviewRenderer.GpuTexture gpuTex = default;
                    if (!materialTextures.TryGetValue(name, out gpuTex))
                    {
                        if (scene.Textures.TryGetValue(name, out var texture))
                        {
                            gpuTex = GetOrUploadSharedTexture(texture, name);
                            materialTextures.Add(name, gpuTex);
                        }
                        else if (dynKind is not (DynamicTextureKind.SpecCube1
                            or DynamicTextureKind.ForwardAddLightCookie
                            or DynamicTextureKind.ForwardAddRadialLut
                            or DynamicTextureKind.ScreenSpaceShadowMap
                            or DynamicTextureKind.DynamicLightmap
                            or DynamicTextureKind.DynamicLightmapDir
                            or DynamicTextureKind.ProbeVolumeSH
                            or DynamicTextureKind.ApvResIndex
                            or DynamicTextureKind.ApvResCellIndices
                            or DynamicTextureKind.ApvResL0L1Rx
                            or DynamicTextureKind.ApvResL1GL1Ry
                            or DynamicTextureKind.ApvResL1BL1Rz
                            or DynamicTextureKind.ApvResValidity
                            or DynamicTextureKind.ApvResSkyOcclusion
                            or DynamicTextureKind.ApvResSkyShadingDirectionIndices))
                        {
                            throw new InvalidDataException($"Texture '{binding.Name}' is unavailable in the scene.");
                        }
                    }

                    if (dynKind is DynamicTextureKind.SpecCube0 or DynamicTextureKind.SpecCube1
                        or DynamicTextureKind.Lightmap or DynamicTextureKind.LightmapDir or DynamicTextureKind.ShadowMask
                        or DynamicTextureKind.DynamicLightmap or DynamicTextureKind.DynamicLightmapDir
                        or DynamicTextureKind.ProbeVolumeSH
                        or DynamicTextureKind.ForwardAddLightCookie or DynamicTextureKind.ForwardAddRadialLut)
                    {
                        usesDynamicPerDrawTextures = true;
                    }

                    compiledTextures[i] = new CompiledTextureBinding(
                        binding.Slot,
                        binding.SamplerSlot,
                        dynKind,
                        StaticTexture: gpuTex);
                }
            }

            bool sceneReversedZ = scene.SerializedShader
                || scene.UniversalPipeline
                || scene.PipelineKind is RenderPipelineKind.Urp or RenderPipelineKind.Hdrp;
            var compiledSamplers = new CompiledSamplerBinding[stage.InlineSamplers.Length];
            for (int i = 0; i < stage.InlineSamplers.Length; i++)
            {
                var binding = stage.InlineSamplers[i];
                ShaderPreviewDepth comparisonFunc = ShaderPreviewDepth.LEqual;
                bool borderZero = false;
                if (binding.IsComparison)
                {
                    if (sceneReversedZ)
                    {
                        comparisonFunc = binding.CompareMode switch
                        {
                            (int)ShaderPreviewDepth.Greater => ShaderPreviewDepth.Greater,
                            (int)ShaderPreviewDepth.GEqual => ShaderPreviewDepth.GEqual,
                            (int)ShaderPreviewDepth.Less => ShaderPreviewDepth.Greater,
                            1 or (int)ShaderPreviewDepth.LEqual => ShaderPreviewDepth.GEqual,
                            (int)ShaderPreviewDepth.Equal or (int)ShaderPreviewDepth.NotEqual or (int)ShaderPreviewDepth.Always => (ShaderPreviewDepth)binding.CompareMode,
                            _ => ShaderPreviewDepth.GEqual
                        };
                        borderZero = true;
                    }
                    else
                    {
                        comparisonFunc = binding.CompareMode switch
                        {
                            1 => ShaderPreviewDepth.LEqual,
                            >= 2 and <= 8 => (ShaderPreviewDepth)binding.CompareMode,
                            _ => ShaderPreviewDepth.LEqual
                        };
                        borderZero = false;
                    }
                }
                var settings = (binding.Filter, binding.Wrap, binding.IsComparison, comparisonFunc, borderZero);
                if (!_inlineSamplers.TryGetValue(settings, out var sampler))
                {
                    sampler = _device.CreateSampler(new PreviewSamplerDesc(
                        binding.Filter,
                        binding.Wrap,
                        Comparison: binding.IsComparison,
                        ComparisonFunc: comparisonFunc,
                        BorderZero: borderZero));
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
                if (!boundSbSlots.Add(binding.Slot))
                {
                    continue;
                }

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
                            decl.Slot,
                            decl.Stride,
                            DynamicStructuredKind.None,
                            GetOrCreateDefaultStructuredBuffer(decl.Stride > 0 ? decl.Stride : 16)));
                    }
                }
            }

            return new CompiledStage(
                compiledBuffers,
                perDrawList.ToArray(),
                compiledTextures,
                compiledSamplers,
                structuredList.ToArray(),
                anyNeedsFrameRefresh,
                anyNeedsInverseWorld,
                anyNeedsModelView,
                anyNeedsItmv,
                usesDynamicPerDrawTextures,
                usesForwardPlusBuffers);
        }
    }
}
