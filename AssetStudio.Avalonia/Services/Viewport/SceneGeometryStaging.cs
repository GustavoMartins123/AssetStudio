#nullable enable
using System;
using System.Collections.Generic;

namespace AssetStudio.Avalonia.Services.Viewport;

/// <summary>CPU preparation for eager scenes, streaming colliders and standalone models.
/// Geometry buffers are handed off by reference and never copied for queueing.</summary>
internal static class SceneGeometryStaging
{
    internal static bool PrepareFull(Scene3DPreviewSnapshot snapshot, int generation, SceneUploadQueue uploads)
    {
        var unique = snapshot.UniqueMeshes;
        var prepared = new MeshPreviewControl.PreparedUniqueMeshCpu[unique.Count];
        for (int i = 0; i < unique.Count; i++)
        {
            if (generation != uploads.Generation) return false;
            prepared[i] = PrepareUnique(unique[i]);
        }

        return uploads.TryPublish(generation, prepared, snapshot);
    }

    internal static List<PendingScene3DMeshUpload>? PrepareInline(Scene3DPreviewSnapshot snapshot, int generation,
        bool streaming, out long bytes)
    {
        bytes = 0;
        List<PendingScene3DMeshUpload>? batch = null;
        var unique = snapshot.UniqueMeshes;
        for (int i = 0; i < unique.Count; i++)
        {
            var mesh = unique[i];
            Scene3DMeshGeometryPayload? payload;
            if (mesh.PreparedGeometry is { IsValid: true } prebuilt)
            {
                payload = prebuilt;
                if (!streaming) mesh.PreparedGeometry = null;
            }
            else if (streaming)
            {
                if (mesh.ColliderGeometry == null) continue;
                payload = Scene3DMeshGeometryBuilder.BuildFromCollider(mesh.ColliderGeometry);
            }
            else
            {
                payload = Scene3DMeshGeometryBuilder.BuildFromUniqueMesh(mesh);
            }
            if (!payload.IsValid) continue;
            batch ??= new List<PendingScene3DMeshUpload>(streaming ? 16 : unique.Count);
            batch.Add(new PendingScene3DMeshUpload(generation, mesh.MeshIndex, payload));
            bytes += payload.EstimatedCpuBytes;
        }
        return batch;
    }

    internal static MeshPreviewControl.PreparedUniqueMeshCpu PrepareUnique(Scene3DUniqueMesh unique)
    {
        var payload = Scene3DMeshGeometryBuilder.BuildFromUniqueMesh(unique);
        return new MeshPreviewControl.PreparedUniqueMeshCpu
        {
            InterleavedPosNormUv = payload.InterleavedPosNormUv,
            Indices = payload.Indices,
            OccluderMesh = payload.OccluderMesh
        };
    }
}
