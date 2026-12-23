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
    internal static Dictionary<string, NumericsMatrix4x4> BuildObjectMatrices(NumericsMatrix4x4 world, NumericsMatrix4x4 view, NumericsMatrix4x4 projection)
    {
        var modelView = world * view;
        var modelViewProjection = modelView * projection;
        if (!NumericsMatrix4x4.Invert(world, out var inverseWorld))
        {
            inverseWorld = NumericsMatrix4x4.Identity;
        }

        if (!NumericsMatrix4x4.Invert(modelView, out var inverseModelView))
        {
            inverseModelView = NumericsMatrix4x4.Identity;
        }

        var inverseTransposeModelView = NumericsMatrix4x4.Transpose(inverseModelView);
        return new Dictionary<string, NumericsMatrix4x4>(StringComparer.Ordinal)
        {
            ["glstate_matrix_mvp"] = modelViewProjection,
            ["unity_MatrixMVP"] = modelViewProjection,
            ["glstate_matrix_modelview0"] = modelView,
            ["unity_MatrixMV"] = modelView,
            ["glstate_matrix_invtrans_modelview0"] = inverseTransposeModelView,
            ["unity_MatrixITMV"] = inverseTransposeModelView,
            ["_Object2World"] = world,
            ["unity_ObjectToWorld"] = world,
            ["_World2Object"] = inverseWorld,
            ["unity_WorldToObject"] = inverseWorld
        };
    }

    internal static uint[] ConvertSceneIndices(int[] indicesRightHanded)
    {
        int len = indicesRightHanded.Length / 3 * 3;
        if (len == 0)
        {
            return Array.Empty<uint>();
        }

        var indices = new uint[len];
        MemoryMarshal.Cast<int, uint>(indicesRightHanded.AsSpan(0, len)).CopyTo(indices);
        return indices;
    }

    internal static PreparedScene3DShaderMesh BuildSceneMeshVertices(
        Mesh mesh,
        int firstSubMesh = 0,
        int subMeshCount = 0,
        float[]? positionOverride = null,
        float[]? normalOverride = null)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        var payload = Scene3DMeshGeometryBuilder.BuildFromMesh(
            mesh,
            firstSubMesh,
            subMeshCount,
            positionOverride,
            normalOverride,
            deformedFrame: positionOverride != null,
            out var sourceVertexIndices);
        if (!payload.IsValid)
        {
            throw new InvalidDataException("The scene mesh has no triangles.");
        }

        var interleaved = payload.InterleavedPosNormUv;
        int vertexCount = interleaved.Length / Scene3DMeshGeometryPayload.VertexFloatStride;
        int meshVertexCount = mesh.m_VertexCount;
        var vertices = new ShaderPreviewRenderer.Vertex[vertexCount];

        var tangents = mesh.m_Tangents;
        bool hasTangents = tangents != null && meshVertexCount > 0 && tangents.Length >= meshVertexCount * 4;
        var colors = mesh.m_Colors;
        bool hasColors = colors != null && meshVertexCount > 0 && colors.Length >= meshVertexCount * 4;
        var channels = new (float[]? Values, int Stride)[8];
        if (meshVertexCount > 0)
        {
            for (int channel = 0; channel < channels.Length; channel++)
            {
                var values = mesh.GetUV(channel);
                if (values == null || values.Length == 0)
                {
                    continue;
                }
                if (values.Length % meshVertexCount != 0)
                {
                    continue;
                }
                int stride = values.Length / meshVertexCount;
                if (stride is < 1 or > 4)
                {
                    continue;
                }
                channels[channel] = (values, stride);
            }
        }

        Span<NumericsVector4> uv = stackalloc NumericsVector4[8];
        bool[]? validAuthoredTangents = hasTangents ? new bool[vertexCount] : null;
        bool anyMissingTangent = !hasTangents;

        for (int v = 0; v < vertexCount; v++)
        {
            int o = v * Scene3DMeshGeometryPayload.VertexFloatStride;
            int srcV = sourceVertexIndices != null && v < sourceVertexIndices.Length ? sourceVertexIndices[v] : v;
            bool validSource = (uint)srcV < (uint)meshVertexCount;
            var position = new NumericsVector4(-interleaved[o], interleaved[o + 1], interleaved[o + 2], 1f);
            var normal = new NumericsVector4(-interleaved[o + 3], interleaved[o + 4], interleaved[o + 5], 0f);

            var tangent = new NumericsVector4(1f, 0f, 0f, 1f);
            if (hasTangents && validSource)
            {
                int to = srcV * 4;
                float tx = tangents![to], ty = tangents[to + 1], tz = tangents[to + 2], tw = tangents[to + 3];
                if (float.IsFinite(tx) && float.IsFinite(ty) && float.IsFinite(tz) && float.IsFinite(tw)
                    && (tx * tx + ty * ty + tz * tz) > 1e-8f)
                {
                    tangent = new NumericsVector4(tx, ty, tz, tw == 0f ? 1f : tw);
                    validAuthoredTangents![v] = true;
                }
                else
                {
                    anyMissingTangent = true;
                }
            }

            var color = NumericsVector4.One;
            if (hasColors && validSource)
            {
                int co = srcV * 4;
                float cr = colors![co], cg = colors[co + 1], cb = colors[co + 2], ca = colors[co + 3];
                if (float.IsFinite(cr) && float.IsFinite(cg) && float.IsFinite(cb) && float.IsFinite(ca))
                {
                    color = new NumericsVector4(cr, cg, cb, ca);
                }
            }

            for (int channel = 0; channel < channels.Length; channel++)
            {
                var (values, stride) = channels[channel];
                NumericsVector4 coordinate = default;
                if (values != null && validSource)
                {
                    int baseIdx = srcV * stride;
                    for (int c = 0; c < stride; c++)
                    {
                        float val = values[baseIdx + c];
                        coordinate[c] = float.IsFinite(val) ? val : 0f;
                    }
                }
                else if (channel == 0)
                {
                    coordinate = new NumericsVector4(interleaved[o + 6], interleaved[o + 7], 0f, 0f);
                }
                uv[channel] = coordinate;
            }

            NumericsVector4 weights = NumericsVector4.UnitX;
            NumericsVector4 indicesAsUint = default;
            NumericsVector4 indicesAsFloat = default;
            if (validSource && mesh.m_Skin is { } skin && srcV < skin.Length && skin[srcV] is { } bones
                && bones.weight != null && bones.boneIndex != null)
            {
                int count = Math.Min(4, Math.Min(bones.weight.Length, bones.boneIndex.Length));
                if (count > 0)
                {
                    weights = default;
                    for (int c = 0; c < count; c++)
                    {
                        float bw = bones.weight[c];
                        weights[c] = float.IsFinite(bw) ? bw : 0f;
                        int bi = bones.boneIndex[c];
                        indicesAsFloat[c] = bi;
                        indicesAsUint[c] = BitConverter.Int32BitsToSingle(bi);
                    }
                }
            }

            vertices[v] = new ShaderPreviewRenderer.Vertex(
                position, normal, tangent, color,
                uv[0], uv[1], uv[2], uv[3], uv[4], uv[5], uv[6], uv[7],
                weights, indicesAsUint, indicesAsFloat);
        }

        var indices = ConvertSceneIndices(payload.Indices);
        if (vertices.Length == 0 || indices.Length < 3)
        {
            throw new InvalidDataException("The scene mesh has no triangles.");
        }

        if (anyMissingTangent)
        {
            SynthesizeUvSpaceTangents(vertices, indices, validAuthoredTangents);
        }

        return new PreparedScene3DShaderMesh(vertices, indices) { Occluder = payload.OccluderMesh };
    }

    internal static void SynthesizeUvSpaceTangents(
        ShaderPreviewRenderer.Vertex[] vertices,
        ReadOnlySpan<uint> indices,
        bool[]? preserveAuthored = null)
    {
        int vertexCount = vertices.Length;
        if (vertexCount == 0)
        {
            return;
        }

        var tan1 = new NumericsVector3[vertexCount];
        var tan2 = new NumericsVector3[vertexCount];

        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            uint ui0 = indices[i];
            uint ui1 = indices[i + 1];
            uint ui2 = indices[i + 2];
            if (ui0 >= (uint)vertexCount || ui1 >= (uint)vertexCount || ui2 >= (uint)vertexCount)
            {
                continue;
            }

            int i0 = (int)ui0;
            int i1 = (int)ui1;
            int i2 = (int)ui2;

            var p0 = vertices[i0].Position;
            var p1 = vertices[i1].Position;
            var p2 = vertices[i2].Position;
            var w0 = vertices[i0].Uv;
            var w1 = vertices[i1].Uv;
            var w2 = vertices[i2].Uv;

            float x1 = p1.X - p0.X, y1 = p1.Y - p0.Y, z1 = p1.Z - p0.Z;
            float x2 = p2.X - p0.X, y2 = p2.Y - p0.Y, z2 = p2.Z - p0.Z;
            float s1 = w1.X - w0.X, t1 = w1.Y - w0.Y;
            float s2 = w2.X - w0.X, t2 = w2.Y - w0.Y;

            float det = s1 * t2 - s2 * t1;
            if (!float.IsFinite(det) || MathF.Abs(det) <= 1e-12f)
            {
                continue;
            }

            float r = 1f / det;
            var sdir = new NumericsVector3((t2 * x1 - t1 * x2) * r, (t2 * y1 - t1 * y2) * r, (t2 * z1 - t1 * z2) * r);
            var tdir = new NumericsVector3((s1 * x2 - s2 * x1) * r, (s1 * y2 - s2 * y1) * r, (s1 * z2 - s2 * z1) * r);
            if (!float.IsFinite(sdir.X) || !float.IsFinite(sdir.Y) || !float.IsFinite(sdir.Z)
                || !float.IsFinite(tdir.X) || !float.IsFinite(tdir.Y) || !float.IsFinite(tdir.Z))
            {
                continue;
            }

            tan1[i0] += sdir;
            tan1[i1] += sdir;
            tan1[i2] += sdir;
            tan2[i0] += tdir;
            tan2[i1] += tdir;
            tan2[i2] += tdir;
        }

        for (int v = 0; v < vertexCount; v++)
        {
            if (preserveAuthored != null && preserveAuthored[v])
            {
                continue;
            }

            var nv = vertices[v].Normal;
            var n = new NumericsVector3(nv.X, nv.Y, nv.Z);
            float nLenSq = n.LengthSquared();
            n = float.IsFinite(nLenSq) && nLenSq > 1e-12f ? n / MathF.Sqrt(nLenSq) : NumericsVector3.UnitY;

            var t = tan1[v] - n * NumericsVector3.Dot(n, tan1[v]);
            float tLenSq = t.LengthSquared();
            NumericsVector4 synthesized;
            if (float.IsFinite(tLenSq) && tLenSq > 1e-10f)
            {
                t /= MathF.Sqrt(tLenSq);
                float handedness = NumericsVector3.Dot(NumericsVector3.Cross(n, t), tan2[v]) < 0f ? -1f : 1f;
                synthesized = new NumericsVector4(t, handedness);
            }
            else
            {
                var refAxis = MathF.Abs(n.Y) < 0.99f ? NumericsVector3.UnitY : NumericsVector3.UnitX;
                t = NumericsVector3.Normalize(NumericsVector3.Cross(refAxis, n));
                synthesized = new NumericsVector4(t, 1f);
            }

            vertices[v] = vertices[v] with { Tangent = synthesized };
        }
    }
}
