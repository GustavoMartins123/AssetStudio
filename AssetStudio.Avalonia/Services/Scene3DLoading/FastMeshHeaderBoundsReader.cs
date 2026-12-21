#nullable enable
using System;
using System.IO;
using AssetStudio;

namespace AssetStudio.Avalonia.Services.Scene3DLoading;

internal static class FastMeshHeaderBoundsReader
{
    /// <summary>
    /// Reads only <c>m_Name</c> and <c>m_SubMeshes</c> local AABBs from a Unity <see cref="Mesh"/>
    /// binary record without allocating index buffers, vertex streams, blendshapes, or compressed meshes.
    /// Returns <see langword="false"/> when AABBs are missing/empty or the mesh predates Unity 3.0 so
    /// callers can fall back cleanly to full <see cref="Mesh"/> decoding.
    /// </summary>
    public static bool TryReadFastMeshHeaderBounds(ObjectReader reader, out FastMeshHeaderBounds? bounds)
    {
        bounds = null;
        if (reader == null || reader.type != ClassIDType.Mesh || reader.version is not { Length: >= 2 })
        {
            return false;
        }

        try
        {
            reader.Reset();
            long objectEnd = reader.byteStart + reader.byteSize;
            if (objectEnd > reader.BaseStream.Length)
            {
                objectEnd = reader.BaseStream.Length;
            }

            if (reader.platform == BuildTarget.NoTarget)
            {
                _ = reader.ReadUInt32(); // m_ObjectHideFlags
                _ = new PPtr<EditorExtension>(reader);
                _ = new PPtr<AssetStudio.Object>(reader);
            }

            string name = reader.ReadAlignedString() ?? string.Empty;
            var version = reader.version;
            if (version[0] < 3)
            {
                return false;
            }

            if (version[0] == 3 && version[1] < 5)
            {
                _ = reader.ReadInt32(); // m_Use16BitIndices
            }

            if (reader.Position + sizeof(int) > objectEnd)
            {
                return false;
            }

            int subMeshCount = reader.ReadInt32();
            if (subMeshCount <= 0)
            {
                return false;
            }

            int prefixBytes = 12 // firstByte (4) + indexCount (4) + topology (4)
                + (version[0] < 4 ? 4 : 0) // triangleCount (4)
                + ((version[0] > 2017 || (version[0] == 2017 && version[1] >= 3)) ? 4 : 0) // baseVertex (4)
                + 8; // firstVertex (4) + vertexCount (4)
            int subMeshByteSize = prefixBytes + 24; // + AABB (6 floats)
            long remaining = objectEnd - reader.Position;
            if (remaining < 0 || (long)subMeshCount * subMeshByteSize > remaining)
            {
                return false;
            }

            var subBounds = new (System.Numerics.Vector3 Min, System.Numerics.Vector3 Max)[subMeshCount];
            var fullMin = new System.Numerics.Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
            var fullMax = new System.Numerics.Vector3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
            bool anyValidAabb = false;

            for (int s = 0; s < subMeshCount; s++)
            {
                reader.Position += prefixBytes;
                float cx = reader.ReadSingle();
                float cy = reader.ReadSingle();
                float cz = reader.ReadSingle();
                float ex = reader.ReadSingle();
                float ey = reader.ReadSingle();
                float ez = reader.ReadSingle();

                var c = new System.Numerics.Vector3(-cx, cy, cz);
                var e = new System.Numerics.Vector3(MathF.Abs(ex), MathF.Abs(ey), MathF.Abs(ez));
                if (float.IsFinite(c.X) && float.IsFinite(c.Y) && float.IsFinite(c.Z)
                    && float.IsFinite(e.X) && float.IsFinite(e.Y) && float.IsFinite(e.Z)
                    && e.LengthSquared() > 1e-8f)
                {
                    var min = c - e;
                    var max = c + e;
                    subBounds[s] = (min, max);
                    Scene3DSceneBuilder.ExpandSceneBounds(min, max, ref fullMin, ref fullMax, ref anyValidAabb);
                }
            }

            if (!anyValidAabb)
            {
                return false;
            }

            for (int s = 0; s < subBounds.Length; s++)
            {
                if ((subBounds[s].Max - subBounds[s].Min).LengthSquared() <= 1e-8f)
                {
                    subBounds[s] = (fullMin, fullMax);
                }
            }

            bounds = new FastMeshHeaderBounds(name, subMeshCount, subBounds, fullMin, fullMax);
            return true;
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or IOException or ArgumentOutOfRangeException)
        {
            bounds = null;
            return false;
        }
    }

    public static bool TryReadFastMeshHeaderBounds(
        SerializedFile sf,
        long pathId,
        out FastMeshHeaderBounds? bounds,
        FileReader? reusableReader = null,
        bool allowFullMeshFallback = false)
    {
        bounds = null;
        if (sf == null || pathId == 0)
        {
            return false;
        }

        if (sf.TryGetObject(pathId, out var existing) && existing is Mesh existingMesh)
        {
            bounds = ExtractBoundsFromMeshObject(existingMesh, allowFullMeshFallback);
            return bounds != null;
        }

        if (sf.ObjectInfoDic == null
            || !sf.ObjectInfoDic.TryGetValue(pathId, out var info)
            || info == null
            || info.classID != (int)ClassIDType.Mesh)
        {
            return false;
        }

        FileReader? ownedClone = null;
        try
        {
            FileReader? effectiveReader = reusableReader;
            if (effectiveReader == null)
            {
                if (sf.reader == null)
                {
                    return false;
                }
                ownedClone = sf.reader.Clone();
                effectiveReader = ownedClone;
            }

            if (TryReadFastMeshHeaderBounds(new ObjectReader(effectiveReader, sf, info), out bounds) && bounds != null)
            {
                return true;
            }

            if (!allowFullMeshFallback)
            {
                return false;
            }

            var fullMesh = AssetsManager.CreateObjectFromReader(new ObjectReader(effectiveReader, sf, info)) as Mesh;
            if (fullMesh == null)
            {
                return false;
            }

            bounds = ExtractBoundsFromMeshObject(fullMesh, allowVertexFallback: true);
            return bounds != null;
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or IOException or ObjectDisposedException)
        {
            bounds = null;
            return false;
        }
        finally
        {
            ownedClone?.Dispose();
        }
    }

    private static FastMeshHeaderBounds? ExtractBoundsFromMeshObject(Mesh mesh, bool allowVertexFallback)
    {
        int subCount = mesh.m_SubMeshes is { Length: > 0 } ? mesh.m_SubMeshes.Length : 1;
        var subBounds = new (System.Numerics.Vector3 Min, System.Numerics.Vector3 Max)[subCount];
        var fullMin = new System.Numerics.Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
        var fullMax = new System.Numerics.Vector3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
        bool anyValidAabb = false;

        if (mesh.m_SubMeshes is { Length: > 0 })
        {
            for (int s = 0; s < mesh.m_SubMeshes.Length; s++)
            {
                var sm = mesh.m_SubMeshes[s];
                if (sm?.localAABB != null)
                {
                    var c = new System.Numerics.Vector3(-sm.localAABB.m_Center.X, sm.localAABB.m_Center.Y, sm.localAABB.m_Center.Z);
                    var e = new System.Numerics.Vector3(
                        MathF.Abs(sm.localAABB.m_Extent.X),
                        MathF.Abs(sm.localAABB.m_Extent.Y),
                        MathF.Abs(sm.localAABB.m_Extent.Z));
                    if (float.IsFinite(c.X) && float.IsFinite(c.Y) && float.IsFinite(c.Z)
                        && float.IsFinite(e.X) && float.IsFinite(e.Y) && float.IsFinite(e.Z)
                        && e.LengthSquared() > 1e-8f)
                    {
                        var min = c - e;
                        var max = c + e;
                        subBounds[s] = (min, max);
                        Scene3DSceneBuilder.ExpandSceneBounds(min, max, ref fullMin, ref fullMax, ref anyValidAabb);
                    }
                }
            }
        }

        if (!anyValidAabb)
        {
            if (!allowVertexFallback)
            {
                return null;
            }

            mesh.EnsureProcessed();
            if (mesh.m_VertexCount <= 0 || mesh.m_Vertices is not { Length: >= 3 })
            {
                return null;
            }

            int posStride = mesh.m_Vertices.Length == mesh.m_VertexCount * 4 ? 4 : 3;
            int count = Math.Min(mesh.m_VertexCount, mesh.m_Vertices.Length / posStride);
            for (int i = 0; i < count; i++)
            {
                int po = i * posStride;
                float x = -mesh.m_Vertices[po + 0];
                float y = mesh.m_Vertices[po + 1];
                float z = mesh.m_Vertices[po + 2];
                if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
                {
                    continue;
                }
                var p = new System.Numerics.Vector3(x, y, z);
                Scene3DSceneBuilder.ExpandSceneBounds(p, p, ref fullMin, ref fullMax, ref anyValidAabb);
            }

            if (!anyValidAabb)
            {
                return null;
            }
        }

        for (int s = 0; s < subBounds.Length; s++)
        {
            if ((subBounds[s].Max - subBounds[s].Min).LengthSquared() <= 1e-8f)
            {
                subBounds[s] = (fullMin, fullMax);
            }
        }

        return new FastMeshHeaderBounds(mesh.m_Name ?? string.Empty, subCount, subBounds, fullMin, fullMax);
    }
}
