#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace AssetStudio.Avalonia.Services;

using Matrix4x4 = System.Numerics.Matrix4x4;
using NQuaternion = System.Numerics.Quaternion;
using NVector3 = System.Numerics.Vector3;
using OtkQuaternion = OpenTK.Mathematics.Quaternion;
using OtkVector3 = OpenTK.Mathematics.Vector3;

public sealed record Scene3DAnimationChoice(string Name, int Index)
{
    public override string ToString() => Name;
}

public sealed record Scene3DAnimatedMeshFrame(
    int[] Indices,
    float[] Vertices,
    Mesh? SourceMesh = null,
    int FirstSubMesh = 0,
    int SubMeshCount = 0,
    float[]? UnityPositions = null,
    float[]? UnityNormals = null);

public sealed record Scene3DAnimationFrame(
    IReadOnlyList<Scene3DLiveTransformOverride> Transforms,
    IReadOnlyDictionary<int, Scene3DAnimatedMeshFrame> Meshes);

internal sealed class Scene3DAnimationClipSet
{
    private Scene3DAnimationClipSet(Transform root, string ownerName, Avatar? avatar, IReadOnlyList<AnimationClip> clips)
    {
        Root = root;
        OwnerName = ownerName;
        Avatar = avatar;
        Clips = clips;
    }

    public Transform Root { get; }
    public string OwnerName { get; }
    public Avatar? Avatar { get; }
    public IReadOnlyList<AnimationClip> Clips { get; }

    public static Scene3DAnimationClipSet? Find(GameObject start, Action<GameObject> linkComponents)
    {
        ArgumentNullException.ThrowIfNull(start);
        var visited = new HashSet<Transform>();
        var go = start;
        while (go != null)
        {
            linkComponents(go);
            var transform = Scene3DSceneBuilder.ResolveTransform(go);
            if (transform == null || !visited.Add(transform))
            {
                return null;
            }

            var clips = new List<AnimationClip>();
            Avatar? avatar = null;
            if (go.m_Animator is { } animator)
            {
                if (animator.m_Avatar != null && animator.m_Avatar.TryGet(out var resolvedAvatar))
                {
                    avatar = resolvedAvatar;
                }

                if (animator.m_Controller != null && animator.m_Controller.TryGet(out var controller))
                {
                    CollectControllerClips(controller, clips, depth: 0);
                }
            }

            if (go.m_Animation?.m_Animations is { } legacy)
            {
                foreach (var clipPtr in legacy)
                {
                    if (clipPtr != null && clipPtr.TryGet(out var clip))
                    {
                        clips.Add(clip);
                    }
                }
            }

            var distinct = clips.Distinct().ToList();
            if (distinct.Count > 0)
            {
                return new Scene3DAnimationClipSet(transform, string.IsNullOrWhiteSpace(go.m_Name) ? "GameObject" : go.m_Name, avatar, distinct);
            }

            if (transform.m_Father == null || transform.m_Father.IsNull || !transform.m_Father.TryGet(out var father)
                || father.m_GameObject == null || !father.m_GameObject.TryGet(out var parentGo))
            {
                return null;
            }

            go = parentGo;
        }

        return null;
    }

    private static void CollectControllerClips(RuntimeAnimatorController controller, List<AnimationClip> clips, int depth)
    {
        if (depth > 4)
        {
            return;
        }

        if (controller is AnimatorController animatorController && animatorController.m_AnimationClips != null)
        {
            foreach (var clipPtr in animatorController.m_AnimationClips)
            {
                if (clipPtr != null && clipPtr.TryGet(out var clip))
                {
                    clips.Add(clip);
                }
            }
        }
        else if (controller is AnimatorOverrideController overrideController)
        {
            if (overrideController.m_Clips != null)
            {
                foreach (var pair in overrideController.m_Clips)
                {
                    if (pair.m_OverrideClip != null && pair.m_OverrideClip.TryGet(out var overrideClip))
                    {
                        clips.Add(overrideClip);
                    }
                    else if (pair.m_OriginalClip != null && pair.m_OriginalClip.TryGet(out var originalClip))
                    {
                        clips.Add(originalClip);
                    }
                }
            }

            if (overrideController.m_Controller != null && overrideController.m_Controller.TryGet(out var baseController))
            {
                CollectControllerClips(baseController, clips, depth + 1);
            }
        }
    }
}

internal sealed class Scene3DAnimationRig
{
    private const int MaxNodes = 20000;
    private readonly Dictionary<string, int> _pathAliases = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<uint, int> _pathHashes = new();
    private readonly Dictionary<Transform, int> _transformIndex = new();

    private Scene3DAnimationRig()
    {
    }

    public int Count => Parents.Length;
    public int[] Parents { get; private init; } = Array.Empty<int>();
    public string[] Paths { get; private init; } = Array.Empty<string>();
    public Transform[] Transforms { get; private init; } = Array.Empty<Transform>();
    public GameObject?[] GameObjects { get; private init; } = Array.Empty<GameObject?>();
    public NVector3[] RestPositions { get; private init; } = Array.Empty<NVector3>();
    public NQuaternion[] RestRotations { get; private init; } = Array.Empty<NQuaternion>();
    public NVector3[] RestScales { get; private init; } = Array.Empty<NVector3>();
    public Matrix4x4 RootParentWorld { get; private init; } = Matrix4x4.Identity;

    public static Scene3DAnimationRig Build(Transform root)
    {
        ArgumentNullException.ThrowIfNull(root);
        var parents = new List<int>();
        var paths = new List<string>();
        var transforms = new List<Transform>();
        var gameObjects = new List<GameObject?>();
        var seen = new HashSet<Transform>();
        var queue = new Queue<(Transform Transform, int Parent, string Path)>();
        queue.Enqueue((root, -1, string.Empty));
        while (queue.Count > 0 && transforms.Count < MaxNodes)
        {
            var (transform, parent, path) = queue.Dequeue();
            if (!seen.Add(transform))
            {
                continue;
            }

            int index = transforms.Count;
            transforms.Add(transform);
            parents.Add(parent);
            paths.Add(path);
            GameObject? go = transform.m_GameObject != null && transform.m_GameObject.TryGet(out var resolvedGo) ? resolvedGo : null;
            gameObjects.Add(go);

            foreach (var childPtr in transform.m_Children ?? Array.Empty<PPtr<Transform>>())
            {
                if (childPtr == null || !childPtr.TryGet(out var child))
                {
                    continue;
                }

                string childName = child.m_GameObject != null && child.m_GameObject.TryGet(out var childGo) ? childGo.m_Name ?? string.Empty : string.Empty;
                queue.Enqueue((child, index, path.Length == 0 ? childName : path + "/" + childName));
            }
        }

        var rig = new Scene3DAnimationRig
        {
            Parents = parents.ToArray(),
            Paths = paths.ToArray(),
            Transforms = transforms.ToArray(),
            GameObjects = gameObjects.ToArray(),
            RestPositions = transforms.Select(static t => new NVector3(t.m_LocalPosition.X, t.m_LocalPosition.Y, t.m_LocalPosition.Z)).ToArray(),
            RestRotations = transforms.Select(static t => NormalizeOrIdentity(new NQuaternion(t.m_LocalRotation.X, t.m_LocalRotation.Y, t.m_LocalRotation.Z, t.m_LocalRotation.W))).ToArray(),
            RestScales = transforms.Select(static t => new NVector3(t.m_LocalScale.X, t.m_LocalScale.Y, t.m_LocalScale.Z)).ToArray(),
            RootParentWorld = root.m_Father != null && !root.m_Father.IsNull && root.m_Father.TryGet(out var rootFather)
                ? Scene3DSceneBuilder.ResolveWorldMatrix(rootFather, new Dictionary<Transform, Matrix4x4>(), new HashSet<Transform>())
                : Matrix4x4.Identity
        };

        for (int i = 0; i < rig.Count; i++)
        {
            rig._transformIndex[rig.Transforms[i]] = i;
            if (i > 0)
            {
                MeshPreviewSkeletonBuilder.AddBonePathAlias(rig._pathAliases, rig.Paths[i], i);
                uint hash = AssetStudio.Modding.SemanticGraphService.ComputeUnityBonePathHash(rig.Paths[i]);
                if (hash != 0)
                {
                    rig._pathHashes.TryAdd(hash, i);
                }
            }
        }

        return rig;
    }

    public bool TryResolvePath(string? path, out int index)
    {
        if (string.IsNullOrEmpty(MeshPreviewSkeletonBuilder.NormalizeAnimationPath(path)))
        {
            index = 0;
            return Count > 0;
        }

        return MeshPreviewSkeletonBuilder.TryResolvePathAlias(_pathAliases, path, out index);
    }

    public bool TryResolveHash(uint hash, out int index)
    {
        if (hash == 0)
        {
            index = 0;
            return Count > 0;
        }

        return _pathHashes.TryGetValue(hash, out index);
    }

    public bool TryGetTransformIndex(Transform transform, out int index) => _transformIndex.TryGetValue(transform, out index);

    public AnimationTrackSet BuildTracks(AnimationClip clip, Avatar? avatar)
    {
        ArgumentNullException.ThrowIfNull(clip);
        var tracks = new AnimationTrackSet();
        MeshPreviewAnimationEvaluator.ExtractLegacyCurves(clip, TryResolvePath, static _ => true, tracks);

        var muscleClip = clip.m_MuscleClip;
        var innerClip = muscleClip?.m_Clip;
        if (innerClip != null)
        {
            var bindings = clip.m_ClipBindingConstant;
            if (bindings == null && innerClip.m_Binding != null)
            {
                bindings = innerClip.ConvertValueArrayToGenericBinding();
            }

            if (bindings?.genericBindings != null)
            {
                MeshPreviewAnimationEvaluator.ExtractMuscleClipTracks(
                    innerClip,
                    bindings,
                    muscleClip?.m_StopTime,
                    (GenericBinding binding, out int index) => TryResolveHash(binding.path, out index),
                    static _ => true,
                    tracks);
            }
        }

        if (avatar != null && MeshPreviewSkeletonBuilder.TryBuildAvatarSkeletonFromDefaultPose(avatar, out var skeleton))
        {
            AddHumanoidTracks(clip, avatar, skeleton, tracks);
        }

        tracks.SortAll();
        return tracks;
    }

    private void AddHumanoidTracks(AnimationClip clip, Avatar avatar, AvatarDefaultSkeletonData skeleton, AnimationTrackSet tracks)
    {
        var humanoid = new AnimationTrackSet();
        if (MeshPreviewAnimationEvaluator.ExtractHumanoidMuscleTracksForAvatarSkeleton(clip, avatar, skeleton, static _ => true, humanoid) == 0)
        {
            return;
        }

        var nodePaths = new string?[skeleton.NodeCount];
        foreach (var (path, node) in skeleton.NodePathToIdx)
        {
            if (node >= 0 && node < nodePaths.Length && (nodePaths[node] == null || path.Length > nodePaths[node]!.Length))
            {
                nodePaths[node] = path;
            }
        }

        for (int node = 0; node < nodePaths.Length; node++)
        {
            if (!humanoid.HasAnyTrack(node) || !TryResolvePath(nodePaths[node], out int target) || tracks.HasAnyTrack(target))
            {
                continue;
            }

            if (humanoid.PosTracks.TryGetValue(node, out var positions))
            {
                foreach (var (time, value) in positions)
                {
                    tracks.AddPosition(target, time, value);
                }
            }

            if (humanoid.RotTracks.TryGetValue(node, out var rotations))
            {
                foreach (var (time, value) in rotations)
                {
                    tracks.AddRotation(target, time, value);
                }
            }

            if (humanoid.ScaleTracks.TryGetValue(node, out var scales))
            {
                foreach (var (time, value) in scales)
                {
                    tracks.AddScale(target, time, value);
                }
            }
        }
    }

    public bool[] ComputeAnimatedMask(AnimationTrackSet tracks)
    {
        var animated = new bool[Count];
        for (int i = 0; i < Count; i++)
        {
            animated[i] = tracks.HasAnyTrack(i) || (Parents[i] >= 0 && animated[Parents[i]]);
        }

        return animated;
    }

    public void Evaluate(AnimationTrackSet tracks, float time, Matrix4x4[] world)
    {
        for (int i = 0; i < Count; i++)
        {
            var restPosition = RestPositions[i];
            var restRotation = RestRotations[i];
            var restScale = RestScales[i];
            var position = tracks.SamplePosition(i, time, new OtkVector3(restPosition.X, restPosition.Y, restPosition.Z));
            var rotation = tracks.SampleRotation(i, time, new OtkQuaternion(restRotation.X, restRotation.Y, restRotation.Z, restRotation.W));
            var scale = tracks.SampleScale(i, time, new OtkVector3(restScale.X, restScale.Y, restScale.Z));
            var local = BuildLocal(
                new NVector3(position.X, position.Y, position.Z),
                NormalizeOrIdentity(new NQuaternion(rotation.X, rotation.Y, rotation.Z, rotation.W)),
                new NVector3(scale.X, scale.Y, scale.Z));
            world[i] = local * (Parents[i] >= 0 ? world[Parents[i]] : RootParentWorld);
        }
    }

    public void EvaluateRest(Matrix4x4[] world)
    {
        for (int i = 0; i < Count; i++)
        {
            world[i] = BuildLocal(RestPositions[i], RestRotations[i], RestScales[i]) * (Parents[i] >= 0 ? world[Parents[i]] : RootParentWorld);
        }
    }

    internal static Matrix4x4 BuildLocal(NVector3 position, NQuaternion rotation, NVector3 scale) =>
        Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(rotation) * Matrix4x4.CreateTranslation(position);

    internal static NQuaternion NormalizeOrIdentity(NQuaternion q) =>
        q.LengthSquared() < 1e-8f || !float.IsFinite(q.LengthSquared()) ? NQuaternion.Identity : NQuaternion.Normalize(q);
}

internal sealed class Scene3DSkinBinding
{
    private readonly int[] _boneNodes;
    private readonly Matrix4x4[] _staticBoneWorlds;
    private readonly Matrix4x4[] _bindPoses;
    private readonly Matrix4x4 _inverseRendererWorld;
    private readonly float[] _restPositions;
    private readonly float[]? _restNormals;
    private readonly BoneWeights4[] _weights;
    private readonly Matrix4x4[] _skinScratch;

    private Scene3DSkinBinding(
        int nodeIndex,
        Mesh mesh,
        int[] boneNodes,
        Matrix4x4[] staticBoneWorlds,
        Matrix4x4[] bindPoses,
        Matrix4x4 inverseRendererWorld,
        float[] restPositions,
        float[]? restNormals,
        BoneWeights4[] weights)
    {
        NodeIndex = nodeIndex;
        Mesh = mesh;
        _boneNodes = boneNodes;
        _staticBoneWorlds = staticBoneWorlds;
        _bindPoses = bindPoses;
        _inverseRendererWorld = inverseRendererWorld;
        _restPositions = restPositions;
        _restNormals = restNormals;
        _weights = weights;
        _skinScratch = new Matrix4x4[boneNodes.Length];
    }

    public int NodeIndex { get; }
    public Mesh Mesh { get; }
    public int VertexCount => _restPositions.Length / 3;

    public bool UsesAnimatedBone(bool[] animated)
    {
        foreach (int node in _boneNodes)
        {
            if (node >= 0 && animated[node])
            {
                return true;
            }
        }

        return false;
    }

    public static Scene3DSkinBinding? Create(Scene3DAnimationRig rig, int nodeIndex, SkinnedMeshRenderer renderer, Mesh mesh, Matrix4x4 rendererWorld)
    {
        mesh.EnsureProcessed();
        var bindPoses = mesh.m_BindPose;
        var skin = mesh.m_Skin;
        var bones = renderer.m_Bones;
        if (bindPoses == null || bindPoses.Length == 0 || skin == null || bones == null || bones.Length == 0
            || mesh.m_Vertices == null || mesh.m_VertexCount <= 0 || skin.Length < mesh.m_VertexCount
            || !Matrix4x4.Invert(rendererWorld, out var inverseRendererWorld))
        {
            return null;
        }

        int boneCount = Math.Min(bones.Length, bindPoses.Length);
        var boneNodes = new int[boneCount];
        var staticWorlds = new Matrix4x4[boneCount];
        var rowBindPoses = new Matrix4x4[boneCount];
        var cache = new Dictionary<Transform, Matrix4x4>();
        var visiting = new HashSet<Transform>();
        for (int b = 0; b < boneCount; b++)
        {
            rowBindPoses[b] = FromUnityMatrix(bindPoses[b]);
            boneNodes[b] = -1;
            staticWorlds[b] = Matrix4x4.Identity;
            if (bones[b] != null && bones[b].TryGet(out var boneTransform))
            {
                if (rig.TryGetTransformIndex(boneTransform, out int node))
                {
                    boneNodes[b] = node;
                }
                else
                {
                    staticWorlds[b] = Scene3DSceneBuilder.ResolveWorldMatrix(boneTransform, cache, visiting);
                }
            }
            else if (Matrix4x4.Invert(rowBindPoses[b], out var inverseBind))
            {
                staticWorlds[b] = inverseBind * rendererWorld;
            }
        }

        int vertexCount = mesh.m_VertexCount;
        int positionStride = mesh.m_Vertices.Length == vertexCount * 4 ? 4 : 3;
        if (mesh.m_Vertices.Length < vertexCount * positionStride)
        {
            return null;
        }

        var positions = new float[vertexCount * 3];
        for (int v = 0; v < vertexCount; v++)
        {
            positions[v * 3] = mesh.m_Vertices[v * positionStride];
            positions[v * 3 + 1] = mesh.m_Vertices[v * positionStride + 1];
            positions[v * 3 + 2] = mesh.m_Vertices[v * positionStride + 2];
        }

        float[]? normals = null;
        if (mesh.m_Normals != null)
        {
            int normalStride = mesh.m_Normals.Length == vertexCount * 4 ? 4 : 3;
            if (mesh.m_Normals.Length >= vertexCount * normalStride)
            {
                normals = new float[vertexCount * 3];
                for (int v = 0; v < vertexCount; v++)
                {
                    normals[v * 3] = mesh.m_Normals[v * normalStride];
                    normals[v * 3 + 1] = mesh.m_Normals[v * normalStride + 1];
                    normals[v * 3 + 2] = mesh.m_Normals[v * normalStride + 2];
                }
            }
        }

        return new Scene3DSkinBinding(nodeIndex, mesh, boneNodes, staticWorlds, rowBindPoses, inverseRendererWorld, positions, normals, skin);
    }

    internal static Matrix4x4 FromUnityMatrix(AssetStudio.Matrix4x4 m) => new(
        m.M00, m.M10, m.M20, m.M30,
        m.M01, m.M11, m.M21, m.M31,
        m.M02, m.M12, m.M22, m.M32,
        m.M03, m.M13, m.M23, m.M33);

    public (float[] Positions, float[]? Normals) Skin(Matrix4x4[] nodeWorld)
    {
        for (int b = 0; b < _boneNodes.Length; b++)
        {
            var boneWorld = _boneNodes[b] >= 0 ? nodeWorld[_boneNodes[b]] : _staticBoneWorlds[b];
            _skinScratch[b] = _bindPoses[b] * boneWorld * _inverseRendererWorld;
        }

        int vertexCount = VertexCount;
        var positions = new float[_restPositions.Length];
        var normals = _restNormals != null ? new float[_restNormals.Length] : null;
        for (int v = 0; v < vertexCount; v++)
        {
            int o = v * 3;
            var p = new NVector3(_restPositions[o], _restPositions[o + 1], _restPositions[o + 2]);
            var n = _restNormals != null ? new NVector3(_restNormals[o], _restNormals[o + 1], _restNormals[o + 2]) : NVector3.Zero;
            var weightValues = _weights[v]?.weight;
            var boneIndices = _weights[v]?.boneIndex;
            var skinnedPosition = NVector3.Zero;
            var skinnedNormal = NVector3.Zero;
            float total = 0f;
            int influences = weightValues != null && boneIndices != null ? Math.Min(weightValues.Length, boneIndices.Length) : 0;
            for (int j = 0; j < influences; j++)
            {
                float w = weightValues![j];
                int bone = boneIndices![j];
                if (w <= 0f || (uint)bone >= (uint)_skinScratch.Length)
                {
                    continue;
                }

                skinnedPosition += NVector3.Transform(p, _skinScratch[bone]) * w;
                skinnedNormal += NVector3.TransformNormal(n, _skinScratch[bone]) * w;
                total += w;
            }

            if (total > 1e-6f)
            {
                p = skinnedPosition / total;
                n = skinnedNormal;
            }

            positions[o] = p.X;
            positions[o + 1] = p.Y;
            positions[o + 2] = p.Z;
            if (normals != null)
            {
                float lengthSquared = n.LengthSquared();
                if (lengthSquared > 1e-12f)
                {
                    n /= MathF.Sqrt(lengthSquared);
                }

                normals[o] = n.X;
                normals[o + 1] = n.Y;
                normals[o + 2] = n.Z;
            }
        }

        return (positions, normals);
    }
}

internal sealed class Scene3DAnimationPlayback
{
    private readonly Scene3DAnimationRig _rig;
    private readonly AnimationTrackSet _tracks;
    private readonly bool[] _animated;
    private readonly List<(int Node, string SourceFileName, long GameObjectPathId, bool IsActive)> _rigidTargets;
    private readonly List<(Scene3DSkinBinding Binding, List<(int ItemIndex, int FirstSubMesh, int SubMeshCount, int[] Indices)> Slices)> _skins;
    private readonly Matrix4x4[] _world;

    private Scene3DAnimationPlayback(
        string clipName,
        float duration,
        Scene3DAnimationRig rig,
        AnimationTrackSet tracks,
        bool[] animated,
        List<(int, string, long, bool)> rigidTargets,
        List<(Scene3DSkinBinding, List<(int, int, int, int[])>)> skins)
    {
        ClipName = clipName;
        Duration = duration;
        _rig = rig;
        _tracks = tracks;
        _animated = animated;
        _rigidTargets = rigidTargets;
        _skins = skins;
        _world = new Matrix4x4[rig.Count];
    }

    public string ClipName { get; }
    public float Duration { get; }
    public int AnimatedObjectCount => _rigidTargets.Count + _skins.Count;

    public static Scene3DAnimationPlayback? Create(
        Scene3DAnimationRig rig,
        AnimationClip clip,
        Avatar? avatar,
        Scene3DPreviewSnapshot snapshot,
        out string reason)
    {
        ArgumentNullException.ThrowIfNull(rig);
        ArgumentNullException.ThrowIfNull(clip);
        ArgumentNullException.ThrowIfNull(snapshot);
        var tracks = rig.BuildTracks(clip, avatar);
        if (tracks.TotalTrackCount == 0)
        {
            reason = $"Clip '{clip.m_Name}' has no Transform curves that match this object's hierarchy.";
            return null;
        }

        var animated = rig.ComputeAnimatedMask(tracks);
        var restWorld = new Matrix4x4[rig.Count];
        rig.EvaluateRest(restWorld);

        var itemsByGameObject = new Dictionary<(string File, long PathId), List<Scene3DRenderItem>>();
        foreach (var item in snapshot.Items)
        {
            if (item == null || item.IsCollider || item.GameObjectPathId == 0)
            {
                continue;
            }

            var key = (NormalizeFileName(item.SourceFileName), item.GameObjectPathId);
            if (!itemsByGameObject.TryGetValue(key, out var list))
            {
                itemsByGameObject[key] = list = new List<Scene3DRenderItem>();
            }
            list.Add(item);
        }

        var rigid = new List<(int, string, long, bool)>();
        var skins = new List<(Scene3DSkinBinding, List<(int, int, int, int[])>)>();
        for (int node = 0; node < rig.Count; node++)
        {
            var go = rig.GameObjects[node];
            if (go == null)
            {
                continue;
            }

            var key = (NormalizeFileName(go.assetsFile?.fileName), go.m_PathID);
            if (!itemsByGameObject.TryGetValue(key, out var items) || items.Count == 0)
            {
                continue;
            }

            bool skinnedAnimated = false;
            if (go.m_SkinnedMeshRenderer is { } skinned && skinned.m_Mesh != null && skinned.m_Mesh.TryGet(out var skinnedMesh))
            {
                var binding = Scene3DSkinBinding.Create(rig, node, skinned, skinnedMesh, restWorld[node]);
                if (binding != null && binding.UsesAnimatedBone(animated))
                {
                    var slices = new List<(int, int, int, int[])>();
                    foreach (var item in items)
                    {
                        if ((uint)item.MeshIndex >= (uint)snapshot.UniqueMeshes.Count || slices.Any(s => s.Item1 == item.Index))
                        {
                            continue;
                        }

                        var unique = snapshot.UniqueMeshes[item.MeshIndex];
                        var rest = Scene3DMeshGeometryBuilder.BuildFromMesh(skinnedMesh, unique.FirstSubMesh, unique.SubMeshCount);
                        if (rest.IsValid)
                        {
                            slices.Add((item.Index, unique.FirstSubMesh, unique.SubMeshCount, rest.Indices));
                        }
                    }

                    if (slices.Count > 0)
                    {
                        skins.Add((binding, slices));
                        skinnedAnimated = true;
                    }
                }
            }

            if (!skinnedAnimated && animated[node])
            {
                rigid.Add((node, go.assetsFile?.fileName ?? items[0].SourceFileName, go.m_PathID, items[0].IsActive));
            }
        }

        if (rigid.Count == 0 && skins.Count == 0)
        {
            reason = $"Clip '{clip.m_Name}' does not move any visible object of this hierarchy.";
            return null;
        }

        float duration = tracks.MaxTime > 0f ? tracks.MaxTime : clip.m_MuscleClip?.m_StopTime ?? 0f;
        reason = string.Empty;
        return new Scene3DAnimationPlayback(
            string.IsNullOrWhiteSpace(clip.m_Name) ? "Clip" : clip.m_Name,
            Math.Max(duration, 0f),
            rig,
            tracks,
            animated,
            rigid,
            skins);
    }

    public float WrapTime(double seconds) =>
        Duration > 1e-4f ? (float)(seconds % Duration) : 0f;

    public Scene3DAnimationFrame Evaluate(float time)
    {
        _rig.Evaluate(_tracks, time, _world);
        var transforms = new List<Scene3DLiveTransformOverride>(_rigidTargets.Count);
        foreach (var (node, file, pathId, isActive) in _rigidTargets)
        {
            transforms.Add(new Scene3DLiveTransformOverride(
                file,
                pathId,
                Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(_world[node]),
                isActive));
        }

        var meshes = new Dictionary<int, Scene3DAnimatedMeshFrame>();
        foreach (var (binding, slices) in _skins)
        {
            var (positions, normals) = binding.Skin(_world);
            foreach (var (itemIndex, first, count, indices) in slices)
            {
                var payload = Scene3DMeshGeometryBuilder.BuildFromMesh(binding.Mesh, first, count, positions, normals, deformedFrame: true);
                if (payload.InterleavedPosNormUv.Length > 0)
                {
                    meshes[itemIndex] = new Scene3DAnimatedMeshFrame(indices, payload.InterleavedPosNormUv, binding.Mesh, first, count, positions, normals);
                }
            }
        }

        return new Scene3DAnimationFrame(transforms, meshes);
    }

    private static string NormalizeFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return string.Empty;
        }

        int slash = Math.Max(fileName.LastIndexOf('/'), fileName.LastIndexOf('\\'));
        return (slash >= 0 ? fileName[(slash + 1)..] : fileName).ToLowerInvariant();
    }
}
