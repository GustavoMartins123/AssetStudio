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
        private enum InstancedFieldKind : byte
        {
            ObjectToWorld,
            WorldToObject,
            ModelView,
            ModelViewProjection,
            InverseTransposeModelView,
            WorldTransformParams,
            RenderingLayer,
            LightmapST
        }

        private readonly record struct InstancedFieldSlot(
            int RelativeOffset,
            byte Rows,
            byte Columns,
            byte ParamType,
            InstancedFieldKind Kind);

        private sealed class CompiledInstancedArrayPlan(
            int baseOffset,
            int elementStride,
            int maxInstances,
            byte[] element0Template,
            bool fullyOverwritten,
            InstancedFieldSlot[] dynamicFields)
        {
            public int BaseOffset { get; } = baseOffset;
            public int ElementStride { get; } = elementStride;
            public int MaxInstances { get; } = maxInstances;
            public byte[] Element0Template { get; } = element0Template;
            public bool FullyOverwritten { get; } = fullyOverwritten;
            public InstancedFieldSlot[] DynamicFields { get; } = dynamicFields;
        }

        private readonly record struct DrawCallInstanceCountSlot(int Offset, byte ParamType);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool CanUseCbRingForInstancedBuffer(CompiledConstantBuffer cb) =>
            cb.HasInstancedDynamicArrays
            || (cb.InstanceCountSlot.HasValue && cb.BaseData != null && cb.BaseData.Length > 0 && AlignCbRingSize(cb.BaseData.Length) <= CbRingMaxSliceBytes)
            || CanUseCbRingForBuffer(cb);

        private int ComputeInstancedBufferSliceBytes(CompiledConstantBuffer cb, int instanceCount)
        {
            int maxEnd = cb.InstancedStaticPrefixEnd;
            if (cb.InstanceCountSlot is { } countSlot)
            {
                maxEnd = Math.Max(maxEnd, countSlot.Offset + sizeof(uint));
            }
            if (cb.InstancedArrays is { Length: > 0 } dynArrays)
            {
                for (int a = 0; a < dynArrays.Length; a++)
                {
                    var arr = dynArrays[a];
                    int end = arr.BaseOffset + instanceCount * arr.ElementStride;
                    if (end > maxEnd) maxEnd = end;
                }
            }
            if (cb.UniformInstancedArrays is { Length: > 0 } uniArrays)
            {
                for (int a = 0; a < uniArrays.Length; a++)
                {
                    var arr = uniArrays[a];
                    int end = arr.BaseOffset + instanceCount * arr.ElementStride;
                    if (end > maxEnd) maxEnd = end;
                }
            }
            int clamped = Math.Min(cb.InstancedAlignedSize, Math.Max(16, maxEnd));
            return Math.Min(CbRingMaxSliceBytes, AlignCbRingSize(clamped));
        }

        private static void ReplicateUniformInstancedArrays(Span<byte> dest, CompiledInstancedArrayPlan[] uniformArrays)
        {
            for (int a = 0; a < uniformArrays.Length; a++)
            {
                var arr = uniformArrays[a];
                int stride = arr.ElementStride;
                int baseOffset = arr.BaseOffset;
                if (baseOffset < 0 || stride <= 0 || baseOffset + stride > dest.Length)
                {
                    continue;
                }
                var elem0 = dest.Slice(baseOffset, stride);
                elem0.CopyTo(arr.Element0Template);
                int maxCopy = Math.Min(arr.MaxInstances, (dest.Length - baseOffset) / stride);
                for (int i = 1; i < maxCopy; i++)
                {
                    elem0.CopyTo(dest.Slice(baseOffset + i * stride, stride));
                }
            }
        }

        private void RefreshInstancedDynamicBufferBaseData(
            CompiledConstantBuffer cb,
            ShaderPreviewScene scene,
            CompiledPass compiledPass,
            ShaderPreviewParameter? unusedVertexParameter,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            IReadOnlySet<string> activeCaptures,
            float time,
            float deltaTime,
            long frameId,
            SceneFrameContext frameCtx)
        {
            var scratch = _instancedCompileScratch.AsSpan(0, cb.InstancedAlignedSize);
            PackConstantBufferForFrame(scratch, cb, scene, compiledPass.FrameDraw,
                view, projection, eye, width, height, activeCaptures, time, deltaTime, frameCtx, unusedVertexParameter);
            if (cb.InstancedStaticPrefixEnd > 0 && cb.BaseData != null)
            {
                scratch[..Math.Min(cb.InstancedStaticPrefixEnd, cb.BaseData.Length)].CopyTo(cb.BaseData);
            }
            if (cb.InstancedArrays is { Length: > 0 } dynArrays)
            {
                for (int a = 0; a < dynArrays.Length; a++)
                {
                    var arr = dynArrays[a];
                    scratch.Slice(arr.BaseOffset, arr.ElementStride).CopyTo(arr.Element0Template);
                }
            }
            if (cb.UniformInstancedArrays is { Length: > 0 } uniArrays)
            {
                for (int a = 0; a < uniArrays.Length; a++)
                {
                    var arr = uniArrays[a];
                    scratch.Slice(arr.BaseOffset, arr.ElementStride).CopyTo(arr.Element0Template);
                }
            }
            cb.LastUpdatedFrameId = frameId;
        }

        private int MeasureInstancedStageCbRingBytes(CompiledStage stage, int instanceCount)
        {
            var perDraw = stage.PerDrawBuffers;
            int total = 0;
            for (int i = 0; i < perDraw.Length; i++)
            {
                var cb = perDraw[i];
                if (cb.HasInstancedDynamicArrays)
                {
                    total += ComputeInstancedBufferSliceBytes(cb, instanceCount);
                }
                else if (CanUseCbRingForInstancedBuffer(cb))
                {
                    total += AlignCbRingSize(cb.BaseData!.Length);
                }
            }
            return total;
        }

        private int MeasureInstancedPassCbRingBytes(CompiledPass instPass, bool includeFragment, int instanceCount)
        {
            int total = MeasureInstancedStageCbRingBytes(instPass.Vertex, instanceCount);
            if (includeFragment)
            {
                total += MeasureInstancedStageCbRingBytes(instPass.Fragment, instanceCount);
            }
            if (instPass.Geometry != null)
            {
                total += MeasureInstancedStageCbRingBytes(instPass.Geometry, instanceCount);
            }
            return total;
        }

        private void PopulateInstancedBatchMatrixCaches(
            ReadOnlySpan<Scene3DShaderDraw> items,
            int startIndex,
            int instanceCount,
            bool isMirrored,
            ReadOnlySpan<int> indexMap = default)
        {
            for (int i = 0; i < instanceCount; i++)
            {
                int itemIdx = indexMap.IsEmpty ? startIndex + i : indexMap[startIndex + i];
                _instancedBatchMatrixScratch[i] = new DrawMatrixCache
                {
                    World = items[itemIdx].WorldUnity,
                    IsMirrored = isMirrored
                };
            }
        }

        private void PackInstancedBufferInto(
            Span<byte> dest,
            CompiledConstantBuffer cb,
            ReadOnlySpan<Scene3DShaderDraw> items,
            int startIndex,
            int instanceCount,
            bool isMirrored,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            SceneFrameContext frameCtx,
            ref DrawContext firstDrawCtx,
            bool isLinear,
            ReadOnlySpan<int> indexMap = default)
        {
            if (cb.InstancedStaticPrefixEnd > 0 && cb.BaseData != null)
            {
                int copyLen = Math.Min(cb.InstancedStaticPrefixEnd, Math.Min(cb.BaseData.Length, dest.Length));
                cb.BaseData.AsSpan(0, copyLen).CopyTo(dest);
            }
            else if (!cb.HasInstancedDynamicArrays && cb.BaseData != null)
            {
                int copyLen = Math.Min(cb.BaseData.Length, dest.Length);
                cb.BaseData.AsSpan(0, copyLen).CopyTo(dest);
            }

            if (cb.PerDrawVectors is { Length: > 0 } vectorSlots)
            {
                for (int s = 0; s < vectorSlots.Length; s++)
                {
                    PatchPerDrawVector(dest, in vectorSlots[s], in _instancedBatchMatrixScratch[0], frameCtx, ref firstDrawCtx, isLinear);
                }
            }

            if (cb.InstanceCountSlot is { } countSlot && countSlot.Offset >= 0 && countSlot.Offset + sizeof(uint) <= dest.Length)
            {
                if (countSlot.ParamType is 0 or 3)
                {
                    float fCount = instanceCount;
                    MemoryMarshal.Write(dest[countSlot.Offset..], in fCount);
                }
                else
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(countSlot.Offset, sizeof(uint)), (uint)instanceCount);
                }
            }

            if (cb.UniformInstancedArrays is { Length: > 0 } uniArrays)
            {
                for (int a = 0; a < uniArrays.Length; a++)
                {
                    var arr = uniArrays[a];
                    var tmpl = arr.Element0Template.AsSpan();
                    int stride = arr.ElementStride;
                    for (int inst = 0; inst < instanceCount; inst++)
                    {
                        int elemOff = arr.BaseOffset + inst * stride;
                        if (elemOff + stride <= dest.Length)
                        {
                            tmpl.CopyTo(dest.Slice(elemOff, stride));
                        }
                    }
                }
            }

            if (cb.InstancedArrays is { Length: > 0 } dynArrays)
            {
                var identitySt = new NumericsVector4(1f, 1f, 0f, 0f);
                var transformParams = new NumericsVector4(0f, 0f, 0f, isMirrored ? -1f : 1f);
                for (int a = 0; a < dynArrays.Length; a++)
                {
                    var arr = dynArrays[a];
                    int stride = arr.ElementStride;
                    bool copyTemplate = !arr.FullyOverwritten;
                    var tmpl = arr.Element0Template.AsSpan();
                    var fields = arr.DynamicFields;

                    for (int inst = 0; inst < instanceCount; inst++)
                    {
                        int elemOff = arr.BaseOffset + inst * stride;
                        if (elemOff + stride > dest.Length)
                        {
                            break;
                        }
                        if (copyTemplate)
                        {
                            tmpl.CopyTo(dest.Slice(elemOff, stride));
                        }

                        int itemIdx = indexMap.IsEmpty ? startIndex + inst : indexMap[startIndex + inst];
                        ref readonly var item = ref items[itemIdx];
                        ref var matCache = ref _instancedBatchMatrixScratch[inst];

                        for (int f = 0; f < fields.Length; f++)
                        {
                            var field = fields[f];
                            int fieldOff = elemOff + field.RelativeOffset;
                            switch (field.Kind)
                            {
                                case InstancedFieldKind.ObjectToWorld:
                                    WriteMatrixInto(dest, fieldOff, field.Rows, field.Columns, in matCache.World);
                                    break;
                                case InstancedFieldKind.WorldToObject:
                                {
                                    var inv = ResolvePerDrawMatrix(PerDrawMatrixKind.WorldToObject, ref matCache, view, projection);
                                    WriteMatrixInto(dest, fieldOff, field.Rows, field.Columns, in inv);
                                    break;
                                }
                                case InstancedFieldKind.ModelView:
                                {
                                    var mv = ResolvePerDrawMatrix(PerDrawMatrixKind.ModelView, ref matCache, view, projection);
                                    WriteMatrixInto(dest, fieldOff, field.Rows, field.Columns, in mv);
                                    break;
                                }
                                case InstancedFieldKind.ModelViewProjection:
                                {
                                    var mvp = ResolvePerDrawMatrix(PerDrawMatrixKind.ModelViewProjection, ref matCache, view, projection);
                                    WriteMatrixInto(dest, fieldOff, field.Rows, field.Columns, in mvp);
                                    break;
                                }
                                case InstancedFieldKind.InverseTransposeModelView:
                                {
                                    var itmv = ResolvePerDrawMatrix(PerDrawMatrixKind.InverseTransposeModelView, ref matCache, view, projection);
                                    WriteMatrixInto(dest, fieldOff, field.Rows, field.Columns, in itmv);
                                    break;
                                }
                                case InstancedFieldKind.WorldTransformParams:
                                    WriteVectorRaw(dest, fieldOff, field.Columns, transformParams);
                                    break;
                                case InstancedFieldKind.RenderingLayer:
                                    WriteUInt32VectorRaw(dest, fieldOff, field.Columns, item.RenderingLayerMask);
                                    break;
                                case InstancedFieldKind.LightmapST:
                                {
                                    var st = item.LightmapScaleOffset;
                                    var lmSt = firstDrawCtx.Lightmap != null && !(st.X == 0f && st.Y == 0f)
                                        ? st
                                        : identitySt;
                                    WriteVectorRaw(dest, fieldOff, field.Columns, lmSt);
                                    break;
                                }
                            }
                        }
                    }
                }
            }
        }

        private unsafe void PackInstancedStageToRing(
            nint mappedBase,
            ref int ringWriteOffset,
            CompiledStage stage,
            ReadOnlySpan<Scene3DShaderDraw> items,
            int startIndex,
            int instanceCount,
            bool isMirrored,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            SceneFrameContext frameCtx,
            ref DrawContext firstDrawCtx,
            bool isLinear,
            ReadOnlySpan<int> indexMap = default)
        {
            var perDraw = stage.PerDrawBuffers;
            for (int i = 0; i < perDraw.Length; i++)
            {
                var cb = perDraw[i];
                if (!CanUseCbRingForInstancedBuffer(cb))
                {
                    continue;
                }

                int alignedLen = cb.HasInstancedDynamicArrays
                    ? ComputeInstancedBufferSliceBytes(cb, instanceCount)
                    : AlignCbRingSize(cb.BaseData!.Length);
                int offset = ringWriteOffset;
                ringWriteOffset += alignedLen;

                var dest = new Span<byte>((void*)(mappedBase + offset), alignedLen);
                PackInstancedBufferInto(dest, cb, items, startIndex, instanceCount, isMirrored,
                    view, projection, frameCtx, ref firstDrawCtx, isLinear, indexMap);

                AppendChunkSlice(new CbRingSlice(offset, alignedLen));
                LastFrameCbRingSliceCount++;
            }
        }

        private void PackInstancedPassToRing(
            nint mappedBase,
            ref int ringWriteOffset,
            CompiledPass instPass,
            bool includeFragment,
            ReadOnlySpan<Scene3DShaderDraw> items,
            int startIndex,
            int instanceCount,
            bool isMirrored,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            SceneFrameContext frameCtx,
            ref DrawContext firstDrawCtx,
            bool isLinear,
            ReadOnlySpan<int> indexMap = default)
        {
            PopulateInstancedBatchMatrixCaches(items, startIndex, instanceCount, isMirrored, indexMap);
            if (instPass.Vertex.PerDrawBuffers.Length > 0)
            {
                PackInstancedStageToRing(mappedBase, ref ringWriteOffset, instPass.Vertex, items, startIndex, instanceCount,
                    isMirrored, view, projection, frameCtx, ref firstDrawCtx, isLinear, indexMap);
            }
            if (includeFragment && instPass.Fragment.PerDrawBuffers.Length > 0)
            {
                PackInstancedStageToRing(mappedBase, ref ringWriteOffset, instPass.Fragment, items, startIndex, instanceCount,
                    isMirrored, view, projection, frameCtx, ref firstDrawCtx, isLinear, indexMap);
            }
            if (instPass.Geometry is { PerDrawBuffers.Length: > 0 } gs)
            {
                PackInstancedStageToRing(mappedBase, ref ringWriteOffset, gs, items, startIndex, instanceCount,
                    isMirrored, view, projection, frameCtx, ref firstDrawCtx, isLinear, indexMap);
            }
        }

        private void BindInstancedStagePerDrawBuffersFromRing(
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ref int sliceCursor,
            ref DrawMatrixCache firstCache,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            bool rebindSlot,
            SceneFrameContext frameCtx,
            ref DrawContext firstDrawCtx,
            bool isLinear,
            ref PassBindState bindState,
            bool trackBindState,
            long drawSeq)
        {
            var perDraw = stage.PerDrawBuffers;
            for (int i = 0; i < perDraw.Length; i++)
            {
                var cb = perDraw[i];
                if (CanUseCbRingForInstancedBuffer(cb))
                {
                    var slice = _chunkSlices[sliceCursor++];
                    _device.SetConstantBufferRange(kind, cb.Slot, _cbRingBuffer, slice.ByteOffset, slice.ByteSize);
                    if (trackBindState && _device.BackendKind is ShaderPreviewBackendKind.Direct3D11 or ShaderPreviewBackendKind.Vulkan)
                    {
                        if (kind == ShaderPreviewProgramKind.Vertex && (uint)cb.Slot < 16u)
                        {
                            bindState.LastVsCbIds[cb.Slot] = -1;
                        }
                        else if (kind == ShaderPreviewProgramKind.Pixel && (uint)cb.Slot < 16u)
                        {
                            bindState.LastPsCbIds[cb.Slot] = -1;
                        }
                    }
                    continue;
                }

                UpdateSinglePerDrawBufferCore(cb, kind, ref firstCache, view, projection, rebindSlot, frameCtx, ref firstDrawCtx, isLinear, ref bindState, trackBindState, drawSeq);
            }
        }

        private void UpdateInstancedStagePerDrawBuffers(
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ReadOnlySpan<Scene3DShaderDraw> items,
            int startIndex,
            int instanceCount,
            bool isMirrored,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            bool rebindSlot,
            SceneFrameContext frameCtx,
            ref DrawContext firstDrawCtx,
            bool isLinear,
            ref PassBindState bindState,
            bool trackBindState,
            long drawSeq,
            ReadOnlySpan<int> indexMap = default)
        {
            var perDraw = stage.PerDrawBuffers;
            for (int i = 0; i < perDraw.Length; i++)
            {
                var cb = perDraw[i];
                if (cb.HasInstancedBatchUpdates)
                {
                    int len = cb.HasInstancedDynamicArrays ? cb.InstancedAlignedSize : cb.BaseData!.Length;
                    _instancedFallbackPackScratch ??= new byte[CbRingMaxSliceBytes];
                    var dest = _instancedFallbackPackScratch.AsSpan(0, len);
                    PackInstancedBufferInto(dest, cb, items, startIndex, instanceCount, isMirrored,
                        view, projection, frameCtx, ref firstDrawCtx, isLinear, indexMap);
                    _device.UpdateBuffer<byte>(cb.GpuBuffer, dest);
                    SetConstantBufferTracked(ref bindState, trackBindState, kind, cb.Slot, cb.GpuBuffer, forceRebind: rebindSlot);
                    continue;
                }

                UpdateSinglePerDrawBufferCore(cb, kind, ref _instancedBatchMatrixScratch[0], view, projection, rebindSlot, frameCtx, ref firstDrawCtx, isLinear, ref bindState, trackBindState, drawSeq);
            }
        }

        private static bool StageHasInstanceCountSlot(CompiledStage stage)
        {
            var perDraw = stage.PerDrawBuffers;
            for (int i = 0; i < perDraw.Length; i++)
            {
                if (perDraw[i].InstanceCountSlot.HasValue)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool CanUseMdiForInstancedRealPass(CompiledPass instPass, bool includeFragment) =>
            !instPass.HasTessellation
            && instPass.Geometry == null
            && !StageHasInstanceCountSlot(instPass.Vertex)
            && (!includeFragment || !StageHasInstanceCountSlot(instPass.Fragment));

        private static bool CanUseMdiForInstancedRealMaterial(SceneMaterial material)
        {
            for (int i = 0; i < material.Passes.Length; i++)
            {
                var inst = material.Passes[i].InstancedPass;
                if (inst == null || !CanUseMdiForInstancedRealPass(inst, includeFragment: true))
                {
                    return false;
                }
            }
            return material.Passes.Length > 0;
        }

        private void DrawInstancedRealMdiBatchCore(
            VulkanPreviewDevice vkDevice,
            GpuTextureHandle colorTarget,
            SceneMaterial material,
            CompiledPass instPass,
            in SceneMesh firstMesh,
            ReadOnlySpan<Scene3DShaderDraw> items,
            int startIndex,
            int totalInstances,
            bool isMirrored,
            ref PassBindState bindState,
            SceneFrameContext frameCtx,
            ref DrawContext firstDrawCtx,
            bool rebindPerDrawCbSlot,
            GpuTextureHandle secondaryColorTarget,
            IReadOnlyList<GpuTextureHandle>? additionalColorTargets,
            long drawSeq,
            bool depthOnly,
            bool useRingSlices,
            ref int ringSliceCursor,
            GpuIndirectBufferHandle indirectBuffer,
            int indirectCmdOffset,
            int indirectCmdCount)
        {
            var pass = instPass.Operation.Pass;
            bool frontCounterClockwise = !isMirrored;
            var layout = ResolveMeshVertexLayout(in firstMesh, depthOrShadowPass: depthOnly, instPass.Gpu.CanUseSplitDepth20);
            GpuGraphicsPipelineHandle pipeline;
            bool bindFragment;
            if (depthOnly)
            {
                (pipeline, bindFragment) = GetHdrpDepthPipeline(instPass, frontCounterClockwise, layout);
            }
            else if (_hdrpSinglePassGBufferActive
                && material.CanUseSinglePassHdrpGBuffer
                && pass.State.ZTest == ShaderPreviewDepth.Equal)
            {
                pipeline = GetSinglePassHdrpGBufferPipeline(pass, instPass.Gpu, frontCounterClockwise, layout);
                bindFragment = true;
            }
            else
            {
                pipeline = GetOpaquePipeline(pass, instPass.Gpu, frontCounterClockwise, layout);
                bindFragment = true;
            }
            byte stencilRef = pass.State.Stencil?.Reference ?? 0;

            if (!bindState.HasPipeline || bindState.LastPipeline != pipeline || bindState.LastStencilRef != stencilRef)
            {
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: colorTarget,
                    DepthTarget: _depthTexture,
                    Pipeline: pipeline,
                    ViewportX: 0,
                    ViewportY: 0,
                    ViewportWidth: frameCtx.Width,
                    ViewportHeight: frameCtx.Height,
                    StencilReference: stencilRef,
                    SecondaryColorTarget: secondaryColorTarget,
                    AdditionalColorTargets: additionalColorTargets));
                bindState.HasPipeline = true;
                bindState.LastPipeline = pipeline;
                bindState.LastStencilRef = stencilRef;
            }

            BindMeshGeometryZeroIndexOffset(in firstMesh, layout, PreviewPrimitiveTopology.TriangleList, ref bindState);

            int effectiveLmIdx = firstDrawCtx.Lightmap?.Index ?? -1;
            if (!ReferenceEquals(bindState.LastMaterialPass, instPass))
            {
                EnsureMaterialFrameValues(material, frameCtx);

                BindCompiledStageResources(material, instPass, instPass.Vertex, ShaderPreviewProgramKind.Vertex,
                    instPass.Gpu.UnusedVertexParameter, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                    frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in firstDrawCtx, ref bindState, useRingSlices);
                if (bindFragment)
                {
                    BindCompiledStageResources(material, instPass, instPass.Fragment, ShaderPreviewProgramKind.Pixel,
                        unusedVertexParameter: null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in firstDrawCtx, ref bindState, useRingSlices);
                }
                bindState.LastMaterialPass = instPass;
                bindState.LastLightmapIndex = effectiveLmIdx;
                bindState.LastSpecCubeImage = firstDrawCtx.SpecCube.Image;
                bindState.LastSpecCube1Image = firstDrawCtx.SpecCube1.Image;
            }
            else if (instPass.UsesDynamicPerDrawTextures
                && (bindState.LastLightmapIndex != effectiveLmIdx
                    || bindState.LastSpecCubeImage != firstDrawCtx.SpecCube.Image
                    || bindState.LastSpecCube1Image != firstDrawCtx.SpecCube1.Image))
            {
                RebindDynamicPerDrawTextures(instPass.Vertex, ShaderPreviewProgramKind.Vertex, frameCtx, in firstDrawCtx);
                if (bindFragment)
                {
                    RebindDynamicPerDrawTextures(instPass.Fragment, ShaderPreviewProgramKind.Pixel, frameCtx, in firstDrawCtx);
                }
                bindState.LastLightmapIndex = effectiveLmIdx;
                bindState.LastSpecCubeImage = firstDrawCtx.SpecCube.Image;
                bindState.LastSpecCube1Image = firstDrawCtx.SpecCube1.Image;
            }

            if (useRingSlices)
            {
                var firstMatrixCache = new DrawMatrixCache
                {
                    World = items[startIndex].WorldUnity,
                    IsMirrored = isMirrored
                };
                if (instPass.Vertex.PerDrawBuffers.Length > 0)
                {
                    BindInstancedStagePerDrawBuffersFromRing(instPass.Vertex, ShaderPreviewProgramKind.Vertex, ref ringSliceCursor,
                        ref firstMatrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref firstDrawCtx, material.IsLinear, ref bindState, trackBindState: true, drawSeq);
                }
                if (bindFragment && instPass.Fragment.PerDrawBuffers.Length > 0)
                {
                    BindInstancedStagePerDrawBuffersFromRing(instPass.Fragment, ShaderPreviewProgramKind.Pixel, ref ringSliceCursor,
                        ref firstMatrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref firstDrawCtx, material.IsLinear, ref bindState, trackBindState: true, drawSeq);
                }
            }
            else
            {
                PopulateInstancedBatchMatrixCaches(items, startIndex, totalInstances, isMirrored);
                if (instPass.Vertex.PerDrawBuffers.Length > 0)
                {
                    UpdateInstancedStagePerDrawBuffers(instPass.Vertex, ShaderPreviewProgramKind.Vertex, items, startIndex, totalInstances, isMirrored,
                        frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref firstDrawCtx, material.IsLinear, ref bindState, trackBindState: true, drawSeq);
                }
                if (bindFragment && instPass.Fragment.PerDrawBuffers.Length > 0)
                {
                    UpdateInstancedStagePerDrawBuffers(instPass.Fragment, ShaderPreviewProgramKind.Pixel, items, startIndex, totalInstances, isMirrored,
                        frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref firstDrawCtx, material.IsLinear, ref bindState, trackBindState: true, drawSeq);
                }
            }

            vkDevice.MultiDrawIndexedIndirect(indirectBuffer, checked(indirectCmdOffset * 20), indirectCmdCount);
            LastFrameDrawCallCount++;
            LastFrameInstancedDrawCallCount++;
            LastFrameInstancedInstanceCount += totalInstances;
            RecordVulkanMdiTelemetry(indirectCmdCount, bindlessActive: false, indirectCountActive: false);
        }

        private void DrawInstancedRealBatchCore(
            GpuTextureHandle colorTarget,
            SceneMaterial material,
            CompiledPass instPass,
            in SceneMesh mesh,
            ReadOnlySpan<Scene3DShaderDraw> items,
            int startIndex,
            int instanceCount,
            bool isMirrored,
            ref PassBindState bindState,
            SceneFrameContext frameCtx,
            ref DrawContext firstDrawCtx,
            bool rebindPerDrawCbSlot,
            GpuTextureHandle secondaryColorTarget,
            IReadOnlyList<GpuTextureHandle>? additionalColorTargets,
            long drawSeq,
            bool depthOnly,
            bool useRingSlices,
            ref int ringSliceCursor,
            ReadOnlySpan<int> indexMap = default)
        {
            var pass = instPass.Operation.Pass;
            bool frontCounterClockwise = !isMirrored;
            var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: depthOnly, instPass.Gpu.CanUseSplitDepth20);
            GpuGraphicsPipelineHandle pipeline;
            bool bindFragment;
            if (depthOnly)
            {
                (pipeline, bindFragment) = GetHdrpDepthPipeline(instPass, frontCounterClockwise, layout);
            }
            else if (_hdrpSinglePassGBufferActive
                && material.CanUseSinglePassHdrpGBuffer
                && pass.State.ZTest == ShaderPreviewDepth.Equal)
            {
                pipeline = GetSinglePassHdrpGBufferPipeline(pass, instPass.Gpu, frontCounterClockwise, layout);
                bindFragment = true;
            }
            else
            {
                pipeline = GetOpaquePipeline(pass, instPass.Gpu, frontCounterClockwise, layout);
                bindFragment = true;
            }
            byte stencilRef = pass.State.Stencil?.Reference ?? 0;

            if (!bindState.HasPipeline || bindState.LastPipeline != pipeline || bindState.LastStencilRef != stencilRef)
            {
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: colorTarget,
                    DepthTarget: _depthTexture,
                    Pipeline: pipeline,
                    ViewportX: 0,
                    ViewportY: 0,
                    ViewportWidth: frameCtx.Width,
                    ViewportHeight: frameCtx.Height,
                    StencilReference: stencilRef,
                    SecondaryColorTarget: secondaryColorTarget,
                    AdditionalColorTargets: additionalColorTargets));
                bindState.HasPipeline = true;
                bindState.LastPipeline = pipeline;
                bindState.LastStencilRef = stencilRef;
            }

            BindMeshGeometry(in mesh, layout, PreviewPrimitiveTopology.TriangleList, ref bindState);

            int effectiveLmIdx = firstDrawCtx.Lightmap?.Index ?? -1;
            if (!ReferenceEquals(bindState.LastMaterialPass, instPass))
            {
                EnsureMaterialFrameValues(material, frameCtx);

                BindCompiledStageResources(material, instPass, instPass.Vertex, ShaderPreviewProgramKind.Vertex,
                    instPass.Gpu.UnusedVertexParameter, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                    frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in firstDrawCtx, ref bindState, useRingSlices);
                if (bindFragment)
                {
                    BindCompiledStageResources(material, instPass, instPass.Fragment, ShaderPreviewProgramKind.Pixel,
                        unusedVertexParameter: null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in firstDrawCtx, ref bindState, useRingSlices);
                }
                if (instPass.Geometry != null)
                {
                    BindCompiledStageResources(material, instPass, instPass.Geometry, ShaderPreviewProgramKind.Geometry,
                        null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in firstDrawCtx, ref bindState, useRingSlices);
                }
                bindState.LastMaterialPass = instPass;
                bindState.LastLightmapIndex = effectiveLmIdx;
                bindState.LastSpecCubeImage = firstDrawCtx.SpecCube.Image;
                bindState.LastSpecCube1Image = firstDrawCtx.SpecCube1.Image;
            }
            else if (instPass.UsesDynamicPerDrawTextures
                && (bindState.LastLightmapIndex != effectiveLmIdx
                    || bindState.LastSpecCubeImage != firstDrawCtx.SpecCube.Image
                    || bindState.LastSpecCube1Image != firstDrawCtx.SpecCube1.Image))
            {
                RebindDynamicPerDrawTextures(instPass.Vertex, ShaderPreviewProgramKind.Vertex, frameCtx, in firstDrawCtx);
                if (bindFragment)
                {
                    RebindDynamicPerDrawTextures(instPass.Fragment, ShaderPreviewProgramKind.Pixel, frameCtx, in firstDrawCtx);
                }
                if (instPass.Geometry != null) RebindDynamicPerDrawTextures(instPass.Geometry, ShaderPreviewProgramKind.Geometry, frameCtx, in firstDrawCtx);
                bindState.LastLightmapIndex = effectiveLmIdx;
                bindState.LastSpecCubeImage = firstDrawCtx.SpecCube.Image;
                bindState.LastSpecCube1Image = firstDrawCtx.SpecCube1.Image;
            }

            if (useRingSlices)
            {
                var firstMatrixCache = new DrawMatrixCache
                {
                    World = items[indexMap.IsEmpty ? startIndex : indexMap[startIndex]].WorldUnity,
                    IsMirrored = isMirrored
                };
                if (instPass.Vertex.PerDrawBuffers.Length > 0)
                {
                    BindInstancedStagePerDrawBuffersFromRing(instPass.Vertex, ShaderPreviewProgramKind.Vertex, ref ringSliceCursor,
                        ref firstMatrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref firstDrawCtx, material.IsLinear, ref bindState, trackBindState: true, drawSeq);
                }
                if (bindFragment && instPass.Fragment.PerDrawBuffers.Length > 0)
                {
                    BindInstancedStagePerDrawBuffersFromRing(instPass.Fragment, ShaderPreviewProgramKind.Pixel, ref ringSliceCursor,
                        ref firstMatrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref firstDrawCtx, material.IsLinear, ref bindState, trackBindState: true, drawSeq);
                }
                if (instPass.Geometry is { PerDrawBuffers.Length: > 0 } rgs)
                {
                    BindInstancedStagePerDrawBuffersFromRing(rgs, ShaderPreviewProgramKind.Geometry, ref ringSliceCursor,
                        ref firstMatrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref firstDrawCtx, material.IsLinear, ref bindState, trackBindState: true, drawSeq);
                }
            }
            else
            {
                PopulateInstancedBatchMatrixCaches(items, startIndex, instanceCount, isMirrored, indexMap);
                if (instPass.Vertex.PerDrawBuffers.Length > 0)
                {
                    UpdateInstancedStagePerDrawBuffers(instPass.Vertex, ShaderPreviewProgramKind.Vertex, items, startIndex, instanceCount, isMirrored,
                        frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref firstDrawCtx, material.IsLinear, ref bindState, trackBindState: true, drawSeq, indexMap);
                }
                if (bindFragment && instPass.Fragment.PerDrawBuffers.Length > 0)
                {
                    UpdateInstancedStagePerDrawBuffers(instPass.Fragment, ShaderPreviewProgramKind.Pixel, items, startIndex, instanceCount, isMirrored,
                        frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref firstDrawCtx, material.IsLinear, ref bindState, trackBindState: true, drawSeq, indexMap);
                }
                if (instPass.Geometry is { PerDrawBuffers.Length: > 0 } gs)
                {
                    UpdateInstancedStagePerDrawBuffers(gs, ShaderPreviewProgramKind.Geometry, items, startIndex, instanceCount, isMirrored,
                        frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref firstDrawCtx, material.IsLinear, ref bindState, trackBindState: true, drawSeq, indexMap);
                }
            }

            _device.DrawIndexedInstanced(mesh.Count, instanceCount, ResolveDrawStartIndex(in mesh), 0, 0);
            LastFrameDrawCallCount++;
            LastFrameInstancedDrawCallCount++;
            LastFrameInstancedInstanceCount += instanceCount;
        }

        private struct InstancedPassAnalysis
        {
            public int MaxBatchInstances;
            public bool VertexHasInstancedTransform;
            public bool Rejected;
            public bool HasPerInstanceRenderingLayer;
            public bool HasPerInstanceLightmapST;
            public bool HasScalarRenderingLayer;
            public bool HasScalarLightmapST;
            public bool HasScalarUrpLightIndices;
            public bool HasScalarBuiltInVertexLights;
        }

        private CompiledPass? TryCompileInstancedCompanionPass(
            ShaderPreviewScene scene,
            ShaderPreviewDraw baseDraw,
            LegacyShaderPreviewPass instPassDef,
            Dictionary<string, NumericsVector4>? ownValuesTarget,
            IReadOnlyDictionary<string, NumericsVector4> effectiveFrameValues,
            IReadOnlyDictionary<string, NumericsVector4> effectiveProbeValues,
            Dictionary<string, ShaderPreviewRenderer.GpuTexture> materialTextures,
            List<GpuBufferHandle> parentOwnedCbs,
            bool isSrp,
            bool isForwardBase,
            bool isForwardAdd,
            bool isLinear,
            bool depthOnly,
            PreviewTextureFormat[]? effectiveFormats,
            IReadOnlySet<string>? grabTextures,
            PerFramePassDomain passDomain)
        {
            if (instPassDef.Hull != null || instPassDef.Domain != null)
            {
                return null;
            }

            var instCbs = new List<GpuBufferHandle>();
            try
            {
                instPassDef = ExpandInstancedPassBytecode(instPassDef);
                var instDraw = baseDraw with { Pass = instPassDef };
                var instFrameDraw = instDraw with { Values = effectiveFrameValues };
                var instProbeDraw = instDraw with { Values = effectiveProbeValues, Matrices = IdentityObjectMatrices };
                var instGpu = depthOnly ? GetDepthPassMeta(instPassDef) : GetPass(instPassDef, effectiveFormats);

                var analysis = new InstancedPassAnalysis { MaxBatchInstances = 511 };
                var iv = CompileInstancedStage(
                    scene, instDraw, instProbeDraw, instPassDef.Vertex, instGpu.UnusedVertexParameter,
                    instGpu.VertexStructuredDecls, isSrp, materialTextures, instCbs, isForwardBase, isForwardAdd,
                    grabTextures, ShaderPreviewProgramKind.Vertex, passDomain, isLinear, ref analysis);
                if (analysis.Rejected || !analysis.VertexHasInstancedTransform || analysis.MaxBatchInstances < 2)
                {
                    foreach (var cb in instCbs) ReleaseBuffer(cb);
                    return null;
                }

                var ip = CompileInstancedStage(
                    scene, instDraw, instProbeDraw, instPassDef.Fragment, null,
                    instGpu.FragmentStructuredDecls, isSrp, materialTextures, instCbs, isForwardBase, isForwardAdd,
                    grabTextures, ShaderPreviewProgramKind.Pixel, passDomain, isLinear, ref analysis);
                if (analysis.Rejected || analysis.MaxBatchInstances < 2)
                {
                    foreach (var cb in instCbs) ReleaseBuffer(cb);
                    return null;
                }

                CompiledStage? ig = null;
                if (instPassDef.Geometry != null)
                {
                    ig = CompileInstancedStage(
                        scene, instDraw, instProbeDraw, instPassDef.Geometry, null,
                        instGpu.GeometryStructuredDecls, isSrp, materialTextures, instCbs, isForwardBase, isForwardAdd,
                        grabTextures, ShaderPreviewProgramKind.Geometry, passDomain, isLinear, ref analysis);
                    if (analysis.Rejected || analysis.MaxBatchInstances < 2)
                    {
                        foreach (var cb in instCbs) ReleaseBuffer(cb);
                        return null;
                    }
                }

                parentOwnedCbs.AddRange(instCbs);
                return new CompiledPass(instDraw, instFrameDraw, ownValuesTarget, instGpu, iv, ip, ig)
                {
                    MaxBatchInstances = analysis.MaxBatchInstances,
                    HasPerInstanceRenderingLayer = analysis.HasPerInstanceRenderingLayer,
                    HasPerInstanceLightmapST = analysis.HasPerInstanceLightmapST,
                    RequiresSameRenderingLayer = analysis.HasScalarRenderingLayer,
                    RequiresSameLightmapST = analysis.HasScalarLightmapST,
                    HasScalarUrpLightIndices = analysis.HasScalarUrpLightIndices,
                    HasScalarBuiltInVertexLights = analysis.HasScalarBuiltInVertexLights
                };
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
            {
                foreach (var cb in instCbs) ReleaseBuffer(cb);
                return null;
            }
        }

        private LegacyShaderPreviewPass ExpandInstancedPassBytecode(LegacyShaderPreviewPass pass)
        {
            if (_expandedInstancedPasses.TryGetValue(pass, out var cached))
            {
                return cached;
            }

            var v = ExpandInstancedStageBytecode(pass.Vertex);
            var f = ExpandInstancedStageBytecode(pass.Fragment);
            var g = pass.Geometry != null ? ExpandInstancedStageBytecode(pass.Geometry) : null;
            var result = ReferenceEquals(v, pass.Vertex) && ReferenceEquals(f, pass.Fragment) && ReferenceEquals(g, pass.Geometry)
                ? pass
                : pass with { Vertex = v, Fragment = f, Geometry = g };
            _expandedInstancedPasses.Add(pass, result);
            return result;
        }

        private ShaderPreviewStage ExpandInstancedStageBytecode(ShaderPreviewStage stage)
        {
            if (_expandedInstancedStages.TryGetValue(stage, out var cached))
            {
                return cached;
            }

            var expanded = TryExpandInstancedStageBytecodeCore(stage);
            _expandedInstancedStages.Add(stage, expanded);
            return expanded;
        }

        /// <summary>
        /// Unity's D3D11 shader compiler emits dynamic-indexed instanced constant buffers with a small default
        /// array bound (typically UNITY_INSTANCED_ARRAY_SIZE = 2) and expands the DXBC declaration up to the
        /// 4096-vector hardware CB limit at load time. When a CB ends with a single 16-byte-aligned instanced
        /// array whose DXBC declaration is <c>dcl_constantbuffer CBx[N], dynamicIndexed</c>, expand both the
        /// DXBC declaration (recomputing the DXBC MD5 checksum) and the buffer metadata up to 511 instances
        /// within 65536 bytes so large batches draw in a single <c>DrawIndexedInstanced</c> call.
        /// </summary>
        internal static ShaderPreviewStage TryExpandInstancedStageBytecodeCore(ShaderPreviewStage stage)
        {
            var buffers = stage.Buffers;
            var bytecode = stage.Bytecode;
            if (buffers.Length == 0 || bytecode.Length < 32)
            {
                return stage;
            }

            // Collect single-array tail CBs eligible for safe expansion.
            List<(int BufferIndex, int Slot, int ExpandedMax, int ExpandedSize, int NewVecs)>? candidates = null;
            for (int i = 0; i < buffers.Length; i++)
            {
                var cb = buffers[i];
                if (cb.InstancedArrays is not { Length: 1 })
                {
                    continue;
                }

                var arr = cb.InstancedArrays[0];
                int alignedSize = (cb.Size + 15) & ~15;
                if (arr.BaseOffset < 0 || arr.ElementStride < 16 || (arr.ElementStride & 15) != 0 || arr.MaxInstances < 2)
                {
                    continue;
                }

                long arrEnd = arr.BaseOffset + (long)arr.MaxInstances * arr.ElementStride;
                if (arrEnd != alignedSize)
                {
                    continue;
                }

                bool hasTrailingParam = false;
                var parameters = cb.Parameters;
                for (int p = 0; p < parameters.Length; p++)
                {
                    if (parameters[p].Offset >= arrEnd)
                    {
                        hasTrailingParam = true;
                        break;
                    }
                }
                if (hasTrailingParam)
                {
                    continue;
                }

                int expandedMax = Math.Min(511, (CbRingMaxSliceBytes - arr.BaseOffset) / arr.ElementStride);
                if (expandedMax <= arr.MaxInstances)
                {
                    continue;
                }

                int expandedSize = arr.BaseOffset + expandedMax * arr.ElementStride;
                int newVecs = (expandedSize + 15) / 16;
                if (newVecs is < 1 or > 4096)
                {
                    continue;
                }

                candidates ??= new List<(int, int, int, int, int)>(2);
                candidates.Add((i, cb.Slot, expandedMax, expandedSize, newVecs));
            }

            if (candidates == null)
            {
                return stage;
            }

            // Validate DXBC container header and locate SHDR/SHEX chunk (SM 4.x / 5.0).
            if (BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan(0, 4)) != 0x43425844u) // "DXBC"
            {
                return stage;
            }
            uint totalSize = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan(24, 4));
            uint chunkCount = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan(28, 4));
            if (totalSize != (uint)bytecode.Length || chunkCount == 0 || 32L + (long)chunkCount * 4 > bytecode.Length)
            {
                return stage;
            }

            int shaderPayloadOffset = -1;
            int shaderPayloadLength = 0;
            for (uint c = 0; c < chunkCount; c++)
            {
                uint chunkOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan((int)(32 + c * 4), 4));
                if ((long)chunkOffset + 8 > bytecode.Length)
                {
                    return stage;
                }
                uint fourCc = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan((int)chunkOffset, 4));
                uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan((int)chunkOffset + 4, 4));
                if ((long)chunkOffset + 8 + chunkSize > bytecode.Length)
                {
                    return stage;
                }
                if (fourCc is 0x52444853u or 0x58454853u) // "SHDR" or "SHEX"
                {
                    shaderPayloadOffset = (int)chunkOffset + 8;
                    shaderPayloadLength = (int)chunkSize;
                    break;
                }
            }

            if (shaderPayloadOffset < 0 || shaderPayloadLength < 8)
            {
                return stage;
            }

            uint versionToken = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan(shaderPayloadOffset, 4));
            uint majorVersion = (versionToken >> 4) & 0xFu;
            uint minorVersion = versionToken & 0xFu;
            if (majorVersion != 4u && !(majorVersion == 5u && minorVersion == 0u))
            {
                return stage;
            }

            uint tokenCount = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan(shaderPayloadOffset + 4, 4));
            if (tokenCount < 2u || (long)tokenCount * 4 > shaderPayloadLength)
            {
                return stage;
            }

            Span<bool> verified = stackalloc bool[candidates.Count];
            List<(int ByteOffset, uint NewVecs)>? patches = null;
            int verifiedCount = 0;

            int tokenIndex = 2;
            int totalTokens = (int)tokenCount;
            while (tokenIndex < totalTokens)
            {
                int opByteOffset = shaderPayloadOffset + tokenIndex * 4;
                uint opToken = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan(opByteOffset, 4));
                uint opcode = opToken & 0x7FFu;
                int instLen;
                if (opcode == 53u) // D3D10_SB_OPCODE_CUSTOMDATA (0x35, e.g. dcl_immediateConstantBuffer)
                {
                    if (tokenIndex + 1 >= totalTokens)
                    {
                        break;
                    }
                    instLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan(opByteOffset + 4, 4));
                    if (instLen < 2 || tokenIndex + instLen > totalTokens)
                    {
                        break;
                    }
                }
                else
                {
                    instLen = (int)((opToken >> 24) & 0x7Fu);
                    if (instLen <= 0 || tokenIndex + instLen > totalTokens)
                    {
                        break;
                    }
                }

                if (opcode == 89u && instLen == 4) // D3D10_SB_OPCODE_DCL_CONSTANT_BUFFER
                {
                    bool isDynamicIndexed = ((opToken >> 11) & 1u) != 0;
                    if (isDynamicIndexed)
                    {
                        uint operandToken = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan(opByteOffset + 4, 4));
                        bool extended = (operandToken & 0x80000000u) != 0;
                        uint operandType = (operandToken >> 12) & 0xFFu;
                        uint indexDim = (operandToken >> 20) & 0x3u;
                        uint idx0Rep = (operandToken >> 22) & 0x7u;
                        uint idx1Rep = (operandToken >> 25) & 0x7u;
                        if (!extended && operandType == 8u && indexDim == 2u && idx0Rep == 0u && idx1Rep == 0u)
                        {
                            uint cbSlot = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan(opByteOffset + 8, 4));
                            uint declaredVecs = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan(opByteOffset + 12, 4));
                            for (int c = 0; c < candidates.Count; c++)
                            {
                                if (verified[c] || (uint)candidates[c].Slot != cbSlot)
                                {
                                    continue;
                                }
                                verified[c] = true;
                                verifiedCount++;
                                if (declaredVecs < (uint)candidates[c].NewVecs)
                                {
                                    patches ??= new List<(int, uint)>(2);
                                    patches.Add((opByteOffset + 12, (uint)candidates[c].NewVecs));
                                }
                                break;
                            }
                        }
                    }
                }

                tokenIndex += instLen;
            }

            if (verifiedCount == 0)
            {
                return stage;
            }

            byte[] patchedBytecode = bytecode;
            if (patches is { Count: > 0 })
            {
                patchedBytecode = (byte[])bytecode.Clone();
                for (int i = 0; i < patches.Count; i++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(patchedBytecode.AsSpan(patches[i].ByteOffset, 4), patches[i].NewVecs);
                }
                UrpRenderPipelineProvider.ComputeDxbcChecksum(patchedBytecode, patchedBytecode.AsSpan(4, 16));
            }

            var updatedBuffers = (ShaderPreviewBuffer[])buffers.Clone();
            for (int c = 0; c < candidates.Count; c++)
            {
                if (!verified[c])
                {
                    continue;
                }
                var cand = candidates[c];
                var oldBuf = buffers[cand.BufferIndex];
                var oldArr = oldBuf.InstancedArrays[0];
                updatedBuffers[cand.BufferIndex] = oldBuf with
                {
                    Size = cand.ExpandedSize,
                    InstancedArrays = [oldArr with { MaxInstances = cand.ExpandedMax }]
                };
            }

            return stage with
            {
                Bytecode = patchedBytecode,
                Buffers = updatedBuffers
            };
        }

        private static bool IsParamInsideInstancedArrays(ShaderPreviewParameter param, ShaderPreviewInstancedArray[] arrays)
        {
            for (int a = 0; a < arrays.Length; a++)
            {
                var arr = arrays[a];
                long start = arr.BaseOffset;
                long end = start + (long)arr.MaxInstances * arr.ElementStride;
                if (param.Offset >= start && param.Offset < end)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsHandledDynamicInstancedParam(ShaderPreviewParameter param, List<CompiledInstancedArrayPlan>? dynamicArrayPlans)
        {
            if (dynamicArrayPlans == null)
            {
                return false;
            }
            for (int a = 0; a < dynamicArrayPlans.Count; a++)
            {
                var plan = dynamicArrayPlans[a];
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

                int declaredStride = FindStructuredStride(declaredStructured, binding.Slot);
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
