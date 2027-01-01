#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Vulkan;
using BitOperations = System.Numerics.BitOperations;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private PackedUrpAdditionalLights GetOrPackAdditionalLights(
            IReadOnlyList<Scene3DLightInfo>? additionalLights,
            int reflectionProbeCount,
            ForwardPlusClusterCamera? clusterCamera,
            ProbeAtlas? reflectionAtlas)
        {
            int count = additionalLights?.Count ?? 0;
            if (_cachedPackedAdditionalLinear != null
                && _cachedAdditionalLightsProbeCount == reflectionProbeCount
                && Nullable.Equals(_cachedAdditionalLightsClusterCamera, clusterCamera)
                && ReferenceEquals(_cachedAdditionalLightsClusterAtlas, clusterCamera.HasValue ? reflectionAtlas : null)
                && AdditionalLightsEqual(_cachedAdditionalLightsSource, additionalLights, count))
            {
                return _cachedPackedAdditionalLinear;
            }

            ReadOnlySpan<ForwardPlusProbeBounds> probeBounds = reflectionAtlas != null
                ? reflectionAtlas.ClusterBounds
                : default;
            var packed = UrpRenderPipelineProvider.PackAdditionalLights(
                additionalLights,
                linearColorSpace: true,
                reflectionProbeCount: reflectionProbeCount,
                additionalLightStride: UrpRenderPipelineProvider.AdditionalLightBufferStride,
                clusterCamera: clusterCamera,
                probeBounds: probeBounds);

            if (count == 0)
            {
                _cachedAdditionalLightsSource = Array.Empty<Scene3DLightInfo>();
            }
            else
            {
                var snapshot = new Scene3DLightInfo[count];
                for (int i = 0; i < count; i++)
                {
                    snapshot[i] = additionalLights![i];
                }
                _cachedAdditionalLightsSource = snapshot;
            }
            _cachedAdditionalLightsProbeCount = reflectionProbeCount;
            _cachedAdditionalLightsClusterCamera = clusterCamera;
            _cachedAdditionalLightsClusterAtlas = clusterCamera.HasValue ? reflectionAtlas : null;
            _cachedPackedAdditionalLinear = packed;
            _cachedPackedAdditionalGamma = null;
            _packedAdditionalGeneration++;
            _perObjectLightIndicesCache.Clear();
            return packed;
        }

        private PackedUrpAdditionalLights GetPackedAdditionalLights(SceneFrameContext frameCtx, bool isLinear)
        {
            var linear = frameCtx.PackedAdditionalLinear;
            if (isLinear || linear.Count == 0)
            {
                return linear;
            }

            if (_cachedPackedAdditionalGamma != null)
            {
                return _cachedPackedAdditionalGamma;
            }

            // Pack gamma additional-light colors on demand without re-running Forward+ spatial clustering.
            var gamma = UrpRenderPipelineProvider.PackAdditionalLights(
                _cachedAdditionalLightsSource,
                linearColorSpace: false,
                reflectionProbeCount: _cachedAdditionalLightsProbeCount,
                additionalLightStride: UrpRenderPipelineProvider.AdditionalLightBufferStride,
                clusterCamera: null,
                probeBounds: default);
            _cachedPackedAdditionalGamma = gamma;
            return gamma;
        }

        private static bool AdditionalLightsEqual(Scene3DLightInfo[]? cached, IReadOnlyList<Scene3DLightInfo>? current, int currentCount)
        {
            if (cached?.Length != currentCount) return false;
            for (int i = 0; i < currentCount; i++)
            {
                if (!Equals(cached[i], current![i])) return false;
            }
            return true;
        }

        private long _dynamicForwardPlusUploadedGeneration = -1;
        private PackedUrpAdditionalLights? _dynamicForwardPlusUploadedPacked;
        private long _dynamicForwardPlus4UploadedGeneration = -1;
        private PackedUrpAdditionalLights? _dynamicForwardPlus4UploadedPacked;
        internal int LastFrameDynamicAdditionalLightsUploadCount { get; private set; }
        internal int LastFrameForwardPlusUploadCount { get; private set; }

        private void UploadForwardPlusStructuredBuffers(PackedUrpAdditionalLights packed)
        {
            if (_dynamicForwardPlusZBinSb.IsValid
                && _dynamicForwardPlusTileSb.IsValid
                && _dynamicForwardPlusUploadedGeneration == _packedAdditionalGeneration
                && ReferenceEquals(_dynamicForwardPlusUploadedPacked, packed))
            {
                return;
            }
            UploadOrResizeMutableStructuredBuffer(
                ref _dynamicForwardPlusZBinSb,
                ref _dynamicForwardPlusZBinSbByteLen,
                packed.ZBinBufferBytes,
                stride: 16);
            UploadOrResizeMutableStructuredBuffer(
                ref _dynamicForwardPlusTileSb,
                ref _dynamicForwardPlusTileSbByteLen,
                packed.TileBufferBytes,
                stride: 16);
            _dynamicForwardPlusUploadedGeneration = _packedAdditionalGeneration;
            _dynamicForwardPlusUploadedPacked = packed;
            LastFrameForwardPlusUploadCount++;
        }

        private void UploadForwardPlusStructuredBuffers4(PackedUrpAdditionalLights packed)
        {
            if (_dynamicForwardPlusZBinSb4.IsValid
                && _dynamicForwardPlusTileSb4.IsValid
                && _dynamicForwardPlus4UploadedGeneration == _packedAdditionalGeneration
                && ReferenceEquals(_dynamicForwardPlus4UploadedPacked, packed))
            {
                return;
            }
            UploadOrResizeMutableStructuredBuffer(
                ref _dynamicForwardPlusZBinSb4,
                ref _dynamicForwardPlusZBinSb4ByteLen,
                packed.ZBinBufferBytes,
                stride: 4);
            UploadOrResizeMutableStructuredBuffer(
                ref _dynamicForwardPlusTileSb4,
                ref _dynamicForwardPlusTileSb4ByteLen,
                packed.TileBufferBytes,
                stride: 4);
            _dynamicForwardPlus4UploadedGeneration = _packedAdditionalGeneration;
            _dynamicForwardPlus4UploadedPacked = packed;
            LastFrameForwardPlusUploadCount++;
        }

        private GpuBufferHandle GetOrUpdateDynamicAdditionalLightsBuffer(SceneFrameContext frameCtx, int declaredStride, bool isLinear = true)
        {
            int stride = declaredStride >= UrpRenderPipelineProvider.AdditionalLightBufferStride
                ? declaredStride
                : UrpRenderPipelineProvider.AdditionalLightBufferStride;
            var key = (stride, isLinear);
            if (!_dynamicAdditionalLightsByStride.TryGetValue(key, out var entry))
            {
                entry = new DynamicAdditionalLightsBufferEntry();
                _dynamicAdditionalLightsByStride.Add(key, entry);
            }

            var packed = GetPackedAdditionalLights(frameCtx, isLinear);
            if (!entry.Handle.IsValid
                || entry.LastUpdatedGeneration != _packedAdditionalGeneration
                || !ReferenceEquals(entry.LastUpdatedPacked, packed))
            {
                byte[] data = packed.GetStructuredBufferBytesForStride(stride);
                UploadOrResizeMutableStructuredBuffer(ref entry.Handle, ref entry.ByteLen, data, stride);
                entry.LastUpdatedGeneration = _packedAdditionalGeneration;
                entry.LastUpdatedPacked = packed;
                LastFrameDynamicAdditionalLightsUploadCount++;
            }

            return entry.Handle;
        }

        private sealed class StructuredBufferHysteresis
        {
            public int PeakRecentBytes;
            public int ConsecutiveUndersizedFrames;
        }

        private readonly Dictionary<int, StructuredBufferHysteresis> _structuredBufferHysteresis = new();

        private void UploadOrResizeMutableStructuredBuffer(
            ref GpuBufferHandle handle,
            ref int currentByteLen,
            ReadOnlySpan<byte> data,
            int stride,
            GpuMemoryCategory category = GpuMemoryCategory.StorageBuffers)
        {
            int safeStride = Math.Max(4, stride);
            int targetLen = Math.Max(safeStride, ((data.Length + safeStride - 1) / safeStride) * safeStride);
            bool needGrow = !handle.IsValid || currentByteLen < targetLen;
            bool needShrink = false;
            int shrunkLen = 0;

            if (!needGrow && currentByteLen > safeStride)
            {
                if (!_structuredBufferHysteresis.TryGetValue(handle.Id, out var state))
                {
                    state = new StructuredBufferHysteresis { PeakRecentBytes = targetLen };
                    _structuredBufferHysteresis[handle.Id] = state;
                }

                if (targetLen <= currentByteLen / 4)
                {
                    state.PeakRecentBytes = state.ConsecutiveUndersizedFrames == 0
                        ? targetLen
                        : Math.Max(state.PeakRecentBytes, targetLen);
                    state.ConsecutiveUndersizedFrames++;
                    if (GpuBufferGrowthPolicy.ShouldShrinkOversized(currentByteLen, state.PeakRecentBytes, state.ConsecutiveUndersizedFrames))
                    {
                        long shrunk = GpuBufferGrowthPolicy.ComputeShrunkCapacity(currentByteLen, state.PeakRecentBytes, Math.Max(safeStride, 256L));
                        shrunkLen = (int)Math.Clamp(((shrunk + safeStride - 1L) / safeStride) * safeStride, targetLen, currentByteLen);
                        needShrink = shrunkLen < currentByteLen;
                    }
                }
                else
                {
                    state.ConsecutiveUndersizedFrames = 0;
                    state.PeakRecentBytes = Math.Max(state.PeakRecentBytes, targetLen);
                }
            }

            if (needGrow || needShrink)
            {
                int capacityLen;
                if (needShrink)
                {
                    capacityLen = shrunkLen;
                }
                else
                {
                    long grown = GpuBufferGrowthPolicy.ComputeBucketedCapacity(targetLen, currentByteLen, Math.Max(safeStride, 256L));
                    capacityLen = checked((int)(((grown + safeStride - 1L) / safeStride) * safeStride));
                }

                byte[]? rented = null;
                try
                {
                    ReadOnlySpan<byte> initial = data;
                    if (capacityLen != data.Length)
                    {
                        rented = BigArrayPool<byte>.Shared.Rent(capacityLen);
                        data.CopyTo(rented);
                        rented.AsSpan(data.Length, capacityLen - data.Length).Clear();
                        initial = rented.AsSpan(0, capacityLen);
                    }
                    var replacement = _device.CreateBuffer(initial, PreviewBufferKind.StructuredShaderResource, mutable: true, structureStride: safeStride);
                    _device.TagBufferCategory(replacement, category);
                    if (handle.IsValid)
                    {
                        _structuredBufferHysteresis.Remove(handle.Id);
                    }
                    ReleaseBuffer(handle);
                    handle = replacement;
                    currentByteLen = capacityLen;
                    _structuredBufferHysteresis[handle.Id] = new StructuredBufferHysteresis { PeakRecentBytes = targetLen };
                }
                finally
                {
                    if (rented != null)
                    {
                        BigArrayPool<byte>.Shared.Return(rented);
                    }
                }
                return;
            }
            if (targetLen != data.Length)
            {
                byte[] rented = BigArrayPool<byte>.Shared.Rent(targetLen);
                try
                {
                    data.CopyTo(rented);
                    rented.AsSpan(data.Length, targetLen - data.Length).Clear();
                    _device.UpdateBuffer(handle, rented.AsSpan(0, targetLen));
                }
                finally
                {
                    BigArrayPool<byte>.Shared.Return(rented);
                }
                return;
            }
            _device.UpdateBuffer(handle, data);
        }

        private GpuMemoryTrimResult TrimDynamicStructuredBuffers(GpuMemoryTrimLevel level)
        {
            long reclaimedBytes = 0L;
            int releasedCount = 0;

            if (level >= GpuMemoryTrimLevel.Aggressive)
            {
                foreach (var entry in _dynamicAdditionalLightsByStride.Values)
                {
                    if (entry.Handle.IsValid)
                    {
                        _structuredBufferHysteresis.Remove(entry.Handle.Id);
                        reclaimedBytes += Math.Max(0, entry.ByteLen);
                        releasedCount++;
                        ReleaseBuffer(entry.Handle);
                    }
                }
                _dynamicAdditionalLightsByStride.Clear();

                if (_dynamicForwardPlusZBinSb.IsValid)
                {
                    _structuredBufferHysteresis.Remove(_dynamicForwardPlusZBinSb.Id);
                    reclaimedBytes += Math.Max(0, _dynamicForwardPlusZBinSbByteLen);
                    releasedCount++;
                    ReleaseBuffer(_dynamicForwardPlusZBinSb);
                    _dynamicForwardPlusZBinSb = default;
                    _dynamicForwardPlusZBinSbByteLen = 0;
                }

                if (_dynamicForwardPlusTileSb.IsValid)
                {
                    _structuredBufferHysteresis.Remove(_dynamicForwardPlusTileSb.Id);
                    reclaimedBytes += Math.Max(0, _dynamicForwardPlusTileSbByteLen);
                    releasedCount++;
                    ReleaseBuffer(_dynamicForwardPlusTileSb);
                    _dynamicForwardPlusTileSb = default;
                    _dynamicForwardPlusTileSbByteLen = 0;
                }
                _dynamicForwardPlusUploadedGeneration = -1;
                _dynamicForwardPlusUploadedPacked = null;
                _dynamicForwardPlus4UploadedGeneration = -1;
                _dynamicForwardPlus4UploadedPacked = null;
            }

            return new GpuMemoryTrimResult(reclaimedBytes, releasedCount, ReclaimedSlabs: 0, DrainedRetiredResources: 0, TrimmedDriverMemory: false);
        }
    }
}
