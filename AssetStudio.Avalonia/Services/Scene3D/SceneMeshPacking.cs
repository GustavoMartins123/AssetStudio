#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Vulkan;

namespace AssetStudio.Avalonia.Services.Scene3D;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Vector3 = System.Numerics.Vector3;

internal static class SceneMeshPacking
{
    public static void UploadPreparedMesh(
        D3D11ShaderPreviewRenderer.SceneRenderer renderer,
        int meshKey,
        PreparedScene3DShaderMesh preparedMesh)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentNullException.ThrowIfNull(preparedMesh);

        if (preparedMesh.PrepackedSplit is { } prepacked)
        {
            renderer.AddPrepackedMesh(
                meshKey,
                prepacked.Stream0,
                prepacked.Stream1,
                prepacked.Stream2,
                prepacked.Indices,
                prepacked.LocalMin,
                prepacked.LocalMax);
        }
        else
        {
            renderer.AddMesh(meshKey, preparedMesh.Vertices, preparedMesh.Indices);
        }
    }

    public static PreparedScene3DShaderMesh BuildPrepackedFromPayload(Scene3DMeshGeometryPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        try
        {
            if (payload.SourceMesh != null)
            {
                var fromSource = ShaderPreviewRenderer.BuildDirectSplitSceneMesh(
                    payload.SourceMesh,
                    payload.FirstSubMesh,
                    payload.SubMeshCount);
                return new PreparedScene3DShaderMesh(Array.Empty<ShaderPreviewRenderer.Vertex>(), fromSource.Indices)
                {
                    HasFullVertexData = true,
                    Occluder = payload.OccluderMesh,
                    PrepackedSplit = fromSource
                };
            }

            var prepacked = ShaderPreviewRenderer.BuildDirectSplitSceneMeshFromInterleaved(
                payload.InterleavedPosNormUv,
                payload.Indices,
                payload.Uv1);
            return new PreparedScene3DShaderMesh(Array.Empty<ShaderPreviewRenderer.Vertex>(), prepacked.Indices)
            {
                HasFullVertexData = false,
                Occluder = payload.OccluderMesh,
                PrepackedSplit = prepacked
            };
        }
        catch
        {
            return Scene3DShaderAssetSession.ConvertPayloadToVertices(payload);
        }
    }

    public static PreparedScene3DShaderMesh BuildPrepackedFromAnimatedFrame(Scene3DAnimatedMeshFrame frame)
    {
        try
        {
            if (frame.SourceMesh != null && frame.UnityPositions != null)
            {
                var prepacked = ShaderPreviewRenderer.BuildDirectSplitSceneMesh(
                    frame.SourceMesh,
                    frame.FirstSubMesh,
                    frame.SubMeshCount,
                    frame.UnityPositions,
                    frame.UnityNormals);
                return new PreparedScene3DShaderMesh(Array.Empty<ShaderPreviewRenderer.Vertex>(), prepacked.Indices)
                {
                    HasFullVertexData = true,
                    PrepackedSplit = prepacked
                };
            }

            if (frame.SourceMesh != null && (frame.Vertices == null || frame.Vertices.Length == 0))
            {
                var prepacked = ShaderPreviewRenderer.BuildDirectSplitSceneMesh(
                    frame.SourceMesh,
                    frame.FirstSubMesh,
                    frame.SubMeshCount);
                return new PreparedScene3DShaderMesh(Array.Empty<ShaderPreviewRenderer.Vertex>(), prepacked.Indices)
                {
                    HasFullVertexData = true,
                    PrepackedSplit = prepacked
                };
            }

            if (frame.Vertices != null && frame.Indices != null)
            {
                var prepacked = ShaderPreviewRenderer.BuildDirectSplitSceneMeshFromInterleaved(frame.Vertices, frame.Indices);
                return new PreparedScene3DShaderMesh(Array.Empty<ShaderPreviewRenderer.Vertex>(), prepacked.Indices)
                {
                    HasFullVertexData = false,
                    PrepackedSplit = prepacked
                };
            }
        }
        catch
        {
        }

        return Scene3DShaderAssetSession.BuildAnimatedMeshVertices(frame);
    }

}
