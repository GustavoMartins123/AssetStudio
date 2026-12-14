#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using AssetStudio.Avalonia.Services;
using Xunit;

namespace AssetStudio.Tests;

public sealed class Scene3DAnimationTests
{
    [Fact]
    public void Playback_MovesAnimatedChildAndConvertsToRightHandedSpace()
    {
        var sf = CreateSerializedFile("anim_scene.assets");
        var rootGo = CreateGameObject(sf, 10, "Door", out var rootTr, null);
        var pivotGo = CreateGameObject(sf, 20, "Pivot", out _, rootTr);
        CreateGameObject(sf, 30, "Frame", out _, rootTr);

        var clip = CreateClip(sf, 900, "Open", CreatePositionCurve("Pivot", (0f, new Vector3(0, 0, 0)), (1f, new Vector3(2, 0, 0))));
        var snapshot = CreateSnapshot(
            CreateItem(0, pivotGo, meshIndex: 0),
            CreateItem(1, rootGo, meshIndex: 0),
            CreateItem(2, sf.ObjectsDic[30] as GameObject ?? throw new InvalidOperationException(), meshIndex: 0));

        var rig = Scene3DAnimationRig.Build(rootTr);
        Assert.Equal(3, rig.Count);
        Assert.Equal("Pivot", rig.Paths[1]);

        var playback = Scene3DAnimationPlayback.Create(rig, clip, null, snapshot, out string reason);
        Assert.NotNull(playback);
        Assert.Equal(string.Empty, reason);
        Assert.Equal(1f, playback!.Duration);
        Assert.Equal(1, playback.AnimatedObjectCount);

        var frame = playback.Evaluate(0.5f);
        var moved = Assert.Single(frame.Transforms);
        Assert.Equal(20, moved.GameObjectPathId);
        Assert.Equal(-1f, moved.WorldMatrix.Translation.X, 4);
        Assert.Equal(0f, moved.WorldMatrix.Translation.Y, 4);
        Assert.Empty(frame.Meshes);

        Assert.Equal(30f, playback.SampleRate);
        Assert.Equal(31, playback.FrameCount);
    }

    [Fact]
    public void Playback_ReportsClipsThatDoNotMatchTheHierarchy()
    {
        var sf = CreateSerializedFile("anim_nomatch.assets");
        var rootGo = CreateGameObject(sf, 10, "Root", out var rootTr, null);
        var clip = CreateClip(sf, 901, "Other", CreatePositionCurve("Missing/Bone", (0f, new Vector3(0, 0, 0)), (1f, new Vector3(1, 0, 0))));
        var snapshot = CreateSnapshot(CreateItem(0, rootGo, meshIndex: 0));

        var playback = Scene3DAnimationPlayback.Create(Scene3DAnimationRig.Build(rootTr), clip, null, snapshot, out string reason);

        Assert.Null(playback);
        Assert.Contains("no Transform curves", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Playback_SkinsMeshVerticesFromAnimatedBones()
    {
        var sf = CreateSerializedFile("anim_skin.assets");
        var rootGo = CreateGameObject(sf, 10, "Character", out var rootTr, null);
        CreateGameObject(sf, 20, "Hips", out var hipsTr, rootTr);
        var bodyGo = CreateGameObject(sf, 30, "Body", out _, rootTr);
        var mesh = CreateSkinnedTriangle(sf, 500);
        var renderer = (SkinnedMeshRenderer)RuntimeHelpers.GetUninitializedObject(typeof(SkinnedMeshRenderer));
        renderer.assetsFile = sf;
        renderer.m_PathID = 501;
        renderer.m_Mesh = new PPtr<Mesh>(0, mesh.m_PathID, sf);
        renderer.m_Bones = new[] { new PPtr<Transform>(0, hipsTr.m_PathID, sf) };
        bodyGo.m_SkinnedMeshRenderer = renderer;

        var clip = CreateClip(sf, 902, "Jump", CreatePositionCurve("Hips", (0f, new Vector3(0, 0, 0)), (1f, new Vector3(0, 2, 0))));
        var snapshot = new Scene3DPreviewSnapshot
        {
            UniqueMeshes = new[] { new Scene3DUniqueMesh { MeshIndex = 0, Name = "Body" } },
            Items = new[] { CreateItem(0, bodyGo, meshIndex: 0) }
        };

        var playback = Scene3DAnimationPlayback.Create(Scene3DAnimationRig.Build(rootTr), clip, null, snapshot, out string reason);
        Assert.NotNull(playback);
        Assert.Equal(string.Empty, reason);

        var frame = playback!.Evaluate(1f);
        Assert.Empty(frame.Transforms);
        var meshFrame = Assert.Single(frame.Meshes).Value;
        Assert.Equal(3, meshFrame.Indices.Length);
        Assert.Equal(3 * 8, meshFrame.Vertices.Length);
        for (int v = 0; v < 3; v++)
        {
            Assert.Equal(mesh.m_Vertices![v * 3 + 1] + 2f, meshFrame.Vertices[v * 8 + 1], 4);
            Assert.Equal(-mesh.m_Vertices[v * 3], meshFrame.Vertices[v * 8], 4);
        }
    }

    [Fact]
    public void Playback_MovesSkinnedRendererRigidlyWhenOnlyRendererTransformAnimates()
    {
        var sf = CreateSerializedFile("anim_skin_rigid.assets");
        var rootGo = CreateGameObject(sf, 10, "Character", out var rootTr, null);
        CreateGameObject(sf, 20, "StaticBone", out var boneTr, rootTr);
        var bodyGo = CreateGameObject(sf, 30, "Body", out _, rootTr);
        var mesh = CreateSkinnedTriangle(sf, 500);
        var renderer = (SkinnedMeshRenderer)RuntimeHelpers.GetUninitializedObject(typeof(SkinnedMeshRenderer));
        renderer.assetsFile = sf;
        renderer.m_PathID = 501;
        renderer.m_Mesh = new PPtr<Mesh>(0, mesh.m_PathID, sf);
        renderer.m_Bones = new[] { new PPtr<Transform>(0, boneTr.m_PathID, sf) };
        bodyGo.m_SkinnedMeshRenderer = renderer;

        // Animate only the SkinnedMeshRenderer's own node (bone stays static).
        var clip = CreateClip(sf, 903, "SlideBody", CreatePositionCurve("Body", (0f, new Vector3(0, 0, 0)), (1f, new Vector3(4, 0, 0))));
        var snapshot = new Scene3DPreviewSnapshot
        {
            UniqueMeshes = new[] { new Scene3DUniqueMesh { MeshIndex = 0, Name = "Body" } },
            Items = new[] { CreateItem(0, bodyGo, meshIndex: 0) }
        };

        var playback = Scene3DAnimationPlayback.Create(Scene3DAnimationRig.Build(rootTr), clip, null, snapshot, out string reason);
        Assert.NotNull(playback);
        Assert.Equal(string.Empty, reason);

        var frame = playback!.Evaluate(0.5f);
        Assert.Empty(frame.Meshes);
        var moved = Assert.Single(frame.Transforms);
        Assert.Equal(30, moved.GameObjectPathId);
        Assert.Equal(-2f, moved.WorldMatrix.Translation.X, 4);
    }

    [Fact]
    public void Playback_IsolatesSkinnedDeformationByItemIndexWhenInstancesShareMesh()
    {
        var sf = CreateSerializedFile("anim_skin_shared.assets");
        var charA = CreateGameObject(sf, 10, "CharA", out var rootA, null);
        CreateGameObject(sf, 20, "Hips", out var hipsA, rootA);
        var bodyA = CreateGameObject(sf, 30, "Body", out _, rootA);

        var charB = CreateGameObject(sf, 110, "CharB", out var rootB, null);
        CreateGameObject(sf, 120, "Hips", out var hipsB, rootB);
        var bodyB = CreateGameObject(sf, 130, "Body", out _, rootB);

        var sharedMesh = CreateSkinnedTriangle(sf, 500);
        var rendererA = (SkinnedMeshRenderer)RuntimeHelpers.GetUninitializedObject(typeof(SkinnedMeshRenderer));
        rendererA.assetsFile = sf;
        rendererA.m_PathID = 501;
        rendererA.m_Mesh = new PPtr<Mesh>(0, sharedMesh.m_PathID, sf);
        rendererA.m_Bones = new[] { new PPtr<Transform>(0, hipsA.m_PathID, sf) };
        bodyA.m_SkinnedMeshRenderer = rendererA;

        var rendererB = (SkinnedMeshRenderer)RuntimeHelpers.GetUninitializedObject(typeof(SkinnedMeshRenderer));
        rendererB.assetsFile = sf;
        rendererB.m_PathID = 502;
        rendererB.m_Mesh = new PPtr<Mesh>(0, sharedMesh.m_PathID, sf);
        rendererB.m_Bones = new[] { new PPtr<Transform>(0, hipsB.m_PathID, sf) };
        bodyB.m_SkinnedMeshRenderer = rendererB;

        var clip = CreateClip(sf, 904, "LiftA", CreatePositionCurve("Hips", (0f, new Vector3(0, 0, 0)), (1f, new Vector3(0, 3, 0))));
        var snapshot = new Scene3DPreviewSnapshot
        {
            UniqueMeshes = new[] { new Scene3DUniqueMesh { MeshIndex = 0, Name = "SharedBody" } },
            Items = new[]
            {
                CreateItem(0, bodyA, meshIndex: 0),
                CreateItem(1, bodyB, meshIndex: 0)
            }
        };

        var playback = Scene3DAnimationPlayback.Create(Scene3DAnimationRig.Build(rootA), clip, null, snapshot, out string reason);
        Assert.NotNull(playback);
        Assert.Equal(string.Empty, reason);

        var frame = playback!.Evaluate(1f);
        var entry = Assert.Single(frame.Meshes);
        Assert.Equal(0, entry.Key);
        Assert.False(frame.Meshes.ContainsKey(1));
        Assert.Same(sharedMesh, entry.Value.SourceMesh);
        Assert.NotNull(entry.Value.UnityPositions);
    }

    [Fact]
    public void Playback_UsesOnlyTheBoundFaceAndAppliesUnanimatedRendererWeights()
    {
        var sf = CreateSerializedFile("anim_faces.assets");
        CreateGameObject(sf, 10, "Character", out var root, null);
        CreateGameObject(sf, 20, "Primary", out var primary, root);
        CreateGameObject(sf, 30, "Secondary", out var secondary, root);
        var face = CreateGameObject(sf, 40, "Face", out _, primary);
        var otherFace = CreateGameObject(sf, 50, "Face", out _, secondary);
        var mesh = CreateSkinnedTriangle(sf, 500);
        mesh.m_Shapes = CreateFaceShapes();
        AttachFaceRenderer(face, mesh, null, 70f, 50f);
        AttachFaceRenderer(otherFace, mesh, null, 20f, 30f);

        var clip = CreateClip(sf, 905, "Face");
        clip.m_FloatCurves = new[]
        {
            CreateFaceCurve("Primary/Face", "Expression.Smile", (0f, 0f), (1f, 100f))
        };
        var snapshot = CreateSnapshot(CreateItem(0, face, 0), CreateItem(1, otherFace, 0));

        var playback = Scene3DAnimationPlayback.Create(Scene3DAnimationRig.Build(root), clip, null, snapshot, out string reason);

        Assert.NotNull(playback);
        Assert.Equal(string.Empty, reason);
        var firstFrame = playback.Evaluate(0f);
        Assert.Empty(firstFrame.Transforms);
        Assert.Equal(0f, Assert.Single(firstFrame.Meshes).Value.UnityPositions![6], 4);
        var frame = playback.Evaluate(0.75f);
        var faceFrame = Assert.Single(frame.Meshes);
        Assert.Equal(0, faceFrame.Key);
        Assert.Equal(1.5f, faceFrame.Value.UnityPositions![6], 4);
        Assert.Equal(1.25f, faceFrame.Value.UnityPositions[7], 4);
        Assert.Equal(0.5f, faceFrame.Value.UnityNormals![7], 4);
    }

    [Fact]
    public void Playback_DecodesDenseAndConstantBlendShapesBeforeAnimatedBoneScale()
    {
        var sf = CreateSerializedFile("anim_face_rig.assets");
        CreateGameObject(sf, 10, "Character", out var root, null);
        CreateGameObject(sf, 20, "Bone", out var bone, root);
        var face = CreateGameObject(sf, 30, "Face", out _, root);
        var mesh = CreateSkinnedTriangle(sf, 500);
        mesh.m_Shapes = CreateFaceShapes();
        AttachFaceRenderer(face, mesh, bone, 70f, 0f);

        var clip = CreateClip(sf, 906, "Face and bone");
        clip.m_SampleRate = 8f;
        var constant = (ConstantClip)RuntimeHelpers.GetUninitializedObject(typeof(ConstantClip));
        constant.data = new[] { 50f };
        clip.m_MuscleClip = (ClipMuscleConstant)RuntimeHelpers.GetUninitializedObject(typeof(ClipMuscleConstant));
        clip.m_MuscleClip.m_StopTime = 1f;
        var inner = (Clip)RuntimeHelpers.GetUninitializedObject(typeof(Clip));
        inner.m_DenseClip = new DenseClip
        {
            m_CurveCount = 4,
            m_FrameCount = 2,
            m_SampleRate = 1f,
            m_SampleArray = new[] { 0f, 1f, 1f, 1f, 100f, 2f, 1f, 1f }
        };
        inner.m_ConstantClip = constant;
        clip.m_MuscleClip.m_Clip = inner;
        clip.m_ClipBindingConstant = new AnimationClipBindingConstant
        {
            genericBindings = new[]
            {
                new GenericBinding { path = Hash("Face"), attribute = Hash("Expression.Smile"), typeID = ClassIDType.SkinnedMeshRenderer, customType = 20 },
                new GenericBinding { path = Hash("Bone"), attribute = 3, typeID = ClassIDType.Transform },
                new GenericBinding { path = Hash("Face"), attribute = Hash("blendShape.Other"), typeID = ClassIDType.SkinnedMeshRenderer, customType = 20 }
            }
        };

        var playback = Scene3DAnimationPlayback.Create(Scene3DAnimationRig.Build(root), clip, null,
            CreateSnapshot(CreateItem(0, face, 0)), out string reason);

        Assert.NotNull(playback);
        Assert.Equal(string.Empty, reason);
        Assert.Equal(8f, playback.SampleRate);
        Assert.Equal(9, playback.FrameCount);
        var midway = Assert.Single(playback.Evaluate(0.5f).Meshes).Value;
        Assert.Equal(1.5f, midway.UnityPositions![6], 4);
        var end = Assert.Single(playback.Evaluate(1f).Meshes).Value;
        Assert.Equal(4f, end.UnityPositions![6], 4);
        Assert.Equal(1.25f, end.UnityPositions[7], 4);
        Assert.Equal(-4f, end.Vertices[16], 4);
    }

    [Fact]
    public void Playback_AppliesWeightedTangentsOnExplicitBlendShapeCurves()
    {
        var sf = CreateSerializedFile("anim_weighted_face.assets");
        var face = CreateGameObject(sf, 10, "Face", out var root, null);
        var mesh = CreateSkinnedTriangle(sf, 500);
        mesh.m_Shapes = CreateFaceShapes();
        AttachFaceRenderer(face, mesh, null, 0f, 0f);

        var clip = CreateClip(sf, 909, "Weighted face");
        var curve = CreateFaceCurve(string.Empty, "Expression.Smile", (0f, 0f), (1f, 100f));
        var keys = curve.curve.m_Curve;
        keys[0].weightedMode = 2;
        keys[0].outSlope = 200f;
        keys[0].outWeight = 0.1f;
        keys[1].weightedMode = 1;
        keys[1].inSlope = 60f;
        keys[1].inWeight = 0.4f;
        clip.m_FloatCurves = new[] { curve };
        var playback = Scene3DAnimationPlayback.Create(Scene3DAnimationRig.Build(root), clip, null,
            CreateSnapshot(CreateItem(0, face, 0)), out string reason);

        Assert.NotNull(playback);
        Assert.Equal(string.Empty, reason);
        // Halfway along the weighted Bézier segment is 0.3875 seconds at weight 48.5.
        Assert.Equal(0.97f, Assert.Single(playback.Evaluate(0.3875f).Meshes).Value.UnityPositions![6], 4);
    }

    [Fact]
    public void Playback_SamplesTheStreamedCurveAtTheExactSeekTime()
    {
        var sf = CreateSerializedFile("anim_streamed_face.assets");
        var face = CreateGameObject(sf, 10, "Face", out var root, null);
        var mesh = CreateSkinnedTriangle(sf, 500);
        mesh.m_Shapes = CreateFaceShapes();
        AttachFaceRenderer(face, mesh, null, 0f, 0f);

        var clip = CreateClip(sf, 907, "Streamed face");
        clip.m_MuscleClip = (ClipMuscleConstant)RuntimeHelpers.GetUninitializedObject(typeof(ClipMuscleConstant));
        clip.m_MuscleClip.m_StopTime = 2f;
        var inner = (Clip)RuntimeHelpers.GetUninitializedObject(typeof(Clip));
        var streamed = (StreamedClip)RuntimeHelpers.GetUninitializedObject(typeof(StreamedClip));
        // Each streamed frame stores time and key count, followed by the curve index and cubic coefficients per key.
        streamed.curveCount = 1;
        streamed.data = new uint[]
        {
            Word(-float.MaxValue), 0u,
            Word(0f), 1u, 0u, Word(0f), Word(0f), Word(0f), Word(25f),
            Word(1f), 1u, 0u, Word(25f), Word(0f), Word(0f), Word(50f),
            Word(2f), 1u, 0u, Word(0f), Word(0f), Word(0f), Word(75f),
            Word(float.PositiveInfinity), 0u
        };
        inner.m_StreamedClip = streamed;
        clip.m_MuscleClip.m_Clip = inner;
        clip.m_ClipBindingConstant = new AnimationClipBindingConstant
        {
            genericBindings = new[]
            {
                new GenericBinding { path = 0, attribute = Hash("Expression.Smile"), typeID = ClassIDType.SkinnedMeshRenderer, customType = 20 }
            }
        };

        var playback = Scene3DAnimationPlayback.Create(Scene3DAnimationRig.Build(root), clip, null,
            CreateSnapshot(CreateItem(0, face, 0)), out string reason);

        Assert.NotNull(playback);
        Assert.Equal(string.Empty, reason);
        Assert.Equal(0.5f, Assert.Single(playback.Evaluate(0.5f).Meshes).Value.UnityPositions![6], 4);
        Assert.Equal(1.0625f, Assert.Single(playback.Evaluate(1.5f).Meshes).Value.UnityPositions![6], 4);
        Assert.Equal(1.5f, Assert.Single(playback.Evaluate(2f).Meshes).Value.UnityPositions![6], 4);

        static uint Word(float value) => BitConverter.SingleToUInt32Bits(value);
    }

    [Fact]
    public void Playback_DoesNotBindFacialCurvesToAnotherRendererWithTheSameChannel()
    {
        var sf = CreateSerializedFile("anim_wrong_face.assets");
        CreateGameObject(sf, 10, "Character", out var root, null);
        var face = CreateGameObject(sf, 20, "Face", out _, root);
        var mesh = CreateSkinnedTriangle(sf, 500);
        mesh.m_Shapes = CreateFaceShapes();
        AttachFaceRenderer(face, mesh, null, 0f, 0f);
        var clip = CreateClip(sf, 908, "Missing face");
        clip.m_FloatCurves = new[]
        {
            CreateFaceCurve("Other/Face", "Expression.Smile", (0f, 0f), (1f, 100f))
        };

        var playback = Scene3DAnimationPlayback.Create(Scene3DAnimationRig.Build(root), clip, null,
            CreateSnapshot(CreateItem(0, face, 0)), out string reason);

        Assert.Null(playback);
        Assert.Contains("blend shape curves", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void TrackSet_SamplesBetweenKeysAndHoldsEnds()
    {
        var tracks = new AnimationTrackSet();
        tracks.AddPosition(0, 0f, new OpenTK.Mathematics.Vector3(0, 0, 0));
        tracks.AddPosition(0, 2f, new OpenTK.Mathematics.Vector3(4, 0, 0));
        tracks.SortAll();
        var fallback = new OpenTK.Mathematics.Vector3(9, 9, 9);

        Assert.Equal(2f, tracks.SamplePosition(0, 1f, fallback).X, 4);
        Assert.Equal(4f, tracks.SamplePosition(0, 5f, fallback).X, 4);
        Assert.Equal(0f, tracks.SamplePosition(0, -1f, fallback).X, 4);
        Assert.Equal(fallback, tracks.SamplePosition(1, 1f, fallback));
        Assert.True(tracks.HasAnyTrack(0));
        Assert.False(tracks.HasAnyTrack(1));
    }

    [Fact]
    public void SkinBinding_ConvertsUnityColumnMajorMatricesToRowVectorForm()
    {
        var unity = Matrix4x4.Translate(new Vector3(3f, 4f, 5f));

        var converted = Scene3DSkinBinding.FromUnityMatrix(unity);

        Assert.Equal(new System.Numerics.Vector3(3, 4, 5), converted.Translation);
        Assert.Equal(new System.Numerics.Vector3(4, 4, 5), System.Numerics.Vector3.Transform(new System.Numerics.Vector3(1, 0, 0), converted));
    }

    [Fact]
    public void Rig_Build_SupportsOver20000NodesWithoutArtificialCap_AndPreservesCycleProtection()
    {
        var sf = CreateSerializedFile("anim_22k_nodes.assets");
        var rootGo = CreateGameObjectFast(sf, 1, "Root", out var rootTr, null);

        // Build 22,500 total nodes: 1 root + 225 groups + (225 * 99) + 249 = 22,500? Use 225 groups x 99 children = 22,275 + 225 + 1 = 22,501 nodes.
        const int groupCount = 225;
        const int childrenPerGroup = 99;
        var groupPtrs = new PPtr<Transform>[groupCount];
        long nextId = 2;
        GameObject? lastLeafGo = null;
        Transform? lastLeafTr = null;
        for (int g = 0; g < groupCount; g++)
        {
            CreateGameObjectFast(sf, nextId++, $"Group{g}", out var groupTr, rootTr);
            groupPtrs[g] = new PPtr<Transform>(0, groupTr.m_PathID, sf);
            var childPtrs = new PPtr<Transform>[childrenPerGroup];
            for (int c = 0; c < childrenPerGroup; c++)
            {
                var leafGo = CreateGameObjectFast(sf, nextId++, $"Leaf{c}", out var leafTr, groupTr);
                childPtrs[c] = new PPtr<Transform>(0, leafTr.m_PathID, sf);
                lastLeafGo = leafGo;
                lastLeafTr = leafTr;
            }
            groupTr.m_Children = childPtrs;
        }
        rootTr.m_Children = groupPtrs;

        // Inject a cycle from the final leaf back to rootTr to verify HashSet<Transform> cycle protection stays intact
        lastLeafTr!.m_Children = new[] { new PPtr<Transform>(0, rootTr.m_PathID, sf) };

        var rig = Scene3DAnimationRig.Build(rootTr);
        Assert.Equal(1 + groupCount + groupCount * childrenPerGroup, rig.Count);
        Assert.True(rig.Count > 20_000);
        Assert.True(rig.TryResolvePath($"Group{groupCount - 1}/Leaf{childrenPerGroup - 1}", out int lastIdx));
        Assert.Equal(rig.Count - 1, lastIdx);

        // Animate the final node past index 20,000 and verify playback evaluates it accurately
        var clip = CreateClip(sf, 999999, "MoveDeepLeaf",
            CreatePositionCurve($"Group{groupCount - 1}/Leaf{childrenPerGroup - 1}", (0f, Vector3.Zero), (1f, new Vector3(6f, 3f, 0f))));
        var snapshot = CreateSnapshot(
            CreateItem(0, rootGo, meshIndex: 0),
            CreateItem(1, lastLeafGo!, meshIndex: 0));

        var playback = Scene3DAnimationPlayback.Create(rig, clip, null, snapshot, out string reason);
        Assert.NotNull(playback);
        Assert.Equal(string.Empty, reason);
        var frame = playback!.Evaluate(0.5f);
        var moved = Assert.Single(frame.Transforms);
        Assert.Equal(lastLeafGo!.m_PathID, moved.GameObjectPathId);
        Assert.Equal(-3f, moved.WorldMatrix.Translation.X, 4);
        Assert.Equal(1.5f, moved.WorldMatrix.Translation.Y, 4);
    }

    [Fact]
    public void Playback_DoesNotPinAnimationClipOrStreamedClipDataAfterGc()
    {
        var (playback, weakClip, weakData) = BuildPlaybackFrom500CurveStreamedClip();
        for (int i = 0; i < 3; i++)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }

        Assert.False(weakClip.IsAlive, "Scene3DAnimationPlayback must NOT keep AnimationClip alive.");
        Assert.False(weakData.IsAlive, "Scene3DAnimationPlayback must NOT keep StreamedClip.data alive.");

        // Playback still evaluates accurately after GC collects the clip and streamed data
        var frame = playback.Evaluate(0.5f);
        var meshFrame = Assert.Single(frame.Meshes).Value;
        // Bone moves +2 Y at t=0.5 (from 0..4), and Smile weight is 50 => +1 X delta on vertex 2 (at rest x=0, y=1)
        Assert.Equal(1.0f, meshFrame.UnityPositions![6], 3);
        Assert.Equal(3.0f, meshFrame.UnityPositions[7], 3);
    }

    [Fact]
    public void Playback_DeformedFrames_HaveDistinctThreadSafeBuffersAndBitExactParityWithGeometryBuilder()
    {
        var sf = CreateSerializedFile("anim_skin_parity.assets");
        CreateGameObject(sf, 10, "Character", out var root, null);
        CreateGameObject(sf, 20, "Bone", out var bone, root);
        var body = CreateGameObject(sf, 30, "Body", out _, root);
        var mesh = CreateSkinnedTriangle(sf, 500);
        mesh.m_Shapes = CreateFaceShapes();
        AttachFaceRenderer(body, mesh, bone, 0f, 0f);

        var clip = CreateClip(sf, 910, "SkinAndMorph",
            CreatePositionCurve("Bone", (0f, Vector3.Zero), (1f, new Vector3(2f, 4f, 0f))));
        clip.m_FloatCurves = new[] { CreateFaceCurve("Body", "Expression.Smile", (0f, 0f), (1f, 100f)) };

        var snapshot = CreateSnapshot(CreateItem(0, body, 0));
        var playback = Scene3DAnimationPlayback.Create(Scene3DAnimationRig.Build(root), clip, null, snapshot, out string reason);
        Assert.NotNull(playback);
        Assert.Equal(string.Empty, reason);

        var frameA = playback!.Evaluate(0.25f);
        var vertsACopy = (float[])frameA.Meshes[0].Vertices.Clone();
        var posACopy = (float[])frameA.Meshes[0].UnityPositions!.Clone();
        var normACopy = (float[])frameA.Meshes[0].UnityNormals!.Clone();

        var frameB = playback.Evaluate(0.75f);

        // Distinct buffers per frame (required by MeshPreviewControl.SceneAnimation ReferenceEquals check & thread safety)
        Assert.NotSame(frameA.Meshes[0].Vertices, frameB.Meshes[0].Vertices);
        Assert.NotSame(frameA.Meshes[0].UnityPositions, frameB.Meshes[0].UnityPositions);
        Assert.NotSame(frameA.Meshes[0].UnityNormals, frameB.Meshes[0].UnityNormals);

        // Evaluating frameB must NOT mutate frameA buffers
        Assert.Equal(vertsACopy, frameA.Meshes[0].Vertices);
        Assert.Equal(posACopy, frameA.Meshes[0].UnityPositions);
        Assert.Equal(normACopy, frameA.Meshes[0].UnityNormals);

        // Packed interleaved Vertices must match Scene3DMeshGeometryBuilder.BuildFromMesh(..., deformedFrame: true) bit-for-bit
        foreach (var frame in new[] { frameA, frameB })
        {
            var m = frame.Meshes[0];
            var refPayload = Scene3DMeshGeometryBuilder.BuildFromMesh(
                m.SourceMesh, m.FirstSubMesh, m.SubMeshCount, m.UnityPositions, m.UnityNormals, deformedFrame: true);
            Assert.Equal(refPayload.InterleavedPosNormUv.Length, m.Vertices.Length);
            for (int i = 0; i < refPayload.InterleavedPosNormUv.Length; i++)
            {
                Assert.Equal(
                    BitConverter.SingleToInt32Bits(refPayload.InterleavedPosNormUv[i]),
                    BitConverter.SingleToInt32Bits(m.Vertices[i]));
            }
        }

        // Also verify no-normals mesh fallback matches BuildFromMesh bit-for-bit
        var noNormMesh = CreateSkinnedTriangle(sf, 505);
        noNormMesh.m_Normals = null;
        var body2 = CreateGameObject(sf, 40, "BodyNoNorm", out _, root);
        AttachFaceRenderer(body2, noNormMesh, bone);
        var playbackNoNorm = Scene3DAnimationPlayback.Create(Scene3DAnimationRig.Build(root), clip, null,
            CreateSnapshot(CreateItem(0, body2, 0)), out string reason2);
        Assert.NotNull(playbackNoNorm);
        Assert.Equal(string.Empty, reason2);
        var noNormFrame = playbackNoNorm!.Evaluate(0.5f).Meshes[0];
        var refNoNorm = Scene3DMeshGeometryBuilder.BuildFromMesh(
            noNormFrame.SourceMesh, noNormFrame.FirstSubMesh, noNormFrame.SubMeshCount,
            noNormFrame.UnityPositions, noNormFrame.UnityNormals, deformedFrame: true);
        Assert.Equal(refNoNorm.InterleavedPosNormUv.Length, noNormFrame.Vertices.Length);
        for (int i = 0; i < refNoNorm.InterleavedPosNormUv.Length; i++)
        {
            Assert.Equal(
                BitConverter.SingleToInt32Bits(refNoNorm.InterleavedPosNormUv[i]),
                BitConverter.SingleToInt32Bits(noNormFrame.Vertices[i]));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (Scene3DAnimationPlayback Playback, WeakReference WeakClip, WeakReference WeakData)
        BuildPlaybackFrom500CurveStreamedClip()
    {
        const int unrelatedCount = 500;
        var sf = CreateSerializedFile("anim_gc_pin.assets");
        CreateGameObject(sf, 10, "Character", out var root, null);
        CreateGameObject(sf, 20, "Bone", out var bone, root);
        var face = CreateGameObject(sf, 30, "Face", out _, root);
        var mesh = CreateSkinnedTriangle(sf, 500);
        mesh.m_Shapes = CreateFaceShapes();
        AttachFaceRenderer(face, mesh, bone, 0f, 0f);

        var bindings = new GenericBinding[unrelatedCount + 2];
        for (int i = 0; i < unrelatedCount; i++)
        {
            bindings[i] = new GenericBinding { path = (uint)(6000 + i), attribute = 100u + (uint)i, typeID = ClassIDType.MonoBehaviour };
        }
        int bonePosSlot = unrelatedCount;
        int smileSlot = unrelatedCount + 3;
        bindings[unrelatedCount] = new GenericBinding { path = Hash("Bone"), attribute = 1u, typeID = ClassIDType.Transform };
        bindings[unrelatedCount + 1] = new GenericBinding { path = Hash("Face"), attribute = Hash("Expression.Smile"), typeID = ClassIDType.SkinnedMeshRenderer, customType = 20 };

        int totalSlots = unrelatedCount + 4;
        var words = new List<uint>();
        void AppendFrame(float time, float boneY, float smileWeight)
        {
            words.Add(BitConverter.SingleToUInt32Bits(time));
            words.Add((uint)totalSlots);
            for (int i = 0; i < unrelatedCount; i++)
            {
                words.Add((uint)i);
                words.Add(0u); words.Add(0u); words.Add(0u);
                words.Add(BitConverter.SingleToUInt32Bits(i * 0.01f));
            }
            // Bone position X, Y, Z (linear slope 4 on Y over [0,1])
            words.Add((uint)bonePosSlot); words.Add(0u); words.Add(0u); words.Add(0u); words.Add(0u);
            words.Add((uint)(bonePosSlot + 1)); words.Add(0u); words.Add(0u); words.Add(BitConverter.SingleToUInt32Bits(4f)); words.Add(BitConverter.SingleToUInt32Bits(boneY));
            words.Add((uint)(bonePosSlot + 2)); words.Add(0u); words.Add(0u); words.Add(0u); words.Add(0u);
            // Smile weight (linear slope 100 over [0,1])
            words.Add((uint)smileSlot); words.Add(0u); words.Add(0u); words.Add(BitConverter.SingleToUInt32Bits(100f)); words.Add(BitConverter.SingleToUInt32Bits(smileWeight));
        }

        AppendFrame(-3.4e38f, 0f, 0f);
        AppendFrame(0f, 0f, 0f);
        AppendFrame(1f, 4f, 100f);
        AppendFrame(float.PositiveInfinity, 4f, 100f);

        var rawData = words.ToArray();
        var streamed = (StreamedClip)RuntimeHelpers.GetUninitializedObject(typeof(StreamedClip));
        streamed.curveCount = (uint)totalSlots;
        streamed.data = rawData;

        var inner = (Clip)RuntimeHelpers.GetUninitializedObject(typeof(Clip));
        inner.m_StreamedClip = streamed;
        var muscle = (ClipMuscleConstant)RuntimeHelpers.GetUninitializedObject(typeof(ClipMuscleConstant));
        muscle.m_Clip = inner;
        muscle.m_StopTime = 1f;

        var clip = CreateClip(sf, 999, "LargeStreamedGcTest");
        clip.m_MuscleClip = muscle;
        clip.m_ClipBindingConstant = new AnimationClipBindingConstant { genericBindings = bindings };

        var playback = Scene3DAnimationPlayback.Create(Scene3DAnimationRig.Build(root), clip, null,
            CreateSnapshot(CreateItem(0, face, 0)), out string reason);
        Assert.NotNull(playback);
        Assert.Equal(string.Empty, reason);

        return (playback!, new WeakReference(clip), new WeakReference(rawData));
    }

    private static GameObject CreateGameObjectFast(SerializedFile sf, long pathId, string name, out Transform tr, Transform? parent)
    {
        var go = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
        go.assetsFile = sf;
        go.m_PathID = pathId;
        go.m_Name = name;
        go.m_IsActive = true;

        tr = (Transform)RuntimeHelpers.GetUninitializedObject(typeof(Transform));
        tr.assetsFile = sf;
        tr.m_PathID = pathId + 1_000_000L;
        tr.m_GameObject = new PPtr<GameObject>(0, pathId, sf);
        tr.m_LocalPosition = Vector3.Zero;
        tr.m_LocalRotation = new Quaternion(0, 0, 0, 1);
        tr.m_LocalScale = Vector3.One;
        tr.m_Father = parent != null ? new PPtr<Transform>(0, parent.m_PathID, sf) : new PPtr<Transform>(0, 0, sf);
        tr.m_Children = Array.Empty<PPtr<Transform>>();
        go.m_Transform = tr;
        go.m_Components = new[] { new PPtr<Component>(0, tr.m_PathID, sf) };
        sf.AddObject(go);
        sf.AddObject(tr);
        return go;
    }

    private static SerializedFile CreateSerializedFile(string name)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        typeof(SerializedFile).GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(sf, new object());
        sf.fileName = name;
        sf.fullName = name;
        sf.originalPath = name;
        sf.Objects = new List<AssetStudio.Object>();
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
        sf.m_Externals = new List<FileIdentifier>();
        sf.version = new[] { 2022, 3, 10, 1 };
        return sf;
    }

    private static GameObject CreateGameObject(SerializedFile sf, long pathId, string name, out Transform tr, Transform? parent)
    {
        var go = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
        go.assetsFile = sf;
        go.m_PathID = pathId;
        go.m_Name = name;
        go.m_IsActive = true;

        tr = (Transform)RuntimeHelpers.GetUninitializedObject(typeof(Transform));
        tr.assetsFile = sf;
        tr.m_PathID = pathId + 1000;
        tr.m_GameObject = new PPtr<GameObject>(0, pathId, sf);
        tr.m_LocalPosition = Vector3.Zero;
        tr.m_LocalRotation = new Quaternion(0, 0, 0, 1);
        tr.m_LocalScale = Vector3.One;
        tr.m_Father = parent != null ? new PPtr<Transform>(0, parent.m_PathID, sf) : new PPtr<Transform>(0, 0, sf);
        tr.m_Children = Array.Empty<PPtr<Transform>>();
        go.m_Transform = tr;
        go.m_Components = new[] { new PPtr<Component>(0, tr.m_PathID, sf) };
        sf.AddObject(go);
        sf.AddObject(tr);
        if (parent != null)
        {
            parent.m_Children = parent.m_Children.Append(new PPtr<Transform>(0, tr.m_PathID, sf)).ToArray();
        }

        return go;
    }

    private static Vector3Curve CreatePositionCurve(string path, params (float Time, Vector3 Value)[] keys)
    {
        var curve = (AnimationCurve<Vector3>)RuntimeHelpers.GetUninitializedObject(typeof(AnimationCurve<Vector3>));
        curve.m_Curve = keys.Select(key =>
        {
            var keyframe = (Keyframe<Vector3>)RuntimeHelpers.GetUninitializedObject(typeof(Keyframe<Vector3>));
            keyframe.time = key.Time;
            keyframe.value = key.Value;
            return keyframe;
        }).ToArray();
        var vectorCurve = (Vector3Curve)RuntimeHelpers.GetUninitializedObject(typeof(Vector3Curve));
        vectorCurve.path = path;
        vectorCurve.curve = curve;
        return vectorCurve;
    }

    private static AnimationClip CreateClip(SerializedFile sf, long pathId, string name, params Vector3Curve[] positionCurves)
    {
        var clip = (AnimationClip)RuntimeHelpers.GetUninitializedObject(typeof(AnimationClip));
        clip.assetsFile = sf;
        clip.m_PathID = pathId;
        clip.m_Name = name;
        clip.m_PositionCurves = positionCurves;
        clip.m_SampleRate = 30f;
        return clip;
    }

    private static uint Hash(string name) => AssetStudio.Modding.SemanticGraphService.ComputeUnityBonePathHash(name);

    private static FloatCurve CreateFaceCurve(string path, string name, params (float Time, float Value)[] keys)
    {
        var curve = (AnimationCurve<float>)RuntimeHelpers.GetUninitializedObject(typeof(AnimationCurve<float>));
        curve.m_Curve = keys.Select(key =>
        {
            var frame = (Keyframe<float>)RuntimeHelpers.GetUninitializedObject(typeof(Keyframe<float>));
            frame.time = key.Time;
            frame.value = key.Value;
            frame.inSlope = 100f;
            frame.outSlope = 100f;
            return frame;
        }).ToArray();
        var floatCurve = (FloatCurve)RuntimeHelpers.GetUninitializedObject(typeof(FloatCurve));
        floatCurve.path = path;
        floatCurve.attribute = "blendShape." + name;
        floatCurve.classID = ClassIDType.SkinnedMeshRenderer;
        floatCurve.curve = curve;
        return floatCurve;
    }

    private static BlendShapeData CreateFaceShapes()
    {
        var shapes = (BlendShapeData)RuntimeHelpers.GetUninitializedObject(typeof(BlendShapeData));
        shapes.vertices = new[] { CreateDelta(1f, 0f), CreateDelta(2f, 0f), CreateDelta(0f, 0.5f) };
        shapes.shapes = Enumerable.Range(0, 3).Select(i =>
        {
            var shape = (MeshBlendShape)RuntimeHelpers.GetUninitializedObject(typeof(MeshBlendShape));
            shape.firstVertex = (uint)i;
            shape.vertexCount = 1;
            shape.hasNormals = i < 2;
            return shape;
        }).ToArray();
        shapes.channels = new[] { CreateChannel("Expression.Smile", 0, 2), CreateChannel("Other", 2, 1) };
        shapes.fullWeights = new[] { 50f, 100f, 100f };
        return shapes;

        static BlendShapeVertex CreateDelta(float x, float y)
        {
            var delta = (BlendShapeVertex)RuntimeHelpers.GetUninitializedObject(typeof(BlendShapeVertex));
            delta.index = 2;
            delta.vertex = new Vector3(x, y, 0f);
            delta.normal = new Vector3(0f, 0.5f, 0f);
            return delta;
        }

        static MeshBlendShapeChannel CreateChannel(string name, int first, int count)
        {
            var channel = (MeshBlendShapeChannel)RuntimeHelpers.GetUninitializedObject(typeof(MeshBlendShapeChannel));
            channel.name = name;
            channel.nameHash = Hash(name);
            channel.frameIndex = first;
            channel.frameCount = count;
            return channel;
        }
    }

    private static void AttachFaceRenderer(GameObject face, Mesh mesh, Transform? bone, params float[] weights)
    {
        var sf = face.assetsFile;
        var renderer = (SkinnedMeshRenderer)RuntimeHelpers.GetUninitializedObject(typeof(SkinnedMeshRenderer));
        renderer.assetsFile = sf;
        renderer.m_Mesh = new PPtr<Mesh>(0, mesh.m_PathID, sf);
        renderer.m_Bones = bone == null ? Array.Empty<PPtr<Transform>>() : new[] { new PPtr<Transform>(0, bone.m_PathID, sf) };
        renderer.m_BlendShapeWeights = weights;
        face.m_SkinnedMeshRenderer = renderer;
    }

    private static Mesh CreateSkinnedTriangle(SerializedFile sf, long pathId)
    {
        var mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
        mesh.assetsFile = sf;
        mesh.m_PathID = pathId;
        mesh.m_Name = "Body";
        mesh.m_VertexCount = 3;
        mesh.m_Vertices = new[] { 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f };
        mesh.m_Normals = new[] { 0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f };
        mesh.m_UV0 = new[] { 0f, 0f, 1f, 0f, 0f, 1f };
        mesh.m_Indices = new List<uint> { 0, 1, 2 };
        var subMesh = (SubMesh)RuntimeHelpers.GetUninitializedObject(typeof(SubMesh));
        subMesh.indexCount = 3;
        subMesh.vertexCount = 3;
        mesh.m_SubMeshes = new[] { subMesh };
        mesh.m_BindPose = new[] { Matrix4x4.Scale(Vector3.One) };
        mesh.m_Skin = Enumerable.Range(0, 3)
            .Select(static _ => new BoneWeights4 { boneIndex = new[] { 0, 0, 0, 0 }, weight = new[] { 1f, 0f, 0f, 0f } })
            .ToArray();
        typeof(Mesh).GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, true);
        typeof(Mesh).GetField("m_ProcessLock", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, new object());
        sf.AddObject(mesh);
        return mesh;
    }

    private static Scene3DRenderItem CreateItem(int index, GameObject go, int meshIndex) => new()
    {
        Index = index,
        MeshIndex = meshIndex,
        Name = go.m_Name,
        GameObjectPathId = go.m_PathID,
        SourceFileName = go.assetsFile.fileName,
        IsActive = true
    };

    private static Scene3DPreviewSnapshot CreateSnapshot(params Scene3DRenderItem[] items) => new()
    {
        UniqueMeshes = new[] { new Scene3DUniqueMesh { MeshIndex = 0, Name = "Mesh" } },
        Items = items
    };
}
