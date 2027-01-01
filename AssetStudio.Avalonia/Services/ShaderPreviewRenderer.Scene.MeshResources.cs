#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services.OpenGl;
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
        public readonly record struct SharedMeshSliceDesc(
            int MeshKey,
            int StartIndex,
            int IndexCount,
            NumericsVector3 LocalMin,
            NumericsVector3 LocalMax);

        private sealed class SharedGpuMeshBuffers(
            long id,
            GpuBufferHandle stream0,
            GpuBufferHandle stream1,
            GpuBufferHandle stream2,
            GpuBufferHandle monolithicVertices,
            GpuBufferHandle sharedIndices,
            long vertexBytes,
            long sharedIndexBytes,
            int initialRefCount)
        {
            private int _refCount = initialRefCount;

            public long Id { get; } = id;
            public GpuBufferHandle Stream0 { get; } = stream0;
            public GpuBufferHandle Stream1 { get; } = stream1;
            public GpuBufferHandle Stream2 { get; } = stream2;
            public GpuBufferHandle MonolithicVertices { get; } = monolithicVertices;
            public GpuBufferHandle SharedIndices { get; } = sharedIndices;
            public long VertexBytes { get; } = Math.Max(0L, vertexBytes);
            public long SharedIndexBytes { get; } = Math.Max(0L, sharedIndexBytes);
            public int OwnerMeshKey { get; set; }
            public HashSet<int> MemberMeshKeys { get; } = new();

            public bool ReleaseRef() => Interlocked.Decrement(ref _refCount) == 0;
        }

        private sealed class MeshResidencyRecord
        {
            public required int MeshKey { get; init; }
            public required string VbResidencyKey { get; init; }
            public required string IbResidencyKey { get; init; }
            public long TrackedVbBytes { get; set; }
            public long TrackedIbBytes { get; set; }
            public bool HasIbEntry { get; set; }
            public bool VisibleInLastFrame { get; set; }
            public GpuResidencySignals Signals { get; set; }
        }

        private readonly Dictionary<int, MeshResidencyRecord> _meshResidencyRecords = new();
        private long _nextSharedMeshGroupId;

        private readonly record struct SceneMesh(
            GpuBufferHandle Stream0,
            GpuBufferHandle Stream1,
            GpuBufferHandle Stream2,
            GpuBufferHandle MonolithicVertices,
            bool IsExtended,
            bool HasUv0Zw,
            GpuBufferHandle Indices,
            int Count,
            NumericsVector3 LocalMin,
            NumericsVector3 LocalMax,
            int StartIndex = 0,
            bool IsIndex16 = false,
            SharedGpuMeshBuffers? SharedBuffers = null,
            int VertexCount = 0,
            bool IsMutableVertexStreams = false,
            ulong IndexHash = 0,
            ulong Stream2Hash = 0,
            int VertexCapacity = 0,
            int IndexCapacity = 0,
            int Stream2Capacity = 0,
            int ConsecutiveUndersizedFrames = 0,
            int PeakRecentVertexCount = 0,
            int PeakRecentIndexCount = 0)
        {
            public ulong ShadowRevision { get; init; }
            public int IndexByteOffset => StartIndex * (IsIndex16 ? sizeof(ushort) : sizeof(uint));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryGetMeshSlot(int key, out int slot)
        {
            if ((uint)key < DirectTableLimit)
            {
                slot = _meshDirectSlots[key];
                return slot >= 0;
            }
            return _meshOverflowSlots.TryGetValue(key, out slot);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryGetMesh(int key, out SceneMesh mesh)
        {
            if (TryGetMeshSlot(key, out int slot))
            {
                mesh = _denseMeshes[slot];
                return true;
            }
            mesh = default;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ref readonly SceneMesh GetMeshByKey(int key)
        {
            if ((uint)key < DirectTableLimit)
            {
                int slot = _meshDirectSlots[key];
                if (slot >= 0)
                {
                    return ref _denseMeshes[slot];
                }
            }
            else if (_meshOverflowSlots.TryGetValue(key, out int slot))
            {
                return ref _denseMeshes[slot];
            }
            throw new KeyNotFoundException($"Mesh key {key} was not found.");
        }

        private void SetMeshEntry(int key, in SceneMesh mesh)
        {
            var entry = mesh with { ShadowRevision = ++_shadowResourceRevision };
            bool hadPrevious;
            SceneMesh previous;
            if (TryGetMeshSlot(key, out int existingSlot))
            {
                previous = _denseMeshes[existingSlot];
                hadPrevious = true;
                _denseMeshes[existingSlot] = entry;
                _denseMeshOccupied[existingSlot] = true;
                RegisterOrUpdateMeshResidency(key, in entry, in previous, hadPrevious);
                return;
            }

            hadPrevious = false;
            previous = default;
            int slot = _freeMeshSlots.Count > 0 ? _freeMeshSlots.Pop() : _meshSlotHighWater++;
            if (slot >= _denseMeshes.Length)
            {
                int newLen = _denseMeshes.Length * 2;
                Array.Resize(ref _denseMeshes, newLen);
                Array.Resize(ref _denseMeshOccupied, newLen);
            }
            _denseMeshes[slot] = entry;
            _denseMeshOccupied[slot] = true;
            if ((uint)key < DirectTableLimit)
            {
                _meshDirectSlots[key] = slot;
            }
            else
            {
                _meshOverflowSlots[key] = slot;
            }
            _meshCount++;
            RegisterOrUpdateMeshResidency(key, in entry, in previous, hadPrevious);
        }

        private bool RemoveMeshEntry(int key, out SceneMesh previous)
        {
            int slot;
            if ((uint)key < DirectTableLimit)
            {
                slot = _meshDirectSlots[key];
                if (slot < 0)
                {
                    previous = default;
                    return false;
                }
                _meshDirectSlots[key] = -1;
            }
            else if (!_meshOverflowSlots.Remove(key, out slot))
            {
                previous = default;
                return false;
            }

            previous = _denseMeshes[slot];
            _denseMeshes[slot] = default;
            _denseMeshOccupied[slot] = false;
            _freeMeshSlots.Push(slot);
            _meshCount--;
            _shadowResourceRevision++;
            UnregisterMeshResidency(key, in previous);
            return true;
        }

        private static void ComputeStandaloneMeshBytes(in SceneMesh mesh, out long vbBytes, out long ibBytes)
        {
            int vertCount = mesh.VertexCapacity > 0 ? mesh.VertexCapacity : mesh.VertexCount;
            if (vertCount < 0)
            {
                vertCount = 0;
            }

            if (mesh.MonolithicVertices.IsValid)
            {
                vbBytes = (long)vertCount * ShaderPreviewRenderer.VertexStride;
            }
            else
            {
                long perVertex = 0L;
                if (mesh.Stream0.IsValid) perVertex += ShaderPreviewRenderer.PositionUv0VertexStride;
                if (mesh.Stream1.IsValid) perVertex += ShaderPreviewRenderer.ShadingVertexStride;
                if (mesh.IsExtended && mesh.Stream2.IsValid) perVertex += ShaderPreviewRenderer.ExtendedVertexStride;
                vbBytes = (long)vertCount * perVertex;
            }

            int idxCount = mesh.IndexCapacity > 0 ? mesh.IndexCapacity : mesh.Count;
            if (idxCount < 0)
            {
                idxCount = 0;
            }
            ibBytes = mesh.Indices.IsValid ? (long)idxCount * (mesh.IsIndex16 ? sizeof(ushort) : sizeof(uint)) : 0L;
        }

        private void ComputeEffectiveMeshResidencyBytes(int meshKey, in SceneMesh mesh, out long vbBytes, out long ibBytes, out bool hasIbEntry)
        {
            if (mesh.SharedBuffers is { } shared)
            {
                bool isOwner = shared.OwnerMeshKey == meshKey;
                vbBytes = isOwner ? shared.VertexBytes : 0L;
                bool usesSharedIb = mesh.Indices == shared.SharedIndices;
                if (usesSharedIb)
                {
                    ibBytes = isOwner ? shared.SharedIndexBytes : 0L;
                    hasIbEntry = isOwner && shared.SharedIndexBytes > 0L;
                }
                else
                {
                    int idxCount = mesh.IndexCapacity > 0 ? mesh.IndexCapacity : mesh.Count;
                    ibBytes = mesh.Indices.IsValid ? (long)Math.Max(0, idxCount) * (mesh.IsIndex16 ? sizeof(ushort) : sizeof(uint)) : 0L;
                    hasIbEntry = ibBytes > 0L;
                }
                return;
            }

            ComputeStandaloneMeshBytes(in mesh, out vbBytes, out ibBytes);
            hasIbEntry = ibBytes > 0L;
        }

        private void DetachSharedMeshMember(int meshKey, SharedGpuMeshBuffers shared)
        {
            if (!shared.MemberMeshKeys.Remove(meshKey))
            {
                return;
            }

            if (shared.OwnerMeshKey != meshKey || shared.MemberMeshKeys.Count == 0)
            {
                return;
            }

            int nextOwner = 0;
            foreach (int memberKey in shared.MemberMeshKeys)
            {
                nextOwner = memberKey;
                break;
            }

            shared.OwnerMeshKey = nextOwner;
            if (TryGetMesh(nextOwner, out var nextOwnerMesh) && _meshResidencyRecords.TryGetValue(nextOwner, out var nextRecord))
            {
                ComputeEffectiveMeshResidencyBytes(nextOwner, in nextOwnerMesh, out long vbBytes, out long ibBytes, out bool hasIbEntry);
                nextRecord.TrackedVbBytes = vbBytes;
                nextRecord.TrackedIbBytes = ibBytes;
                nextRecord.HasIbEntry = hasIbEntry;
                var manager = EnsureResidencyManager();
                var signals = nextRecord.Signals;
                int capturedOwner = nextOwner;
                manager.RegisterOrUpdate(nextRecord.VbResidencyKey, GpuMemoryCategory.VertexBuffers, vbBytes, in signals, () => EvictMeshFromResidency(capturedOwner));
                if (hasIbEntry)
                {
                    manager.RegisterOrUpdate(nextRecord.IbResidencyKey, GpuMemoryCategory.IndexBuffers, ibBytes, in signals, () => EvictMeshFromResidency(capturedOwner));
                }
                else
                {
                    manager.Unregister(nextRecord.IbResidencyKey);
                }
            }
        }

        private void RegisterOrUpdateMeshResidency(int meshKey, in SceneMesh entry, in SceneMesh previous, bool hadPrevious)
        {
            if (hadPrevious && previous.SharedBuffers is { } prevShared && !ReferenceEquals(prevShared, entry.SharedBuffers))
            {
                DetachSharedMeshMember(meshKey, prevShared);
            }

            if (entry.SharedBuffers is { } nextShared)
            {
                if (nextShared.MemberMeshKeys.Count == 0)
                {
                    nextShared.OwnerMeshKey = meshKey;
                }
                nextShared.MemberMeshKeys.Add(meshKey);
            }

            var manager = EnsureResidencyManager();
            long nowTicks = Stopwatch.GetTimestamp();
            MeshResidencyRecord record;
            if (_meshResidencyRecords.TryGetValue(meshKey, out var existing))
            {
                record = existing;
                record.Signals = record.Signals with
                {
                    LastUsedFrame = _residencyFrameCounter,
                    LastUsedTicks = nowTicks
                };
            }
            else
            {
                record = new MeshResidencyRecord
                {
                    MeshKey = meshKey,
                    VbResidencyKey = $"mesh:{meshKey}:vb",
                    IbResidencyKey = $"mesh:{meshKey}:ib",
                    Signals = new GpuResidencySignals(
                        IsCurrentlyVisible: false,
                        IsUsedBySelectedObject: false,
                        IsNeededForNextFrame: false,
                        ActiveOperationCount: 0,
                        CameraDistanceSq: float.PositiveInfinity,
                        LastUsedFrame: _residencyFrameCounter,
                        LastUsedTicks: nowTicks)
                };
                _meshResidencyRecords[meshKey] = record;
            }

            ComputeEffectiveMeshResidencyBytes(meshKey, in entry, out long vbBytes, out long ibBytes, out bool hasIbEntry);
            record.TrackedVbBytes = vbBytes;
            record.TrackedIbBytes = ibBytes;
            record.HasIbEntry = hasIbEntry;

            var signals = record.Signals;
            int capturedKey = meshKey;
            manager.RegisterOrUpdate(record.VbResidencyKey, GpuMemoryCategory.VertexBuffers, vbBytes, in signals, () => EvictMeshFromResidency(capturedKey));
            if (hasIbEntry)
            {
                manager.RegisterOrUpdate(record.IbResidencyKey, GpuMemoryCategory.IndexBuffers, ibBytes, in signals, () => EvictMeshFromResidency(capturedKey));
            }
            else
            {
                manager.Unregister(record.IbResidencyKey);
            }
        }

        private void UnregisterMeshResidency(int meshKey, in SceneMesh previous)
        {
            if (_meshResidencyRecords.Remove(meshKey, out var record) && _residencyManager != null)
            {
                _residencyManager.Unregister(record.VbResidencyKey);
                _residencyManager.Unregister(record.IbResidencyKey);
            }

            _framePrevVisibleMeshKeys.Remove(meshKey);
            _frameActiveMeshMinDistSq.Remove(meshKey);
            _lastRealMaterialsByMesh.Remove(meshKey);

            if (previous.SharedBuffers is { } shared)
            {
                DetachSharedMeshMember(meshKey, shared);
            }
        }

        internal void UpdateMeshResidencySignal(int meshKey, GpuResidencySignals signal)
        {
            if (_disposed || !_meshResidencyRecords.TryGetValue(meshKey, out var record))
            {
                return;
            }

            record.Signals = signal;
            record.VisibleInLastFrame = signal.IsCurrentlyVisible;
            var manager = EnsureResidencyManager();
            manager.Touch(record.VbResidencyKey, in signal);
            if (record.HasIbEntry)
            {
                manager.Touch(record.IbResidencyKey, in signal);
            }
        }

        private void PinCurrentFrameUploadedMeshes(GpuResidencyManager manager, List<string> pinnedKeys)
        {
            foreach (var record in _meshResidencyRecords.Values)
            {
                if (record.Signals.LastUsedFrame == _residencyFrameCounter)
                {
                    manager.BeginActiveOperation(record.VbResidencyKey);
                    pinnedKeys.Add(record.VbResidencyKey);
                    if (record.HasIbEntry)
                    {
                        manager.BeginActiveOperation(record.IbResidencyKey);
                        pinnedKeys.Add(record.IbResidencyKey);
                    }
                }
            }
        }

        private long EvictMeshFromResidency(int meshKey)
        {
            if (_disposed || !_meshResidencyRecords.TryGetValue(meshKey, out var record))
            {
                return 0L;
            }

            var signals = record.Signals;
            if (signals.ActiveOperationCount > 0 || signals.IsCurrentlyVisible || signals.IsUsedBySelectedObject)
            {
                return 0L;
            }

            if (!RemoveMeshEntry(meshKey, out var previous))
            {
                return 0L;
            }

            long reclaimedBytes;
            using (_device.EnterContextScope())
            {
                ReleaseSceneMesh(in previous, out reclaimedBytes);
            }
            InvalidateGpuOcclusionHistory();
            InvalidateUnifiedDrawListCache();
            return reclaimedBytes;
        }

        private void EvictDistantMeshes(
            IReadOnlySet<int> keepMeshKeys,
            long targetBytesToFree,
            ref long reclaimedBytes,
            out int evictedMeshes,
            List<int>? evictedMeshKeysOut = null)
        {
            evictedMeshes = 0;
            bool hasTarget = targetBytesToFree > 0L;
            if (_meshResidencyRecords.Count == 0 || (hasTarget && reclaimedBytes >= targetBytesToFree))
            {
                return;
            }

            var candidates = new List<(int MeshKey, GpuResidencySignals Signals)>();
            foreach (var kv in _meshResidencyRecords)
            {
                int meshKey = kv.Key;
                if (keepMeshKeys.Contains(meshKey))
                {
                    continue;
                }

                var signals = kv.Value.Signals;
                if (signals.ActiveOperationCount > 0 || signals.IsUsedBySelectedObject || signals.IsCurrentlyVisible)
                {
                    continue;
                }

                candidates.Add((meshKey, signals));
            }

            if (candidates.Count == 0)
            {
                return;
            }

            candidates.Sort(static (left, right) =>
            {
                var ls = left.Signals;
                var rs = right.Signals;
                int cmp = GpuResidencyManager.ComparePriority(in ls, in rs);
                return cmp != 0 ? cmp : left.MeshKey.CompareTo(right.MeshKey);
            });

            for (int i = 0; i < candidates.Count; i++)
            {
                if (hasTarget && reclaimedBytes >= targetBytesToFree)
                {
                    break;
                }

                int meshKey = candidates[i].MeshKey;
                if (RemoveMeshEntry(meshKey, out var previous))
                {
                    ReleaseSceneMesh(in previous, out long freedBytes);
                    reclaimedBytes = SaturatingAddLong(reclaimedBytes, freedBytes);
                    evictedMeshes++;
                    evictedMeshKeysOut?.Add(meshKey);
                }
            }
        }

        private void ResetMeshResidencyState()
        {
            _meshResidencyRecords.Clear();
            _nextSharedMeshGroupId = 0;
        }

        internal int FreeMeshSlotCount => _freeMeshSlots.Count;

        internal int MeshSlotHighWater => _meshSlotHighWater;

        internal int Index16MeshCount
        {
            get
            {
                int count = 0;
                for (int i = 0; i < _meshSlotHighWater; i++)
                {
                    if (_denseMeshOccupied[i] && _denseMeshes[i].IsIndex16)
                    {
                        count++;
                    }
                }
                return count;
            }
        }

        internal int SharedBufferMeshCount
        {
            get
            {
                int count = 0;
                for (int i = 0; i < _meshSlotHighWater; i++)
                {
                    if (_denseMeshOccupied[i] && _denseMeshes[i].SharedBuffers != null)
                    {
                        count++;
                    }
                }
                return count;
            }
        }

        internal int DistinctSharedBufferGroupCount
        {
            get
            {
                HashSet<SharedGpuMeshBuffers>? groups = null;
                for (int i = 0; i < _meshSlotHighWater; i++)
                {
                    if (_denseMeshOccupied[i] && _denseMeshes[i].SharedBuffers is { } shared)
                    {
                        groups ??= new HashSet<SharedGpuMeshBuffers>(ReferenceEqualityComparer.Instance);
                        groups.Add(shared);
                    }
                }
                return groups?.Count ?? 0;
            }
        }

        private void EnsureDefaultVertexStreamBuffer()
        {
            if (!_defaultVertexStreamBuffer.IsValid)
            {
                _defaultVertexStreamBuffer = ShaderPreviewRenderer.CreateDefaultVertexStreamBuffer(_device);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static PreviewVertexLayoutKind ResolveMeshVertexLayout(in SceneMesh mesh, bool depthOrShadowPass, bool canUseSplitDepth20)
        {
            if (mesh.MonolithicVertices.IsValid)
            {
                return PreviewVertexLayoutKind.Monolithic240;
            }
            if (depthOrShadowPass && canUseSplitDepth20 && !mesh.HasUv0Zw)
            {
                return PreviewVertexLayoutKind.SplitDepth20;
            }
            return mesh.IsExtended ? PreviewVertexLayoutKind.SplitExtended240 : PreviewVertexLayoutKind.SplitCompact64;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int ResolveDrawStartIndex(in SceneMesh mesh) =>
            _deviceSupportsIndexBufferOffset ? 0 : mesh.StartIndex;

        internal static bool CanPackIndices16(ReadOnlySpan<uint> indices, int vertexCount, bool forceScalar = false)
        {
            if (vertexCount <= 0 || vertexCount > 65535)
            {
                return false;
            }

            int i = 0;
            int len = indices.Length;
            if (!forceScalar && Vector256.IsHardwareAccelerated && len >= 8)
            {
                var limit = Vector256.Create(65535u);
                ref uint dataRef = ref MemoryMarshal.GetReference(indices);
                int simdLimit = len - 8;
                while (i <= simdLimit)
                {
                    var v = Vector256.LoadUnsafe(ref dataRef, (nuint)i);
                    if (Vector256.ExtractMostSignificantBits(Vector256.GreaterThanOrEqual(v, limit)) != 0u)
                    {
                        return false;
                    }
                    i += 8;
                }
            }
            if (!forceScalar && Vector128.IsHardwareAccelerated && i <= len - 4)
            {
                var limit = Vector128.Create(65535u);
                ref uint dataRef = ref MemoryMarshal.GetReference(indices);
                int simdLimit = len - 4;
                while (i <= simdLimit)
                {
                    var v = Vector128.LoadUnsafe(ref dataRef, (nuint)i);
                    if (Vector128.ExtractMostSignificantBits(Vector128.GreaterThanOrEqual(v, limit)) != 0u)
                    {
                        return false;
                    }
                    i += 4;
                }
            }

            for (; i < len; i++)
            {
                if (indices[i] >= 65535u)
                {
                    return false;
                }
            }
            return true;
        }

        private static int ComputeBucketedMeshElementCount(
            int requestedCount,
            int currentCapacity,
            int elementStride,
            bool growHeadroom = true)
        {
            long safeStride = Math.Max(1L, elementStride);
            long reqBytes = Math.Max(safeStride, (long)Math.Max(1, requestedCount) * safeStride);
            long curBytes = Math.Max(0L, (long)Math.Max(0, currentCapacity) * safeStride);
            long targetBytes = (growHeadroom && reqBytes >= 1024L * 1024L && curBytes == 0L)
                ? reqBytes + reqBytes / 4L
                : reqBytes;
            long align = Math.Max(safeStride, 256L);
            long bucketBytes = GpuBufferGrowthPolicy.ComputeBucketedCapacity(targetBytes, curBytes, align);
            long elements = (bucketBytes + safeStride - 1L) / safeStride;
            return (int)Math.Clamp(elements, Math.Max(1, requestedCount), int.MaxValue);
        }

        private static int ComputeShrunkMeshElementCount(
            int currentCapacity,
            int peakRecentCount,
            int minRequiredCount,
            int elementStride)
        {
            long safeStride = Math.Max(1L, elementStride);
            long curBytes = Math.Max(safeStride, (long)Math.Max(1, currentCapacity) * safeStride);
            long peakBytes = Math.Max(safeStride, (long)Math.Max(1, peakRecentCount) * safeStride);
            long align = Math.Max(safeStride, 256L);
            long shrunkBytes = GpuBufferGrowthPolicy.ComputeShrunkCapacity(curBytes, peakBytes, align);
            long elements = (shrunkBytes + safeStride - 1L) / safeStride;
            return (int)Math.Clamp(elements, Math.Max(1, minRequiredCount), Math.Max(1, currentCapacity));
        }

        private GpuBufferHandle CreateTaggedVertexBuffer<T>(
            ReadOnlySpan<T> data,
            bool mutable = false,
            int capacityCount = 0) where T : unmanaged
        {
            int elemStride = Unsafe.SizeOf<T>();
            int targetCount = mutable ? Math.Max(data.Length, capacityCount) : data.Length;
            GpuBufferHandle handle;
            if (targetCount > data.Length)
            {
                int totalBytes = checked(targetCount * elemStride);
                byte[] rented = BigArrayPool<byte>.Shared.Rent(totalBytes);
                try
                {
                    var srcBytes = MemoryMarshal.AsBytes(data);
                    srcBytes.CopyTo(rented.AsSpan(0, totalBytes));
                    rented.AsSpan(srcBytes.Length, totalBytes - srcBytes.Length).Clear();
                    handle = _device.CreateBuffer(rented.AsSpan(0, totalBytes), PreviewBufferKind.Vertex, mutable: true);
                }
                finally
                {
                    BigArrayPool<byte>.Shared.Return(rented);
                }
            }
            else
            {
                handle = _device.CreateBuffer<T>(data, PreviewBufferKind.Vertex, mutable: mutable);
            }

            _device.TagBufferCategory(handle, GpuMemoryCategory.VertexBuffers);
            return handle;
        }

        private void UpdateIndexBufferInPlace(GpuBufferHandle buffer, ReadOnlySpan<uint> indices, bool isIndex16)
        {
            if (isIndex16)
            {
                ushort[] packed = BigArrayPool<ushort>.Shared.Rent(indices.Length);
                try
                {
                    for (int i = 0; i < indices.Length; i++)
                    {
                        packed[i] = (ushort)indices[i];
                    }
                    _device.UpdateBuffer<ushort>(buffer, packed.AsSpan(0, indices.Length));
                }
                finally
                {
                    BigArrayPool<ushort>.Shared.Return(packed);
                }
                return;
            }

            _device.UpdateBuffer<uint>(buffer, indices);
        }

        private GpuBufferHandle CreateIndexBuffer(
            ReadOnlySpan<uint> indices,
            int vertexCount,
            out bool isIndex16,
            bool mutable = false,
            int capacityCount = 0)
        {
            int allocCount = mutable ? Math.Max(indices.Length, capacityCount) : indices.Length;
            GpuBufferHandle handle;
            if (UsesIndex16Buffers && CanPackIndices16(indices, vertexCount))
            {
                ushort[] packed = BigArrayPool<ushort>.Shared.Rent(allocCount);
                try
                {
                    for (int i = 0; i < indices.Length; i++)
                    {
                        packed[i] = (ushort)indices[i];
                    }
                    if (allocCount > indices.Length)
                    {
                        packed.AsSpan(indices.Length, allocCount - indices.Length).Clear();
                    }
                    isIndex16 = true;
                    handle = _device.CreateBuffer<ushort>(packed.AsSpan(0, allocCount), PreviewBufferKind.Index16, mutable: mutable);
                }
                finally
                {
                    BigArrayPool<ushort>.Shared.Return(packed);
                }
            }
            else
            {
                isIndex16 = false;
                if (allocCount > indices.Length)
                {
                    uint[] padded = BigArrayPool<uint>.Shared.Rent(allocCount);
                    try
                    {
                        indices.CopyTo(padded.AsSpan(0, allocCount));
                        padded.AsSpan(indices.Length, allocCount - indices.Length).Clear();
                        handle = _device.CreateBuffer<uint>(padded.AsSpan(0, allocCount), PreviewBufferKind.Index, mutable: mutable);
                    }
                    finally
                    {
                        BigArrayPool<uint>.Shared.Return(padded);
                    }
                }
                else
                {
                    handle = _device.CreateBuffer<uint>(indices, PreviewBufferKind.Index, mutable: mutable);
                }
            }

            _device.TagBufferCategory(handle, GpuMemoryCategory.IndexBuffers);
            return handle;
        }

        private void BindMeshGeometry(
            in SceneMesh mesh,
            PreviewVertexLayoutKind layout,
            PreviewPrimitiveTopology topology,
            ref PassBindState bindState)
        {
            var primaryVb = layout == PreviewVertexLayoutKind.Monolithic240 ? mesh.MonolithicVertices : mesh.Stream0;
            int indexByteOffset = _deviceSupportsIndexBufferOffset ? mesh.IndexByteOffset : 0;
            if (bindState.HasVertexBinding
                && !bindState.LastHasInstanceIdStream
                && bindState.LastVertexBuffer == primaryVb
                && bindState.LastIndexBuffer == mesh.Indices
                && bindState.LastIndexByteOffset == indexByteOffset
                && bindState.LastVertexLayout == layout
                && bindState.LastTopology == topology)
            {
                return;
            }

            if (layout == PreviewVertexLayoutKind.Monolithic240)
            {
                if (indexByteOffset == 0)
                {
                    _device.SetGeometry(mesh.MonolithicVertices, mesh.Indices, ShaderPreviewRenderer.VertexStride, topology);
                }
                else
                {
                    _device.SetGeometry(mesh.MonolithicVertices, mesh.Indices, ShaderPreviewRenderer.VertexStride, topology, indexByteOffset);
                }
            }
            else
            {
                EnsureDefaultVertexStreamBuffer();
                if (layout == PreviewVertexLayoutKind.SplitDepth20)
                {
                    ReadOnlySpan<GpuVertexStreamBinding> streams =
                    [
                        new(mesh.Stream0, ShaderPreviewRenderer.PositionUv0VertexStride),
                        new(_defaultVertexStreamBuffer, 0)
                    ];
                    if (indexByteOffset == 0)
                    {
                        _device.SetVertexStreams(streams, mesh.Indices);
                    }
                    else
                    {
                        _device.SetVertexStreams(streams, mesh.Indices, indexByteOffset);
                    }
                }
                else if (layout == PreviewVertexLayoutKind.SplitCompact64)
                {
                    ReadOnlySpan<GpuVertexStreamBinding> streams =
                    [
                        new(mesh.Stream0, ShaderPreviewRenderer.PositionUv0VertexStride),
                        new(mesh.Stream1, ShaderPreviewRenderer.ShadingVertexStride),
                        new(_defaultVertexStreamBuffer, 0)
                    ];
                    if (indexByteOffset == 0)
                    {
                        _device.SetVertexStreams(streams, mesh.Indices);
                    }
                    else
                    {
                        _device.SetVertexStreams(streams, mesh.Indices, indexByteOffset);
                    }
                }
                else
                {
                    ReadOnlySpan<GpuVertexStreamBinding> streams =
                    [
                        new(mesh.Stream0, ShaderPreviewRenderer.PositionUv0VertexStride),
                        new(mesh.Stream1, ShaderPreviewRenderer.ShadingVertexStride),
                        new(mesh.Stream2, ShaderPreviewRenderer.ExtendedVertexStride),
                        new(_defaultVertexStreamBuffer, 0)
                    ];
                    if (indexByteOffset == 0)
                    {
                        _device.SetVertexStreams(streams, mesh.Indices);
                    }
                    else
                    {
                        _device.SetVertexStreams(streams, mesh.Indices, indexByteOffset);
                    }
                }
                _device.SetTopology(topology);
            }

            bindState.HasVertexBinding = true;
            bindState.LastHasInstanceIdStream = false;
            bindState.LastInstanceIdBuffer = default;
            bindState.LastVertexBuffer = primaryVb;
            bindState.LastIndexBuffer = mesh.Indices;
            bindState.LastIndexByteOffset = indexByteOffset;
            bindState.LastVertexLayout = layout;
            bindState.LastTopology = topology;
        }

        private SceneMesh CreateSceneMesh(ShaderPreviewRenderer.Vertex[] vertices, uint[] indices, NumericsVector3 min, NumericsVector3 max)
        {
            if (UsesSplitVertexStreams)
            {
                ShaderPreviewRenderer.PackSplitStreams(vertices, out var stream0, out var stream1, out var stream2, out bool isExtended);
                bool hasUv0Zw = false;
                if (isExtended)
                {
                    for (int i = 0; i < vertices.Length; i++)
                    {
                        var uv = vertices[i].Uv;
                        if (uv.Z != 0f || uv.W != 0f)
                        {
                            hasUv0Zw = true;
                            break;
                        }
                    }
                }
                GpuBufferHandle vb0 = default, vb1 = default, vb2 = default, ib = default;
                try
                {
                    vb0 = CreateTaggedVertexBuffer<ShaderPreviewRenderer.PositionUv0Vertex>(stream0);
                    vb1 = CreateTaggedVertexBuffer<ShaderPreviewRenderer.ShadingVertex>(stream1);
                    vb2 = isExtended && stream2 != null
                        ? CreateTaggedVertexBuffer<ShaderPreviewRenderer.ExtendedVertex>(stream2)
                        : default;
                    ib = CreateIndexBuffer(indices, stream0.Length, out bool isIndex16);
                    return new SceneMesh(vb0, vb1, vb2, default, isExtended, hasUv0Zw, ib, indices.Length, min, max, StartIndex: 0, IsIndex16: isIndex16, VertexCount: stream0.Length);
                }
                catch
                {
                    ReleaseBuffer(ib);
                    ReleaseBuffer(vb2);
                    ReleaseBuffer(vb1);
                    ReleaseBuffer(vb0);
                    throw;
                }
            }

            GpuBufferHandle monoVb = default, monoIb = default;
            try
            {
                monoIb = CreateIndexBuffer(indices, vertices.Length, out bool monoIsIndex16);
                monoVb = CreateTaggedVertexBuffer<ShaderPreviewRenderer.Vertex>(vertices);
                return new SceneMesh(
                    Stream0: default,
                    Stream1: default,
                    Stream2: default,
                    MonolithicVertices: monoVb,
                    IsExtended: false,
                    HasUv0Zw: false,
                    Indices: monoIb,
                    Count: indices.Length,
                    LocalMin: min,
                    LocalMax: max,
                    StartIndex: 0,
                    IsIndex16: monoIsIndex16,
                    VertexCount: vertices.Length);
            }
            catch
            {
                ReleaseBuffer(monoVb);
                ReleaseBuffer(monoIb);
                throw;
            }
        }

        private void ReleaseSceneMesh(in SceneMesh mesh) =>
            ReleaseSceneMesh(in mesh, out _);

        private void ReleaseSceneMesh(in SceneMesh mesh, out long reclaimedBytes)
        {
            reclaimedBytes = 0L;
            if (mesh.SharedBuffers is { } shared)
            {
                if (mesh.Indices.IsValid && mesh.Indices != shared.SharedIndices)
                {
                    int idxCount = mesh.IndexCapacity > 0 ? mesh.IndexCapacity : mesh.Count;
                    reclaimedBytes = SaturatingAddLong(reclaimedBytes, (long)Math.Max(0, idxCount) * (mesh.IsIndex16 ? sizeof(ushort) : sizeof(uint)));
                    ReleaseBuffer(mesh.Indices);
                }
                if (shared.ReleaseRef())
                {
                    reclaimedBytes = SaturatingAddLong(reclaimedBytes, SaturatingAddLong(shared.VertexBytes, shared.SharedIndexBytes));
                    ReleaseBuffer(shared.Stream0);
                    ReleaseBuffer(shared.Stream1);
                    ReleaseBuffer(shared.Stream2);
                    ReleaseBuffer(shared.MonolithicVertices);
                    ReleaseBuffer(shared.SharedIndices);
                }
                return;
            }

            ComputeStandaloneMeshBytes(in mesh, out long vbBytes, out long ibBytes);
            reclaimedBytes = SaturatingAddLong(vbBytes, ibBytes);
            ReleaseBuffer(mesh.Stream0);
            ReleaseBuffer(mesh.Stream1);
            ReleaseBuffer(mesh.Stream2);
            ReleaseBuffer(mesh.MonolithicVertices);
            ReleaseBuffer(mesh.Indices);
        }

        public void AddMesh(int key, float[] interleavedRightHanded, int[] indicesRightHanded)
        {
            ArgumentNullException.ThrowIfNull(interleavedRightHanded);
            ArgumentNullException.ThrowIfNull(indicesRightHanded);
            ObjectDisposedException.ThrowIf(_disposed, this);

            int vertexCount = interleavedRightHanded.Length / 8;
            var vertices = new ShaderPreviewRenderer.Vertex[vertexCount];
            for (int v = 0; v < vertexCount; v++)
            {
                int o = v * 8;
                vertices[v] = new ShaderPreviewRenderer.Vertex(
                    new NumericsVector4(-interleavedRightHanded[o], interleavedRightHanded[o + 1], interleavedRightHanded[o + 2], 1f),
                    new NumericsVector4(-interleavedRightHanded[o + 3], interleavedRightHanded[o + 4], interleavedRightHanded[o + 5], 0f),
                    new NumericsVector4(1f, 0f, 0f, 1f),
                    NumericsVector4.One,
                    new NumericsVector4(interleavedRightHanded[o + 6], interleavedRightHanded[o + 7], 0f, 0f),
                    BlendWeights: NumericsVector4.UnitX);
            }

            var indices = ConvertSceneIndices(indicesRightHanded);
            SynthesizeUvSpaceTangents(vertices, indices);
            AddMesh(key, vertices, indices);
        }

        public void AddMesh(int key, ShaderPreviewRenderer.Vertex[] vertices, uint[] indices)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (vertices.Length == 0 || indices.Length < 3)
            {
                throw new InvalidDataException("The scene mesh has no triangles.");
            }

            var min = new NumericsVector3(float.PositiveInfinity);
            var max = new NumericsVector3(float.NegativeInfinity);
            for (int i = 0; i < vertices.Length; i++)
            {
                var p = vertices[i].Position;
                if (float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z))
                {
                    var v = new NumericsVector3(p.X, p.Y, p.Z);
                    min = NumericsVector3.Min(min, v);
                    max = NumericsVector3.Max(max, v);
                }
            }
            if (!float.IsFinite(min.X) || !float.IsFinite(max.X))
            {
                min = new NumericsVector3(-0.5f);
                max = new NumericsVector3(0.5f);
            }

            using (_device.EnterContextScope())
            {
                var mesh = CreateSceneMesh(vertices, indices, min, max);
                bool replacing = TryGetMesh(key, out var previous);
                SetMeshEntry(key, in mesh);
                if (replacing)
                {
                    ReleaseSceneMesh(in previous);
                }
            }
            InvalidateGpuOcclusionHistory();
        }

        private static void ResolvePrepackedBounds(
            ShaderPreviewRenderer.PositionUv0Vertex[] stream0,
            ref NumericsVector3 localMin,
            ref NumericsVector3 localMax)
        {
            if (float.IsFinite(localMin.X) && float.IsFinite(localMin.Y) && float.IsFinite(localMin.Z)
                && float.IsFinite(localMax.X) && float.IsFinite(localMax.Y) && float.IsFinite(localMax.Z))
            {
                return;
            }

            localMin = new NumericsVector3(float.PositiveInfinity);
            localMax = new NumericsVector3(float.NegativeInfinity);
            for (int i = 0; i < stream0.Length; i++)
            {
                var p = stream0[i].Position;
                if (float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z))
                {
                    localMin = NumericsVector3.Min(localMin, p);
                    localMax = NumericsVector3.Max(localMax, p);
                }
            }
            if (!float.IsFinite(localMin.X) || !float.IsFinite(localMax.X))
            {
                localMin = new NumericsVector3(-0.5f);
                localMax = new NumericsVector3(0.5f);
            }
        }

        private static bool DetectUv0Zw(ShaderPreviewRenderer.ExtendedVertex[]? stream2)
        {
            if (stream2 == null)
            {
                return false;
            }

            for (int i = 0; i < stream2.Length; i++)
            {
                var uv = stream2[i].Uv0Ext;
                if (uv.Z != 0f || uv.W != 0f)
                {
                    return true;
                }
            }

            return false;
        }

        private static ulong ComputeSpanContentHash(ReadOnlySpan<byte> data)
        {
            const ulong OffsetBasis = 14695981039346656037UL;
            const ulong Prime = 1099511628211UL;
            ulong hash = OffsetBasis ^ (ulong)data.Length;
            ReadOnlySpan<ulong> words = MemoryMarshal.Cast<byte, ulong>(data);
            for (int i = 0; i < words.Length; i++)
            {
                hash ^= words[i];
                hash *= Prime;
            }
            int tailStart = words.Length * sizeof(ulong);
            for (int i = tailStart; i < data.Length; i++)
            {
                hash ^= data[i];
                hash *= Prime;
            }
            return hash;
        }

        public bool UpdateDynamicPrepackedMesh(
            int key,
            ShaderPreviewRenderer.PositionUv0Vertex[] stream0,
            ShaderPreviewRenderer.ShadingVertex[] stream1,
            ShaderPreviewRenderer.ExtendedVertex[]? stream2,
            uint[] indices,
            NumericsVector3 localMin,
            NumericsVector3 localMax)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentNullException.ThrowIfNull(stream0);
            ArgumentNullException.ThrowIfNull(stream1);
            ArgumentNullException.ThrowIfNull(indices);
            if (stream0.Length == 0 || indices.Length < 3)
            {
                throw new InvalidDataException("The scene mesh has no triangles.");
            }
            if (stream1.Length != stream0.Length)
            {
                throw new ArgumentException("Stream 1 vertex count must match stream 0 vertex count.", nameof(stream1));
            }
            if (stream2 != null && stream2.Length != stream0.Length)
            {
                throw new ArgumentException("Stream 2 vertex count must match stream 0 vertex count.", nameof(stream2));
            }

            ResolvePrepackedBounds(stream0, ref localMin, ref localMax);
            bool isExtended = stream2 != null;
            bool hasUv0Zw = isExtended && DetectUv0Zw(stream2);
            bool wantIndex16 = UsesIndex16Buffers && CanPackIndices16(indices, stream0.Length);
            ulong indexHash = ComputeSpanContentHash(MemoryMarshal.AsBytes(indices.AsSpan()));
            ulong stream2Hash = isExtended
                ? ComputeSpanContentHash(MemoryMarshal.AsBytes(stream2!.AsSpan()))
                : 0UL;

            if (TryGetMesh(key, out var existing)
                && existing.SharedBuffers == null
                && existing.IsMutableVertexStreams
                && existing.Indices.IsValid
                && existing.IsIndex16 == wantIndex16)
            {
                int effectiveVertCap = existing.VertexCapacity > 0 ? existing.VertexCapacity : existing.VertexCount;
                int effectiveIdxCap = existing.IndexCapacity > 0 ? existing.IndexCapacity : existing.Count;
                int effectiveStream2Cap = existing.Stream2Capacity > 0 ? existing.Stream2Capacity : existing.VertexCount;
                bool fitsCapacity = stream0.Length <= effectiveVertCap
                    && indices.Length <= effectiveIdxCap
                    && (!isExtended || !UsesSplitVertexStreams || stream2!.Length <= effectiveStream2Cap);

                if (fitsCapacity)
                {
                    bool vertUndersized = effectiveVertCap > 0 && stream0.Length <= effectiveVertCap / 4;
                    bool idxUndersized = effectiveIdxCap > 0 && indices.Length <= effectiveIdxCap / 4;
                    int undersizedFrames = (vertUndersized || idxUndersized) ? existing.ConsecutiveUndersizedFrames + 1 : 0;
                    int peakVerts = undersizedFrames <= 1 ? stream0.Length : Math.Max(existing.PeakRecentVertexCount, stream0.Length);
                    int peakIndices = undersizedFrames <= 1 ? indices.Length : Math.Max(existing.PeakRecentIndexCount, indices.Length);

                    int vertStride = UsesSplitVertexStreams
                        ? ShaderPreviewRenderer.PositionUv0VertexStride
                        : ShaderPreviewRenderer.VertexStride;
                    int idxStride = wantIndex16 ? sizeof(ushort) : sizeof(uint);
                    int shrunkVertTarget = ComputeShrunkMeshElementCount(effectiveVertCap, peakVerts, stream0.Length, vertStride);
                    int shrunkIdxTarget = ComputeShrunkMeshElementCount(effectiveIdxCap, peakIndices, indices.Length, idxStride);
                    bool shouldShrinkVert = shrunkVertTarget < effectiveVertCap
                        && GpuBufferGrowthPolicy.ShouldShrinkOversized(
                            (long)effectiveVertCap * vertStride,
                            (long)peakVerts * vertStride,
                            undersizedFrames);
                    bool shouldShrinkIdx = shrunkIdxTarget < effectiveIdxCap
                        && GpuBufferGrowthPolicy.ShouldShrinkOversized(
                            (long)effectiveIdxCap * idxStride,
                            (long)peakIndices * idxStride,
                            undersizedFrames);
                    bool shouldShrink = shouldShrinkVert || shouldShrinkIdx;

                    if (shouldShrink)
                    {
                        int targetVertCap = shouldShrinkVert ? shrunkVertTarget : effectiveVertCap;
                        int targetIdxCap = shouldShrinkIdx ? shrunkIdxTarget : effectiveIdxCap;
                        AddPrepackedMeshCore(
                            key,
                            stream0,
                            stream1,
                            stream2,
                            indices,
                            localMin,
                            localMax,
                            dynamicVertexStreams: true,
                            overrideVertexCapacity: targetVertCap,
                            overrideIndexCapacity: targetIdxCap);
                        return false;
                    }

                    {
                        bool indexChanged = existing.Count != indices.Length || existing.IndexHash != indexHash;
                        if (UsesSplitVertexStreams
                            && existing.Stream0.IsValid
                            && existing.Stream1.IsValid
                            && existing.IsExtended == isExtended
                            && existing.HasUv0Zw == hasUv0Zw
                            && (!isExtended || existing.Stream2.IsValid))
                        {
                            using (_device.EnterContextScope())
                            {
                                _device.UpdateBuffer<ShaderPreviewRenderer.PositionUv0Vertex>(existing.Stream0, stream0);
                                _device.UpdateBuffer<ShaderPreviewRenderer.ShadingVertex>(existing.Stream1, stream1);
                                if (isExtended && existing.Stream2Hash != stream2Hash)
                                {
                                    _device.UpdateBuffer<ShaderPreviewRenderer.ExtendedVertex>(existing.Stream2, stream2!);
                                }
                                if (indexChanged)
                                {
                                    UpdateIndexBufferInPlace(existing.Indices, indices, wantIndex16);
                                }
                                var updated = existing with
                                {
                                    Count = indices.Length,
                                    LocalMin = localMin,
                                    LocalMax = localMax,
                                    VertexCount = stream0.Length,
                                    IndexHash = indexHash,
                                    Stream2Hash = stream2Hash,
                                    VertexCapacity = effectiveVertCap,
                                    IndexCapacity = effectiveIdxCap,
                                    Stream2Capacity = isExtended ? effectiveStream2Cap : 0,
                                    ConsecutiveUndersizedFrames = undersizedFrames,
                                    PeakRecentVertexCount = peakVerts,
                                    PeakRecentIndexCount = peakIndices
                                };
                                SetMeshEntry(key, in updated);
                            }
                            InvalidateGpuOcclusionHistory();
                            return true;
                        }

                        if (!UsesSplitVertexStreams && existing.MonolithicVertices.IsValid)
                        {
                            var vertices = UnpackSplitStreamsToMonolithic(stream0, stream1, stream2);
                            using (_device.EnterContextScope())
                            {
                                _device.UpdateBuffer<ShaderPreviewRenderer.Vertex>(existing.MonolithicVertices, vertices);
                                if (indexChanged)
                                {
                                    UpdateIndexBufferInPlace(existing.Indices, indices, wantIndex16);
                                }
                                var updated = existing with
                                {
                                    Count = indices.Length,
                                    LocalMin = localMin,
                                    LocalMax = localMax,
                                    VertexCount = stream0.Length,
                                    IndexHash = indexHash,
                                    Stream2Hash = stream2Hash,
                                    VertexCapacity = effectiveVertCap,
                                    IndexCapacity = effectiveIdxCap,
                                    ConsecutiveUndersizedFrames = undersizedFrames,
                                    PeakRecentVertexCount = peakVerts,
                                    PeakRecentIndexCount = peakIndices
                                };
                                SetMeshEntry(key, in updated);
                            }
                            InvalidateGpuOcclusionHistory();
                            return true;
                        }
                    }
                }
            }

            AddPrepackedMeshCore(
                key,
                stream0,
                stream1,
                stream2,
                indices,
                localMin,
                localMax,
                dynamicVertexStreams: true,
                overrideVertexCapacity: 0,
                overrideIndexCapacity: 0);
            return false;
        }

        public void AddPrepackedMesh(
            int key,
            ShaderPreviewRenderer.PositionUv0Vertex[] stream0,
            ShaderPreviewRenderer.ShadingVertex[] stream1,
            ShaderPreviewRenderer.ExtendedVertex[]? stream2,
            uint[] indices,
            NumericsVector3 localMin,
            NumericsVector3 localMax,
            bool dynamicVertexStreams = false) =>
            AddPrepackedMeshCore(
                key,
                stream0,
                stream1,
                stream2,
                indices,
                localMin,
                localMax,
                dynamicVertexStreams,
                overrideVertexCapacity: 0,
                overrideIndexCapacity: 0);

        private void AddPrepackedMeshCore(
            int key,
            ShaderPreviewRenderer.PositionUv0Vertex[] stream0,
            ShaderPreviewRenderer.ShadingVertex[] stream1,
            ShaderPreviewRenderer.ExtendedVertex[]? stream2,
            uint[] indices,
            NumericsVector3 localMin,
            NumericsVector3 localMax,
            bool dynamicVertexStreams,
            int overrideVertexCapacity,
            int overrideIndexCapacity)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentNullException.ThrowIfNull(stream0);
            ArgumentNullException.ThrowIfNull(stream1);
            ArgumentNullException.ThrowIfNull(indices);
            if (stream0.Length == 0 || indices.Length < 3)
            {
                throw new InvalidDataException("The scene mesh has no triangles.");
            }
            if (stream1.Length != stream0.Length)
            {
                throw new ArgumentException("Stream 1 vertex count must match stream 0 vertex count.", nameof(stream1));
            }
            if (stream2 != null && stream2.Length != stream0.Length)
            {
                throw new ArgumentException("Stream 2 vertex count must match stream 0 vertex count.", nameof(stream2));
            }

            ResolvePrepackedBounds(stream0, ref localMin, ref localMax);
            ulong indexHash = dynamicVertexStreams
                ? ComputeSpanContentHash(MemoryMarshal.AsBytes(indices.AsSpan()))
                : 0UL;
            ulong stream2Hash = dynamicVertexStreams && stream2 != null
                ? ComputeSpanContentHash(MemoryMarshal.AsBytes(stream2.AsSpan()))
                : 0UL;

            using (_device.EnterContextScope())
            {
                SceneMesh mesh;
                bool wantIndex16 = UsesIndex16Buffers && CanPackIndices16(indices, stream0.Length);
                int idxStride = wantIndex16 ? sizeof(ushort) : sizeof(uint);
                int vertStride = UsesSplitVertexStreams
                    ? ShaderPreviewRenderer.PositionUv0VertexStride
                    : ShaderPreviewRenderer.VertexStride;
                int vertexCapacity = dynamicVertexStreams
                    ? (overrideVertexCapacity > 0
                        ? Math.Max(stream0.Length, overrideVertexCapacity)
                        : ComputeBucketedMeshElementCount(stream0.Length, 0, vertStride, growHeadroom: true))
                    : stream0.Length;
                int indexCapacity = dynamicVertexStreams
                    ? (overrideIndexCapacity > 0
                        ? Math.Max(indices.Length, overrideIndexCapacity)
                        : ComputeBucketedMeshElementCount(indices.Length, 0, idxStride, growHeadroom: true))
                    : indices.Length;

                if (UsesSplitVertexStreams)
                {
                    bool isExtended = stream2 != null;
                    bool hasUv0Zw = isExtended && DetectUv0Zw(stream2);
                    int stream2Capacity = isExtended ? vertexCapacity : 0;
                    GpuBufferHandle vb0 = default, vb1 = default, vb2 = default, ib = default;
                    try
                    {
                        vb0 = CreateTaggedVertexBuffer<ShaderPreviewRenderer.PositionUv0Vertex>(stream0, mutable: dynamicVertexStreams, capacityCount: vertexCapacity);
                        vb1 = CreateTaggedVertexBuffer<ShaderPreviewRenderer.ShadingVertex>(stream1, mutable: dynamicVertexStreams, capacityCount: vertexCapacity);
                        vb2 = isExtended
                            ? CreateTaggedVertexBuffer<ShaderPreviewRenderer.ExtendedVertex>(stream2!, mutable: dynamicVertexStreams, capacityCount: stream2Capacity)
                            : default;
                        ib = CreateIndexBuffer(indices, stream0.Length, out bool isIndex16, mutable: dynamicVertexStreams, capacityCount: indexCapacity);
                        mesh = new SceneMesh(
                            vb0,
                            vb1,
                            vb2,
                            default,
                            isExtended,
                            hasUv0Zw,
                            ib,
                            indices.Length,
                            localMin,
                            localMax,
                            StartIndex: 0,
                            IsIndex16: isIndex16,
                            VertexCount: stream0.Length,
                            IsMutableVertexStreams: dynamicVertexStreams,
                            IndexHash: indexHash,
                            Stream2Hash: stream2Hash,
                            VertexCapacity: vertexCapacity,
                            IndexCapacity: indexCapacity,
                            Stream2Capacity: stream2Capacity,
                            ConsecutiveUndersizedFrames: 0,
                            PeakRecentVertexCount: stream0.Length,
                            PeakRecentIndexCount: indices.Length);
                    }
                    catch
                    {
                        ReleaseBuffer(ib);
                        ReleaseBuffer(vb2);
                        ReleaseBuffer(vb1);
                        ReleaseBuffer(vb0);
                        throw;
                    }
                }
                else
                {
                    var vertices = UnpackSplitStreamsToMonolithic(stream0, stream1, stream2);
                    if (dynamicVertexStreams)
                    {
                        GpuBufferHandle monoVb = default, monoIb = default;
                        try
                        {
                            monoIb = CreateIndexBuffer(indices, vertices.Length, out bool monoIsIndex16, mutable: true, capacityCount: indexCapacity);
                            monoVb = CreateTaggedVertexBuffer<ShaderPreviewRenderer.Vertex>(vertices, mutable: true, capacityCount: vertexCapacity);
                            mesh = new SceneMesh(
                                Stream0: default,
                                Stream1: default,
                                Stream2: default,
                                MonolithicVertices: monoVb,
                                IsExtended: false,
                                HasUv0Zw: false,
                                Indices: monoIb,
                                Count: indices.Length,
                                LocalMin: localMin,
                                LocalMax: localMax,
                                StartIndex: 0,
                                IsIndex16: monoIsIndex16,
                                VertexCount: stream0.Length,
                                IsMutableVertexStreams: true,
                                IndexHash: indexHash,
                                Stream2Hash: stream2Hash,
                                VertexCapacity: vertexCapacity,
                                IndexCapacity: indexCapacity,
                                Stream2Capacity: 0,
                                ConsecutiveUndersizedFrames: 0,
                                PeakRecentVertexCount: stream0.Length,
                                PeakRecentIndexCount: indices.Length);
                        }
                        catch
                        {
                            ReleaseBuffer(monoVb);
                            ReleaseBuffer(monoIb);
                            throw;
                        }
                    }
                    else
                    {
                        mesh = CreateSceneMesh(vertices, indices, localMin, localMax);
                    }
                }

                bool replacing = TryGetMesh(key, out var previous);
                SetMeshEntry(key, in mesh);
                if (replacing)
                {
                    ReleaseSceneMesh(in previous);
                }
            }
            InvalidateGpuOcclusionHistory();
        }

        public void AddSharedVertexMeshSlices(
            ShaderPreviewRenderer.PositionUv0Vertex[] stream0,
            ShaderPreviewRenderer.ShadingVertex[] stream1,
            ShaderPreviewRenderer.ExtendedVertex[]? stream2,
            uint[] combinedIndices,
            IReadOnlyList<SharedMeshSliceDesc> slices)
        {
            ArgumentNullException.ThrowIfNull(stream0);
            ArgumentNullException.ThrowIfNull(stream1);
            ArgumentNullException.ThrowIfNull(combinedIndices);
            AddSharedVertexMeshSlices(
                stream0.AsSpan(),
                stream1.AsSpan(),
                stream2 != null ? stream2.AsSpan() : ReadOnlySpan<ShaderPreviewRenderer.ExtendedVertex>.Empty,
                combinedIndices.AsSpan(),
                slices);
        }

        internal void AddSharedVertexMeshSlices(
            ReadOnlySpan<ShaderPreviewRenderer.PositionUv0Vertex> stream0,
            ReadOnlySpan<ShaderPreviewRenderer.ShadingVertex> stream1,
            ReadOnlySpan<ShaderPreviewRenderer.ExtendedVertex> stream2,
            ReadOnlySpan<uint> combinedIndices,
            IReadOnlyList<SharedMeshSliceDesc> slices)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentNullException.ThrowIfNull(slices);
            if (stream0.Length == 0 || combinedIndices.Length < 3 || slices.Count == 0)
            {
                throw new InvalidDataException("The shared scene mesh has no triangles.");
            }
            if (stream1.Length != stream0.Length)
            {
                throw new ArgumentException("Stream 1 vertex count must match stream 0 vertex count.", nameof(stream1));
            }
            bool hasStream2 = !stream2.IsEmpty;
            if (hasStream2 && stream2.Length != stream0.Length)
            {
                throw new ArgumentException("Stream 2 vertex count must match stream 0 vertex count.", nameof(stream2));
            }

            for (int i = 0; i < slices.Count; i++)
            {
                var s = slices[i];
                if (s.StartIndex < 0 || s.IndexCount < 3 || (long)s.StartIndex + s.IndexCount > combinedIndices.Length)
                {
                    throw new ArgumentOutOfRangeException(nameof(slices),
                        $"Slice {i} range [{s.StartIndex}, {s.StartIndex + s.IndexCount}) is outside combined index buffer length {combinedIndices.Length}.");
                }
            }

            using (_device.EnterContextScope())
            {
                GpuBufferHandle vb0 = default;
                GpuBufferHandle vb1 = default;
                GpuBufferHandle vb2 = default;
                GpuBufferHandle monolithicVb = default;
                GpuBufferHandle sharedIb = default;
                GpuBufferHandle uncommittedSliceIb = default;
                SharedGpuMeshBuffers? sharedGroup = null;
                int committedSlices = 0;
                bool isExtended = false;
                bool hasUv0Zw = false;

                try
                {
                    if (UsesSplitVertexStreams)
                    {
                        isExtended = hasStream2;
                        if (isExtended)
                        {
                            for (int i = 0; i < stream2.Length; i++)
                            {
                                var uv = stream2[i].Uv0Ext;
                                if (uv.Z != 0f || uv.W != 0f)
                                {
                                    hasUv0Zw = true;
                                    break;
                                }
                            }
                        }
                        vb0 = CreateTaggedVertexBuffer<ShaderPreviewRenderer.PositionUv0Vertex>(stream0);
                        vb1 = CreateTaggedVertexBuffer<ShaderPreviewRenderer.ShadingVertex>(stream1);
                        vb2 = isExtended
                            ? CreateTaggedVertexBuffer<ShaderPreviewRenderer.ExtendedVertex>(stream2)
                            : default;
                    }
                    else
                    {
                        var vertices = UnpackSplitStreamsToMonolithic(stream0, stream1, stream2);
                        monolithicVb = CreateTaggedVertexBuffer<ShaderPreviewRenderer.Vertex>(vertices);
                    }

                    bool canShareIndexBuffer = _deviceSupportsIndexBufferOffset || !_deviceSupportsIndirectDrawing;
                    bool sharedIsIndex16 = false;
                    if (canShareIndexBuffer)
                    {
                        sharedIb = CreateIndexBuffer(combinedIndices, stream0.Length, out sharedIsIndex16);
                    }

                    long sharedVertexBytes = UsesSplitVertexStreams
                        ? (long)stream0.Length * (ShaderPreviewRenderer.PositionUv0VertexStride
                            + ShaderPreviewRenderer.ShadingVertexStride
                            + (isExtended ? ShaderPreviewRenderer.ExtendedVertexStride : 0))
                        : (long)stream0.Length * ShaderPreviewRenderer.VertexStride;
                    long sharedIndexBytes = canShareIndexBuffer
                        ? (long)combinedIndices.Length * (sharedIsIndex16 ? sizeof(ushort) : sizeof(uint))
                        : 0L;
                    sharedGroup = new SharedGpuMeshBuffers(
                        ++_nextSharedMeshGroupId,
                        vb0,
                        vb1,
                        vb2,
                        monolithicVb,
                        sharedIb,
                        sharedVertexBytes,
                        sharedIndexBytes,
                        initialRefCount: slices.Count);

                    for (int i = 0; i < slices.Count; i++)
                    {
                        var slice = slices[i];
                        var localMin = slice.LocalMin;
                        var localMax = slice.LocalMax;
                        if (!float.IsFinite(localMin.X) || !float.IsFinite(localMin.Y) || !float.IsFinite(localMin.Z)
                            || !float.IsFinite(localMax.X) || !float.IsFinite(localMax.Y) || !float.IsFinite(localMax.Z))
                        {
                            localMin = new NumericsVector3(float.PositiveInfinity);
                            localMax = new NumericsVector3(float.NegativeInfinity);
                            int end = slice.StartIndex + slice.IndexCount;
                            for (int idx = slice.StartIndex; idx < end; idx++)
                            {
                                uint vi = combinedIndices[idx];
                                if (vi < (uint)stream0.Length)
                                {
                                    var p = stream0[(int)vi].Position;
                                    if (float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z))
                                    {
                                        localMin = NumericsVector3.Min(localMin, p);
                                        localMax = NumericsVector3.Max(localMax, p);
                                    }
                                }
                            }
                            if (!float.IsFinite(localMin.X) || !float.IsFinite(localMax.X))
                            {
                                localMin = new NumericsVector3(-0.5f);
                                localMax = new NumericsVector3(0.5f);
                            }
                        }

                        GpuBufferHandle sliceIb;
                        int sliceStart;
                        bool sliceIsIndex16;
                        if (canShareIndexBuffer)
                        {
                            sliceIb = sharedIb;
                            sliceStart = slice.StartIndex;
                            sliceIsIndex16 = sharedIsIndex16;
                        }
                        else
                        {
                            sliceIb = CreateIndexBuffer(combinedIndices.Slice(slice.StartIndex, slice.IndexCount), stream0.Length, out sliceIsIndex16);
                            uncommittedSliceIb = sliceIb;
                            sliceStart = 0;
                        }

                        var mesh = new SceneMesh(
                            Stream0: vb0,
                            Stream1: vb1,
                            Stream2: vb2,
                            MonolithicVertices: monolithicVb,
                            IsExtended: isExtended,
                            HasUv0Zw: hasUv0Zw,
                            Indices: sliceIb,
                            Count: slice.IndexCount,
                            LocalMin: localMin,
                            LocalMax: localMax,
                            StartIndex: sliceStart,
                            IsIndex16: sliceIsIndex16,
                            SharedBuffers: sharedGroup,
                            VertexCount: stream0.Length);

                        bool replacing = TryGetMesh(slice.MeshKey, out var previous);
                        SetMeshEntry(slice.MeshKey, in mesh);
                        uncommittedSliceIb = default;
                        committedSlices++;
                        if (replacing)
                        {
                            ReleaseSceneMesh(in previous);
                        }
                    }
                }
                catch
                {
                    if (uncommittedSliceIb.IsValid && uncommittedSliceIb != sharedIb)
                    {
                        ReleaseBuffer(uncommittedSliceIb);
                    }
                    if (sharedGroup == null)
                    {
                        ReleaseBuffer(sharedIb);
                        ReleaseBuffer(monolithicVb);
                        ReleaseBuffer(vb2);
                        ReleaseBuffer(vb1);
                        ReleaseBuffer(vb0);
                    }
                    else
                    {
                        for (int r = committedSlices; r < slices.Count; r++)
                        {
                            if (sharedGroup.ReleaseRef())
                            {
                                ReleaseBuffer(sharedGroup.Stream0);
                                ReleaseBuffer(sharedGroup.Stream1);
                                ReleaseBuffer(sharedGroup.Stream2);
                                ReleaseBuffer(sharedGroup.MonolithicVertices);
                                ReleaseBuffer(sharedGroup.SharedIndices);
                            }
                        }
                    }
                    throw;
                }
            }
            InvalidateGpuOcclusionHistory();
        }

        private static ShaderPreviewRenderer.Vertex[] UnpackSplitStreamsToMonolithic(
            ReadOnlySpan<ShaderPreviewRenderer.PositionUv0Vertex> stream0,
            ReadOnlySpan<ShaderPreviewRenderer.ShadingVertex> stream1,
            ReadOnlySpan<ShaderPreviewRenderer.ExtendedVertex> stream2)
        {
            const float inv255 = 1f / 255f;
            bool hasStream2 = !stream2.IsEmpty;
            var vertices = new ShaderPreviewRenderer.Vertex[stream0.Length];
            for (int i = 0; i < stream0.Length; i++)
            {
                ref readonly var s0 = ref stream0[i];
                ref readonly var s1 = ref stream1[i];
                if (hasStream2)
                {
                    ref readonly var s2 = ref stream2[i];
                    var bi = s2.BoneIndices;
                    var blendIndicesBits = new NumericsVector4(
                        BitConverter.UInt32BitsToSingle(bi.X),
                        BitConverter.UInt32BitsToSingle(bi.Y),
                        BitConverter.UInt32BitsToSingle(bi.Z),
                        BitConverter.UInt32BitsToSingle(bi.W));
                    var blendIndicesFloat = new NumericsVector4(bi.X, bi.Y, bi.Z, bi.W);
                    vertices[i] = new ShaderPreviewRenderer.Vertex(
                        new NumericsVector4(s0.Position, 1f),
                        new NumericsVector4(s1.Normal, 0f),
                        s1.Tangent,
                        s2.ColorHdr,
                        s2.Uv0Ext,
                        s2.Uv1Ext,
                        s2.Uv2,
                        s2.Uv3,
                        s2.Uv4,
                        s2.Uv5,
                        s2.Uv6,
                        s2.Uv7,
                        s2.BoneWeights,
                        blendIndicesBits,
                        blendIndicesFloat);
                }
                else
                {
                    uint rgba = s1.ColorRgba8;
                    var color = new NumericsVector4(
                        (rgba & 0xFFu) * inv255,
                        ((rgba >> 8) & 0xFFu) * inv255,
                        ((rgba >> 16) & 0xFFu) * inv255,
                        ((rgba >> 24) & 0xFFu) * inv255);
                    vertices[i] = new ShaderPreviewRenderer.Vertex(
                        new NumericsVector4(s0.Position, 1f),
                        new NumericsVector4(s1.Normal, 0f),
                        s1.Tangent,
                        color,
                        new NumericsVector4(s0.Uv0.X, s0.Uv0.Y, 0f, 0f),
                        new NumericsVector4(s1.Uv1.X, s1.Uv1.Y, 0f, 0f),
                        BlendWeights: NumericsVector4.UnitX);
                }
            }
            return vertices;
        }

        public void RemoveMesh(int key)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (RemoveMeshEntry(key, out var previous))
            {
                using (_device.EnterContextScope())
                {
                    ReleaseSceneMesh(in previous);
                }
                InvalidateGpuOcclusionHistory();
            }
        }
    }
}
