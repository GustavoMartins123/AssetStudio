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

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private PackedUrpAdditionalLights GetOrPackAdditionalLights(
            IReadOnlyList<Scene3DLightInfo>? additionalLights,
            int reflectionProbeCount,
            ForwardPlusClusterCamera? clusterCamera = null,
            ProbeAtlas? reflectionAtlas = null)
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
            _packedAdditionalGeneration++;
            _perObjectLightIndicesCache.Clear();
            return packed;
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

        private void UploadForwardPlusStructuredBuffers(PackedUrpAdditionalLights packed)
        {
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
        }

        private GpuBufferHandle GetOrUpdateDynamicAdditionalLightsBuffer(SceneFrameContext frameCtx, int declaredStride)
        {
            int stride = declaredStride >= UrpRenderPipelineProvider.AdditionalLightBufferStride
                ? declaredStride
                : UrpRenderPipelineProvider.AdditionalLightBufferStride;
            if (!_dynamicAdditionalLightsByStride.TryGetValue(stride, out var entry))
            {
                entry = new DynamicAdditionalLightsBufferEntry();
                _dynamicAdditionalLightsByStride.Add(stride, entry);
            }

            if (entry.LastUpdatedFrameId != frameCtx.FrameId || !entry.Handle.IsValid)
            {
                byte[] data = frameCtx.PackedAdditionalLinear.GetStructuredBufferBytesForStride(stride);
                UploadOrResizeMutableStructuredBuffer(ref entry.Handle, ref entry.ByteLen, data, stride);
                entry.LastUpdatedFrameId = frameCtx.FrameId;
            }

            return entry.Handle;
        }

        private void UploadOrResizeMutableStructuredBuffer(ref GpuBufferHandle handle, ref int currentByteLen, ReadOnlySpan<byte> data, int stride)
        {
            int safeStride = Math.Max(4, stride);
            int targetLen = Math.Max(safeStride, ((data.Length + safeStride - 1) / safeStride) * safeStride);
            if (!handle.IsValid || currentByteLen < targetLen)
            {
                long grown = currentByteLen > 0 ? Math.Max((long)targetLen, (long)currentByteLen * 2L) : targetLen;
                int capacityLen = checked((int)(((grown + safeStride - 1) / safeStride) * safeStride));
                byte[]? rented = null;
                try
                {
                    ReadOnlySpan<byte> initial = data;
                    if (capacityLen != data.Length)
                    {
                        rented = ArrayPool<byte>.Shared.Rent(capacityLen);
                        data.CopyTo(rented);
                        rented.AsSpan(data.Length, capacityLen - data.Length).Clear();
                        initial = rented.AsSpan(0, capacityLen);
                    }
                    var replacement = _device.CreateBuffer(initial, PreviewBufferKind.StructuredShaderResource, mutable: true, structureStride: safeStride);
                    ReleaseBuffer(handle);
                    handle = replacement;
                    currentByteLen = capacityLen;
                }
                finally
                {
                    if (rented != null)
                    {
                        ArrayPool<byte>.Shared.Return(rented);
                    }
                }
                return;
            }
            if (targetLen != data.Length)
            {
                byte[] rented = ArrayPool<byte>.Shared.Rent(targetLen);
                try
                {
                    data.CopyTo(rented);
                    rented.AsSpan(data.Length, targetLen - data.Length).Clear();
                    _device.UpdateBuffer(handle, rented.AsSpan(0, targetLen));
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
                return;
            }
            _device.UpdateBuffer(handle, data);
        }
    }
}
