#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Viewport;
using AssetStudio.Avalonia.ViewModels;
using Xunit;
using Matrix = System.Numerics.Matrix4x4;
using Vec = System.Numerics.Vector3;

namespace AssetStudio.Tests;

public sealed class SceneViewportPipelineTests
{
    [Fact]
    public void UploadQueue_RejectsLateFullGeometryAndKeepsBorrowedBatchesAcrossProjectSwitch()
    {
        var uploads = new SceneUploadQueue();
        var payload = new Scene3DMeshGeometryPayload { InterleavedPosNormUv = new float[24], Indices = [0, 1, 2] };
        int first = uploads.BeginLocked(active: true);
        Assert.True(uploads.AddMeshesLocked([(0, payload)]));
        Assert.Equal(payload.EstimatedCpuBytes, uploads.PendingBytes);
        uploads.AddTexturesLocked([(3, new byte[4], 1, 1, true)]);
        var firstBatch = uploads.TakeLocked();
        Assert.Equal(0L, uploads.PendingBytes);
        uploads.BeginLocked(active: false);
        int current = uploads.BeginLocked(active: true);
        Assert.False(uploads.TryPublish(first, [new MeshPreviewControl.PreparedUniqueMeshCpu()], Snapshot(0)));
        Assert.False(uploads.HasFullUpload);
        Assert.True(uploads.AddMeshesLocked([(1, payload)]));
        Assert.Same(payload, Assert.Single(firstBatch.Meshes).Payload);
        Assert.Equal(first, Assert.Single(firstBatch.Textures).LoadId);
        firstBatch.Release();
        var next = uploads.TakeLocked();
        Assert.Equal(current, next.Generation);
        Assert.Empty(next.Textures);
        Assert.Equal(1, Assert.Single(next.Meshes).MeshIndex);
        Assert.Null(next.Full);
        Assert.True(next.ResetMeshes && next.ResetTextures);
        next.Release();
        var empty = uploads.TakeLocked();
        Assert.Empty(empty.Meshes);
        Assert.False(empty.ResetMeshes || empty.ResetTextures);
        empty.Release();
    }

    [Fact]
    public void DeferredGlSync_ResumeRetriesCancelledWorkOnceAndPreservesCompletedResources()
    {
        var control = new MeshPreviewControl();
        var vm = new Scene3DPreviewViewModel(isShaderViewAvailable: static () => true);
        var snapshot = new Scene3DPreviewSnapshot
        {
            BoundsMin = new Vec(-1), BoundsMax = new Vec(1),
            Items = [new Scene3DRenderItem { MeshIndex = 0, Index = 0, TextureIndex = 0 }],
            UniqueMeshes = [new Scene3DUniqueMesh { MeshIndex = 0 }],
            UniqueTextures = [new Scene3DTextureRef(0, "scene#2", true)]
        };
        vm.LoadSnapshot(snapshot);
        control.LoadFullScene3DStreaming(snapshot, vm);
        var requests = new List<(bool Meshes, bool Textures)>();
        control.Scene3DGlFallbackSyncRequested += (scene, meshes, textures) =>
        {
            Assert.Same(snapshot, scene);
            requests.Add((meshes, textures));
        };
        Assert.Equal((true, true), control.DeferScene3DInspectionAssets(snapshot, streamMeshes: true));
        control.SuspendScene3DForHiddenTab();
        control.ResumeScene3DAfterHiddenTab();
        Assert.Empty(requests);
        vm.UseOriginalShaders = false;
        control.RequestDeferredGlFallbackSyncIfNeeded();
        Assert.Equal((true, true), Assert.Single(requests));
        control.NotifyDeferredGlFallbackSyncCompleted(snapshot, true, false, true);
        control.NotifyDeferredGlFallbackSyncCompleted(snapshot, false, true, false);
        control.SuspendScene3DForHiddenTab();
        control.ResumeScene3DAfterHiddenTab();
        control.ResumeScene3DAfterHiddenTab();
        Assert.Equal(new[] { (true, true), (false, true) }, requests);
        control.NotifyDeferredGlFallbackSyncCompleted(snapshot, false, true, true);
        control.SuspendScene3DForHiddenTab();
        control.ResumeScene3DAfterHiddenTab();
        Assert.Equal(2, requests.Count);
        control.ClearScene3DMode();
    }

    [Fact]
    public void RapidSceneAndTabTransitions_DoNotQueueLateGeometryOrLoseCurrentUploads()
    {
        var control = new MeshPreviewControl();
        var vm = new Scene3DPreviewViewModel(isShaderViewAvailable: static () => false);
        var payload = new Scene3DMeshGeometryPayload { InterleavedPosNormUv = new float[24], Indices = [0, 1, 2] };
        var first = Snapshot(0);
        var second = Snapshot(50);
        vm.LoadSnapshot(first);
        control.LoadFullScene3DStreaming(first, vm);
        control.ApplyScene3DMeshBatch(first, [(0, payload)], forceGlUpload: true);
        control.SuspendScene3DForHiddenTab();
        Assert.Equal(payload.EstimatedCpuBytes, control.GetPendingScene3DMeshUploadBytes());
        control.ResumeScene3DAfterHiddenTab();
        vm.LoadSnapshot(second);
        control.LoadFullScene3DStreaming(second, vm);
        control.ApplyScene3DMeshBatch(first, [(0, payload)], forceGlUpload: true);
        control.ApplyScene3DTextureBatch(first, [(0, new byte[4], 1, 1, false)], forceGlUpload: true);
        Assert.Equal(0, control.SceneUploadStatus.Meshes);
        Assert.Equal(0, control.SceneUploadStatus.Textures);
        control.ApplyScene3DMeshBatch(second, [(0, payload)], forceGlUpload: true);
        Assert.Equal(1, control.SceneUploadStatus.Meshes);
        control.ClearScene3DMode();
        Assert.Equal(0L, control.GetPendingScene3DMeshUploadBytes());
        Assert.False(control.ShouldRenderUnifiedScene3DPass());
    }

    [Fact]
    public void AnimationEdits_MergeOncePerRevisionAndKeepPublishedTransformsImmutable()
    {
        var state = new SceneAnimationState();
        var a = new Scene3DLiveTransformOverride("A", 1, Matrix.Identity, true);
        var b = a with { GameObjectPathId = 2 };
        var source = new[] { a };
        var session = new[] { b };
        var meshes = new Dictionary<int, Scene3DAnimatedMeshFrame> { [1] = new([0, 1, 2], new float[24]) };
        state.Publish(new Scene3DAnimationFrame(source, meshes));
        source[0] = b;
        var first = state.Effective(session);
        Assert.Same(a, first[0]);
        Assert.Same(b, first[1]);
        Assert.Same(first, state.Effective(session));
        Assert.Same(meshes, state.Meshes);
        int version = state.Version;
        state.Publish(new Scene3DAnimationFrame(source, meshes));
        var second = state.Effective(session);
        Assert.NotSame(first, second);
        Assert.Same(a, first[0]);
        Assert.Same(b, second[0]);
        Assert.True(state.Version > version);
        state.Publish(null);
        Assert.Same(session, state.Effective(session));
        Assert.Empty(state.Meshes);
    }

    [Fact]
    public void CameraSwitch_ChangesProjectionWithoutMutatingFreeCameraAndPreservesOrbitForMaterialEdits()
    {
        var camera = new SceneViewportCamera();
        camera.Studio.NearPlane = 0.8f;
        camera.Inspection.NearPlane = 0.2f;
        var studio = camera.Projection(1.6f, inspecting: false, walking: false);
        var walk = camera.Projection(1.6f, inspecting: false, walking: true);
        Assert.NotEqual(studio, walk);
        Assert.Equal(0.8f, camera.Studio.NearPlane);
        Assert.NotEqual(studio, camera.Projection(1.6f, inspecting: true, walking: false));
        Assert.Equal(studio, camera.Projection(1.6f, inspecting: false, walking: false));
        camera.FocusAsset(Snapshot(0), false, MeshPreviewViewPreset.Front);
        var initial = camera.StudioOrbit.Eye;
        camera.FocusAsset(Snapshot(30), true, MeshPreviewViewPreset.Top);
        Assert.Equal(initial, camera.StudioOrbit.Eye);
        camera.FocusAsset(Snapshot(30), false, MeshPreviewViewPreset.Top);
        Assert.NotEqual(initial, camera.StudioOrbit.Eye);
    }

    [Fact]
    public void DrawPlanner_CoalescesMatchingInstancesAndRetainsSeparateMirroredAndAlphaPasses()
    {
        var planner = new SceneDrawPlanner();
        var meshes = new[] { new SceneUniqueGpuMesh(), new SceneUniqueGpuMesh() };
        var items = new List<Scene3DRenderItem>
        {
            new() { MeshIndex = 0, Index = 0, TextureIndex = 0 },
            new() { MeshIndex = 0, Index = 1, TextureIndex = 0 },
            new() { MeshIndex = 0, Index = 2, WorldMatrix = Matrix.CreateScale(-1, 1, 1) },
            new() { MeshIndex = 0, Index = 3, AlphaMode = 2, WorldMin = new Vec(1), WorldMax = new Vec(2) },
            new() { MeshIndex = 1, Index = 4, AlphaMode = 2, WorldMin = new Vec(10), WorldMax = new Vec(11) }
        };
        var counts = planner.Build(items, meshes, null, [10], [false], true, true, false, null, [], [], null, 0, 0, 0, 0, false);
        Assert.Equal((3, 2), counts);
        Assert.Equal(5, planner.Pack(5, null, Vec.Zero, null, [], [], null));
        Assert.Equal(2, Assert.Single(planner.Cullable).Count);
        Assert.Single(planner.MirroredCullable);
        Assert.Empty(planner.DoubleSided);
        Assert.Equal(1, planner.Overlays[0].Key.MeshIndex);
        Assert.Equal(0, planner.Overlays[1].Key.MeshIndex);
        var scratch = planner.InstanceData;
        planner.Build(items, meshes, null, [11], [true], true, true, false, null, [], [], null, 0, 0, 0, 0, false);
        planner.Pack(5, null, Vec.Zero, null, [], [], null);
        Assert.Empty(planner.Cullable);
        Assert.Same(scratch, planner.InstanceData);
        planner.Clear(releaseBuffer: true);
        Assert.Empty(planner.InstanceData);
        Assert.Empty(planner.Overlays);
    }

    [Fact]
    public void ShaderAndInspectionVisibility_DoNotDrawTheSameRendererTwice()
    {
        var pass = new SceneVisibilityPipeline();
        var item = new Scene3DRenderItem { MeshIndex = 0, Index = 0 };
        var collider = new Scene3DRenderItem { MeshIndex = 0, Index = 1, IsCollider = true };
        var snapshot = new Scene3DPreviewSnapshot { Items = [item, collider], UniqueMeshes = [new()] };
        var accelerator = Scene3DCullingAccelerator.GetOrCreate(snapshot);
        var filters = new Scene3DFilterOptions(true, true, false, false, false, null);
        var meshes = new[] { new SceneUniqueGpuMesh() };
        var matrix = Matrix.Identity;
        pass.Cull(snapshot, accelerator, in matrix, in matrix, Vec.Zero, null, filters, true, false, meshes, []);
        Assert.Same(collider, Assert.Single(pass.Visible));
        pass.Cull(snapshot, accelerator, in matrix, in matrix, Vec.Zero, null, filters, false, true, meshes, []);
        var frame = new Scene3DShaderFrame(1, 1, new byte[4], new float[1], new HashSet<int> { 0 });
        Assert.Equal((1, 0), pass.ResolvePresentation(false, true, frame, filters, [], null, null, null,
            in matrix, Vec.Zero, 0.1f, 640, 480));
        Assert.Same(collider, Assert.Single(pass.Visible));
        pass.Cull(snapshot, accelerator, in matrix, in matrix, Vec.Zero, null, filters, false, false, meshes, []);
        Assert.Equal(2, pass.Visible.Count);
        pass.Reset(releaseBuffer: true);
        Assert.Empty(pass.Visible);
    }

    [Fact]
    public void PickSupersededByCameraTabShaderOrBackend_IsNeverAppliedAfterReturningToSameSnapshot()
    {
        var control = new MeshPreviewControl();
        var vm = new Scene3DPreviewViewModel(isShaderViewAvailable: static () => true);
        var snapshot = Snapshot(0);
        vm.LoadSnapshot(snapshot);
        control.LoadFullScene3DStreaming(snapshot, vm);
        var picks = control.PickSession;
        var first = picks.Begin();
        var second = picks.Begin();
        Assert.False(picks.Complete(first));
        control.SuspendScene3DForHiddenTab();
        control.ResumeScene3DAfterHiddenTab();
        Assert.False(picks.Complete(second));
        var shader = picks.Begin();
        control.NotifySceneShaderOptionsChanged();
        Assert.False(picks.Complete(shader));
        var backend = picks.Begin();
        control.NativeScenePresentationActive = true;
        control.NativeScenePresentationActive = false;
        Assert.False(picks.Complete(backend));
        var camera = picks.Begin();
        control.ApplySelectedSceneCamera();
        Assert.False(picks.Complete(camera));
        var valid = picks.Begin();
        Assert.True(picks.Complete(valid));
        Assert.False(picks.Complete(valid));
        control.ClearScene3DMode();
    }

    [Fact]
    public async Task WalkColliderBuild_ReplacedWhileResolving_CannotPublishIntoNewScene()
    {
        var jobs = new WalkCollisionJobs();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Snapshot(0);
        var next = Snapshot(100);
        int stale = 0;
        jobs.StartIndex(null, token =>
        {
            started.TrySetResult();
            try
            {
                token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
                token.ThrowIfCancellationRequested();
                return new MeshPreviewControl.Scene3DLazyResolveScope(null, null);
            }
            finally { stopped.TrySetResult(); }
        }, () => Interlocked.Increment(ref stale), first, false, false, false, Vec.Zero, false, uint.MaxValue);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            jobs.StartIndex(null, _ => new MeshPreviewControl.Scene3DLazyResolveScope(null, null),
                () => ready.TrySetResult(), next, false, false, false, Vec.Zero, false, uint.MaxValue);
            await Task.WhenAll(stopped.Task, ready.Task).WaitAsync(TimeSpan.FromSeconds(10));
            using var index = jobs.TakeIndex(out var owner, out _, out _);
            Assert.NotNull(index);
            Assert.Same(next, owner);
            Assert.Equal(0, Volatile.Read(ref stale));
            Assert.False(jobs.IndexPending);
        }
        finally { jobs.CancelIndex(); }
    }

    private static Scene3DPreviewSnapshot Snapshot(float offset) => new()
    {
        BoundsMin = new Vec(offset - 1),
        BoundsMax = new Vec(offset + 1),
        Items = [new Scene3DRenderItem { MeshIndex = 0, Index = 0 }],
        UniqueMeshes = [new Scene3DUniqueMesh { MeshIndex = 0 }]
    };
}
