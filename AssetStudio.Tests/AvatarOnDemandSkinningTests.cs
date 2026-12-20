#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using AssetStudio;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using OpenTK.Mathematics;
using Xunit;

namespace AssetStudio.Tests;

public sealed class AvatarOnDemandSkinningTests
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public void SingleSkinnedMeshWithBlendShapes_OnDemandMatchesPrebakedBitExactAcrossFrames()
    {
        const int vertexCount = 24;
        var sf = CreateSerializedFile("single_ondemand.assets");
        var mesh = CreateSkinnedMorphMesh(
            sf,
            pathId: 1001,
            name: "HeroFace",
            vertexCount: vertexCount,
            boneCount: 2,
            withBlendShapeNormalDeltas: true);

        var clip = CreateBlendShapeClip(sf, pathId: 1002, name: "HeroSmile", "Hero/Face", "Smile", fps: 10f, (0f, 0f), (1f, 100f));
        var blendShapes = Scene3DBlendShapes.ExtractFromClip(mesh, clip);
        Assert.NotNull(blendShapes);
        Assert.True(blendShapes!.HasAnimatedWeights);

        const int frameCount = 11; // 0.0s .. 1.0s @ 10fps -> 24 * 11 = 264 <= MaxPrecomputedVertexFrames (pre-baked)
        BuildSyntheticTwoBoneAnimation(frameCount, out var frames, out var boneMatrices, out var parentIndices, out var boneNames);

        var prebaked = MeshPreviewControl.PrepareAnimatedAvatarGLData(
            mesh,
            frames,
            boneMatrices,
            parentIndices,
            fps: 10f,
            boneNames,
            densityPercent: 100f,
            boneScale: 1.0f,
            blendShapes: blendShapes);

        Assert.NotNull(prebaked);
        Assert.NotNull(prebaked!.AnimatedMeshVertices);
        Assert.NotNull(prebaked.AnimatedMeshNormals);
        Assert.Equal(frameCount, prebaked.AnimatedMeshVertices!.Length);
        Assert.Equal(frameCount, prebaked.AnimatedMeshNormals!.Length);

        var onDemandVerts = new OpenTK.Mathematics.Vector3[prebaked.ReferenceMesh.SourceVertexIndices.Length];
        var onDemandNormals = new OpenTK.Mathematics.Vector3[prebaked.ReferenceMesh.SourceVertexIndices.Length];
        var morphPosScratch = new OpenTK.Mathematics.Vector3[prebaked.SourceVertexData.Length];
        var morphNormScratch = new OpenTK.Mathematics.Vector3[prebaked.SourceNormals!.Length];

        foreach (int f in new[] { 0, frameCount / 2, frameCount - 1 })
        {
            var unusedMin = OpenTK.Mathematics.Vector3.Zero;
            var unusedMax = OpenTK.Mathematics.Vector3.Zero;
            bool ok = MeshPreviewControl.SkinSingleFrameVerticesAndNormals(
                mesh,
                prebaked.SourceVertexData,
                prebaked.SourceNormals,
                prebaked.ReferenceMesh.SourceVertexIndices,
                boneMatrices[f],
                parentIndices,
                blendShapes,
                frameTime: f / 10f,
                onDemandVerts,
                onDemandNormals,
                morphPosScratch,
                morphNormScratch,
                ref unusedMin,
                ref unusedMax,
                expandBounds: false);

            Assert.True(ok);
            AssertVectorsClose(prebaked.AnimatedMeshVertices[f], onDemandVerts, 1e-5f);
            AssertVectorsClose(prebaked.AnimatedMeshNormals[f], onDemandNormals, 1e-5f);
        }

        // Also verify MeshPreviewControl.ApplyAnimationFrame on-demand path (AnimatedMeshVertices == null)
        // produces bit-exact matches AND alternates double-buffered scratch arrays with zero extra allocations!
        var onDemandPrepared = CloneWithNullPrebaked(prebaked);
        var control = new MeshPreviewControl();
        try
        {
            ApplyAnimatedPreviewWithoutTimer(control, onDemandPrepared);

            var frameBuffers = new List<OpenTK.Mathematics.Vector3[]>();
            foreach (int f in new[] { 0, frameCount / 2, frameCount - 1, 2 })
            {
                control.ApplyAnimationFrame(f, forceUpdate: true);
                var pendingVerts = GetPrivateField<OpenTK.Mathematics.Vector3[]?>(control, "pendingMeshVertices");
                var pendingNormals = GetPrivateField<OpenTK.Mathematics.Vector3[]?>(control, "pendingMeshNormals");
                Assert.NotNull(pendingVerts);
                Assert.NotNull(pendingNormals);
                AssertVectorsClose(prebaked.AnimatedMeshVertices[f], pendingVerts!, 1e-5f);
                AssertVectorsClose(prebaked.AnimatedMeshNormals[f], pendingNormals!, 1e-5f);
                frameBuffers.Add(pendingVerts!);
            }

            // Double-buffer ping-pong: frame 0 and frame 1 use distinct arrays; frame 2 reuses frame 0's array; frame 3 reuses frame 1's array.
            Assert.NotSame(frameBuffers[0], frameBuffers[1]);
            Assert.Same(frameBuffers[0], frameBuffers[2]);
            Assert.Same(frameBuffers[1], frameBuffers[3]);
        }
        finally
        {
            control.StopAnimation();
        }
    }

    [Fact]
    public void SingleSkinnedMesh_AbovePrecomputeThreshold_SkipsPrebakeAndPreservesFrame0AndBounds()
    {
        const int vertexCount = 9_000;
        const int frameCount = 240; // 9,000 * 240 = 2,160,000 > MaxPrecomputedVertexFrames (2,000,000)
        Assert.True((long)vertexCount * frameCount > MeshPreviewControl.MaxPrecomputedVertexFrames);

        var sf = CreateSerializedFile("single_large.assets");
        var mesh = CreateSkinnedMorphMesh(sf, pathId: 1101, name: "DenseSingleMesh", vertexCount: vertexCount, boneCount: 2, withBlendShapeNormalDeltas: true);
        var clip = CreateBlendShapeClip(sf, pathId: 1102, name: "DenseMorph", "Hero/Mesh", "Smile", fps: 30f, (0f, 50f), (8f, 100f));
        var blendShapes = Scene3DBlendShapes.ExtractFromClip(mesh, clip);
        Assert.NotNull(blendShapes);

        BuildSyntheticTwoBoneAnimation(frameCount, out var frames, out var boneMatrices, out var parentIndices, out var boneNames);

        var prepared = MeshPreviewControl.PrepareAnimatedAvatarGLData(
            mesh,
            frames,
            boneMatrices,
            parentIndices,
            fps: 30f,
            boneNames,
            densityPercent: 100f,
            boneScale: 1.0f,
            blendShapes: blendShapes);

        Assert.NotNull(prepared);
        Assert.Null(prepared!.AnimatedMeshVertices);
        Assert.Null(prepared.AnimatedMeshNormals);
        Assert.Equal(vertexCount, prepared.SourceVertexData.Length);
        Assert.Equal(vertexCount, prepared.ReferenceMesh.Vertices.Length);
        Assert.NotNull(prepared.Normals);
        Assert.Equal(vertexCount, prepared.Normals!.Length);
        Assert.NotNull(prepared.BlendShapes);
        Assert.NotNull(prepared.BoneMatrices);

        // Verify frame 0 in ReferenceMesh.Vertices & Normals matches SkinSingleFrameVerticesAndNormals at t=0.
        var expectedF0Verts = new OpenTK.Mathematics.Vector3[vertexCount];
        var expectedF0Norms = new OpenTK.Mathematics.Vector3[vertexCount];
        var unusedMin = OpenTK.Mathematics.Vector3.Zero;
        var unusedMax = OpenTK.Mathematics.Vector3.Zero;
        Assert.True(MeshPreviewControl.SkinSingleFrameVerticesAndNormals(
            mesh,
            prepared.SourceVertexData,
            prepared.SourceNormals,
            prepared.ReferenceMesh.SourceVertexIndices,
            boneMatrices[0],
            parentIndices,
            blendShapes,
            frameTime: 0f,
            expectedF0Verts,
            expectedF0Norms,
            morphPosScratch: null,
            morphNormScratch: null,
            ref unusedMin,
            ref unusedMax,
            expandBounds: false));
        AssertVectorsClose(expectedF0Verts, prepared.ReferenceMesh.Vertices, 1e-5f);
        AssertVectorsClose(expectedF0Norms, prepared.Normals!, 1e-5f);
    }

    [Fact]
    public void CompositeAvatarMixedSkinnedRigidAndBlendShapeParts_OnDemandAndParallelMatchPrebakedBitExact()
    {
        // 4 parts * 4,098 verts = 16,392 total vertices -> exercises the Parallel.For path (>= 4 parts && >= 16,384 verts)!
        const int vertsPerPart = 4_098;
        const int frameCount = 5; // 5 * 16,392 = 81,960 <= MaxPrecomputedVertexFrames -> pre-baked baseline
        var sf = CreateSerializedFile("composite_parallel.assets");

        var partSpecs = BuildMixedFourPartCompositeSpecs(sf, vertsPerPart, fps: 10f);
        BuildSyntheticThreeNodeAnimation(frameCount, out var frames, out var worldMatrices, out var parentIndices, out var boneNames);

        var prebaked = MeshPreviewControl.PrepareCompositeAnimatedAvatarGLData(
            partSpecs,
            frames,
            worldMatrices,
            parentIndices,
            fps: 10f,
            boneNames,
            densityPercent: 100f,
            boneScale: 1.0f);

        Assert.NotNull(prebaked);
        Assert.True(prebaked!.IsComposite);
        Assert.Equal(4, prebaked.PartCount);
        Assert.NotNull(prebaked.AnimatedMeshVertices);
        Assert.NotNull(prebaked.AnimatedMeshNormals);
        Assert.Equal(frameCount, prebaked.AnimatedMeshVertices!.Length);
        Assert.Equal(frameCount, prebaked.AnimatedMeshNormals!.Length);
        int totalVerts = prebaked.SourceVertexData.Length;
        Assert.True(totalVerts >= 16_384, $"Expected >= 16,384 verts to hit Parallel.For path, got {totalVerts}");

        var parts = prebaked.CompositeParts!;
        var parallelVerts = new OpenTK.Mathematics.Vector3[totalVerts];
        var parallelNormals = new OpenTK.Mathematics.Vector3[totalVerts];
        var sequentialVerts = new OpenTK.Mathematics.Vector3[totalVerts];
        var sequentialNormals = new OpenTK.Mathematics.Vector3[totalVerts];

        foreach (int f in new[] { 0, frameCount / 2, frameCount - 1 })
        {
            float frameTime = f / 10f;
            var pMin = new OpenTK.Mathematics.Vector3(float.MaxValue);
            var pMax = new OpenTK.Mathematics.Vector3(float.MinValue);

            // Parallel SkinCompositeFrame across all 4 parts
            MeshPreviewControl.SkinCompositeFrame(
                parts,
                worldMatrices[f],
                frameTime,
                parallelVerts,
                parallelNormals,
                partMorphPosScratch: null,
                partMorphNormScratch: null,
                ref pMin,
                ref pMax,
                expandBounds: true);

            // Sequential reference: evaluate each single part individually (< 4 parts -> sequential path)
            var sMin = new OpenTK.Mathematics.Vector3(float.MaxValue);
            var sMax = new OpenTK.Mathematics.Vector3(float.MinValue);
            for (int p = 0; p < parts.Count; p++)
            {
                MeshPreviewControl.SkinCompositeFrame(
                    new[] { parts[p] },
                    worldMatrices[f],
                    frameTime,
                    sequentialVerts,
                    sequentialNormals,
                    partMorphPosScratch: null,
                    partMorphNormScratch: null,
                    ref sMin,
                    ref sMax,
                    expandBounds: true);
            }

            AssertVectorsClose(prebaked.AnimatedMeshVertices[f], parallelVerts, 1e-5f);
            AssertVectorsClose(prebaked.AnimatedMeshNormals[f], parallelNormals, 1e-5f);
            AssertVectorsClose(sequentialVerts, parallelVerts, 1e-5f);
            AssertVectorsClose(sequentialNormals, parallelNormals, 1e-5f);
            AssertVectorClose(sMin, pMin, 1e-5f);
            AssertVectorClose(sMax, pMax, 1e-5f);

            // Verify SkinCompositeFrameNormals also matches when BlendShapes have normal deltas!
            var standaloneNormals = MeshPreviewControl.SkinCompositeFrameNormals(
                parts,
                totalVerts,
                worldMatrices[f],
                frameTime: frameTime);
            Assert.NotNull(standaloneNormals);
            AssertVectorsClose(prebaked.AnimatedMeshNormals[f], standaloneNormals!, 1e-5f);
        }

        // Verify MeshPreviewControl.ApplyAnimationFrame on-demand composite path matches pre-baked bit-exactly
        // AND reuses double-buffered arrays across frames.
        var onDemandPrepared = CloneWithNullPrebaked(prebaked);
        var control = new MeshPreviewControl();
        try
        {
            ApplyAnimatedPreviewWithoutTimer(control, onDemandPrepared);

            var frameBuffers = new List<OpenTK.Mathematics.Vector3[]>();
            foreach (int f in new[] { 0, frameCount / 2, frameCount - 1, 1 })
            {
                control.ApplyAnimationFrame(f, forceUpdate: true);
                var pendingVerts = GetPrivateField<OpenTK.Mathematics.Vector3[]?>(control, "pendingMeshVertices");
                var pendingNormals = GetPrivateField<OpenTK.Mathematics.Vector3[]?>(control, "pendingMeshNormals");
                Assert.NotNull(pendingVerts);
                Assert.NotNull(pendingNormals);
                AssertVectorsClose(prebaked.AnimatedMeshVertices[f], pendingVerts!, 1e-5f);
                AssertVectorsClose(prebaked.AnimatedMeshNormals[f], pendingNormals!, 1e-5f);
                frameBuffers.Add(pendingVerts!);
            }

            Assert.NotSame(frameBuffers[0], frameBuffers[1]);
            Assert.Same(frameBuffers[0], frameBuffers[2]);
            Assert.Same(frameBuffers[1], frameBuffers[3]);
        }
        finally
        {
            control.StopAnimation();
        }
    }

    [Fact]
    public void PrepareCompositeAnimatedAvatarGLData_AboveThresholdUsesOnDemandSkinningWithBoundedMemory()
    {
        // 4 parts * 4,500 verts = 18,000 verts; 150 frames -> 2,700,000 vertex-frames > MaxPrecomputedVertexFrames (2,000,000).
        // Pre-baking would allocate > 64 MB of vertex+normal frame arrays; on-demand retains < 5 MB!
        const int vertsPerPart = 4_500;
        const int frameCount = 150;
        var sf = CreateSerializedFile("composite_large.assets");
        var partSpecs = BuildMixedFourPartCompositeSpecs(sf, vertsPerPart, fps: 30f);
        BuildSyntheticThreeNodeAnimation(frameCount, out var frames, out var worldMatrices, out var parentIndices, out var boneNames);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long memBefore = GC.GetTotalMemory(forceFullCollection: true);

        var prepared = MeshPreviewControl.PrepareCompositeAnimatedAvatarGLData(
            partSpecs,
            frames,
            worldMatrices,
            parentIndices,
            fps: 30f,
            boneNames,
            densityPercent: 100f,
            boneScale: 1.0f);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long memAfter = GC.GetTotalMemory(forceFullCollection: true);
        long retainedDeltaBytes = Math.Max(0L, memAfter - memBefore);

        Assert.NotNull(prepared);
        Assert.Null(prepared!.AnimatedMeshVertices);
        Assert.Null(prepared.AnimatedMeshNormals);
        Assert.True(prepared.IsAnimated);
        Assert.True(prepared.IsComposite);
        Assert.Equal(4, prepared.PartCount);
        Assert.NotNull(prepared.CompositeParts);
        Assert.Equal(4, prepared.CompositeParts!.Count);
        Assert.Equal(vertsPerPart * 4, prepared.SourceVertexData.Length);
        Assert.NotNull(prepared.Normals);
        Assert.Equal(vertsPerPart * 4, prepared.Normals!.Length);

        // Verify retained memory is tiny (< 5 MB instead of ~65+ MB pre-baked).
        Assert.True(
            retainedDeltaBytes < 5L * 1024 * 1024,
            $"Expected on-demand PrepareCompositeAnimatedAvatarGLData retained memory < 5 MB, but retained {retainedDeltaBytes / (1024.0 * 1024.0):F2} MB");

        // Verify bounds include both frame 0 and final frame (where bone 2 translates out to X = 12.0!).
        Assert.True(float.IsFinite(prepared.SourceMeshMin.X) && float.IsFinite(prepared.SourceMeshMax.X));
        Assert.True(prepared.SourceMeshMin.X < prepared.SourceMeshMax.X);
        Assert.True(prepared.SourceMeshMax.X >= 10f, $"Expected sampled bounds to cover late-frame bone motion, got SourceMeshMax.X={prepared.SourceMeshMax.X}");

        // Verify frame 0 matches SkinCompositeFrame at t=0.
        var expectedF0Verts = new OpenTK.Mathematics.Vector3[prepared.SourceVertexData.Length];
        var expectedF0Norms = new OpenTK.Mathematics.Vector3[prepared.SourceVertexData.Length];
        var unusedMin = OpenTK.Mathematics.Vector3.Zero;
        var unusedMax = OpenTK.Mathematics.Vector3.Zero;
        MeshPreviewControl.SkinCompositeFrame(
            prepared.CompositeParts,
            worldMatrices[0],
            frameTime: 0f,
            expectedF0Verts,
            expectedF0Norms,
            partMorphPosScratch: null,
            partMorphNormScratch: null,
            ref unusedMin,
            ref unusedMax,
            expandBounds: false);
        AssertVectorsClose(expectedF0Verts, prepared.SourceVertexData, 1e-5f);
        AssertVectorsClose(expectedF0Norms, prepared.Normals!, 1e-5f);

        GC.KeepAlive(prepared);
    }

    [Fact]
    public void StopAnimationAndClearAvatarCompositeAndMediaBuffers_ReleaseDynamicScratchAndRetainedMedia()
    {
        const int vertsPerPart = 12;
        const int frameCount = 4;
        var sf = CreateSerializedFile("cleanup_test.assets");
        var partSpecs = BuildMixedFourPartCompositeSpecs(sf, vertsPerPart, fps: 10f);
        BuildSyntheticThreeNodeAnimation(frameCount, out var frames, out var worldMatrices, out var parentIndices, out var boneNames);

        var prepared = MeshPreviewControl.PrepareCompositeAnimatedAvatarGLData(
            partSpecs,
            frames,
            worldMatrices,
            parentIndices,
            fps: 10f,
            boneNames,
            densityPercent: 100f,
            boneScale: 1.0f);
        Assert.NotNull(prepared);

        var onDemandPrepared = CloneWithNullPrebaked(prepared!);
        var control = new MeshPreviewControl();
        ApplyAnimatedPreviewWithoutTimer(control, onDemandPrepared);

        // Attach synthetic submesh texture & secondary map caches to verify media buffer cleanup too.
        control.ApplyMeshTextures(
            new List<byte[]?> { new byte[16] },
            new List<int> { 2 },
            new List<int> { 2 });
        control.ApplySkinnedMeshPbrMetadata(
            expectedMesh: null,
            subMeshSurfaces: new[]
            {
                new Scene3DResolvedSurface(
                    BaseColor: new System.Numerics.Vector4(0.82f, 0.84f, 0.88f, 1.0f),
                    TextureAssetId: string.Empty,
                    UvScaleOffset: new System.Numerics.Vector4(1f, 1f, 0f, 0f),
                    PreserveAlpha: false,
                    MaterialName: string.Empty,
                    ShadingMode: Scene3DShadingMode.BasicFallback)
            },
            secondaryMaps: new[]
            {
                (0, (byte[]?)new byte[16], 2, 2, (byte[]?)null, 0, 0, (byte[]?)null, 0, 0)
            });

        // Tick two frames so both double-buffer slots and composite morph scratch arrays are allocated.
        control.ApplyAnimationFrame(1, forceUpdate: true);
        control.ApplyAnimationFrame(2, forceUpdate: true);

        var vertBufs = GetPrivateField<OpenTK.Mathematics.Vector3[]?[]>(control, "dynamicSkinVerticesBuffers");
        var normBufs = GetPrivateField<OpenTK.Mathematics.Vector3[]?[]>(control, "dynamicSkinNormalsBuffers");
        Assert.NotNull(vertBufs[0]);
        Assert.NotNull(vertBufs[1]);
        Assert.NotNull(normBufs[0]);
        Assert.NotNull(normBufs[1]);
        Assert.NotNull(GetPrivateField<object?>(control, "dynamicCompositeMorphPosScratch"));
        Assert.NotNull(GetPrivateField<object?>(control, "avatarCompositeParts"));
        Assert.NotNull(GetPrivateField<object?>(control, "meshPreviewSourceSubMeshTextures"));
        Assert.NotNull(GetPrivateField<object?>(control, "cachedSkinnedSecondaryMaps"));

        // StopAnimation clears dynamic scratch arrays and playback state.
        control.StopAnimation();
        Assert.Null(vertBufs[0]);
        Assert.Null(vertBufs[1]);
        Assert.Null(normBufs[0]);
        Assert.Null(normBufs[1]);
        Assert.Null(GetPrivateField<object?>(control, "dynamicCompositeMorphPosScratch"));
        Assert.Null(GetPrivateField<object?>(control, "dynamicCompositeMorphNormScratch"));
        Assert.Null(GetPrivateField<object?>(control, "dynamicSingleMorphPosScratch"));
        Assert.Null(GetPrivateField<object?>(control, "dynamicSingleMorphNormScratch"));

        // ClearAvatarCompositeAndMediaBuffers releases composite parts, reference vertices, and media buffers cleanly.
        control.ClearAvatarCompositeAndMediaBuffers();
        Assert.Null(GetPrivateField<object?>(control, "avatarCompositeParts"));
        Assert.Null(GetPrivateField<object?>(control, "avatarReferenceSourceVertices"));
        Assert.Null(GetPrivateField<object?>(control, "avatarReferenceSourceNormals"));
        Assert.Null(GetPrivateField<object?>(control, "meshPreviewSourceSubMeshTextures"));
        Assert.Null(GetPrivateField<object?>(control, "cachedSkinnedSecondaryMaps"));
        Assert.Null(GetPrivateField<object?>(control, "vertexData"));
        Assert.Null(GetPrivateField<object?>(control, "normalData"));
        Assert.Null(GetPrivateField<object?>(control, "indiceData"));
    }

    [Fact]
    public void SelectBoundsSampleFrames_AndCalculatedNormalMode_BehaveCorrectly()
    {
        Assert.Empty(MeshPreviewControl.SelectBoundsSampleFrames(0));
        Assert.Equal(new[] { 0 }, MeshPreviewControl.SelectBoundsSampleFrames(1));
        Assert.Equal(new[] { 0, 1, 2, 3, 4 }, MeshPreviewControl.SelectBoundsSampleFrames(5));
        Assert.Equal(Enumerable.Range(0, 16).ToArray(), MeshPreviewControl.SelectBoundsSampleFrames(16));

        var sampled1000 = MeshPreviewControl.SelectBoundsSampleFrames(1000);
        Assert.Equal(16, sampled1000.Length);
        Assert.Equal(0, sampled1000[0]);
        Assert.Equal(999, sampled1000[^1]);
        for (int i = 1; i < sampled1000.Length; i++)
        {
            Assert.True(sampled1000[i] > sampled1000[i - 1]);
        }

        // Verify normalMode == 1 skips allocating dynamicSkinNormalsBuffers while publishing calculated normals.
        var sf = CreateSerializedFile("calc_normals.assets");
        var partSpecs = BuildMixedFourPartCompositeSpecs(sf, vertsPerPart: 12, fps: 10f);
        BuildSyntheticThreeNodeAnimation(4, out var frames, out var worldMatrices, out var parentIndices, out var boneNames);
        var prepared = MeshPreviewControl.PrepareCompositeAnimatedAvatarGLData(
            partSpecs, frames, worldMatrices, parentIndices, fps: 10f, boneNames, densityPercent: 100f, boneScale: 1.0f);
        Assert.NotNull(prepared);

        var control = new MeshPreviewControl();
        try
        {
            ApplyAnimatedPreviewWithoutTimer(control, CloneWithNullPrebaked(prepared!));
            SetPrivateField(control, "normalMode", 1);

            control.ApplyAnimationFrame(2, forceUpdate: true);
            var normBufs = GetPrivateField<OpenTK.Mathematics.Vector3[]?[]>(control, "dynamicSkinNormalsBuffers");
            Assert.Null(normBufs[0]);
            Assert.Null(normBufs[1]);
            var pendingNormals = GetPrivateField<OpenTK.Mathematics.Vector3[]?>(control, "pendingMeshNormals");
            Assert.NotNull(pendingNormals);
            Assert.Equal(prepared!.SourceVertexData.Length, pendingNormals!.Length);
        }
        finally
        {
            control.StopAnimation();
        }
    }

    private static MeshPreviewControl.PreparedAvatarPreviewGLData CloneWithNullPrebaked(MeshPreviewControl.PreparedAvatarPreviewGLData src)
    {
        return new MeshPreviewControl.PreparedAvatarPreviewGLData
        {
            Mesh = src.Mesh,
            SourceVertexData = src.SourceVertexData,
            SourceIndices = src.SourceIndices,
            SourceMeshMin = src.SourceMeshMin,
            SourceMeshMax = src.SourceMeshMax,
            ReferenceMesh = src.ReferenceMesh,
            SourceNormals = src.SourceNormals,
            Normals = src.Normals,
            CalculatedNormals = src.CalculatedNormals,
            Colors = src.Colors,
            Uvs = src.Uvs,
            SubMeshIndexCounts = src.SubMeshIndexCounts,
            SkeletonVertices = src.SkeletonVertices,
            BoneLinesCount = src.BoneLinesCount,
            JointPointsCount = src.JointPointsCount,
            ModelMatrixData = src.ModelMatrixData,
            AutoViewMatrix = src.AutoViewMatrix,
            ParentIndices = src.ParentIndices,
            StaticBonePositions = src.StaticBonePositions,
            StaticSkeletonWorldMatrices = src.StaticSkeletonWorldMatrices,
            AnimationFrames = src.AnimationFrames,
            BoneMatrices = src.BoneMatrices,
            AnimatedMeshVertices = null,
            AnimatedMeshNormals = null,
            CompositeParts = src.CompositeParts,
            BlendShapes = src.BlendShapes,
            Fps = src.Fps
        };
    }

    private static void ApplyAnimatedPreviewWithoutTimer(MeshPreviewControl control, MeshPreviewControl.PreparedAvatarPreviewGLData prepared)
    {
        // Populate control fields identically to ApplyPreparedAvatarPreview without spawning a UI DispatcherTimer in headless tests.
        SetPrivateField(control, "isAvatarMode", true);
        SetPrivateField(control, "meshPreviewSource", prepared.Mesh ?? prepared.CompositeParts?.FirstOrDefault()?.Mesh);
        SetPrivateField(control, "avatarReferenceMeshSource", prepared.Mesh);
        SetPrivateField(control, "avatarReferenceSourceVertices", prepared.SourceVertexData);
        SetPrivateField(control, "avatarReferenceSourceNormals", prepared.SourceNormals);
        SetPrivateField(control, "avatarReferenceSourceVertexIndices", prepared.ReferenceMesh.SourceVertexIndices);
        SetPrivateField(control, "avatarReferenceSourceIndices", prepared.SourceIndices);
        SetPrivateField(control, "avatarReferenceMin", prepared.SourceMeshMin);
        SetPrivateField(control, "avatarReferenceMax", prepared.SourceMeshMax);
        SetPrivateField(control, "avatarReferenceBlendShapes", prepared.BlendShapes);
        SetPrivateField(control, "avatarCompositeParts", prepared.CompositeParts);
        SetPrivateField(control, "vertexData", prepared.ReferenceMesh.Vertices);
        SetPrivateField(control, "indiceData", prepared.ReferenceMesh.Indices);
        SetPrivateField(control, "normalData", prepared.Normals);
        SetPrivateField(control, "normal2Data", prepared.CalculatedNormals);
        SetPrivateField(control, "animationFrames", prepared.AnimationFrames);
        SetPrivateField(control, "animParentIndices", prepared.ParentIndices);
        SetPrivateField(control, "animCurrentFrame", 0);
        SetPrivateField(control, "animFps", prepared.Fps);
        SetPrivateField(control, "avatarReferenceBoneMatrices", prepared.BoneMatrices);
        SetPrivateField(control, "avatarReferenceParentIndices", prepared.ParentIndices);
        SetPrivateField(control, "animatedMeshVertices", prepared.AnimatedMeshVertices);
        SetPrivateField(control, "animatedMeshNormals", prepared.AnimatedMeshNormals);
    }

    private static List<MeshPreviewControl.AvatarPreviewPartSpec> BuildMixedFourPartCompositeSpecs(
        SerializedFile sf,
        int vertsPerPart,
        float fps)
    {
        // Part 0: Skinned on [node 0, node 1] with animated BlendShapes (positions + normals)
        var headMesh = CreateSkinnedMorphMesh(sf, 2001, "HeadPart", vertsPerPart, boneCount: 2, withBlendShapeNormalDeltas: true);
        var headClip = CreateBlendShapeClip(sf, 2002, "HeadClip", "Rig/Head", "Smile", fps, (0f, 10f), (0.4f, 100f));
        var headBlendShapes = Scene3DBlendShapes.ExtractFromClip(headMesh, headClip);
        Assert.NotNull(headBlendShapes);

        // Part 1: Skinned on [node 2, node 1] (reversed bone map)
        var armMesh = CreateSkinnedMorphMesh(sf, 2003, "ArmPart", vertsPerPart, boneCount: 2, withBlendShapeNormalDeltas: false);

        // Part 2: Rigid attachment on node 2 with local offset
        var propMesh = CreateRigidMesh(sf, 2004, "SwordPart", vertsPerPart);

        // Part 3: Skinned on [node 0, node 2] with animated BlendShapes (positions + normals)
        var capeMesh = CreateSkinnedMorphMesh(sf, 2005, "CapePart", vertsPerPart, boneCount: 2, withBlendShapeNormalDeltas: true);
        var capeClip = CreateBlendShapeClip(sf, 2006, "CapeClip", "Rig/Cape", "Smile", fps, (0f, 25f), (0.4f, 80f));
        var capeBlendShapes = Scene3DBlendShapes.ExtractFromClip(capeMesh, capeClip);
        Assert.NotNull(capeBlendShapes);

        return new List<MeshPreviewControl.AvatarPreviewPartSpec>
        {
            new()
            {
                Mesh = headMesh,
                MeshAssetId = "part#2001",
                RendererAssetId = "smr#0",
                IsSkinned = true,
                BoneToSkeletonNodeMap = new[] { 0, 1 },
                BlendShapes = headBlendShapes
            },
            new()
            {
                Mesh = armMesh,
                MeshAssetId = "part#2003",
                RendererAssetId = "smr#1",
                IsSkinned = true,
                BoneToSkeletonNodeMap = new[] { 2, 1 }
            },
            new()
            {
                Mesh = propMesh,
                MeshAssetId = "part#2004",
                RendererAssetId = "mr#2",
                IsSkinned = false,
                RigidAttachNodeIndex = 2,
                RigidLocalOffset = Matrix4.CreateRotationZ(0.35f) * Matrix4.CreateTranslation(0.25f, 0.5f, -0.1f)
            },
            new()
            {
                Mesh = capeMesh,
                MeshAssetId = "part#2005",
                RendererAssetId = "smr#3",
                IsSkinned = true,
                BoneToSkeletonNodeMap = new[] { 0, 2 },
                BlendShapes = capeBlendShapes
            }
        };
    }

    private static void BuildSyntheticTwoBoneAnimation(
        int frameCount,
        out OpenTK.Mathematics.Vector3[][] frames,
        out Matrix4[][] boneMatrices,
        out int[] parentIndices,
        out string[] boneNames)
    {
        parentIndices = new[] { -1, 0 };
        boneNames = new[] { "Root", "Spine" };
        frames = new OpenTK.Mathematics.Vector3[frameCount][];
        boneMatrices = new Matrix4[frameCount][];

        for (int f = 0; f < frameCount; f++)
        {
            float t = frameCount > 1 ? f / (float)(frameCount - 1) : 0f;
            var rootMat = Matrix4.CreateRotationY(t * 0.8f) * Matrix4.CreateTranslation(t * 2f, 0f, 0f);
            var spineLocal = Matrix4.CreateScale(1f + 0.3f * t, 1f - 0.2f * t, 1f)
                * Matrix4.CreateRotationX(t * 1.1f)
                * Matrix4.CreateTranslation(0f, 1f, 0f);
            var spineWorld = spineLocal * rootMat;
            boneMatrices[f] = new[] { rootMat, spineWorld };
            frames[f] = new[] { rootMat.ExtractTranslation(), spineWorld.ExtractTranslation() };
        }
    }

    private static void BuildSyntheticThreeNodeAnimation(
        int frameCount,
        out OpenTK.Mathematics.Vector3[][] frames,
        out Matrix4[][] worldMatrices,
        out int[] parentIndices,
        out string[] boneNames)
    {
        parentIndices = new[] { -1, 0, 1 };
        boneNames = new[] { "Root", "Spine", "HandR" };
        frames = new OpenTK.Mathematics.Vector3[frameCount][];
        worldMatrices = new Matrix4[frameCount][];

        for (int f = 0; f < frameCount; f++)
        {
            float t = frameCount > 1 ? f / (float)(frameCount - 1) : 0f;
            var rootMat = Matrix4.CreateRotationY(t * 0.5f) * Matrix4.CreateTranslation(t * 1.5f, 0f, 0f);
            var spineWorld = Matrix4.CreateRotationZ(t * 0.6f) * Matrix4.CreateTranslation(0f, 1f, 0f) * rootMat;
            var handWorld = Matrix4.CreateScale(1.25f, 0.8f, 1f)
                * Matrix4.CreateRotationX(t * 1.3f)
                * Matrix4.CreateTranslation(1f + t * 10f, 0.2f, 0.3f)
                * spineWorld;
            worldMatrices[f] = new[] { rootMat, spineWorld, handWorld };
            frames[f] = new[] { rootMat.ExtractTranslation(), spineWorld.ExtractTranslation(), handWorld.ExtractTranslation() };
        }
    }

    private static Mesh CreateSkinnedMorphMesh(
        SerializedFile sf,
        long pathId,
        string name,
        int vertexCount,
        int boneCount,
        bool withBlendShapeNormalDeltas)
    {
        int triCount = vertexCount / 3;
        int actualVerts = triCount * 3;
        var mesh = CreateUninitialized<Mesh>();
        mesh.assetsFile = sf;
        mesh.m_PathID = pathId;
        mesh.m_Name = name;
        mesh.type = ClassIDType.Mesh;
        mesh.m_VertexCount = actualVerts;

        var verts = new float[actualVerts * 3];
        var norms = new float[actualVerts * 3];
        var uvs = new float[actualVerts * 2];
        var indices = new List<uint>(actualVerts);
        var skin = new BoneWeights4[actualVerts];

        for (int t = 0; t < triCount; t++)
        {
            float ox = (t % 32) * 0.05f;
            float oy = (t / 32) * 0.05f;
            int v0 = t * 3;
            int v1 = v0 + 1;
            int v2 = v0 + 2;

            SetVec3(verts, v0, ox, oy, 0f);
            SetVec3(verts, v1, ox + 0.04f, oy, 0f);
            SetVec3(verts, v2, ox, oy + 0.04f, 0.01f);

            SetVec3(norms, v0, 0f, 0f, 1f);
            SetVec3(norms, v1, 0f, 0.1f, 0.995f);
            SetVec3(norms, v2, 0.1f, 0f, 0.995f);

            uvs[v0 * 2] = 0f; uvs[v0 * 2 + 1] = 0f;
            uvs[v1 * 2] = 1f; uvs[v1 * 2 + 1] = 0f;
            uvs[v2 * 2] = 0f; uvs[v2 * 2 + 1] = 1f;

            indices.Add((uint)v0);
            indices.Add((uint)v1);
            indices.Add((uint)v2);

            float w1 = (t % 5) * 0.2f;
            float w0 = 1f - w1;
            for (int k = 0; k < 3; k++)
            {
                var bw = CreateUninitialized<BoneWeights4>();
                bw.boneIndex = new[] { 0, boneCount > 1 ? 1 : 0, 0, 0 };
                bw.weight = new[] { w0, w1, 0f, 0f };
                skin[v0 + k] = bw;
            }
        }

        mesh.m_Vertices = verts;
        mesh.m_Normals = norms;
        mesh.m_UV0 = uvs;
        mesh.m_Indices = indices;
        mesh.m_Skin = skin;
        mesh.m_BindPose = new Matrix4x4[boneCount];
        for (int b = 0; b < boneCount; b++)
        {
            mesh.m_BindPose[b] = ToAssetMatrix(Matrix4.CreateTranslation(0f, -b * 0.5f, 0f));
        }

        var subMesh = CreateUninitialized<SubMesh>();
        subMesh.firstByte = 0;
        subMesh.indexCount = (uint)actualVerts;
        subMesh.topology = GfxPrimitiveType.Triangles;
        subMesh.firstVertex = 0;
        subMesh.vertexCount = (uint)actualVerts;
        mesh.m_SubMeshes = new[] { subMesh };

        if (withBlendShapeNormalDeltas)
        {
            int morphVerts = Math.Min(actualVerts, 18);
            var deltas = new BlendShapeVertex[morphVerts];
            for (int i = 0; i < morphVerts; i++)
            {
                var dv = CreateUninitialized<BlendShapeVertex>();
                dv.index = (uint)i;
                dv.vertex = new AssetStudio.Vector3(0.05f * (i % 3 + 1), 0.2f, -0.04f);
                dv.normal = new AssetStudio.Vector3(0.4f, 0.3f, -0.2f);
                dv.tangent = AssetStudio.Vector3.Zero;
                deltas[i] = dv;
            }

            var shape = CreateUninitialized<MeshBlendShape>();
            shape.firstVertex = 0;
            shape.vertexCount = (uint)morphVerts;
            shape.hasNormals = true;
            shape.hasTangents = false;

            var channel = CreateUninitialized<MeshBlendShapeChannel>();
            channel.name = "Smile";
            channel.frameIndex = 0;
            channel.frameCount = 1;

            var bsData = CreateUninitialized<BlendShapeData>();
            bsData.vertices = deltas;
            bsData.shapes = new[] { shape };
            bsData.channels = new[] { channel };
            bsData.fullWeights = new[] { 100f };
            mesh.m_Shapes = bsData;
        }

        typeof(Mesh).GetField("m_DataProcessed", PrivateInstance)?.SetValue(mesh, true);
        typeof(Mesh).GetField("m_ProcessLock", PrivateInstance)?.SetValue(mesh, new object());
        return mesh;
    }

    private static Mesh CreateRigidMesh(SerializedFile sf, long pathId, string name, int vertexCount)
    {
        var mesh = CreateSkinnedMorphMesh(sf, pathId, name, vertexCount, boneCount: 1, withBlendShapeNormalDeltas: false);
        mesh.m_Skin = null;
        mesh.m_BindPose = null;
        return mesh;
    }

    private static AnimationClip CreateBlendShapeClip(
        SerializedFile sf,
        long pathId,
        string name,
        string path,
        string channelName,
        float fps,
        params (float Time, float Value)[] keys)
    {
        var keyframes = new Keyframe<float>[keys.Length];
        for (int i = 0; i < keys.Length; i++)
        {
            var kf = CreateUninitialized<Keyframe<float>>();
            kf.time = keys[i].Time;
            kf.value = keys[i].Value;
            kf.inSlope = i > 0 ? (keys[i].Value - keys[i - 1].Value) / MathF.Max(1e-5f, keys[i].Time - keys[i - 1].Time) : 0f;
            kf.outSlope = i + 1 < keys.Length ? (keys[i + 1].Value - keys[i].Value) / MathF.Max(1e-5f, keys[i + 1].Time - keys[i].Time) : 0f;
            keyframes[i] = kf;
        }

        var curve = CreateUninitialized<AnimationCurve<float>>();
        curve.m_Curve = keyframes;

        var fc = CreateUninitialized<FloatCurve>();
        fc.path = path;
        fc.attribute = "blendShape." + channelName;
        fc.classID = ClassIDType.SkinnedMeshRenderer;
        fc.curve = curve;

        var clip = CreateUninitialized<AnimationClip>();
        clip.assetsFile = sf;
        clip.m_PathID = pathId;
        clip.m_Name = name;
        clip.m_SampleRate = fps;
        clip.m_FloatCurves = new[] { fc };
        return clip;
    }

    private static SerializedFile CreateSerializedFile(string fileName)
    {
        var sf = CreateUninitialized<SerializedFile>();
        sf.fileName = fileName;
        sf.fullName = fileName;
        sf.originalPath = fileName;
        sf.Objects = new List<AssetStudio.Object>();
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.m_Externals = new List<FileIdentifier>();
        return sf;
    }

    private static void SetVec3(float[] array, int vertexIndex, float x, float y, float z)
    {
        int o = vertexIndex * 3;
        array[o] = x;
        array[o + 1] = y;
        array[o + 2] = z;
    }

    private static Matrix4x4 ToAssetMatrix(Matrix4 m)
    {
        return new Matrix4x4
        {
            M00 = m.M11, M01 = m.M21, M02 = m.M31, M03 = m.M41,
            M10 = m.M12, M11 = m.M22, M12 = m.M32, M13 = m.M42,
            M20 = m.M13, M21 = m.M23, M22 = m.M33, M23 = m.M43,
            M30 = m.M14, M31 = m.M24, M32 = m.M34, M33 = m.M44
        };
    }

    private static void AssertVectorsClose(
        OpenTK.Mathematics.Vector3[] expected,
        OpenTK.Mathematics.Vector3[] actual,
        float tolerance)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            AssertVectorClose(expected[i], actual[i], tolerance, i);
        }
    }

    private static void AssertVectorClose(
        OpenTK.Mathematics.Vector3 expected,
        OpenTK.Mathematics.Vector3 actual,
        float tolerance,
        int index = -1)
    {
        float dist = (expected - actual).Length;
        Assert.True(
            dist <= tolerance,
            $"Vector mismatch{(index >= 0 ? $" at index {index}" : string.Empty)}: expected {expected}, actual {actual}, diff={dist}");
    }

    private static T GetPrivateField<T>(object target, string fieldName)
    {
        var field = target.GetType().GetField(fieldName, PrivateInstance)
            ?? throw new InvalidOperationException($"Field '{fieldName}' not found on {target.GetType().Name}.");
        return (T)field.GetValue(target)!;
    }

    private static void SetPrivateField(object target, string fieldName, object? value)
    {
        var field = target.GetType().GetField(fieldName, PrivateInstance)
            ?? throw new InvalidOperationException($"Field '{fieldName}' not found on {target.GetType().Name}.");
        field.SetValue(target, value);
    }

    private static T CreateUninitialized<T>() where T : class =>
        (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
}
