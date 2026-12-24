using AssetStudio.Avalonia.Services.Scene3D;
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.Reflection;
using Avalonia;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Xunit;
using NMatrix = System.Numerics.Matrix4x4;
using NVector3 = System.Numerics.Vector3;

namespace AssetStudio.Tests;

public sealed class Scene3DShaderCompositeTests
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public void ComputeSceneShaderTargetSize_UsesNativeHiDpiRenderScalingBoundedOnlyByMaxTextureDimension()
    {
        // Standard 1x displays preserve logical resolution 1:1.
        Assert.Equal((1280, 720), MeshPreviewControl.ComputeSceneShaderTargetSize(1280, 720, 1.0, isInteractiveQuality: false));
        Assert.Equal((1280, 720), MeshPreviewControl.ComputeSceneShaderTargetSize(1280, 720, 1.0, isInteractiveQuality: true));
        Assert.Equal((1920, 1080), MeshPreviewControl.ComputeSceneShaderTargetSize(1920, 1080, 1.0, isInteractiveQuality: false));
        Assert.Equal((1920, 1080), MeshPreviewControl.ComputeSceneShaderTargetSize(1920, 1080, 1.0, isInteractiveQuality: true));

        // HiDPI render scaling preserves native physical pixel resolution with no artificial 2560px cap.
        Assert.Equal((2400, 1350), MeshPreviewControl.ComputeSceneShaderTargetSize(1600, 900, 1.5, isInteractiveQuality: false));
        Assert.Equal((3200, 1800), MeshPreviewControl.ComputeSceneShaderTargetSize(1600, 900, 2.0, isInteractiveQuality: true));
        Assert.Equal((5120, 2880), MeshPreviewControl.ComputeSceneShaderTargetSize(2560, 1440, 2.0, isInteractiveQuality: false));

        // Large displays remain unclipped when maxTextureDimension is unset or non-positive.
        Assert.Equal((2560, 1440), MeshPreviewControl.ComputeSceneShaderTargetSize(2560, 1440, 1.0, isInteractiveQuality: false));
        Assert.Equal((3840, 2160), MeshPreviewControl.ComputeSceneShaderTargetSize(3840, 2160, 1.0, isInteractiveQuality: true));
        Assert.Equal((1440, 2560), MeshPreviewControl.ComputeSceneShaderTargetSize(1440, 2560, 1.0, isInteractiveQuality: false));
        Assert.Equal((2160, 3840), MeshPreviewControl.ComputeSceneShaderTargetSize(2160, 3840, 1.0, isInteractiveQuality: false, maxTextureDimension: -1));

        // Queried hardware maxTextureDimension scales down proportionally while preserving aspect ratio.
        Assert.Equal((2048, 1152), MeshPreviewControl.ComputeSceneShaderTargetSize(3840, 2160, 1.0, isInteractiveQuality: true, maxTextureDimension: 2048));
        Assert.Equal((1152, 2048), MeshPreviewControl.ComputeSceneShaderTargetSize(2160, 3840, 1.0, isInteractiveQuality: false, maxTextureDimension: 2048));
        Assert.Equal((3200, 1800), MeshPreviewControl.ComputeSceneShaderTargetSize(1600, 900, 2.0, isInteractiveQuality: false, maxTextureDimension: 4096));

        // Degenerate or non-finite inputs clamp cleanly to at least 1x1.
        Assert.Equal((1, 1), MeshPreviewControl.ComputeSceneShaderTargetSize(0, -10, double.NaN, isInteractiveQuality: false));
    }

    [Fact]
    public void AreViewProjectionsApproximatelyEqual_EnforcesTightToleranceAndRejectsNonFiniteValues()
    {
        var view = NMatrix.CreateLookAt(new NVector3(10f, 5f, 20f), NVector3.Zero, NVector3.UnitY);
        var proj = new FreeFlyCameraState().ComputeProjectionMatrix(16f / 9f);
        var vp = view * proj;

        Assert.True(MeshPreviewControl.AreViewProjectionsApproximatelyEqual(vp, vp));

        // Tiny sub-epsilon float rounding stays accepted.
        var tinyJitter = vp;
        tinyJitter.M11 += 1e-6f;
        Assert.True(MeshPreviewControl.AreViewProjectionsApproximatelyEqual(vp, tinyJitter));

        // Actual camera motion (even small translation or rotation) is rejected.
        var movedView = NMatrix.CreateLookAt(new NVector3(10.02f, 5f, 20f), NVector3.Zero, NVector3.UnitY);
        Assert.False(MeshPreviewControl.AreViewProjectionsApproximatelyEqual(vp, movedView * proj));

        var rotatedView = NMatrix.CreateLookAt(new NVector3(10f, 5f, 20f), new NVector3(0.05f, 0f, 0f), NVector3.UnitY);
        Assert.False(MeshPreviewControl.AreViewProjectionsApproximatelyEqual(vp, rotatedView * proj));

        // Aspect / projection resize is rejected.
        var resizedProj = new FreeFlyCameraState().ComputeProjectionMatrix(4f / 3f);
        Assert.False(MeshPreviewControl.AreViewProjectionsApproximatelyEqual(vp, view * resizedProj));

        // Non-finite components are always rejected.
        var nanMatrix = vp;
        nanMatrix.M43 = float.NaN;
        Assert.False(MeshPreviewControl.AreViewProjectionsApproximatelyEqual(vp, nanMatrix));

        var infMatrix = vp;
        infMatrix.M11 = float.PositiveInfinity;
        Assert.False(MeshPreviewControl.AreViewProjectionsApproximatelyEqual(vp, infMatrix));
    }

    [Fact]
    public void CanCompositeScene3DShaderFrame_ValidatesMovementPoseAndBufferBounds()
    {
        var vpA = NMatrix.CreateLookAt(new NVector3(0f, 2f, 8f), NVector3.Zero, NVector3.UnitY)
            * new FreeFlyCameraState().ComputeProjectionMatrix(16f / 9f);
        var vpB = NMatrix.CreateLookAt(new NVector3(1f, 2f, 8f), NVector3.Zero, NVector3.UnitY)
            * new FreeFlyCameraState().ComputeProjectionMatrix(16f / 9f);

        var validFrame = CreateValidFrame(width: 8, height: 4, itemIndices: new[] { 1, 2 });

        // Settled camera + matching pose -> allowed.
        Assert.True(MeshPreviewControl.CanCompositeScene3DShaderFrame(validFrame, isCameraMoving: false, vpA, vpA));

        // Moving camera -> NEVER composited even if poses happen to match.
        Assert.False(MeshPreviewControl.CanCompositeScene3DShaderFrame(validFrame, isCameraMoving: true, vpA, vpA));

        // Mismatched camera pose -> NEVER composited even after camera settles.
        Assert.False(MeshPreviewControl.CanCompositeScene3DShaderFrame(validFrame, isCameraMoving: false, vpA, vpB));

        // Null renderedViewProj allowed when settled & valid (cold 1-arg compatibility).
        Assert.True(MeshPreviewControl.CanCompositeScene3DShaderFrame(validFrame, isCameraMoving: false, null, vpA));

        // Invalid frames (empty items, undersized RGBA or depth) are rejected.
        var emptyItems = new Scene3DShaderFrame(4, 4, new byte[64], new float[16], new HashSet<int>());
        Assert.False(MeshPreviewControl.IsValidSceneShaderFrame(emptyItems));
        Assert.False(MeshPreviewControl.CanCompositeScene3DShaderFrame(emptyItems, false, vpA, vpA));

        var shortColor = new Scene3DShaderFrame(4, 4, new byte[12], new float[16], new HashSet<int> { 0 });
        Assert.False(MeshPreviewControl.IsValidSceneShaderFrame(shortColor));

        var shortDepth = new Scene3DShaderFrame(4, 4, new byte[64], new float[4], new HashSet<int> { 0 });
        Assert.False(MeshPreviewControl.IsValidSceneShaderFrame(shortDepth));

        // Transparent layer buffer bounds check.
        Assert.False(MeshPreviewControl.HasValidTransparentLayer(validFrame));
        var validWithTransparent = CreateValidFrame(width: 4, height: 4, itemIndices: new[] { 1 }, includeTransparent: true);
        Assert.True(MeshPreviewControl.HasValidTransparentLayer(validWithTransparent));

        var truncatedTransparent = validWithTransparent with { TransparentDepth = new float[2] };
        Assert.False(MeshPreviewControl.HasValidTransparentLayer(truncatedTransparent));
    }

    [Fact]
    public void TrySelectScene3DShaderFrameForComposite_SuppressesDuringMotionAndEnforcesExactPoseForBothOverloads()
    {
        var control = CreateScene3DControl(out _, out _);

        var proj = new FreeFlyCameraState().ComputeProjectionMatrix(16f / 9f);
        var eye1 = new NVector3(0f, 3f, 10f);
        var view1 = NMatrix.CreateLookAt(eye1, NVector3.Zero, NVector3.UnitY);
        var vp1 = view1 * proj;

        var eye2 = new NVector3(4f, 3f, 10f);
        var view2 = NMatrix.CreateLookAt(eye2, NVector3.Zero, NVector3.UnitY);
        var vp2 = view2 * proj;

        var frame1 = CreateValidFrame(width: 8, height: 8, itemIndices: new[] { 0 });

        // 1) 2-arg overload: accepted at exact pose, rejected when camera moves or jumps.
        control.SetScene3DShaderFrame(frame1, vp1);
        Assert.Same(frame1, control.TrySelectScene3DShaderFrameForComposite(view1, proj, eye1));
        Assert.Null(control.TrySelectScene3DShaderFrameForComposite(view2, proj, eye2));

        // 2) Active pointer drag suppresses legacy depth-composited frames, while live 60 FPS request capture stays active.
        SetPrivateField(control, "isSceneCameraPointerDragging", true);
        Assert.True(control.IsSceneCameraMoving);
        Assert.Null(control.TrySelectScene3DShaderFrameForComposite(view1, proj, eye1));
        Assert.NotNull(control.CaptureScene3DShaderViewRequest());

        // 3) Releasing pointer drag without recent timestamp restores settled compositing.
        SetPrivateField(control, "isSceneCameraPointerDragging", false);
        Assert.False(control.IsSceneCameraMoving);
        Assert.Same(frame1, control.TrySelectScene3DShaderFrameForComposite(view1, proj, eye1));

        // 4) Active settle window suppresses legacy depth-composited frames while allowing live 60 FPS capture.
        SetPrivateField(control, "lastSceneCameraMoveTimestamp", Stopwatch.GetTimestamp());
        Assert.True(control.IsSceneCameraMoving);
        Assert.Null(control.TrySelectScene3DShaderFrameForComposite(view1, proj, eye1));
        Assert.NotNull(control.CaptureScene3DShaderViewRequest());

        // Expired settle window restores settled state.
        long expiredTimestamp = Stopwatch.GetTimestamp() - (long)(Stopwatch.Frequency * 0.5);
        SetPrivateField(control, "lastSceneCameraMoveTimestamp", expiredTimestamp);
        Assert.False(control.IsSceneCameraMoving);
        Assert.Same(frame1, control.TrySelectScene3DShaderFrameForComposite(view1, proj, eye1));

        // 5) 1-arg overload infers captured camera pose so stale frames never ghost after camera jump.
        var capturedRequest = control.CaptureScene3DShaderViewRequest();
        Assert.NotNull(capturedRequest);
        Assert.False(capturedRequest!.IsInteractiveQuality);

        var frameFromLegacyCaller = CreateValidFrame(width: 8, height: 8, itemIndices: new[] { 0 });
        control.SetScene3DShaderFrame(frameFromLegacyCaller);
        Assert.Same(frameFromLegacyCaller, control.TrySelectScene3DShaderFrameForComposite(view1, proj, eye1));
        Assert.Null(control.TrySelectScene3DShaderFrameForComposite(view2, proj, eye2));

        // 6) Clearing the frame returns null.
        control.SetScene3DShaderFrame(null);
        Assert.Null(control.TrySelectScene3DShaderFrameForComposite(view1, proj, eye1));
    }

    [Fact]
    public void ColdOneArgSetScene3DShaderFrame_AcceptsFirstMatchingFrameThenLocksPoseAgainstLaterCameraMove()
    {
        var control = CreateScene3DControl(out _, out _);
        var proj = new FreeFlyCameraState().ComputeProjectionMatrix(16f / 9f);
        var eye1 = new NVector3(0f, 1f, 6f);
        var view1 = NMatrix.CreateLookAt(eye1, NVector3.Zero, NVector3.UnitY);
        var eye2 = new NVector3(2f, 1f, 6f);
        var view2 = NMatrix.CreateLookAt(eye2, NVector3.Zero, NVector3.UnitY);

        var frame = CreateValidFrame(width: 4, height: 4, itemIndices: new[] { 0 });
        // Cold 1-arg call before any GL render or capture.
        control.SetScene3DShaderFrame(frame);

        // First composite accepts and stamps the pose.
        Assert.Same(frame, control.TrySelectScene3DShaderFrameForComposite(view1, proj, eye1));
        Assert.Same(frame, control.TrySelectScene3DShaderFrameForComposite(view1, proj, eye1));

        // Subsequent camera jump is rejected instead of ghosting the old frame.
        Assert.Null(control.TrySelectScene3DShaderFrameForComposite(view2, proj, eye2));
    }

    [Fact]
    public void SceneOcclusionVisibilitySnapshot_HandlesDenseAndOverflowIndicesAndValidatesMetadata()
    {
        var snapshotA = new Scene3DPreviewSnapshot { SceneTitle = "A" };
        var snapshotB = new Scene3DPreviewSnapshot { SceneTitle = "B" };
        var vp1 = NMatrix.CreateLookAt(new NVector3(0f, 2f, 10f), NVector3.Zero, NVector3.UnitY)
            * new FreeFlyCameraState().ComputeProjectionMatrix(16f / 9f);
        var vp2 = NMatrix.CreateLookAt(new NVector3(3f, 2f, 10f), NVector3.Zero, NVector3.UnitY)
            * new FreeFlyCameraState().ComputeProjectionMatrix(16f / 9f);

        int overflowIdx = (1 << 20) + 42;
        var vis = MeshPreviewControl.SceneOcclusionVisibilitySnapshot.Create(
            snapshotA,
            vp1,
            viewportWidth: 1280f,
            viewportHeight: 720f,
            meshVersion: 7,
            occludedItemIndices: new[] { -1, 0, 31, 32, 2824, 2824, overflowIdx });

        Assert.Equal(5, vis.OccludedCount);
        Assert.False(vis.IsOccluded(-1));
        Assert.True(vis.IsOccluded(0));
        Assert.False(vis.IsOccluded(1));
        Assert.True(vis.IsOccluded(31));
        Assert.True(vis.IsOccluded(32));
        Assert.True(vis.IsOccluded(2824));
        Assert.False(vis.IsOccluded(2823));
        Assert.True(vis.IsOccluded(overflowIdx));
        Assert.False(vis.IsOccluded(overflowIdx + 1));

        Assert.True(vis.Matches(snapshotA, vp1, 1280f, 720f, meshVersion: 7));
        Assert.True(vis.Matches(snapshotA, vp1, 1280.4f, 719.6f, meshVersion: 7));
        Assert.False(vis.Matches(snapshotB, vp1, 1280f, 720f, meshVersion: 7));
        Assert.False(vis.Matches(snapshotA, vp2, 1280f, 720f, meshVersion: 7));
        var slightlyMoved = vp1;
        slightlyMoved.M41 += 0.000001f;
        Assert.False(vis.Matches(snapshotA, slightlyMoved, 1280f, 720f, meshVersion: 7));
        Assert.False(vis.Matches(snapshotA, vp1, 1282f, 720f, meshVersion: 7));
        Assert.False(vis.Matches(snapshotA, vp1, 1280f, 720f, meshVersion: 8));
    }

    [Fact]
    public void CaptureScene3DShaderViewRequest_ReusesLockFreeOcclusionSnapshotWithoutUiThreadRasterization()
    {
        var control = CreateScene3DControl(out var snapshot, out var vm, itemCount: 64);
        vm.EnableOcclusionCulling = true;
        vm.EnableFrustumCulling = true;

        var proj = new FreeFlyCameraState().ComputeProjectionMatrix(1280f / 720f);
        var eye = new NVector3(0f, 0f, 15f);
        var view = NMatrix.CreateLookAt(eye, NVector3.Zero, NVector3.UnitY);
        var vp = view * proj;

        // Seed camera state as if GL rendered once.
        _ = control.TrySelectScene3DShaderFrameForComposite(view, proj, eye);

        // Give the control an occluder mesh so any accidental UI-thread rasterization would be detected.
        var visibility = GetPrivateField(control, "_visibility");
        var culler = Assert.IsType<Scene3DOcclusionCuller>(GetPrivateField(visibility!, "_culler"));
        var wallMesh = new Scene3DOccluderMesh(
            new[] { -2f, -2f, 0f, 2f, -2f, 0f, 2f, 2f, 0f, -2f, 2f, 0f },
            new[] { 0, 1, 2, 0, 2, 3 });
        SetPrivateField(control, "sceneOccluderMeshes", new Scene3DOccluderMesh?[] { wallMesh });
        Assert.Null(typeof(MeshPreviewControl).GetField("sceneOcclusionCullerLock", PrivateInstance));

        // 1) Without a published snapshot, CaptureScene3DShaderViewRequest falls back to frustum visibility
        //    and performs ZERO software rasterization on the UI thread.
        var noOcclusionReq = control.CaptureScene3DShaderViewRequest();
        Assert.NotNull(noOcclusionReq);
        Assert.Equal(64, noOcclusionReq!.Items.Count);
        Assert.Equal(1280, noOcclusionReq.PixelWidth);
        Assert.Equal(720, noOcclusionReq.PixelHeight);
        Assert.Equal(0, culler.RasterizedTriangleCount);

        // 2) Publish a lock-free occlusion snapshot marking even indices occluded.
        var occluded = new List<int>();
        for (int i = 0; i < 64; i += 2)
        {
            occluded.Add(i);
        }

        var published = MeshPreviewControl.SceneOcclusionVisibilitySnapshot.Create(
            snapshot,
            vp,
            viewportWidth: 1280f,
            viewportHeight: 720f,
            meshVersion: 0,
            occludedItemIndices: occluded);
        var beforePublication = control.SceneShaderDirtyVersion;
        control.PublishSceneOcclusionVisibilitySnapshot(published);
        Assert.True(control.SceneShaderDirtyVersion > beforePublication);
        var afterPublication = control.SceneShaderDirtyVersion;
        control.PublishSceneOcclusionVisibilitySnapshot(published);
        Assert.Equal(afterPublication, control.SceneShaderDirtyVersion);

        // Add a live transform override on item 0: overridden items bypass static occlusion culling.
        control.ApplyScene3DLiveTransformOverride(new Scene3DLiveTransformOverride(
            SourceFileName: "scene0.assets",
            GameObjectPathId: 1000,
            WorldMatrix: NMatrix.Identity,
            IsActive: true));

        var withOcclusionReq = control.CaptureScene3DShaderViewRequest();
        Assert.NotNull(withOcclusionReq);
        Assert.Equal(33, withOcclusionReq!.Items.Count(static x => !x.IsShadowOnlyCapture)); // 32 odd items + overridden item 0
        Assert.Equal(31, withOcclusionReq.Items.Count(static x => x.IsShadowOnlyCapture));  // 31 occluded opaque shadow casters
        Assert.Contains(withOcclusionReq.Items, static x => x.Item.Index == 0 && !x.IsShadowOnlyCapture);
        Assert.Contains(withOcclusionReq.Items, static x => x.Item.Index == 2 && x.IsShadowOnlyCapture && x.ViewDepth >= 1_000_000f);
        Assert.Contains(withOcclusionReq.Items, static x => x.Item.Index == 1 && !x.IsShadowOnlyCapture);
        vm.EnableShadows = false;
        var culled = control.CaptureScene3DShaderViewRequest()!;
        Assert.Equal(33, culled.Items.Count);
        var preparationOrder = Scene3DShaderWavePlanner.BuildPreparationOrder(snapshot, culled.Items);
        Assert.Equal(snapshot.Items.Count, preparationOrder.Count);
        Assert.Equal(culled.Items.Select(entry => entry.Item.Index).Order(),
            preparationOrder.Take(33).Select(item => item.Index).Order());
        Assert.Equal(snapshot.Items.Select(item => item.Index).Order(), preparationOrder.Select(item => item.Index).Order());
        Assert.Equal(snapshot.Items, Scene3DShaderWavePlanner.BuildPreparationOrder(snapshot, []));
        vm.EnableShadows = true;
        Assert.Equal(0, culler.RasterizedTriangleCount);

        // 3) Stale mesh version invalidates the published snapshot cleanly without rasterizing on the UI thread.
        SetPrivateField(control, "sceneOccluderMeshVersion", 1);
        var staleMeshReq = control.CaptureScene3DShaderViewRequest();
        Assert.NotNull(staleMeshReq);
        Assert.Equal(64, staleMeshReq!.Items.Count);
        Assert.Equal(0, culler.RasterizedTriangleCount);
    }

    [Fact]
    public void GlCompositeShadersAndPboPair_PreserveDepthPrecisionLinearityAndPingPongAlternation()
    {
        // GLES 3.0 (ANGLE) must declare highp sampler2D so R32F depth textures are never quantized to lowp.
        string glesHeader = MeshPreviewControl.BuildSceneShaderFragmentPrecisionHeader(isGlesContext: true);
        Assert.Contains("precision highp float;", glesHeader, StringComparison.Ordinal);
        Assert.Contains("precision highp sampler2D;", glesHeader, StringComparison.Ordinal);
        Assert.Equal(string.Empty, MeshPreviewControl.BuildSceneShaderFragmentPrecisionHeader(isGlesContext: false));

        // Opaque and transparent composite shaders guard NaN/out-of-range depth, flip V, write gl_FragDepth,
        // and perform zero redundant gamma/sRGB conversion.
        string opaqueFs = MeshPreviewControl.SceneShaderCompositeFragmentShaderSource;
        Assert.Contains("!(depth >= 0.0 && depth < 1.0)", opaqueFs, StringComparison.Ordinal);
        Assert.Contains("gl_FragDepth = depth;", opaqueFs, StringComparison.Ordinal);
        Assert.Contains("1.0 - vUv.y", opaqueFs, StringComparison.Ordinal);
        Assert.DoesNotContain("pow(", opaqueFs, StringComparison.Ordinal);

        string transparentFs = MeshPreviewControl.SceneShaderTransparentCompositeFragmentShaderSource;
        Assert.Contains("!(depth >= 0.0 && depth < 1.0)", transparentFs, StringComparison.Ordinal);
        Assert.Contains("gl_FragDepth = depth;", transparentFs, StringComparison.Ordinal);
        Assert.Contains("1.0 - vUv.y", transparentFs, StringComparison.Ordinal);
        Assert.DoesNotContain("pow(", transparentFs, StringComparison.Ordinal);

        // Ping-pong PBO pair strictly alternates between its two buffer handles.
        var pboPair = new MeshPreviewControl.SceneShaderPboPair { Pbo0 = 11, Pbo1 = 22 };
        Assert.Equal(11, pboPair.AdvanceAndGetBuffer());
        Assert.Equal(22, pboPair.AdvanceAndGetBuffer());
        Assert.Equal(11, pboPair.AdvanceAndGetBuffer());
        Assert.Equal(22, pboPair.AdvanceAndGetBuffer());
    }

    private static Scene3DShaderFrame CreateValidFrame(int width, int height, IEnumerable<int> itemIndices, bool includeTransparent = false)
    {
        int pixels = width * height;
        var rgba = new byte[pixels * 4];
        var depth = new float[pixels];
        Array.Fill(depth, 0.5f);
        byte[]? transRgba = includeTransparent ? new byte[pixels * 4] : null;
        float[]? transDepth = includeTransparent ? new float[pixels] : null;
        if (transDepth != null)
        {
            Array.Fill(transDepth, 0.4f);
        }

        return new Scene3DShaderFrame(width, height, rgba, depth, new HashSet<int>(itemIndices), transRgba, transDepth);
    }

    private static MeshPreviewControl CreateScene3DControl(
        out Scene3DPreviewSnapshot snapshot,
        out Scene3DPreviewViewModel vm,
        int itemCount = 4)
    {
        var uniqueMeshes = new List<Scene3DUniqueMesh>
        {
            new Scene3DUniqueMesh
            {
                MeshIndex = 0,
                LocalMin = new NVector3(-0.5f, -0.5f, -0.5f),
                LocalMax = new NVector3(0.5f, 0.5f, 0.5f)
            }
        };

        var items = new List<Scene3DRenderItem>(itemCount);
        for (int i = 0; i < itemCount; i++)
        {
            float x = ((i % 8) - 3.5f) * 1.2f;
            float y = ((i / 8) - 3.5f) * 1.2f;
            var pos = new NVector3(x, y, 0f);
            items.Add(new Scene3DRenderItem
            {
                Index = i,
                MeshIndex = 0,
                Name = $"Item_{i}",
                SourceFileName = "scene0.assets",
                GameObjectPathId = 1000 + i,
                IsActive = true,
                WorldMatrix = NMatrix.CreateTranslation(pos),
                WorldMin = pos - new NVector3(0.5f),
                WorldMax = pos + new NVector3(0.5f)
            });
        }

        snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "CompositeTestScene",
            BoundsMin = new NVector3(-10f, -10f, -10f),
            BoundsMax = new NVector3(10f, 10f, 10f),
            UniqueMeshes = uniqueMeshes,
            Items = items
        };

        vm = new Scene3DPreviewViewModel(isShaderViewAvailable: static () => true);
        vm.LoadSnapshot(snapshot);

        var control = new MeshPreviewControl();
        control.Arrange(new Rect(0, 0, 1280, 720));
        SetPrivateField(control, "isScene3DMode", true);
        SetPrivateField(control, "activeSceneSnapshot", snapshot);
        SetPrivateField(control, "activeSceneViewModel", vm);
        return control;
    }

    private static object? GetPrivateField(object target, string name)
    {
        var field = target.GetType().GetField(name, PrivateInstance);
        Assert.NotNull(field);
        return field!.GetValue(target);
    }

    private static void SetPrivateField(object target, string name, object? value)
    {
        var field = target.GetType().GetField(name, PrivateInstance);
        Assert.NotNull(field);
        field!.SetValue(target, value);
    }
}
