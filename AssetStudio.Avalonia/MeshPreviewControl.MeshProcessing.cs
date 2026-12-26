using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace AssetStudio.Avalonia
{
    using Vector2 = OpenTK.Mathematics.Vector2;
    using Vector3 = OpenTK.Mathematics.Vector3;
    using Vector4 = OpenTK.Mathematics.Vector4;

    public partial class MeshPreviewControl
    {
        private const int PreviewBoundsSampleLimit = 32_768;
        private const int PreviewBoundsMinimumTrimCount = 200;
        private const float PreviewBoundsTrimFraction = 0.0025f;

        internal sealed record MeshPreviewGeometrySnapshot(
            Vector3[] Vertices,
            int[] Indices,
            Vector3[]? Normals,
            Vector4[] Colors,
            Vector2[]? Uvs,
            int[]? SubMeshIndexCounts,
            Vector3 Min,
            Vector3 Max,
            Vector2[]? Uv1s = null,
            Vector4[]? Tangents = null);

        internal static MeshPreviewGeometrySnapshot BuildPreviewGeometrySnapshot(Mesh mesh)
        {
            ArgumentNullException.ThrowIfNull(mesh);
            mesh.EnsureProcessed();
            if (mesh.m_VertexCount <= 0 || mesh.m_Vertices == null || mesh.m_Vertices.Length == 0)
            {
                return new MeshPreviewGeometrySnapshot(
                    Array.Empty<Vector3>(),
                    Array.Empty<int>(),
                    null,
                    Array.Empty<Vector4>(),
                    null,
                    null,
                    Vector3.Zero,
                    Vector3.Zero);
            }

            var vertices = ExtractMeshVertices(mesh.m_Vertices, mesh.m_VertexCount, out var min, out var max);
            var indices = ExtractMeshIndices(mesh.m_Indices);
            var normals = ExtractMeshNormals(mesh.m_Normals, mesh.m_VertexCount);
            var colors = ExtractMeshColors(mesh.m_Colors, mesh.m_VertexCount);
            var uvs = BuildPreviewUvData(mesh.m_UV0, mesh.m_VertexCount);
            var uv1s = BuildPreviewUvData(mesh.m_UV1, mesh.m_VertexCount);
            var tangents = ExtractMeshTangents(mesh.m_Tangents, mesh.m_VertexCount);
            var subMeshCounts = BuildSubMeshIndexCounts(mesh, indices.Length);

            return new MeshPreviewGeometrySnapshot(
                vertices,
                indices,
                normals,
                colors,
                uvs,
                subMeshCounts,
                min,
                max,
                uv1s,
                tangents);
        }

        private static Vector3[] ExtractMeshVertices(float[] vertices, int vertexCount, out Vector3 min, out Vector3 max)
        {
            var componentCount = vertices.Length == vertexCount * 4 ? 4 : 3;
            var result = new Vector3[vertexCount];
            if (componentCount == 3 && vertices.Length >= vertexCount * 3)
            {
                MemoryMarshal.Cast<float, Vector3>(vertices.AsSpan(0, vertexCount * 3)).CopyTo(result);
            }
            else
            {
                for (var v = 0; v < vertexCount; v++)
                {
                    var offset = v * componentCount;
                    result[v] = new Vector3(
                        vertices[offset],
                        vertices[offset + 1],
                        vertices[offset + 2]);
                }
            }

            GetMeshPreviewGeometryBounds(result, out min, out max);
            return result;
        }

        private static int[] ExtractMeshIndices(IReadOnlyList<uint> indices)
        {
            var result = new int[indices.Count];
            if (indices is List<uint> list)
            {
                var span = CollectionsMarshal.AsSpan(list);
                MemoryMarshal.Cast<uint, int>(span).CopyTo(result);
                return result;
            }
            if (indices is uint[] arr)
            {
                MemoryMarshal.Cast<uint, int>(arr.AsSpan()).CopyTo(result);
                return result;
            }
            for (var i = 0; i < indices.Count; i++)
            {
                result[i] = (int)indices[i];
            }

            return result;
        }

        private static Vector3[]? ExtractMeshNormals(float[]? normals, int vertexCount)
        {
            if (normals == null || normals.Length == 0)
            {
                return null;
            }

            var componentCount = normals.Length == vertexCount * 4 ? 4 : 3;
            var result = new Vector3[vertexCount];
            if (componentCount == 3 && normals.Length >= vertexCount * 3)
            {
                MemoryMarshal.Cast<float, Vector3>(normals.AsSpan(0, vertexCount * 3)).CopyTo(result);
                return result;
            }

            for (var n = 0; n < vertexCount; n++)
            {
                var offset = n * componentCount;
                result[n] = new Vector3(
                    normals[offset],
                    normals[offset + 1],
                    normals[offset + 2]);
            }

            return result;
        }

        private static Vector4[] ExtractMeshColors(float[]? colors, int vertexCount)
        {
            var result = new Vector4[vertexCount];
            if (colors != null && colors.Length == vertexCount * 3)
            {
                for (var c = 0; c < vertexCount; c++)
                {
                    result[c] = new Vector4(colors[c * 3], colors[c * 3 + 1], colors[c * 3 + 2], 1.0f);
                }
            }
            else if (colors != null && colors.Length == vertexCount * 4)
            {
                for (var c = 0; c < vertexCount; c++)
                {
                    result[c] = new Vector4(colors[c * 4], colors[c * 4 + 1], colors[c * 4 + 2], colors[c * 4 + 3]);
                }
            }
            else
            {
                Array.Fill(result, new Vector4(0.5f, 0.5f, 0.5f, 1.0f));
            }

            return result;
        }

        private static MeshPreviewPartGeometry TransformMeshPreviewPartGeometry(MeshPreviewPartGeometry part, float[] matrix)
        {
            var vertices = new Vector3[part.Vertices.Length];
            for (var i = 0; i < vertices.Length; i++)
            {
                vertices[i] = TransformPoint(matrix, part.Vertices[i]);
            }

            float m00 = matrix[0], m01 = matrix[1], m02 = matrix[2];
            float m10 = matrix[4], m11 = matrix[5], m12 = matrix[6];
            float m20 = matrix[8], m21 = matrix[9], m22 = matrix[10];

            float c00 = m11 * m22 - m12 * m21;
            float c01 = m12 * m20 - m10 * m22;
            float c02 = m10 * m21 - m11 * m20;
            float c10 = m02 * m21 - m01 * m22;
            float c11 = m00 * m22 - m02 * m20;
            float c12 = m01 * m20 - m00 * m21;
            float c20 = m01 * m12 - m02 * m11;
            float c21 = m02 * m10 - m00 * m12;
            float c22 = m00 * m11 - m01 * m10;
            float det = m00 * c00 + m01 * c01 + m02 * c02;
            bool invertible = float.IsFinite(det) && MathF.Abs(det) > 1e-12f;

            Vector3[]? normals = null;
            if (part.Normals != null)
            {
                normals = new Vector3[part.Normals.Length];
                float detSign = det < 0f ? -1f : 1f;
                for (var i = 0; i < normals.Length; i++)
                {
                    var n = part.Normals[i];
                    var normal = invertible
                        ? new Vector3(
                            (c00 * n.X + c01 * n.Y + c02 * n.Z) * detSign,
                            (c10 * n.X + c11 * n.Y + c12 * n.Z) * detSign,
                            (c20 * n.X + c21 * n.Y + c22 * n.Z) * detSign)
                        : TransformDirection(matrix, n);
                    float lenSq = normal.LengthSquared;
                    normals[i] = lenSq > 0f && float.IsFinite(lenSq)
                        ? Vector3.Normalize(normal)
                        : n;
                }
            }

            int[] indices = part.Indices;
            if (det < 0f && part.Indices.Length >= 3)
            {
                indices = new int[part.Indices.Length];
                Array.Copy(part.Indices, indices, part.Indices.Length);
                for (int i = 0; i + 2 < indices.Length; i += 3)
                {
                    (indices[i + 1], indices[i + 2]) = (indices[i + 2], indices[i + 1]);
                }
            }

            Vector4[]? tangents = null;
            if (part.Tangents != null)
            {
                tangents = new Vector4[part.Tangents.Length];
                float detSign = det < 0f ? -1f : 1f;
                for (var i = 0; i < tangents.Length; i++)
                {
                    var t = part.Tangents[i];
                    var transformed = TransformDirection(matrix, new Vector3(t.X, t.Y, t.Z));
                    float lenSq = transformed.LengthSquared;
                    float w = float.IsFinite(t.W) ? t.W * detSign : detSign;
                    tangents[i] = lenSq > 1e-10f && float.IsFinite(lenSq)
                        ? new Vector4(Vector3.Normalize(transformed), w)
                        : new Vector4(t.X, t.Y, t.Z, w);
                }
            }

            GetRobustMeshPreviewGeometryBounds(vertices, out var min, out var max);
            return new MeshPreviewPartGeometry(
                vertices,
                indices,
                normals,
                part.Colors,
                part.Uvs,
                part.SubMeshIndexCounts,
                min,
                max,
                part.FromCache,
                part.Uv1s,
                tangents);
        }

        private static Vector3 TransformPoint(float[] matrix, Vector3 point)
        {
            return new Vector3(
                matrix[0] * point.X + matrix[1] * point.Y + matrix[2] * point.Z + matrix[3],
                matrix[4] * point.X + matrix[5] * point.Y + matrix[6] * point.Z + matrix[7],
                matrix[8] * point.X + matrix[9] * point.Y + matrix[10] * point.Z + matrix[11]);
        }

        private static Vector3 TransformDirection(float[] matrix, Vector3 direction)
        {
            return new Vector3(
                matrix[0] * direction.X + matrix[1] * direction.Y + matrix[2] * direction.Z,
                matrix[4] * direction.X + matrix[5] * direction.Y + matrix[6] * direction.Z,
                matrix[8] * direction.X + matrix[9] * direction.Y + matrix[10] * direction.Z);
        }

        private static Vector3[] BuildCalculatedNormals(Vector3[] vertices, int[] indices)
        {
            var normals = new Vector3[vertices.Length];
            var counts = new int[vertices.Length];

            for (int i = 0; i + 2 < indices.Length; i += 3)
            {
                int i0 = indices[i];
                int i1 = indices[i + 1];
                int i2 = indices[i + 2];
                if (i0 < 0 || i1 < 0 || i2 < 0 || i0 >= vertices.Length || i1 >= vertices.Length || i2 >= vertices.Length)
                {
                    continue;
                }

                Vector3 dir1 = vertices[i1] - vertices[i0];
                Vector3 dir2 = vertices[i2] - vertices[i0];
                Vector3 normal = Vector3.Cross(dir1, dir2);
                if (normal.LengthSquared > 0)
                {
                    normal = Vector3.Normalize(normal);
                }

                normals[i0] += normal;
                normals[i1] += normal;
                normals[i2] += normal;
                counts[i0]++;
                counts[i1]++;
                counts[i2]++;
            }

            for (int i = 0; i < normals.Length; i++)
            {
                normals[i] = counts[i] == 0 || normals[i].LengthSquared <= 0
                    ? new Vector3(0, 1, 0)
                    : Vector3.Normalize(normals[i]);
            }

            return normals;
        }

        private static Vector4[]? ExtractMeshTangents(float[]? tangents, int vertexCount)
        {
            if (tangents == null || vertexCount <= 0)
            {
                return null;
            }

            int componentCount = tangents.Length == vertexCount * 4 ? 4 : tangents.Length == vertexCount * 3 ? 3 : 0;
            if (componentCount == 0)
            {
                return null;
            }

            var result = new Vector4[vertexCount];
            for (int i = 0; i < vertexCount; i++)
            {
                int o = i * componentCount;
                float tx = float.IsFinite(tangents[o]) ? tangents[o] : 0f;
                float ty = float.IsFinite(tangents[o + 1]) ? tangents[o + 1] : 0f;
                float tz = float.IsFinite(tangents[o + 2]) ? tangents[o + 2] : 0f;
                float tw = componentCount == 4 && float.IsFinite(tangents[o + 3]) ? tangents[o + 3] : 1f;
                float lenSq = tx * tx + ty * ty + tz * tz;
                if (lenSq > 1e-8f)
                {
                    float inv = 1f / MathF.Sqrt(lenSq);
                    result[i] = new Vector4(tx * inv, ty * inv, tz * inv, tw < 0f ? -1f : 1f);
                }
                else
                {
                    result[i] = new Vector4(0f, 0f, 0f, 0f);
                }
            }

            return result;
        }

        private static Vector2[]? BuildPreviewUvData(float[]? uv, int vertexCount)
        {
            if (uv == null || vertexCount <= 0 || uv.Length < vertexCount * 2 || uv.Length % vertexCount != 0)
            {
                return null;
            }

            var componentCount = uv.Length / vertexCount;
            if (componentCount < 2 || componentCount > 4)
            {
                return null;
            }

            var result = new Vector2[vertexCount];
            for (var i = 0; i < vertexCount; i++)
            {
                var offset = i * componentCount;
                result[i] = new Vector2(uv[offset], uv[offset + 1]);
            }

            return result;
        }

        private static Vector3[]? RemapVector3Data(Vector3[]? source, int[] sourceVertexIndices)
        {
            if (source == null)
            {
                return null;
            }

            var remapped = new Vector3[sourceVertexIndices.Length];
            for (int i = 0; i < sourceVertexIndices.Length; i++)
            {
                int sourceIndex = sourceVertexIndices[i];
                if (sourceIndex >= 0 && sourceIndex < source.Length)
                {
                    remapped[i] = source[sourceIndex];
                }
            }

            return remapped;
        }

        private static Vector4[]? RemapVector4Data(Vector4[]? source, int[] sourceVertexIndices)
        {
            if (source == null)
            {
                return null;
            }

            var remapped = new Vector4[sourceVertexIndices.Length];
            for (int i = 0; i < sourceVertexIndices.Length; i++)
            {
                int sourceIndex = sourceVertexIndices[i];
                remapped[i] = sourceIndex >= 0 && sourceIndex < source.Length
                    ? source[sourceIndex]
                    : Vector4.One;
            }

            return remapped;
        }

        private static Vector2[]? RemapVector2Data(Vector2[]? source, int[] sourceVertexIndices)
        {
            if (source == null)
            {
                return null;
            }

            var remapped = new Vector2[sourceVertexIndices.Length];
            for (int i = 0; i < sourceVertexIndices.Length; i++)
            {
                int sourceIndex = sourceVertexIndices[i];
                if (sourceIndex >= 0 && sourceIndex < source.Length)
                {
                    remapped[i] = source[sourceIndex];
                }
            }

            return remapped;
        }

        internal static int[]? BuildSubMeshIndexCounts(Mesh mesh, int indexCount)
        {
            var subMeshes = mesh.m_SubMeshes;
            if (subMeshes == null || subMeshes.Length == 0 || indexCount <= 0)
            {
                return null;
            }

            var counts = new int[subMeshes.Length];
            long total = 0;
            for (int i = 0; i < subMeshes.Length; i++)
            {
                long count = Math.Max(0, (long)subMeshes[i].indexCount);
                if (count > int.MaxValue)
                {
                    return null;
                }

                counts[i] = (int)count;
                total += count;
            }

            return total == indexCount ? counts : null;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ExpandBounds(Vector3 point, ref Vector3 min, ref Vector3 max)
        {
            if (!IsFinitePoint(point))
            {
                return;
            }

            min = Vector3.ComponentMin(min, point);
            max = Vector3.ComponentMax(max, point);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsFinitePoint(Vector3 point)
        {
            return float.IsFinite(point.X) && float.IsFinite(point.Y) && float.IsFinite(point.Z);
        }

        private static void GetMeshPreviewGeometryBounds(Vector3[] vertices, out Vector3 min, out Vector3 max)
        {
            GetMeshPreviewGeometryBounds(vertices, out min, out max, forceScalar: false);
        }

        internal static void GetMeshPreviewGeometryBounds(Vector3[] vertices, out Vector3 min, out Vector3 max, bool forceScalar)
        {
            min = Vector3.Zero;
            max = Vector3.Zero;
            int count = vertices.Length;
            if (count == 0)
            {
                return;
            }

            int i = 0;
            bool hasPoint = false;
            var accMin = new Vector3(float.PositiveInfinity);
            var accMax = new Vector3(float.NegativeInfinity);

            if (!forceScalar && Vector256.IsHardwareAccelerated && count >= 8)
            {
                var posInf = Vector256.Create(float.PositiveInfinity);
                var negInf = Vector256.Create(float.NegativeInfinity);
                var vMinX = posInf;
                var vMinY = posInf;
                var vMinZ = posInf;
                var vMaxX = negInf;
                var vMaxY = negInf;
                var vMaxZ = negInf;

                Span<float> sx = stackalloc float[8];
                Span<float> sy = stackalloc float[8];
                Span<float> sz = stackalloc float[8];
                ref Vector3 vRef = ref MemoryMarshal.GetArrayDataReference(vertices);

                for (; i + 7 < count; i += 8)
                {
                    for (int k = 0; k < 8; k++)
                    {
                        var p = Unsafe.Add(ref vRef, i + k);
                        sx[k] = p.X;
                        sy[k] = p.Y;
                        sz[k] = p.Z;
                    }

                    var vx = Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(sx));
                    var vy = Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(sy));
                    var vz = Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(sz));
                    var finite = Vector256.LessThan(Vector256.Abs(vx), posInf)
                        & Vector256.LessThan(Vector256.Abs(vy), posInf)
                        & Vector256.LessThan(Vector256.Abs(vz), posInf);
                    uint mask = Vector256.ExtractMostSignificantBits(finite);
                    if (mask == 0xFFu)
                    {
                        vMinX = Vector256.Min(vMinX, vx);
                        vMinY = Vector256.Min(vMinY, vy);
                        vMinZ = Vector256.Min(vMinZ, vz);
                        vMaxX = Vector256.Max(vMaxX, vx);
                        vMaxY = Vector256.Max(vMaxY, vy);
                        vMaxZ = Vector256.Max(vMaxZ, vz);
                        hasPoint = true;
                    }
                    else if (mask != 0u)
                    {
                        for (int k = 0; k < 8; k++)
                        {
                            if ((mask & (1u << k)) != 0u)
                            {
                                var p = Unsafe.Add(ref vRef, i + k);
                                accMin = Vector3.ComponentMin(accMin, p);
                                accMax = Vector3.ComponentMax(accMax, p);
                                hasPoint = true;
                            }
                        }
                    }
                }

                for (int k = 0; k < 8; k++)
                {
                    float mx = vMinX.GetElement(k);
                    if (mx < float.PositiveInfinity)
                    {
                        accMin = Vector3.ComponentMin(accMin, new Vector3(mx, vMinY.GetElement(k), vMinZ.GetElement(k)));
                        accMax = Vector3.ComponentMax(accMax, new Vector3(vMaxX.GetElement(k), vMaxY.GetElement(k), vMaxZ.GetElement(k)));
                    }
                }
            }
            else if (!forceScalar && Vector128.IsHardwareAccelerated && count >= 4)
            {
                var posInf = Vector128.Create(float.PositiveInfinity);
                var negInf = Vector128.Create(float.NegativeInfinity);
                var vMinX = posInf;
                var vMinY = posInf;
                var vMinZ = posInf;
                var vMaxX = negInf;
                var vMaxY = negInf;
                var vMaxZ = negInf;

                Span<float> sx = stackalloc float[4];
                Span<float> sy = stackalloc float[4];
                Span<float> sz = stackalloc float[4];
                ref Vector3 vRef = ref MemoryMarshal.GetArrayDataReference(vertices);

                for (; i + 3 < count; i += 4)
                {
                    for (int k = 0; k < 4; k++)
                    {
                        var p = Unsafe.Add(ref vRef, i + k);
                        sx[k] = p.X;
                        sy[k] = p.Y;
                        sz[k] = p.Z;
                    }

                    var vx = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(sx));
                    var vy = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(sy));
                    var vz = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(sz));
                    var finite = Vector128.LessThan(Vector128.Abs(vx), posInf)
                        & Vector128.LessThan(Vector128.Abs(vy), posInf)
                        & Vector128.LessThan(Vector128.Abs(vz), posInf);
                    uint mask = Vector128.ExtractMostSignificantBits(finite);
                    if (mask == 0xFu)
                    {
                        vMinX = Vector128.Min(vMinX, vx);
                        vMinY = Vector128.Min(vMinY, vy);
                        vMinZ = Vector128.Min(vMinZ, vz);
                        vMaxX = Vector128.Max(vMaxX, vx);
                        vMaxY = Vector128.Max(vMaxY, vy);
                        vMaxZ = Vector128.Max(vMaxZ, vz);
                        hasPoint = true;
                    }
                    else if (mask != 0u)
                    {
                        for (int k = 0; k < 4; k++)
                        {
                            if ((mask & (1u << k)) != 0u)
                            {
                                var p = Unsafe.Add(ref vRef, i + k);
                                accMin = Vector3.ComponentMin(accMin, p);
                                accMax = Vector3.ComponentMax(accMax, p);
                                hasPoint = true;
                            }
                        }
                    }
                }

                for (int k = 0; k < 4; k++)
                {
                    float mx = vMinX.GetElement(k);
                    if (mx < float.PositiveInfinity)
                    {
                        accMin = Vector3.ComponentMin(accMin, new Vector3(mx, vMinY.GetElement(k), vMinZ.GetElement(k)));
                        accMax = Vector3.ComponentMax(accMax, new Vector3(vMaxX.GetElement(k), vMaxY.GetElement(k), vMaxZ.GetElement(k)));
                    }
                }
            }

            for (; i < count; i++)
            {
                var vertex = vertices[i];
                if (!IsFinitePoint(vertex))
                {
                    continue;
                }

                accMin = Vector3.ComponentMin(accMin, vertex);
                accMax = Vector3.ComponentMax(accMax, vertex);
                hasPoint = true;
            }

            if (hasPoint)
            {
                min = accMin;
                max = accMax;
            }
        }

        private static void GetRobustMeshPreviewGeometryBounds(Vector3[] vertices, out Vector3 min, out Vector3 max)
        {
            min = Vector3.Zero;
            max = Vector3.Zero;
            if (vertices.Length == 0)
            {
                return;
            }

            var stride = Math.Max(1, (int)Math.Ceiling(vertices.Length / (double)PreviewBoundsSampleLimit));
            var capacity = Math.Min(PreviewBoundsSampleLimit, (vertices.Length + stride - 1) / stride);
            var x = new float[capacity];
            var y = new float[capacity];
            var z = new float[capacity];
            var count = 0;
            for (var i = 0; i < vertices.Length && count < capacity; i += stride)
            {
                var point = vertices[i];
                if (!IsFinitePoint(point))
                {
                    continue;
                }

                x[count] = point.X;
                y[count] = point.Y;
                z[count] = point.Z;
                count++;
            }

            if (count == 0)
            {
                return;
            }

            Array.Sort(x, 0, count);
            Array.Sort(y, 0, count);
            Array.Sort(z, 0, count);
            var lowerIndex = count < PreviewBoundsMinimumTrimCount
                ? 0
                : Math.Clamp((int)Math.Floor((count - 1) * PreviewBoundsTrimFraction), 0, count - 1);
            var upperIndex = count < PreviewBoundsMinimumTrimCount
                ? count - 1
                : Math.Clamp((int)Math.Ceiling((count - 1) * (1f - PreviewBoundsTrimFraction)), lowerIndex, count - 1);

            min = new Vector3(x[lowerIndex], y[lowerIndex], z[lowerIndex]);
            max = new Vector3(x[upperIndex], y[upperIndex], z[upperIndex]);

            var robustSize = max - min;
            if (Math.Max(robustSize.X, Math.Max(robustSize.Y, robustSize.Z)) <= 1e-5f)
            {
                GetMeshPreviewGeometryBounds(vertices, out min, out max);
            }
        }
    }
}
