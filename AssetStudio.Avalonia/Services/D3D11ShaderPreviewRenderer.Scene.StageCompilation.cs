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
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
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

            bool effectiveLinear = isLinear ?? (isSrp || scene.LinearColorSpace);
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
                    if (ReferenceEquals(param, unusedVertexParameter))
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
                                if (!ReferenceEquals(bufferParams[prev], unusedVertexParameter))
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

                CompiledConstantBuffer compiled;
                if (matrixSlots is { Count: > 0 } || vectorSlots is { Count: > 0 })
                {
                    var matrixSlotArray = matrixSlots?.ToArray();
                    var vectorSlotArray = vectorSlots?.ToArray();
                    var framePatchArray = framePatchSlots?.ToArray();
                    bool isShadowOrLayerOnly = (matrixSlotArray == null || matrixSlotArray.Length == 0)
                        && vectorSlotArray is { Length: > 0 }
                        && vectorSlotArray.All(static v => v.Kind is PerDrawVectorKind.MainLightShadowParams or PerDrawVectorKind.RenderingLayer);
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
                        bool isPureRenderingLayerOnly = !needsFrameRefresh
                            && (matrixSlotArray == null || matrixSlotArray.Length == 0)
                            && vectorSlotArray is { Length: > 0 }
                            && vectorSlotArray.All(static v => v.Kind == PerDrawVectorKind.RenderingLayer);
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
                            framePatchSlots?.ToArray(),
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
                            framePatchSlots?.ToArray(),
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
                    var gpuBuf = _device.CreateBuffer<byte>(staticData, PreviewBufferKind.Constant, mutable: false);
                    ownedConstantBuffers.Add(gpuBuf);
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
                    if (!isSrp)
                    {
                        throw new NotSupportedException($"texture '{binding.Name}' is provided by the camera");
                    }
                    var kind = !ShaderPreviewService.IsCameraDepthInput(name) ? DynamicTextureKind.CameraOpaque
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
                            throw new InvalidDataException($"Texture '{binding.Name}' is unavailable in the scene.");
                        }
                    }

                    if (dynKind is DynamicTextureKind.SpecCube0 or DynamicTextureKind.SpecCube1
                        or DynamicTextureKind.Lightmap or DynamicTextureKind.LightmapDir or DynamicTextureKind.ShadowMask)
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

            var compiledSamplers = new CompiledSamplerBinding[stage.InlineSamplers.Length];
            for (int i = 0; i < stage.InlineSamplers.Length; i++)
            {
                var binding = stage.InlineSamplers[i];
                var settings = (binding.Filter, binding.Wrap, binding.IsComparison);
                if (!_inlineSamplers.TryGetValue(settings, out var sampler))
                {
                    // Reversed-Z scene rendering requires GEqual + BorderZero for shadow comparison samplers.
                    sampler = _device.CreateSampler(new PreviewSamplerDesc(
                        binding.Filter,
                        binding.Wrap,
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
                    sbHandle = GetOrCreateNamedStructuredBuffer(binding.Name, sbData, declaredStride);
                }
                else
                {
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
