#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Xunit;

namespace AssetStudio.Tests;

using NumMat4 = System.Numerics.Matrix4x4;
using NumQuat = System.Numerics.Quaternion;
using NumVec3 = System.Numerics.Vector3;
using NumVec4 = System.Numerics.Vector4;

public sealed class Scene3DInteriorPickingAndLocalGlobalTransformTests
{
    [Fact]
    public void RayPicker_CameraInsideEnclosingHouseAabbWithoutTriangles_PicksInteriorPropInsteadOfHouse()
    {
        // Enclosing house AABB spans [-10, 10]^3 around camera at origin (0, 0, 0), with NO occluder mesh retained.
        var enclosingHouse = new Scene3DRenderItem
        {
            Index = 0,
            MeshIndex = 0,
            Name = "EnclosingHouse",
            WorldMatrix = NumMat4.Identity,
            WorldMin = new NumVec3(-10f, -10f, -10f),
            WorldMax = new NumVec3(10f, 10f, 10f)
        };

        var interiorChair = new Scene3DRenderItem
        {
            Index = 1,
            MeshIndex = 1,
            Name = "InteriorChair",
            WorldMatrix = NumMat4.CreateTranslation(0f, 0f, -3f),
            WorldMin = new NumVec3(-0.5f, -0.5f, -3.5f),
            WorldMax = new NumVec3(0.5f, 0.5f, -2.5f)
        };

        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "InteriorAabbPicking",
            Items = [enclosingHouse, interiorChair]
        };

        // Ray straight ahead from inside the house toward the chair MUST pick the chair, NOT the enclosing house!
        var hitChair = Scene3DRayPicker.PickClosestItem(
            NumVec3.Zero,
            new NumVec3(0f, 0f, -1f),
            snapshot);

        Assert.NotNull(hitChair);
        Assert.Same(interiorChair, hitChair!.Item);
        Assert.Equal(2.5f, hitChair.Distance, precision: 3);

        // Ray aimed away from the chair toward an empty wall falls back to the enclosing house cleanly.
        var hitWallFallback = Scene3DRayPicker.PickClosestItem(
            NumVec3.Zero,
            new NumVec3(1f, 0f, 0f),
            snapshot);

        Assert.NotNull(hitWallFallback);
        Assert.Same(enclosingHouse, hitWallFallback!.Item);
        Assert.Equal(10f, hitWallFallback.Distance, precision: 3);
    }

    [Fact]
    public void RayPicker_CameraInsideHollowRoomWithTriangles_SkipsInvisibleBackfaceAndPicksInteriorProp()
    {
        // Single-sided outer wall facing AWAY from camera (CW from +Z -> back-facing to ray moving along -Z) at z = -1.
        var backfaceWallMesh = new Scene3DOccluderMesh(
            positions:
            [
                -5f, -5f, 0f,
                -5f,  5f, 0f,
                 5f,  5f, 0f,
                 5f, -5f, 0f
            ],
            indices: [0, 1, 2, 0, 2, 3]);

        // Front-facing interior prop quad (CCW when viewed from +Z) behind the invisible backface at z = -3.
        var frontPropMesh = new Scene3DOccluderMesh(
            positions:
            [
                -1f, -1f, 0f,
                 1f, -1f, 0f,
                 1f,  1f, 0f,
                -1f,  1f, 0f
            ],
            indices: [0, 1, 2, 0, 2, 3]);

        var roomItem = new Scene3DRenderItem
        {
            Index = 0,
            MeshIndex = 0,
            Name = "SingleSidedHouseShell",
            IsDoubleSided = false,
            WorldMatrix = NumMat4.CreateTranslation(0f, 0f, -1f),
            WorldMin = new NumVec3(-5f, -5f, -1.1f),
            WorldMax = new NumVec3(5f, 5f, -0.9f)
        };

        var propItem = new Scene3DRenderItem
        {
            Index = 1,
            MeshIndex = 1,
            Name = "InteriorTable",
            IsDoubleSided = false,
            WorldMatrix = NumMat4.CreateTranslation(0f, 0f, -3f),
            WorldMin = new NumVec3(-1f, -1f, -3.1f),
            WorldMax = new NumVec3(1f, 1f, -2.9f)
        };

        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "InteriorTrianglePicking",
            Items = [roomItem, propItem]
        };

        var occluders = new Dictionary<int, Scene3DOccluderMesh>
        {
            [0] = backfaceWallMesh,
            [1] = frontPropMesh
        };

        var hit = Scene3DRayPicker.PickClosestItem(
            NumVec3.Zero,
            new NumVec3(0f, 0f, -1f),
            snapshot,
            occluderMeshesByMeshIndex: occluders);

        Assert.NotNull(hit);
        Assert.Same(propItem, hit!.Item);
        Assert.True(hit.UsedTriangleTest);
        Assert.Equal(3f, hit.Distance, precision: 3);
    }

    [Fact]
    public void GpuPick_CameraInsideHollowRoom_PicksExactInteriorPropFarWallAndEmptyWindow()
    {
        if (!ShaderPreviewRendererFactory.Default.IsAvailable)
        {
            return;
        }

        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer();

        // Hollow room enclosing the camera at (0, 0, 0), looking along -Z (RH -> Unity LH negates X only, preserving Z!):
        // - Far interior wall in front of camera at Unity z = -6 (RH z = -6), covering Unity x in [-6, 1] (leaving an open window for Unity x > 1).
        // - Near wall behind camera at Unity z = +4 (RH z = +4).
        var roomVerts = new[]
        {
            // Far interior wall at Unity z = -6: x in [-6, 1], y in [-4, 4]
            MakeVertex(-6f, -4f, -6f),
            MakeVertex( 1f, -4f, -6f),
            MakeVertex( 1f,  4f, -6f),
            MakeVertex(-6f,  4f, -6f),
            // Near wall behind camera at Unity z = +4
            MakeVertex(-6f, -4f,  4f),
            MakeVertex(-6f,  4f,  4f),
            MakeVertex( 6f,  4f,  4f),
            MakeVertex( 6f, -4f,  4f),
        };
        uint[] roomIndices =
        [
            0u, 1u, 2u, 0u, 2u, 3u,
            4u, 5u, 6u, 4u, 6u, 7u
        ];

        // Small interior prop centered at Unity (0, 0, -2.5) (RH (0, 0, -2.5)) in front of the camera
        var propVerts = new[]
        {
            MakeVertex(-0.5f, -0.5f, 0f),
            MakeVertex( 0.5f, -0.5f, 0f),
            MakeVertex( 0.5f,  0.5f, 0f),
            MakeVertex(-0.5f,  0.5f, 0f)
        };
        uint[] propIndices = [0u, 1u, 2u, 0u, 2u, 3u];

        renderer.AddMesh(0, roomVerts, roomIndices);
        renderer.AddMesh(1, propVerts, propIndices);

        const float width = 640f;
        const float height = 360f;
        var eyeRh = NumVec3.Zero;
        var viewRh = NumMat4.CreateLookAt(eyeRh, new NumVec3(0f, 0f, -1f), NumVec3.UnitY);
        var projGl = CreateOpenGlPerspective(width / height, 60f, 0.1f, 100f);

        var candidates = new List<Scene3DGpuPickCandidate>
        {
            new(ItemIndex: 100, MeshKey: 0, MaterialKey: 0, IsFallbackPbr: true, WorldUnity: NumMat4.Identity, FallbackDoubleSided: true),
            new(ItemIndex: 200, MeshKey: 1, MaterialKey: 0, IsFallbackPbr: true, WorldUnity: NumMat4.CreateTranslation(0f, 0f, -2.5f), FallbackDoubleSided: true)
        };

        // 1. Center pixel aims directly at the interior prop inside the room -> MUST pick item 200 at ~2.5m!
        var centerHit = renderer.PickItemAtPixel(
            candidates,
            clickX: width * 0.5f,
            clickY: height * 0.5f,
            viewportWidth: width,
            viewportHeight: height,
            viewRightHanded: viewRh,
            openGlProjection: projGl,
            eyeRightHanded: eyeRh,
            cameraNear: 0.1f,
            cameraFar: 100f);

        Assert.NotNull(centerHit);
        Assert.Equal(200, centerHit!.Value.ItemIndex);
        Assert.InRange(centerHit.Value.Distance, 2.3f, 2.7f);

        // 2. Pixel to the right of center (RH +X => Unity -X in [-6, 1] at z=-6, missing the prop) -> picks far room wall 100!
        var wallHit = renderer.PickItemAtPixel(
            candidates,
            clickX: width * 0.72f,
            clickY: height * 0.5f,
            viewportWidth: width,
            viewportHeight: height,
            viewRightHanded: viewRh,
            openGlProjection: projGl,
            eyeRightHanded: eyeRh,
            cameraNear: 0.1f,
            cameraFar: 100f);

        Assert.NotNull(wallHit);
        Assert.Equal(100, wallHit!.Value.ItemIndex);
        Assert.InRange(wallHit.Value.Distance, 5.5f, 7.2f);

        // 3. Pixel through the open window cutout on the left side of screen (RH -X => Unity +X > 1) -> authoritative miss!
        var windowMiss = renderer.PickItemAtPixel(
            candidates,
            clickX: width * 0.12f,
            clickY: height * 0.5f,
            viewportWidth: width,
            viewportHeight: height,
            viewRightHanded: viewRh,
            openGlProjection: projGl,
            eyeRightHanded: eyeRh,
            cameraNear: 0.1f,
            cameraFar: 100f);

        Assert.Null(windowMiss);
    }

    [Fact]
    public void SceneTransformEditorViewModel_LocalVsGlobalSpaceToggle_ConvertsAccuratelyUnderRotatedScaledParent()
    {
        // Parent positioned at (10, 2, -5), rotated +90 deg around Y, scaled uniformly by 2.
        var parentRot = SceneTransformEditorViewModel.EulerDegreesToQuaternion(0f, 90f, 0f);
        var parentWorldLH = Scene3DGizmoMath.BuildUnityLocalMatrixLH(
            new NumVec3(10f, 2f, -5f),
            parentRot,
            new NumVec3(2f, 2f, 2f));

        var initialLocalPos = new NumVec3(1f, 0.5f, 0f);
        var initialLocalRot = SceneTransformEditorViewModel.EulerDegreesToQuaternion(0f, 30f, 0f);
        var initialLocalScale = new NumVec3(1f, 1f, 1f);

        var vm = new SceneTransformEditorViewModel(
            objectName: "PivotProp",
            sourceFileName: "level0",
            gameObjectPathId: 10,
            transformPathId: 20,
            initialLocalPos: initialLocalPos,
            initialLocalRot: initialLocalRot,
            initialLocalScale: initialLocalScale,
            initialIsActive: true,
            initialLayer: 0,
            parentWorldMatrixLH: parentWorldLH);

        var initialWorldRH = vm.ComputeLiveWorldMatrixRH();

        // Toggling between Global (World) and Local multiple times MUST NOT modify or dirty local TRS.
        Assert.True(vm.IsGlobalSpace);
        Assert.Equal("Global Position", vm.PositionSectionTitle);
        Assert.Equal("Global Rotation (deg)", vm.RotationSectionTitle);
        Assert.Equal("Local Scale", vm.ScaleSectionTitle);

        vm.SetLocalSpaceCommand.Execute();
        Assert.True(vm.IsLocalSpace);
        Assert.Equal("Local Position", vm.PositionSectionTitle);
        Assert.Equal("Local Rotation (deg)", vm.RotationSectionTitle);
        Assert.Equal(0, vm.PendingChangeCount);
        Assert.Null(vm.BuildTransformEditSpec());
        Assert.Contains("Global:", vm.SecondarySpaceReadout, StringComparison.Ordinal);
        Assert.True(NumVec3.Distance(initialWorldRH.Translation, vm.ComputeLiveWorldMatrixRH().Translation) < 1e-4f);

        // Switch to Global space and edit Global Position to (20, 6, -9) and Global Rotation Y to 180 deg.
        vm.SetGlobalSpaceCommand.Execute();
        Assert.True(vm.IsGlobalSpace);
        Assert.Contains("Local:", vm.SecondarySpaceReadout, StringComparison.Ordinal);

        vm.ActivePositionXText = "20";
        vm.ActivePositionYText = "6";
        vm.ActivePositionZText = "-9";
        vm.ActiveRotationXText = "0";
        vm.ActiveRotationYText = "180";
        vm.ActiveRotationZText = "0";

        Assert.False(vm.HasValidationErrors);
        Assert.Equal(2, vm.PendingChangeCount);

        // Verify world position matches exact requested Global position (20, 6, -9) in LH => RH (-20, 6, -9).
        var liveGlobalPos = vm.CurrentGlobalPosition;
        Assert.Equal(20f, liveGlobalPos.X, precision: 3);
        Assert.Equal(6f, liveGlobalPos.Y, precision: 3);
        Assert.Equal(-9f, liveGlobalPos.Z, precision: 3);

        var liveWorldRH = vm.ComputeLiveWorldMatrixRH();
        Assert.Equal(-20f, liveWorldRH.M41, precision: 3);
        Assert.Equal(6f, liveWorldRH.M42, precision: 3);
        Assert.Equal(-9f, liveWorldRH.M43, precision: 3);

        // Verify Global rotation (0, 180, 0) under parent Y=+90 produced Local rotation Y=+90.
        var localEulerAfterGlobalEdit = SceneTransformEditorViewModel.QuaternionToEulerDegrees(vm.CurrentLocalRotation);
        Assert.Equal(0f, localEulerAfterGlobalEdit.X, precision: 2);
        Assert.Equal(90f, localEulerAfterGlobalEdit.Y, precision: 2);
        Assert.Equal(0f, localEulerAfterGlobalEdit.Z, precision: 2);

        // Switch back to Local space and verify ActivePosition/ActiveRotation now display exact local coordinates!
        vm.SetLocalSpaceCommand.Execute();
        Assert.Equal(vm.PositionXText, vm.ActivePositionXText);
        Assert.Equal(vm.RotationYText, vm.ActiveRotationYText);

        // Scale gizmo basis ALWAYS uses Local axes even when GizmoSpace is World/Global (matching Unity!).
        var rotatedWorldRH = NumMat4.CreateRotationY(MathF.PI * 0.25f) * NumMat4.CreateTranslation(3f, 1f, -2f);
        Scene3DGizmoMath.ComputeGizmoBasisRH(rotatedWorldRH, Scene3DGizmoSpace.World, Scene3DGizmoMode.Translate, out _, out var transX, out _, out _);
        Scene3DGizmoMath.ComputeGizmoBasisRH(rotatedWorldRH, Scene3DGizmoSpace.World, Scene3DGizmoMode.Scale, out _, out var scaleX, out _, out _);
        Assert.True(NumVec3.Distance(NumVec3.UnitX, transX) < 1e-4f);
        Assert.True(NumVec3.Distance(NumVec3.UnitX, scaleX) > 0.2f);
    }

    [Fact]
    public void MaterialEditorViewModel_LazyTexturePicker_PopulatesOnlyWhenOpenedAndSupportsAsyncTextureUpdate()
    {
        var texSnapshots = new List<MaterialEditorTextureSnapshot>();
        for (int i = 0; i < 12; i++)
        {
            texSnapshots.Add(new MaterialEditorTextureSnapshot(
                $"_TexSlot{i}",
                FileId: 0,
                PathId: i == 0 ? 1001L : 0L,
                Scale: new AssetStudio.Vector2(1f, 1f),
                Offset: new AssetStudio.Vector2(0f, 0f)));
        }

        var snapshot = new MaterialEditorSnapshot(
            MaterialName: "ComplexMat",
            PathId: 500L,
            Colors: Array.Empty<KeyValuePair<string, AssetStudio.Color>>(),
            Floats: Array.Empty<KeyValuePair<string, float>>(),
            Ints: Array.Empty<KeyValuePair<string, int>>(),
            Textures: texSnapshots,
            ValidKeywords: Array.Empty<string>(),
            ShaderFileId: 0,
            ShaderPathId: 0,
            CustomRenderQueue: 2000,
            EnableInstancingVariants: true,
            DoubleSidedGI: false,
            ShaderName: "Standard");

        var initialAssigned = new List<MaterialTextureChoice>
        {
            new("AlbedoTex", FileId: 0, PathId: 1001L, SourceFileLabel: "shared.assets")
        };

        var vm = new MaterialEditorViewModel(snapshot, initialAssigned);

        // No hidden picker should eagerly allocate UI-bound ActivePickerTextures on construction.
        Assert.All(vm.Textures, row => Assert.Empty(row.ActivePickerTextures));
        Assert.Equal("AlbedoTex", vm.Textures[0].ResolvedTextureName);

        // Background hydration adds 250 project textures without blocking or breaking existing rows.
        var fullChoices = new List<MaterialTextureChoice>(250) { initialAssigned[0] };
        for (int i = 1; i < 250; i++)
        {
            fullChoices.Add(new MaterialTextureChoice(
                string.Create(CultureInfo.InvariantCulture, $"ProjectTex_{i}"),
                FileId: 1,
                PathId: 2000L + i,
                SourceFileLabel: "textures.bundle"));
        }

        vm.UpdateAvailableTextures(fullChoices);
        Assert.All(vm.Textures, row => Assert.Empty(row.ActivePickerTextures));

        // Opening one slot's picker populates ActivePickerTextures on demand; closing clears it cleanly.
        vm.Textures[0].IsTexturePickerOpen = true;
        Assert.NotEmpty(vm.Textures[0].ActivePickerTextures);
        vm.Textures[0].IsTexturePickerOpen = false;
        Assert.Empty(vm.Textures[0].ActivePickerTextures);
    }

    [Fact]
    public async Task Scene3DShaderViewWorker_ScheduleInteractiveAsync_PreemptsQueuedBackgroundUploads()
    {
        var executionOrder = new List<string>();
        var firstUploadStarted = new ManualResetEventSlim(false);
        var releaseFirstUpload = new ManualResetEventSlim(false);

        using var worker = new Scene3DShaderViewWorker(
            rendererFactory: () => null!,
            uploadBudgetMs: 1000.0);

        var t1 = worker.EnqueueUploadAsync(_ =>
        {
            firstUploadStarted.Set();
            releaseFirstUpload.Wait(TimeSpan.FromSeconds(5));
            lock (executionOrder) executionOrder.Add("upload-1");
            return 1;
        });

        Assert.True(firstUploadStarted.Wait(TimeSpan.FromSeconds(5)));

        var t2 = worker.EnqueueUploadAsync(_ =>
        {
            lock (executionOrder) executionOrder.Add("upload-2");
            return 2;
        });

        var interactive = worker.ScheduleInteractiveAsync(_ =>
        {
            lock (executionOrder) executionOrder.Add("interactive-pick");
            return 42;
        });

        releaseFirstUpload.Set();
        Assert.Equal(42, await interactive);
        await Task.WhenAll(t1, t2);

        Assert.Equal(new[] { "upload-1", "interactive-pick", "upload-2" }, executionOrder);
    }

    private static ShaderPreviewRenderer.Vertex MakeVertex(float x, float y, float z) => new(
        Position: new NumVec4(x, y, z, 1f),
        Normal: new NumVec4(0f, 0f, -1f, 0f),
        Tangent: new NumVec4(1f, 0f, 0f, 1f),
        Color: NumVec4.One,
        Uv: NumVec4.Zero);

    private static NumMat4 CreateOpenGlPerspective(float aspect, float fovDegrees, float near, float far)
    {
        float yScale = 1f / MathF.Tan(fovDegrees * (MathF.PI / 180f) * 0.5f);
        float xScale = yScale / aspect;
        float invRange = 1f / (near - far);
        return new NumMat4(
            xScale, 0f, 0f, 0f,
            0f, yScale, 0f, 0f,
            0f, 0f, (far + near) * invRange, -1f,
            0f, 0f, (2f * far * near) * invRange, 0f);
    }
}
