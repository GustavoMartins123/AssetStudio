using System.Collections.Generic;

namespace AssetStudio;

public partial class ModelConverter
{
    private enum BoneSource { None, Renderer, NameHashes }

    private BoneSource SelectBoneSource(Mesh mesh, SkinnedMeshRenderer? renderer, int bindPoseCount)
    {
        int verifiedTransforms = 0;
        if (renderer?.m_Bones is { } bones && bones.Length == bindPoseCount)
        {
            foreach (var bone in bones)
                if (TryGetBoneTransform(bone, renderer, out _))
                    verifiedTransforms++;

            if (verifiedTransforms == bindPoseCount)
                return BoneSource.Renderer;
        }

        // A tie deliberately keeps the renderer's order and transform bindings.
        if (mesh.m_BoneNameHashes is { } hashes && hashes.Length == bindPoseCount)
        {
            int verifiedHashes = 0;
            foreach (var hash in hashes)
                if (TryResolveBonePathFromHash(hash, out _))
                    verifiedHashes++;

            if (verifiedHashes > verifiedTransforms)
                return BoneSource.NameHashes;
        }

        return verifiedTransforms > 0 ? BoneSource.Renderer : BoneSource.None;
    }

    private void BuildSkeleton(Mesh mesh, SkinnedMeshRenderer? renderer, ImportedMesh target, bool synthesizeBindPoseSkeletonIfUnbound)
    {
        if (mesh.m_BindPose is not { Length: > 0 } poses)
            return;

        var source = SelectBoneSource(mesh, renderer, poses.Length);
        if (source == BoneSource.None)
        {
            if (synthesizeBindPoseSkeletonIfUnbound && HasAnyNonZeroSkinWeights(mesh))
                BuildStandaloneSkeleton(mesh, target);
            return;
        }

        target.BoneList = new List<ImportedBone>(poses.Length);
        for (int i = 0; i < poses.Length; i++)
        {
            var bone = new ImportedBone();
            if (source == BoneSource.Renderer)
            {
                if (TryGetBoneTransform(renderer!.m_Bones[i], renderer, out var transform))
                    bone.Path = GetTransformPath(transform);
            }
            else if (TryResolveBonePathFromHash(mesh.m_BoneNameHashes![i], out var path))
            {
                bone.Path = path;
            }
            bone.Matrix = ImportedBindPose(poses[i]);
            target.BoneList.Add(bone);
        }
    }

    private void BuildStandaloneSkeleton(Mesh mesh, ImportedMesh target)
    {
        // Standalone skinned mesh exported without a companion SkinnedMeshRenderer or Avatar
        // (e.g. modular clothing/outfit mesh in a stripped bundle): synthesize bind-pose bone frames
        // directly from invert(m_BindPose[b]) so all bones and vertex skin weights survive FBX/GLB export!
        var boneCount = mesh.m_BindPose!.Length;
        var skeletonContainer = RootFrame?.FindChild("BindPoseSkeleton", recursive: false);
        if (skeletonContainer == null)
        {
            skeletonContainer = CreateFrame("BindPoseSkeleton", Vector3.Zero, new Quaternion(0, 0, 0, 1), Vector3.One);
            RootFrame?.AddChild(skeletonContainer);
        }

        target.BoneList = new List<ImportedBone>(boneCount);
        for (int b = 0; b < boneCount; b++)
        {
            var bp = mesh.m_BindPose[b];
            uint boneHash = (mesh.m_BoneNameHashes != null && b < mesh.m_BoneNameHashes.Length)
                ? mesh.m_BoneNameHashes[b]
                : 0u;
            string boneName = boneHash != 0u
                ? $"Bone_{b:D3}_{boneHash:X8}"
                : $"Bone_{b:D3}";

            var existingBone = skeletonContainer.FindChild(boneName, recursive: false);
            if (existingBone == null)
            {
                var (t, q, s) = ExtractUnityRestTrsFromBindPose(bp);
                existingBone = CreateFrame(boneName, t, q, s);
                skeletonContainer.AddChild(existingBone);
            }

            target.BoneList.Add(new ImportedBone
            {
                Path = existingBone.Path,
                Matrix = ImportedBindPose(bp)
            });
        }
    }

    private ImportedMorph? BuildMorphs(Mesh mesh, ImportedMesh target)
    {
        if (mesh.m_Shapes?.channels is not { Length: > 0 } channels)
            return null;

        var morph = new ImportedMorph
        {
            Path = target.Path,
            Channels = new List<ImportedMorphChannel>(channels.Length)
        };
        for (int i = 0; i < channels.Length; i++)
        {
            var shapeChannel = channels[i];
            var cleanChannelName = NormalizeBlendShapeChannelName(shapeChannel.name);
            RegisterMorphChannelHashes(shapeChannel, cleanChannelName);

            var channel = new ImportedMorphChannel
            {
                Name = cleanChannelName,
                KeyframeList = new List<ImportedMorphKeyframe>(shapeChannel.frameCount)
            };
            morph.Channels.Add(channel);

            var frameEnd = shapeChannel.frameIndex + shapeChannel.frameCount;
            for (int frameIdx = shapeChannel.frameIndex; frameIdx < frameEnd; frameIdx++)
            {
                if (frameIdx < 0 || frameIdx >= mesh.m_Shapes.fullWeights.Length || frameIdx >= mesh.m_Shapes.shapes.Length)
                    break;
                var shape = mesh.m_Shapes.shapes[frameIdx];
                var keyframe = new ImportedMorphKeyframe
                {
                    Weight = mesh.m_Shapes.fullWeights[frameIdx],
                    hasNormals = shape.hasNormals,
                    hasTangents = shape.hasTangents,
                    VertexList = new List<ImportedMorphVertex>((int)shape.vertexCount)
                };
                channel.KeyframeList.Add(keyframe);

                var vertexEnd = shape.firstVertex + shape.vertexCount;
                for (uint j = shape.firstVertex; j < vertexEnd; j++)
                {
                    if (j >= (uint)mesh.m_Shapes.vertices.Length)
                        break;
                    var morphVertex = mesh.m_Shapes.vertices[j];
                    if (morphVertex.index >= (uint)target.VertexList.Count)
                        continue;
                    var sourceVertex = target.VertexList[(int)morphVertex.index];
                    var destVertex = new ImportedMorphVertex
                    {
                        Index = morphVertex.index,
                        Vertex = new ImportedVertex
                        {
                            Vertex = sourceVertex.Vertex + new Vector3(-morphVertex.vertex.X, morphVertex.vertex.Y, morphVertex.vertex.Z)
                        }
                    };
                    if (shape.hasNormals)
                    {
                        destVertex.Vertex.Normal = new Vector3(-morphVertex.normal.X, morphVertex.normal.Y, morphVertex.normal.Z);
                    }
                    if (shape.hasTangents)
                    {
                        destVertex.Vertex.Tangent = new Vector4(-morphVertex.tangent.X, morphVertex.tangent.Y, morphVertex.tangent.Z, 0);
                    }
                    keyframe.VertexList.Add(destVertex);
                }
            }
        }
        return morph;
    }
}
