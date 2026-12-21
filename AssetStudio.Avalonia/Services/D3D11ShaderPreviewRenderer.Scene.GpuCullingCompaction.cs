#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
        private static bool CanCompactUnityInstancedStage(CompiledStage stage)
        {
            var perDraw = stage.PerDrawBuffers;
            for (int i = 0; i < perDraw.Length; i++)
            {
                var cb = perDraw[i];
                if (cb.HasInstancedDynamicArrays && cb.InstancedArrays != null)
                {
                    for (int a = 0; a < cb.InstancedArrays.Length; a++)
                    {
                        var arr = cb.InstancedArrays[a];
                        if ((arr.BaseOffset & 3) != 0 || (arr.ElementStride & 3) != 0 || arr.ElementStride <= 0)
                        {
                            return false;
                        }
                    }
                }
                if (cb.InstanceCountSlot is { } countSlot && (countSlot.Offset & 3) != 0)
                {
                    return false;
                }
            }
            return true;
        }

        private static bool CanCompactUnityInstancedPass(CompiledPass instPass, bool includeFragment) =>
            CanCompactUnityInstancedStage(instPass.Vertex)
            && (!includeFragment || CanCompactUnityInstancedStage(instPass.Fragment))
            && (instPass.Geometry == null || CanCompactUnityInstancedStage(instPass.Geometry));

        private int MeasureUniformOnlyInstancedStageCbRingBytes(CompiledStage stage)
        {
            var perDraw = stage.PerDrawBuffers;
            int total = 0;
            for (int i = 0; i < perDraw.Length; i++)
            {
                var cb = perDraw[i];
                if (!cb.HasInstancedDynamicArrays && !cb.InstanceCountSlot.HasValue && CanUseCbRingForBuffer(cb))
                {
                    total += AlignCbRingSize(cb.BaseData!.Length);
                }
            }
            return total;
        }

        private int MeasureUniformOnlyInstancedPassCbRingBytes(CompiledPass instPass, bool includeFragment)
        {
            int total = MeasureUniformOnlyInstancedStageCbRingBytes(instPass.Vertex);
            if (includeFragment)
            {
                total += MeasureUniformOnlyInstancedStageCbRingBytes(instPass.Fragment);
            }
            if (instPass.Geometry != null)
            {
                total += MeasureUniformOnlyInstancedStageCbRingBytes(instPass.Geometry);
            }
            return total;
        }

        private unsafe void PackUniformOnlyInstancedStageToRing(
            nint mappedBase,
            ref int ringWriteOffset,
            CompiledStage stage,
            ref DrawMatrixCache firstCache,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            SceneFrameContext frameCtx,
            ref DrawContext firstDrawCtx,
            bool isLinear)
        {
            var perDraw = stage.PerDrawBuffers;
            for (int i = 0; i < perDraw.Length; i++)
            {
                var cb = perDraw[i];
                if (cb.HasInstancedDynamicArrays || cb.InstanceCountSlot.HasValue || !CanUseCbRingForBuffer(cb))
                {
                    continue;
                }
                int alignedLen = AlignCbRingSize(cb.BaseData!.Length);
                int offset = ringWriteOffset;
                ringWriteOffset += alignedLen;
                var dest = new Span<byte>((void*)(mappedBase + offset), alignedLen);
                cb.BaseData.AsSpan().CopyTo(dest);
                if (alignedLen > cb.BaseData.Length)
                {
                    dest[cb.BaseData.Length..].Clear();
                }
                if (cb.PerDrawMatrices is { Length: > 0 } matrixSlots)
                {
                    for (int s = 0; s < matrixSlots.Length; s++)
                    {
                        ref readonly var slot = ref matrixSlots[s];
                        var mat = ResolvePerDrawMatrix(slot.Kind, ref firstCache, view, projection);
                        WriteMatrixInto(dest, slot.Offset, slot.Rows, slot.Columns, in mat);
                    }
                }
                if (cb.PerDrawVectors is { Length: > 0 } vectorSlots)
                {
                    for (int s = 0; s < vectorSlots.Length; s++)
                    {
                        PatchPerDrawVector(dest, in vectorSlots[s], in firstCache, frameCtx, ref firstDrawCtx, isLinear);
                    }
                }
                AppendChunkSlice(new CbRingSlice(offset, alignedLen));
                LastFrameCbRingSliceCount++;
            }
        }

        private void PackUnityCompactedPassBuffers(
            CompiledPass instPass,
            bool includeFragment,
            ReadOnlySpan<Scene3DShaderDraw> items,
            int startIndex,
            int batchCount,
            bool isMirrored,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            SceneFrameContext frameCtx,
            ref DrawContext firstDrawCtx,
            bool isLinear,
            uint batchIndirectArgUIntOffset,
            uint visibleIndicesBase,
            ref int unityCbByteCursor,
            ref int unityTaskCount,
            ref int unityArrayTaskCount,
            ref int unitySliceCount)
        {
            PopulateInstancedBatchMatrixCaches(items, startIndex, batchCount, isMirrored);
            PackUnityCompactedStageBuffers(instPass.Vertex, ShaderPreviewProgramKind.Vertex, items, startIndex, batchCount,
                isMirrored, view, projection, frameCtx, ref firstDrawCtx, isLinear,
                batchIndirectArgUIntOffset, visibleIndicesBase,
                ref unityCbByteCursor, ref unityTaskCount, ref unityArrayTaskCount, ref unitySliceCount);
            if (includeFragment)
            {
                PackUnityCompactedStageBuffers(instPass.Fragment, ShaderPreviewProgramKind.Pixel, items, startIndex, batchCount,
                    isMirrored, view, projection, frameCtx, ref firstDrawCtx, isLinear,
                    batchIndirectArgUIntOffset, visibleIndicesBase,
                    ref unityCbByteCursor, ref unityTaskCount, ref unityArrayTaskCount, ref unitySliceCount);
            }
            if (instPass.Geometry != null)
            {
                PackUnityCompactedStageBuffers(instPass.Geometry, ShaderPreviewProgramKind.Geometry, items, startIndex, batchCount,
                    isMirrored, view, projection, frameCtx, ref firstDrawCtx, isLinear,
                    batchIndirectArgUIntOffset, visibleIndicesBase,
                    ref unityCbByteCursor, ref unityTaskCount, ref unityArrayTaskCount, ref unitySliceCount);
            }
        }

        private void PackUnityCompactedStageBuffers(
            CompiledStage stage,
            ShaderPreviewProgramKind stageKind,
            ReadOnlySpan<Scene3DShaderDraw> items,
            int startIndex,
            int batchCount,
            bool isMirrored,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            SceneFrameContext frameCtx,
            ref DrawContext firstDrawCtx,
            bool isLinear,
            uint batchIndirectArgUIntOffset,
            uint visibleIndicesBase,
            ref int unityCbByteCursor,
            ref int unityTaskCount,
            ref int unityArrayTaskCount,
            ref int unitySliceCount)
        {
            var perDraw = stage.PerDrawBuffers;
            for (int i = 0; i < perDraw.Length; i++)
            {
                var cb = perDraw[i];
                if (!cb.HasInstancedDynamicArrays && !cb.InstanceCountSlot.HasValue)
                {
                    continue;
                }

                int alignedLen = cb.HasInstancedDynamicArrays
                    ? ComputeInstancedBufferSliceBytes(cb, batchCount)
                    : AlignCbRingSize(cb.BaseData!.Length);
                int byteOffset = unityCbByteCursor;
                unityCbByteCursor += alignedLen;

                EnsureArrayCapacity(ref _cpuUnitySrcCbBytes, unityCbByteCursor, GpuCullInitialUnityCbPoolBytes);
                var dest = _cpuUnitySrcCbBytes.AsSpan(byteOffset, alignedLen);
                dest.Clear();
                PackInstancedBufferInto(dest, cb, items, startIndex, batchCount, isMirrored,
                    view, projection, frameCtx, ref firstDrawCtx, isLinear);

                int firstArrayIdx = unityArrayTaskCount;
                int arrayCount = 0;
                if (cb.InstancedArrays is { Length: > 0 } dynArrays)
                {
                    EnsureArrayCapacity(ref _cpuUnityArrayTasks, unityArrayTaskCount + dynArrays.Length, 64);
                    for (int a = 0; a < dynArrays.Length; a++)
                    {
                        var arr = dynArrays[a];
                        _cpuUnityArrayTasks[unityArrayTaskCount++] = new UnityCbArrayTask
                        {
                            ArrayBaseOffsetUInt = checked((uint)(arr.BaseOffset >> 2)),
                            ElementStrideUInts = checked((uint)(arr.ElementStride >> 2)),
                            MaxElements = checked((uint)Math.Min(batchCount, arr.MaxInstances))
                        };
                        arrayCount++;
                    }
                }

                uint countFieldOffset = cb.InstanceCountSlot is { } countSlot && countSlot.Offset >= 0 && countSlot.Offset + sizeof(uint) <= alignedLen
                    ? checked((uint)(countSlot.Offset >> 2))
                    : UnityCbCompactTask.NoInstanceCountField;
                uint countIsFloat = cb.InstanceCountSlot is { ParamType: 0 or 3 } ? 1u : 0u;

                EnsureArrayCapacity(ref _cpuUnityTasks, unityTaskCount + 1, 64);
                _cpuUnityTasks[unityTaskCount++] = new UnityCbCompactTask
                {
                    BatchIndirectArgUIntOffset = batchIndirectArgUIntOffset,
                    VisibleIndicesBase = visibleIndicesBase,
                    BatchTotalInstances = checked((uint)batchCount),
                    SliceBaseUInt = checked((uint)(byteOffset >> 2)),
                    SliceLengthUInts = checked((uint)(alignedLen >> 2)),
                    InstanceCountFieldUIntOffset = countFieldOffset,
                    InstanceCountIsFloat = countIsFloat,
                    FirstArrayTaskIndex = checked((uint)firstArrayIdx),
                    ArrayTaskCount = checked((uint)arrayCount)
                };

                EnsureArrayCapacity(ref _cpuUnityCbSlices, unitySliceCount + 1, 64);
                _cpuUnityCbSlices[unitySliceCount++] = new UnityCbSliceRecord(stageKind, cb.Slot, byteOffset, alignedLen);
            }
        }
    }
}
