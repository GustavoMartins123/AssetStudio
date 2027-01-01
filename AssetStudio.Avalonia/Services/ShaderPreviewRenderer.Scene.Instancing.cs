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

internal sealed partial class ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private enum InstancedFieldKind : byte
        {
            ObjectToWorld,
            WorldToObject,
            PreviousModel,
            PreviousInverseModel,
            ModelView,
            TransposeModelView,
            ModelViewProjection,
            InverseTransposeModelView,
            WorldTransformParams,
            RenderingLayer,
            LightmapST,
            DynamicLightmapST,
            ShAr,
            ShAg,
            ShAb,
            ShBr,
            ShBg,
            ShBb,
            ShC,
            ProbesOcclusion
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
            if (instanceCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(instanceCount), instanceCount, "Instance count must be non-negative.");
            }
            int maxEnd = cb.InstancedStaticPrefixEnd;
            if (cb.InstanceCountSlot is { } countSlot)
            {
                if (countSlot.Offset < 0)
                {
                    throw new InvalidOperationException($"Invalid instance count slot offset ({countSlot.Offset}).");
                }
                int countEnd = checked(countSlot.Offset + sizeof(uint));
                if (countEnd > maxEnd) maxEnd = countEnd;
            }
            if (cb.InstancedArrays is { Length: > 0 } dynArrays)
            {
                for (int a = 0; a < dynArrays.Length; a++)
                {
                    int end = ComputeInstancedArrayRequiredEnd(dynArrays[a], instanceCount);
                    if (end > maxEnd) maxEnd = end;
                }
            }
            if (cb.UniformInstancedArrays is { Length: > 0 } uniArrays)
            {
                for (int a = 0; a < uniArrays.Length; a++)
                {
                    int end = ComputeInstancedArrayRequiredEnd(uniArrays[a], instanceCount);
                    if (end > maxEnd) maxEnd = end;
                }
            }
            int clamped = Math.Max(16, maxEnd);
            if (clamped > cb.InstancedAlignedSize)
            {
                throw new InvalidOperationException(
                    $"Required instanced constant buffer slice ({clamped} bytes) exceeds buffer capacity ({cb.InstancedAlignedSize} bytes) for {instanceCount} instances.");
            }
            int aligned = AlignCbRingSize(clamped);
            if (aligned > CbRingMaxSliceBytes)
            {
                throw new InvalidOperationException(
                    $"Aligned instanced constant buffer slice ({aligned} bytes) exceeds ring slice limit ({CbRingMaxSliceBytes} bytes) for {instanceCount} instances.");
            }
            return aligned;
        }

        private static void ValidateInstancedBufferDestination(
            int destLength,
            CompiledConstantBuffer cb,
            int instanceCount)
        {
            if (instanceCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(instanceCount), instanceCount, "Instance count must be non-negative.");
            }
            if (cb.InstancedStaticPrefixEnd > 0 && cb.BaseData != null)
            {
                int prefixLen = Math.Min(cb.InstancedStaticPrefixEnd, cb.BaseData.Length);
                if (prefixLen > destLength)
                {
                    throw new ArgumentException(
                        $"Destination buffer ({destLength} bytes) is smaller than required static prefix ({prefixLen} bytes).",
                        "dest");
                }
            }
            else if (!cb.HasInstancedDynamicArrays && cb.BaseData != null && cb.BaseData.Length > destLength)
            {
                throw new ArgumentException(
                    $"Destination buffer ({destLength} bytes) is smaller than required base data ({cb.BaseData.Length} bytes).",
                    "dest");
            }
            if (cb.InstanceCountSlot is { } countSlot)
            {
                int countEnd = checked(countSlot.Offset + sizeof(uint));
                if (countSlot.Offset < 0 || countEnd > destLength)
                {
                    throw new ArgumentException(
                        $"Destination buffer ({destLength} bytes) cannot hold instance count slot ending at {countEnd}.",
                        "dest");
                }
            }
            if (cb.UniformInstancedArrays is { Length: > 0 } uniArrays)
            {
                for (int a = 0; a < uniArrays.Length; a++)
                {
                    ValidateInstancedArrayBounds(destLength, uniArrays[a], instanceCount);
                }
            }
            if (cb.InstancedArrays is { Length: > 0 } dynArrays)
            {
                for (int a = 0; a < dynArrays.Length; a++)
                {
                    ValidateInstancedArrayBounds(destLength, dynArrays[a], instanceCount);
                }
            }
        }

        private static int ComputeInstancedArrayRequiredEnd(CompiledInstancedArrayPlan arr, int instanceCount)
        {
            if (instanceCount > arr.MaxInstances)
            {
                throw new ArgumentOutOfRangeException(nameof(instanceCount), instanceCount,
                    $"Instance count ({instanceCount}) exceeds instanced array capacity ({arr.MaxInstances}).");
            }
            if (arr.BaseOffset < 0 || arr.ElementStride <= 0)
            {
                throw new InvalidOperationException(
                    $"Invalid instanced array layout (base={arr.BaseOffset}, stride={arr.ElementStride}).");
            }
            return checked(arr.BaseOffset + checked(instanceCount * arr.ElementStride));
        }

        private static void ValidateInstancedArrayBounds(
            int destLength,
            CompiledInstancedArrayPlan arr,
            int instanceCount)
        {
            int requiredEnd = ComputeInstancedArrayRequiredEnd(arr, instanceCount);
            if (requiredEnd > destLength)
            {
                throw new ArgumentException(
                    $"Destination buffer ({destLength} bytes) is smaller than required instanced array end ({requiredEnd} bytes) for {instanceCount} instances.",
                    "dest");
            }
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
            if (_instancedBatchMatrixScratch.Length < instanceCount)
            {
                EnsureArrayCapacity(ref _instancedBatchMatrixScratch, instanceCount, 512);
            }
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
            ValidateInstancedBufferDestination(dest.Length, cb, instanceCount);

            if (cb.InstancedStaticPrefixEnd > 0 && cb.BaseData != null)
            {
                int copyLen = Math.Min(cb.InstancedStaticPrefixEnd, cb.BaseData.Length);
                cb.BaseData.AsSpan(0, copyLen).CopyTo(dest);
            }
            else if (!cb.HasInstancedDynamicArrays && cb.BaseData != null)
            {
                cb.BaseData.AsSpan().CopyTo(dest);
            }

            if (cb.PerDrawVectors is { Length: > 0 } vectorSlots)
            {
                for (int s = 0; s < vectorSlots.Length; s++)
                {
                    PatchPerDrawVector(dest, in vectorSlots[s], in _instancedBatchMatrixScratch[0], frameCtx, ref firstDrawCtx, isLinear);
                }
            }

            if (cb.InstanceCountSlot is { } countSlot)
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
                        tmpl.CopyTo(dest.Slice(elemOff, stride));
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
                    bool arrHasLightProbes = false;
                    for (int f = 0; f < fields.Length; f++)
                    {
                        if (fields[f].Kind is >= InstancedFieldKind.ShAr and <= InstancedFieldKind.ProbesOcclusion)
                        {
                            arrHasLightProbes = true;
                            break;
                        }
                    }
                    bool unifiedMode = frameCtx.Options.UnifiedMode;
                    bool hasOccMaskSelector = false;
                    bool hasShadowmaskOrMainOcc = false;
                    if (arrHasLightProbes && unifiedMode)
                    {
                        hasOccMaskSelector = firstDrawCtx.OcclusionMaskSelector != default;
                        hasShadowmaskOrMainOcc = _hasSceneShadowmask
                            || (frameCtx.SceneLighting?.MainLightInfo?.OcclusionMaskChannel is >= 0 and <= 3);
                    }

                    for (int inst = 0; inst < instanceCount; inst++)
                    {
                        int elemOff = arr.BaseOffset + inst * stride;
                        if (copyTemplate)
                        {
                            tmpl.CopyTo(dest.Slice(elemOff, stride));
                        }

                        int itemIdx = indexMap.IsEmpty ? startIndex + inst : indexMap[startIndex + inst];
                        ref readonly var item = ref items[itemIdx];
                        ref var matCache = ref _instancedBatchMatrixScratch[inst];
                        bool hasPrevMatrices = false;
                        NumericsMatrix4x4 prevM = default;
                        NumericsMatrix4x4 prevMi = default;
                        bool instHasProbeSh = false;
                        UnityShaderShVectors instSh = default;
                        NumericsVector4 instOcc = NumericsVector4.One;
                        if (arrHasLightProbes && unifiedMode)
                        {
                            if (inst == 0 && indexMap.IsEmpty)
                            {
                                instHasProbeSh = firstDrawCtx.HasProbeSh;
                                instSh = firstDrawCtx.ProbeSh;
                                instOcc = hasOccMaskSelector ? firstDrawCtx.ProbesOcclusion : NumericsVector4.One;
                            }
                            else if (item.LightmapIndex < 0 && _lightProbeField != null && item.LightProbeUsage == 1)
                            {
                                var worldCenter = item.WorldBoundsExtentUnity != default || item.WorldCenterUnity != default
                                    ? item.WorldCenterUnity
                                    : new NumericsVector3(item.WorldUnity.M41, item.WorldUnity.M42, item.WorldUnity.M43);
                                var probeAnchorUnity = item.HasProbeAnchor ? item.ProbeAnchorWorldUnity : worldCenter;
                                instHasProbeSh = TryEvaluateLightProbeForDraw(in item, probeAnchorUnity, out instSh, out instOcc);
                                if (!hasOccMaskSelector || !hasShadowmaskOrMainOcc)
                                {
                                    instOcc = NumericsVector4.One;
                                }
                            }
                        }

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
                                case InstancedFieldKind.PreviousModel:
                                case InstancedFieldKind.PreviousInverseModel:
                                {
                                    if (!hasPrevMatrices)
                                    {
                                        var invW = ResolvePerDrawMatrix(PerDrawMatrixKind.WorldToObject, ref matCache, view, projection);
                                        ulong instanceKey = item.StableInstanceKey != 0
                                            ? item.StableInstanceKey
                                            : Scene3DMotionHistoryTracker.ComputeInstanceKey(item.MeshKey, item.ItemIndex, 0);
                                        _motionTracker.ResolveInstancePreviousMatrices(instanceKey, in matCache.World, in invW, out prevM, out prevMi);
                                        hasPrevMatrices = true;
                                    }
                                    if (field.Kind == InstancedFieldKind.PreviousModel)
                                        WriteMatrixInto(dest, fieldOff, field.Rows, field.Columns, in prevM);
                                    else
                                        WriteMatrixInto(dest, fieldOff, field.Rows, field.Columns, in prevMi);
                                    break;
                                }
                                case InstancedFieldKind.ModelView:
                                {
                                    var mv = ResolvePerDrawMatrix(PerDrawMatrixKind.ModelView, ref matCache, view, projection);
                                    WriteMatrixInto(dest, fieldOff, field.Rows, field.Columns, in mv);
                                    break;
                                }
                                case InstancedFieldKind.TransposeModelView:
                                {
                                    var tmv = ResolvePerDrawMatrix(PerDrawMatrixKind.TransposeModelView, ref matCache, view, projection);
                                    WriteMatrixInto(dest, fieldOff, field.Rows, field.Columns, in tmv);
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
                                case InstancedFieldKind.DynamicLightmapST:
                                {
                                    var dynSt = item.DynamicLightmapScaleOffset;
                                    var resolvedDynSt = firstDrawCtx.DynamicLightmap != null && !(dynSt.X == 0f && dynSt.Y == 0f)
                                        ? dynSt
                                        : identitySt;
                                    WriteVectorRaw(dest, fieldOff, field.Columns, resolvedDynSt);
                                    break;
                                }
                                case InstancedFieldKind.ShAr:
                                    if (unifiedMode)
                                        WriteVectorRaw(dest, fieldOff, field.Columns, instHasProbeSh ? instSh.ShAr : frameCtx.AmbientSh.ShAr);
                                    else
                                        tmpl.Slice(field.RelativeOffset, field.Columns * 4).CopyTo(dest.Slice(fieldOff, field.Columns * 4));
                                    break;
                                case InstancedFieldKind.ShAg:
                                    if (unifiedMode)
                                        WriteVectorRaw(dest, fieldOff, field.Columns, instHasProbeSh ? instSh.ShAg : frameCtx.AmbientSh.ShAg);
                                    else
                                        tmpl.Slice(field.RelativeOffset, field.Columns * 4).CopyTo(dest.Slice(fieldOff, field.Columns * 4));
                                    break;
                                case InstancedFieldKind.ShAb:
                                    if (unifiedMode)
                                        WriteVectorRaw(dest, fieldOff, field.Columns, instHasProbeSh ? instSh.ShAb : frameCtx.AmbientSh.ShAb);
                                    else
                                        tmpl.Slice(field.RelativeOffset, field.Columns * 4).CopyTo(dest.Slice(fieldOff, field.Columns * 4));
                                    break;
                                case InstancedFieldKind.ShBr:
                                    if (unifiedMode)
                                        WriteVectorRaw(dest, fieldOff, field.Columns, instHasProbeSh ? instSh.ShBr : frameCtx.AmbientSh.ShBr);
                                    else
                                        tmpl.Slice(field.RelativeOffset, field.Columns * 4).CopyTo(dest.Slice(fieldOff, field.Columns * 4));
                                    break;
                                case InstancedFieldKind.ShBg:
                                    if (unifiedMode)
                                        WriteVectorRaw(dest, fieldOff, field.Columns, instHasProbeSh ? instSh.ShBg : frameCtx.AmbientSh.ShBg);
                                    else
                                        tmpl.Slice(field.RelativeOffset, field.Columns * 4).CopyTo(dest.Slice(fieldOff, field.Columns * 4));
                                    break;
                                case InstancedFieldKind.ShBb:
                                    if (unifiedMode)
                                        WriteVectorRaw(dest, fieldOff, field.Columns, instHasProbeSh ? instSh.ShBb : frameCtx.AmbientSh.ShBb);
                                    else
                                        tmpl.Slice(field.RelativeOffset, field.Columns * 4).CopyTo(dest.Slice(fieldOff, field.Columns * 4));
                                    break;
                                case InstancedFieldKind.ShC:
                                    if (unifiedMode)
                                        WriteVectorRaw(dest, fieldOff, field.Columns, instHasProbeSh ? instSh.ShC : frameCtx.AmbientSh.ShC);
                                    else
                                        tmpl.Slice(field.RelativeOffset, field.Columns * 4).CopyTo(dest.Slice(fieldOff, field.Columns * 4));
                                    break;
                                case InstancedFieldKind.ProbesOcclusion:
                                    if (unifiedMode)
                                        WriteVectorRaw(dest, fieldOff, field.Columns, instOcc);
                                    else
                                        tmpl.Slice(field.RelativeOffset, field.Columns * 4).CopyTo(dest.Slice(fieldOff, field.Columns * 4));
                                    break;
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
                    SetConstantBufferRangeTracked(ref bindState, trackBindState, kind, cb.Slot, _cbRingBuffer, slice.ByteOffset, slice.ByteSize);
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
                    if (_instancedFallbackPackScratch == null || _instancedFallbackPackScratch.Length < len)
                    {
                        _instancedFallbackPackScratch = new byte[Math.Max(CbRingMaxSliceBytes, len)];
                    }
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

        private bool CanUseMdiForInstancedRealPass(CompiledPass instPass, bool includeFragment) =>
            !instPass.HasTessellation
            && instPass.Geometry == null
            && !StageHasInstanceCountSlot(instPass.Vertex)
            && (!includeFragment || !StageHasInstanceCountSlot(instPass.Fragment))
            && (!UsesD3D12RootConstantMdi || TryGetD3D12MdiPatchedVertexStage(instPass.Operation.Pass.Vertex, out _));

        private bool CanUseMdiForInstancedRealMaterial(SceneMaterial material)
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
            bool useD3D12InstIdStream = UsesD3D12RootConstantMdi && !depthOnly;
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
                pipeline = useD3D12InstIdStream
                    ? GetD3D12MdiSinglePassHdrpGBufferPipeline(pass, instPass.Gpu, frontCounterClockwise, layout)
                    : GetSinglePassHdrpGBufferPipeline(pass, instPass.Gpu, frontCounterClockwise, layout);
                bindFragment = true;
            }
            else
            {
                pipeline = useD3D12InstIdStream
                    ? GetD3D12MdiOpaquePipeline(pass, instPass.Gpu, frontCounterClockwise, layout)
                    : GetOpaquePipeline(pass, instPass.Gpu, frontCounterClockwise, layout);
                bindFragment = true;
            }
            byte stencilRef = pass.State.Stencil?.Reference ?? 0;

            if (!bindState.HasPipeline || bindState.LastPipeline != pipeline || bindState.LastStencilRef != stencilRef)
            {
                var (vpX, vpY, vpW, vpH, _) = ResolveCameraViewport(frameCtx.SceneLighting, frameCtx.Width, frameCtx.Height);
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: colorTarget,
                    DepthTarget: _depthTexture,
                    Pipeline: pipeline,
                    ViewportX: vpX,
                    ViewportY: vpY,
                    ViewportWidth: vpW,
                    ViewportHeight: vpH,
                    StencilReference: stencilRef,
                    SecondaryColorTarget: secondaryColorTarget,
                    AdditionalColorTargets: additionalColorTargets));
                bindState.HasPipeline = true;
                bindState.LastPipeline = pipeline;
                bindState.LastStencilRef = stencilRef;
            }

            if (useD3D12InstIdStream)
            {
                EnsureD3D12InstanceIdBuffer(totalInstances);
            }
            BindMeshGeometryZeroIndexOffset(in firstMesh, layout, PreviewPrimitiveTopology.TriangleList, ref bindState, bindInstanceIdStream: useD3D12InstIdStream);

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

            _device.MultiDrawIndexedIndirect(indirectBuffer, checked(indirectCmdOffset * 20), indirectCmdCount);
            LastFrameDrawCallCount++;
            LastFrameInstancedDrawCallCount++;
            LastFrameInstancedInstanceCount += totalInstances;
            RecordVulkanMdiTelemetry(totalInstances, bindlessActive: false, indirectCountActive: false, commandCount: indirectCmdCount);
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
                var (vpX, vpY, vpW, vpH, _) = ResolveCameraViewport(frameCtx.SceneLighting, frameCtx.Width, frameCtx.Height);
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: colorTarget,
                    DepthTarget: _depthTexture,
                    Pipeline: pipeline,
                    ViewportX: vpX,
                    ViewportY: vpY,
                    ViewportWidth: vpW,
                    ViewportHeight: vpH,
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
    }
}
