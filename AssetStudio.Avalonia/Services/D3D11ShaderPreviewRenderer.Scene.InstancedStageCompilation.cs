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
using AssetStudio.Avalonia.Services.Vulkan;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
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
                int alignedSize = (buffer.Size + 15) & ~15;
                var rawInstArrays = buffer.InstancedArrays;
                bool hasRawInstArrays = rawInstArrays is { Length: > 0 };

                if (hasRawInstArrays && alignedSize > CbRingMaxSliceBytes)
                {
                    analysis.Rejected = true;
                    return null!;
                }

                List<CompiledInstancedArrayPlan>? dynamicArrayPlans = null;
                List<CompiledInstancedArrayPlan>? uniformArrayPlans = null;
                bool cbNeedsInverseWorld = false;
                bool cbNeedsModelView = false;
                bool cbNeedsItmv = false;
                int cbMaxBatch = 511;

                if (hasRawInstArrays)
                {
                    for (int a = 0; a < rawInstArrays.Length; a++)
                    {
                        var arr = rawInstArrays[a];
                        if (arr.BaseOffset < 0 || arr.ElementStride <= 0 || arr.MaxInstances < 2 || arr.BaseOffset + arr.ElementStride > alignedSize)
                        {
                            analysis.Rejected = true;
                            return null!;
                        }

                        int maxForArr = Math.Min(511, Math.Min(arr.MaxInstances, (Math.Min(alignedSize, CbRingMaxSliceBytes) - arr.BaseOffset) / arr.ElementStride));
                        if (maxForArr < 2)
                        {
                            analysis.Rejected = true;
                            return null!;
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
                                    case "unity_MatrixPreviousM":
                                        matKind = InstancedFieldKind.ObjectToWorld;
                                        break;
                                    case "_World2Object":
                                    case "unity_WorldToObject":
                                    case "unity_MatrixPreviousMI":
                                        matKind = InstancedFieldKind.WorldToObject;
                                        cbNeedsInverseWorld = true;
                                        break;
                                    case "glstate_matrix_modelview0":
                                    case "unity_MatrixMV":
                                        matKind = InstancedFieldKind.ModelView;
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
                                        analysis.Rejected = true;
                                        return null!;
                                }

                                if (member.ArraySize != 1 || member.Type is not (0 or 3)
                                    || member.Rows is < 1 or > 4 || member.Columns is < 1 or > 4
                                    || (!allowSoft && (member.Rows != 4 || member.Columns != 4))
                                    || member.RelativeOffset < 0 || member.RelativeOffset + member.Rows * 16 > arr.ElementStride)
                                {
                                    analysis.Rejected = true;
                                    return null!;
                                }

                                if (stageKind == ShaderPreviewProgramKind.Vertex)
                                {
                                    analysis.VertexHasInstancedTransform = true;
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
                                    analysis.Rejected = true;
                                    return null!;
                                }

                                InstancedFieldKind? vecKind = canonical switch
                                {
                                    "unity_WorldTransformParams" => InstancedFieldKind.WorldTransformParams,
                                    "unity_RenderingLayer" when isSrp => InstancedFieldKind.RenderingLayer,
                                    "unity_LightmapST" => InstancedFieldKind.LightmapST,
                                    _ => null
                                };

                                if (vecKind is { } vk)
                                {
                                    if (member.ArraySize != 1 || member.Rows != 1 || member.Columns is < 1 or > 4
                                        || member.RelativeOffset < 0 || member.RelativeOffset + member.Columns * 4 > arr.ElementStride)
                                    {
                                        analysis.Rejected = true;
                                        return null!;
                                    }

                                    if (vk == InstancedFieldKind.RenderingLayer) analysis.HasPerInstanceRenderingLayer = true;
                                    else if (vk == InstancedFieldKind.LightmapST) analysis.HasPerInstanceLightmapST = true;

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

                        var template = new byte[arr.ElementStride];
                        if (fields is { Count: > 0 })
                        {
                            bool fullyOverwritten = contiguousCoverage && coveredBytes == arr.ElementStride;
                            dynamicArrayPlans ??= [];
                            dynamicArrayPlans.Add(new CompiledInstancedArrayPlan(
                                arr.BaseOffset, arr.ElementStride, maxForArr, template, fullyOverwritten, fields.ToArray()));
                        }
                        else
                        {
                            uniformArrayPlans ??= [];
                            uniformArrayPlans.Add(new CompiledInstancedArrayPlan(
                                arr.BaseOffset, arr.ElementStride, maxForArr, template, fullyOverwritten: false, Array.Empty<InstancedFieldSlot>()));
                        }
                    }

                    if (cbMaxBatch < analysis.MaxBatchInstances)
                    {
                        analysis.MaxBatchInstances = cbMaxBatch;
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
                    if (ReferenceEquals(param, unusedVertexParameter))
                    {
                        continue;
                    }

                    if (hasRawInstArrays && IsParamInsideInstancedArrays(param, rawInstArrays))
                    {
                        if (!IsHandledDynamicInstancedParam(param, dynamicArrayPlans)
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
                            // A non-instanced live per-object transform matrix in any stage would read instance 0 for all instances.
                            analysis.Rejected = true;
                            return null!;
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
                                analysis.HasScalarRenderingLayer = true;
                                break;
                            case PerDrawVectorKind.LightmapST:
                                analysis.HasScalarLightmapST = true;
                                break;
                            case PerDrawVectorKind.LightData:
                            case PerDrawVectorKind.LightIndices:
                                analysis.HasScalarUrpLightIndices = true;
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
                                analysis.HasScalarBuiltInVertexLights = true;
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

                var dynArrs = dynamicArrayPlans?.ToArray();
                var uniArrs = uniformArrayPlans?.ToArray();
                var matSlotArr = matrixSlots?.ToArray();
                var vecSlotArr = vectorSlots?.ToArray();
                var patchSlotArr = framePatchSlots?.ToArray();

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
                    var gpuBuf = _device.CreateBuffer<byte>(staticData, PreviewBufferKind.Constant, mutable: false);
                    ownedConstantBuffers.Add(gpuBuf);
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
