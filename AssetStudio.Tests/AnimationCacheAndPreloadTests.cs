using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Modding;
using Xunit;
using OtkMatrix4 = OpenTK.Mathematics.Matrix4;
using OtkVector2 = OpenTK.Mathematics.Vector2;
using OtkVector3 = OpenTK.Mathematics.Vector3;
using OtkVector4 = OpenTK.Mathematics.Vector4;

namespace AssetStudio.Tests;

public sealed class AnimationCacheAndPreloadTests
{
    [Fact]
    public void ComputePreloadWindowPlan_EnforcesSingleItemAndCumulativeByteBudgets_WhileKeepingZeroByteSyntheticCompatibility()
    {
        const long MiB = 1024L * 1024L;
        var originalPath = Path.Combine(Path.GetTempPath(), "sharedassets0.assets");

        // 1. Small neighbors preload normally in distance order; oversized (>16 MiB) items are skipped;
        //    cumulative preload stops at 64 MiB.
        var items = new List<AssetItem>();
        var sizesMiB = new long[]
        {
            12, // 0 (dist 4)
            12, // 1 (dist 3)
            14, // 2 (dist 2)
            50, // 3 (dist 1 -> oversized > 16 MiB, skipped!)
            12, // 4 (dist 0 -> current, cumulative 12)
            14, // 5 (dist 1 -> cumulative 26)
            944, // 6 (dist 2 -> giant 944 MiB clip, skipped!)
            14, // 7 (dist 3 -> cumulative 40 -> after idx 2 at dist 2 => 26+14=40, then idx 1 at dist 3 => 52, then idx 7 at dist 3 => 66 > 64 -> STOP!)
            10, // 8 (dist 4)
            10  // 9 (dist 5)
        };

        for (var i = 0; i < sizesMiB.Length; i++)
        {
            var handle = new AssetHandle
            {
                SerializedFileName = "sharedassets0.assets",
                OriginalPath = originalPath,
                PathID = i + 1,
                Type = ClassIDType.AnimationClip,
                Name = $"Clip_{i}",
                ByteSize = sizesMiB[i] * MiB,
                Container = string.Empty,
                UniqueID = $"sharedassets0.assets#{i + 1}"
            };
            items.Add(new AssetItem(handle, i));
        }

        var preloaded = new HashSet<string>(StringComparer.Ordinal)
        {
            items[3].Handle!.UniqueID, // oversized item that must be evicted from preloaded set
            items[4].Handle!.UniqueID, // current small item kept
            items[9].Handle!.UniqueID  // far item outside cumulative byte budget
        };

        var (toLoad, toUnload) = ProjectLoadingService.ComputePreloadWindowPlan(
            items,
            items[4],
            preloaded,
            maxWindowSize: 50);

        // Distance walk from idx 4:
        // dist 0: idx 4 (12 MiB -> cum 12)
        // dist 1: idx 3 (50 MiB -> skipped), idx 5 (14 MiB -> cum 26)
        // dist 2: idx 2 (14 MiB -> cum 40), idx 6 (944 MiB -> skipped)
        // dist 3: idx 1 (12 MiB -> cum 52), idx 7 (14 MiB -> 52+14=66 > 64 -> stop!)
        Assert.Equal(new[] { items[4], items[5], items[2], items[1] }, toLoad);
        Assert.DoesNotContain(items[3], toLoad);
        Assert.DoesNotContain(items[6], toLoad);
        Assert.DoesNotContain(items[7], toLoad);

        long totalQueuedBytes = toLoad.Sum(x => x.Handle!.ByteSize);
        Assert.True(totalQueuedBytes <= ProjectLoadingService.DefaultMaxPreloadWindowBytes);
        Assert.All(toLoad, x => Assert.True(x.Handle!.ByteSize <= ProjectLoadingService.DefaultMaxSinglePreloadItemBytes));

        Assert.Contains(items[3].Handle!.UniqueID, toUnload);
        Assert.Contains(items[9].Handle!.UniqueID, toUnload);
        Assert.DoesNotContain(items[4].Handle!.UniqueID, toUnload);

        // 2. Synthetic items with ByteSize == 0 remain 100% backward-compatible.
        var syntheticItems = new List<AssetItem>();
        for (var i = 0; i < 8; i++)
        {
            var handle = new AssetHandle
            {
                SerializedFileName = "synthetic.assets",
                OriginalPath = originalPath,
                PathID = 100 + i,
                Type = ClassIDType.Texture2D,
                Name = $"Synthetic_{i}",
                ByteSize = 0,
                Container = string.Empty,
                UniqueID = $"synthetic.assets#{100 + i}"
            };
            syntheticItems.Add(new AssetItem(handle, i));
        }

        var (syntheticLoad, _) = ProjectLoadingService.ComputePreloadWindowPlan(
            syntheticItems,
            syntheticItems[3],
            new HashSet<string>(StringComparer.Ordinal),
            maxWindowSize: 6);

        Assert.Equal(6, syntheticLoad.Count);
        Assert.Equal(syntheticItems[3], syntheticLoad[0]);
    }

    [Fact]
    public void EstimatePreparedAnimationOutcomeBytes_AccountsForAnimatedBuffersCompositePartsAndAttachedClip()
    {
        var mesh = CreateSyntheticMesh(vertexCount: 1_000, includeBlendShapeVertices: 500);
        var blendShapes = Scene3DBlendShapes.Create(mesh);
        Assert.NotNull(blendShapes);

        var frames = new OtkVector3[10][];
        var boneMats = new OtkMatrix4[10][];
        var animVerts = new OtkVector3[10][];
        var animNorms = new OtkVector3[10][];
        for (var f = 0; f < 10; f++)
        {
            frames[f] = new OtkVector3[50];          // 50 * 12 = 600 B / frame -> 6,000 B
            boneMats[f] = new OtkMatrix4[50];        // 50 * 64 = 3,200 B / frame -> 32,000 B
            animVerts[f] = new OtkVector3[2_000];    // 2,000 * 12 = 24,000 B / frame -> 240,000 B
            animNorms[f] = new OtkVector3[2_000];    // 2,000 * 12 = 24,000 B / frame -> 240,000 B
        }

        var partRefMesh = new PreviewMeshGeometry(
            new OtkVector3[1_000],
            new int[3_000],
            new int[1_000]);

        var compositePart = new MeshPreviewControl.PreparedAvatarPartRuntime
        {
            Mesh = mesh,
            IsSkinned = true,
            SourceVertices = new OtkVector3[1_000], // 12,000 B
            SourceNormals = new OtkVector3[1_000],  // 12,000 B
            SourceIndices = mesh.m_Indices,
            SourceMin = OtkVector3.Zero,
            SourceMax = OtkVector3.One,
            ReferenceMesh = partRefMesh,
            BlendShapes = blendShapes,              // 500 * 40 = 20,000 B + channel overhead
            VertexCount = 1_000,
            IndexCount = 3_000
        };

        var glData = new MeshPreviewControl.PreparedAvatarPreviewGLData
        {
            Mesh = mesh,
            SourceVertexData = new OtkVector3[2_000],
            SourceIndices = new List<uint>(),
            SourceMeshMin = OtkVector3.Zero,
            SourceMeshMax = OtkVector3.One,
            ReferenceMesh = new PreviewMeshGeometry(animVerts[0], new int[3_000], new int[2_000]),
            SourceNormals = new OtkVector3[2_000],
            CalculatedNormals = new OtkVector3[2_000],
            Colors = new OtkVector4[2_000],
            Uvs = new OtkVector2[2_000],
            SkeletonVertices = new OtkVector3[100],
            BoneLinesCount = 50,
            JointPointsCount = 50,
            ModelMatrixData = OtkMatrix4.Identity,
            AutoViewMatrix = OtkMatrix4.Identity,
            ParentIndices = new int[50],
            AnimationFrames = frames,
            BoneMatrices = boneMats,
            AnimatedMeshVertices = animVerts,
            AnimatedMeshNormals = animNorms,
            CompositeParts = new[] { compositePart }
        };

        var giantClip = CreateSyntheticAnimationClip(streamedUints: 500_000); // 2,000,000 B
        var candidate = new PreviewCandidateItem
        {
            AnimationClip = giantClip,
            Mesh = mesh,
            MeshId = "mesh#1",
            Label = "Hero"
        };

        var outcomeWithClip = new MainWindow.PreparedAnimationClipPreviewOutcome
        {
            ClipName = "GiantClip",
            Candidates = new[] { candidate },
            SelectedCandidate = candidate,
            Mesh = mesh,
            GlData = glData,
            FrameCount = 10
        };

        var outcomeWithoutClip = outcomeWithClip.WithoutClipReferences();
        long bytesWithoutClip = MainWindow.EstimatePreparedAnimationOutcomeBytes(outcomeWithoutClip);
        long bytesWithClip = MainWindow.EstimatePreparedAnimationOutcomeBytes(outcomeWithClip);

        // Must reflect AnimatedMeshVertices (240k) + AnimatedMeshNormals (240k) + BoneMatrices (32k) + CompositeParts + source buffers (> 600 KB)
        Assert.True(bytesWithoutClip > 600_000L, $"Expected > 600,000 B without clip, got {bytesWithoutClip:N0} B.");
        // With giant clip still attached, must include the 2,000,000 B clip payload.
        Assert.True(bytesWithClip - bytesWithoutClip >= 2_000_000L, $"Expected clip delta >= 2,000,000 B, got {bytesWithClip - bytesWithoutClip:N0} B.");

        // Detaching clip preserves metadata and re-binding restores AnimationClip cleanly.
        Assert.Null(outcomeWithoutClip.SelectedCandidate!.AnimationClip);
        Assert.Null(outcomeWithoutClip.Candidates![0].AnimationClip);
        Assert.Same(outcomeWithoutClip.Candidates[0], outcomeWithoutClip.SelectedCandidate);
        Assert.Equal("mesh#1", outcomeWithoutClip.SelectedCandidate.MeshId);
        Assert.Equal("Hero", outcomeWithoutClip.SelectedCandidate.Label);

        var rebound = outcomeWithoutClip.WithClipReference(giantClip);
        Assert.Same(giantClip, rebound.SelectedCandidate!.AnimationClip);
        Assert.Same(giantClip, rebound.Candidates![0].AnimationClip);
        Assert.Same(rebound.Candidates[0], rebound.SelectedCandidate);
    }

    [Fact]
    public void PreparedCompositePreviewCache_EnforcesByteBudgetAndDetachesAnimationClipReferences()
    {
        const long MiB = 1024L * 1024L;
        var cache = new MainWindow.PreparedCompositePreviewCache(
            maxEntries: MainWindow.MaxPreparedCompositePreviewEntries,
            maxEstimatedBytes: MainWindow.MaxPreparedCompositePreviewBytes);

        var clipA = CreateSyntheticAnimationClip(streamedUints: 1_000);
        var clipB = CreateSyntheticAnimationClip(streamedUints: 1_000);

        // Build an outcome of ~80 MiB (fits alone under 128 MiB, but TWO 80 MiB outcomes exceed 128 MiB).
        var outcome80A = CreateAnimatedOutcomeWithVertexBytes(targetVertexBufferBytes: 80L * MiB, clip: clipA, label: "A");
        var outcome80B = CreateAnimatedOutcomeWithVertexBytes(targetVertexBufferBytes: 80L * MiB, clip: clipB, label: "B");
        // Build an oversized outcome of ~150 MiB (> 128 MiB budget -> MUST NOT be pinned!).
        var outcome150 = CreateAnimatedOutcomeWithVertexBytes(targetVertexBufferBytes: 150L * MiB, clip: clipA, label: "Giant");

        Assert.True(cache.TryRemember("keyA", outcome80A));
        Assert.Equal(1, cache.Count);
        Assert.True(cache.CurrentEstimatedBytes <= MainWindow.MaxPreparedCompositePreviewBytes);

        // Cached copy must NOT strongly pin AnimationClip.
        Assert.True(cache.TryGet("keyA", out var cachedA));
        Assert.NotNull(cachedA);
        Assert.Null(cachedA!.SelectedCandidate?.AnimationClip);
        Assert.Null(cachedA.Candidates?[0].AnimationClip);

        // Adding a second 80 MiB outcome must evict keyA so total stays <= 128 MiB (never pins 160 MiB!).
        Assert.True(cache.TryRemember("keyB", outcome80B));
        Assert.Equal(1, cache.Count);
        Assert.False(cache.TryGet("keyA", out _));
        Assert.True(cache.TryGet("keyB", out _));
        Assert.True(cache.CurrentEstimatedBytes <= MainWindow.MaxPreparedCompositePreviewBytes);

        // Oversized outcome (> 128 MiB) must NOT be pinned, and must NOT wipe existing valid cache entry keyB.
        Assert.False(cache.TryRemember("keyGiant", outcome150));
        Assert.False(cache.TryGet("keyGiant", out _));
        Assert.Equal(1, cache.Count);
        Assert.True(cache.TryGet("keyB", out _));
    }

    [Fact]
    public void AnimationRigPreviewCache_EnforcesByteBudgetAndRejectsOversizedSingleRig()
    {
        // Each rig with 2,000 vertices + 16 bones is roughly ~280 KB (Mesh processed buffers + SourceVertexData + skeleton).
        var (avatar1, mesh1) = CreateSyntheticAvatarAndSkinnedMesh(boneCount: 16, vertexCount: 2_000, pathIdBase: 100);
        var (avatar2, mesh2) = CreateSyntheticAvatarAndSkinnedMesh(boneCount: 16, vertexCount: 2_000, pathIdBase: 200);
        var (avatarBig, meshBig) = CreateSyntheticAvatarAndSkinnedMesh(boneCount: 16, vertexCount: 12_000, pathIdBase: 300);

        var probeRig = PreparedAnimationRigData.TryBuild("probe", avatar1, mesh1);
        Assert.NotNull(probeRig);
        long singleRigBytes = probeRig!.EstimateRetainedBytes();
        Assert.True(singleRigBytes > 100_000L);

        // Budget allows 1 rig (~1.4x singleRigBytes) but NOT 2 rigs simultaneously, and rejects avatarBig.
        long budget = (long)(singleRigBytes * 1.4);
        var cache = new AnimationRigPreviewCache(maxRigEntries: 16, maxClipEntries: 64, maxEstimatedBytes: budget);

        var rig1 = cache.GetOrAddRig("rig1", () => PreparedAnimationRigData.TryBuild("rig1", avatar1, mesh1), out var fromCache1);
        Assert.NotNull(rig1);
        Assert.False(fromCache1);
        Assert.Equal(1, cache.RigCount);
        Assert.True(cache.CurrentEstimatedBytes <= budget);

        // Adding rig2 must evict rig1 because 2 rigs exceed the byte budget even though maxRigEntries == 16.
        var rig2 = cache.GetOrAddRig("rig2", () => PreparedAnimationRigData.TryBuild("rig2", avatar2, mesh2), out var fromCache2);
        Assert.NotNull(rig2);
        Assert.False(fromCache2);
        Assert.Equal(1, cache.RigCount);
        Assert.False(cache.TryGetRig("rig1", out _));
        Assert.True(cache.TryGetRig("rig2", out _));
        Assert.True(cache.CurrentEstimatedBytes <= budget);

        // Oversized single rig is still returned live for rendering, but NOT pinned in cache.
        var bigRig = cache.GetOrAddRig("rigBig", () => PreparedAnimationRigData.TryBuild("rigBig", avatarBig, meshBig), out var fromCacheBig);
        Assert.NotNull(bigRig);
        Assert.False(fromCacheBig);
        Assert.False(cache.TryGetRig("rigBig", out _));
        Assert.Equal(1, cache.RigCount);
        Assert.True(cache.TryGetRig("rig2", out _));
    }

    [Fact]
    public void CompositePartPreProcessingSkipAndMetrics_MatchFullDensitySimplifierParity()
    {
        // Never skip the first part even if huge; skip subsequent parts that would exceed MaxCompositeAvatarVertices at 100% density.
        Assert.False(MainWindow.ShouldSkipCompositePartBeforeProcessing(
            includedPartCount: 0,
            accumulatedVertices: 0,
            declaredVertexCount: MeshPreviewControl.MaxCompositeAvatarVertices + 10_000,
            enforceFullDensityBudget: true));

        Assert.True(MainWindow.ShouldSkipCompositePartBeforeProcessing(
            includedPartCount: 1,
            accumulatedVertices: 495_000,
            declaredVertexCount: 8_000,
            enforceFullDensityBudget: true));

        Assert.False(MainWindow.ShouldSkipCompositePartBeforeProcessing(
            includedPartCount: 1,
            accumulatedVertices: 495_000,
            declaredVertexCount: 5_000,
            enforceFullDensityBudget: true));

        // At reduced density (<100%), do not pre-skip so BuildCompositePartRuntimes can fit simplified parts.
        Assert.False(MainWindow.ShouldSkipCompositePartBeforeProcessing(
            includedPartCount: 1,
            accumulatedVertices: 495_000,
            declaredVertexCount: 8_000,
            enforceFullDensityBudget: false));

        // Verify CountCompactedFullDensityMeshMetrics matches PreviewMeshSimplifier.Build(..., 100f)
        // when a mesh contains both unreferenced vertices and a degenerate zero-area triangle.
        var mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
        mesh.m_VertexCount = 6;
        mesh.m_Vertices = new float[]
        {
            0f, 0f, 0f,   // 0 (used by valid tri)
            1f, 0f, 0f,   // 1 (used by valid tri)
            0f, 1f, 0f,   // 2 (used by valid tri)
            2f, 2f, 2f,   // 3 (used only by degenerate tri -> excluded)
            2f, 2f, 2f,   // 4 (used only by degenerate tri -> excluded)
            9f, 9f, 9f    // 5 (unreferenced -> excluded)
        };
        mesh.m_Indices = new List<uint> { 0, 1, 2, 3, 4, 4 };

        MainWindow.CountCompactedFullDensityMeshMetrics(mesh, out var usedVertices, out var validIndices);

        var sourceVerts = new OtkVector3[6];
        for (var i = 0; i < 6; i++)
        {
            sourceVerts[i] = new OtkVector3(mesh.m_Vertices[i * 3], mesh.m_Vertices[i * 3 + 1], mesh.m_Vertices[i * 3 + 2]);
        }

        var simplified = PreviewMeshSimplifier.Build(
            sourceVerts,
            mesh.m_Indices,
            OtkVector3.Zero,
            new OtkVector3(9f, 9f, 9f),
            PreviewMeshSimplifier.MaxDensityPercent);

        Assert.Equal(simplified.Vertices.Length, usedVertices);
        Assert.Equal(simplified.Indices.Length, validIndices);
        Assert.Equal(3, usedVertices);
        Assert.Equal(3, validIndices);
    }

    [Fact]
    public void AssetLruCache_GiantSingleItem_PreservedDuringRecordAccessAndEvictedWhenUnprotectedOrBudgetEnforced()
    {
        var sf = CreateSyntheticSerializedFile("giant_clip.assets", "giant_clip.assets");
        var cache = new AssetsManager.AssetLruCache(capacity: 16, maxByteBudget: 1024 * 1024); // 1 MiB budget

        var giantClip = CreateSyntheticAnimationClip(streamedUints: 1_000_000); // 4,000,000 B (> 1 MiB budget)
        giantClip.assetsFile = sf;
        giantClip.m_PathID = 9001;
        giantClip.type = ClassIDType.AnimationClip;
        sf.AddObject(giantClip);

        var giantHandle = new AssetHandle
        {
            SerializedFileName = sf.fileName,
            OriginalPath = sf.originalPath,
            PathID = giantClip.m_PathID,
            ByteSize = 4_000_000L,
            Type = ClassIDType.AnimationClip,
            SourceFile = sf,
            RealObject = giantClip
        };
        giantHandle.UniqueID = AssetHandle.BuildUniqueID(sf, giantClip.m_PathID);

        // 1. RecordAccess keeps at least 1 entry so a giant clip is never evicted mid-load.
        cache.RecordAccess(giantHandle);
        Assert.Equal(1, cache.Count);
        Assert.Same(giantClip, giantHandle.RealObject);
        Assert.Equal(4_000_000L, cache.EstimatedBytes);

        // 2. EvictOversizedEntriesExcept protects the active giant clip while it is still selected.
        Assert.Equal(0, cache.EvictOversizedEntriesExcept(giantHandle.UniqueID));
        Assert.Equal(1, cache.Count);
        Assert.Same(giantClip, giantHandle.RealObject);

        // 3. EvictOversizedEntriesExcept respects SuspendEviction().
        using (cache.SuspendEviction())
        {
            Assert.Equal(0, cache.EvictOversizedEntriesExcept("other_asset#1"));
            Assert.Equal(1, cache.Count);
            Assert.Same(giantClip, giantHandle.RealObject);
        }
        // Disposing SuspendEviction enforces budget (keepAtLeastOne: false) -> evicts giant clip.
        Assert.Equal(0, cache.Count);
        Assert.Equal(0L, cache.EstimatedBytes);
        Assert.Null(giantHandle.RealObject);
        Assert.False(sf.TryGetObject(giantClip.m_PathID, out _));

        // 4. Re-load giant clip and verify EvictToBudget(keepAtLeastOne: false) evicts single oversized entry.
        giantHandle.RealObject = giantClip;
        sf.AddObject(giantClip);
        cache.RecordAccess(giantHandle);
        Assert.Equal(1, cache.Count);

        cache.EvictToBudget(keepAtLeastOne: false);
        Assert.Equal(0, cache.Count);
        Assert.Equal(0L, cache.EstimatedBytes);
        Assert.Null(giantHandle.RealObject);
        Assert.False(sf.TryGetObject(giantClip.m_PathID, out _));

        // 5. Re-load giant clip and verify switching protectedUniqueId to a different asset evicts the stranded giant clip.
        giantHandle.RealObject = giantClip;
        sf.AddObject(giantClip);
        cache.RecordAccess(giantHandle);
        Assert.Equal(1, cache.Count);

        Assert.Equal(1, cache.EvictOversizedEntriesExcept("small_texture#42"));
        Assert.Equal(0, cache.Count);
        Assert.Equal(0L, cache.EstimatedBytes);
        Assert.Null(giantHandle.RealObject);
        Assert.False(sf.TryGetObject(giantClip.m_PathID, out _));
    }

    private static MainWindow.PreparedAnimationClipPreviewOutcome CreateAnimatedOutcomeWithVertexBytes(
        long targetVertexBufferBytes,
        AnimationClip clip,
        string label)
    {
        const int frameCount = 10;
        int vertsPerFrame = (int)Math.Max(1, targetVertexBufferBytes / (frameCount * 12L));
        var animVerts = new OtkVector3[frameCount][];
        for (var f = 0; f < frameCount; f++)
        {
            animVerts[f] = new OtkVector3[vertsPerFrame];
        }

        var glData = new MeshPreviewControl.PreparedAvatarPreviewGLData
        {
            SourceVertexData = Array.Empty<OtkVector3>(),
            SourceIndices = new List<uint>(),
            SourceMeshMin = OtkVector3.Zero,
            SourceMeshMax = OtkVector3.One,
            ReferenceMesh = new PreviewMeshGeometry(Array.Empty<OtkVector3>(), Array.Empty<int>(), Array.Empty<int>()),
            SkeletonVertices = Array.Empty<OtkVector3>(),
            BoneLinesCount = 0,
            JointPointsCount = 0,
            ModelMatrixData = OtkMatrix4.Identity,
            AutoViewMatrix = OtkMatrix4.Identity,
            ParentIndices = Array.Empty<int>(),
            AnimatedMeshVertices = animVerts
        };

        var candidate = new PreviewCandidateItem
        {
            AnimationClip = clip,
            MeshId = $"mesh#{label}",
            Label = label
        };

        return new MainWindow.PreparedAnimationClipPreviewOutcome
        {
            ClipName = label,
            Candidates = new[] { candidate },
            SelectedCandidate = candidate,
            GlData = glData,
            FrameCount = frameCount
        };
    }

    private static AnimationClip CreateSyntheticAnimationClip(int streamedUints)
    {
        var streamedClip = (StreamedClip)RuntimeHelpers.GetUninitializedObject(typeof(StreamedClip));
        streamedClip.data = new uint[streamedUints];
        var innerClip = (Clip)RuntimeHelpers.GetUninitializedObject(typeof(Clip));
        innerClip.m_StreamedClip = streamedClip;
        var muscleClip = (ClipMuscleConstant)RuntimeHelpers.GetUninitializedObject(typeof(ClipMuscleConstant));
        muscleClip.m_Clip = innerClip;

        var clip = (AnimationClip)RuntimeHelpers.GetUninitializedObject(typeof(AnimationClip));
        clip.m_Name = "SyntheticClip";
        clip.m_MuscleClip = muscleClip;
        return clip;
    }

    private static Mesh CreateSyntheticMesh(int vertexCount, int includeBlendShapeVertices = 0)
    {
        var mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
        typeof(Mesh)
            .GetField("m_ProcessLock", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.SetValue(mesh, new object());
        typeof(Mesh)
            .GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            ?.SetValue(mesh, true);
        mesh.m_Name = "SyntheticMesh";
        mesh.m_VertexCount = vertexCount;
        mesh.m_Vertices = new float[vertexCount * 3];
        mesh.m_Indices = new List<uint>(vertexCount);
        for (uint v = 0; v + 2 < (uint)vertexCount; v += 3)
        {
            mesh.m_Indices.Add(v);
            mesh.m_Indices.Add(v + 1);
            mesh.m_Indices.Add(v + 2);
        }

        if (includeBlendShapeVertices > 0)
        {
            var shapes = (BlendShapeData)RuntimeHelpers.GetUninitializedObject(typeof(BlendShapeData));
            shapes.vertices = new BlendShapeVertex[includeBlendShapeVertices];
            for (var i = 0; i < includeBlendShapeVertices; i++)
            {
                var bv = (BlendShapeVertex)RuntimeHelpers.GetUninitializedObject(typeof(BlendShapeVertex));
                bv.index = (uint)(i % Math.Max(1, vertexCount));
                bv.vertex = new Vector3(0.01f, 0f, 0f);
                shapes.vertices[i] = bv;
            }

            var shape = (MeshBlendShape)RuntimeHelpers.GetUninitializedObject(typeof(MeshBlendShape));
            shape.firstVertex = 0;
            shape.vertexCount = (uint)includeBlendShapeVertices;

            var channel = (MeshBlendShapeChannel)RuntimeHelpers.GetUninitializedObject(typeof(MeshBlendShapeChannel));
            channel.name = "Smile";
            channel.nameHash = 12345u;
            channel.frameIndex = 0;
            channel.frameCount = 1;

            shapes.shapes = new[] { shape };
            shapes.channels = new[] { channel };
            shapes.fullWeights = new[] { 100f };
            mesh.m_Shapes = shapes;
        }

        return mesh;
    }

    private static (Avatar Avatar, Mesh Mesh) CreateSyntheticAvatarAndSkinnedMesh(int boneCount, int vertexCount, long pathIdBase)
    {
        var avatar = (Avatar)RuntimeHelpers.GetUninitializedObject(typeof(Avatar));
        avatar.m_Name = $"Avatar_{pathIdBase}";
        avatar.m_PathID = pathIdBase;

        var nodes = new Node[boneCount];
        var ids = new uint[boneCount];
        var poseX = new XForm[boneCount];
        var tos = new KeyValuePair<uint, string>[boneCount];
        for (var i = 0; i < boneCount; i++)
        {
            var node = (Node)RuntimeHelpers.GetUninitializedObject(typeof(Node));
            node.m_ParentId = i - 1;
            node.m_AxesId = -1;
            nodes[i] = node;

            var path = i == 0 ? "Root" : $"Root/Bone_{i}";
            uint hash = SemanticGraphService.ComputeUnityBonePathHash(path);
            ids[i] = hash;
            tos[i] = new KeyValuePair<uint, string>(hash, path);

            var xf = (XForm)RuntimeHelpers.GetUninitializedObject(typeof(XForm));
            xf.t = new Vector3(0f, i * 0.1f, 0f);
            xf.q = new Quaternion(0f, 0f, 0f, 1f);
            xf.s = new Vector3(1f, 1f, 1f);
            poseX[i] = xf;
        }

        var skeleton = (Skeleton)RuntimeHelpers.GetUninitializedObject(typeof(Skeleton));
        skeleton.m_Node = nodes;
        skeleton.m_ID = ids;
        skeleton.m_AxesArray = Array.Empty<Axes>();

        var skeletonPose = (SkeletonPose)RuntimeHelpers.GetUninitializedObject(typeof(SkeletonPose));
        skeletonPose.m_X = poseX;

        var avatarConstant = (AvatarConstant)RuntimeHelpers.GetUninitializedObject(typeof(AvatarConstant));
        avatarConstant.m_AvatarSkeleton = skeleton;
        avatarConstant.m_AvatarSkeletonPose = skeletonPose;
        avatarConstant.m_DefaultPose = skeletonPose;

        avatar.m_Avatar = avatarConstant;
        avatar.m_TOS = tos;

        var mesh = CreateSyntheticMesh(vertexCount);
        mesh.m_Name = $"SkinnedMesh_{pathIdBase}";
        mesh.m_PathID = pathIdBase + 1;
        mesh.m_BoneNameHashes = ids.ToArray();
        mesh.m_BindPose = new Matrix4x4[boneCount];
        for (var i = 0; i < boneCount; i++)
        {
            mesh.m_BindPose[i] = new Matrix4x4(new float[]
            {
                1f, 0f, 0f, 0f,
                0f, 1f, 0f, -i * 0.1f,
                0f, 0f, 1f, 0f,
                0f, 0f, 0f, 1f
            });
        }

        mesh.m_Skin = new BoneWeights4[vertexCount];
        for (var v = 0; v < vertexCount; v++)
        {
            var bw = (BoneWeights4)RuntimeHelpers.GetUninitializedObject(typeof(BoneWeights4));
            bw.boneIndex = new[] { v % boneCount, 0, 0, 0 };
            bw.weight = new[] { 1f, 0f, 0f, 0f };
            mesh.m_Skin[v] = bw;
        }

        return (avatar, mesh);
    }

    private static SerializedFile CreateSyntheticSerializedFile(string fileName, string originalPath)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.fileName = fileName;
        sf.originalPath = originalPath;
        sf.fullName = originalPath;
        sf.Objects = new List<Object>();
        sf.ObjectsDic = new Dictionary<long, Object>();
        sf.m_Objects = new List<ObjectInfo>();
        sf.m_Types = new List<SerializedType>();
        sf.m_Externals = new List<FileIdentifier>();
        var lockField = typeof(SerializedFile).GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(lockField);
        lockField!.SetValue(sf, new object());
        return sf;
    }
}
