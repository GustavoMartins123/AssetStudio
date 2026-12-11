using SkiaSharp;
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AssetStudio
{
    public sealed partial class GltfExporter
    {
        // ------------------------------------------------------------------
        // Internal Model Types & Binary Buffer Builder
        // ------------------------------------------------------------------

        private void EnsureVertexColorAccessorsForGeometry(
            ImportedMesh mesh,
            ImportedFlatMeshData? flatData,
            int vertexCount,
            List<(List<int>? Indices, ReadOnlyMemory<int> FlatIndices, int MaxIndex, int? MaterialIndex)> primitivePayloads,
            SharedGeometryEntry cachedGeometry)
        {
            bool needsOpaque = false;
            bool needsBlend = false;
            for (int p = 0; p < primitivePayloads.Count; p++)
            {
                var matIdx = primitivePayloads[p].MaterialIndex;
                bool isBlend = matIdx.HasValue
                    && matIdx.Value >= 0
                    && matIdx.Value < _materials.Count
                    && string.Equals(_materials[matIdx.Value].AlphaMode, "BLEND", StringComparison.Ordinal);
                if (isBlend) needsBlend = true;
                else needsOpaque = true;
            }

            if (flatData != null && flatData.Colors != null)
            {
                if (needsOpaque && !cachedGeometry.OpaqueVertexColorAccessor.HasValue)
                {
                    cachedGeometry.OpaqueVertexColorAccessor = _buffer.AddColorsAccessorFromFlat(flatData.Colors, vertexCount, forceOpaqueAlpha: true, target: TargetArrayBuffer);
                }

                if (needsBlend && !cachedGeometry.BlendVertexColorAccessor.HasValue)
                {
                    cachedGeometry.BlendVertexColorAccessor = _buffer.AddColorsAccessorFromFlat(flatData.Colors, vertexCount, forceOpaqueAlpha: false, target: TargetArrayBuffer);
                }
                return;
            }

            if (needsOpaque && !cachedGeometry.OpaqueVertexColorAccessor.HasValue)
            {
                var opaqueColors = new System.Numerics.Vector4[vertexCount];
                for (int i = 0; i < vertexCount; i++)
                {
                    var c = mesh.VertexList[i].Color;
                    opaqueColors[i] = new System.Numerics.Vector4(
                        Clamp01(SanitizeFloat(c.R, 1f)),
                        Clamp01(SanitizeFloat(c.G, 1f)),
                        Clamp01(SanitizeFloat(c.B, 1f)),
                        1f);
                }
                cachedGeometry.OpaqueVertexColorAccessor = _buffer.AddVec4Accessor(opaqueColors, target: TargetArrayBuffer);
            }

            if (needsBlend && !cachedGeometry.BlendVertexColorAccessor.HasValue)
            {
                var blendColors = new System.Numerics.Vector4[vertexCount];
                for (int i = 0; i < vertexCount; i++)
                {
                    var c = mesh.VertexList[i].Color;
                    blendColors[i] = new System.Numerics.Vector4(
                        Clamp01(SanitizeFloat(c.R, 1f)),
                        Clamp01(SanitizeFloat(c.G, 1f)),
                        Clamp01(SanitizeFloat(c.B, 1f)),
                        Clamp01(SanitizeFloat(c.A, 1f)));
                }
                cachedGeometry.BlendVertexColorAccessor = _buffer.AddVec4Accessor(blendColors, target: TargetArrayBuffer);
            }
        }

        private string ComputeAssetGeometryCacheKeyFromCounts(
            string geometryKey,
            int vertexCount,
            ReadOnlySpan<int> primitiveIndexCounts)
        {
            var exportColors = _exportVertexColors || ExportVertexColors;
            var sb = new StringBuilder(geometryKey.Length + 48);
            sb.Append("asset:");
            sb.Append(geometryKey);
            sb.Append("|v:");
            sb.Append(vertexCount);
            sb.Append("|vc:");
            sb.Append(exportColors ? '1' : '0');
            sb.Append("|p:");
            for (int p = 0; p < primitiveIndexCounts.Length; p++)
            {
                if (p > 0) sb.Append(',');
                sb.Append(primitiveIndexCounts[p]);
            }
            return sb.ToString();
        }

        private static string BuildMeshInstanceCacheKeyFromMaterials(
            string geometryKey,
            ReadOnlySpan<int> materialIndicesOrNegOne)
        {
            var sb = new StringBuilder(geometryKey.Length + materialIndicesOrNegOne.Length * 6 + 8);
            sb.Append(geometryKey);
            sb.Append("|m:");
            for (int p = 0; p < materialIndicesOrNegOne.Length; p++)
            {
                if (p > 0) sb.Append(',');
                int matIdx = materialIndicesOrNegOne[p];
                if (matIdx >= 0)
                {
                    sb.Append(matIdx.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    sb.Append('-');
                }
            }
            return sb.ToString();
        }

        private string ComputeGeometryCacheKey(
            ImportedMesh mesh,
            ImportedFlatMeshData? flatData,
            List<(List<int>? Indices, ReadOnlyMemory<int> FlatIndices, int MaxIndex, int? MaterialIndex)> primitivePayloads)
        {
            var exportColors = _exportVertexColors || ExportVertexColors;
            int vertexCount = flatData != null ? flatData.VertexCount : mesh.VertexList.Count;
            if (!string.IsNullOrWhiteSpace(mesh.GeometryKey))
            {
                var sb = new StringBuilder(mesh.GeometryKey.Length + 48);
                sb.Append("asset:");
                sb.Append(mesh.GeometryKey);
                sb.Append("|v:");
                sb.Append(vertexCount);
                sb.Append("|vc:");
                sb.Append(exportColors ? '1' : '0');
                sb.Append("|p:");
                for (int p = 0; p < primitivePayloads.Count; p++)
                {
                    if (p > 0) sb.Append(',');
                    var payload = primitivePayloads[p];
                    sb.Append(payload.Indices != null ? payload.Indices.Count : payload.FlatIndices.Length);
                }
                return sb.ToString();
            }

            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            void AppendInt(int value)
            {
                Span<byte> buf = stackalloc byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(buf, value);
                hasher.AppendData(buf);
            }

            void AppendFloat(float value)
            {
                Span<byte> buf = stackalloc byte[4];
                float clean = SanitizeFloat(value);
                BinaryPrimitives.WriteInt32LittleEndian(buf, BitConverter.SingleToInt32Bits(clean));
                hasher.AppendData(buf);
            }

            AppendInt(vertexCount);
            AppendInt((mesh.hasNormal ? 1 : 0) | (mesh.hasTangent ? 2 : 0) | (mesh.hasColor && exportColors ? 4 : 0));
            AppendInt(mesh.hasUV?.Length ?? 0);
            if (mesh.hasUV != null)
            {
                for (int u = 0; u < mesh.hasUV.Length; u++)
                {
                    AppendInt(mesh.hasUV[u] ? 1 : 0);
                }
            }

            if (flatData != null)
            {
                var pos = flatData.Positions;
                var norms = flatData.Normals;
                var tans = flatData.Tangents;
                var cols = flatData.Colors;
                var uvs = flatData.Uvs;
                for (int i = 0; i < vertexCount; i++)
                {
                    int i3 = i * 3;
                    int i4 = i * 4;
                    int i2 = i * 2;
                    AppendFloat(pos[i3]);
                    AppendFloat(pos[i3 + 1]);
                    AppendFloat(pos[i3 + 2]);
                    if (mesh.hasNormal && norms != null)
                    {
                        AppendFloat(norms[i3]);
                        AppendFloat(norms[i3 + 1]);
                        AppendFloat(norms[i3 + 2]);
                    }
                    else if (mesh.hasNormal)
                    {
                        AppendFloat(0f); AppendFloat(0f); AppendFloat(0f);
                    }
                    if (mesh.hasTangent && tans != null)
                    {
                        AppendFloat(tans[i4]);
                        AppendFloat(tans[i4 + 1]);
                        AppendFloat(tans[i4 + 2]);
                        AppendFloat(tans[i4 + 3]);
                    }
                    else if (mesh.hasTangent)
                    {
                        AppendFloat(0f); AppendFloat(0f); AppendFloat(0f); AppendFloat(0f);
                    }
                    if (mesh.hasUV != null && uvs != null)
                    {
                        for (int u = 0; u < mesh.hasUV.Length && u < uvs.Length; u++)
                        {
                            var uvArr = uvs[u];
                            if (mesh.hasUV[u] && uvArr != null && i2 + 1 < uvArr.Length)
                            {
                                AppendFloat(uvArr[i2]);
                                AppendFloat(uvArr[i2 + 1]);
                            }
                        }
                    }
                    if (exportColors && mesh.hasColor && cols != null)
                    {
                        AppendFloat(cols[i4]);
                        AppendFloat(cols[i4 + 1]);
                        AppendFloat(cols[i4 + 2]);
                        AppendFloat(cols[i4 + 3]);
                    }
                    else if (exportColors && mesh.hasColor)
                    {
                        AppendFloat(0f); AppendFloat(0f); AppendFloat(0f); AppendFloat(0f);
                    }
                }
            }
            else
            {
                for (int i = 0; i < vertexCount; i++)
                {
                    var v = mesh.VertexList[i];
                    AppendFloat(v.Vertex.X);
                    AppendFloat(v.Vertex.Y);
                    AppendFloat(v.Vertex.Z);
                    if (mesh.hasNormal)
                    {
                        AppendFloat(v.Normal.X);
                        AppendFloat(v.Normal.Y);
                        AppendFloat(v.Normal.Z);
                    }
                    if (mesh.hasTangent)
                    {
                        AppendFloat(v.Tangent.X);
                        AppendFloat(v.Tangent.Y);
                        AppendFloat(v.Tangent.Z);
                        AppendFloat(v.Tangent.W);
                    }
                    if (mesh.hasUV != null && v.UV != null)
                    {
                        for (int u = 0; u < mesh.hasUV.Length; u++)
                        {
                            if (mesh.hasUV[u] && u < v.UV.Length && v.UV[u] != null && v.UV[u].Length > 0)
                            {
                                AppendFloat(v.UV[u][0]);
                                AppendFloat(v.UV[u].Length > 1 ? v.UV[u][1] : 0f);
                            }
                        }
                    }
                    if (exportColors && mesh.hasColor)
                    {
                        AppendFloat(v.Color.R);
                        AppendFloat(v.Color.G);
                        AppendFloat(v.Color.B);
                        AppendFloat(v.Color.A);
                    }
                }
            }

            AppendInt(primitivePayloads.Count);
            for (int p = 0; p < primitivePayloads.Count; p++)
            {
                var payload = primitivePayloads[p];
                if (payload.Indices != null)
                {
                    var idxList = payload.Indices;
                    AppendInt(idxList.Count);
                    for (int k = 0; k < idxList.Count; k++)
                    {
                        AppendInt(idxList[k]);
                    }
                }
                else
                {
                    var span = payload.FlatIndices.Span;
                    AppendInt(span.Length);
                    for (int k = 0; k < span.Length; k++)
                    {
                        AppendInt(span[k]);
                    }
                }
            }

            return "hash:" + Convert.ToHexString(hasher.GetHashAndReset());
        }

        private static string BuildMeshInstanceCacheKey(
            string geometryKey,
            List<(List<int>? Indices, ReadOnlyMemory<int> FlatIndices, int MaxIndex, int? MaterialIndex)> primitivePayloads)
        {
            var sb = new StringBuilder(geometryKey.Length + primitivePayloads.Count * 6 + 8);
            sb.Append(geometryKey);
            sb.Append("|m:");
            for (int p = 0; p < primitivePayloads.Count; p++)
            {
                if (p > 0) sb.Append(',');
                var matIdx = primitivePayloads[p].MaterialIndex;
                sb.Append(matIdx.HasValue
                    ? matIdx.Value.ToString(CultureInfo.InvariantCulture)
                    : "-");
            }
            return sb.ToString();
        }

        private sealed class SharedGeometryEntry
        {
            public required Dictionary<string, int> SharedAttributes { get; init; }
            public int? OpaqueVertexColorAccessor { get; set; }
            public int? BlendVertexColorAccessor { get; set; }
            public required List<int> PrimitiveIndicesAccessors { get; init; }
        }

        private sealed class GltfNode
        {
            public string Name = string.Empty;
            public int? Mesh;
            public int? Skin;
            public int? Camera;
            public int? Light;
            public System.Numerics.Vector3? Translation;
            public System.Numerics.Quaternion? Rotation;
            public System.Numerics.Vector3? Scale;
            public List<int> Children = new List<int>();
            public ImportedFrameExtras? Extras;
            public bool IsInitiallyHidden;
            public string? HiddenReason;
        }

        private sealed class GltfCamera
        {
            public string Name = string.Empty;
            public bool IsOrthographic;
            public float? AspectRatio;
            public float YFovRadians;
            public float XMag;
            public float YMag;
            public float ZNear;
            public float ZFar;
        }

        private sealed class GltfLight
        {
            public string Name = string.Empty;
            public string Type = "point";
            public float[] Color = { 1f, 1f, 1f };
            public float Intensity = 1f;
            public float? Range;
            public float InnerConeAngleRadians;
            public float OuterConeAngleRadians;
            public string? UnityOriginalType;
        }

        private sealed class GltfMesh
        {
            public string Name = string.Empty;
            public List<GltfPrimitive> Primitives = new List<GltfPrimitive>();
            public float[]? Weights;
            public List<string>? TargetNames;
        }

        private sealed class GltfPrimitive
        {
            public Dictionary<string, int> Attributes = new Dictionary<string, int>(StringComparer.Ordinal);
            public int Indices;
            public int? Material;
            public List<Dictionary<string, int>>? Targets;
        }

        private readonly struct SkinSkeletonGroup
        {
            public int SkeletonNode { get; }
            public int ArmatureNode { get; }

            public SkinSkeletonGroup(int skeletonNode, int armatureNode)
            {
                SkeletonNode = skeletonNode;
                ArmatureNode = armatureNode;
            }
        }

        private sealed class GltfSkin
        {
            public string Name = string.Empty;
            public int InverseBindMatrices;
            public int? Skeleton;
            public List<int> Joints = new List<int>();
        }

        private sealed class GltfMaterial
        {
            public string Name = string.Empty;
            public float[] BaseColorFactor = { 0.8f, 0.8f, 0.8f, 1f };
            public GltfTextureInfo? BaseColorTexture;
            public float MetallicFactor;
            public float RoughnessFactor = 0.6f;
            public GltfTextureInfo? MetallicRoughnessTexture;
            public GltfTextureInfo? NormalTexture;
            public float? NormalScale;
            public GltfTextureInfo? OcclusionTexture;
            public float? OcclusionStrength;
            public GltfTextureInfo? EmissiveTexture;
            public float[]? EmissiveFactor;
            public string? AlphaMode;
            public float? AlphaCutoff;
            public bool DoubleSided;
            public float? TransmissionFactor;
            public float? Ior;
            public bool IsUnlit;
            public ImportedUnityShaderMetadata? UnityShaderMetadata;
        }

        private sealed class GltfTextureInfo
        {
            public int Index;
            public float[]? Offset;
            public float[]? Scale;
        }

        private sealed class GltfTexture
        {
            public string Name = string.Empty;
            public int Sampler;
            public int Source;
        }

        private sealed class GltfImage
        {
            public string Name = string.Empty;
            public string MimeType = string.Empty;
            public int? BufferView;
            public string? Uri;
        }

        private sealed class GltfAnimation
        {
            public string Name = string.Empty;
            public List<GltfAnimationChannel> Channels = new List<GltfAnimationChannel>();
            public List<GltfAnimationSampler> Samplers = new List<GltfAnimationSampler>();
        }

        private sealed class GltfAnimationChannel
        {
            public int Sampler;
            public int TargetNode;
            public string TargetPath = string.Empty;
        }

        private sealed class GltfAnimationSampler
        {
            public int Input;
            public int Output;
            public string Interpolation = "LINEAR";
        }

        private sealed class GltfBufferView
        {
            public long ByteOffset;
            public long ByteLength;
            public int? Target;
        }

        private sealed class GltfAccessor
        {
            public int BufferView;
            public int ComponentType;
            public int Count;
            public string Type = string.Empty;
            public float[]? Min;
            public float[]? Max;
        }

        private sealed class MorphMeshTargetInfo
        {
            public int MeshNodeIndex { get; }
            public int TargetCount => _targetNames.Count;
            private readonly List<string> _targetNames;
            private readonly List<float> _fullWeights;
            private readonly Dictionary<string, int> _indexByName;

            public MorphMeshTargetInfo(int meshNodeIndex, List<string> targetNames, List<float> fullWeights)
            {
                MeshNodeIndex = meshNodeIndex;
                _targetNames = targetNames;
                _fullWeights = fullWeights;
                _indexByName = new Dictionary<string, int>(targetNames.Count, StringComparer.Ordinal);
                for (int i = 0; i < targetNames.Count; i++)
                {
                    if (!_indexByName.ContainsKey(targetNames[i]))
                    {
                        _indexByName[targetNames[i]] = i;
                    }
                }
            }

            public bool TryFindTarget(string cleanName, string rawName, out int targetIndex, out float fullWeight)
            {
                if (_indexByName.TryGetValue(cleanName, out targetIndex) || _indexByName.TryGetValue(rawName, out targetIndex))
                {
                    fullWeight = _fullWeights[targetIndex];
                    return true;
                }

                for (int i = 0; i < _targetNames.Count; i++)
                {
                    if (string.Equals(_targetNames[i], cleanName, StringComparison.OrdinalIgnoreCase))
                    {
                        targetIndex = i;
                        fullWeight = _fullWeights[i];
                        return true;
                    }
                }

                targetIndex = -1;
                fullWeight = 100f;
                return false;
            }
        }

        private sealed class BufferBuilder : IDisposable
        {
            private const int StreamBufferSize = 65536;
            private const int PackChunkBytes = 65536;

            private Stream? _stream;
            public string? TempFilePath { get; private set; }
            public bool IsDiskBacked => _stream is FileStream;
            public long ByteLength => _stream?.Length ?? 0;
            public List<GltfBufferView> BufferViews { get; } = new List<GltfBufferView>();
            public List<GltfAccessor> Accessors { get; } = new List<GltfAccessor>();

            private Stream EnsureStream()
            {
                return _stream ??= new MemoryStream(65536);
            }

            public void BeginDiskBackedSession(string? tempDirectory = null)
            {
                DisposeStream();
                BufferViews.Clear();
                Accessors.Clear();

                string dir = !string.IsNullOrWhiteSpace(tempDirectory) ? tempDirectory : Path.GetTempPath();
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, $"as_gltf_bin_{Guid.NewGuid():N}.tmp");
                TempFilePath = path;
                _stream = new FileStream(
                    path,
                    FileMode.CreateNew,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    StreamBufferSize,
                    FileOptions.DeleteOnClose);
            }

            public void Reset()
            {
                DisposeStream();
                BufferViews.Clear();
                Accessors.Clear();
            }

            public void Dispose()
            {
                DisposeStream();
            }

            private void DisposeStream()
            {
                var s = _stream;
                _stream = null;
                string? path = TempFilePath;
                TempFilePath = null;

                if (s != null)
                {
                    try
                    {
                        s.Dispose();
                    }
                    catch
                    {
                    }
                }

                if (!string.IsNullOrEmpty(path))
                {
                    try
                    {
                        if (File.Exists(path))
                        {
                            File.Delete(path);
                        }
                    }
                    catch
                    {
                    }
                }
            }

            public void CopyTo(Stream destination)
            {
                ArgumentNullException.ThrowIfNull(destination);
                if (_stream == null || _stream.Length == 0)
                {
                    return;
                }

                _stream.Position = 0;
                byte[] rented = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
                try
                {
                    int read;
                    while ((read = _stream.Read(rented, 0, StreamBufferSize)) > 0)
                    {
                        destination.Write(rented, 0, read);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }

            private void AlignTo4(Stream stream)
            {
                int rem = (int)(stream.Length & 3L);
                if (rem != 0)
                {
                    int pad = 4 - rem;
                    Span<byte> zeros = stackalloc byte[4];
                    zeros.Clear();
                    stream.Write(zeros.Slice(0, pad));
                }
            }

            private int RegisterBufferView(long offset, long byteLength, int? target)
            {
                int idx = BufferViews.Count;
                BufferViews.Add(new GltfBufferView
                {
                    ByteOffset = offset,
                    ByteLength = byteLength,
                    Target = target
                });
                return idx;
            }

            public int AddBufferView(ReadOnlySpan<byte> bytes, int? target)
            {
                var stream = EnsureStream();
                AlignTo4(stream);
                long offset = stream.Length;
                stream.Write(bytes);
                return RegisterBufferView(offset, bytes.Length, target);
            }

            public int AddBufferViewFromTexture(ImportedTexture texture, int? target)
            {
                ArgumentNullException.ThrowIfNull(texture);
                var stream = EnsureStream();
                AlignTo4(stream);
                long offset = stream.Length;
                texture.CopyDataTo(stream);
                long byteLength = stream.Length - offset;
                return RegisterBufferView(offset, byteLength, target);
            }

            public int AddBufferViewFromMemoryStream(MemoryStream source, int? target)
            {
                ArgumentNullException.ThrowIfNull(source);
                if (source.TryGetBuffer(out ArraySegment<byte> seg))
                {
                    return AddBufferView(seg.AsSpan(), target);
                }

                var stream = EnsureStream();
                AlignTo4(stream);
                long offset = stream.Length;
                source.Position = 0;
                byte[] rented = ArrayPool<byte>.Shared.Rent(PackChunkBytes);
                try
                {
                    int read;
                    while ((read = source.Read(rented, 0, PackChunkBytes)) > 0)
                    {
                        stream.Write(rented, 0, read);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
                return RegisterBufferView(offset, stream.Length - offset, target);
            }

            public int AddScalarFloatAccessor(ReadOnlySpan<float> values, bool includeMinMax, int? target)
            {
                var stream = EnsureStream();
                AlignTo4(stream);
                long offset = stream.Length;

                float minVal = float.PositiveInfinity;
                float maxVal = float.NegativeInfinity;
                byte[] rented = ArrayPool<byte>.Shared.Rent(PackChunkBytes);
                try
                {
                    int maxItemsPerChunk = PackChunkBytes / 4;
                    int pos = 0;
                    while (pos < values.Length)
                    {
                        int count = Math.Min(maxItemsPerChunk, values.Length - pos);
                        var span = rented.AsSpan(0, count * 4);
                        for (int i = 0; i < count; i++)
                        {
                            float v = SanitizeFloat(values[pos + i]);
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(i * 4, 4), v);
                            if (v < minVal) minVal = v;
                            if (v > maxVal) maxVal = v;
                        }
                        stream.Write(span);
                        pos += count;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }

                int bv = RegisterBufferView(offset, (long)values.Length * 4L, target);
                int accIdx = Accessors.Count;
                Accessors.Add(new GltfAccessor
                {
                    BufferView = bv,
                    ComponentType = ComponentTypeFloat,
                    Count = values.Length,
                    Type = "SCALAR",
                    Min = includeMinMax && values.Length > 0 ? new[] { minVal } : null,
                    Max = includeMinMax && values.Length > 0 ? new[] { maxVal } : null
                });
                return accIdx;
            }

            public int AddVec2Accessor(ReadOnlySpan<System.Numerics.Vector2> values, int? target)
            {
                var stream = EnsureStream();
                AlignTo4(stream);
                long offset = stream.Length;

                byte[] rented = ArrayPool<byte>.Shared.Rent(PackChunkBytes);
                try
                {
                    int maxItemsPerChunk = PackChunkBytes / 8;
                    int pos = 0;
                    while (pos < values.Length)
                    {
                        int count = Math.Min(maxItemsPerChunk, values.Length - pos);
                        var span = rented.AsSpan(0, count * 8);
                        for (int i = 0; i < count; i++)
                        {
                            int off = i * 8;
                            var v = values[pos + i];
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off, 4), SanitizeFloat(v.X));
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off + 4, 4), SanitizeFloat(v.Y));
                        }
                        stream.Write(span);
                        pos += count;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }

                int bv = RegisterBufferView(offset, (long)values.Length * 8L, target);
                int accIdx = Accessors.Count;
                Accessors.Add(new GltfAccessor
                {
                    BufferView = bv,
                    ComponentType = ComponentTypeFloat,
                    Count = values.Length,
                    Type = "VEC2"
                });
                return accIdx;
            }

            public int AddVec3Accessor(ReadOnlySpan<System.Numerics.Vector3> values, bool includeMinMax, int? target)
            {
                var stream = EnsureStream();
                AlignTo4(stream);
                long offset = stream.Length;

                float minX = float.PositiveInfinity, minY = float.PositiveInfinity, minZ = float.PositiveInfinity;
                float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity, maxZ = float.NegativeInfinity;

                byte[] rented = ArrayPool<byte>.Shared.Rent(PackChunkBytes);
                try
                {
                    int maxItemsPerChunk = PackChunkBytes / 12;
                    int pos = 0;
                    while (pos < values.Length)
                    {
                        int count = Math.Min(maxItemsPerChunk, values.Length - pos);
                        var span = rented.AsSpan(0, count * 12);
                        for (int i = 0; i < count; i++)
                        {
                            var v = values[pos + i];
                            float x = SanitizeFloat(v.X);
                            float y = SanitizeFloat(v.Y);
                            float z = SanitizeFloat(v.Z);

                            int off = i * 12;
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off, 4), x);
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off + 4, 4), y);
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off + 8, 4), z);

                            if (x < minX) minX = x;
                            if (y < minY) minY = y;
                            if (z < minZ) minZ = z;
                            if (x > maxX) maxX = x;
                            if (y > maxY) maxY = y;
                            if (z > maxZ) maxZ = z;
                        }
                        stream.Write(span);
                        pos += count;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }

                int bv = RegisterBufferView(offset, (long)values.Length * 12L, target);
                int accIdx = Accessors.Count;
                Accessors.Add(new GltfAccessor
                {
                    BufferView = bv,
                    ComponentType = ComponentTypeFloat,
                    Count = values.Length,
                    Type = "VEC3",
                    Min = includeMinMax && values.Length > 0 ? new[] { minX, minY, minZ } : null,
                    Max = includeMinMax && values.Length > 0 ? new[] { maxX, maxY, maxZ } : null
                });
                return accIdx;
            }

            public int AddVec4Accessor(ReadOnlySpan<System.Numerics.Vector4> values, int? target)
            {
                var stream = EnsureStream();
                AlignTo4(stream);
                long offset = stream.Length;

                byte[] rented = ArrayPool<byte>.Shared.Rent(PackChunkBytes);
                try
                {
                    int maxItemsPerChunk = PackChunkBytes / 16;
                    int pos = 0;
                    while (pos < values.Length)
                    {
                        int count = Math.Min(maxItemsPerChunk, values.Length - pos);
                        var span = rented.AsSpan(0, count * 16);
                        for (int i = 0; i < count; i++)
                        {
                            var v = values[pos + i];
                            int off = i * 16;
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off, 4), SanitizeFloat(v.X));
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off + 4, 4), SanitizeFloat(v.Y));
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off + 8, 4), SanitizeFloat(v.Z));
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off + 12, 4), SanitizeFloat(v.W));
                        }
                        stream.Write(span);
                        pos += count;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }

                int bv = RegisterBufferView(offset, (long)values.Length * 16L, target);
                int accIdx = Accessors.Count;
                Accessors.Add(new GltfAccessor
                {
                    BufferView = bv,
                    ComponentType = ComponentTypeFloat,
                    Count = values.Length,
                    Type = "VEC4"
                });
                return accIdx;
            }

            public int AddPositionsAccessorFromFlat(
                ReadOnlySpan<float> positions,
                int vertexCount,
                float scaleFactor,
                bool applyMatrix,
                System.Numerics.Matrix4x4 matrix,
                int? target)
            {
                var stream = EnsureStream();
                AlignTo4(stream);
                long offset = stream.Length;

                float minX = float.PositiveInfinity, minY = float.PositiveInfinity, minZ = float.PositiveInfinity;
                float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity, maxZ = float.NegativeInfinity;

                byte[] rented = ArrayPool<byte>.Shared.Rent(PackChunkBytes);
                try
                {
                    int maxItemsPerChunk = PackChunkBytes / 12;
                    int idx = 0;
                    while (idx < vertexCount)
                    {
                        int count = Math.Min(maxItemsPerChunk, vertexCount - idx);
                        var span = rented.AsSpan(0, count * 12);
                        for (int i = 0; i < count; i++)
                        {
                            int s3 = (idx + i) * 3;
                            float px = SanitizeFloat(positions[s3] * scaleFactor);
                            float py = SanitizeFloat(positions[s3 + 1] * scaleFactor);
                            float pz = SanitizeFloat(positions[s3 + 2] * scaleFactor);
                            if (applyMatrix)
                            {
                                var tp = System.Numerics.Vector3.Transform(new System.Numerics.Vector3(px, py, pz), matrix);
                                px = SanitizeFloat(tp.X);
                                py = SanitizeFloat(tp.Y);
                                pz = SanitizeFloat(tp.Z);
                            }

                            int off = i * 12;
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off, 4), px);
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off + 4, 4), py);
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off + 8, 4), pz);

                            if (px < minX) minX = px;
                            if (py < minY) minY = py;
                            if (pz < minZ) minZ = pz;
                            if (px > maxX) maxX = px;
                            if (py > maxY) maxY = py;
                            if (pz > maxZ) maxZ = pz;
                        }
                        stream.Write(span);
                        idx += count;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }

                int bv = RegisterBufferView(offset, (long)vertexCount * 12L, target);
                int accIdx = Accessors.Count;
                Accessors.Add(new GltfAccessor
                {
                    BufferView = bv,
                    ComponentType = ComponentTypeFloat,
                    Count = vertexCount,
                    Type = "VEC3",
                    Min = vertexCount > 0 ? new[] { minX, minY, minZ } : null,
                    Max = vertexCount > 0 ? new[] { maxX, maxY, maxZ } : null
                });
                return accIdx;
            }

            public int AddNormalsAccessorFromFlat(
                ReadOnlySpan<float> normals,
                int vertexCount,
                bool applyMatrix,
                System.Numerics.Matrix4x4 normalMatrix,
                int? target)
            {
                var stream = EnsureStream();
                AlignTo4(stream);
                long offset = stream.Length;

                byte[] rented = ArrayPool<byte>.Shared.Rent(PackChunkBytes);
                try
                {
                    int maxItemsPerChunk = PackChunkBytes / 12;
                    int idx = 0;
                    while (idx < vertexCount)
                    {
                        int count = Math.Min(maxItemsPerChunk, vertexCount - idx);
                        var span = rented.AsSpan(0, count * 12);
                        for (int i = 0; i < count; i++)
                        {
                            int s3 = (idx + i) * 3;
                            var nv = new System.Numerics.Vector3(
                                SanitizeFloat(normals[s3]),
                                SanitizeFloat(normals[s3 + 1]),
                                SanitizeFloat(normals[s3 + 2]));
                            if (applyMatrix)
                            {
                                nv = System.Numerics.Vector3.TransformNormal(nv, normalMatrix);
                            }
                            nv = NormalizeVector3Safe(nv, System.Numerics.Vector3.UnitY);

                            int off = i * 12;
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off, 4), nv.X);
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off + 4, 4), nv.Y);
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off + 8, 4), nv.Z);
                        }
                        stream.Write(span);
                        idx += count;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }

                int bv = RegisterBufferView(offset, (long)vertexCount * 12L, target);
                int accIdx = Accessors.Count;
                Accessors.Add(new GltfAccessor
                {
                    BufferView = bv,
                    ComponentType = ComponentTypeFloat,
                    Count = vertexCount,
                    Type = "VEC3"
                });
                return accIdx;
            }

            public int AddTangentsAccessorFromFlat(
                ReadOnlySpan<float> tangents,
                int vertexCount,
                bool applyMatrix,
                System.Numerics.Matrix4x4 matrix,
                bool flipWinding,
                int? target)
            {
                var stream = EnsureStream();
                AlignTo4(stream);
                long offset = stream.Length;

                byte[] rented = ArrayPool<byte>.Shared.Rent(PackChunkBytes);
                try
                {
                    int maxItemsPerChunk = PackChunkBytes / 16;
                    int idx = 0;
                    while (idx < vertexCount)
                    {
                        int count = Math.Min(maxItemsPerChunk, vertexCount - idx);
                        var span = rented.AsSpan(0, count * 16);
                        for (int i = 0; i < count; i++)
                        {
                            int s4 = (idx + i) * 4;
                            var tv = new System.Numerics.Vector3(
                                SanitizeFloat(tangents[s4]),
                                SanitizeFloat(tangents[s4 + 1]),
                                SanitizeFloat(tangents[s4 + 2]));
                            if (applyMatrix)
                            {
                                tv = System.Numerics.Vector3.TransformNormal(tv, matrix);
                            }
                            var xyz = NormalizeVector3Safe(tv, System.Numerics.Vector3.UnitX);
                            float w = SanitizeFloat(tangents[s4 + 3], 1f) < 0f ? -1f : 1f;
                            if (flipWinding) w = -w;

                            int off = i * 16;
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off, 4), xyz.X);
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off + 4, 4), xyz.Y);
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off + 8, 4), xyz.Z);
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off + 12, 4), w);
                        }
                        stream.Write(span);
                        idx += count;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }

                int bv = RegisterBufferView(offset, (long)vertexCount * 16L, target);
                int accIdx = Accessors.Count;
                Accessors.Add(new GltfAccessor
                {
                    BufferView = bv,
                    ComponentType = ComponentTypeFloat,
                    Count = vertexCount,
                    Type = "VEC4"
                });
                return accIdx;
            }

            public int AddUvsAccessorFromFlat(ReadOnlySpan<float> uvs, int vertexCount, int? target)
            {
                var stream = EnsureStream();
                AlignTo4(stream);
                long offset = stream.Length;

                byte[] rented = ArrayPool<byte>.Shared.Rent(PackChunkBytes);
                try
                {
                    int maxItemsPerChunk = PackChunkBytes / 8;
                    int idx = 0;
                    while (idx < vertexCount)
                    {
                        int count = Math.Min(maxItemsPerChunk, vertexCount - idx);
                        var span = rented.AsSpan(0, count * 8);
                        for (int i = 0; i < count; i++)
                        {
                            int s2 = (idx + i) * 2;
                            float u = SanitizeFloat(uvs[s2]);
                            float v = SanitizeFloat(1f - uvs[s2 + 1]);
                            int off = i * 8;
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off, 4), u);
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off + 4, 4), v);
                        }
                        stream.Write(span);
                        idx += count;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }

                int bv = RegisterBufferView(offset, (long)vertexCount * 8L, target);
                int accIdx = Accessors.Count;
                Accessors.Add(new GltfAccessor
                {
                    BufferView = bv,
                    ComponentType = ComponentTypeFloat,
                    Count = vertexCount,
                    Type = "VEC2"
                });
                return accIdx;
            }

            public int AddColorsAccessorFromFlat(
                ReadOnlySpan<float> colors,
                int vertexCount,
                bool forceOpaqueAlpha,
                int? target)
            {
                var stream = EnsureStream();
                AlignTo4(stream);
                long offset = stream.Length;

                byte[] rented = ArrayPool<byte>.Shared.Rent(PackChunkBytes);
                try
                {
                    int maxItemsPerChunk = PackChunkBytes / 16;
                    int idx = 0;
                    while (idx < vertexCount)
                    {
                        int count = Math.Min(maxItemsPerChunk, vertexCount - idx);
                        var span = rented.AsSpan(0, count * 16);
                        for (int i = 0; i < count; i++)
                        {
                            int s4 = (idx + i) * 4;
                            int off = i * 16;
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off, 4), Clamp01(SanitizeFloat(colors[s4], 1f)));
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off + 4, 4), Clamp01(SanitizeFloat(colors[s4 + 1], 1f)));
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off + 8, 4), Clamp01(SanitizeFloat(colors[s4 + 2], 1f)));
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off + 12, 4), forceOpaqueAlpha ? 1f : Clamp01(SanitizeFloat(colors[s4 + 3], 1f)));
                        }
                        stream.Write(span);
                        idx += count;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }

                int bv = RegisterBufferView(offset, (long)vertexCount * 16L, target);
                int accIdx = Accessors.Count;
                Accessors.Add(new GltfAccessor
                {
                    BufferView = bv,
                    ComponentType = ComponentTypeFloat,
                    Count = vertexCount,
                    Type = "VEC4"
                });
                return accIdx;
            }

            public int AddUShort4Accessor(ReadOnlySpan<ushort> packedQuadValues, int? target)
            {
                int vertexCount = packedQuadValues.Length / 4;
                var stream = EnsureStream();
                AlignTo4(stream);
                long offset = stream.Length;

                byte[] rented = ArrayPool<byte>.Shared.Rent(PackChunkBytes);
                try
                {
                    int totalShorts = vertexCount * 4;
                    int maxShortsPerChunk = PackChunkBytes / 2;
                    int pos = 0;
                    while (pos < totalShorts)
                    {
                        int count = Math.Min(maxShortsPerChunk, totalShorts - pos);
                        var span = rented.AsSpan(0, count * 2);
                        for (int i = 0; i < count; i++)
                        {
                            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(i * 2, 2), packedQuadValues[pos + i]);
                        }
                        stream.Write(span);
                        pos += count;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }

                int bv = RegisterBufferView(offset, (long)vertexCount * 8L, target);
                int accIdx = Accessors.Count;
                Accessors.Add(new GltfAccessor
                {
                    BufferView = bv,
                    ComponentType = ComponentTypeUnsignedShort,
                    Count = vertexCount,
                    Type = "VEC4"
                });
                return accIdx;
            }

            public int AddIndicesAccessor(IReadOnlyList<int> indices, int maxIndex)
            {
                // glTF 2.0 spec 3.7.2.1: UNSIGNED_SHORT must NOT contain 65535 (primitive restart).
                bool useUInt16 = maxIndex < ushort.MaxValue;
                int componentType = useUInt16 ? ComponentTypeUnsignedShort : ComponentTypeUnsignedInt;
                int stride = useUInt16 ? 2 : 4;

                var stream = EnsureStream();
                AlignTo4(stream);
                long offset = stream.Length;

                byte[] rented = ArrayPool<byte>.Shared.Rent(PackChunkBytes);
                try
                {
                    int maxItemsPerChunk = PackChunkBytes / stride;
                    int pos = 0;
                    int total = indices.Count;
                    while (pos < total)
                    {
                        int count = Math.Min(maxItemsPerChunk, total - pos);
                        var span = rented.AsSpan(0, count * stride);
                        if (useUInt16)
                        {
                            for (int i = 0; i < count; i++)
                            {
                                BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(i * 2, 2), (ushort)indices[pos + i]);
                            }
                        }
                        else
                        {
                            for (int i = 0; i < count; i++)
                            {
                                BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(i * 4, 4), (uint)indices[pos + i]);
                            }
                        }
                        stream.Write(span);
                        pos += count;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }

                int bv = RegisterBufferView(offset, (long)indices.Count * stride, TargetElementArrayBuffer);
                int accIdx = Accessors.Count;
                Accessors.Add(new GltfAccessor
                {
                    BufferView = bv,
                    ComponentType = componentType,
                    Count = indices.Count,
                    Type = "SCALAR"
                });
                return accIdx;
            }

            public int AddIndicesAccessor(ReadOnlySpan<int> indices, int maxIndex)
            {
                bool useUInt16 = maxIndex < ushort.MaxValue;
                int componentType = useUInt16 ? ComponentTypeUnsignedShort : ComponentTypeUnsignedInt;
                int stride = useUInt16 ? 2 : 4;

                var stream = EnsureStream();
                AlignTo4(stream);
                long offset = stream.Length;

                byte[] rented = ArrayPool<byte>.Shared.Rent(PackChunkBytes);
                try
                {
                    int maxItemsPerChunk = PackChunkBytes / stride;
                    int pos = 0;
                    int total = indices.Length;
                    while (pos < total)
                    {
                        int count = Math.Min(maxItemsPerChunk, total - pos);
                        var span = rented.AsSpan(0, count * stride);
                        if (useUInt16)
                        {
                            for (int i = 0; i < count; i++)
                            {
                                BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(i * 2, 2), (ushort)indices[pos + i]);
                            }
                        }
                        else
                        {
                            for (int i = 0; i < count; i++)
                            {
                                BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(i * 4, 4), (uint)indices[pos + i]);
                            }
                        }
                        stream.Write(span);
                        pos += count;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }

                int bv = RegisterBufferView(offset, (long)indices.Length * stride, TargetElementArrayBuffer);
                int accIdx = Accessors.Count;
                Accessors.Add(new GltfAccessor
                {
                    BufferView = bv,
                    ComponentType = componentType,
                    Count = indices.Length,
                    Type = "SCALAR"
                });
                return accIdx;
            }

            public int AddMat4Accessor(ReadOnlySpan<System.Numerics.Matrix4x4> matrices)
            {
                var stream = EnsureStream();
                AlignTo4(stream);
                long offset = stream.Length;

                byte[] rented = ArrayPool<byte>.Shared.Rent(PackChunkBytes);
                try
                {
                    int maxItemsPerChunk = PackChunkBytes / 64;
                    int pos = 0;
                    while (pos < matrices.Length)
                    {
                        int count = Math.Min(maxItemsPerChunk, matrices.Length - pos);
                        var span = rented.AsSpan(0, count * 64);
                        for (int i = 0; i < count; i++)
                        {
                            var m = matrices[pos + i];
                            int off = i * 64;
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off + 0, 4), SanitizeFloat(m.M11));
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off + 4, 4), SanitizeFloat(m.M12));
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off + 8, 4), SanitizeFloat(m.M13));
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off + 12, 4), SanitizeFloat(m.M14));

                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off + 16, 4), SanitizeFloat(m.M21));
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off + 20, 4), SanitizeFloat(m.M22));
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off + 24, 4), SanitizeFloat(m.M23));
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off + 28, 4), SanitizeFloat(m.M24));

                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off + 32, 4), SanitizeFloat(m.M31));
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off + 36, 4), SanitizeFloat(m.M32));
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off + 40, 4), SanitizeFloat(m.M33));
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off + 44, 4), SanitizeFloat(m.M34));

                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off + 48, 4), SanitizeFloat(m.M41));
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off + 52, 4), SanitizeFloat(m.M42));
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off + 56, 4), SanitizeFloat(m.M43));
                            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(off + 60, 4), SanitizeFloat(m.M44, 1f));
                        }
                        stream.Write(span);
                        pos += count;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }

                int bv = RegisterBufferView(offset, (long)matrices.Length * 64L, target: null);
                int accIdx = Accessors.Count;
                Accessors.Add(new GltfAccessor
                {
                    BufferView = bv,
                    ComponentType = ComponentTypeFloat,
                    Count = matrices.Length,
                    Type = "MAT4"
                });
                return accIdx;
            }
        }
    }
}
