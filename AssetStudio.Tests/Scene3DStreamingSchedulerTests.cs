#nullable enable
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.ViewModels;
using Avalonia;
using Avalonia.Threading;
using Xunit;
using NMatrix = System.Numerics.Matrix4x4;
using NVector3 = System.Numerics.Vector3;

namespace AssetStudio.Tests;

public sealed class Scene3DStreamingSchedulerTests
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    private static Scene3DPreviewSnapshot CreateMixedActiveSnapshot(
        int inactivePrefixCount,
        int activeCount,
        int inactiveSuffixCount)
    {
        int total = inactivePrefixCount + activeCount + inactiveSuffixCount;
        var uniqueMeshes = new List<Scene3DUniqueMesh>(total);
        var items = new List<Scene3DRenderItem>(total);

        for (int i = 0; i < total; i++)
        {
            bool isActive = i >= inactivePrefixCount && i < inactivePrefixCount + activeCount;
            uniqueMeshes.Add(new Scene3DUniqueMesh
            {
                MeshIndex = i,
                MeshPathId = 1000 + i,
                MeshSourceFileName = "sharedassets0.assets",
                LocalMin = new NVector3(-1f, -1f, -1f),
                LocalMax = new NVector3(1f, 1f, 1f)
            });
            items.Add(new Scene3DRenderItem
            {
                Index = i,
                MeshIndex = i,
                Name = isActive ? $"ActiveObj_{i}" : $"InactiveObj_{i}",
                SourceFileName = "level0",
                MaterialSourceFileName = "sharedassets0.assets",
                MaterialPathId = 2000 + (i % 10),
                GameObjectPathId = 3000 + i,
                IsActive = isActive,
                WorldMatrix = NMatrix.Identity,
                WorldMin = new NVector3(-1f, -1f, -1f),
                WorldMax = new NVector3(1f, 1f, 1f)
            });
        }

        return new Scene3DPreviewSnapshot
        {
            SceneTitle = "SchedulerOrderTestScene",
            UniqueMeshes = uniqueMeshes,
            Items = items
        };
    }

    [Fact]
    public void RapidCameraAndShaderChanges_ResolveDepthTiesAndUrgentWavesDeterministically()
    {
        var scene = CreateMixedActiveSnapshot(0, 16, 0);
        var order = Scene3DShaderWavePlanner.BuildPreparationOrder(scene, []);
        for (int step = 0; step < 32; step++)
        {
            var first = new Scene3DShaderViewItem(scene.Items[5], NMatrix.Identity, ViewDepth: 2f);
            var second = new Scene3DShaderViewItem(scene.Items[3], NMatrix.Identity, ViewDepth: 2f);
            Scene3DShaderViewItem[] visible = step % 2 == 0 ? [first, second] : [second, first];
            var urgent = step % 2 == 0 ? new HashSet<int> { 7, 2, 8 } : new HashSet<int> { 8, 7, 2 };
            var wave = Scene3DShaderWavePlanner.SelectPrepWave(
                scene, order, visible, 0, false, false, [100], [], [],
                new Dictionary<int, Scene3DShaderMeshTier>(), urgent,
                static item => (true, item.Index + 1000, false, false, false),
                static _ => null, 0, uses2DRenderer: step % 2 == 0,
                materialWaveLimit: 4, meshWaveLimit: 8);
            Assert.Equal(new[] { 2, 7, 8 }, wave.WaveMeshes.Take(3).Select(mesh => mesh.MeshIndex));
            Assert.Equal(new[] { 3, 5 }, wave.WaveMaterials.Take(2).Select(material => material.Item.Index));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeferredGlSync_CancelBeforeExecutionAndIgnoreLateCompletion(bool meshes)
    {
        var state = new SceneStreamState();
        var slot = meshes ? state.MeshSync : state.TextureSync;
        var scene = CreateMixedActiveSnapshot(0, 1, 0);
        var results = new List<bool>();
        var first = slot.Begin(scene, results.Add);
        state.CancelPendingPreview();
        Assert.True(first.Token.IsCancellationRequested);
        Assert.Equal(new[] { false }, results);
        var next = slot.Begin(scene, results.Add);
        var last = slot.Begin(scene, results.Add);
        Assert.True(next.Token.IsCancellationRequested);
        slot.Complete(first, true);
        slot.Complete(next, false);
        Assert.Equal(new[] { false }, results);
        slot.Complete(last, true);
        state.CancelPendingPreview();
        Assert.Equal(new[] { false, true }, results);
    }

    [Fact]
    public void UrgentWaves_ReuseSortedSnapshotAndRespectCancellationAndBudget()
    {
        using var state = new Scene3DShaderViewSessionState();
        var scene = CreateMixedActiveSnapshot(0, 1024, 0);
        for (int i = scene.UniqueMeshes.Count - 1; i >= 0; i--) state.UrgentFullMeshUpgrades.Add(i);
        var frozen = state.UrgentFullMeshUpgrades.ToImmutable();
        Assert.Same(frozen, state.UrgentFullMeshUpgrades.ToImmutable());
        state.UrgentFullMeshUpgrades.Remove(0);
        Assert.Contains(0, frozen);
        Scene3DShaderWaveSelectionResult Select(CancellationToken token) => Scene3DShaderWavePlanner.SelectPrepWave(
            scene, [], [], 0, false, false, [1], [], [], new Dictionary<int, Scene3DShaderMeshTier>(),
            frozen, static _ => (false, 0, false, false, false), static _ => null, 0, false,
            meshWaveLimit: 3, prepToken: token);
        var wave = Select(default);
        Assert.Equal(new[] { 0, 1, 2 }, wave.WaveMeshes.Select(x => x.MeshIndex));
        Assert.Throws<OperationCanceledException>(() => Select(new CancellationToken(true)));
    }

    [Fact]
    public void RapidSceneAndBackendChanges_RejectStaleUploadsEvenWhenReusingSnapshot()
    {
        using var state = new Scene3DShaderViewSessionState();
        var scenes = new[] { CreateMixedActiveSnapshot(0, 2, 0), CreateMixedActiveSnapshot(0, 2, 0) };
        for (int i = 0; i < 32; i++)
        {
            var scene = scenes[i % 2];
            state.Generation++;
            state.ClearSceneState();
            state.Snapshot = scene;
            state.WorkerBackendKind = i % 2 == 0 ? ShaderPreviewBackendKind.Vulkan : ShaderPreviewBackendKind.Direct3D11;
            var token = state.ReplacePrepCts(new CancellationTokenSource())!.Token;
            int generation = state.Generation;
            Assert.True(state.AcceptsWave(generation, scene, token));
            Assert.False(state.AcceptsWave(generation, scenes[1 - i % 2], token));
            var variants = state.Variants;
            state.Generation++;
            Assert.False(state.AcceptsWave(generation, scene, token));
            state.ReplacePrepCts(null);
            Assert.False(state.AcceptsWave(state.Generation, scene, token));
            state.ClearSceneState();
            Assert.NotSame(variants, state.Variants);
            variants.ReserveKey();
            Assert.Equal(1, state.Variants.ReserveKey());
        }
    }

    [Fact]
    public void RapidMaterialReverts_RejectOlderUploadsAndPreserveUnchangedKeys()
    {
        var revisions = new SceneMaterialRevisions();
        Assert.True(revisions.TrySchedule(1, 99, out long other));
        for (int i = 0; i < 32; i++)
        {
            Assert.True(revisions.TrySchedule(2, 111, out long original));
            Assert.False(revisions.TrySchedule(2, 111, out long unchanged));
            Assert.Equal(original, unchanged);
            Assert.True(revisions.TrySchedule(2, 222, out long intermediate));
            Assert.True(revisions.TrySchedule(2, 111, out long reverted));
            Assert.False(revisions.IsCurrent(2, original));
            Assert.False(revisions.IsCurrent(2, intermediate));
            Assert.True(revisions.IsCurrent(2, reverted));
            revisions.Remove(2);
            Assert.False(revisions.IsCurrent(2, reverted));
            Assert.True(revisions.IsCurrent(1, other));
        }
    }

    [Fact]
    public async Task RapidTabAndProjectChanges_RejectQueuedStreamResultsAfterRelease()
    {
        using var first = new Scene3DSessionState();
        using var second = new Scene3DSessionState();
        var lateCallbacks = new List<Func<bool>>();
        var active = first;
        for (int i = 0; i < 64; i++)
        {
            var stream = active.Streams;
            var source = stream.ReplacePreviewCts(new CancellationTokenSource())!;
            var token = source.Token;
            long generation = stream.Generation;
            lateCallbacks.Add(() => stream.IsCurrent(generation, token));
            stream.ReleasePreviewCtsIfCurrent(source);
            Assert.True(stream.IsCurrent(generation, token));
            // Switching tabs invalidates posted callbacks even after their CTS was released.
            stream.CancelPendingPreview();
            active = i % 2 == 0 ? second : first;
        }
        await Task.Yield();
        Assert.All(lateCallbacks, callback => Assert.False(callback()));
    }

    [Fact]
    public void BuildSceneShaderPreparationOrder_PlacesVisibleAndActiveItemsStrictlyBeforeInactiveItems()
    {
        var snapshot = CreateMixedActiveSnapshot(inactivePrefixCount: 40, activeCount: 15, inactiveSuffixCount: 25);

        // Two currently visible active items (one near, one far) plus one shadow-only caster and one visible inactive item.
        var visibleItems = new[]
        {
            new Scene3DShaderViewItem(snapshot.Items[50], NMatrix.Identity, ViewDepth: 12f),
            new Scene3DShaderViewItem(snapshot.Items[42], NMatrix.Identity, ViewDepth: 3f),
            new Scene3DShaderViewItem(snapshot.Items[48], NMatrix.Identity, ViewDepth: 1_000_005f, IsShadowOnlyCapture: true),
            new Scene3DShaderViewItem(snapshot.Items[5], NMatrix.Identity, ViewDepth: 2f)
        };

        var fullOrder = Scene3DShaderWavePlanner.BuildPreparationOrder(snapshot, visibleItems, includeInactive: true);
        Assert.Equal(snapshot.Items.Count, fullOrder.Count);

        // 1. Visible active on-screen items come first (nearest first), then visible active shadow-only caster.
        Assert.Equal(42, fullOrder[0].Index);
        Assert.Equal(50, fullOrder[1].Index);
        Assert.Equal(48, fullOrder[2].Index);

        // 2. ALL 15 active items precede ALL 65 inactive items.
        Assert.All(fullOrder.Take(15), static item => Assert.True(item.IsActive));
        Assert.All(fullOrder.Skip(15), static item => Assert.False(item.IsActive));

        // 3. Visible inactive item comes first among inactive items once all active items are ordered.
        Assert.Equal(5, fullOrder[15].Index);

        // 4. Excluding inactive items returns ONLY the 15 active items in active-priority order.
        var activeOnlyOrder = Scene3DShaderWavePlanner.BuildPreparationOrder(snapshot, visibleItems, includeInactive: false);
        Assert.Equal(15, activeOnlyOrder.Count);
        Assert.All(activeOnlyOrder, static item => Assert.True(item.IsActive));
        Assert.Equal(42, activeOnlyOrder[0].Index);
        Assert.Equal(50, activeOnlyOrder[1].Index);
        Assert.Equal(48, activeOnlyOrder[2].Index);
    }

    [Fact]
    public void SelectScene3DShaderPrepWave_DynamicallyPrioritizesCameraVisibleItemsAndSkipsHiddenInactiveItems()
    {
        var snapshot = CreateMixedActiveSnapshot(inactivePrefixCount: 20, activeCount: 12, inactiveSuffixCount: 20);
        var orderedItems = Scene3DShaderWavePlanner.BuildPreparationOrder(snapshot, [], includeInactive: true);

        // Simulate camera moving to look at active items 29 and 31 while wave cursor is already at index 4.
        var cameraVisible = new[]
        {
            new Scene3DShaderViewItem(snapshot.Items[31], NMatrix.Identity, ViewDepth: 8f),
            new Scene3DShaderViewItem(snapshot.Items[29], NMatrix.Identity, ViewDepth: 2f)
        };

        var knownMats = new HashSet<int> { 101 }; // Not firstPair.
        var readyMats = new HashSet<int> { 101 };
        var fullMeshMats = new HashSet<int>();
        var meshTiers = new Dictionary<int, Scene3DShaderMeshTier>();
        var urgentUpgrades = new HashSet<int>();

        static (bool HasKey, int MaterialKey, bool IsLightmapped, bool HasDirLightmap, bool HasShadowMask) ResolveKey(Scene3DRenderItem item) =>
            (true, item.Index + 1000, false, false, false);

        var wave = Scene3DShaderWavePlanner.SelectPrepWave(
            snapshot,
            orderedItems,
            cameraVisible,
            startIndex: 4,
            includeInactive: false,
            meshStreamingActive: false,
            knownMats,
            readyMats,
            fullMeshMats,
            meshTiers,
            urgentUpgrades,
            ResolveKey,
            static _ => null,
            effectiveFogMode: 0,
            uses2DRenderer: false,
            materialWaveLimit: 4,
            meshWaveLimit: 4);

        // Newly visible items 29 (closer) and 31 MUST be selected FIRST in this wave!
        Assert.Equal(4, wave.WaveMaterials.Count);
        Assert.Equal(29, wave.WaveMaterials[0].Item.Index);
        Assert.Equal(31, wave.WaveMaterials[1].Item.Index);
        Assert.Equal(29, wave.WaveMeshes[0].MeshIndex);
        Assert.Equal(31, wave.WaveMeshes[1].MeshIndex);

        // None of the selected materials or meshes may belong to hidden inactive items when includeInactive=false.
        Assert.All(wave.WaveMaterials, static m => Assert.True(m.Item.IsActive));
        Assert.All(wave.WaveMeshes, m => Assert.True(snapshot.Items[m.MeshIndex].IsActive));

        // When all active items are already prepared and includeInactive=false, scanning terminates cleanly without touching inactive items.
        foreach (var item in snapshot.Items.Where(static it => it.IsActive))
        {
            knownMats.Add(item.Index + 1000);
            readyMats.Add(item.Index + 1000);
            meshTiers[item.MeshIndex] = Scene3DShaderMeshTier.FullReady;
        }

        var doneWave = Scene3DShaderWavePlanner.SelectPrepWave(
            snapshot,
            orderedItems,
            cameraVisible,
            startIndex: 0,
            includeInactive: false,
            meshStreamingActive: false,
            knownMats,
            readyMats,
            fullMeshMats,
            meshTiers,
            urgentUpgrades,
            ResolveKey,
            static _ => null,
            effectiveFogMode: 0,
            uses2DRenderer: false);

        Assert.Empty(doneWave.WaveMaterials);
        Assert.Empty(doneWave.WaveMeshes);
        Assert.False(doneWave.HasMore);

        // Enabling ShowInactiveObjects (includeInactive=true) immediately begins streaming inactive items.
        var inactiveWave = Scene3DShaderWavePlanner.SelectPrepWave(
            snapshot,
            orderedItems,
            [],
            startIndex: 0,
            includeInactive: true,
            meshStreamingActive: false,
            knownMats,
            readyMats,
            fullMeshMats,
            meshTiers,
            urgentUpgrades,
            ResolveKey,
            static _ => null,
            effectiveFogMode: 0,
            uses2DRenderer: false,
            materialWaveLimit: 6,
            meshWaveLimit: 6);

        Assert.Equal(6, inactiveWave.WaveMaterials.Count);
        Assert.All(inactiveWave.WaveMaterials, static m => Assert.False(m.Item.IsActive));
        Assert.True(inactiveWave.HasMore);
    }

    [Fact]
    public void UrgentFullMeshUpgrade_QueuedImmediatelyAfterMaterialWave_UpgradesOnVeryNextWaveWithoutWrapAround()
    {
        var snapshot = CreateMixedActiveSnapshot(inactivePrefixCount: 0, activeCount: 100, inactiveSuffixCount: 0);
        // Items 0, 1, and 2 share material key 500; item 2 is already FullReady while items 0 and 1 are FastUploaded.
        var orderedItems = Scene3DShaderWavePlanner.BuildPreparationOrder(snapshot, [], includeInactive: true);
        static (bool HasKey, int MaterialKey) ResolveShortKey(Scene3DRenderItem item) =>
            (true, item.Index < 3 ? 500 : 1000 + item.Index);
        static (bool HasKey, int MaterialKey, bool IsLightmapped, bool HasDirLightmap, bool HasShadowMask) ResolveFullKey(Scene3DRenderItem item) =>
            (true, item.Index < 3 ? 500 : 1000 + item.Index, false, false, false);

        var matMeshIndex = Scene3DShaderWavePlanner.BuildMaterialMeshIndex(orderedItems, snapshot.UniqueMeshes.Count, ResolveShortKey);

        var meshTiers = new Dictionary<int, Scene3DShaderMeshTier>
        {
            [0] = Scene3DShaderMeshTier.FastUploaded,
            [1] = Scene3DShaderMeshTier.FastUploaded,
            [2] = Scene3DShaderMeshTier.FullReady,
            [3] = Scene3DShaderMeshTier.CompactOnly
        };
        var urgentUpgrades = new HashSet<int>();

        // Wave N finishes compiling material 500 with RequiresFullMeshAttributes=true.
        int queued = Scene3DShaderWavePlanner.QueueUrgentFullMeshUpgradesForMaterials(
            [500],
            matMeshIndex,
            meshTiers,
            urgentUpgrades,
            includeInactive: false);

        Assert.Equal(2, queued);
        Assert.Contains(0, urgentUpgrades);
        Assert.Contains(1, urgentUpgrades);
        Assert.DoesNotContain(2, urgentUpgrades); // Already FullReady.

        // Wave N+1 starts at startIndex=50 (far past items 0 and 1!).
        // Urgent full-mesh upgrades MUST run immediately on Wave N+1 without waiting for wrap-around!
        var knownMats = new HashSet<int> { 500 };
        var readyMats = new HashSet<int> { 500 };
        var fullMeshMats = new HashSet<int> { 500 };

        var nextWave = Scene3DShaderWavePlanner.SelectPrepWave(
            snapshot,
            orderedItems,
            [new Scene3DShaderViewItem(snapshot.Items[1], NMatrix.Identity, ViewDepth: 4f)],
            startIndex: 50,
            includeInactive: false,
            meshStreamingActive: true,
            knownMats,
            readyMats,
            fullMeshMats,
            meshTiers,
            urgentUpgrades,
            ResolveFullKey,
            static _ => null,
            effectiveFogMode: 0,
            uses2DRenderer: false,
            materialWaveLimit: 4,
            meshWaveLimit: 4);

        Assert.True(nextWave.WaveMeshes.Count >= 2);
        // Visible urgent mesh 1 is upgraded first, followed immediately by urgent mesh 0!
        Assert.Equal(1, nextWave.WaveMeshes[0].MeshIndex);
        Assert.True(nextWave.WaveMeshes[0].RequiresFullAttributes);
        Assert.Equal(0, nextWave.WaveMeshes[1].MeshIndex);
        Assert.True(nextWave.WaveMeshes[1].RequiresFullAttributes);
        Assert.Contains(0, nextWave.ConsumedUrgentMeshUpgrades);
        Assert.Contains(1, nextWave.ConsumedUrgentMeshUpgrades);
    }

    [Fact]
    public void CompactOnlyAndFailedLightmapVisibility_NeverPermanentlyHideGeometry()
    {
        // CompactOnly and FullReady meshes MUST render gracefully even when a material requests full attributes;
        // ONLY FastUploaded meshes awaiting an imminent full upgrade are deferred briefly.
        Assert.True(Scene3DShaderWavePlanner.ShouldDeferDrawForFullMeshUpgrade(
            meshKey: 7,
            itemMeshIndex: 7,
            materialRequiresFullMesh: true,
            meshTier: Scene3DShaderMeshTier.FastUploaded));
        Assert.False(Scene3DShaderWavePlanner.ShouldDeferDrawForFullMeshUpgrade(
            meshKey: 7,
            itemMeshIndex: 7,
            materialRequiresFullMesh: true,
            meshTier: Scene3DShaderMeshTier.CompactOnly));
        Assert.False(Scene3DShaderWavePlanner.ShouldDeferDrawForFullMeshUpgrade(
            meshKey: 7,
            itemMeshIndex: 7,
            materialRequiresFullMesh: true,
            meshTier: Scene3DShaderMeshTier.FullReady));
        Assert.False(Scene3DShaderWavePlanner.ShouldDeferDrawForFullMeshUpgrade(
            meshKey: -8,
            itemMeshIndex: 7,
            materialRequiresFullMesh: true,
            meshTier: Scene3DShaderMeshTier.FastUploaded));

        // Lightmap deferral: wait ONLY while declared lightmap is still actively loading.
        var declared = new Dictionary<int, Scene3DLightmapEntry>
        {
            [0] = new Scene3DLightmapEntry(0, new Scene3DAssetRef("lm.assets", 101), Scene3DAssetRef.Empty, Scene3DAssetRef.Empty),
            [1] = new Scene3DLightmapEntry(1, new Scene3DAssetRef("lm.assets", 102), Scene3DAssetRef.Empty, Scene3DAssetRef.Empty)
        }.ToFrozenDictionary();
        var valid = new HashSet<int> { 0 };
        var failed = new HashSet<int>();

        // Loaded lightmap 0 renders immediately; still-loading lightmap 1 defers briefly.
        Assert.False(Scene3DShaderWavePlanner.ShouldDeferDrawForPendingLightmap(false, 0, valid, declared, failed, environmentLoadCompleted: false));
        Assert.True(Scene3DShaderWavePlanner.ShouldDeferDrawForPendingLightmap(false, 1, valid, declared, failed, environmentLoadCompleted: false));

        // Once lightmap 1 fails to load (or env load completes without it), geometry MUST NOT be hidden!
        failed.Add(1);
        Assert.False(Scene3DShaderWavePlanner.ShouldDeferDrawForPendingLightmap(false, 1, valid, declared, failed, environmentLoadCompleted: false));
        Assert.False(Scene3DShaderWavePlanner.ShouldDeferDrawForPendingLightmap(false, 1, valid, declared, new HashSet<int>(), environmentLoadCompleted: true));
        Assert.False(Scene3DShaderWavePlanner.ShouldDeferDrawForPendingLightmap(true, 1, valid, declared, new HashSet<int>(), environmentLoadCompleted: false));
    }

    [Fact]
    public async Task WaveCompletionPriority_IsNormalAndTryFinallyAlwaysResetsPreparingOnSuccessCancelOrError()
    {
        // Wave completion MUST run at Normal priority (never Background) so high-rate UI ticks cannot starve waves.
        Assert.Equal(DispatcherPriority.Normal, MainWindow.Scene3DShaderWaveCompletionPriority);
        Assert.NotEqual(DispatcherPriority.Background, MainWindow.Scene3DShaderWaveCompletionPriority);

        // 1. Normal completion resets preparing flag.
        bool preparing = true;
        bool observedCanceled = true;
        Exception? observedError = new Exception("sentinel");
        await Scene3DShaderWavePlanner.RunPrepWaveWithGuaranteedCompletionAsync(
            waveWork: () => Task.CompletedTask,
            postCompletion: (canceled, err) =>
            {
                preparing = false;
                observedCanceled = canceled;
                observedError = err;
            });
        Assert.False(preparing);
        Assert.False(observedCanceled);
        Assert.Null(observedError);

        // 2. OperationCanceledException MUST still reset preparing flag.
        preparing = true;
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Scene3DShaderWavePlanner.RunPrepWaveWithGuaranteedCompletionAsync(
            waveWork: () => Task.FromCanceled(cts.Token),
            postCompletion: (canceled, err) =>
            {
                preparing = false;
                observedCanceled = canceled;
                observedError = err;
            });
        Assert.False(preparing);
        Assert.True(observedCanceled);
        Assert.Null(observedError);

        // 3. Unexpected exception MUST still reset preparing flag.
        preparing = true;
        await Scene3DShaderWavePlanner.RunPrepWaveWithGuaranteedCompletionAsync(
            waveWork: () => Task.FromException(new InvalidOperationException("simulated prep error")),
            postCompletion: (canceled, err) =>
            {
                preparing = false;
                observedCanceled = canceled;
                observedError = err;
            });
        Assert.False(preparing);
        Assert.False(observedCanceled);
        Assert.IsType<InvalidOperationException>(observedError);
    }

    [Fact]
    public void BundlePartitioning_StreamingRedrawCoalescing_AndBatchedOccluders_WorkCleanly()
    {
        // Single oversized bundle group of 24 items splits across 4 parallel prep tasks (6 each).
        var singleBigBundle = new List<List<int>> { Enumerable.Range(0, 24).ToList() };
        var split = Scene3DShaderWavePlanner.PartitionBundleWorkGroups(singleBigBundle, maxParallelTasks: 4);
        Assert.Equal(4, split.Count);
        Assert.Equal(new[] { 6, 6, 6, 6 }, split.Select(static s => s.Count).ToArray());
        Assert.Equal(Enumerable.Range(0, 24).ToArray(), split.SelectMany(static s => s).ToArray());

        // When bundle count already reaches maxParallelTasks, bundle locality is preserved without splitting.
        var fourBundles = new List<List<int>>
        {
            new() { 1, 2, 3, 4 },
            new() { 5, 6 },
            new() { 7, 8, 9 },
            new() { 10 }
        };
        var preserved = Scene3DShaderWavePlanner.PartitionBundleWorkGroups(fourBundles, maxParallelTasks: 4);
        Assert.Equal(4, preserved.Count);
        Assert.Equal(new[] { 4, 2, 3, 1 }, preserved.Select(static s => s.Count).ToArray());

        // Flattening bundle groups preserves contiguous bundle order for work-stealing workers.
        var flattened = Scene3DShaderWavePlanner.FlattenBundleWorkGroups(fourBundles);
        Assert.Equal(new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 }, flattened);

        // Streaming redraw coalescing: throttle streaming-only redraws below 150ms or when render is busy,
        // while ALWAYS responding immediately to user/camera input, first frame, or streaming completion.
        Assert.False(Scene3DShaderWavePlanner.ShouldScheduleRender(
            isStreamingActive: true,
            isImmediateUserOrCameraInput: false,
            hasRenderedUnifiedFrame: true,
            workerRenderBusy: false,
            elapsedSinceLastStreamingRenderMs: 40.0));
        Assert.False(Scene3DShaderWavePlanner.ShouldScheduleRender(
            isStreamingActive: true,
            isImmediateUserOrCameraInput: false,
            hasRenderedUnifiedFrame: true,
            workerRenderBusy: true,
            elapsedSinceLastStreamingRenderMs: 250.0));
        Assert.True(Scene3DShaderWavePlanner.ShouldScheduleRender(
            isStreamingActive: true,
            isImmediateUserOrCameraInput: false,
            hasRenderedUnifiedFrame: true,
            workerRenderBusy: false,
            elapsedSinceLastStreamingRenderMs: 150.0));
        Assert.True(Scene3DShaderWavePlanner.ShouldScheduleRender(
            isStreamingActive: true,
            isImmediateUserOrCameraInput: true,
            hasRenderedUnifiedFrame: true,
            workerRenderBusy: true,
            elapsedSinceLastStreamingRenderMs: 0.0));
        Assert.True(Scene3DShaderWavePlanner.ShouldScheduleRender(
            isStreamingActive: true,
            isImmediateUserOrCameraInput: false,
            hasRenderedUnifiedFrame: false,
            workerRenderBusy: true,
            elapsedSinceLastStreamingRenderMs: 0.0));
        Assert.True(Scene3DShaderWavePlanner.ShouldScheduleRender(
            isStreamingActive: false,
            isImmediateUserOrCameraInput: false,
            hasRenderedUnifiedFrame: true,
            workerRenderBusy: true,
            elapsedSinceLastStreamingRenderMs: 0.0));

        // Batched occluder publication increments sceneOccluderMeshVersion ONCE for an entire wave.
        var snapshot = CreateMixedActiveSnapshot(inactivePrefixCount: 0, activeCount: 8, inactiveSuffixCount: 0);
        var vm = new Scene3DPreviewViewModel(isShaderViewAvailable: static () => true);
        vm.LoadSnapshot(snapshot);
        var control = new MeshPreviewControl();
        control.Arrange(new Rect(0, 0, 640, 360));
        control.LoadFullScene3DStreaming(snapshot, vm);

        int versionBefore = (int)typeof(MeshPreviewControl).GetField("sceneOccluderMeshVersion", PrivateInstance)!.GetValue(control)!;
        var occluder = new Scene3DOccluderMesh([0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f], [0, 1, 2]);
        var batch = Enumerable.Range(0, 8).Select(i => (i, occluder)).ToArray();
        control.SetSceneShaderOccluders(snapshot, batch);

        int versionAfter = (int)typeof(MeshPreviewControl).GetField("sceneOccluderMeshVersion", PrivateInstance)!.GetValue(control)!;
        Assert.Equal(versionBefore + 1, versionAfter);
        var stored = (Scene3DOccluderMesh?[]?)typeof(MeshPreviewControl).GetField("sceneOccluderMeshes", PrivateInstance)!.GetValue(control);
        Assert.NotNull(stored);
        for (int i = 0; i < 8; i++)
        {
            Assert.Same(occluder, stored![i]);
        }
    }
}
