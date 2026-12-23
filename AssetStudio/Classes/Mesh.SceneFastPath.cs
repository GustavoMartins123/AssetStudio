#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace AssetStudio
{
    /// <summary>
    /// Reusable pooled raw-buffer and cloned-reader context for extracting meshes via
    /// <see cref="Mesh.TryExtractDirectSceneGeometry"/> across a streaming pass without
    /// repeatedly opening/closing <see cref="FileReader"/> handles, re-reading <c>.resS</c>
    /// or deferred buffers across static-batch submeshes, or mutating any <see cref="Mesh"/>.
    /// </summary>
    public sealed class MeshDirectSceneReadContext : IDisposable
    {
        private Mesh? _boundMesh;
        private PooledByteBuffer? _pooledVertexBuffer;
        private byte[]? _rentedVertexBytes;
        private byte[]? _borrowedVertexBytes;
        private int _vertexByteLength;
        private bool _hasVertexBytes;

        private byte[]? _rentedDeferredIndexBytes;
        private int _deferredIndexByteLength;
        private bool _hasDeferredIndexBytes;

        private Dictionary<SerializedFile, FileReader>? _reusableReaders;
        private bool _disposed;

        internal void EnsureBoundTo(Mesh mesh)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!ReferenceEquals(_boundMesh, mesh))
            {
                ResetMeshBuffers();
                _boundMesh = mesh;
            }
        }

        internal FileReader? GetOrCreateReusableReader(SerializedFile? sf)
        {
            if (sf?.reader == null)
            {
                return null;
            }

            _reusableReaders ??= new Dictionary<SerializedFile, FileReader>(4, ReferenceEqualityComparer.Instance);
            if (!_reusableReaders.TryGetValue(sf, out var cloned))
            {
                cloned = sf.reader.Clone();
                _reusableReaders[sf] = cloned;
            }
            return cloned;
        }

        internal bool TryGetCachedVertexBytes(out ReadOnlySpan<byte> bytes)
        {
            if (!_hasVertexBytes)
            {
                bytes = default;
                return false;
            }

            if (_pooledVertexBuffer != null)
            {
                bytes = _pooledVertexBuffer.Span;
                return true;
            }

            if (_rentedVertexBytes != null)
            {
                bytes = _rentedVertexBytes.AsSpan(0, _vertexByteLength);
                return true;
            }

            if (_borrowedVertexBytes != null)
            {
                bytes = _borrowedVertexBytes.AsSpan(0, _vertexByteLength);
                return true;
            }

            bytes = ReadOnlySpan<byte>.Empty;
            return true;
        }

        internal void SetCachedPooledVertexBuffer(PooledByteBuffer pooled)
        {
            ReleaseVertexBytes();
            _pooledVertexBuffer = pooled;
            _vertexByteLength = pooled.Length;
            _hasVertexBytes = true;
        }

        internal void SetCachedRentedVertexBytes(byte[] rented, int length)
        {
            ReleaseVertexBytes();
            _rentedVertexBytes = rented;
            _vertexByteLength = length;
            _hasVertexBytes = true;
        }

        internal void SetCachedBorrowedVertexBytes(byte[] borrowed, int length)
        {
            ReleaseVertexBytes();
            _borrowedVertexBytes = borrowed;
            _vertexByteLength = length;
            _hasVertexBytes = true;
        }

        internal bool TryGetCachedDeferredIndexBytes(out ReadOnlySpan<byte> bytes)
        {
            if (_hasDeferredIndexBytes && _rentedDeferredIndexBytes != null)
            {
                bytes = _rentedDeferredIndexBytes.AsSpan(0, _deferredIndexByteLength);
                return true;
            }

            bytes = default;
            return false;
        }

        internal void SetCachedDeferredIndexBytes(byte[] rented, int length)
        {
            ReleaseDeferredIndexBytes();
            _rentedDeferredIndexBytes = rented;
            _deferredIndexByteLength = length;
            _hasDeferredIndexBytes = true;
        }

        /// <summary>
        /// Releases per-mesh vertex/index buffers back to the pool while keeping cloned
        /// <see cref="FileReader"/> handles alive for subsequent meshes in the same bundle/file.
        /// </summary>
        public void ResetMeshBuffers()
        {
            ReleaseVertexBytes();
            ReleaseDeferredIndexBytes();
            _boundMesh = null;
        }

        public void Reset()
        {
            ResetMeshBuffers();
            ReleaseReaders();
        }

        private void ReleaseVertexBytes()
        {
            if (_pooledVertexBuffer != null)
            {
                _pooledVertexBuffer.Dispose();
                _pooledVertexBuffer = null;
            }

            if (_rentedVertexBytes != null)
            {
                ArrayPool<byte>.Shared.Return(_rentedVertexBytes);
                _rentedVertexBytes = null;
            }

            _borrowedVertexBytes = null;
            _vertexByteLength = 0;
            _hasVertexBytes = false;
        }

        private void ReleaseDeferredIndexBytes()
        {
            if (_rentedDeferredIndexBytes != null)
            {
                ArrayPool<byte>.Shared.Return(_rentedDeferredIndexBytes);
                _rentedDeferredIndexBytes = null;
            }

            _deferredIndexByteLength = 0;
            _hasDeferredIndexBytes = false;
        }

        private void ReleaseReaders()
        {
            if (_reusableReaders != null)
            {
                foreach (var r in _reusableReaders.Values)
                {
                    try { r.Dispose(); } catch { }
                }
                _reusableReaders.Clear();
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Reset();
        }
    }

    public sealed partial class Mesh
    {
        private readonly struct DirectVertexChannel
        {
            public readonly int BaseOffset;
            public readonly int StreamStride;
            public readonly int Dimension;
            public readonly int ComponentByteSize;
            public readonly MeshHelper.VertexFormat Format;
            public readonly bool IsPackedOctahedralNormal;
            public readonly bool IsValid;

            public DirectVertexChannel(
                int baseOffset,
                int streamStride,
                int dimension,
                int componentByteSize,
                MeshHelper.VertexFormat format,
                bool isPackedOctahedralNormal = false)
            {
                BaseOffset = baseOffset;
                StreamStride = streamStride;
                Dimension = dimension;
                ComponentByteSize = componentByteSize;
                Format = format;
                IsPackedOctahedralNormal = isPackedOctahedralNormal;
                IsValid = true;
            }

            public bool CanBeNonFinite => !IsPackedOctahedralNormal && Format is MeshHelper.VertexFormat.Float or MeshHelper.VertexFormat.Float16;
        }

        /// <summary>
        /// Returns true when this <see cref="Mesh"/> has not been fully expanded by <see cref="EnsureProcessed"/>
        /// and can decode Position/Normal/UV0/UV1 + triangle indices directly from raw buffers without allocating
        /// unused channels (<c>m_Tangents</c>, <c>m_Colors</c>, <c>m_UV2..7</c>, <c>m_Skin</c>, <c>m_Indices</c>).
        /// </summary>
        public bool CanUseDirectSceneFastPath()
        {
            if (IsDataProcessed)
            {
                return false;
            }

            if (m_VertexData == null
                || m_VertexData.m_VertexCount == 0
                || m_VertexData.m_VertexCount > int.MaxValue
                || m_VertexData.m_Channels is not { Length: > 0 }
                || m_VertexData.m_Streams is not { Length: > 0 })
            {
                return false;
            }

            if (m_SubMeshes is not { Length: > 0 })
            {
                return false;
            }

            if (version == null || version.Length < 2 || !(version[0] > 3 || (version[0] == 3 && version[1] >= 5)))
            {
                return false;
            }

            if (m_CompressedMesh != null
                && ((m_CompressedMesh.m_Vertices?.m_NumItems ?? 0) > 0
                    || (m_CompressedMesh.m_Triangles?.m_NumItems ?? 0) > 0
                    || (m_CompressedMesh.m_Normals?.m_NumItems ?? 0) > 0
                    || (m_CompressedMesh.m_UV?.m_NumItems ?? 0) > 0))
            {
                return false;
            }

            if (TuanjieVirtualGeometry != null && TuanjieVirtualGeometry.HasClusterPages)
            {
                return false;
            }

            for (int s = 0; s < m_SubMeshes.Length; s++)
            {
                var sm = m_SubMeshes[s];
                if (sm == null || sm.topology != GfxPrimitiveType.Triangles || (sm.indexCount % 3u) != 0u)
                {
                    return false;
                }
            }

            bool hasInlineReader = assetsFile?.reader?.BaseStream is { CanRead: true, CanSeek: true };
            bool hasIndexSource = m_IndexBuffer.Length > 0 || (m_DeferredIndexBufferByteSize > 0 && hasInlineReader);
            if (!hasIndexSource)
            {
                return false;
            }

            bool hasVertexSource = (!string.IsNullOrEmpty(m_StreamData?.path) && m_StreamData!.size > 0)
                || (m_VertexData.m_DataSize is { Length: > 0 })
                || (m_VertexData.m_DeferredDataByteSize > 0 && hasInlineReader);
            return hasVertexSource;
        }

        /// <summary>
        /// Decodes only Position (right-handed -X, Y, Z), Normal (-X, Y, Z normalized), UV0, optional UV1,
        /// and right-handed wound submesh triangle indices directly from raw mesh buffers without calling
        /// <see cref="EnsureProcessed"/> or mutating any <see cref="Mesh"/> fields.
        /// </summary>
        public bool TryExtractDirectSceneGeometry(
            int firstSubMesh,
            int subMeshCount,
            MeshDirectSceneReadContext? readContext,
            out float[] interleavedPosNormUv,
            out float[]? uv1,
            out int[] indices,
            out int validNormalCount,
            out int[]? sourceVertexIndices,
            bool cacheBuffersForMultiSlice = false)
        {
            const int VertexFloatStride = 8;

            interleavedPosNormUv = Array.Empty<float>();
            uv1 = null;
            indices = Array.Empty<int>();
            validNormalCount = 0;
            sourceVertexIndices = null;

            if (!CanUseDirectSceneFastPath())
            {
                return false;
            }

            int vertexCount = (int)m_VertexData!.m_VertexCount;
            if (!TryResolveDirectChannels(out var posCh, out var normCh, out var uv0Ch, out var uv1Ch))
            {
                return false;
            }

            if (!posCh.IsValid || (posCh.Dimension != 3 && posCh.Dimension != 4))
            {
                return false;
            }

            bool hasNormals = normCh.IsValid && (normCh.Dimension == 3 || normCh.Dimension == 4 || normCh.IsPackedOctahedralNormal);
            bool hasUv0 = uv0Ch.IsValid && uv0Ch.Dimension is >= 2 and <= 4;
            bool hasUv1 = uv1Ch.IsValid && uv1Ch.Dimension is >= 2 and <= 4;

            int startSub = subMeshCount > 0 ? Math.Max(0, firstSubMesh) : 0;
            if (subMeshCount > 0 && startSub >= m_SubMeshes.Length)
            {
                return true; // Valid empty slice, matches legacy BuildFromMesh
            }

            int endSub = subMeshCount > 0
                ? Math.Min(m_SubMeshes.Length, startSub + subMeshCount)
                : m_SubMeshes.Length;

            int indexElemSize = m_Use16BitIndices ? 2 : 4;
            bool useDeferredIndex = m_IndexBuffer.Length == 0 && m_DeferredIndexBufferByteSize > 0;
            ulong totalIndexCount = useDeferredIndex
                ? (ulong)(m_DeferredIndexBufferByteSize / indexElemSize)
                : (ulong)m_IndexBuffer.Length;

            int totalExpectedIndices = 0;
            ulong minByteOffset = ulong.MaxValue;
            ulong maxByteEnd = 0;
            for (int s = startSub; s < endSub; s++)
            {
                var sm = m_SubMeshes[s];
                if (sm.indexCount == 0)
                {
                    continue;
                }

                if ((sm.firstByte % (ulong)indexElemSize) != 0)
                {
                    return false;
                }

                ulong firstIndex = sm.firstByte / (ulong)indexElemSize;
                ulong count = sm.indexCount;
                if (firstIndex > totalIndexCount || count > totalIndexCount - firstIndex)
                {
                    return false;
                }

                if (sm.indexCount >= 3)
                {
                    ulong byteEnd = sm.firstByte + count * (ulong)indexElemSize;
                    if (sm.firstByte < minByteOffset) minByteOffset = sm.firstByte;
                    if (byteEnd > maxByteEnd) maxByteEnd = byteEnd;
                    totalExpectedIndices += (int)count;
                }
            }

            if (totalExpectedIndices < 3)
            {
                return true; // Valid empty geometry
            }

            bool keepMeshBuffers = readContext != null && cacheBuffersForMultiSlice;
            if (keepMeshBuffers)
            {
                readContext!.EnsureBoundTo(this);
            }

            bool isBigEndian = m_DeferredReaderEndian == EndianType.BigEndian;

            PooledByteBuffer? localPooledVertex = null;
            byte[]? localRentedVertex = null;
            byte[]? localRentedIndex = null;
            FileReader? localClonedReader = null;
            try
            {
                FileReader? GetInlineReader()
                {
                    if (readContext != null)
                    {
                        return readContext.GetOrCreateReusableReader(assetsFile);
                    }
                    return localClonedReader ??= assetsFile?.reader?.Clone();
                }

                ReadOnlySpan<byte> vertexSpan;
                if (keepMeshBuffers && readContext!.TryGetCachedVertexBytes(out var cachedVertexSpan))
                {
                    vertexSpan = cachedVertexSpan;
                }
                else if (!TryLoadRawVertexBytes(
                             keepMeshBuffers ? readContext : null,
                             GetInlineReader,
                             out vertexSpan,
                             out localPooledVertex,
                             out localRentedVertex))
                {
                    return false;
                }

                if (!ValidateChannelBounds(in posCh, vertexCount, vertexSpan.Length)
                    || (hasNormals && !ValidateChannelBounds(in normCh, vertexCount, vertexSpan.Length))
                    || (hasUv0 && !ValidateChannelBounds(in uv0Ch, vertexCount, vertexSpan.Length))
                    || (hasUv1 && !ValidateChannelBounds(in uv1Ch, vertexCount, vertexSpan.Length)))
                {
                    return false;
                }

                ReadOnlySpan<byte> deferredIndexSpan = default;
                ulong deferredIndexSpanBaseByte = 0;
                if (useDeferredIndex)
                {
                    if (keepMeshBuffers)
                    {
                        if (!readContext!.TryGetCachedDeferredIndexBytes(out deferredIndexSpan))
                        {
                            if (!TryLoadDeferredIndexBytes(GetInlineReader(), 0, m_DeferredIndexBufferByteSize, out var fullRented))
                            {
                                return false;
                            }
                            readContext.SetCachedDeferredIndexBytes(fullRented, m_DeferredIndexBufferByteSize);
                            deferredIndexSpan = fullRented.AsSpan(0, m_DeferredIndexBufferByteSize);
                        }
                        deferredIndexSpanBaseByte = 0;
                    }
                    else
                    {
                        ulong spanLenUlong = maxByteEnd - minByteOffset;
                        if (spanLenUlong > int.MaxValue || maxByteEnd > (ulong)m_DeferredIndexBufferByteSize)
                        {
                            return false;
                        }
                        int spanLen = (int)spanLenUlong;
                        if (!TryLoadDeferredIndexBytes(GetInlineReader(), (long)minByteOffset, spanLen, out localRentedIndex))
                        {
                            return false;
                        }
                        deferredIndexSpan = localRentedIndex.AsSpan(0, spanLen);
                        deferredIndexSpanBaseByte = minByteOffset;
                    }
                }

                bool isMultiSubMeshSlice = subMeshCount > 0 && m_SubMeshes.Length > 1;
                int[]? extractedIndices = null;
                if (isMultiSubMeshSlice)
                {
                    // Static batches share a large vertex buffer: resolve & compact the slice BEFORE decoding vertices!
                    bool filterUv0 = hasUv0 && uv0Ch.CanBeNonFinite;
                    extractedIndices = ExtractDirectSubMeshIndices(
                        startSub,
                        endSub,
                        totalExpectedIndices,
                        vertexCount,
                        useDeferredIndex,
                        deferredIndexSpan,
                        deferredIndexSpanBaseByte,
                        isBigEndian,
                        filterUv0,
                        vertexSpan,
                        in uv0Ch);
                    if (extractedIndices.Length < 3)
                    {
                        return true; // Valid empty geometry
                    }

                    if (extractedIndices.Length < (long)vertexCount * 3)
                    {
                        sourceVertexIndices = CompactDirectSubMeshIndices(extractedIndices, vertexCount);
                    }
                }

                int packedVertexCount = sourceVertexIndices?.Length ?? vertexCount;
                var verts = new float[packedVertexCount * VertexFloatStride];
                float[]? uv1Out = hasUv1 ? new float[packedVertexCount * 2] : null;
                bool hasInvalidUv0;
                int normalValid;

                if (!isBigEndian && BitConverter.IsLittleEndian)
                {
                    DecodeVerticesLittleEndianFast(
                        vertexSpan,
                        in posCh,
                        hasNormals,
                        in normCh,
                        hasUv0,
                        in uv0Ch,
                        hasUv1,
                        in uv1Ch,
                        packedVertexCount,
                        sourceVertexIndices,
                        verts,
                        uv1Out,
                        out normalValid,
                        out hasInvalidUv0);
                }
                else
                {
                    DecodeVerticesGeneric(
                        vertexSpan,
                        in posCh,
                        hasNormals,
                        in normCh,
                        hasUv0,
                        in uv0Ch,
                        hasUv1,
                        in uv1Ch,
                        isBigEndian,
                        packedVertexCount,
                        sourceVertexIndices,
                        verts,
                        uv1Out,
                        out normalValid,
                        out hasInvalidUv0);
                }

                extractedIndices ??= ExtractDirectSubMeshIndices(
                    startSub,
                    endSub,
                    totalExpectedIndices,
                    vertexCount,
                    useDeferredIndex,
                    deferredIndexSpan,
                    deferredIndexSpanBaseByte,
                    isBigEndian,
                    hasInvalidUv0,
                    vertexSpan,
                    in uv0Ch);

                if (extractedIndices.Length < 3)
                {
                    return true; // Valid empty geometry
                }

                interleavedPosNormUv = verts;
                uv1 = uv1Out;
                indices = extractedIndices;
                validNormalCount = normalValid;
                return true;
            }
            finally
            {
                localClonedReader?.Dispose();
                localPooledVertex?.Dispose();
                if (localRentedVertex != null)
                {
                    ArrayPool<byte>.Shared.Return(localRentedVertex);
                }
                if (localRentedIndex != null)
                {
                    ArrayPool<byte>.Shared.Return(localRentedIndex);
                }
            }
        }

        private static void DecodeVerticesLittleEndianFast(
            ReadOnlySpan<byte> vertexSpan,
            in DirectVertexChannel posCh,
            bool hasNormals,
            in DirectVertexChannel normCh,
            bool hasUv0,
            in DirectVertexChannel uv0Ch,
            bool hasUv1,
            in DirectVertexChannel uv1Ch,
            int packedVertexCount,
            int[]? sourceVertexIndices,
            float[] verts,
            float[]? uv1Out,
            out int normalValid,
            out bool hasInvalidUv0)
        {
            const int VertexFloatStride = 8;
            ref byte vBase = ref MemoryMarshal.GetReference(vertexSpan);
            ref float outBase = ref MemoryMarshal.GetArrayDataReference(verts);
            ref float uv1Base = ref (uv1Out != null ? ref MemoryMarshal.GetArrayDataReference(uv1Out) : ref Unsafe.NullRef<float>());

            int posBase = posCh.BaseOffset;
            int posStride = posCh.StreamStride;
            var posFmt = posCh.Format;

            int normBase = normCh.BaseOffset;
            int normStride = normCh.StreamStride;
            var normFmt = normCh.Format;

            int uv0Base = uv0Ch.BaseOffset;
            int uv0Stride = uv0Ch.StreamStride;
            var uv0Fmt = uv0Ch.Format;

            int uv1BaseOff = uv1Ch.BaseOffset;
            int uv1Stride = uv1Ch.StreamStride;
            var uv1Fmt = uv1Ch.Format;

            int validNormals = 0;
            bool invalidUv0 = false;

            bool isPackedOctNormal = hasNormals && normCh.IsPackedOctahedralNormal;
            // Ultra-hot PC path: Float32 Position + Float32/PackedOct Normal + Float32/Float16 UV0 + optional Float32/Float16 UV1
            if (posFmt == MeshHelper.VertexFormat.Float
                && (!hasNormals || isPackedOctNormal || normFmt == MeshHelper.VertexFormat.Float)
                && (!hasUv0 || uv0Fmt is MeshHelper.VertexFormat.Float or MeshHelper.VertexFormat.Float16)
                && (!hasUv1 || uv1Fmt is MeshHelper.VertexFormat.Float or MeshHelper.VertexFormat.Float16))
            {
                bool uv0Half = hasUv0 && uv0Fmt == MeshHelper.VertexFormat.Float16;
                bool uv1Half = hasUv1 && uv1Fmt == MeshHelper.VertexFormat.Float16;
                if (sourceVertexIndices == null && !isPackedOctNormal)
                {
                    nuint posOff = (nuint)posBase;
                    nuint normOff = (nuint)normBase;
                    nuint uv0Off = (nuint)uv0Base;
                    nuint uv1Off = (nuint)uv1BaseOff;
                    nuint posStep = (nuint)posStride;
                    nuint normStep = (nuint)normStride;
                    nuint uv0Step = (nuint)uv0Stride;
                    nuint uv1Step = (nuint)uv1Stride;

                    for (int v = 0; v < packedVertexCount; v++)
                    {
                        int o = v * VertexFloatStride;
                        ref byte pPtr = ref Unsafe.AddByteOffset(ref vBase, posOff);
                        posOff += posStep;
                        float vx = Unsafe.ReadUnaligned<float>(ref pPtr);
                        float vy = Unsafe.ReadUnaligned<float>(ref Unsafe.Add(ref pPtr, 4));
                        float vz = Unsafe.ReadUnaligned<float>(ref Unsafe.Add(ref pPtr, 8));
                        Unsafe.Add(ref outBase, o + 0) = float.IsFinite(vx) ? -vx : 0f;
                        Unsafe.Add(ref outBase, o + 1) = float.IsFinite(vy) ? vy : 0f;
                        Unsafe.Add(ref outBase, o + 2) = float.IsFinite(vz) ? vz : 0f;

                        if (hasNormals)
                        {
                            ref byte nPtr = ref Unsafe.AddByteOffset(ref vBase, normOff);
                            normOff += normStep;
                            float nx = Unsafe.ReadUnaligned<float>(ref nPtr);
                            float ny = Unsafe.ReadUnaligned<float>(ref Unsafe.Add(ref nPtr, 4));
                            float nz = Unsafe.ReadUnaligned<float>(ref Unsafe.Add(ref nPtr, 8));
                            float lenSq = nx * nx + ny * ny + nz * nz;
                            if (lenSq > 1e-8f && float.IsFinite(lenSq))
                            {
                                float invLen = 1f / MathF.Sqrt(lenSq);
                                Unsafe.Add(ref outBase, o + 3) = -nx * invLen;
                                Unsafe.Add(ref outBase, o + 4) = ny * invLen;
                                Unsafe.Add(ref outBase, o + 5) = nz * invLen;
                                validNormals++;
                            }
                            else
                            {
                                Unsafe.Add(ref outBase, o + 3) = 0f;
                                Unsafe.Add(ref outBase, o + 4) = 1f;
                                Unsafe.Add(ref outBase, o + 5) = 0f;
                            }
                        }
                        else
                        {
                            Unsafe.Add(ref outBase, o + 3) = 0f;
                            Unsafe.Add(ref outBase, o + 4) = 1f;
                            Unsafe.Add(ref outBase, o + 5) = 0f;
                        }

                        if (hasUv0)
                        {
                            ref byte uPtr = ref Unsafe.AddByteOffset(ref vBase, uv0Off);
                            uv0Off += uv0Step;
                            float u0, v0;
                            if (uv0Half)
                            {
                                u0 = (float)Unsafe.ReadUnaligned<Half>(ref uPtr);
                                v0 = (float)Unsafe.ReadUnaligned<Half>(ref Unsafe.Add(ref uPtr, 2));
                            }
                            else
                            {
                                u0 = Unsafe.ReadUnaligned<float>(ref uPtr);
                                v0 = Unsafe.ReadUnaligned<float>(ref Unsafe.Add(ref uPtr, 4));
                            }
                            if (float.IsFinite(u0) && float.IsFinite(v0))
                            {
                                Unsafe.Add(ref outBase, o + 6) = u0;
                                Unsafe.Add(ref outBase, o + 7) = v0;
                            }
                            else
                            {
                                invalidUv0 = true;
                            }
                        }

                        if (uv1Out != null)
                        {
                            ref byte u1Ptr = ref Unsafe.AddByteOffset(ref vBase, uv1Off);
                            uv1Off += uv1Step;
                            float u1, v1;
                            if (uv1Half)
                            {
                                u1 = (float)Unsafe.ReadUnaligned<Half>(ref u1Ptr);
                                v1 = (float)Unsafe.ReadUnaligned<Half>(ref Unsafe.Add(ref u1Ptr, 2));
                            }
                            else
                            {
                                u1 = Unsafe.ReadUnaligned<float>(ref u1Ptr);
                                v1 = Unsafe.ReadUnaligned<float>(ref Unsafe.Add(ref u1Ptr, 4));
                            }
                            Unsafe.Add(ref uv1Base, v * 2) = float.IsFinite(u1) ? u1 : 0f;
                            Unsafe.Add(ref uv1Base, v * 2 + 1) = float.IsFinite(v1) ? v1 : 0f;
                        }
                    }

                    normalValid = validNormals;
                    hasInvalidUv0 = invalidUv0;
                    return;
                }

                for (int v = 0; v < packedVertexCount; v++)
                {
                    int srcIdx = sourceVertexIndices == null ? v : sourceVertexIndices[v];
                    int o = v * VertexFloatStride;

                    ref byte pPtr = ref Unsafe.Add(ref vBase, posBase + posStride * srcIdx);
                    float vx = Unsafe.ReadUnaligned<float>(ref pPtr);
                    float vy = Unsafe.ReadUnaligned<float>(ref Unsafe.Add(ref pPtr, 4));
                    float vz = Unsafe.ReadUnaligned<float>(ref Unsafe.Add(ref pPtr, 8));
                    Unsafe.Add(ref outBase, o + 0) = float.IsFinite(vx) ? -vx : 0f;
                    Unsafe.Add(ref outBase, o + 1) = float.IsFinite(vy) ? vy : 0f;
                    Unsafe.Add(ref outBase, o + 2) = float.IsFinite(vz) ? vz : 0f;

                    if (hasNormals)
                    {
                        ref byte nPtr = ref Unsafe.Add(ref vBase, normBase + normStride * srcIdx);
                        float nx, ny, nz;
                        if (isPackedOctNormal)
                        {
                            int bits = Unsafe.ReadUnaligned<int>(ref nPtr);
                            MeshHelper.DecodeSinglePackedOctahedralNormal10_10_10_2(bits, out nx, out ny, out nz);
                        }
                        else
                        {
                            nx = Unsafe.ReadUnaligned<float>(ref nPtr);
                            ny = Unsafe.ReadUnaligned<float>(ref Unsafe.Add(ref nPtr, 4));
                            nz = Unsafe.ReadUnaligned<float>(ref Unsafe.Add(ref nPtr, 8));
                        }
                        float lenSq = nx * nx + ny * ny + nz * nz;
                        if (lenSq > 1e-8f && float.IsFinite(lenSq))
                        {
                            float invLen = 1f / MathF.Sqrt(lenSq);
                            Unsafe.Add(ref outBase, o + 3) = -nx * invLen;
                            Unsafe.Add(ref outBase, o + 4) = ny * invLen;
                            Unsafe.Add(ref outBase, o + 5) = nz * invLen;
                            validNormals++;
                        }
                        else
                        {
                            Unsafe.Add(ref outBase, o + 3) = 0f;
                            Unsafe.Add(ref outBase, o + 4) = 1f;
                            Unsafe.Add(ref outBase, o + 5) = 0f;
                        }
                    }
                    else
                    {
                        Unsafe.Add(ref outBase, o + 3) = 0f;
                        Unsafe.Add(ref outBase, o + 4) = 1f;
                        Unsafe.Add(ref outBase, o + 5) = 0f;
                    }

                    if (hasUv0)
                    {
                        ref byte uPtr = ref Unsafe.Add(ref vBase, uv0Base + uv0Stride * srcIdx);
                        float u0, v0;
                        if (uv0Half)
                        {
                            u0 = (float)Unsafe.ReadUnaligned<Half>(ref uPtr);
                            v0 = (float)Unsafe.ReadUnaligned<Half>(ref Unsafe.Add(ref uPtr, 2));
                        }
                        else
                        {
                            u0 = Unsafe.ReadUnaligned<float>(ref uPtr);
                            v0 = Unsafe.ReadUnaligned<float>(ref Unsafe.Add(ref uPtr, 4));
                        }
                        if (float.IsFinite(u0) && float.IsFinite(v0))
                        {
                            Unsafe.Add(ref outBase, o + 6) = u0;
                            Unsafe.Add(ref outBase, o + 7) = v0;
                        }
                        else
                        {
                            invalidUv0 = true;
                        }
                    }

                    if (uv1Out != null)
                    {
                        ref byte u1Ptr = ref Unsafe.Add(ref vBase, uv1BaseOff + uv1Stride * srcIdx);
                        float u1, v1;
                        if (uv1Half)
                        {
                            u1 = (float)Unsafe.ReadUnaligned<Half>(ref u1Ptr);
                            v1 = (float)Unsafe.ReadUnaligned<Half>(ref Unsafe.Add(ref u1Ptr, 2));
                        }
                        else
                        {
                            u1 = Unsafe.ReadUnaligned<float>(ref u1Ptr);
                            v1 = Unsafe.ReadUnaligned<float>(ref Unsafe.Add(ref u1Ptr, 4));
                        }
                        Unsafe.Add(ref uv1Base, v * 2) = float.IsFinite(u1) ? u1 : 0f;
                        Unsafe.Add(ref uv1Base, v * 2 + 1) = float.IsFinite(v1) ? v1 : 0f;
                    }
                }

                normalValid = validNormals;
                hasInvalidUv0 = invalidUv0;
                return;
            }

            // General little-endian zero-bounds-check path with format dispatch hoisted outside vertex loops
            DecodePositionsLE(ref vBase, in posCh, packedVertexCount, sourceVertexIndices, ref outBase);
            validNormals = hasNormals
                ? DecodeNormalsLE(ref vBase, in normCh, packedVertexCount, sourceVertexIndices, ref outBase)
                : FillDefaultNormals(packedVertexCount, ref outBase);
            if (hasUv0)
            {
                invalidUv0 = DecodeUv0LE(ref vBase, in uv0Ch, packedVertexCount, sourceVertexIndices, ref outBase);
            }
            if (uv1Out != null)
            {
                DecodeUv1LE(ref vBase, in uv1Ch, packedVertexCount, sourceVertexIndices, ref uv1Base);
            }

            normalValid = validNormals;
            hasInvalidUv0 = invalidUv0;
        }

        private static void DecodePositionsLE(
            ref byte vBase,
            in DirectVertexChannel posCh,
            int count,
            int[]? sourceVertexIndices,
            ref float outBase)
        {
            const int VertexFloatStride = 8;
            int baseOff = posCh.BaseOffset;
            int stride = posCh.StreamStride;
            switch (posCh.Format)
            {
                case MeshHelper.VertexFormat.Float:
                    for (int v = 0; v < count; v++)
                    {
                        int srcIdx = sourceVertexIndices == null ? v : sourceVertexIndices[v];
                        ref byte ptr = ref Unsafe.Add(ref vBase, baseOff + stride * srcIdx);
                        float x = Unsafe.ReadUnaligned<float>(ref ptr);
                        float y = Unsafe.ReadUnaligned<float>(ref Unsafe.Add(ref ptr, 4));
                        float z = Unsafe.ReadUnaligned<float>(ref Unsafe.Add(ref ptr, 8));
                        int o = v * VertexFloatStride;
                        Unsafe.Add(ref outBase, o) = float.IsFinite(x) ? -x : 0f;
                        Unsafe.Add(ref outBase, o + 1) = float.IsFinite(y) ? y : 0f;
                        Unsafe.Add(ref outBase, o + 2) = float.IsFinite(z) ? z : 0f;
                    }
                    return;
                case MeshHelper.VertexFormat.Float16:
                    for (int v = 0; v < count; v++)
                    {
                        int srcIdx = sourceVertexIndices == null ? v : sourceVertexIndices[v];
                        ref byte ptr = ref Unsafe.Add(ref vBase, baseOff + stride * srcIdx);
                        float x = (float)Unsafe.ReadUnaligned<Half>(ref ptr);
                        float y = (float)Unsafe.ReadUnaligned<Half>(ref Unsafe.Add(ref ptr, 2));
                        float z = (float)Unsafe.ReadUnaligned<Half>(ref Unsafe.Add(ref ptr, 4));
                        int o = v * VertexFloatStride;
                        Unsafe.Add(ref outBase, o) = float.IsFinite(x) ? -x : 0f;
                        Unsafe.Add(ref outBase, o + 1) = float.IsFinite(y) ? y : 0f;
                        Unsafe.Add(ref outBase, o + 2) = float.IsFinite(z) ? z : 0f;
                    }
                    return;
                default:
                    for (int v = 0; v < count; v++)
                    {
                        int srcIdx = sourceVertexIndices == null ? v : sourceVertexIndices[v];
                        ReadVec3LEUnchecked(ref vBase, in posCh, srcIdx, out float x, out float y, out float z);
                        int o = v * VertexFloatStride;
                        Unsafe.Add(ref outBase, o) = float.IsFinite(x) ? -x : 0f;
                        Unsafe.Add(ref outBase, o + 1) = float.IsFinite(y) ? y : 0f;
                        Unsafe.Add(ref outBase, o + 2) = float.IsFinite(z) ? z : 0f;
                    }
                    return;
            }
        }

        private static int FillDefaultNormals(int count, ref float outBase)
        {
            const int VertexFloatStride = 8;
            for (int v = 0; v < count; v++)
            {
                int o = v * VertexFloatStride;
                Unsafe.Add(ref outBase, o + 3) = 0f;
                Unsafe.Add(ref outBase, o + 4) = 1f;
                Unsafe.Add(ref outBase, o + 5) = 0f;
            }
            return 0;
        }

        private static int DecodeNormalsLE(
            ref byte vBase,
            in DirectVertexChannel normCh,
            int count,
            int[]? sourceVertexIndices,
            ref float outBase)
        {
            const int VertexFloatStride = 8;
            int validNormals = 0;
            int baseOff = normCh.BaseOffset;
            int stride = normCh.StreamStride;

            if (normCh.IsPackedOctahedralNormal)
            {
                for (int v = 0; v < count; v++)
                {
                    int srcIdx = sourceVertexIndices == null ? v : sourceVertexIndices[v];
                    int bits = Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref vBase, baseOff + stride * srcIdx));
                    MeshHelper.DecodeSinglePackedOctahedralNormal10_10_10_2(bits, out float nx, out float ny, out float nz);
                    WriteNormalizedNormal(ref outBase, v * VertexFloatStride, nx, ny, nz, ref validNormals);
                }
                return validNormals;
            }

            switch (normCh.Format)
            {
                case MeshHelper.VertexFormat.Float:
                    for (int v = 0; v < count; v++)
                    {
                        int srcIdx = sourceVertexIndices == null ? v : sourceVertexIndices[v];
                        ref byte ptr = ref Unsafe.Add(ref vBase, baseOff + stride * srcIdx);
                        WriteNormalizedNormal(
                            ref outBase,
                            v * VertexFloatStride,
                            Unsafe.ReadUnaligned<float>(ref ptr),
                            Unsafe.ReadUnaligned<float>(ref Unsafe.Add(ref ptr, 4)),
                            Unsafe.ReadUnaligned<float>(ref Unsafe.Add(ref ptr, 8)),
                            ref validNormals);
                    }
                    return validNormals;
                case MeshHelper.VertexFormat.Float16:
                    for (int v = 0; v < count; v++)
                    {
                        int srcIdx = sourceVertexIndices == null ? v : sourceVertexIndices[v];
                        ref byte ptr = ref Unsafe.Add(ref vBase, baseOff + stride * srcIdx);
                        WriteNormalizedNormal(
                            ref outBase,
                            v * VertexFloatStride,
                            (float)Unsafe.ReadUnaligned<Half>(ref ptr),
                            (float)Unsafe.ReadUnaligned<Half>(ref Unsafe.Add(ref ptr, 2)),
                            (float)Unsafe.ReadUnaligned<Half>(ref Unsafe.Add(ref ptr, 4)),
                            ref validNormals);
                    }
                    return validNormals;
                default:
                    for (int v = 0; v < count; v++)
                    {
                        int srcIdx = sourceVertexIndices == null ? v : sourceVertexIndices[v];
                        ReadVec3LEUnchecked(ref vBase, in normCh, srcIdx, out float nx, out float ny, out float nz);
                        WriteNormalizedNormal(ref outBase, v * VertexFloatStride, nx, ny, nz, ref validNormals);
                    }
                    return validNormals;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteNormalizedNormal(ref float outBase, int o, float nx, float ny, float nz, ref int validNormals)
        {
            float lenSq = nx * nx + ny * ny + nz * nz;
            if (lenSq > 1e-8f && float.IsFinite(lenSq))
            {
                float invLen = 1f / MathF.Sqrt(lenSq);
                Unsafe.Add(ref outBase, o + 3) = -nx * invLen;
                Unsafe.Add(ref outBase, o + 4) = ny * invLen;
                Unsafe.Add(ref outBase, o + 5) = nz * invLen;
                validNormals++;
            }
            else
            {
                Unsafe.Add(ref outBase, o + 3) = 0f;
                Unsafe.Add(ref outBase, o + 4) = 1f;
                Unsafe.Add(ref outBase, o + 5) = 0f;
            }
        }

        private static bool DecodeUv0LE(
            ref byte vBase,
            in DirectVertexChannel uv0Ch,
            int count,
            int[]? sourceVertexIndices,
            ref float outBase)
        {
            const int VertexFloatStride = 8;
            bool invalidUv0 = false;
            int baseOff = uv0Ch.BaseOffset;
            int stride = uv0Ch.StreamStride;
            switch (uv0Ch.Format)
            {
                case MeshHelper.VertexFormat.Float:
                    for (int v = 0; v < count; v++)
                    {
                        int srcIdx = sourceVertexIndices == null ? v : sourceVertexIndices[v];
                        ref byte ptr = ref Unsafe.Add(ref vBase, baseOff + stride * srcIdx);
                        float u0 = Unsafe.ReadUnaligned<float>(ref ptr);
                        float v0 = Unsafe.ReadUnaligned<float>(ref Unsafe.Add(ref ptr, 4));
                        if (float.IsFinite(u0) && float.IsFinite(v0))
                        {
                            int o = v * VertexFloatStride;
                            Unsafe.Add(ref outBase, o + 6) = u0;
                            Unsafe.Add(ref outBase, o + 7) = v0;
                        }
                        else
                        {
                            invalidUv0 = true;
                        }
                    }
                    return invalidUv0;
                case MeshHelper.VertexFormat.Float16:
                    for (int v = 0; v < count; v++)
                    {
                        int srcIdx = sourceVertexIndices == null ? v : sourceVertexIndices[v];
                        ref byte ptr = ref Unsafe.Add(ref vBase, baseOff + stride * srcIdx);
                        float u0 = (float)Unsafe.ReadUnaligned<Half>(ref ptr);
                        float v0 = (float)Unsafe.ReadUnaligned<Half>(ref Unsafe.Add(ref ptr, 2));
                        if (float.IsFinite(u0) && float.IsFinite(v0))
                        {
                            int o = v * VertexFloatStride;
                            Unsafe.Add(ref outBase, o + 6) = u0;
                            Unsafe.Add(ref outBase, o + 7) = v0;
                        }
                        else
                        {
                            invalidUv0 = true;
                        }
                    }
                    return invalidUv0;
                default:
                    for (int v = 0; v < count; v++)
                    {
                        int srcIdx = sourceVertexIndices == null ? v : sourceVertexIndices[v];
                        ReadVec2LEUnchecked(ref vBase, in uv0Ch, srcIdx, out float u0, out float v0);
                        if (float.IsFinite(u0) && float.IsFinite(v0))
                        {
                            int o = v * VertexFloatStride;
                            Unsafe.Add(ref outBase, o + 6) = u0;
                            Unsafe.Add(ref outBase, o + 7) = v0;
                        }
                        else
                        {
                            invalidUv0 = true;
                        }
                    }
                    return invalidUv0;
            }
        }

        private static void DecodeUv1LE(
            ref byte vBase,
            in DirectVertexChannel uv1Ch,
            int count,
            int[]? sourceVertexIndices,
            ref float uv1Base)
        {
            int baseOff = uv1Ch.BaseOffset;
            int stride = uv1Ch.StreamStride;
            switch (uv1Ch.Format)
            {
                case MeshHelper.VertexFormat.Float:
                    for (int v = 0; v < count; v++)
                    {
                        int srcIdx = sourceVertexIndices == null ? v : sourceVertexIndices[v];
                        ref byte ptr = ref Unsafe.Add(ref vBase, baseOff + stride * srcIdx);
                        float u1 = Unsafe.ReadUnaligned<float>(ref ptr);
                        float v1 = Unsafe.ReadUnaligned<float>(ref Unsafe.Add(ref ptr, 4));
                        Unsafe.Add(ref uv1Base, v * 2) = float.IsFinite(u1) ? u1 : 0f;
                        Unsafe.Add(ref uv1Base, v * 2 + 1) = float.IsFinite(v1) ? v1 : 0f;
                    }
                    return;
                case MeshHelper.VertexFormat.Float16:
                    for (int v = 0; v < count; v++)
                    {
                        int srcIdx = sourceVertexIndices == null ? v : sourceVertexIndices[v];
                        ref byte ptr = ref Unsafe.Add(ref vBase, baseOff + stride * srcIdx);
                        float u1 = (float)Unsafe.ReadUnaligned<Half>(ref ptr);
                        float v1 = (float)Unsafe.ReadUnaligned<Half>(ref Unsafe.Add(ref ptr, 2));
                        Unsafe.Add(ref uv1Base, v * 2) = float.IsFinite(u1) ? u1 : 0f;
                        Unsafe.Add(ref uv1Base, v * 2 + 1) = float.IsFinite(v1) ? v1 : 0f;
                    }
                    return;
                default:
                    for (int v = 0; v < count; v++)
                    {
                        int srcIdx = sourceVertexIndices == null ? v : sourceVertexIndices[v];
                        ReadVec2LEUnchecked(ref vBase, in uv1Ch, srcIdx, out float u1, out float v1);
                        Unsafe.Add(ref uv1Base, v * 2) = float.IsFinite(u1) ? u1 : 0f;
                        Unsafe.Add(ref uv1Base, v * 2 + 1) = float.IsFinite(v1) ? v1 : 0f;
                    }
                    return;
            }
        }

        private static void DecodeVerticesGeneric(
            ReadOnlySpan<byte> vertexSpan,
            in DirectVertexChannel posCh,
            bool hasNormals,
            in DirectVertexChannel normCh,
            bool hasUv0,
            in DirectVertexChannel uv0Ch,
            bool hasUv1,
            in DirectVertexChannel uv1Ch,
            bool isBigEndian,
            int packedVertexCount,
            int[]? sourceVertexIndices,
            float[] verts,
            float[]? uv1Out,
            out int normalValid,
            out bool hasInvalidUv0)
        {
            const int VertexFloatStride = 8;
            int validNormals = 0;
            bool invalidUv0 = false;

            for (int v = 0; v < packedVertexCount; v++)
            {
                int sourceIndex = sourceVertexIndices == null ? v : sourceVertexIndices[v];
                int o = v * VertexFloatStride;

                ReadVec3(vertexSpan, in posCh, sourceIndex, isBigEndian, out float vx, out float vy, out float vz);
                verts[o + 0] = float.IsFinite(vx) ? -vx : 0f;
                verts[o + 1] = float.IsFinite(vy) ? vy : 0f;
                verts[o + 2] = float.IsFinite(vz) ? vz : 0f;

                if (hasNormals)
                {
                    float nx, ny, nz;
                    if (normCh.IsPackedOctahedralNormal)
                    {
                        int nOff = normCh.BaseOffset + normCh.StreamStride * sourceIndex;
                        int bits = isBigEndian
                            ? BinaryPrimitives.ReadInt32BigEndian(vertexSpan.Slice(nOff, 4))
                            : BinaryPrimitives.ReadInt32LittleEndian(vertexSpan.Slice(nOff, 4));
                        MeshHelper.DecodeSinglePackedOctahedralNormal10_10_10_2(bits, out nx, out ny, out nz);
                    }
                    else
                    {
                        ReadVec3(vertexSpan, in normCh, sourceIndex, isBigEndian, out nx, out ny, out nz);
                    }
                    if (float.IsFinite(nx) && float.IsFinite(ny) && float.IsFinite(nz))
                    {
                        float lenSq = nx * nx + ny * ny + nz * nz;
                        if (lenSq > 1e-8f)
                        {
                            float invLen = 1f / MathF.Sqrt(lenSq);
                            verts[o + 3] = -nx * invLen;
                            verts[o + 4] = ny * invLen;
                            verts[o + 5] = nz * invLen;
                            validNormals++;
                        }
                        else
                        {
                            verts[o + 3] = 0f;
                            verts[o + 4] = 1f;
                            verts[o + 5] = 0f;
                        }
                    }
                    else
                    {
                        verts[o + 3] = 0f;
                        verts[o + 4] = 1f;
                        verts[o + 5] = 0f;
                    }
                }
                else
                {
                    verts[o + 3] = 0f;
                    verts[o + 4] = 1f;
                    verts[o + 5] = 0f;
                }

                if (hasUv0)
                {
                    ReadVec2(vertexSpan, in uv0Ch, sourceIndex, isBigEndian, out float u0, out float v0);
                    if (float.IsFinite(u0) && float.IsFinite(v0))
                    {
                        verts[o + 6] = u0;
                        verts[o + 7] = v0;
                    }
                    else
                    {
                        invalidUv0 = true;
                    }
                }

                if (uv1Out != null)
                {
                    ReadVec2(vertexSpan, in uv1Ch, sourceIndex, isBigEndian, out float u1, out float v1);
                    uv1Out[v * 2] = float.IsFinite(u1) ? u1 : 0f;
                    uv1Out[v * 2 + 1] = float.IsFinite(v1) ? v1 : 0f;
                }
            }

            normalValid = validNormals;
            hasInvalidUv0 = invalidUv0;
        }

        private bool TryResolveDirectChannels(
            out DirectVertexChannel posCh,
            out DirectVertexChannel normCh,
            out DirectVertexChannel uv0Ch,
            out DirectVertexChannel uv1Ch)
        {
            posCh = default;
            normCh = default;
            uv0Ch = default;
            uv1Ch = default;

            var channels = m_VertexData!.m_Channels;
            var streams = m_VertexData.m_Streams;
            int uv0Target = version[0] >= 2018 ? 4 : 3;
            int uv1Target = version[0] >= 2018 ? 5 : 4;

            for (int chn = 0; chn < channels.Length; chn++)
            {
                if (chn != 0 && chn != 1 && chn != uv0Target && chn != uv1Target)
                {
                    continue;
                }

                var m_Channel = channels[chn];
                if (m_Channel.dimension == 0 || chn >= 32)
                {
                    continue;
                }

                if (m_Channel.stream >= streams.Length)
                {
                    return false;
                }

                var m_Stream = streams[m_Channel.stream];
                if ((m_Stream.channelMask & (1u << chn)) == 0)
                {
                    continue;
                }

                MeshHelper.VertexFormat vertexFormat;
                try
                {
                    vertexFormat = MeshHelper.ToVertexFormat(m_Channel.format, version);
                }
                catch (ArgumentOutOfRangeException)
                {
                    return false;
                }

                bool isPackedOctNormal = version[0] >= 2018
                    && chn == 1
                    && m_Channel.dimension == 1
                    && MeshHelper.GetFormatSize(vertexFormat) == 4u;
                if (!isPackedOctNormal && MeshHelper.IsIntFormat(vertexFormat))
                {
                    continue;
                }

                long baseOffsetLong = (long)m_Stream.offset + m_Channel.offset;
                if (baseOffsetLong < 0 || baseOffsetLong > int.MaxValue || m_Stream.stride > int.MaxValue)
                {
                    return false;
                }

                var desc = new DirectVertexChannel(
                    (int)baseOffsetLong,
                    (int)m_Stream.stride,
                    m_Channel.dimension,
                    (int)MeshHelper.GetFormatSize(vertexFormat),
                    vertexFormat,
                    isPackedOctNormal);

                if (chn == 0) posCh = desc;
                else if (chn == 1) normCh = desc;
                else if (chn == uv0Target) uv0Ch = desc;
                else if (chn == uv1Target) uv1Ch = desc;
            }

            return true;
        }

        private bool TryLoadRawVertexBytes(
            MeshDirectSceneReadContext? cacheContext,
            Func<FileReader?> getInlineReader,
            out ReadOnlySpan<byte> vertexSpan,
            out PooledByteBuffer? localPooled,
            out byte[]? localRented)
        {
            vertexSpan = default;
            localPooled = null;
            localRented = null;

            if (!string.IsNullOrEmpty(m_StreamData?.path))
            {
                if (m_StreamData!.size == 0)
                {
                    return false;
                }

                var resourceReader = new ResourceReader(m_StreamData.path, assetsFile, m_StreamData.offset, m_StreamData.size);
                PooledByteBuffer pooled;
                try
                {
                    pooled = resourceReader.GetDataPooled();
                }
                catch
                {
                    return false;
                }

                if (cacheContext != null)
                {
                    cacheContext.SetCachedPooledVertexBuffer(pooled);
                    vertexSpan = pooled.Span;
                }
                else
                {
                    localPooled = pooled;
                    vertexSpan = pooled.Span;
                }
                return true;
            }

            if (m_VertexData!.m_DataSize is { Length: > 0 } inlineBytes)
            {
                if (cacheContext != null)
                {
                    cacheContext.SetCachedBorrowedVertexBytes(inlineBytes, inlineBytes.Length);
                }
                vertexSpan = inlineBytes;
                return true;
            }

            if (m_VertexData.m_DeferredDataByteSize > 0)
            {
                var inlineReader = getInlineReader();
                if (inlineReader == null)
                {
                    return false;
                }

                int byteSize = m_VertexData.m_DeferredDataByteSize;
                byte[] rented = ArrayPool<byte>.Shared.Rent(byteSize);
                try
                {
                    inlineReader.Position = m_VertexData.m_DeferredDataOffset;
                    inlineReader.BaseStream.ReadExactly(rented.AsSpan(0, byteSize));
                }
                catch
                {
                    ArrayPool<byte>.Shared.Return(rented);
                    return false;
                }

                if (cacheContext != null)
                {
                    cacheContext.SetCachedRentedVertexBytes(rented, byteSize);
                }
                else
                {
                    localRented = rented;
                }
                vertexSpan = rented.AsSpan(0, byteSize);
                return true;
            }

            return false;
        }

        private bool TryLoadDeferredIndexBytes(FileReader? inlineReader, long relativeByteOffset, int byteLength, out byte[] rented)
        {
            rented = ArrayPool<byte>.Shared.Rent(byteLength);
            try
            {
                if (inlineReader == null)
                {
                    ArrayPool<byte>.Shared.Return(rented);
                    rented = Array.Empty<byte>();
                    return false;
                }

                inlineReader.Position = m_DeferredIndexBufferOffset + relativeByteOffset;
                inlineReader.BaseStream.ReadExactly(rented.AsSpan(0, byteLength));
                return true;
            }
            catch
            {
                ArrayPool<byte>.Shared.Return(rented);
                rented = Array.Empty<byte>();
                return false;
            }
        }

        private int[] ExtractDirectSubMeshIndices(
            int startSub,
            int endSub,
            int maxCapacity,
            int vertexCount,
            bool useDeferredIndex,
            ReadOnlySpan<byte> deferredIndexSpan,
            ulong deferredIndexSpanBaseByte,
            bool isBigEndian,
            bool filterNonFiniteUv0,
            ReadOnlySpan<byte> vertexSpan,
            in DirectVertexChannel uv0Ch)
        {
            int[] buffer = ArrayPool<int>.Shared.Rent(maxCapacity);
            int writeCount = 0;
            try
            {
                int elemSize = m_Use16BitIndices ? 2 : 4;
                bool fastLE = !isBigEndian && BitConverter.IsLittleEndian;
                ref byte vBase = ref (filterNonFiniteUv0 ? ref MemoryMarshal.GetReference(vertexSpan) : ref Unsafe.NullRef<byte>());

                for (int s = startSub; s < endSub; s++)
                {
                    var sm = m_SubMeshes[s];
                    int count = (int)sm.indexCount;
                    if (count < 3)
                    {
                        continue;
                    }

                    uint baseV = sm.baseVertex;
                    if (useDeferredIndex)
                    {
                        int localBaseByte = (int)(sm.firstByte - deferredIndexSpanBaseByte);
                        if (m_Use16BitIndices)
                        {
                            if (fastLE)
                            {
                                ref byte idxBase = ref Unsafe.Add(ref MemoryMarshal.GetReference(deferredIndexSpan), localBaseByte);
                                if (!filterNonFiniteUv0)
                                {
                                    const int BatchIndices = 3072;
                                    int triIndices = (count / 3) * 3;
                                    int chunkSize = Math.Min(triIndices, BatchIndices);
                                    uint[] widened = ArrayPool<uint>.Shared.Rent(chunkSize);
                                    try
                                    {
                                        Span<uint> wSpan = widened.AsSpan(0, chunkSize);
                                        for (int i = 0; i < triIndices; i += BatchIndices)
                                        {
                                            int batchCount = Math.Min(BatchIndices, triIndices - i);
                                            ReadOnlySpan<ushort> src16 = MemoryMarshal.Cast<byte, ushort>(
                                                deferredIndexSpan.Slice(localBaseByte + i * 2, batchCount * 2));
                                            GeometrySimdKernels.WidenUInt16ToUInt32(src16, wSpan.Slice(0, batchCount));
                                            for (int j = 0; j < batchCount; j += 3)
                                            {
                                                ulong i0 = (ulong)widened[j] + baseV;
                                                ulong i1 = (ulong)widened[j + 1] + baseV;
                                                ulong i2 = (ulong)widened[j + 2] + baseV;
                                                if (i0 != i1 && i1 != i2 && i2 != i0
                                                    && i0 < (ulong)vertexCount && i1 < (ulong)vertexCount && i2 < (ulong)vertexCount)
                                                {
                                                    buffer[writeCount] = (int)i0;
                                                    buffer[writeCount + 1] = (int)i2;
                                                    buffer[writeCount + 2] = (int)i1;
                                                    writeCount += 3;
                                                }
                                            }
                                        }
                                    }
                                    finally
                                    {
                                        ArrayPool<uint>.Shared.Return(widened);
                                    }
                                }
                                else
                                {
                                    for (int i = 0; i + 2 < count; i += 3)
                                    {
                                        ref byte tri = ref Unsafe.Add(ref idxBase, i * 2);
                                        ulong i0 = (ulong)Unsafe.ReadUnaligned<ushort>(ref tri) + baseV;
                                        ulong i1 = (ulong)Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref tri, 2)) + baseV;
                                        ulong i2 = (ulong)Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref tri, 4)) + baseV;
                                        if (i0 != i1 && i1 != i2 && i2 != i0
                                            && i0 < (ulong)vertexCount && i1 < (ulong)vertexCount && i2 < (ulong)vertexCount
                                            && HasFiniteUv0LEUnchecked(ref vBase, in uv0Ch, (int)i0)
                                            && HasFiniteUv0LEUnchecked(ref vBase, in uv0Ch, (int)i1)
                                            && HasFiniteUv0LEUnchecked(ref vBase, in uv0Ch, (int)i2))
                                        {
                                            buffer[writeCount] = (int)i0;
                                            buffer[writeCount + 1] = (int)i2;
                                            buffer[writeCount + 2] = (int)i1;
                                            writeCount += 3;
                                        }
                                    }
                                }
                            }
                            else
                            {
                                for (int i = 0; i + 2 < count; i += 3)
                                {
                                    int bOff = localBaseByte + i * 2;
                                    ulong i0 = (ulong)(isBigEndian
                                        ? BinaryPrimitives.ReadUInt16BigEndian(deferredIndexSpan.Slice(bOff, 2))
                                        : BinaryPrimitives.ReadUInt16LittleEndian(deferredIndexSpan.Slice(bOff, 2))) + baseV;
                                    ulong i1 = (ulong)(isBigEndian
                                        ? BinaryPrimitives.ReadUInt16BigEndian(deferredIndexSpan.Slice(bOff + 2, 2))
                                        : BinaryPrimitives.ReadUInt16LittleEndian(deferredIndexSpan.Slice(bOff + 2, 2))) + baseV;
                                    ulong i2 = (ulong)(isBigEndian
                                        ? BinaryPrimitives.ReadUInt16BigEndian(deferredIndexSpan.Slice(bOff + 4, 2))
                                        : BinaryPrimitives.ReadUInt16LittleEndian(deferredIndexSpan.Slice(bOff + 4, 2))) + baseV;
                                    TryEmitTriangle(i0, i1, i2, vertexCount, filterNonFiniteUv0, vertexSpan, in uv0Ch, isBigEndian, buffer, ref writeCount);
                                }
                            }
                        }
                        else
                        {
                            if (fastLE)
                            {
                                ref byte idxBase = ref Unsafe.Add(ref MemoryMarshal.GetReference(deferredIndexSpan), localBaseByte);
                                if (!filterNonFiniteUv0)
                                {
                                    for (int i = 0; i + 2 < count; i += 3)
                                    {
                                        ref byte tri = ref Unsafe.Add(ref idxBase, i * 4);
                                        ulong i0 = (ulong)Unsafe.ReadUnaligned<uint>(ref tri) + baseV;
                                        ulong i1 = (ulong)Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref tri, 4)) + baseV;
                                        ulong i2 = (ulong)Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref tri, 8)) + baseV;
                                        if (i0 != i1 && i1 != i2 && i2 != i0
                                            && i0 < (ulong)vertexCount && i1 < (ulong)vertexCount && i2 < (ulong)vertexCount)
                                        {
                                            buffer[writeCount] = (int)i0;
                                            buffer[writeCount + 1] = (int)i2;
                                            buffer[writeCount + 2] = (int)i1;
                                            writeCount += 3;
                                        }
                                    }
                                }
                                else
                                {
                                    for (int i = 0; i + 2 < count; i += 3)
                                    {
                                        ref byte tri = ref Unsafe.Add(ref idxBase, i * 4);
                                        ulong i0 = (ulong)Unsafe.ReadUnaligned<uint>(ref tri) + baseV;
                                        ulong i1 = (ulong)Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref tri, 4)) + baseV;
                                        ulong i2 = (ulong)Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref tri, 8)) + baseV;
                                        if (i0 != i1 && i1 != i2 && i2 != i0
                                            && i0 < (ulong)vertexCount && i1 < (ulong)vertexCount && i2 < (ulong)vertexCount
                                            && HasFiniteUv0LEUnchecked(ref vBase, in uv0Ch, (int)i0)
                                            && HasFiniteUv0LEUnchecked(ref vBase, in uv0Ch, (int)i1)
                                            && HasFiniteUv0LEUnchecked(ref vBase, in uv0Ch, (int)i2))
                                        {
                                            buffer[writeCount] = (int)i0;
                                            buffer[writeCount + 1] = (int)i2;
                                            buffer[writeCount + 2] = (int)i1;
                                            writeCount += 3;
                                        }
                                    }
                                }
                            }
                            else
                            {
                                for (int i = 0; i + 2 < count; i += 3)
                                {
                                    int bOff = localBaseByte + i * 4;
                                    ulong i0 = (ulong)(isBigEndian
                                        ? BinaryPrimitives.ReadUInt32BigEndian(deferredIndexSpan.Slice(bOff, 4))
                                        : BinaryPrimitives.ReadUInt32LittleEndian(deferredIndexSpan.Slice(bOff, 4))) + baseV;
                                    ulong i1 = (ulong)(isBigEndian
                                        ? BinaryPrimitives.ReadUInt32BigEndian(deferredIndexSpan.Slice(bOff + 4, 4))
                                        : BinaryPrimitives.ReadUInt32LittleEndian(deferredIndexSpan.Slice(bOff + 4, 4))) + baseV;
                                    ulong i2 = (ulong)(isBigEndian
                                        ? BinaryPrimitives.ReadUInt32BigEndian(deferredIndexSpan.Slice(bOff + 8, 4))
                                        : BinaryPrimitives.ReadUInt32LittleEndian(deferredIndexSpan.Slice(bOff + 8, 4))) + baseV;
                                    TryEmitTriangle(i0, i1, i2, vertexCount, filterNonFiniteUv0, vertexSpan, in uv0Ch, isBigEndian, buffer, ref writeCount);
                                }
                            }
                        }
                    }
                    else
                    {
                        int firstIndex = (int)(sm.firstByte / (ulong)elemSize);
                        var src = m_IndexBuffer;
                        if (!filterNonFiniteUv0)
                        {
                            for (int i = 0; i + 2 < count; i += 3)
                            {
                                int baseIdx = firstIndex + i;
                                ulong i0 = (ulong)src[baseIdx] + baseV;
                                ulong i1 = (ulong)src[baseIdx + 1] + baseV;
                                ulong i2 = (ulong)src[baseIdx + 2] + baseV;
                                if (i0 != i1 && i1 != i2 && i2 != i0
                                    && i0 < (ulong)vertexCount && i1 < (ulong)vertexCount && i2 < (ulong)vertexCount)
                                {
                                    buffer[writeCount] = (int)i0;
                                    buffer[writeCount + 1] = (int)i2;
                                    buffer[writeCount + 2] = (int)i1;
                                    writeCount += 3;
                                }
                            }
                        }
                        else if (fastLE)
                        {
                            for (int i = 0; i + 2 < count; i += 3)
                            {
                                int baseIdx = firstIndex + i;
                                ulong i0 = (ulong)src[baseIdx] + baseV;
                                ulong i1 = (ulong)src[baseIdx + 1] + baseV;
                                ulong i2 = (ulong)src[baseIdx + 2] + baseV;
                                if (i0 != i1 && i1 != i2 && i2 != i0
                                    && i0 < (ulong)vertexCount && i1 < (ulong)vertexCount && i2 < (ulong)vertexCount
                                    && HasFiniteUv0LEUnchecked(ref vBase, in uv0Ch, (int)i0)
                                    && HasFiniteUv0LEUnchecked(ref vBase, in uv0Ch, (int)i1)
                                    && HasFiniteUv0LEUnchecked(ref vBase, in uv0Ch, (int)i2))
                                {
                                    buffer[writeCount] = (int)i0;
                                    buffer[writeCount + 1] = (int)i2;
                                    buffer[writeCount + 2] = (int)i1;
                                    writeCount += 3;
                                }
                            }
                        }
                        else
                        {
                            for (int i = 0; i + 2 < count; i += 3)
                            {
                                int baseIdx = firstIndex + i;
                                ulong i0 = (ulong)src[baseIdx] + baseV;
                                ulong i1 = (ulong)src[baseIdx + 1] + baseV;
                                ulong i2 = (ulong)src[baseIdx + 2] + baseV;
                                TryEmitTriangle(i0, i1, i2, vertexCount, filterNonFiniteUv0, vertexSpan, in uv0Ch, isBigEndian, buffer, ref writeCount);
                            }
                        }
                    }
                }

                if (writeCount < 3)
                {
                    return Array.Empty<int>();
                }

                var result = new int[writeCount];
                buffer.AsSpan(0, writeCount).CopyTo(result);
                return result;
            }
            finally
            {
                ArrayPool<int>.Shared.Return(buffer);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void TryEmitTriangle(
            ulong i0,
            ulong i1,
            ulong i2,
            int vertexCount,
            bool filterNonFiniteUv0,
            ReadOnlySpan<byte> vertexSpan,
            in DirectVertexChannel uv0Ch,
            bool isBigEndian,
            int[] output,
            ref int writeCount)
        {
            if (i0 == i1 || i1 == i2 || i2 == i0
                || i0 >= (ulong)vertexCount || i1 >= (ulong)vertexCount || i2 >= (ulong)vertexCount)
            {
                return;
            }

            if (filterNonFiniteUv0
                && (!HasFiniteUv0Direct(vertexSpan, in uv0Ch, (int)i0, isBigEndian)
                    || !HasFiniteUv0Direct(vertexSpan, in uv0Ch, (int)i1, isBigEndian)
                    || !HasFiniteUv0Direct(vertexSpan, in uv0Ch, (int)i2, isBigEndian)))
            {
                return;
            }

            output[writeCount] = (int)i0;
            output[writeCount + 1] = (int)i2;
            output[writeCount + 2] = (int)i1;
            writeCount += 3;
        }

        private static int[]? CompactDirectSubMeshIndices(int[] indices, int sourceVertexCount)
        {
            if (indices.Length == 0)
            {
                return null;
            }

            int min = indices[0];
            int max = indices[0];
            for (int i = 1; i < indices.Length; i++)
            {
                int index = indices[i];
                if (index < min) min = index;
                if (index > max) max = index;
            }

            long rangeLong = (long)max - min + 1L;
            bool isSparse = rangeLong > Array.MaxLength
                || (rangeLong > (long)sourceVertexCount * 4L && rangeLong > 65536L)
                || (rangeLong > (long)indices.Length * 4L && rangeLong > 65536L);

            if (!isSparse)
            {
                int range = (int)rangeLong;
                int[] remap = ArrayPool<int>.Shared.Rent(range);
                try
                {
                    remap.AsSpan(0, range).Clear();
                    int usedCount = 0;
                    for (int i = 0; i < indices.Length; i++)
                    {
                        ref int slot = ref remap[indices[i] - min];
                        if (slot == 0)
                        {
                            slot = ++usedCount;
                        }
                    }

                    if ((long)usedCount * 4 >= (long)sourceVertexCount * 3)
                    {
                        return null;
                    }

                    var sourceVertices = new int[usedCount];
                    for (int i = 0; i < indices.Length; i++)
                    {
                        int source = indices[i];
                        int packed = remap[source - min] - 1;
                        indices[i] = packed;
                        sourceVertices[packed] = source;
                    }

                    return sourceVertices;
                }
                finally
                {
                    ArrayPool<int>.Shared.Return(remap);
                }
            }

            return CompactDirectSubMeshIndicesSparse(indices, sourceVertexCount);
        }

        private static int[]? CompactDirectSubMeshIndicesSparse(int[] indices, int sourceVertexCount)
        {
            int cap = 16;
            int target = Math.Min(Math.Max(16, indices.Length), 65536);
            while (cap < target && cap < (1 << 30))
            {
                cap <<= 1;
            }

            int[] keys = ArrayPool<int>.Shared.Rent(cap);
            int[] vals = ArrayPool<int>.Shared.Rent(cap);
            try
            {
                vals.AsSpan(0, cap).Clear();
                int mask = cap - 1;
                int usedCount = 0;

                for (int i = 0; i < indices.Length; i++)
                {
                    int source = indices[i];
                    if ((long)usedCount * 10L >= (long)cap * 7L)
                    {
                        int newCap = checked(cap << 1);
                        int[] newKeys = ArrayPool<int>.Shared.Rent(newCap);
                        int[] newVals = ArrayPool<int>.Shared.Rent(newCap);
                        newVals.AsSpan(0, newCap).Clear();
                        int newMask = newCap - 1;
                        for (int k = 0; k < cap; k++)
                        {
                            int existingVal = vals[k];
                            if (existingVal == 0) continue;
                            int existingKey = keys[k];
                            int nh = (int)(unchecked((uint)existingKey * 0x9E3779B1u) & (uint)newMask);
                            while (newVals[nh] != 0)
                            {
                                nh = (nh + 1) & newMask;
                            }
                            newKeys[nh] = existingKey;
                            newVals[nh] = existingVal;
                        }
                        ArrayPool<int>.Shared.Return(keys);
                        ArrayPool<int>.Shared.Return(vals);
                        keys = newKeys;
                        vals = newVals;
                        cap = newCap;
                        mask = newMask;
                    }

                    int h = (int)(unchecked((uint)source * 0x9E3779B1u) & (uint)mask);
                    while (true)
                    {
                        int existing = vals[h];
                        if (existing == 0)
                        {
                            keys[h] = source;
                            vals[h] = ++usedCount;
                            break;
                        }
                        if (keys[h] == source)
                        {
                            break;
                        }
                        h = (h + 1) & mask;
                    }
                }

                if ((long)usedCount * 4 >= (long)sourceVertexCount * 3)
                {
                    return null;
                }

                var sourceVertices = new int[usedCount];
                for (int i = 0; i < indices.Length; i++)
                {
                    int source = indices[i];
                    int h = (int)(unchecked((uint)source * 0x9E3779B1u) & (uint)mask);
                    while (keys[h] != source)
                    {
                        h = (h + 1) & mask;
                    }
                    int packed = vals[h] - 1;
                    indices[i] = packed;
                    sourceVertices[packed] = source;
                }

                return sourceVertices;
            }
            finally
            {
                ArrayPool<int>.Shared.Return(keys);
                ArrayPool<int>.Shared.Return(vals);
            }
        }

        private static bool ValidateChannelBounds(in DirectVertexChannel ch, int vertexCount, int bufferLength)
        {
            if (!ch.IsValid)
            {
                return true;
            }

            if (vertexCount <= 0 || ch.Dimension <= 0 || ch.BaseOffset < 0 || ch.StreamStride < 0)
            {
                return false;
            }

            if (vertexCount > 1 && ch.StreamStride <= 0)
            {
                return false;
            }

            long requiredBytes = (long)ch.BaseOffset + (long)(vertexCount - 1) * ch.StreamStride + (long)ch.Dimension * ch.ComponentByteSize;
            return requiredBytes <= bufferLength;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool HasFiniteUv0LEUnchecked(ref byte vBase, in DirectVertexChannel uv0Ch, int vertexIndex)
        {
            ref byte ptr = ref Unsafe.Add(ref vBase, uv0Ch.BaseOffset + uv0Ch.StreamStride * vertexIndex);
            if (uv0Ch.Format == MeshHelper.VertexFormat.Float)
            {
                return float.IsFinite(Unsafe.ReadUnaligned<float>(ref ptr))
                    && float.IsFinite(Unsafe.ReadUnaligned<float>(ref Unsafe.Add(ref ptr, 4)));
            }

            if (uv0Ch.Format == MeshHelper.VertexFormat.Float16)
            {
                return Half.IsFinite(Unsafe.ReadUnaligned<Half>(ref ptr))
                    && Half.IsFinite(Unsafe.ReadUnaligned<Half>(ref Unsafe.Add(ref ptr, 2)));
            }

            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReadVec3LEUnchecked(ref byte vBase, in DirectVertexChannel ch, int vertexIndex, out float x, out float y, out float z)
        {
            ref byte ptr = ref Unsafe.Add(ref vBase, ch.BaseOffset + ch.StreamStride * vertexIndex);
            switch (ch.Format)
            {
                case MeshHelper.VertexFormat.Float:
                    x = Unsafe.ReadUnaligned<float>(ref ptr);
                    y = Unsafe.ReadUnaligned<float>(ref Unsafe.Add(ref ptr, 4));
                    z = Unsafe.ReadUnaligned<float>(ref Unsafe.Add(ref ptr, 8));
                    return;
                case MeshHelper.VertexFormat.Float16:
                    x = (float)Unsafe.ReadUnaligned<Half>(ref ptr);
                    y = (float)Unsafe.ReadUnaligned<Half>(ref Unsafe.Add(ref ptr, 2));
                    z = (float)Unsafe.ReadUnaligned<Half>(ref Unsafe.Add(ref ptr, 4));
                    return;
                case MeshHelper.VertexFormat.SNorm16:
                    x = Math.Max(Unsafe.ReadUnaligned<short>(ref ptr) / 32767f, -1f);
                    y = Math.Max(Unsafe.ReadUnaligned<short>(ref Unsafe.Add(ref ptr, 2)) / 32767f, -1f);
                    z = Math.Max(Unsafe.ReadUnaligned<short>(ref Unsafe.Add(ref ptr, 4)) / 32767f, -1f);
                    return;
                case MeshHelper.VertexFormat.UNorm16:
                    x = Unsafe.ReadUnaligned<ushort>(ref ptr) / 65535f;
                    y = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref ptr, 2)) / 65535f;
                    z = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref ptr, 4)) / 65535f;
                    return;
                case MeshHelper.VertexFormat.SNorm8:
                    x = Math.Max((sbyte)ptr / 127f, -1f);
                    y = Math.Max((sbyte)Unsafe.Add(ref ptr, 1) / 127f, -1f);
                    z = Math.Max((sbyte)Unsafe.Add(ref ptr, 2) / 127f, -1f);
                    return;
                case MeshHelper.VertexFormat.UNorm8:
                    x = ptr / 255f;
                    y = Unsafe.Add(ref ptr, 1) / 255f;
                    z = Unsafe.Add(ref ptr, 2) / 255f;
                    return;
                default:
                    x = 0f; y = 0f; z = 0f;
                    return;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReadVec2LEUnchecked(ref byte vBase, in DirectVertexChannel ch, int vertexIndex, out float x, out float y)
        {
            ref byte ptr = ref Unsafe.Add(ref vBase, ch.BaseOffset + ch.StreamStride * vertexIndex);
            switch (ch.Format)
            {
                case MeshHelper.VertexFormat.Float:
                    x = Unsafe.ReadUnaligned<float>(ref ptr);
                    y = Unsafe.ReadUnaligned<float>(ref Unsafe.Add(ref ptr, 4));
                    return;
                case MeshHelper.VertexFormat.Float16:
                    x = (float)Unsafe.ReadUnaligned<Half>(ref ptr);
                    y = (float)Unsafe.ReadUnaligned<Half>(ref Unsafe.Add(ref ptr, 2));
                    return;
                case MeshHelper.VertexFormat.SNorm16:
                    x = Math.Max(Unsafe.ReadUnaligned<short>(ref ptr) / 32767f, -1f);
                    y = Math.Max(Unsafe.ReadUnaligned<short>(ref Unsafe.Add(ref ptr, 2)) / 32767f, -1f);
                    return;
                case MeshHelper.VertexFormat.UNorm16:
                    x = Unsafe.ReadUnaligned<ushort>(ref ptr) / 65535f;
                    y = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref ptr, 2)) / 65535f;
                    return;
                case MeshHelper.VertexFormat.SNorm8:
                    x = Math.Max((sbyte)ptr / 127f, -1f);
                    y = Math.Max((sbyte)Unsafe.Add(ref ptr, 1) / 127f, -1f);
                    return;
                case MeshHelper.VertexFormat.UNorm8:
                    x = ptr / 255f;
                    y = Unsafe.Add(ref ptr, 1) / 255f;
                    return;
                default:
                    x = 0f; y = 0f;
                    return;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool HasFiniteUv0Direct(
            ReadOnlySpan<byte> src,
            in DirectVertexChannel uv0Ch,
            int vertexIndex,
            bool isBigEndian)
        {
            ReadVec2(src, in uv0Ch, vertexIndex, isBigEndian, out float u, out float v);
            return float.IsFinite(u) && float.IsFinite(v);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReadVec3(
            ReadOnlySpan<byte> src,
            in DirectVertexChannel ch,
            int vertexIndex,
            bool isBigEndian,
            out float x,
            out float y,
            out float z)
        {
            int vOff = ch.BaseOffset + ch.StreamStride * vertexIndex;
            int cs = ch.ComponentByteSize;
            x = ReadComponentSlow(src, vOff, ch.Format, isBigEndian);
            y = ReadComponentSlow(src, vOff + cs, ch.Format, isBigEndian);
            z = ReadComponentSlow(src, vOff + cs * 2, ch.Format, isBigEndian);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReadVec2(
            ReadOnlySpan<byte> src,
            in DirectVertexChannel ch,
            int vertexIndex,
            bool isBigEndian,
            out float x,
            out float y)
        {
            int vOff = ch.BaseOffset + ch.StreamStride * vertexIndex;
            int cs = ch.ComponentByteSize;
            x = ReadComponentSlow(src, vOff, ch.Format, isBigEndian);
            y = ReadComponentSlow(src, vOff + cs, ch.Format, isBigEndian);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float ReadComponentSlow(ReadOnlySpan<byte> src, int off, MeshHelper.VertexFormat format, bool isBigEndian)
        {
            return format switch
            {
                MeshHelper.VertexFormat.Float => isBigEndian
                    ? BinaryPrimitives.ReadSingleBigEndian(src.Slice(off, 4))
                    : BinaryPrimitives.ReadSingleLittleEndian(src.Slice(off, 4)),
                MeshHelper.VertexFormat.Float16 => (float)(isBigEndian
                    ? BinaryPrimitives.ReadHalfBigEndian(src.Slice(off, 2))
                    : BinaryPrimitives.ReadHalfLittleEndian(src.Slice(off, 2))),
                MeshHelper.VertexFormat.UNorm8 => src[off] / 255f,
                MeshHelper.VertexFormat.SNorm8 => Math.Max((sbyte)src[off] / 127f, -1f),
                MeshHelper.VertexFormat.UNorm16 => (isBigEndian
                    ? BinaryPrimitives.ReadUInt16BigEndian(src.Slice(off, 2))
                    : BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(off, 2))) / 65535f,
                MeshHelper.VertexFormat.SNorm16 => Math.Max((isBigEndian
                    ? BinaryPrimitives.ReadInt16BigEndian(src.Slice(off, 2))
                    : BinaryPrimitives.ReadInt16LittleEndian(src.Slice(off, 2))) / 32767f, -1f),
                _ => 0f
            };
        }
    }
}
