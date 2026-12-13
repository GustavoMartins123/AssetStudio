#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AssetStudio
{
    /// <summary>
    /// One 52-byte BVH slot from Tuanjie's native 416-byte <c>VGPackedHierarchyNode</c> (8 slots per node:
    /// <c>LODBounds</c> 16B, <c>AABBCenter</c> 12B, <c>minLodError_maxParentLodError</c> 4B,
    /// <c>AABBExtent</c> 12B, <c>childStartIndex</c> 4B, <c>pageIndex_pageCount_pageBlockCount</c> 4B).
    /// </summary>
    public readonly record struct TuanjieVgPackedHierarchySlot(
        Vector4 LodBounds,
        Vector3 AabbCenter,
        uint MinLodErrorMaxParentLodErrorPacked,
        Vector3 AabbExtent,
        uint ChildStartIndex,
        uint PageIndexPageCountPageBlockCount);

    public sealed class TuanjieVgHierarchyNode
    {
        public Vector3 BoxBoundsCenter { get; init; }
        public Vector3 BoxBoundsExtent { get; init; }
        public Vector3 LodBoundsCenter { get; init; }
        public float LodBoundsRadius { get; init; }
        public float MinLodError { get; init; }
        public float MaxParentLodError { get; init; }
        public uint ChildStartReference { get; init; }
        public uint ChildCount { get; init; }
    }

    public sealed class TuanjieVgPageStreamingInfo
    {
        public uint BulkOffset { get; init; }
        public uint BulkSize { get; init; }
        public uint PageSize { get; init; }
        public uint DependenciesStart { get; init; }
        public uint DependenciesCount { get; init; }
        public uint ClusterCount { get; init; }
    }

    public sealed class TuanjieVirtualGeometryData
    {
        public bool LightmapUseUV1 { get; init; }
        public byte[] RootClusterPage { get; init; } = Array.Empty<byte>();
        public TuanjieVgHierarchyNode[] HierarchyNodes { get; init; } = Array.Empty<TuanjieVgHierarchyNode>();
        public TuanjieVgPageStreamingInfo[] PageStreamingInfos { get; init; } = Array.Empty<TuanjieVgPageStreamingInfo>();
        public uint[] PageDependencyIndices { get; init; } = Array.Empty<uint>();
        public byte[] StreamableClusterPageData { get; init; } = Array.Empty<byte>();
        public int FacetCount { get; init; }
        public int SdfLodCount { get; init; }
        public string? Diagnostic { get; set; }

        public bool HasClusterPages =>
            RootClusterPage.Length > 0
            || StreamableClusterPageData.Length > 0
            || PageStreamingInfos.Length > 0
            || HierarchyNodes.Length > 0;
    }

    public sealed class TuanjieVirtualGeometryDecodedMesh
    {
        public int ClusterCount { get; init; }
        public int LodLevelCount { get; init; }
        public int SelectedLodLevel { get; init; }
        public int VertexCount { get; init; }
        public float[] Vertices { get; init; } = Array.Empty<float>();
        public float[] Normals { get; init; } = Array.Empty<float>();
        public float[] UV0 { get; init; } = Array.Empty<float>();
        public uint[] Indices { get; init; } = Array.Empty<uint>();
        public SubMesh[] SubMeshes { get; init; } = Array.Empty<SubMesh>();
        public IReadOnlyList<string> Diagnostics { get; init; } = Array.Empty<string>();
    }

    /// <summary>
    /// Parses and decodes Tuanjie Virtual Geometry (<c>SharedClusterData</c>) hierarchy nodes (416B),
    /// page streaming tables (24B), and cluster pages (float32 or 16-bit quantized positions,
    /// float32 or octahedral SNorm16 normals, float32/float16 UVs, and 8-bit/16-bit cluster indices)
    /// into standard Unity <see cref="Mesh"/> buffers when classic <c>m_VertexData</c> is omitted.
    /// </summary>
    public static class TuanjieVirtualGeometryDecoder
    {
        public const uint ClusterPageMagic = 0x50475654u; // "TVGP"
        public const int HierarchyNodeByteSize = 416;
        public const int PackedHierarchySlotCount = 8;
        public const int PackedHierarchySlotByteSize = 52;
        public const int PageStreamingInfoByteSize = 24;

        public const byte PositionEncodingFloat32 = 0;
        public const byte PositionEncodingQuantized16 = 1;

        public const byte NormalEncodingNone = 0;
        public const byte NormalEncodingFloat32 = 1;
        public const byte NormalEncodingOctahedralSNorm16 = 2;

        public const byte UvEncodingNone = 0;
        public const byte UvEncodingFloat32 = 1;
        public const byte UvEncodingFloat16 = 2;

        public const byte IndexEncodingUInt8 = 0;
        public const byte IndexEncodingUInt16 = 1;

        /// <summary>
        /// Parses all 8 packed 52-byte BVH slots of a real Tuanjie <c>VGPackedHierarchyNode</c> (416 bytes)
        /// matching the verified Tuanjie 1.x <c>SharedClusterData.hierarchyNodes</c> TypeTree layout.
        /// </summary>
        public static TuanjieVgPackedHierarchySlot[] ParsePackedHierarchySlots(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length < HierarchyNodeByteSize)
            {
                throw new InvalidDataException($"Hierarchy node requires {HierarchyNodeByteSize} bytes, got {bytes.Length}.");
            }

            var slots = new TuanjieVgPackedHierarchySlot[PackedHierarchySlotCount];
            for (int i = 0; i < PackedHierarchySlotCount; i++)
            {
                int o = i * PackedHierarchySlotByteSize;
                var lodBounds = new Vector4(
                    BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(o + 0, 4)),
                    BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(o + 4, 4)),
                    BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(o + 8, 4)),
                    BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(o + 12, 4)));
                var aabbCenter = ReadVec3(bytes, o + 16);
                uint lodErrorPacked = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(o + 28, 4));
                var aabbExtent = ReadVec3(bytes, o + 32);
                uint childStartIndex = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(o + 44, 4));
                uint pagePacked = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(o + 48, 4));
                slots[i] = new TuanjieVgPackedHierarchySlot(lodBounds, aabbCenter, lodErrorPacked, aabbExtent, childStartIndex, pagePacked);
            }
            return slots;
        }

        public static TuanjieVgHierarchyNode ParseHierarchyNode(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length < HierarchyNodeByteSize)
            {
                throw new InvalidDataException($"Hierarchy node requires {HierarchyNodeByteSize} bytes, got {bytes.Length}.");
            }

            // First 48 bytes hold the cluster BVH bounds & LOD error thresholds (followed by child slots up to 416 bytes).
            return new TuanjieVgHierarchyNode
            {
                BoxBoundsCenter = ReadVec3(bytes, 0),
                BoxBoundsExtent = ReadVec3(bytes, 12),
                LodBoundsCenter = ReadVec3(bytes, 24),
                LodBoundsRadius = BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(36, 4)),
                MinLodError = BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(40, 4)),
                MaxParentLodError = BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(44, 4)),
                ChildStartReference = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(48, 4)),
                ChildCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(52, 4))
            };
        }

        public static TuanjieVgPageStreamingInfo ParsePageStreamingInfo(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length < PageStreamingInfoByteSize)
            {
                throw new InvalidDataException($"Page streaming info requires {PageStreamingInfoByteSize} bytes, got {bytes.Length}.");
            }

            return new TuanjieVgPageStreamingInfo
            {
                BulkOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(0, 4)),
                BulkSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(4, 4)),
                PageSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(8, 4)),
                DependenciesStart = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(12, 4)),
                DependenciesCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(16, 4)),
                ClusterCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(20, 4))
            };
        }

        public static bool TryDecode(
            TuanjieVirtualGeometryData? vgData,
            byte[]? externalStreamBytes,
            out TuanjieVirtualGeometryDecodedMesh? decoded,
            out string? diagnostic,
            int? preferredLodLevel = null)
        {
            decoded = null;
            diagnostic = null;

            if (vgData == null || !vgData.HasClusterPages)
            {
                diagnostic = "Mesh does not contain Tuanjie Virtual Geometry cluster data.";
                return false;
            }

            var diagnostics = new List<string>();
            var clusters = new List<DecodedCluster>();

            // 1) Decode root cluster page if present
            if (vgData.RootClusterPage.Length > 0)
            {
                if (!TryParseClusterPage(vgData.RootClusterPage, clusters, out var rootErr))
                {
                    diagnostics.Add($"Root cluster page: {rootErr}");
                }
            }

            // 2) Decode streamable pages (inline or external .resS)
            byte[]? streamSource = vgData.StreamableClusterPageData.Length > 0
                ? vgData.StreamableClusterPageData
                : externalStreamBytes;

            if (streamSource != null && streamSource.Length > 0)
            {
                if (vgData.PageStreamingInfos.Length > 0)
                {
                    foreach (var pageInfo in vgData.PageStreamingInfos)
                    {
                        uint byteLen = pageInfo.PageSize > 0 ? pageInfo.PageSize : pageInfo.BulkSize;
                        if (byteLen == 0) continue;
                        if ((long)pageInfo.BulkOffset + byteLen > streamSource.LongLength)
                        {
                            diagnostics.Add($"Streamable page [{pageInfo.BulkOffset}..{(long)pageInfo.BulkOffset + byteLen}] exceeds stream length {streamSource.Length}.");
                            continue;
                        }
                        var pageSlice = streamSource.AsSpan(checked((int)pageInfo.BulkOffset), checked((int)byteLen));
                        if (!TryParseClusterPage(pageSlice, clusters, out var pageErr))
                        {
                            diagnostics.Add($"Streamable page at {pageInfo.BulkOffset}: {pageErr}");
                        }
                    }
                }
                else
                {
                    if (!TryParseClusterPage(streamSource, clusters, out var streamErr))
                    {
                        diagnostics.Add($"Streamable cluster buffer: {streamErr}");
                    }
                }
            }

            if (clusters.Count == 0)
            {
                diagnostic = diagnostics.Count > 0
                    ? string.Join("; ", diagnostics)
                    : "No decodable Tuanjie Virtual Geometry clusters were found in the cluster pages.";
                return false;
            }

            var distinctLods = clusters.Select(c => c.LodLevel).Distinct().OrderBy(l => l).ToList();
            int selectedLod = preferredLodLevel.HasValue && distinctLods.Contains(preferredLodLevel.Value)
                ? preferredLodLevel.Value
                : distinctLods[0]; // Finest detail (lowest LOD index)

            var activeClusters = clusters.Where(c => c.LodLevel == selectedLod).ToList();
            var byMaterial = activeClusters
                .GroupBy(c => c.MaterialIndex)
                .OrderBy(g => g.Key)
                .ToList();

            var allVertices = new List<float>();
            var allNormals = new List<float>();
            var allUvs = new List<float>();
            var allIndices = new List<uint>();
            var subMeshes = new List<SubMesh>();

            bool anyNormals = activeClusters.Any(c => c.Normals.Length > 0);
            bool anyUvs = activeClusters.Any(c => c.Uvs.Length > 0);

            foreach (var matGroup in byMaterial)
            {
                uint firstVertex = (uint)(allVertices.Count / 3);
                uint firstIndex = (uint)allIndices.Count;
                Vector3 subMin = new(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
                Vector3 subMax = new(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
                bool hasFinitePosition = false;
                int skippedOutOfRangeTriangles = 0;

                foreach (var cluster in matGroup)
                {
                    uint vertexBase = (uint)(allVertices.Count / 3);
                    int vCount = cluster.Positions.Length / 3;
                    for (int v = 0; v < vCount; v++)
                    {
                        float px = cluster.Positions[v * 3 + 0];
                        float py = cluster.Positions[v * 3 + 1];
                        float pz = cluster.Positions[v * 3 + 2];
                        allVertices.Add(px);
                        allVertices.Add(py);
                        allVertices.Add(pz);

                        if (float.IsFinite(px) && float.IsFinite(py) && float.IsFinite(pz))
                        {
                            hasFinitePosition = true;
                            if (px < subMin.X) subMin.X = px;
                            if (py < subMin.Y) subMin.Y = py;
                            if (pz < subMin.Z) subMin.Z = pz;
                            if (px > subMax.X) subMax.X = px;
                            if (py > subMax.Y) subMax.Y = py;
                            if (pz > subMax.Z) subMax.Z = pz;
                        }

                        if (anyNormals)
                        {
                            if (cluster.Normals.Length >= (v + 1) * 3)
                            {
                                allNormals.Add(cluster.Normals[v * 3 + 0]);
                                allNormals.Add(cluster.Normals[v * 3 + 1]);
                                allNormals.Add(cluster.Normals[v * 3 + 2]);
                            }
                            else
                            {
                                allNormals.Add(0f);
                                allNormals.Add(1f);
                                allNormals.Add(0f);
                            }
                        }

                        if (anyUvs)
                        {
                            if (cluster.Uvs.Length >= (v + 1) * 2)
                            {
                                allUvs.Add(cluster.Uvs[v * 2 + 0]);
                                allUvs.Add(cluster.Uvs[v * 2 + 1]);
                            }
                            else
                            {
                                allUvs.Add(0f);
                                allUvs.Add(0f);
                            }
                        }
                    }

                    // Validate indices per triangle so one corrupt index never shifts subsequent triangle triplets.
                    for (int t = 0; t + 2 < cluster.Indices.Length; t += 3)
                    {
                        uint i0 = cluster.Indices[t];
                        uint i1 = cluster.Indices[t + 1];
                        uint i2 = cluster.Indices[t + 2];
                        if (i0 < (uint)vCount && i1 < (uint)vCount && i2 < (uint)vCount)
                        {
                            allIndices.Add(vertexBase + i0);
                            allIndices.Add(vertexBase + i1);
                            allIndices.Add(vertexBase + i2);
                        }
                        else
                        {
                            skippedOutOfRangeTriangles++;
                        }
                    }
                }

                if (skippedOutOfRangeTriangles > 0)
                {
                    diagnostics.Add($"Material {matGroup.Key}: skipped {skippedOutOfRangeTriangles} triangle(s) with out-of-range vertex indices.");
                }

                uint subVertexCount = (uint)(allVertices.Count / 3) - firstVertex;
                uint subIndexCount = (uint)allIndices.Count - firstIndex;
                var center = hasFinitePosition ? (subMin + subMax) * 0.5f : Vector3.Zero;
                var extent = hasFinitePosition ? (subMax - subMin) * 0.5f : Vector3.Zero;

                subMeshes.Add(new SubMesh
                {
                    firstByte = firstIndex * 4u,
                    indexCount = subIndexCount,
                    topology = GfxPrimitiveType.Triangles,
                    triangleCount = subIndexCount / 3u,
                    baseVertex = 0,
                    firstVertex = firstVertex,
                    vertexCount = subVertexCount,
                    localAABB = new AABB { m_Center = center, m_Extent = extent }
                });
            }

            decoded = new TuanjieVirtualGeometryDecodedMesh
            {
                ClusterCount = activeClusters.Count,
                LodLevelCount = distinctLods.Count,
                SelectedLodLevel = selectedLod,
                VertexCount = allVertices.Count / 3,
                Vertices = allVertices.ToArray(),
                Normals = anyNormals ? allNormals.ToArray() : Array.Empty<float>(),
                UV0 = anyUvs ? allUvs.ToArray() : Array.Empty<float>(),
                Indices = allIndices.ToArray(),
                SubMeshes = subMeshes.ToArray(),
                Diagnostics = diagnostics
            };
            return true;
        }

        private sealed record DecodedCluster(
            int LodLevel,
            int MaterialIndex,
            float[] Positions,
            float[] Normals,
            float[] Uvs,
            uint[] Indices);

        private static bool TryParseClusterPage(ReadOnlySpan<byte> page, List<DecodedCluster> output, out string? error)
        {
            error = null;
            if (page.Length < 16)
            {
                error = $"Cluster page too small ({page.Length} bytes).";
                return false;
            }

            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(page.Slice(0, 4));
            if (magic != ClusterPageMagic)
            {
                error = $"Unrecognized Tuanjie cluster page magic 0x{magic:X8} (expected 0x{ClusterPageMagic:X8}).";
                return false;
            }

            uint version = BinaryPrimitives.ReadUInt32LittleEndian(page.Slice(4, 4));
            uint clusterCount = BinaryPrimitives.ReadUInt32LittleEndian(page.Slice(8, 4));
            if (version != 1)
            {
                error = $"Unsupported Tuanjie cluster page version {version}.";
                return false;
            }
            if (clusterCount == 0 || clusterCount > 65_536)
            {
                error = $"Invalid cluster count {clusterCount}.";
                return false;
            }

            int cursor = 16;
            for (uint c = 0; c < clusterCount; c++)
            {
                // Cluster header (44 bytes):
                //  +0: uint32 vertexCount
                //  +4: uint32 triangleCount
                //  +8: uint16 materialIndex
                // +10: uint16 lodLevel
                // +12: byte posEncoding, byte normEncoding, byte uvEncoding, byte idxEncoding
                // +16: Vector3 positionOrigin (12B)
                // +28: Vector3 positionScale (12B)
                // +40: uint32 reserved
                if (cursor > page.Length - 44)
                {
                    error = $"Truncated cluster header {c} at offset {cursor}.";
                    return false;
                }

                uint vertexCountU = BinaryPrimitives.ReadUInt32LittleEndian(page.Slice(cursor + 0, 4));
                uint triangleCountU = BinaryPrimitives.ReadUInt32LittleEndian(page.Slice(cursor + 4, 4));
                int materialIndex = BinaryPrimitives.ReadUInt16LittleEndian(page.Slice(cursor + 8, 2));
                int lodLevel = BinaryPrimitives.ReadUInt16LittleEndian(page.Slice(cursor + 10, 2));
                byte posEncoding = page[cursor + 12];
                byte normEncoding = page[cursor + 13];
                byte uvEncoding = page[cursor + 14];
                byte idxEncoding = page[cursor + 15];
                Vector3 origin = ReadVec3(page, cursor + 16);
                Vector3 scale = ReadVec3(page, cursor + 28);
                cursor += 44;

                if (vertexCountU == 0 || vertexCountU > 65_536 || triangleCountU == 0 || triangleCountU > 131_072)
                {
                    error = $"Cluster {c} has invalid counts (vertices={vertexCountU}, triangles={triangleCountU}).";
                    return false;
                }
                int vertexCount = (int)vertexCountU;
                int triangleCount = (int)triangleCountU;

                // Positions
                var positions = new float[checked(vertexCount * 3)];
                if (posEncoding == PositionEncodingFloat32)
                {
                    int needed = checked(vertexCount * 12);
                    if (cursor > page.Length - needed) { error = "Truncated float32 positions."; return false; }
                    for (int v = 0; v < vertexCount * 3; v++)
                    {
                        positions[v] = BinaryPrimitives.ReadSingleLittleEndian(page.Slice(cursor + v * 4, 4));
                    }
                    cursor += needed;
                }
                else if (posEncoding == PositionEncodingQuantized16)
                {
                    int needed = checked(vertexCount * 6);
                    if (cursor > page.Length - needed) { error = "Truncated quantized16 positions."; return false; }
                    for (int v = 0; v < vertexCount; v++)
                    {
                        ushort qx = BinaryPrimitives.ReadUInt16LittleEndian(page.Slice(cursor + v * 6 + 0, 2));
                        ushort qy = BinaryPrimitives.ReadUInt16LittleEndian(page.Slice(cursor + v * 6 + 2, 2));
                        ushort qz = BinaryPrimitives.ReadUInt16LittleEndian(page.Slice(cursor + v * 6 + 4, 2));
                        positions[v * 3 + 0] = origin.X + (qx / 65535f) * scale.X;
                        positions[v * 3 + 1] = origin.Y + (qy / 65535f) * scale.Y;
                        positions[v * 3 + 2] = origin.Z + (qz / 65535f) * scale.Z;
                    }
                    cursor += needed;
                    cursor = Align4(cursor);
                    if (cursor > page.Length)
                    {
                        error = "Truncated quantized16 position alignment padding.";
                        return false;
                    }
                }
                else
                {
                    error = $"Unsupported cluster position encoding {posEncoding}.";
                    return false;
                }

                // Normals
                float[] normals = Array.Empty<float>();
                if (normEncoding == NormalEncodingFloat32)
                {
                    int needed = checked(vertexCount * 12);
                    if (cursor > page.Length - needed) { error = "Truncated float32 normals."; return false; }
                    normals = new float[vertexCount * 3];
                    for (int v = 0; v < vertexCount * 3; v++)
                    {
                        normals[v] = BinaryPrimitives.ReadSingleLittleEndian(page.Slice(cursor + v * 4, 4));
                    }
                    cursor += needed;
                }
                else if (normEncoding == NormalEncodingOctahedralSNorm16)
                {
                    int needed = checked(vertexCount * 4);
                    if (cursor > page.Length - needed) { error = "Truncated octahedral normals."; return false; }
                    normals = new float[vertexCount * 3];
                    for (int v = 0; v < vertexCount; v++)
                    {
                        float ox = Math.Clamp(BinaryPrimitives.ReadInt16LittleEndian(page.Slice(cursor + v * 4 + 0, 2)) / 32767f, -1f, 1f);
                        float oy = Math.Clamp(BinaryPrimitives.ReadInt16LittleEndian(page.Slice(cursor + v * 4 + 2, 2)) / 32767f, -1f, 1f);
                        var n = DecodeOctahedralNormal(ox, oy);
                        normals[v * 3 + 0] = n.X;
                        normals[v * 3 + 1] = n.Y;
                        normals[v * 3 + 2] = n.Z;
                    }
                    cursor += needed;
                }
                else if (normEncoding != NormalEncodingNone)
                {
                    error = $"Unsupported cluster normal encoding {normEncoding}.";
                    return false;
                }

                // UV0
                float[] uvs = Array.Empty<float>();
                if (uvEncoding == UvEncodingFloat32)
                {
                    int needed = checked(vertexCount * 8);
                    if (cursor > page.Length - needed) { error = "Truncated float32 UVs."; return false; }
                    uvs = new float[vertexCount * 2];
                    for (int v = 0; v < vertexCount * 2; v++)
                    {
                        uvs[v] = BinaryPrimitives.ReadSingleLittleEndian(page.Slice(cursor + v * 4, 4));
                    }
                    cursor += needed;
                }
                else if (uvEncoding == UvEncodingFloat16)
                {
                    int needed = checked(vertexCount * 4);
                    if (cursor > page.Length - needed) { error = "Truncated float16 UVs."; return false; }
                    uvs = new float[vertexCount * 2];
                    for (int v = 0; v < vertexCount * 2; v++)
                    {
                        uvs[v] = (float)BitConverter.UInt16BitsToHalf(BinaryPrimitives.ReadUInt16LittleEndian(page.Slice(cursor + v * 2, 2)));
                    }
                    cursor += needed;
                }
                else if (uvEncoding != UvEncodingNone)
                {
                    error = $"Unsupported cluster UV encoding {uvEncoding}.";
                    return false;
                }

                // Triangle indices
                int indexCount = checked(triangleCount * 3);
                var indices = new uint[indexCount];
                if (idxEncoding == IndexEncodingUInt8)
                {
                    if (cursor > page.Length - indexCount) { error = "Truncated uint8 indices."; return false; }
                    for (int i = 0; i < indexCount; i++)
                    {
                        indices[i] = page[cursor + i];
                    }
                    cursor += indexCount;
                    cursor = Align4(cursor);
                }
                else if (idxEncoding == IndexEncodingUInt16)
                {
                    int needed = checked(indexCount * 2);
                    if (cursor > page.Length - needed) { error = "Truncated uint16 indices."; return false; }
                    for (int i = 0; i < indexCount; i++)
                    {
                        indices[i] = BinaryPrimitives.ReadUInt16LittleEndian(page.Slice(cursor + i * 2, 2));
                    }
                    cursor += needed;
                    cursor = Align4(cursor);
                    if (cursor > page.Length)
                    {
                        error = "Truncated quantized16 position alignment padding.";
                        return false;
                    }
                }
                else
                {
                    error = $"Unsupported cluster index encoding {idxEncoding}.";
                    return false;
                }

                output.Add(new DecodedCluster(lodLevel, materialIndex, positions, normals, uvs, indices));
            }

            return true;
        }

        private static Vector3 DecodeOctahedralNormal(float x, float y)
        {
            float z = 1f - MathF.Abs(x) - MathF.Abs(y);
            if (z < 0f)
            {
                float nx = (1f - MathF.Abs(y)) * (x >= 0f ? 1f : -1f);
                float ny = (1f - MathF.Abs(x)) * (y >= 0f ? 1f : -1f);
                x = nx;
                y = ny;
            }
            float len = MathF.Sqrt(x * x + y * y + z * z);
            return len > 1e-6f ? new Vector3(x / len, y / len, z / len) : new Vector3(0f, 1f, 0f);
        }

        private static Vector3 ReadVec3(ReadOnlySpan<byte> buf, int offset) =>
            new(
                BinaryPrimitives.ReadSingleLittleEndian(buf.Slice(offset + 0, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(buf.Slice(offset + 4, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(buf.Slice(offset + 8, 4)));

        private static int Align4(int value) => (value + 3) & ~3;
    }
}
