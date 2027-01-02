#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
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
        internal static void ComputeConservativeAabbBatchScalar(
            ReadOnlySpan<NumericsVector3> centers,
            ReadOnlySpan<NumericsVector3> extents,
            float pad,
            Span<NumericsVector3> minsOut,
            Span<NumericsVector3> maxsOut)
        {
            var padVec = new NumericsVector3(pad);
            for (int i = 0; i < centers.Length; i++)
            {
                var c = centers[i];
                var e = extents[i];
                var absE = new NumericsVector3(MathF.Abs(e.X), MathF.Abs(e.Y), MathF.Abs(e.Z));
                minsOut[i] = (c - absE) - padVec;
                maxsOut[i] = (c + absE) + padVec;
            }
        }

        internal static void ComputeConservativeAabbBatchSimd(
            ReadOnlySpan<NumericsVector3> centers,
            ReadOnlySpan<NumericsVector3> extents,
            float pad,
            Span<NumericsVector3> minsOut,
            Span<NumericsVector3> maxsOut)
        {
            int count = centers.Length;
            if (count == 0) return;

            ReadOnlySpan<float> cFloats = MemoryMarshal.Cast<NumericsVector3, float>(centers);
            ReadOnlySpan<float> eFloats = MemoryMarshal.Cast<NumericsVector3, float>(extents[..count]);
            Span<float> minFloats = MemoryMarshal.Cast<NumericsVector3, float>(minsOut[..count]);
            Span<float> maxFloats = MemoryMarshal.Cast<NumericsVector3, float>(maxsOut[..count]);

            int totalFloats = cFloats.Length;
            int idx = 0;
            ref float cRef = ref MemoryMarshal.GetReference(cFloats);
            ref float eRef = ref MemoryMarshal.GetReference(eFloats);
            ref float minRef = ref MemoryMarshal.GetReference(minFloats);
            ref float maxRef = ref MemoryMarshal.GetReference(maxFloats);

            if (Vector256.IsHardwareAccelerated && totalFloats >= Vector256<float>.Count)
            {
                var vPad256 = Vector256.Create(pad);
                int limit256 = totalFloats - Vector256<float>.Count;
                for (; idx <= limit256; idx += Vector256<float>.Count)
                {
                    nuint offset = (nuint)idx;
                    var vc = Vector256.LoadUnsafe(ref cRef, offset);
                    var ve = Vector256.Abs(Vector256.LoadUnsafe(ref eRef, offset));
                    ((vc - ve) - vPad256).StoreUnsafe(ref minRef, offset);
                    ((vc + ve) + vPad256).StoreUnsafe(ref maxRef, offset);
                }
            }

            if (Vector128.IsHardwareAccelerated && totalFloats - idx >= Vector128<float>.Count)
            {
                var vPad128 = Vector128.Create(pad);
                int limit128 = totalFloats - Vector128<float>.Count;
                for (; idx <= limit128; idx += Vector128<float>.Count)
                {
                    nuint offset = (nuint)idx;
                    var vc = Vector128.LoadUnsafe(ref cRef, offset);
                    var ve = Vector128.Abs(Vector128.LoadUnsafe(ref eRef, offset));
                    ((vc - ve) - vPad128).StoreUnsafe(ref minRef, offset);
                    ((vc + ve) + vPad128).StoreUnsafe(ref maxRef, offset);
                }
            }

            for (; idx < totalFloats; idx++)
            {
                float c = cFloats[idx];
                float absE = MathF.Abs(eFloats[idx]);
                minFloats[idx] = (c - absE) - pad;
                maxFloats[idx] = (c + absE) + pad;
            }
        }

        internal static void CullAabbBatchAgainstFrustum6Scalar(
            ReadOnlySpan<NumericsVector3> mins,
            ReadOnlySpan<NumericsVector3> maxs,
            ReadOnlySpan<NumericsVector4> planes,
            Span<byte> visibleOut)
        {
            for (int i = 0; i < mins.Length; i++)
            {
                var lo = mins[i];
                var hi = maxs[i];
                byte visible = 1;
                for (int p = 0; p < 6; p++)
                {
                    var pl = planes[p];
                    float px = pl.X >= 0f ? hi.X : lo.X;
                    float py = pl.Y >= 0f ? hi.Y : lo.Y;
                    float pz = pl.Z >= 0f ? hi.Z : lo.Z;
                    if (pl.X * px + pl.Y * py + pl.Z * pz + pl.W < 0f)
                    {
                        visible = 0;
                        break;
                    }
                }
                visibleOut[i] = visible;
            }
        }

        internal static void CullAabbBatchAgainstFrustum6Simd(
            ReadOnlySpan<NumericsVector3> mins,
            ReadOnlySpan<NumericsVector3> maxs,
            ReadOnlySpan<NumericsVector4> planes,
            Span<byte> visibleOut)
        {
            int count = mins.Length;
            if (count == 0) return;

            int i = 0;
            if (Vector256.IsHardwareAccelerated && count >= 8)
            {
                var zero256 = Vector256<float>.Zero;
                for (; i <= count - 8; i += 8)
                {
                    var minX = Vector256.Create(mins[i].X, mins[i + 1].X, mins[i + 2].X, mins[i + 3].X, mins[i + 4].X, mins[i + 5].X, mins[i + 6].X, mins[i + 7].X);
                    var minY = Vector256.Create(mins[i].Y, mins[i + 1].Y, mins[i + 2].Y, mins[i + 3].Y, mins[i + 4].Y, mins[i + 5].Y, mins[i + 6].Y, mins[i + 7].Y);
                    var minZ = Vector256.Create(mins[i].Z, mins[i + 1].Z, mins[i + 2].Z, mins[i + 3].Z, mins[i + 4].Z, mins[i + 5].Z, mins[i + 6].Z, mins[i + 7].Z);
                    var maxX = Vector256.Create(maxs[i].X, maxs[i + 1].X, maxs[i + 2].X, maxs[i + 3].X, maxs[i + 4].X, maxs[i + 5].X, maxs[i + 6].X, maxs[i + 7].X);
                    var maxY = Vector256.Create(maxs[i].Y, maxs[i + 1].Y, maxs[i + 2].Y, maxs[i + 3].Y, maxs[i + 4].Y, maxs[i + 5].Y, maxs[i + 6].Y, maxs[i + 7].Y);
                    var maxZ = Vector256.Create(maxs[i].Z, maxs[i + 1].Z, maxs[i + 2].Z, maxs[i + 3].Z, maxs[i + 4].Z, maxs[i + 5].Z, maxs[i + 6].Z, maxs[i + 7].Z);

                    var outside = zero256;
                    for (int p = 0; p < 6; p++)
                    {
                        var pl = planes[p];
                        var px = pl.X >= 0f ? maxX : minX;
                        var py = pl.Y >= 0f ? maxY : minY;
                        var pz = pl.Z >= 0f ? maxZ : minZ;
                        var dist = Vector256.Create(pl.X) * px + Vector256.Create(pl.Y) * py + Vector256.Create(pl.Z) * pz + Vector256.Create(pl.W);
                        outside |= Vector256.LessThan(dist, zero256);
                    }
                    uint outsideBits = Vector256.ExtractMostSignificantBits(outside);
                    for (int lane = 0; lane < 8; lane++)
                    {
                        visibleOut[i + lane] = (byte)(((outsideBits >> lane) & 1u) ^ 1u);
                    }
                }
            }

            if (Vector128.IsHardwareAccelerated && count - i >= 4)
            {
                var zero128 = Vector128<float>.Zero;
                for (; i <= count - 4; i += 4)
                {
                    var minX = Vector128.Create(mins[i].X, mins[i + 1].X, mins[i + 2].X, mins[i + 3].X);
                    var minY = Vector128.Create(mins[i].Y, mins[i + 1].Y, mins[i + 2].Y, mins[i + 3].Y);
                    var minZ = Vector128.Create(mins[i].Z, mins[i + 1].Z, mins[i + 2].Z, mins[i + 3].Z);
                    var maxX = Vector128.Create(maxs[i].X, maxs[i + 1].X, maxs[i + 2].X, maxs[i + 3].X);
                    var maxY = Vector128.Create(maxs[i].Y, maxs[i + 1].Y, maxs[i + 2].Y, maxs[i + 3].Y);
                    var maxZ = Vector128.Create(maxs[i].Z, maxs[i + 1].Z, maxs[i + 2].Z, maxs[i + 3].Z);

                    var outside = zero128;
                    for (int p = 0; p < 6; p++)
                    {
                        var pl = planes[p];
                        var px = pl.X >= 0f ? maxX : minX;
                        var py = pl.Y >= 0f ? maxY : minY;
                        var pz = pl.Z >= 0f ? maxZ : minZ;
                        var dist = Vector128.Create(pl.X) * px + Vector128.Create(pl.Y) * py + Vector128.Create(pl.Z) * pz + Vector128.Create(pl.W);
                        outside |= Vector128.LessThan(dist, zero128);
                    }
                    uint outsideBits = Vector128.ExtractMostSignificantBits(outside);
                    for (int lane = 0; lane < 4; lane++)
                    {
                        visibleOut[i + lane] = (byte)(((outsideBits >> lane) & 1u) ^ 1u);
                    }
                }
            }

            if (i < count)
            {
                CullAabbBatchAgainstFrustum6Scalar(mins[i..], maxs[i..], planes, visibleOut[i..]);
            }
        }

        internal static int CompareTransparentDraws(
            in Scene3DShaderDraw a,
            int queueA,
            in Scene3DShaderDraw b,
            int queueB)
        {
            int cmp = a.SortingLayerOrder.CompareTo(b.SortingLayerOrder);
            if (cmp != 0)
            {
                return cmp;
            }
            cmp = a.SortingOrder.CompareTo(b.SortingOrder);
            if (cmp != 0)
            {
                return cmp;
            }
            cmp = queueA.CompareTo(queueB);
            if (cmp != 0)
            {
                return cmp;
            }
            cmp = a.RendererPriority.CompareTo(b.RendererPriority);
            if (cmp != 0)
            {
                return cmp;
            }

            float depthA = a.ViewDepth + a.SortingFudge;
            float depthB = b.ViewDepth + b.SortingFudge;
            bool finiteA = float.IsFinite(depthA);
            bool finiteB = float.IsFinite(depthB);
            if (finiteA != finiteB)
            {
                return finiteA ? -1 : 1;
            }
            if (finiteA)
            {
                cmp = depthB.CompareTo(depthA);
                if (cmp != 0)
                {
                    return cmp;
                }
            }

            return a.ItemIndex.CompareTo(b.ItemIndex);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static uint FloatToSortableUInt(float value)
        {
            if (float.IsNaN(value))
            {
                return uint.MaxValue;
            }
            uint bits = BitConverter.SingleToUInt32Bits(value);
            uint mask = (uint)(-(int)(bits >> 31)) | 0x80000000u;
            return bits ^ mask;
        }

        internal static void RadixSortDrawKeys(Span<DrawSortEntry> keys, Span<DrawSortEntry> scratch, ulong varyingBits = ulong.MaxValue)
        {
            int n = keys.Length;
            if (n <= 1)
            {
                return;
            }
            if (n <= 32)
            {
                for (int i = 1; i < n; i++)
                {
                    var cur = keys[i];
                    int j = i - 1;
                    while (j >= 0 && keys[j].Key > cur.Key)
                    {
                        keys[j + 1] = keys[j];
                        j--;
                    }
                    keys[j + 1] = cur;
                }
                return;
            }

            Span<int> counts = stackalloc int[256];
            var src = keys;
            var dst = scratch;
            bool swapped = false;

            for (int pass = 0; pass < 8; pass++)
            {
                int shift = pass << 3;
                if (((varyingBits >> shift) & 0xFFUL) == 0)
                    continue;
                counts.Clear();
                for (int i = 0; i < n; i++)
                {
                    counts[(int)((src[i].Key >> shift) & 0xFFUL)]++;
                }

                // Skip pass completely if every entry shares the same byte value.
                int firstBucket = (int)((src[0].Key >> shift) & 0xFFUL);
                if (counts[firstBucket] == n)
                {
                    continue;
                }

                int sum = 0;
                for (int b = 0; b < 256; b++)
                {
                    int c = counts[b];
                    counts[b] = sum;
                    sum += c;
                }

                for (int i = 0; i < n; i++)
                {
                    var entry = src[i];
                    int bucket = (int)((entry.Key >> shift) & 0xFFUL);
                    dst[counts[bucket]++] = entry;
                }

                var tmp = src;
                src = dst;
                dst = tmp;
                swapped = !swapped;
            }

            if (swapped)
            {
                src.CopyTo(keys);
            }
        }

        internal bool UsesMultiDrawIndirect =>
            _device.Capabilities.SupportsMultiDrawIndirect
            && _device.Capabilities.SupportsDrawIndirectFirstInstance
            && (_device.BackendKind == ShaderPreviewBackendKind.Vulkan
                || (_device is D3D12PreviewDevice d3d12 && d3d12.MultiDrawIndirectEnabled));

        internal bool UsesFallbackMdi =>
            UsesMultiDrawIndirect
            && (_device.BackendKind == ShaderPreviewBackendKind.Vulkan
                || (_device is D3D12PreviewDevice d3d12 && d3d12.CanCompileGpuDrivenShaders));

        internal bool UsesBindlessMdi =>
            UsesFallbackMdi
            && _device.Capabilities.SupportsBindlessTextures
            && _device.Capabilities.MaxBindlessTextures >= 8
            && (_device.BackendKind == ShaderPreviewBackendKind.Vulkan
                || (_device is D3D12PreviewDevice d3d12 && d3d12.CanCompileBindlessShaders));

        internal bool UsesIndirectCount =>
            UsesFallbackMdi
            && _device.Capabilities.SupportsIndirectCount
            && (_device.BackendKind == ShaderPreviewBackendKind.Vulkan
                || (_device is D3D12PreviewDevice d3d12 && d3d12.GpuDrivenEnabled));

        internal bool UsesVulkanMdi => UsesMultiDrawIndirect;
        internal bool UsesVulkanBindlessMdi => UsesBindlessMdi;
        internal bool UsesVulkanIndirectCount => UsesIndirectCount;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool SameSharedGeometryBuffers(
            in SceneMesh first,
            in SceneMesh candidate,
            PreviewVertexLayoutKind firstLayout,
            PreviewVertexLayoutKind candidateLayout)
        {
            if (firstLayout != candidateLayout
                || first.Indices != candidate.Indices
                || first.IsIndex16 != candidate.IsIndex16)
            {
                return false;
            }
            if (firstLayout == PreviewVertexLayoutKind.Monolithic240)
            {
                return first.MonolithicVertices == candidate.MonolithicVertices;
            }
            if (first.Stream0 != candidate.Stream0)
            {
                return false;
            }
            if (firstLayout == PreviewVertexLayoutKind.SplitDepth20)
            {
                return true;
            }
            if (first.Stream1 != candidate.Stream1)
            {
                return false;
            }
            return firstLayout != PreviewVertexLayoutKind.SplitExtended240 || first.Stream2 == candidate.Stream2;
        }

        internal static void RadixSortOpaqueDrawKeys(
            Span<OpaqueDrawSortEntry> keys,
            Span<OpaqueDrawSortEntry> scratch,
            ulong varyingHigh = ulong.MaxValue,
            ulong varyingLow = ulong.MaxValue)
        {
            int n = keys.Length;
            if (n <= 1)
            {
                return;
            }
            if (n <= 32)
            {
                for (int i = 1; i < n; i++)
                {
                    var cur = keys[i];
                    int j = i - 1;
                    while (j >= 0 && (keys[j].High > cur.High || (keys[j].High == cur.High && keys[j].Low > cur.Low)))
                    {
                        keys[j + 1] = keys[j];
                        j--;
                    }
                    keys[j + 1] = cur;
                }
                return;
            }

            Span<int> counts = stackalloc int[256];
            var src = keys;
            var dst = scratch;
            bool swapped = false;

            for (int pass = 0; pass < 16; pass++)
            {
                bool useHigh = pass >= 8;
                int shift = (pass & 7) << 3;
                ulong varying = useHigh ? varyingHigh : varyingLow;
                if (((varying >> shift) & 0xFFUL) == 0)
                {
                    continue;
                }
                counts.Clear();
                if (useHigh)
                {
                    for (int i = 0; i < n; i++)
                    {
                        counts[(int)((src[i].High >> shift) & 0xFFUL)]++;
                    }
                    int firstBucket = (int)((src[0].High >> shift) & 0xFFUL);
                    if (counts[firstBucket] == n)
                    {
                        continue;
                    }
                    int sum = 0;
                    for (int b = 0; b < 256; b++)
                    {
                        int c = counts[b];
                        counts[b] = sum;
                        sum += c;
                    }
                    for (int i = 0; i < n; i++)
                    {
                        var entry = src[i];
                        int bucket = (int)((entry.High >> shift) & 0xFFUL);
                        dst[counts[bucket]++] = entry;
                    }
                }
                else
                {
                    for (int i = 0; i < n; i++)
                    {
                        counts[(int)((src[i].Low >> shift) & 0xFFUL)]++;
                    }
                    int firstBucket = (int)((src[0].Low >> shift) & 0xFFUL);
                    if (counts[firstBucket] == n)
                    {
                        continue;
                    }
                    int sum = 0;
                    for (int b = 0; b < 256; b++)
                    {
                        int c = counts[b];
                        counts[b] = sum;
                        sum += c;
                    }
                    for (int i = 0; i < n; i++)
                    {
                        var entry = src[i];
                        int bucket = (int)((entry.Low >> shift) & 0xFFUL);
                        dst[counts[bucket]++] = entry;
                    }
                }

                var tmp = src;
                src = dst;
                dst = tmp;
                swapped = !swapped;
            }

            if (swapped)
            {
                src.CopyTo(keys);
            }
        }

        internal static void ApplyOpaqueDrawOrder(
            Span<Scene3DShaderDraw> draws,
            Span<OpaqueDrawSortEntry> entries,
            Span<int> srcIndices = default)
        {
            bool hasSrcIndices = srcIndices.Length == draws.Length;
            for (int i = 0; i < draws.Length; i++)
            {
                int source = entries[i].Index;
                if (source == i) continue;

                var first = draws[i];
                int firstSrc = hasSrcIndices ? srcIndices[i] : 0;
                int destination = i;
                do
                {
                    draws[destination] = draws[source];
                    if (hasSrcIndices) srcIndices[destination] = srcIndices[source];
                    entries[destination] = new OpaqueDrawSortEntry(0, 0, destination);
                    destination = source;
                    source = entries[destination].Index;
                } while (source != i);
                draws[destination] = first;
                if (hasSrcIndices) srcIndices[destination] = firstSrc;
                entries[destination] = new OpaqueDrawSortEntry(0, 0, destination);
            }
        }

        internal static void PackOpaqueSortKey128(
            bool isFallback,
            bool frontCcw,
            bool twoSided,
            int rawPipelineId,
            int rawMaterialSlot,
            bool useLightmap,
            int lightmapIndex,
            bool useProbe,
            int reflectionProbeIndex,
            int meshSlotPlusOne,
            float viewDepth,
            out ulong keyHigh,
            out ulong keyLow,
            out bool saturated)
        {
            saturated = false;
            ulong fbBit = isFallback ? 1UL : 0UL;
            ulong ccwBit = frontCcw ? 1UL : 0UL;
            ulong tsBit = twoSided ? 1UL : 0UL;

            uint pipeVal = rawPipelineId >= 0 ? (uint)rawPipelineId : 0u;
            ulong pipelineBits;
            if (pipeVal >= 0x1FFFFFFFu)
            {
                pipelineBits = 0x1FFFFFFFUL;
                saturated = true;
            }
            else
            {
                pipelineBits = pipeVal;
            }

            uint matVal = rawMaterialSlot >= 0 ? (uint)rawMaterialSlot : 0u;
            ulong materialBits;
            if (matVal >= 0xFFFFFFFFu)
            {
                materialBits = 0xFFFFFFFFUL;
                saturated = true;
            }
            else
            {
                materialBits = matVal;
            }

            ulong lmBits = 0UL;
            if (useLightmap)
            {
                uint rawLm = lightmapIndex < 0 ? 0u : unchecked((uint)lightmapIndex + 1u);
                if (rawLm >= 0x3FFFFu)
                {
                    lmBits = 0x3FFFFUL;
                    saturated = true;
                }
                else
                {
                    lmBits = rawLm;
                }
            }

            ulong probeBits = 0UL;
            if (useProbe)
            {
                uint rawProbe = reflectionProbeIndex < 0 ? 0u : unchecked((uint)reflectionProbeIndex + 1u);
                if (rawProbe >= 0x3FFFu)
                {
                    probeBits = 0x3FFFUL;
                    saturated = true;
                }
                else
                {
                    probeBits = rawProbe;
                }
            }

            uint rawMesh = meshSlotPlusOne > 0 ? (uint)meshSlotPlusOne : 0u;
            ulong meshBits;
            if (rawMesh >= 0x3FFFFu)
            {
                meshBits = 0x3FFFFUL;
                saturated = true;
            }
            else
            {
                meshBits = rawMesh;
            }

            ulong logDepth = (ulong)(FloatToSortableUInt(viewDepth) >> 18) & 0x3FFFUL;
            keyHigh = (fbBit << 63)
                | (ccwBit << 62)
                | (tsBit << 61)
                | (pipelineBits << 32)
                | materialBits;
            keyLow = (lmBits << 46)
                | (probeBits << 32)
                | (meshBits << 14)
                | logDepth;
        }

        private void BuildOpaqueSortKey(
            in Scene3DShaderDraw draw,
            bool isShadowPass,
            bool instanceByMaterial,
            out ulong keyHigh,
            out ulong keyLow,
            out bool saturated)
        {
            saturated = false;
            bool frontCcw = IsMirroredTransform(draw.WorldUnity);

            if (draw.IsFallbackPbr)
            {
                var fb = GetFallbackMaterialByKey(draw.MaterialKey);
                bool twoSided = isShadowPass
                    ? (draw.CastShadows == Renderer.ShadowCastingModeTwoSided || fb.DoubleSided)
                    : fb.DoubleSided;

                if (!isShadowPass && !instanceByMaterial && UsesBindlessMdi)
                {
                    bool hasMesh = TryGetMesh(draw.MeshKey, out var sortMesh);
                    var layout = hasMesh
                        ? ResolveMeshVertexLayout(in sortMesh, depthOrShadowPass: false, canUseSplitDepth20: false)
                        : PreviewVertexLayoutKind.Monolithic240;
                    ulong isExtBit = RequiresExtendedFallbackBinding(fb) ? 4UL : 0UL;
                    ulong rawPipeId = (fb.Transparent ? 2UL : 0UL) | (twoSided ? 1UL : 0UL) | isExtBit | ((ulong)(uint)layout << 3);
                    ulong pipelineId;
                    if (rawPipeId >= 0x1FFFFFFFUL)
                    {
                        pipelineId = 0x1FFFFFFFUL;
                        saturated = true;
                    }
                    else
                    {
                        pipelineId = rawPipeId;
                    }
                    uint primaryVbId = layout == PreviewVertexLayoutKind.Monolithic240
                        ? (uint)sortMesh.MonolithicVertices.Id
                        : (uint)sortMesh.Stream0.Id;
                    uint ibId = (uint)sortMesh.Indices.Id;
                    uint samplerId = (uint)(fb.MaterialSampler.IsValid ? fb.MaterialSampler.Id : _fallbackLinearWrapSampler.Id);
                    uint geoHash = (primaryVbId * 2654435761u) ^ (ibId * 2246822519u) ^ (sortMesh.IsIndex16 ? 0x9E3779B9u : 0u) ^ (samplerId * 3266489917u);
                    uint rawProbe = draw.ReflectionProbeIndex < 0 ? 0u : unchecked((uint)draw.ReflectionProbeIndex + 1u);
                    ulong probeBits;
                    if (rawProbe >= 0xFFFFFFFFu)
                    {
                        probeBits = 0xFFFFFFFFUL;
                        saturated = true;
                    }
                    else
                    {
                        probeBits = rawProbe;
                    }
                    ulong fbLogDepth = (ulong)(FloatToSortableUInt(draw.ViewDepth) >> 18) & 0x3FFFUL;
                    keyHigh = (1UL << 63)
                        | ((frontCcw ? 1UL : 0UL) << 62)
                        | ((twoSided ? 1UL : 0UL) << 61)
                        | (pipelineId << 32)
                        | geoHash;
                    keyLow = (probeBits << 32) | fbLogDepth;
                    return;
                }

                int fbPipeId = (fb.Transparent ? 2 : 0) | (twoSided ? 1 : 0);
                int fbMeshSlotPlusOne;
                if (!isShadowPass && UsesFallbackMdi && !instanceByMaterial && TryGetMesh(draw.MeshKey, out var mdiSortMesh))
                {
                    var layout = ResolveMeshVertexLayout(in mdiSortMesh, depthOrShadowPass: false, canUseSplitDepth20: false);
                    uint primaryVbId = layout == PreviewVertexLayoutKind.Monolithic240
                        ? (uint)mdiSortMesh.MonolithicVertices.Id
                        : (uint)mdiSortMesh.Stream0.Id;
                    uint ibId = (uint)mdiSortMesh.Indices.Id;
                    uint geoHash = (primaryVbId * 2654435761u) ^ (ibId * 2246822519u) ^ ((uint)layout * 3266489917u) ^ (mdiSortMesh.IsIndex16 ? 0x9E3779B9u : 0u);
                    fbMeshSlotPlusOne = (int)(geoHash & 0x3FFFEu);
                }
                else
                {
                    fbMeshSlotPlusOne = TryGetMeshSlot(draw.MeshKey, out int mSlot) ? mSlot + 1 : 0;
                }

                PackOpaqueSortKey128(
                    isFallback: true,
                    frontCcw,
                    twoSided,
                    fbPipeId,
                    fb.DenseSlot,
                    useLightmap: !isShadowPass,
                    draw.LightmapIndex,
                    useProbe: !isShadowPass,
                    draw.ReflectionProbeIndex,
                    fbMeshSlotPlusOne,
                    draw.ViewDepth,
                    out keyHigh,
                    out keyLow,
                    out saturated);
                return;
            }

            var mat = GetMaterialByKey(draw.MaterialKey);
            bool matTwoSided = isShadowPass
                ? (draw.CastShadows == Renderer.ShadowCastingModeTwoSided
                    || (mat.ShadowCasterPass?.Operation.Pass.State.Cull ?? mat.PrimaryCull) == ShaderPreviewCull.Off)
                : mat.PrimaryTwoSided;
            int meshSlotPlusOne = TryGetMeshSlot(draw.MeshKey, out int realMeshSlot) ? realMeshSlot + 1 : 0;
            PackOpaqueSortKey128(
                isFallback: false,
                frontCcw,
                matTwoSided,
                mat.PrimaryPipelineSortId,
                mat.DenseSlot,
                useLightmap: !isShadowPass && mat.UsesPerDrawLightmap,
                draw.LightmapIndex,
                useProbe: !isShadowPass && mat.UsesPerDrawSpecCube,
                draw.ReflectionProbeIndex,
                meshSlotPlusOne,
                draw.ViewDepth,
                out keyHigh,
                out keyLow,
                out saturated);
        }

        private int CompareOpaqueDrawsExact(in Scene3DShaderDraw a, in Scene3DShaderDraw b, bool isShadowPass, bool instanceByMaterial)
        {
            int cmp = a.IsFallbackPbr.CompareTo(b.IsFallbackPbr);
            if (cmp != 0) return cmp;
            cmp = IsMirroredTransform(a.WorldUnity).CompareTo(IsMirroredTransform(b.WorldUnity));
            if (cmp != 0) return cmp;

            if (a.IsFallbackPbr)
            {
                var fbA = GetFallbackMaterialByKey(a.MaterialKey);
                var fbB = GetFallbackMaterialByKey(b.MaterialKey);
                bool twoA = isShadowPass ? (a.CastShadows == Renderer.ShadowCastingModeTwoSided || fbA.DoubleSided) : fbA.DoubleSided;
                bool twoB = isShadowPass ? (b.CastShadows == Renderer.ShadowCastingModeTwoSided || fbB.DoubleSided) : fbB.DoubleSided;
                cmp = twoA.CompareTo(twoB);
                if (cmp != 0) return cmp;
                if (!isShadowPass && UsesBindlessMdi && !instanceByMaterial)
                {
                    cmp = a.ReflectionProbeIndex.CompareTo(b.ReflectionProbeIndex);
                    if (cmp != 0) return cmp;
                }
                else
                {
                    cmp = fbA.DenseSlot.CompareTo(fbB.DenseSlot);
                    if (cmp != 0) return cmp;
                }
            }
            else
            {
                var matA = GetMaterialByKey(a.MaterialKey);
                var matB = GetMaterialByKey(b.MaterialKey);
                bool twoA = isShadowPass ? (a.CastShadows == Renderer.ShadowCastingModeTwoSided || (matA.ShadowCasterPass?.Operation.Pass.State.Cull ?? matA.PrimaryCull) == ShaderPreviewCull.Off) : matA.PrimaryTwoSided;
                bool twoB = isShadowPass ? (b.CastShadows == Renderer.ShadowCastingModeTwoSided || (matB.ShadowCasterPass?.Operation.Pass.State.Cull ?? matB.PrimaryCull) == ShaderPreviewCull.Off) : matB.PrimaryTwoSided;
                cmp = twoA.CompareTo(twoB);
                if (cmp != 0) return cmp;
                cmp = matA.PrimaryPipelineSortId.CompareTo(matB.PrimaryPipelineSortId);
                if (cmp != 0) return cmp;
                cmp = matA.DenseSlot.CompareTo(matB.DenseSlot);
                if (cmp != 0) return cmp;
            }

            if (!isShadowPass)
            {
                cmp = a.LightmapIndex.CompareTo(b.LightmapIndex);
                if (cmp != 0) return cmp;
                cmp = a.ReflectionProbeIndex.CompareTo(b.ReflectionProbeIndex);
                if (cmp != 0) return cmp;
            }

            int slotA = TryGetMeshSlot(a.MeshKey, out int sA) ? sA : -1;
            int slotB = TryGetMeshSlot(b.MeshKey, out int sB) ? sB : -1;
            cmp = slotA.CompareTo(slotB);
            if (cmp != 0) return cmp;
            cmp = FloatToSortableUInt(a.ViewDepth).CompareTo(FloatToSortableUInt(b.ViewDepth));
            return cmp != 0 ? cmp : a.ItemIndex.CompareTo(b.ItemIndex);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool IsOpaqueSortKeySaturated(ulong keyHigh, ulong keyLow, bool isShadowPass, bool instanceByMaterial)
        {
            if (((keyHigh >> 32) & 0x1FFFFFFFUL) == 0x1FFFFFFFUL)
            {
                return true;
            }
            if ((keyHigh & (1UL << 63)) != 0 && !isShadowPass && !instanceByMaterial && UsesBindlessMdi)
            {
                return (keyLow >> 32) == 0xFFFFFFFFUL;
            }
            if ((keyHigh & 0xFFFFFFFFUL) == 0xFFFFFFFFUL)
            {
                return true;
            }
            if (!isShadowPass && (((keyLow >> 46) & 0x3FFFFUL) == 0x3FFFFUL || ((keyLow >> 32) & 0x3FFFUL) == 0x3FFFUL))
            {
                return true;
            }
            return ((keyLow >> 14) & 0x3FFFFUL) == 0x3FFFFUL;
        }

        private readonly struct OpaqueDrawExactComparer(
            SceneRenderer renderer,
            List<Scene3DShaderDraw> list,
            bool isShadowPass,
            bool instanceByMaterial) : IComparer<OpaqueDrawSortEntry>
        {
            public int Compare(OpaqueDrawSortEntry a, OpaqueDrawSortEntry b)
            {
                var span = CollectionsMarshal.AsSpan(list);
                return renderer.CompareOpaqueDrawsExact(in span[a.Index], in span[b.Index], isShadowPass, instanceByMaterial);
            }
        }

        private void ResolveSaturatedOpaqueRuns(List<Scene3DShaderDraw> list, Span<OpaqueDrawSortEntry> entries, bool isShadowPass, bool instanceByMaterial)
        {
            int runStart = 0;
            while (runStart < entries.Length)
            {
                ulong keyHigh = entries[runStart].High;
                ulong keyLow = entries[runStart].Low;
                int runEnd = runStart + 1;
                while (runEnd < entries.Length && entries[runEnd].High == keyHigh && entries[runEnd].Low == keyLow)
                {
                    runEnd++;
                }
                int runLen = runEnd - runStart;
                if (runLen > 1 && IsOpaqueSortKeySaturated(keyHigh, keyLow, isShadowPass, instanceByMaterial))
                {
                    var sub = entries.Slice(runStart, runLen);
                    sub.Sort(new OpaqueDrawExactComparer(this, list, isShadowPass, instanceByMaterial));
                }
                runStart = runEnd;
            }
        }

        private void SortOpaqueDrawsRadix(
            List<Scene3DShaderDraw> list,
            bool isShadowPass = false,
            bool instanceByMaterial = false,
            List<int>? srcIndices = null)
        {
            int count = list.Count;
            if (count <= 1)
            {
                return;
            }

            if (_opaqueSortEntriesA.Length < count)
            {
                int cap = Math.Max(64, (int)BitOperations.RoundUpToPowerOf2((uint)count));
                _opaqueSortEntriesA = new OpaqueDrawSortEntry[cap];
                _opaqueSortEntriesB = new OpaqueDrawSortEntry[cap];
            }

            var span = CollectionsMarshal.AsSpan(list);
            var entries = _opaqueSortEntriesA.AsSpan(0, count);
            bool anySaturated = false;
            BuildOpaqueSortKey(in span[0], isShadowPass, instanceByMaterial, out ulong prevHigh, out ulong prevLow, out bool firstSat);
            anySaturated |= firstSat;
            entries[0] = new OpaqueDrawSortEntry(prevHigh, prevLow, 0);
            ulong varyingHigh = 0;
            ulong varyingLow = 0;
            bool ordered = true;
            for (int i = 1; i < count; i++)
            {
                BuildOpaqueSortKey(in span[i], isShadowPass, instanceByMaterial, out ulong keyHigh, out ulong keyLow, out bool sat);
                anySaturated |= sat;
                ordered &= keyHigh > prevHigh || (keyHigh == prevHigh && keyLow >= prevLow);
                varyingHigh |= keyHigh ^ prevHigh;
                varyingLow |= keyLow ^ prevLow;
                entries[i] = new OpaqueDrawSortEntry(keyHigh, keyLow, i);
                prevHigh = keyHigh;
                prevLow = keyLow;
            }
            if (!ordered)
            {
                RadixSortOpaqueDrawKeys(entries, _opaqueSortEntriesB.AsSpan(0, count), varyingHigh, varyingLow);
            }
            if (anySaturated)
            {
                ResolveSaturatedOpaqueRuns(list, entries, isShadowPass, instanceByMaterial);
            }
            else if (ordered)
            {
                return;
            }

            ApplyOpaqueDrawOrder(span, entries, srcIndices != null ? CollectionsMarshal.AsSpan(srcIndices) : default);
        }

        internal static void ApplyDrawOrder(Span<Scene3DShaderDraw> draws, Span<DrawSortEntry> entries)
        {
            // Each entry points to the source for this destination. Close each cycle in place.
            for (int i = 0; i < draws.Length; i++)
            {
                int source = entries[i].Index;
                if (source == i) continue;

                var first = draws[i];
                int destination = i;
                do
                {
                    draws[destination] = draws[source];
                    entries[destination] = new DrawSortEntry(0, destination);
                    destination = source;
                    source = entries[destination].Index;
                } while (source != i);
                draws[destination] = first;
                entries[destination] = new DrawSortEntry(0, destination);
            }
        }

        private int _cbRingLastCommittedOffset;
        private int _cbRingFrameBytesConsumed;
        private int _cbRingPeakUsedBytes;
        private int _cbRingConsecutiveUndersizedFrames;

        private void OnOuterFrameStarted()
        {
            _cbRingLastCommittedOffset = _cbRingOffset;
            _cbRingFrameBytesConsumed = 0;
        }

        private void OnOuterFrameCompleted()
        {
            FlushPendingCbRingBytesConsumed();
            AdvanceCbRingUsageWindow(_cbRingFrameBytesConsumed);
            _cbRingFrameBytesConsumed = 0;
        }

        private void FlushPendingCbRingBytesConsumed()
        {
            if (_cbRingOffset > _cbRingLastCommittedOffset)
            {
                int length = _cbRingOffset - _cbRingLastCommittedOffset;
                _cbRingFrameBytesConsumed += length;
            }
            _cbRingLastCommittedOffset = _cbRingOffset;
        }

        private void AdvanceCbRingUsageWindow(int sampleUsedBytes)
        {
            if (_cbRingAllocatedBytes <= 0)
            {
                _cbRingPeakUsedBytes = 0;
                _cbRingConsecutiveUndersizedFrames = 0;
                return;
            }

            if (sampleUsedBytes <= _cbRingAllocatedBytes / 4)
            {
                _cbRingPeakUsedBytes = _cbRingConsecutiveUndersizedFrames == 0
                    ? sampleUsedBytes
                    : Math.Max(_cbRingPeakUsedBytes, sampleUsedBytes);
                _cbRingConsecutiveUndersizedFrames++;
            }
            else
            {
                _cbRingConsecutiveUndersizedFrames = 0;
                _cbRingPeakUsedBytes = sampleUsedBytes;
            }
        }

        private GpuBufferHandle CreateZeroedConstantBuffer(int byteCount)
        {
            GpuBufferHandle buffer;
            if (_device is D3D11PreviewDevice dx)
            {
                buffer = dx.CreateConstantBuffer(byteCount, dynamicWrite: true);
            }
            else
            {
                byte[] zeros = BigArrayPool<byte>.Shared.Rent(byteCount);
                try
                {
                    zeros.AsSpan(0, byteCount).Clear();
                    buffer = _device.CreateBuffer<byte>(zeros.AsSpan(0, byteCount), PreviewBufferKind.Constant, mutable: true);
                }
                finally
                {
                    BigArrayPool<byte>.Shared.Return(zeros);
                }
            }

            if (buffer.IsValid)
            {
                _device.TagBufferCategory(buffer, GpuMemoryCategory.ConstantBuffers);
            }
            return buffer;
        }

        private bool EnsureCbRingBuffer()
        {
            if (!UsesCbRingBuffer)
            {
                return false;
            }
            if (_cbRingCapacity != 0)
            {
                return true;
            }

            int align = Math.Max(256, _device.Capabilities.ConstantBufferOffsetAlignment);
            align = (int)BitOperations.RoundUpToPowerOf2((uint)align);
            int capacity = ((CbRingCapacityBytes + align - 1) / align) * align;
            GpuBufferHandle buffer = CreateZeroedConstantBuffer(capacity);
            if (!buffer.IsValid)
                throw new InvalidOperationException("Could not allocate the scene constant buffer.");
            _cbRingAlignment = align;
            _cbRingCapacity = capacity;
            _cbRingAllocatedBytes = capacity;
            _cbRingBuffer = buffer;
            _cbRingOffset = 0;
            _cbRingLastCommittedOffset = 0;
            _cbRingFrameBytesConsumed = 0;
            _cbRingPeakUsedBytes = 0;
            _cbRingConsecutiveUndersizedFrames = 0;
            return true;
        }

        private GpuMemoryTrimResult TrimCbRingBuffer(GpuMemoryTrimLevel level)
        {
            if (!_cbRingBuffer.IsValid
                || _cbRingAllocatedBytes <= 0
                || Volatile.Read(ref _activeFrameDepth) > 0
                || _inOomEviction)
            {
                return default;
            }

            int align = Math.Max(256, _cbRingAlignment);
            int baselineBytes = ((CbRingCapacityBytes + align - 1) / align) * align;

            if (level == GpuMemoryTrimLevel.EmergencyOom)
            {
                long reclaimed = _cbRingAllocatedBytes;
                ReleaseBuffer(_cbRingBuffer);
                _cbRingBuffer = default;
                _cbRingCapacity = 0;
                _cbRingAllocatedBytes = 0;
                _cbRingOffset = 0;
                _cbRingLastCommittedOffset = 0;
                _cbRingFrameBytesConsumed = 0;
                _cbRingPeakUsedBytes = 0;
                _cbRingConsecutiveUndersizedFrames = 0;
                return new GpuMemoryTrimResult(reclaimed, ReleasedResources: 1, ReclaimedSlabs: 0, DrainedRetiredResources: 0, TrimmedDriverMemory: false);
            }

            if (_cbRingAllocatedBytes > baselineBytes)
            {
                bool shrinkNow = level >= GpuMemoryTrimLevel.Moderate
                    ? _cbRingPeakUsedBytes <= _cbRingAllocatedBytes / 4
                    : GpuBufferGrowthPolicy.ShouldShrinkOversized(_cbRingAllocatedBytes, _cbRingPeakUsedBytes, _cbRingConsecutiveUndersizedFrames);
                if (shrinkNow)
                {
                    long shrunk = GpuBufferGrowthPolicy.ComputeShrunkCapacity(_cbRingAllocatedBytes, Math.Max(_cbRingPeakUsedBytes, baselineBytes / 2), align);
                    int targetBytes = (int)Math.Clamp(shrunk, baselineBytes, _cbRingAllocatedBytes);
                    if (targetBytes < _cbRingAllocatedBytes)
                    {
                        GpuBufferHandle replacement = CreateZeroedConstantBuffer(targetBytes);
                        if (replacement.IsValid)
                        {
                            long reclaimed = _cbRingAllocatedBytes - targetBytes;
                            ReleaseBuffer(_cbRingBuffer);
                            _cbRingBuffer = replacement;
                            _cbRingAllocatedBytes = targetBytes;
                            _cbRingCapacity = targetBytes;
                            _cbRingOffset = 0;
                            _cbRingLastCommittedOffset = 0;
                            _cbRingFrameBytesConsumed = 0;
                            _cbRingConsecutiveUndersizedFrames = 0;
                            _cbRingPeakUsedBytes = Math.Min(_cbRingPeakUsedBytes, targetBytes);
                            return new GpuMemoryTrimResult(reclaimed, ReleasedResources: 1, ReclaimedSlabs: 0, DrainedRetiredResources: 0, TrimmedDriverMemory: false);
                        }
                    }
                }
            }

            return default;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int AlignCbRingSize(int byteLen) =>
            (byteLen + _cbRingAlignment - 1) & ~(_cbRingAlignment - 1);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool CanUseCbRingForBuffer(CompiledConstantBuffer cb) =>
            cb.SharedShadowLayer == null
            && !cb.IsShadowOrLayerOnly
            && cb.BaseData != null
            && cb.BaseData.Length > 0
            && AlignCbRingSize(cb.BaseData.Length) <= CbRingMaxSliceBytes;

        private int ResolveSpatialReflectionProbeIndex(in Scene3DShaderDraw draw)
        {
            if (draw.ReflectionProbeIndex >= 0 && draw.ReflectionProbeIndex < _reflectionProbes.Count)
            {
                return draw.ReflectionProbeIndex;
            }
            int count = _reflectionProbes.Count;
            if (count == 0)
            {
                return -1;
            }
            int bestIndex = -1;
            int bestImportance = int.MinValue;
            float bestDistSq = float.PositiveInfinity;
            var center = draw.WorldBoundsExtentUnity != default || draw.WorldCenterUnity != default
                ? draw.WorldCenterUnity
                : new NumericsVector3(draw.WorldUnity.M41, draw.WorldUnity.M42, draw.WorldUnity.M43);
            for (int i = 0; i < count; i++)
            {
                var probe = _reflectionProbes[i];
                var pad = new NumericsVector3(probe.BlendDistance);
                var min = probe.BoxMinUnity - pad;
                var max = probe.BoxMaxUnity + pad;
                if (center.X >= min.X && center.X <= max.X
                    && center.Y >= min.Y && center.Y <= max.Y
                    && center.Z >= min.Z && center.Z <= max.Z)
                {
                    float distSq = NumericsVector3.DistanceSquared(center, probe.WorldPositionUnity);
                    if (probe.Importance > bestImportance || (probe.Importance == bestImportance && distSq < bestDistSq))
                    {
                        bestImportance = probe.Importance;
                        bestDistSq = distSq;
                        bestIndex = i;
                    }
                }
            }
            return bestIndex;
        }

        private long _lastBatchLightProbeFieldGeneration = -1;
        private int _lastBatchLightProbeItemIndex = -1;
        private NumericsVector3 _lastBatchLightProbeAnchor;
        private bool _lastBatchLightProbeValid;
        private UnityShaderShVectors _lastBatchLightProbeSh;
        private NumericsVector4 _lastBatchLightProbeOcc;
        private long _lastBatchUrpLiFrameId = -1;
        private int _lastBatchUrpLiCount = -1;
        private int _lastBatchUrpLiItemIndex = -1;
        private NumericsVector3 _lastBatchUrpLiCenter;
        private CachedPerObjectLightIndices _lastBatchUrpLiValue;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryGetCachedLightProbeForBatch(
            in Scene3DShaderDraw draw,
            NumericsVector3 anchor,
            out UnityShaderShVectors sh,
            out NumericsVector4 occlusion)
        {
            if (_lastBatchLightProbeFieldGeneration == _lightProbeFieldGeneration
                && _lastBatchLightProbeItemIndex == draw.ItemIndex
                && _lastBatchLightProbeAnchor == anchor)
            {
                sh = _lastBatchLightProbeSh;
                occlusion = _lastBatchLightProbeOcc;
                return _lastBatchLightProbeValid;
            }

            bool found = TryGetCachedLightProbeForDraw(in draw, anchor, out sh, out occlusion);
            _lastBatchLightProbeFieldGeneration = _lightProbeFieldGeneration;
            _lastBatchLightProbeItemIndex = draw.ItemIndex;
            _lastBatchLightProbeAnchor = anchor;
            _lastBatchLightProbeValid = found;
            _lastBatchLightProbeSh = sh;
            _lastBatchLightProbeOcc = occlusion;
            return found;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool CanBatchRealColorItems(
            in Scene3DShaderDraw first,
            in Scene3DShaderDraw candidate,
            bool firstIsMirrored,
            CompiledPass instPass,
            SceneFrameContext frameCtx,
            bool requireSameMesh = true)
        {
            if (candidate.IsFallbackPbr
                || candidate.MaterialKey != first.MaterialKey
                || (requireSameMesh && candidate.MeshKey != first.MeshKey)
                || first.HeightFog != null
                || candidate.HeightFog != null
                || IsMirroredTransform(candidate.WorldUnity) != firstIsMirrored)
            {
                return false;
            }
            if (instPass.UsesReceiveShadows && candidate.ReceiveShadows != first.ReceiveShadows)
            {
                return false;
            }
            if ((instPass.UsesPerDrawLightmap || instPass.HasPerInstanceLightmapST)
                && candidate.LightmapIndex != first.LightmapIndex
                && (_lightmaps.ContainsKey(first.LightmapIndex) || _lightmaps.ContainsKey(candidate.LightmapIndex)))
            {
                return false;
            }
            if (instPass.UsesPerDrawLightmap || instPass.HasPerInstanceDynamicLightmapST)
            {
                if (candidate.DynamicLightmapIndex != first.DynamicLightmapIndex
                    && (_dynamicLightmaps.ContainsKey(first.DynamicLightmapIndex) || _dynamicLightmaps.ContainsKey(candidate.DynamicLightmapIndex)))
                {
                    return false;
                }
                if (instPass.RequiresSameDynamicLightmapST
                    && first.DynamicLightmapIndex >= 0
                    && _dynamicLightmaps.ContainsKey(first.DynamicLightmapIndex)
                    && candidate.DynamicLightmapScaleOffset != first.DynamicLightmapScaleOffset)
                {
                    return false;
                }
            }
            if (instPass.UsesPerDrawLightProbes && (_lightProbeField != null || _lppvInfos.Count > 0))
            {
                bool bothSampleSameLightmap = instPass.UsesPerDrawLightmap
                    && first.LightmapIndex >= 0
                    && candidate.LightmapIndex == first.LightmapIndex
                    && _lightmaps.ContainsKey(first.LightmapIndex);
                if (!bothSampleSameLightmap)
                {
                    bool hasShadowmaskOrMainOcc = _hasSceneShadowmask
                        || (frameCtx.SceneLighting?.MainLightInfo?.OcclusionMaskChannel is >= 0 and <= 3);
                    bool checkScalarSh = instPass.HasScalarProbeSh;
                    bool checkScalarOcc = instPass.HasScalarProbesOcclusion && hasShadowmaskOrMainOcc;
                    bool canMixNonLppvUsage = !checkScalarSh && !checkScalarOcc
                        && first.LightProbeUsage != 2 && candidate.LightProbeUsage != 2;

                    if ((candidate.LightProbeUsage != first.LightProbeUsage
                            || candidate.LightProbeVolumeOverridePathId != first.LightProbeVolumeOverridePathId
                            || (first.LightProbeVolumeOverridePathId != 0 && !string.Equals(
                                candidate.LightProbeVolumeOverrideSourceFileName,
                                first.LightProbeVolumeOverrideSourceFileName, StringComparison.OrdinalIgnoreCase)))
                        && !canMixNonLppvUsage)
                    {
                        return false;
                    }
                    if (first.LightProbeUsage == 1 && candidate.LightProbeUsage == 1
                        && first.LightmapIndex < 0 && candidate.LightmapIndex < 0
                        && _lightProbeField != null
                        && (checkScalarSh || checkScalarOcc))
                    {
                        var firstAnchor = first.HasProbeAnchor
                            ? first.ProbeAnchorWorldUnity
                            : (first.WorldBoundsExtentUnity != default || first.WorldCenterUnity != default
                                ? first.WorldCenterUnity
                                : new NumericsVector3(first.WorldUnity.M41, first.WorldUnity.M42, first.WorldUnity.M43));
                        var candAnchor = candidate.HasProbeAnchor
                            ? candidate.ProbeAnchorWorldUnity
                            : (candidate.WorldBoundsExtentUnity != default || candidate.WorldCenterUnity != default
                                ? candidate.WorldCenterUnity
                                : new NumericsVector3(candidate.WorldUnity.M41, candidate.WorldUnity.M42, candidate.WorldUnity.M43));
                        if (!TryGetCachedLightProbeForBatch(in first, firstAnchor, out var firstSh, out var firstOcc)
                            || !TryGetCachedLightProbeForDraw(in candidate, candAnchor, out var candSh, out var candOcc)
                            || (checkScalarSh && firstSh != candSh)
                            || (checkScalarOcc && firstOcc != candOcc))
                        {
                            return false;
                        }
                    }
                    else if (first.LightProbeUsage == 2 && candidate.LightProbeUsage == 2
                        && first.LightmapIndex < 0 && candidate.LightmapIndex < 0)
                    {
                        var firstAnchor = first.HasProbeAnchor
                            ? first.ProbeAnchorWorldUnity
                            : (first.WorldBoundsExtentUnity != default || first.WorldCenterUnity != default
                                ? first.WorldCenterUnity
                                : new NumericsVector3(first.WorldUnity.M41, first.WorldUnity.M42, first.WorldUnity.M43));
                        var candAnchor = candidate.HasProbeAnchor
                            ? candidate.ProbeAnchorWorldUnity
                            : (candidate.WorldBoundsExtentUnity != default || candidate.WorldCenterUnity != default
                                ? candidate.WorldCenterUnity
                                : new NumericsVector3(candidate.WorldUnity.M41, candidate.WorldUnity.M42, candidate.WorldUnity.M43));
                        var firstLppv = ResolveLppvVolumeForDraw(in first, firstAnchor);
                        var candLppv = ResolveLppvVolumeForDraw(in candidate, candAnchor);
                        if (!ReferenceEquals(firstLppv, candLppv))
                        {
                            return false;
                        }
                    }
                }
            }
            if (instPass.UsesPerDrawSpecCube)
            {
                if (candidate.ReflectionProbeUsage != first.ReflectionProbeUsage
                    || candidate.ReflectionProbeIndex != first.ReflectionProbeIndex
                    || candidate.SecondaryReflectionProbeIndex != first.SecondaryReflectionProbeIndex
                    || MathF.Abs(candidate.ReflectionProbeBlendWeight - first.ReflectionProbeBlendWeight) > 1e-3f)
                {
                    return false;
                }
                if (first.ReflectionProbeIndex < 0 && _reflectionProbes.Count > 0)
                {
                    if (_reflectionProbes.Count > 1
                        || ResolveSpatialReflectionProbeIndex(in candidate) != ResolveSpatialReflectionProbeIndex(in first))
                    {
                        return false;
                    }
                }
            }
            if (instPass.RequiresSameRenderingLayer && candidate.RenderingLayerMask != first.RenderingLayerMask)
            {
                return false;
            }
            if (instPass.RequiresSameLightmapST
                && first.LightmapIndex >= 0
                && _lightmaps.ContainsKey(first.LightmapIndex)
                && candidate.LightmapScaleOffset != first.LightmapScaleOffset)
            {
                return false;
            }
            if (instPass.HasScalarUrpLightIndices && frameCtx.PackedAdditionalLinear.Count > 0)
            {
                var liFirst = ResolveFirstUrpLightIndicesForBatch(in first, frameCtx);
                var liCand = ResolveUrpLightIndicesForBatch(in candidate, frameCtx);
                if (liFirst.LightData != liCand.LightData
                    || liFirst.LightIndices0 != liCand.LightIndices0
                    || liFirst.LightIndices1 != liCand.LightIndices1)
                {
                    return false;
                }
            }
            if (instPass.HasScalarBuiltInVertexLights && frameCtx.HasDynamicAdditionalLights)
            {
                var addLights = frameCtx.SceneLighting?.AdditionalLights;
                var cFirst = first.WorldBoundsExtentUnity != default || first.WorldCenterUnity != default
                    ? first.WorldCenterUnity
                    : new NumericsVector3(first.WorldUnity.M41, first.WorldUnity.M42, first.WorldUnity.M43);
                var cCand = candidate.WorldBoundsExtentUnity != default || candidate.WorldCenterUnity != default
                    ? candidate.WorldCenterUnity
                    : new NumericsVector3(candidate.WorldUnity.M41, candidate.WorldUnity.M42, candidate.WorldUnity.M43);
                var vlFirst = BuiltInRenderPipelineProvider.PackVertexLights(addLights, cFirst, linearColorSpace: true);
                var vlCand = BuiltInRenderPipelineProvider.PackVertexLights(addLights, cCand, linearColorSpace: true);
                if (vlFirst != vlCand)
                {
                    return false;
                }
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private CachedPerObjectLightIndices ResolveFirstUrpLightIndicesForBatch(in Scene3DShaderDraw draw, SceneFrameContext frameCtx)
        {
            var center = draw.WorldBoundsExtentUnity != default || draw.WorldCenterUnity != default
                ? draw.WorldCenterUnity
                : new NumericsVector3(draw.WorldUnity.M41, draw.WorldUnity.M42, draw.WorldUnity.M43);
            int lightCount = frameCtx.PackedAdditionalLinear.Count;
            if (_lastBatchUrpLiFrameId == frameCtx.FrameId
                && _lastBatchUrpLiCount == lightCount
                && _lastBatchUrpLiItemIndex == draw.ItemIndex
                && _lastBatchUrpLiCenter == center)
            {
                return _lastBatchUrpLiValue;
            }

            var value = ResolveUrpLightIndicesForBatch(in draw, frameCtx);
            _lastBatchUrpLiFrameId = frameCtx.FrameId;
            _lastBatchUrpLiCount = lightCount;
            _lastBatchUrpLiItemIndex = draw.ItemIndex;
            _lastBatchUrpLiCenter = center;
            _lastBatchUrpLiValue = value;
            return value;
        }

        private CachedPerObjectLightIndices ResolveUrpLightIndicesForBatch(in Scene3DShaderDraw draw, SceneFrameContext frameCtx)
        {
            var center = draw.WorldBoundsExtentUnity != default || draw.WorldCenterUnity != default
                ? draw.WorldCenterUnity
                : new NumericsVector3(draw.WorldUnity.M41, draw.WorldUnity.M42, draw.WorldUnity.M43);
            if (_perObjectLightIndicesCache.TryGetValue(draw.ItemIndex, out var cached)
                && cached.WorldCenterLH == center)
            {
                return cached;
            }

            UrpRenderPipelineProvider.ComputePerObjectLightIndices(
                frameCtx.PackedAdditionalLinear,
                center,
                out var lightData,
                out var lightIndices0,
                out var lightIndices1);
            var entry = new CachedPerObjectLightIndices(center, lightData, lightIndices0, lightIndices1);
            _perObjectLightIndicesCache[draw.ItemIndex] = entry;
            return entry;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool CanBatchRealDepthItems(
            in Scene3DShaderDraw first,
            in Scene3DShaderDraw candidate,
            bool firstIsMirrored,
            CompiledPass instPass)
        {
            if (candidate.IsFallbackPbr
                || candidate.MaterialKey != first.MaterialKey
                || candidate.MeshKey != first.MeshKey
                || first.HeightFog != null
                || candidate.HeightFog != null
                || IsMirroredTransform(candidate.WorldUnity) != firstIsMirrored)
            {
                return false;
            }
            if (instPass.RequiresSameRenderingLayer && candidate.RenderingLayerMask != first.RenderingLayerMask)
            {
                return false;
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool CanBatchRealShadowItems(
            in Scene3DShaderDraw first,
            in Scene3DShaderDraw candidate,
            bool firstIsMirrored,
            bool firstTwoSided)
        {
            return !candidate.IsFallbackPbr
                && candidate.MaterialKey == first.MaterialKey
                && candidate.MeshKey == first.MeshKey
                && (candidate.CastShadows == Renderer.ShadowCastingModeTwoSided) == firstTwoSided
                && IsMirroredTransform(candidate.WorldUnity) == firstIsMirrored;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool CanBatchFallbackPbrItems(
            in Scene3DShaderDraw first,
            in Scene3DShaderDraw candidate,
            bool firstIsMirrored)
        {
            if (!candidate.IsFallbackPbr
                || candidate.MaterialKey != first.MaterialKey
                || candidate.MeshKey != first.MeshKey
                || candidate.ReceiveShadows != first.ReceiveShadows
                || (_frameContext.HasHdrpLitLightTiles && candidate.RenderingLayerMask != first.RenderingLayerMask)
                || candidate.LightmapIndex != first.LightmapIndex
                || candidate.ReflectionProbeUsage != first.ReflectionProbeUsage
                || candidate.HasProbeAnchor != first.HasProbeAnchor
                || (first.HasProbeAnchor && candidate.ProbeAnchorWorldUnity != first.ProbeAnchorWorldUnity)
                || candidate.ReflectionProbeIndex != first.ReflectionProbeIndex
                || candidate.SecondaryReflectionProbeIndex != first.SecondaryReflectionProbeIndex
                || candidate.UseHdrpProbeVolumes != first.UseHdrpProbeVolumes
                || (!first.UseHdrpProbeVolumes && candidate.ReflectionProbeBlendWeight != first.ReflectionProbeBlendWeight)
                || first.HeightFog != null
                || candidate.HeightFog != null
                || IsMirroredTransform(candidate.WorldUnity) != firstIsMirrored)
            {
                return false;
            }
            if (first.ReflectionProbeIndex < 0 && _reflectionProbes.Count > 0)
            {
                if (!_frameContext.HasHdrpLitDraws || _reflectionProbes.Count == 1)
                    return ResolveSpatialReflectionProbeIndex(in candidate) == ResolveSpatialReflectionProbeIndex(in first);

                static NumericsVector3 Center(in Scene3DShaderDraw draw) =>
                    draw.WorldBoundsExtentUnity != default || draw.WorldCenterUnity != default
                        ? draw.WorldCenterUnity
                        : new NumericsVector3(draw.WorldUnity.M41, draw.WorldUnity.M42, draw.WorldUnity.M43);

                SelectDualReflectionProbesAtPoint(Center(in first), true, out var a, out var b, out _);
                SelectDualReflectionProbesAtPoint(Center(in candidate), true, out var c, out var d, out _);
                return ReferenceEquals(a, c) && ReferenceEquals(b, d);
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool CanBatchFallbackShadowItems(
            in Scene3DShaderDraw first,
            in Scene3DShaderDraw candidate,
            bool firstIsMirrored,
            bool firstTwoSided)
        {
            return candidate.IsFallbackPbr == first.IsFallbackPbr
                && candidate.MaterialKey == first.MaterialKey
                && candidate.MeshKey == first.MeshKey
                && (candidate.CastShadows == Renderer.ShadowCastingModeTwoSided) == firstTwoSided
                && IsMirroredTransform(candidate.WorldUnity) == firstIsMirrored;
        }

        private static bool TryGetBatchableInstancedColorInfo(
            SceneMaterial material,
            out int maxBatchInstances)
        {
            maxBatchInstances = 0;
            if (material.Passes.Length == 0 || material.Transparent || material.IsHdrpMeshDecal || material.IsHdrpDistortionOnly)
            {
                return false;
            }
            int limit = int.MaxValue;
            for (int i = 0; i < material.Passes.Length; i++)
            {
                var inst = material.Passes[i].InstancedPass;
                if (inst == null || inst.MaxBatchInstances < 2)
                {
                    return false;
                }
                if (inst.MaxBatchInstances < limit)
                {
                    limit = inst.MaxBatchInstances;
                }
            }
            if (limit == int.MaxValue || limit < 2)
            {
                return false;
            }
            maxBatchInstances = limit;
            return true;
        }

        private bool CanBatchAllMaterialPasses(
            SceneMaterial material,
            in Scene3DShaderDraw first,
            in Scene3DShaderDraw candidate,
            bool firstIsMirrored,
            SceneFrameContext frameCtx,
            bool requireSameMesh = true)
        {
            for (int i = 0; i < material.Passes.Length; i++)
            {
                if (!CanBatchRealColorItems(in first, in candidate, firstIsMirrored, material.Passes[i].InstancedPass!, frameCtx, requireSameMesh))
                {
                    return false;
                }
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void AppendChunkSlice(CbRingSlice slice)
        {
            if (_chunkSliceCount >= _chunkSlices.Length)
            {
                Array.Resize(ref _chunkSlices, _chunkSlices.Length * 2);
            }
            _chunkSlices[_chunkSliceCount++] = slice;
        }

        private nint BeginCbRingChunkMap(int maxNeededBytes, out int startOffset)
        {
            FlushPendingCbRingBytesConsumed();
            if (maxNeededBytes > _cbRingAllocatedBytes)
            {
                long align = Math.Max(CbRingMaxSliceBytes, _cbRingAlignment);
                long grown = GpuBufferGrowthPolicy.ComputeBucketedCapacity(maxNeededBytes, _cbRingAllocatedBytes, align);
                int bytes = checked((int)Math.Max(grown, Math.Max(_cbRingCapacity, maxNeededBytes)));
                GpuBufferHandle buffer = CreateZeroedConstantBuffer(bytes);
                ReleaseBuffer(_cbRingBuffer);
                _cbRingBuffer = buffer;
                _cbRingAllocatedBytes = bytes;
                _cbRingCapacity = Math.Max(_cbRingCapacity, bytes);
                _cbRingOffset = 0;
                _cbRingLastCommittedOffset = 0;
                _cbRingConsecutiveUndersizedFrames = 0;
                BeginCbRingFrameWrapGuard();
            }
            // Reclaim an idle ring before its first draw. Wrapping later in the same batch
            // would require a second physical buffer to preserve the earlier draws.
            bool noOverwrite = _cbRingOffset > 0
                && maxNeededBytes <= _cbRingAllocatedBytes - _cbRingOffset
                && _device.Capabilities.SupportsMapNoOverwriteCb
                && (_cbRingFrameBytesConsumed != 0 || _bufferRangeWriter?.CanRewindConstantBuffer(_cbRingBuffer) != true);
            if (!noOverwrite)
            {
                _cbRingOffset = 0;
                _cbRingLastCommittedOffset = 0;
                BeginCbRingFrameWrapGuard();
            }
            startOffset = _cbRingOffset;
            _cbRingLastCommittedOffset = startOffset;
            LastFrameCbRingMapCount++;
            return _device.MapDynamicBuffer(_cbRingBuffer, noOverwrite);
        }

        private void EndCbRingChunkMap(int startOffset, int writeOffset)
        {
            int writtenBytes = writeOffset > startOffset ? writeOffset - startOffset : 0;
            _device.UnmapDynamicBuffer(_cbRingBuffer, writtenBytes);
            if (writtenBytes != 0)
                _bufferRangeWriter?.RecordMappedWrite(_cbRingBuffer, startOffset, writtenBytes);
            _cbRingOffset = writeOffset;
        }

        private void EnsureStagePerDrawBaseDataFresh(
            ShaderPreviewScene scene,
            CompiledPass compiledPass,
            CompiledStage stage,
            ShaderPreviewParameter? unusedVertexParameter,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            float deltaTime,
            long frameId,
            SceneFrameContext frameCtx,
            IReadOnlySet<string>? captures)
        {
            var perDraw = stage.PerDrawBuffers;
            if (perDraw.Length == 0)
            {
                return;
            }
            var activeCaptures = captures ?? NoCapturedTextures;
            for (int i = 0; i < perDraw.Length; i++)
            {
                var cb = perDraw[i];
                if (cb.HasInstancedDynamicArrays)
                {
                    if (cb.NeedsFrameRefresh && cb.LastUpdatedFrameId != frameId)
                    {
                        RefreshInstancedDynamicBufferBaseData(cb, scene, compiledPass, unusedVertexParameter,
                            view, projection, eye, width, height, activeCaptures, time, deltaTime, frameId, frameCtx);
                    }
                    continue;
                }
                if (!CanUseCbRingForInstancedBuffer(cb))
                {
                    continue;
                }
                if (cb.SharedPerDraw is { } sharedPerDraw)
                {
                    if (sharedPerDraw.NeedsFrameRefresh && sharedPerDraw.BaseLastUpdatedFrameId != frameId)
                    {
                        PackConstantBufferForFrameCore(sharedPerDraw.BaseData,
                            sharedPerDraw.MergedBuffer, sharedPerDraw.MergedUnifiedBindBuffer, sharedPerDraw.MergedFramePatches,
                            scene, compiledPass.FrameDraw,
                            view, projection, eye, width, height, activeCaptures, time, deltaTime, frameCtx, unusedVertexParameter: null);
                        sharedPerDraw.BaseLastUpdatedFrameId = frameId;
                    }
                }
                else if (cb.NeedsFrameRefresh && cb.LastUpdatedFrameId != frameId)
                {
                    PackConstantBufferForFrame(cb.BaseData!, cb, scene, compiledPass.FrameDraw,
                        view, projection, eye, width, height, activeCaptures, time, deltaTime, frameCtx, unusedVertexParameter);
                    if (cb.HasUniformInstancedArrays)
                    {
                        ReplicateUniformInstancedArrays(cb.BaseData!, cb.UniformInstancedArrays!);
                    }
                    cb.LastUpdatedFrameId = frameId;
                }
            }
        }

        private void EnsurePassPerDrawBaseDataFresh(
            SceneMaterial material,
            CompiledPass compiledPass,
            bool includeFragment,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            float deltaTime,
            long frameId,
            SceneFrameContext frameCtx)
        {
            EnsureStagePerDrawBaseDataFresh(material.Scene, compiledPass, compiledPass.Vertex, compiledPass.Gpu.UnusedVertexParameter,
                view, projection, eye, width, height, time, deltaTime, frameId, frameCtx, material.GrabTextures);
            if (includeFragment)
            {
                EnsureStagePerDrawBaseDataFresh(material.Scene, compiledPass, compiledPass.Fragment, null,
                    view, projection, eye, width, height, time, deltaTime, frameId, frameCtx, material.GrabTextures);
            }
            if (compiledPass.Geometry != null)
            {
                EnsureStagePerDrawBaseDataFresh(material.Scene, compiledPass, compiledPass.Geometry, null,
                    view, projection, eye, width, height, time, deltaTime, frameId, frameCtx, material.GrabTextures);
            }
            if (compiledPass.Hull != null)
            {
                EnsureStagePerDrawBaseDataFresh(material.Scene, compiledPass, compiledPass.Hull, null,
                    view, projection, eye, width, height, time, deltaTime, frameId, frameCtx, material.GrabTextures);
            }
            if (compiledPass.Domain != null)
            {
                EnsureStagePerDrawBaseDataFresh(material.Scene, compiledPass, compiledPass.Domain, null,
                    view, projection, eye, width, height, time, deltaTime, frameId, frameCtx, material.GrabTextures);
            }
        }

        private int MeasureStageCbRingBytes(CompiledStage stage)
        {
            var perDraw = stage.PerDrawBuffers;
            int total = 0;
            for (int i = 0; i < perDraw.Length; i++)
            {
                var cb = perDraw[i];
                if (CanUseCbRingForBuffer(cb))
                {
                    total += AlignCbRingSize(cb.BaseData!.Length);
                }
            }
            return total;
        }

        private int MeasurePassCbRingBytes(CompiledPass compiledPass, bool includeFragment)
        {
            int total = MeasureStageCbRingBytes(compiledPass.Vertex);
            if (includeFragment)
            {
                total += MeasureStageCbRingBytes(compiledPass.Fragment);
            }
            if (compiledPass.Geometry != null) total += MeasureStageCbRingBytes(compiledPass.Geometry);
            if (compiledPass.Hull != null) total += MeasureStageCbRingBytes(compiledPass.Hull);
            if (compiledPass.Domain != null) total += MeasureStageCbRingBytes(compiledPass.Domain);
            return total;
        }

        private unsafe void PackStagePerDrawBuffersToRing(
            nint mappedBase,
            ref int ringWriteOffset,
            CompiledStage stage,
            ref DrawMatrixCache cache,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            SceneFrameContext frameCtx,
            ref DrawContext drawCtx,
            bool isLinear,
            ref int seenSharedCount)
        {
            var perDraw = stage.PerDrawBuffers;
            for (int i = 0; i < perDraw.Length; i++)
            {
                var cb = perDraw[i];
                if (!CanUseCbRingForBuffer(cb))
                {
                    continue;
                }

                if (cb.SharedPerDraw is { } sharedPerDraw)
                {
                    int existingIdx = -1;
                    for (int s = 0; s < seenSharedCount; s++)
                    {
                        if (ReferenceEquals(_packSeenShared[s], sharedPerDraw))
                        {
                            existingIdx = s;
                            break;
                        }
                    }
                    if (existingIdx >= 0)
                    {
                        AppendChunkSlice(_packSeenSlices[existingIdx]);
                        continue;
                    }

                    int rawLen = sharedPerDraw.BaseData.Length;
                    int alignedLen = AlignCbRingSize(rawLen);
                    int offset = ringWriteOffset;
                    ringWriteOffset += alignedLen;

                    var spDest = new Span<byte>((void*)(mappedBase + offset), rawLen);
                    sharedPerDraw.BaseData.AsSpan().CopyTo(spDest);

                    if (sharedPerDraw.MergedPerDrawMatrices is { Length: > 0 } spMatrixSlots)
                    {
                        for (int s = 0; s < spMatrixSlots.Length; s++)
                        {
                            var slot = spMatrixSlots[s];
                            NumericsMatrix4x4 matrix = slot.Kind switch
                            {
                                PerDrawMatrixKind.WorldToLight => drawCtx.ForwardAddWorldToLight,
                                PerDrawMatrixKind.HdrpDecalNormalToWorld => drawCtx.HdrpDecalNormalToWorld,
                                _ => ResolvePerDrawMatrix(slot.Kind, ref cache, view, projection)
                            };
                            WriteMatrixInto(spDest, slot.Offset, slot.Rows, slot.Columns, in matrix);
                        }
                    }

                    if (sharedPerDraw.MergedPerDrawVectors is { Length: > 0 } spVectorSlots)
                    {
                        for (int s = 0; s < spVectorSlots.Length; s++)
                        {
                            PatchPerDrawVector(spDest, in spVectorSlots[s], in cache, frameCtx, ref drawCtx, isLinear);
                        }
                    }

                    var slice = new CbRingSlice(offset, alignedLen);
                    AppendChunkSlice(slice);
                    LastFrameCbRingSliceCount++;
                    if (seenSharedCount >= _packSeenShared.Length)
                    {
                        int newCap = _packSeenShared.Length * 2;
                        Array.Resize(ref _packSeenShared, newCap);
                        Array.Resize(ref _packSeenSlices, newCap);
                    }
                    _packSeenShared[seenSharedCount] = sharedPerDraw;
                    _packSeenSlices[seenSharedCount] = slice;
                    seenSharedCount++;
                    continue;
                }

                int privRawLen = cb.BaseData!.Length;
                int privAlignedLen = AlignCbRingSize(privRawLen);
                int privOffset = ringWriteOffset;
                ringWriteOffset += privAlignedLen;

                var dest = new Span<byte>((void*)(mappedBase + privOffset), privRawLen);
                cb.BaseData.AsSpan().CopyTo(dest);

                if (cb.PerDrawMatrices is { Length: > 0 } matrixSlots)
                {
                    for (int s = 0; s < matrixSlots.Length; s++)
                    {
                        var slot = matrixSlots[s];
                        NumericsMatrix4x4 matrix = slot.Kind switch
                        {
                            PerDrawMatrixKind.WorldToLight => drawCtx.ForwardAddWorldToLight,
                            PerDrawMatrixKind.HdrpDecalNormalToWorld => drawCtx.HdrpDecalNormalToWorld,
                            _ => ResolvePerDrawMatrix(slot.Kind, ref cache, view, projection)
                        };
                        WriteMatrixInto(dest, slot.Offset, slot.Rows, slot.Columns, in matrix);
                    }
                }

                if (cb.PerDrawVectors is { Length: > 0 } vectorSlots)
                {
                    for (int s = 0; s < vectorSlots.Length; s++)
                    {
                        PatchPerDrawVector(dest, in vectorSlots[s], in cache, frameCtx, ref drawCtx, isLinear);
                    }
                }

                AppendChunkSlice(new CbRingSlice(privOffset, privAlignedLen));
                LastFrameCbRingSliceCount++;
            }
        }

        private void PackPassPerDrawToRing(
            nint mappedBase,
            ref int ringWriteOffset,
            CompiledPass compiledPass,
            bool includeFragment,
            ref DrawMatrixCache cache,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            SceneFrameContext frameCtx,
            ref DrawContext drawCtx,
            bool isLinear,
            ref int seenSharedCount)
        {
            if (compiledPass.Vertex.PerDrawBuffers.Length > 0)
            {
                PackStagePerDrawBuffersToRing(mappedBase, ref ringWriteOffset, compiledPass.Vertex,
                    ref cache, view, projection, frameCtx, ref drawCtx, isLinear, ref seenSharedCount);
            }
            if (includeFragment && compiledPass.Fragment.PerDrawBuffers.Length > 0)
            {
                PackStagePerDrawBuffersToRing(mappedBase, ref ringWriteOffset, compiledPass.Fragment,
                    ref cache, view, projection, frameCtx, ref drawCtx, isLinear, ref seenSharedCount);
            }
            if (compiledPass.Geometry is { PerDrawBuffers.Length: > 0 } gs)
            {
                PackStagePerDrawBuffersToRing(mappedBase, ref ringWriteOffset, gs,
                    ref cache, view, projection, frameCtx, ref drawCtx, isLinear, ref seenSharedCount);
            }
            if (compiledPass.Hull is { PerDrawBuffers.Length: > 0 } hs)
            {
                PackStagePerDrawBuffersToRing(mappedBase, ref ringWriteOffset, hs,
                    ref cache, view, projection, frameCtx, ref drawCtx, isLinear, ref seenSharedCount);
            }
            if (compiledPass.Domain is { PerDrawBuffers.Length: > 0 } ds)
            {
                PackStagePerDrawBuffersToRing(mappedBase, ref ringWriteOffset, ds,
                    ref cache, view, projection, frameCtx, ref drawCtx, isLinear, ref seenSharedCount);
            }
        }

        private void BindStagePerDrawBuffersFromRing(
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ref int sliceCursor,
            ref DrawMatrixCache cache,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            bool rebindSlot,
            SceneFrameContext frameCtx,
            ref DrawContext drawCtx,
            bool isLinear,
            ref PassBindState bindState,
            bool trackBindState,
            long drawSeq)
        {
            var perDraw = stage.PerDrawBuffers;
            for (int i = 0; i < perDraw.Length; i++)
            {
                var cb = perDraw[i];
                if (CanUseCbRingForBuffer(cb))
                {
                    var slice = _chunkSlices[sliceCursor++];
                    SetConstantBufferRangeTracked(ref bindState, trackBindState, kind, cb.Slot, _cbRingBuffer, slice.ByteOffset, slice.ByteSize);
                    continue;
                }

                UpdateSinglePerDrawBufferCore(cb, kind, ref cache, view, projection, rebindSlot, frameCtx, ref drawCtx, isLinear, ref bindState, trackBindState, drawSeq);
            }
        }

        private unsafe CbRingSlice PackStructToRing<T>(nint mappedBase, ref int ringWriteOffset, in T value) where T : unmanaged
        {
            int rawLen = Unsafe.SizeOf<T>();
            int alignedLen = AlignCbRingSize(rawLen);
            int offset = ringWriteOffset;
            ringWriteOffset += alignedLen;
            Unsafe.WriteUnaligned((void*)(mappedBase + offset), value);
            var slice = new CbRingSlice(offset, alignedLen);
            LastFrameCbRingSliceCount++;
            return slice;
        }
    }
}
