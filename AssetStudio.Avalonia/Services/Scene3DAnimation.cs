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
    float[]? UnityNormals = null,
    float[]? UnityTangents = null,
    float[]? PreviousUnityPositions = null);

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
                    CollectControllerClips(controller, clips, new HashSet<RuntimeAnimatorController>());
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

    private static void CollectControllerClips(
        RuntimeAnimatorController controller,
        List<AnimationClip> clips,
        HashSet<RuntimeAnimatorController> visited)
    {
        if (!visited.Add(controller))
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
                CollectControllerClips(baseController, clips, visited);
            }
        }
    }
}

internal sealed class Scene3DAnimationRig
{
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
        while (queue.Count > 0)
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

            var children = transform.m_Children;
            if (children != null)
            {
                for (int c = 0; c < children.Length; c++)
                {
                    var childPtr = children[c];
                    if (childPtr == null || !childPtr.TryGet(out var child))
                    {
                        continue;
                    }

                    string childName = child.m_GameObject != null && child.m_GameObject.TryGet(out var childGo) ? childGo.m_Name ?? string.Empty : string.Empty;
                    queue.Enqueue((child, index, path.Length == 0 ? childName : path + "/" + childName));
                }
            }
        }

        int count = transforms.Count;
        var restPositions = new NVector3[count];
        var restRotations = new NQuaternion[count];
        var restScales = new NVector3[count];
        for (int i = 0; i < count; i++)
        {
            var t = transforms[i];
            restPositions[i] = new NVector3(t.m_LocalPosition.X, t.m_LocalPosition.Y, t.m_LocalPosition.Z);
            restRotations[i] = NormalizeOrIdentity(new NQuaternion(t.m_LocalRotation.X, t.m_LocalRotation.Y, t.m_LocalRotation.Z, t.m_LocalRotation.W));
            restScales[i] = new NVector3(t.m_LocalScale.X, t.m_LocalScale.Y, t.m_LocalScale.Z);
        }

        var rig = new Scene3DAnimationRig
        {
            Parents = parents.ToArray(),
            Paths = paths.ToArray(),
            Transforms = transforms.ToArray(),
            GameObjects = gameObjects.ToArray(),
            RestPositions = restPositions,
            RestRotations = restRotations,
            RestScales = restScales,
            RootParentWorld = root.m_Father != null && !root.m_Father.IsNull && root.m_Father.TryGet(out var rootFather)
                ? Scene3DSceneBuilder.ResolveWorldMatrix(rootFather, new Dictionary<Transform, Matrix4x4>(), new HashSet<Transform>())
                : Matrix4x4.Identity
        };

        rig._transformIndex.EnsureCapacity(count);
        rig._pathHashes.EnsureCapacity(count);
        for (int i = 0; i < count; i++)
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

    public AnimationTrackSet BuildTracks(
        AnimationClip clip,
        Avatar? avatar,
        Func<GenericBinding, AnimationScalarTrack?> resolveBlendShape)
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
                    tracks,
                    resolveScalarTrack: resolveBlendShape);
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
            EvaluateNode(tracks, time, i, world);
        }
    }

    public void EvaluateAnimated(
        AnimationTrackSet tracks,
        float time,
        int[] animatedNodes,
        Matrix4x4[] world,
        int[] posCursors,
        int[] rotCursors,
        int[] scaleCursors,
        Matrix4x4[] lastLocal,
        bool[] hasLastLocal,
        bool[] nodeDirty)
    {
        for (int idx = 0; idx < animatedNodes.Length; idx++)
        {
            int i = animatedNodes[idx];
            var restPosition = RestPositions[i];
            var restRotation = RestRotations[i];
            var restScale = RestScales[i];
            var position = tracks.SamplePosition(i, time, new OtkVector3(restPosition.X, restPosition.Y, restPosition.Z), ref posCursors[i]);
            var rotation = tracks.SampleRotation(i, time, new OtkQuaternion(restRotation.X, restRotation.Y, restRotation.Z, restRotation.W), ref rotCursors[i]);
            var scale = tracks.SampleScale(i, time, new OtkVector3(restScale.X, restScale.Y, restScale.Z), ref scaleCursors[i]);
            var local = BuildLocal(
                new NVector3(position.X, position.Y, position.Z),
                NormalizeOrIdentity(new NQuaternion(rotation.X, rotation.Y, rotation.Z, rotation.W)),
                new NVector3(scale.X, scale.Y, scale.Z));
            int parent = Parents[i];
            bool parentDirty = parent >= 0 && nodeDirty[parent];
            if (!hasLastLocal[i] || local != lastLocal[i] || parentDirty)
            {
                lastLocal[i] = local;
                hasLastLocal[i] = true;
                world[i] = local * (parent >= 0 ? world[parent] : RootParentWorld);
                nodeDirty[i] = true;
            }
            else
            {
                nodeDirty[i] = false;
            }
        }
    }

    private void EvaluateNode(AnimationTrackSet tracks, float time, int i, Matrix4x4[] world)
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
        int parent = Parents[i];
        world[i] = local * (parent >= 0 ? world[parent] : RootParentWorld);
    }

    public void EvaluateRest(Matrix4x4[] world)
    {
        for (int i = 0; i < Count; i++)
        {
            world[i] = BuildLocal(RestPositions[i], RestRotations[i], RestScales[i]) * (Parents[i] >= 0 ? world[Parents[i]] : RootParentWorld);
        }
    }

    internal static Matrix4x4 BuildLocal(NVector3 position, NQuaternion rotation, NVector3 scale)
    {
        float x = rotation.X, y = rotation.Y, z = rotation.Z, w = rotation.W;
        float x2 = x + x, y2 = y + y, z2 = z + z;
        float xx = x * x2, xy = x * y2, xz = x * z2;
        float yy = y * y2, yz = y * z2, zz = z * z2;
        float wx = w * x2, wy = w * y2, wz = w * z2;
        float sx = scale.X, sy = scale.Y, sz = scale.Z;

        return new Matrix4x4(
            (1f - (yy + zz)) * sx, (xy + wz) * sx,        (xz - wy) * sx,        0f,
            (xy - wz) * sy,        (1f - (xx + zz)) * sy, (yz + wx) * sy,        0f,
            (xz + wy) * sz,        (yz - wx) * sz,        (1f - (xx + yy)) * sz, 0f,
            position.X,            position.Y,            position.Z,            1f);
    }

    internal static NQuaternion NormalizeOrIdentity(NQuaternion q)
    {
        float lenSq = q.LengthSquared();
        if (lenSq < 1e-8f || !float.IsFinite(lenSq))
        {
            return NQuaternion.Identity;
        }
        return MathF.Abs(lenSq - 1f) <= 1e-5f ? q : NQuaternion.Normalize(q);
    }
}

internal sealed class Scene3DSkinBinding : IDisposable
{
    private readonly int[] _boneNodes;
    private readonly Matrix4x4[] _staticBoneWorlds;
    private readonly Matrix4x4[] _bindPoses;
    private readonly Matrix4x4 _inverseRendererWorld;
    private readonly float[] _restPositions;
    private readonly float[]? _restNormals;
    private readonly float[]? _restTangents;
    private readonly BoneWeights4[] _weights;
    private readonly Matrix4x4[] _skinScratch;
    private readonly Matrix4x4[] _lastBoneWorlds;
    private bool _hasLastBoneWorlds;
    private readonly float[] _morphPositionsScratch;
    private readonly float[]? _morphNormalsScratch;
    private readonly float[]? _morphTangentsScratch;
    private readonly Scene3DBlendShapes? _blendShapes;
    private readonly Scene3DGpuSkinningBufferSet _gpuSkinning;
    private bool _hasLastMorph;
    private float _lastMorphTime;

    private Scene3DSkinBinding(
        Mesh mesh,
        int[] boneNodes,
        Matrix4x4[] staticBoneWorlds,
        Matrix4x4[] bindPoses,
        Matrix4x4 inverseRendererWorld,
        float[] restPositions,
        float[]? restNormals,
        float[]? restTangents,
        BoneWeights4[] weights,
        Scene3DBlendShapes? blendShapes)
    {
        Mesh = mesh;
        _boneNodes = boneNodes;
        _staticBoneWorlds = staticBoneWorlds;
        _bindPoses = bindPoses;
        _inverseRendererWorld = inverseRendererWorld;
        _restPositions = restPositions;
        _restNormals = restNormals;
        _restTangents = restTangents;
        _weights = weights;
        _skinScratch = new Matrix4x4[boneNodes.Length];
        _lastBoneWorlds = new Matrix4x4[boneNodes.Length];
        _morphPositionsScratch = new float[restPositions.Length];
        _morphNormalsScratch = restNormals != null ? new float[restNormals.Length] : null;
        _morphTangentsScratch = restTangents != null ? new float[restTangents.Length] : null;
        _blendShapes = blendShapes;

        int vertexCount = restPositions.Length / 3;
        var weightTable = Scene3DGpuSkinningWeightTable.FromMeshWeights(weights, vertexCount);
        _gpuSkinning = new Scene3DGpuSkinningBufferSet(
            weightTable,
            restPositions,
            restNormals ?? ReadOnlySpan<float>.Empty,
            restTangents ?? ReadOnlySpan<float>.Empty,
            Math.Max(1, boneNodes.Length));
    }

    public Mesh Mesh { get; }
    internal float[] RestPositions => _restPositions;
    internal float[]? RestNormals => _restNormals;
    internal float[]? RestTangents => _restTangents;
    internal Scene3DGpuSkinningBufferSet GpuSkinning => _gpuSkinning;
    internal int MaxBoneWeightsPerVertex => _gpuSkinning.WeightTable.MaxInfluencesPerVertex;

    internal int[] BoneNodes => _boneNodes;
    internal bool HasAnimatedBlendShapes => _blendShapes?.HasAnimatedWeights == true;

    public void AttachGpuDevice(IShaderPreviewDevice device) => _gpuSkinning.AttachDevice(device);
    public void ResetMotionHistory()
    {
        _hasLastBoneWorlds = false;
        _hasLastMorph = false;
        _gpuSkinning.ResetHistory();
    }
    public void Dispose() => _gpuSkinning.Dispose();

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

    public static Scene3DSkinBinding? Create(
        Scene3DAnimationRig rig,
        SkinnedMeshRenderer renderer,
        Mesh mesh,
        Matrix4x4 rendererWorld,
        Scene3DBlendShapes? blendShapes)
    {
        if (mesh.m_Vertices == null || mesh.m_VertexCount <= 0)
        {
            return null;
        }

        var bindPoses = mesh.m_BindPose;
        var skin = mesh.m_Skin;
        var bones = renderer.m_Bones;
        Matrix4x4 inverseRendererWorld = Matrix4x4.Identity;
        bool hasSkin = bindPoses is { Length: > 0 } && bones is { Length: > 0 }
            && skin != null && skin.Length >= mesh.m_VertexCount
            && Matrix4x4.Invert(rendererWorld, out inverseRendererWorld);
        if (!hasSkin && blendShapes == null)
        {
            return null;
        }

        int boneCount = hasSkin ? Math.Min(bones!.Length, bindPoses!.Length) : 0;
        var boneNodes = new int[boneCount];
        var staticWorlds = new Matrix4x4[boneCount];
        var rowBindPoses = new Matrix4x4[boneCount];
        var cache = new Dictionary<Transform, Matrix4x4>();
        var visiting = new HashSet<Transform>();
        for (int b = 0; b < boneCount; b++)
        {
            rowBindPoses[b] = FromUnityMatrix(bindPoses![b]);
            boneNodes[b] = -1;
            staticWorlds[b] = Matrix4x4.Identity;
            if (bones![b] != null && bones[b].TryGet(out var boneTransform))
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

        float[]? tangents = null;
        if (mesh.m_Tangents != null && mesh.m_Tangents.Length >= vertexCount * 4)
        {
            tangents = new float[vertexCount * 4];
            Array.Copy(mesh.m_Tangents, 0, tangents, 0, vertexCount * 4);
        }

        return new Scene3DSkinBinding(mesh, boneNodes, staticWorlds, rowBindPoses, inverseRendererWorld,
            positions, normals, tangents, hasSkin ? skin! : Array.Empty<BoneWeights4>(), blendShapes);
    }

    internal static Matrix4x4 FromUnityMatrix(AssetStudio.Matrix4x4 m) =>
        Mesh.BindPoseToRowVectorNumerics(m);

    public (float[] Positions, float[]? Normals) Deform(Matrix4x4[] nodeWorld, float time)
    {
        var result = DeformWithTangentsAndMotion(nodeWorld, time, resetHistory: false);
        return (result.Positions, result.Normals);
    }

    public (float[] Positions, float[]? Normals, float[]? Tangents, float[] PreviousPositions) DeformWithTangentsAndMotion(
        Matrix4x4[] nodeWorld,
        float time,
        bool resetHistory = false)
    {
        var boneNodes = _boneNodes;
        var skinScratch = _skinScratch;
        var lastBoneWorlds = _lastBoneWorlds;
        bool hasLastBoneWorlds = _hasLastBoneWorlds;
        for (int b = 0; b < boneNodes.Length; b++)
        {
            int node = boneNodes[b];
            var boneWorld = node >= 0 ? nodeWorld[node] : _staticBoneWorlds[b];
            if (!hasLastBoneWorlds || boneWorld != lastBoneWorlds[b])
            {
                lastBoneWorlds[b] = boneWorld;
                skinScratch[b] = _bindPoses[b] * boneWorld * _inverseRendererWorld;
            }
        }
        _hasLastBoneWorlds = true;

        ReadOnlySpan<float> srcPositions;
        ReadOnlySpan<float> srcNormals;
        ReadOnlySpan<float> srcTangents;
        if (_blendShapes != null && (_blendShapes.HasAnimatedWeights || _blendShapes.HasBaseWeights))
        {
            bool needsMorphEval = !_hasLastMorph || (_blendShapes.HasAnimatedWeights && time != _lastMorphTime);
            if (needsMorphEval)
            {
                Array.Copy(_restPositions, _morphPositionsScratch, _restPositions.Length);
                if (_restNormals != null && _morphNormalsScratch != null)
                {
                    Array.Copy(_restNormals, _morphNormalsScratch, _restNormals.Length);
                }
                if (_restTangents != null && _morphTangentsScratch != null)
                {
                    Array.Copy(_restTangents, _morphTangentsScratch, _restTangents.Length);
                }

                _blendShapes.Apply(
                    time,
                    _morphPositionsScratch,
                    _morphNormalsScratch,
                    _morphTangentsScratch,
                    reorthogonalizeTangents: boneNodes.Length == 0);
                _hasLastMorph = true;
                _lastMorphTime = time;
            }

            srcPositions = _morphPositionsScratch;
            srcNormals = _morphNormalsScratch ?? ReadOnlySpan<float>.Empty;
            srcTangents = _morphTangentsScratch ?? ReadOnlySpan<float>.Empty;
        }
        else
        {
            srcPositions = _restPositions;
            srcNormals = _restNormals ?? ReadOnlySpan<float>.Empty;
            srcTangents = _restTangents ?? ReadOnlySpan<float>.Empty;
        }

        var positions = new float[_restPositions.Length];
        var normals = _restNormals != null ? new float[_restNormals.Length] : null;
        var tangents = _restTangents != null ? new float[_restTangents.Length] : null;

        _gpuSkinning.EvaluateAndUpload(
            skinScratch,
            srcPositions,
            srcNormals,
            srcTangents,
            positions,
            normals ?? Span<float>.Empty,
            tangents ?? Span<float>.Empty,
            resetHistory);

        var deformed = _gpuSkinning.DeformedVertices;
        var previousPositions = new float[deformed.Length * 3];
        for (int v = 0; v < deformed.Length; v++)
        {
            var prev = deformed[v].PreviousPosition;
            int o = v * 3;
            previousPositions[o] = prev.X;
            previousPositions[o + 1] = prev.Y;
            previousPositions[o + 2] = prev.Z;
        }

        return (positions, normals, tangents, previousPositions);
    }
}

internal sealed class Scene3DAnimationPlayback
{
    private const int VertexFloatStride = Scene3DMeshGeometryBuilder.VertexFloatStride;
    private static readonly IReadOnlyDictionary<int, Scene3DAnimatedMeshFrame> EmptyMeshes =
        new Dictionary<int, Scene3DAnimatedMeshFrame>(0);

    private readonly struct SkinSliceTemplate
    {
        public readonly int ItemIndex;
        public readonly int FirstSubMesh;
        public readonly int SubMeshCount;
        public readonly int[] Indices;
        public readonly int PackedVertexCount;
        public readonly int[]? SourceVertexIndices;
        public readonly float[] Uv0;

        public SkinSliceTemplate(
            int itemIndex,
            int firstSubMesh,
            int subMeshCount,
            int[] indices,
            int packedVertexCount,
            int[]? sourceVertexIndices,
            float[] uv0)
        {
            ItemIndex = itemIndex;
            FirstSubMesh = firstSubMesh;
            SubMeshCount = subMeshCount;
            Indices = indices;
            PackedVertexCount = packedVertexCount;
            SourceVertexIndices = sourceVertexIndices;
            Uv0 = uv0;
        }
    }

    private readonly Scene3DAnimationRig _rig;
    private readonly AnimationTrackSet _tracks;
    private readonly int[] _animatedNodes;
    private readonly List<(int Node, string SourceFileName, long GameObjectPathId, bool IsActive)> _rigidTargets;
    private readonly List<(Scene3DSkinBinding Binding, SkinSliceTemplate[] Slices)> _skins;
    private readonly int _totalSkinSlices;
    private readonly Matrix4x4[] _world;
    private readonly int[] _posCursors;
    private readonly int[] _rotCursors;
    private readonly int[] _scaleCursors;
    private readonly Matrix4x4[] _lastLocal;
    private readonly bool[] _hasLastLocal;
    private readonly bool[] _nodeDirty;
    private readonly int[] _skinStableCounts;
    private readonly float[] _lastSkinTimes;
    private readonly Scene3DAnimatedMeshFrame?[] _lastSliceFrames;
    private Scene3DLiveTransformOverride[]? _lastTransforms;
    private Dictionary<int, Scene3DAnimatedMeshFrame>? _lastMeshes;
    private bool _hasEvaluatedFrame;
    private bool _pendingResetMotionHistory = true;
    private float _lastEvaluatedTime = float.NaN;

    private Scene3DAnimationPlayback(
        string clipName,
        float duration,
        float sampleRate,
        Scene3DAnimationRig rig,
        AnimationTrackSet tracks,
        int[] animatedNodes,
        Matrix4x4[] initialWorld,
        int animatedObjectCount,
        List<(int, string, long, bool)> rigidTargets,
        List<(Scene3DSkinBinding, SkinSliceTemplate[])> skins)
    {
        ClipName = clipName;
        Duration = duration;
        SampleRate = sampleRate;
        AnimatedObjectCount = animatedObjectCount;
        _rig = rig;
        _tracks = tracks;
        _animatedNodes = animatedNodes;
        _rigidTargets = rigidTargets;
        _skins = skins;
        int sliceCount = 0;
        for (int i = 0; i < skins.Count; i++)
        {
            sliceCount += skins[i].Item2.Length;
        }
        _totalSkinSlices = sliceCount;
        _world = initialWorld;
        _posCursors = new int[rig.Count];
        _rotCursors = new int[rig.Count];
        _scaleCursors = new int[rig.Count];
        _lastLocal = new Matrix4x4[rig.Count];
        _hasLastLocal = new bool[rig.Count];
        _nodeDirty = new bool[rig.Count];
        _skinStableCounts = new int[skins.Count];
        _lastSkinTimes = new float[skins.Count];
        _lastSliceFrames = sliceCount > 0 ? new Scene3DAnimatedMeshFrame?[sliceCount] : Array.Empty<Scene3DAnimatedMeshFrame?>();

        if (duration > 0f)
        {
            double frameRate = sampleRate > 0f && float.IsFinite(sampleRate)
                ? sampleRate
                : FrameTimelineClock.DefaultFps;
            double intervals = duration * frameRate;
            double rounded = Math.Round(intervals);
            // A clip duration is serialized as a float, so a whole number of frames can round up in seconds.
            if ((float)(rounded / frameRate) == duration)
            {
                intervals = rounded;
            }

            FrameCount = (int)Math.Min(Math.Ceiling(intervals) + 1.0, int.MaxValue);
        }
    }

    public string ClipName { get; }
    public float Duration { get; }
    public float SampleRate { get; }
    public int FrameCount { get; }
    public int AnimatedObjectCount { get; }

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

        var renderers = new (SkinnedMeshRenderer Renderer, Mesh Mesh, Scene3DBlendShapes? BlendShapes)?[rig.Count];
        var blendShapesByPath = new Dictionary<string, Scene3DBlendShapes?>(StringComparer.Ordinal);
        var blendShapesByPathHash = new Dictionary<uint, Scene3DBlendShapes?>();
        for (int node = 0; node < rig.Count; node++)
        {
            var go = rig.GameObjects[node];
            if (go?.m_SkinnedMeshRenderer is not { m_Mesh: { } meshPointer } renderer
                || !itemsByGameObject.ContainsKey((NormalizeFileName(go.assetsFile?.fileName), go.m_PathID))
                || !meshPointer.TryGet(out var mesh))
            {
                continue;
            }

            mesh.EnsureProcessed();
            var blendShapes = Scene3DBlendShapes.Create(mesh, renderer.m_BlendShapeWeights);
            renderers[node] = (renderer, mesh, blendShapes);
            if (blendShapes == null)
            {
                continue;
            }

            var path = rig.Paths[node];
            if (!blendShapesByPath.TryAdd(path, blendShapes))
            {
                blendShapesByPath[path] = null;
            }

            uint pathHash = AssetStudio.Modding.SemanticGraphService.ComputeUnityBonePathHash(path);
            if (!blendShapesByPathHash.TryAdd(pathHash, blendShapes))
            {
                blendShapesByPathHash[pathHash] = null;
            }
        }

        var tracks = rig.BuildTracks(clip, avatar, binding =>
            binding.typeID == ClassIDType.SkinnedMeshRenderer && binding.isPPtrCurve == 0 && binding.isIntCurve == 0
            && blendShapesByPathHash.TryGetValue(binding.path, out var blendShapes)
                ? blendShapes?.FindTrack(binding.attribute)
                : null);

        foreach (var curve in clip.m_FloatCurves ?? Array.Empty<FloatCurve>())
        {
            if (curve is { classID: ClassIDType.SkinnedMeshRenderer, attribute: { } attribute, curve.m_Curve: { Length: > 0 } keys }
                && blendShapesByPath.TryGetValue(MeshPreviewSkeletonBuilder.NormalizeAnimationPath(curve.path), out var blendShapes))
            {
                blendShapes?.FindTrack(attribute)?.SetKeyframes(keys);
            }
        }

        if (tracks.TotalTrackCount == 0 && !renderers.Any(static renderer => renderer?.BlendShapes?.HasAnimatedWeights == true))
        {
            reason = $"Clip '{clip.m_Name}' has no Transform curves or blend shape curves that match this object's hierarchy.";
            return null;
        }

        var animated = rig.ComputeAnimatedMask(tracks);
        int animatedNodeCount = 0;
        for (int i = 0; i < animated.Length; i++)
        {
            if (animated[i])
            {
                animatedNodeCount++;
            }
        }
        var animatedNodes = new int[animatedNodeCount];
        int writeNode = 0;
        for (int i = 0; i < animated.Length; i++)
        {
            if (animated[i])
            {
                animatedNodes[writeNode++] = i;
            }
        }

        var restWorld = new Matrix4x4[rig.Count];
        rig.EvaluateRest(restWorld);
        var rigid = new List<(int, string, long, bool)>();
        var skins = new List<(Scene3DSkinBinding, SkinSliceTemplate[])>();
        int animatedObjectCount = 0;
        float duration = tracks.MaxTime;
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

            bool hasDeformedMesh = false;
            bool hasAnimatedBones = false;
            if (renderers[node] is { } target)
            {
                var (renderer, skinnedMesh, blendShapes) = target;
                bool hasAnimatedWeights = blendShapes?.HasAnimatedWeights == true;
                var binding = Scene3DSkinBinding.Create(rig, renderer, skinnedMesh, restWorld[node], blendShapes);
                hasAnimatedBones = binding?.UsesAnimatedBone(animated) == true;
                if (binding != null && (hasAnimatedBones || hasAnimatedWeights || (animated[node] && blendShapes?.HasBaseWeights == true)))
                {
                    var slices = new List<SkinSliceTemplate>();
                    foreach (var item in items)
                    {
                        if ((uint)item.MeshIndex >= (uint)snapshot.UniqueMeshes.Count || slices.Any(s => s.ItemIndex == item.Index))
                        {
                            continue;
                        }

                        var unique = snapshot.UniqueMeshes[item.MeshIndex];
                        if (unique.MeshPathId != 0 && (unique.MeshPathId != skinnedMesh.m_PathID
                            || NormalizeFileName(unique.MeshSourceFileName) != NormalizeFileName(skinnedMesh.assetsFile?.fileName)))
                        {
                            continue;
                        }

                        var rest = Scene3DMeshGeometryBuilder.BuildFromMesh(skinnedMesh, unique.FirstSubMesh, unique.SubMeshCount);
                        if (rest.IsValid)
                        {
                            var deformedTemplate = Scene3DMeshGeometryBuilder.BuildFromMesh(
                                skinnedMesh,
                                unique.FirstSubMesh,
                                unique.SubMeshCount,
                                binding.RestPositions,
                                binding.RestNormals,
                                deformedFrame: true,
                                out var sourceVertexIndices);
                            int packedVerts = deformedTemplate.InterleavedPosNormUv.Length / VertexFloatStride;
                            var uv0 = new float[packedVerts * 2];
                            var templateVerts = deformedTemplate.InterleavedPosNormUv;
                            for (int v = 0; v < packedVerts; v++)
                            {
                                int o = v * VertexFloatStride;
                                uv0[v * 2] = templateVerts[o + 6];
                                uv0[v * 2 + 1] = templateVerts[o + 7];
                            }

                            slices.Add(new SkinSliceTemplate(
                                item.Index,
                                unique.FirstSubMesh,
                                unique.SubMeshCount,
                                rest.Indices,
                                packedVerts,
                                sourceVertexIndices,
                                uv0));
                        }
                    }

                    if (slices.Count > 0)
                    {
                        skins.Add((binding, slices.ToArray()));
                        hasDeformedMesh = true;
                        if (blendShapes != null)
                        {
                            duration = Math.Max(duration, blendShapes.EndTime);
                        }
                    }
                }
            }

            // Skin matrices already include any motion inherited by the bones. A renderer with only morphs still
            // needs its ordinary object transform when the clip animates that node.
            bool movesRigidly = animated[node] && !(hasDeformedMesh && hasAnimatedBones);
            if (movesRigidly)
            {
                rigid.Add((node, go.assetsFile?.fileName ?? items[0].SourceFileName, go.m_PathID, items[0].IsActive));
            }

            if (hasDeformedMesh || movesRigidly)
            {
                animatedObjectCount++;
            }
        }

        if (rigid.Count == 0 && skins.Count == 0)
        {
            reason = $"Clip '{clip.m_Name}' does not move any visible object of this hierarchy.";
            return null;
        }

        if (clip.m_MuscleClip?.m_StopTime is float stopTime && float.IsFinite(stopTime))
        {
            duration = Math.Max(duration, stopTime);
        }

        float sampleRate = float.IsFinite(clip.m_SampleRate) && clip.m_SampleRate > 0f ? clip.m_SampleRate : 0f;
        reason = string.Empty;
        return new Scene3DAnimationPlayback(
            string.IsNullOrWhiteSpace(clip.m_Name) ? "Clip" : clip.m_Name,
            duration,
            sampleRate,
            rig,
            tracks,
            animatedNodes,
            restWorld,
            animatedObjectCount,
            rigid,
            skins);
    }

    public Scene3DAnimationFrame Evaluate(float time) => Evaluate(time, resetHistory: false);

    public Scene3DAnimationFrame Evaluate(float time, bool resetHistory)
    {
        bool hadPreviousFrame = _hasEvaluatedFrame;
        bool timeWrapped = float.IsFinite(_lastEvaluatedTime) && time < _lastEvaluatedTime;
        bool effectiveResetHistory = resetHistory || _pendingResetMotionHistory || !hadPreviousFrame || timeWrapped;
        _pendingResetMotionHistory = false;
        _lastEvaluatedTime = time;
        if (_animatedNodes.Length > 0)
        {
            _rig.EvaluateAnimated(
                _tracks,
                time,
                _animatedNodes,
                _world,
                _posCursors,
                _rotCursors,
                _scaleCursors,
                _lastLocal,
                _hasLastLocal,
                _nodeDirty);
        }

        IReadOnlyList<Scene3DLiveTransformOverride> transforms;
        if (_rigidTargets.Count == 0)
        {
            transforms = Array.Empty<Scene3DLiveTransformOverride>();
        }
        else
        {
            bool anyRigidDirty = !hadPreviousFrame || _lastTransforms == null;
            if (!anyRigidDirty)
            {
                for (int i = 0; i < _rigidTargets.Count; i++)
                {
                    if (_nodeDirty[_rigidTargets[i].Node])
                    {
                        anyRigidDirty = true;
                        break;
                    }
                }
            }

            if (anyRigidDirty)
            {
                var array = new Scene3DLiveTransformOverride[_rigidTargets.Count];
                for (int i = 0; i < _rigidTargets.Count; i++)
                {
                    var (node, file, pathId, isActive) = _rigidTargets[i];
                    array[i] = new Scene3DLiveTransformOverride(
                        file,
                        pathId,
                        Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(_world[node]),
                        isActive);
                }
                _lastTransforms = array;
            }
            transforms = _lastTransforms!;
        }

        _hasEvaluatedFrame = true;
        if (_skins.Count == 0)
        {
            return new Scene3DAnimationFrame(transforms, EmptyMeshes);
        }

        bool anyMeshChanged = !hadPreviousFrame || _lastMeshes == null;
        int sliceOffset = 0;
        Dictionary<int, Scene3DAnimatedMeshFrame>? meshes = null;
        for (int s = 0; s < _skins.Count; s++)
        {
            var (binding, slices) = _skins[s];
            bool skinDirty = !hadPreviousFrame || (binding.HasAnimatedBlendShapes && time != _lastSkinTimes[s]);
            if (!skinDirty)
            {
                var boneNodes = binding.BoneNodes;
                for (int b = 0; b < boneNodes.Length; b++)
                {
                    int node = boneNodes[b];
                    if (node >= 0 && _nodeDirty[node])
                    {
                        skinDirty = true;
                        break;
                    }
                }
            }

            if (!skinDirty && _skinStableCounts[s] >= 2)
            {
                bool allSlicesCached = true;
                for (int k = 0; k < slices.Length; k++)
                {
                    if (_lastSliceFrames[sliceOffset + k] == null)
                    {
                        allSlicesCached = false;
                        break;
                    }
                }

                if (allSlicesCached)
                {
                    sliceOffset += slices.Length;
                    continue;
                }
            }

            _skinStableCounts[s] = skinDirty ? 0 : Math.Min(_skinStableCounts[s] + 1, 2);
            _lastSkinTimes[s] = time;
            anyMeshChanged = true;

            if (meshes == null)
            {
                meshes = _lastMeshes != null
                    ? new Dictionary<int, Scene3DAnimatedMeshFrame>(_lastMeshes)
                    : new Dictionary<int, Scene3DAnimatedMeshFrame>(_totalSkinSlices);
            }

            var (positions, normals, tangents, prevPositions) = binding.DeformWithTangentsAndMotion(_world, time, effectiveResetHistory);
            for (int k = 0; k < slices.Length; k++)
            {
                ref readonly var slice = ref slices[k];
                var interleaved = PackDeformedSliceVertices(binding.Mesh, in slice, positions, normals);
                if (interleaved.Length > 0)
                {
                    var meshFrame = new Scene3DAnimatedMeshFrame(
                        slice.Indices,
                        interleaved,
                        binding.Mesh,
                        slice.FirstSubMesh,
                        slice.SubMeshCount,
                        positions,
                        normals,
                        tangents,
                        prevPositions);
                    _lastSliceFrames[sliceOffset + k] = meshFrame;
                    meshes[slice.ItemIndex] = meshFrame;
                }
            }
            sliceOffset += slices.Length;
        }

        if (anyMeshChanged && meshes != null)
        {
            _lastMeshes = meshes;
        }

        return new Scene3DAnimationFrame(transforms, _lastMeshes ?? EmptyMeshes);
    }

    public void AttachGpuDevice(IShaderPreviewDevice device)
    {
        for (int s = 0; s < _skins.Count; s++)
        {
            _skins[s].Binding.AttachGpuDevice(device);
        }
    }

    public void ResetMotionHistory()
    {
        _hasEvaluatedFrame = false;
        _pendingResetMotionHistory = true;
        _lastEvaluatedTime = float.NaN;
        _lastTransforms = null;
        _lastMeshes = null;
        Array.Clear(_hasLastLocal, 0, _hasLastLocal.Length);
        Array.Clear(_skinStableCounts, 0, _skinStableCounts.Length);
        Array.Clear(_lastSliceFrames, 0, _lastSliceFrames.Length);
        for (int s = 0; s < _skins.Count; s++)
        {
            _skins[s].Binding.ResetMotionHistory();
        }
    }

    private static float[] PackDeformedSliceVertices(
        Mesh mesh,
        in SkinSliceTemplate slice,
        float[] positions,
        float[]? normals)
    {
        int packedVertexCount = slice.PackedVertexCount;
        if (packedVertexCount <= 0)
        {
            return Array.Empty<float>();
        }

        // Fast direct interleaved packing using precomputed source vertex remap and static UV0.
        // Always allocates a fresh output float[] per frame so MeshPreviewControl.SceneAnimation's
        // ReferenceEquals dirty check and concurrent render-thread reads remain 100% thread-safe.
        var verts = new float[packedVertexCount * VertexFloatStride];
        var sourceIndices = slice.SourceVertexIndices;
        var uv0 = slice.Uv0;
        bool hasNormals = normals != null && normals.Length >= positions.Length;
        int validNormalCount = 0;

        for (int v = 0; v < packedVertexCount; v++)
        {
            int sourceIndex = sourceIndices == null ? v : sourceIndices[v];
            int o = v * VertexFloatStride;
            int po = sourceIndex * 3;
            float vx = positions[po + 0];
            float vy = positions[po + 1];
            float vz = positions[po + 2];
            verts[o + 0] = float.IsFinite(vx) ? -vx : 0f;
            verts[o + 1] = float.IsFinite(vy) ? vy : 0f;
            verts[o + 2] = float.IsFinite(vz) ? vz : 0f;

            if (hasNormals)
            {
                float nx = normals![po + 0];
                float ny = normals[po + 1];
                float nz = normals[po + 2];
                if (float.IsFinite(nx) && float.IsFinite(ny) && float.IsFinite(nz))
                {
                    float lenSq = nx * nx + ny * ny + nz * nz;
                    if (lenSq > 1e-8f)
                    {
                        float invLen = 1f / MathF.Sqrt(lenSq);
                        verts[o + 3] = -nx * invLen;
                        verts[o + 4] = ny * invLen;
                        verts[o + 5] = nz * invLen;
                        validNormalCount++;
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

            verts[o + 6] = uv0[v * 2];
            verts[o + 7] = uv0[v * 2 + 1];
        }

        if (validNormalCount == 0)
        {
            // Rare mesh without finite normals: fall back to full builder for exact smooth-normal generation.
            return Scene3DMeshGeometryBuilder.BuildFromMesh(
                mesh,
                slice.FirstSubMesh,
                slice.SubMeshCount,
                positions,
                normals,
                deformedFrame: true).InterleavedPosNormUv;
        }

        return verts;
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
