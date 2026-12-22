#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Models;
using Xunit;

namespace AssetStudio.Tests;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Quaternion = System.Numerics.Quaternion;
using Vector3 = System.Numerics.Vector3;

public sealed class Scene3DWalkAvatarAndOverlaysTests
{
    private static Scene3DColliderIndex BuildMixedTestWorld()
    {
        using var builder = new Scene3DColliderIndexBuilder(16);

        // 1. Flat ground BoxCollider: y in [-1, 0], x in [-20, 20], z in [-20, 20]
        builder.AddBoxCollider(
            localCenter: new Vector3(0f, -0.5f, 0f),
            localHalfExtents: new Vector3(20f, 0.5f, 20f),
            worldMatrix: Matrix4x4.Identity,
            layer: 0, isActive: true, isTrigger: false, sourceItemIndex: 1);

        // 2. Rotated + non-uniformly scaled wall BoxCollider near x = 4
        var wallWorld = Matrix4x4.CreateScale(1f, 3f, 4f)
            * Matrix4x4.CreateRotationY(0.35f)
            * Matrix4x4.CreateTranslation(new Vector3(4.0f, 1.5f, 0f));
        builder.AddBoxCollider(Vector3.Zero, new Vector3(0.5f, 0.5f, 0.5f), wallWorld, 0, true, false, 2);

        // 3. SphereCollider at (-4, 1, 0), radius 1.0
        builder.AddSphereCollider(Vector3.Zero, 1.0f, Matrix4x4.CreateTranslation(new Vector3(-4f, 1f, 0f)), 0, true, false, 3);

        // 4. CapsuleCollider (vertical Y) at (0, 1.5, -5), r=0.5, h=3.0
        builder.AddCapsuleCollider(Vector3.Zero, 0.5f, 3.0f, 1, Matrix4x4.CreateTranslation(new Vector3(0f, 1.5f, -5f)), 0, true, false, 4);

        // 5. Concave / sloped ramp MeshCollider in z in [4, 10], rising from y=0 to y=1.5
        float[] rampVerts =
        [
            -2f, 0.0f, 4f,
             2f, 0.0f, 4f,
             2f, 1.5f, 10f,
            -2f, 1.5f, 10f
        ];
        int[] rampIdx = [0, 1, 2, 0, 2, 3];
        var meshBvh = CompactMeshColliderBvh.BuildFromRightHandedTriangles(rampVerts, rampIdx, floatStride: 3);
        Assert.NotNull(meshBvh);
        int bvhId = builder.RegisterMeshColliderBvh(meshBvh!);
        builder.AddMeshColliderInstance(bvhId, Matrix4x4.Identity, 0, true, false, false, 5);

        // 6. TerrainCollider (33x33 gentle hill) placed at world offset (+60, 0, 0) -> x in [28, 60], z in [0, 32]
        const int tw = 33, th = 33;
        var heights = new short[tw * th];
        var holes = new byte[(tw - 1) * (th - 1)];
        Array.Fill(holes, (byte)1);
        for (int gz = 0; gz < th; gz++)
        {
            for (int gx = 0; gx < tw; gx++)
            {
                float hill = 2.0f * MathF.Sin(gx * 0.2f) * MathF.Cos(gz * 0.2f) + 2.0f;
                heights[gz * tw + gx] = (short)Math.Clamp((int)MathF.Round(hill * 1000f), 0, 32000);
            }
        }
        // Punch a hole at cell (5, 5)
        holes[5 * (tw - 1) + 5] = 0;

        var terrainAsset = new Scene3DTerrainColliderAsset(heights, holes, tw, th, scaleX: 1f, scaleZ: 1f, heightUnit: 0.001f, thickness: 2f, copyIntoPool: true);
        int tId = builder.RegisterTerrainAsset(terrainAsset);
        builder.AddTerrainColliderInstance(tId, Matrix4x4.CreateTranslation(new Vector3(60f, 0f, 0f)), 0, true, false, 6);

        // 7. Trigger volume box (ignored by solid walk queries)
        builder.AddBoxCollider(Vector3.Zero, new Vector3(1f, 1f, 1f), Matrix4x4.CreateTranslation(new Vector3(0f, 1f, 0f)), 0, true, isTrigger: true, 7);

        return builder.Build();
    }

    [Fact]
    public void ColliderIndex_AllFiveShapes_RaycastAndContactsAndDisposeReleaseMemory()
    {
        using var index = BuildMixedTestWorld();
        Assert.Equal(7, index.ColliderCount);
        Assert.Equal(1, index.UniqueMeshColliderBvhCount);
        Assert.Equal(1, index.UniqueTerrainAssetCount);
        Assert.True(index.EstimatedRetainedBytes > 0);

        var solid = ColliderQueryFilter.SolidWalkDefault;

        // Box ground raycast (trigger at origin must be ignored)
        Assert.True(index.Raycast(new Vector3(0f, 5f, 0f), -Vector3.UnitY, 20f, out var hitGround, solid));
        Assert.Equal(Scene3DColliderShapeType.Box, hitGround.ShapeType);
        Assert.InRange(hitGround.Point.Y, -0.02f, 0.02f);
        Assert.True(hitGround.Normal.Y > 0.99f);

        // Trigger raycast included only when IncludeTriggers = true
        Assert.True(index.Raycast(new Vector3(0f, 5f, 0f), -Vector3.UnitY, 20f, out var hitTrigger, ColliderQueryFilter.All));
        Assert.InRange(hitTrigger.Point.Y, 1.95f, 2.05f);

        // Sphere raycast
        Assert.True(index.Raycast(new Vector3(-4f, 5f, 0f), -Vector3.UnitY, 10f, out var hitSphere, solid));
        Assert.Equal(Scene3DColliderShapeType.Sphere, hitSphere.ShapeType);
        Assert.InRange(hitSphere.Point.Y, 1.98f, 2.02f);

        // Capsule raycast
        Assert.True(index.Raycast(new Vector3(0f, 1.5f, -10f), Vector3.UnitZ, 10f, out var hitCapsule, solid));
        Assert.Equal(Scene3DColliderShapeType.Capsule, hitCapsule.ShapeType);
        Assert.InRange(hitCapsule.Point.Z, -5.52f, -5.48f);

        // MeshCollider raycast on ramp at z = 7 (halfway between z=4 y=0 and z=10 y=1.5 => y=0.75)
        Assert.True(index.Raycast(new Vector3(0f, 5f, 7f), -Vector3.UnitY, 10f, out var hitMesh, solid));
        Assert.Equal(Scene3DColliderShapeType.Mesh, hitMesh.ShapeType);
        Assert.InRange(hitMesh.Point.Y, 0.72f, 0.78f);

        // TerrainCollider O(1) height sample + raycast (world x = 50 -> local x = -10 -> gx = 10, gz = 10)
        var tWorldPos = new Vector3(50f, 10f, 10f);
        Assert.True(index.SampleTerrainHeight(tWorldPos, out float sampleY, out var sampleN, solid));
        Assert.True(sampleN.Y > 0.7f);
        Assert.True(index.Raycast(tWorldPos, -Vector3.UnitY, 20f, out var hitTerrain, solid));
        Assert.Equal(Scene3DColliderShapeType.Terrain, hitTerrain.ShapeType);
        Assert.InRange(hitTerrain.Point.Y, sampleY - 0.02f, sampleY + 0.02f);

        // Terrain hole cell (gx=5, gz=5 -> local x=-5.5, z=5.5 -> world x=54.5, z=5.5) must return false
        Assert.False(index.SampleTerrainHeight(new Vector3(54.5f, 10f, 5.5f), out _, out _, solid));

        // Capsule contact test against SphereCollider
        Span<ColliderContact> contacts = stackalloc ColliderContact[8];
        int cCount = index.ComputeCapsuleContacts(
            new Vector3(-4f, 2.2f, 0f),
            new Vector3(-4f, 3.0f, 0f),
            0.35f,
            contacts,
            solid);
        Assert.True(cCount >= 1);
        Assert.Equal(Scene3DColliderShapeType.Sphere, contacts[0].ShapeType);
        Assert.True(contacts[0].PenetrationDepth > 0.1f);

        // Dispose releases all retained buffers
        index.Dispose();
        Assert.True(index.IsDisposed);
        Assert.Equal(0L, index.EstimatedRetainedBytes);
        Assert.False(index.Raycast(new Vector3(0f, 5f, 0f), -Vector3.UnitY, 20f, out _, solid));
    }

    [Fact]
    public void ColliderIndex_BuildFromSnapshot_VisualMeshFallbackWhenZeroColliders()
    {
        // Build a snapshot with 1 visual floor quad and 0 explicit colliders
        float[] interleaved =
        [
            -5f, 0f, -5f, 0f, 1f, 0f, 0f, 0f,
             5f, 0f, -5f, 0f, 1f, 0f, 1f, 0f,
             5f, 0f,  5f, 0f, 1f, 0f, 1f, 1f,
            -5f, 0f,  5f, 0f, 1f, 0f, 0f, 1f
        ];
        int[] indices = [0, 2, 1, 0, 3, 2];
        var payload = new Scene3DMeshGeometryPayload
        {
            InterleavedPosNormUv = interleaved,
            Indices = indices,
            OccluderMesh = Scene3DOccluderMesh.FromInterleavedPosNormUv(interleaved, indices, 8)
        };
        var uMesh = new Scene3DUniqueMesh
        {
            MeshIndex = 0,
            Name = "VisualFloor",
            PreparedGeometry = payload,
            LocalMin = new Vector3(-5f, 0f, -5f),
            LocalMax = new Vector3(5f, 0f, 5f)
        };
        var item = new Scene3DRenderItem
        {
            Index = 0,
            MeshIndex = 0,
            Name = "VisualFloor",
            IsActive = true,
            IsCollider = false,
            WorldMatrix = Matrix4x4.Identity,
            WorldMin = new Vector3(-5f, 0f, -5f),
            WorldMax = new Vector3(5f, 0f, 5f)
        };
        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "NoColliderScene",
            UniqueMeshes = [uMesh],
            Items = [item],
            BoundsMin = new Vector3(-5f, 0f, -5f),
            BoundsMax = new Vector3(5f, 1f, 5f),
            FocusBoundsMin = new Vector3(-5f, 0f, -5f),
            FocusBoundsMax = new Vector3(5f, 1f, 5f),
            RendererItemCount = 1,
            ColliderItemCount = 0
        };

        using var noFallback = Scene3DColliderIndex.BuildFromSnapshot(snapshot, includeVisualMeshFallbackWhenNoColliders: false);
        Assert.Equal(0, noFallback.ColliderCount);

        using var withFallback = Scene3DColliderIndex.BuildFromSnapshot(snapshot, includeVisualMeshFallbackWhenNoColliders: true);
        Assert.Equal(1, withFallback.ColliderCount);
        Assert.True(withFallback.Raycast(new Vector3(0f, 3f, 0f), -Vector3.UnitY, 10f, out var hit, ColliderQueryFilter.SolidWalkDefault));
        Assert.InRange(hit.Point.Y, -0.02f, 0.02f);
    }

    [Fact]
    public void WalkController_GravityLandingJumpArcAndCoyoteTime()
    {
        using var builder = new Scene3DColliderIndexBuilder(4);
        builder.AddBoxCollider(new Vector3(0f, -0.5f, 0f), new Vector3(10f, 0.5f, 10f), Matrix4x4.Identity, 0, true, false, 0);
        using var index = builder.Build();

        var walk = new Scene3DWalkController();
        walk.Teleport(new Vector3(0f, 3.0f, 0f), yawRadians: 0f, pitchRadians: 0f);
        var filter = ColliderQueryFilter.SolidWalkDefault;
        var idle = new WalkInputState(0f, 0f);

        // Fall for 1.5s onto floor at Y=0
        for (int i = 0; i < 90; i++)
        {
            walk.Step(index, in idle, 1f / 60f, filter);
        }

        Assert.True(walk.IsGrounded);
        Assert.InRange(walk.FeetPosition.Y, -0.02f, 0.02f);

        // Jump and verify ballistic apex (~v^2/(2g) = 25 / 19.62 = ~1.27m)
        var jumpStart = new WalkInputState(0f, 0f, jumpPressed: true, jumpHeld: true);
        walk.Step(index, in jumpStart, 1f / 60f, filter);
        Assert.False(walk.IsGrounded);

        float maxY = walk.FeetPosition.Y;
        for (int i = 0; i < 90; i++)
        {
            walk.Step(index, in idle, 1f / 60f, filter);
            if (walk.FeetPosition.Y > maxY) maxY = walk.FeetPosition.Y;
        }

        Assert.InRange(maxY, 1.05f, 1.45f);
        Assert.True(walk.IsGrounded);
        Assert.InRange(walk.FeetPosition.Y, -0.02f, 0.02f);
    }

    [Fact]
    public void WalkController_WallSlideAndCornerAntiSnag()
    {
        using var builder = new Scene3DColliderIndexBuilder(4);
        // Floor
        builder.AddBoxCollider(new Vector3(0f, -0.5f, 0f), new Vector3(20f, 0.5f, 20f), Matrix4x4.Identity, 0, true, false, 0);
        // Angled wall along diagonal x + z = 3 (rotated 45 deg around Y)
        var angledWall = Matrix4x4.CreateRotationY(MathF.PI * 0.25f) * Matrix4x4.CreateTranslation(new Vector3(0f, 1.5f, 3.0f));
        builder.AddBoxCollider(Vector3.Zero, new Vector3(6f, 2f, 0.25f), angledWall, 0, true, false, 1);
        using var index = builder.Build();

        var walk = new Scene3DWalkController();
        walk.Teleport(new Vector3(0f, 0f, 0f), yawRadians: 0f, pitchRadians: 0f); // Forward = +Z
        var filter = ColliderQueryFilter.SolidWalkDefault;
        var forward = new WalkInputState(1f, 0f);

        for (int i = 0; i < 120; i++)
        {
            walk.Step(index, in forward, 1f / 60f, filter);
        }

        // Walking into a 45-degree wall should slide cleanly sideways along the wall instead of stopping dead or tunneling!
        // Wall front normal (pointing back toward origin) is (-sin(45), 0, -cos(45)), so signed distance along back normal
        // (+sin(45), 0, +cos(45)) from wall center (0, 1.5, 3) MUST remain negative (strictly in front of wall).
        float signedBehindWall = (walk.FeetPosition.X * MathF.Sin(MathF.PI * 0.25f))
            + ((walk.FeetPosition.Z - 3.0f) * MathF.Cos(MathF.PI * 0.25f));
        Assert.True(MathF.Abs(walk.FeetPosition.X) > 1.2f, $"Expected smooth wall-slide along X, got pos={walk.FeetPosition}");
        Assert.True(signedBehindWall < 0f, $"Avatar tunneled behind angled wall! signedBehind={signedBehindWall}, pos={walk.FeetPosition}");
        Assert.True(walk.IsGrounded);

        // Also test 90-degree corner crease (two perpendicular walls at x=12 and z=12) — must stay cleanly inside corner without NaN/tunnel
        using var cornerBuilder = new Scene3DColliderIndexBuilder(4);
        cornerBuilder.AddBoxCollider(new Vector3(0f, -0.5f, 0f), new Vector3(20f, 0.5f, 20f), Matrix4x4.Identity, 0, true, false, 0);
        cornerBuilder.AddBoxCollider(new Vector3(5.25f, 1.5f, 0f), new Vector3(0.25f, 2f, 10f), Matrix4x4.Identity, 0, true, false, 1);
        cornerBuilder.AddBoxCollider(new Vector3(0f, 1.5f, 5.25f), new Vector3(10f, 2f, 0.25f), Matrix4x4.Identity, 0, true, false, 2);
        using var cornerIndex = cornerBuilder.Build();

        walk.Teleport(new Vector3(3.5f, 0f, 3.5f), yawRadians: MathF.PI * 0.25f, pitchRadians: 0f); // Facing directly into corner (+X, +Z)
        for (int i = 0; i < 90; i++)
        {
            walk.Step(cornerIndex, in forward, 1f / 60f, filter);
        }
        Assert.True(float.IsFinite(walk.FeetPosition.X) && float.IsFinite(walk.FeetPosition.Z));
        Assert.True(walk.FeetPosition.X <= 4.70f, $"Avatar penetrated +X corner wall: {walk.FeetPosition}");
        Assert.True(walk.FeetPosition.Z <= 4.70f, $"Avatar penetrated +Z corner wall: {walk.FeetPosition}");
    }

    [Fact]
    public void WalkController_StairStepUpAcceptsSteppableAndRejectsTooTall()
    {
        using var builder = new Scene3DColliderIndexBuilder(8);
        // Floor
        builder.AddBoxCollider(new Vector3(0f, -0.5f, 0f), new Vector3(20f, 0.5f, 20f), Matrix4x4.Identity, 0, true, false, 0);
        // 3 stairs of height 0.25m each (<= StepOffset 0.35m) along +Z at z=2..4 with a top landing z=4..9
        builder.AddBoxCollider(new Vector3(0f, 0.125f, 2.5f), new Vector3(3f, 0.125f, 0.5f), Matrix4x4.Identity, 0, true, false, 1);
        builder.AddBoxCollider(new Vector3(0f, 0.25f, 3.5f), new Vector3(3f, 0.25f, 0.5f), Matrix4x4.Identity, 0, true, false, 2);
        builder.AddBoxCollider(new Vector3(0f, 0.375f, 6.5f), new Vector3(3f, 0.375f, 2.5f), Matrix4x4.Identity, 0, true, false, 3);
        // Too-tall wall of height 1.2m (> StepOffset 0.35m) at x = 8, z = 2.5
        builder.AddBoxCollider(new Vector3(8f, 0.6f, 2.5f), new Vector3(2f, 0.6f, 0.5f), Matrix4x4.Identity, 0, true, false, 4);
        using var index = builder.Build();

        var filter = ColliderQueryFilter.SolidWalkDefault;
        var walk = new Scene3DWalkController();
        walk.Teleport(new Vector3(0f, 0f, 0.5f), yawRadians: 0f, pitchRadians: 0f); // Forward = +Z
        var fwd = new WalkInputState(1f, 0f);

        for (int i = 0; i < 90; i++)
        {
            walk.Step(index, in fwd, 1f / 60f, filter);
        }

        // Climbed all 3 stairs up to y = 0.75m
        Assert.True(walk.FeetPosition.Z > 4.0f, $"Expected avatar to climb stairs past Z=4.0, got {walk.FeetPosition}");
        Assert.InRange(walk.FeetPosition.Y, 0.70f, 0.80f);

        // Now walk straight into 1.2m tall block -> must be blocked and NOT step up
        walk.Teleport(new Vector3(8f, 0f, 0.5f), yawRadians: 0f, pitchRadians: 0f);
        for (int i = 0; i < 90; i++)
        {
            walk.Step(index, in fwd, 1f / 60f, filter);
        }
        Assert.True(walk.FeetPosition.Z < 1.75f, $"Tall wall should block avatar, got {walk.FeetPosition}");
        Assert.InRange(walk.FeetPosition.Y, -0.02f, 0.05f);
    }

    [Fact]
    public void WalkController_SlopeLimitBlocksSteepRamp_AndDownhillStickStaysGrounded()
    {
        using var builder = new Scene3DColliderIndexBuilder(4);
        // Flat floor
        builder.AddBoxCollider(new Vector3(0f, -0.5f, 0f), new Vector3(30f, 0.5f, 30f), Matrix4x4.Identity, 0, true, false, 0);

        // Gentle 22-degree walkable ramp MeshCollider along +Z at x in [-3, 3], z in [2, 10], rising y = 0 -> 3.2
        float[] gentleVerts =
        [
            -3f, 0.0f,  2f,
             3f, 0.0f,  2f,
             3f, 3.2f, 10f,
            -3f, 3.2f, 10f
        ];
        int[] quadIdx = [0, 1, 2, 0, 2, 3];
        var gentleBvh = CompactMeshColliderBvh.BuildFromRightHandedTriangles(gentleVerts, quadIdx, floatStride: 3);
        int gId = builder.RegisterMeshColliderBvh(gentleBvh!);
        builder.AddMeshColliderInstance(gId, Matrix4x4.Identity, 0, true, false, false, 1);

        // Steep 65-degree unwalkable ramp MeshCollider along +Z at x in [8, 14], z in [2, 5], rising y = 0 -> 6.4
        float[] steepVerts =
        [
             8f, 0.0f, 2f,
            14f, 0.0f, 2f,
            14f, 6.4f, 5f,
             8f, 6.4f, 5f
        ];
        var steepBvh = CompactMeshColliderBvh.BuildFromRightHandedTriangles(steepVerts, quadIdx, floatStride: 3);
        int sId = builder.RegisterMeshColliderBvh(steepBvh!);
        builder.AddMeshColliderInstance(sId, Matrix4x4.Identity, 0, true, false, false, 2);
        using var index = builder.Build();

        var filter = ColliderQueryFilter.SolidWalkDefault;
        var walk = new Scene3DWalkController();
        var fwd = new WalkInputState(1f, 0f);

        // 1. Climb gentle 22-degree ramp smoothly
        walk.Teleport(new Vector3(0f, 0f, 1.0f), yawRadians: 0f, pitchRadians: 0f);
        for (int i = 0; i < 120; i++)
        {
            walk.Step(index, in fwd, 1f / 60f, filter);
        }
        Assert.True(walk.FeetPosition.Y > 1.8f, $"Expected avatar to walk up gentle ramp, got {walk.FeetPosition}");
        Assert.True(walk.IsGrounded);

        // 2. Walk back downhill along -Z and stay grounded (downhill ground stick!)
        walk.YawRadians = MathF.PI; // -Z
        int groundedTicks = 0;
        for (int i = 0; i < 60; i++)
        {
            walk.Step(index, in fwd, 1f / 60f, filter);
            if (walk.IsGrounded) groundedTicks++;
        }
        Assert.True(groundedTicks >= 50, $"Expected downhill ground stick to keep avatar grounded, got {groundedTicks}/60 ticks");

        // 3. Steep 65-degree ramp must reject climbing (avatar stays near base)
        walk.Teleport(new Vector3(11f, 0f, 0.5f), yawRadians: 0f, pitchRadians: 0f);
        for (int i = 0; i < 120; i++)
        {
            walk.Step(index, in fwd, 1f / 60f, filter);
        }
        Assert.True(walk.FeetPosition.Y < 0.8f, $"Expected 65-degree slope to block climbing, got {walk.FeetPosition}");
    }

    [Fact]
    public void WalkController_ThirdPersonSpringArmPullsForwardBeforeWall_AndFreeCamRoundTripPreservesPose()
    {
        using var builder = new Scene3DColliderIndexBuilder(4);
        builder.AddBoxCollider(new Vector3(0f, -0.5f, 0f), new Vector3(20f, 0.5f, 20f), Matrix4x4.Identity, 0, true, false, 0);
        // Solid wall directly behind avatar at z = -1.2 (thickness 0.4 -> front face at z = -1.0)
        builder.AddBoxCollider(new Vector3(0f, 2f, -1.2f), new Vector3(10f, 2f, 0.2f), Matrix4x4.Identity, 0, true, false, 1);
        using var index = builder.Build();

        var filter = ColliderQueryFilter.SolidWalkDefault;
        var walk = new Scene3DWalkController { IsThirdPerson = true };
        walk.Config.ThirdPersonDistance = 4.0f;
        walk.Teleport(new Vector3(0f, 0f, 0f), yawRadians: 0f, pitchRadians: 0f); // Looking +Z, camera wants to be at z = -4.0

        walk.ComputeCameraPose(index, filter, out var eye, out var target, out var fwd);
        Assert.True(fwd.Z > 0.99f);
        Assert.InRange(target.Z, -0.01f, 0.01f);
        // Camera MUST pull forward in front of the wall at z = -1.0 (never clip behind z = -1.0!)
        Assert.True(eye.Z > -1.0f, $"3rd-person spring-arm clipped behind wall! eye={eye}");

        // Round-trip Free Cam ↔ Walk preserves exact camera pose (1st-person)
        walk.IsThirdPerson = false;
        var freeCam = new FreeFlyCameraState
        {
            Position = new Vector3(2.5f, 3.2f, -4.1f),
            YawRadians = 1.23f,
            PitchRadians = -0.34f
        };
        walk.SyncFromFreeCamera(freeCam, null, filter);
        walk.SyncToFreeCamera(freeCam, null, filter);

        Assert.InRange(freeCam.Position.X, 2.499f, 2.501f);
        Assert.InRange(freeCam.Position.Y, 3.199f, 3.201f);
        Assert.InRange(freeCam.Position.Z, -4.101f, -4.099f);
        Assert.Equal(1.23f, freeCam.YawRadians, precision: 4);
        Assert.Equal(-0.34f, freeCam.PitchRadians, precision: 4);
    }

    [Fact]
    public void WalkController_ZeroHeapAllocationsPerTickInSteadyState()
    {
        using var index = BuildMixedTestWorld();
        var walk = new Scene3DWalkController { IsThirdPerson = true };
        walk.Teleport(new Vector3(0f, 0.05f, 0f), yawRadians: 0.25f, pitchRadians: -0.1f);
        var filter = ColliderQueryFilter.SolidWalkDefault;

        // Warmup JIT & settle grounded
        var moveInput = new WalkInputState(1f, 0.35f, sprintHeld: true);
        for (int i = 0; i < 200; i++)
        {
            walk.Step(index, in moveInput, 1f / 60f, filter);
            walk.ComputeCameraPose(index, filter, out _, out _, out _);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        const int ticks = 2000;
        for (int i = 0; i < ticks; i++)
        {
            walk.Step(index, in moveInput, 1f / 60f, filter);
            walk.ComputeCameraPose(index, filter, out _, out _, out _);
            _ = walk.ComputeAvatarWorldMatrix();
        }
        long after = GC.GetAllocatedBytesForCurrentThread();
        long allocated = after - before;

        Assert.Equal(0L, allocated);
    }

    [Fact]
    public void ProceduralCapsuleAvatarDescriptor_ValidGeometryAndSwappableContract()
    {
        IAvatarVisualDescriptor avatar = new ProceduralCapsuleAvatarDescriptor(0.35f, 1.75f);
        Assert.Equal("builtin.procedural-capsule", avatar.DescriptorId);
        Assert.True(avatar.VertexCount > 100);
        Assert.True(avatar.IndexCount >= 300);
        Assert.Equal(0, avatar.IndexCount % 3);

        int v1 = avatar.GeometryVersion;
        Assert.False(avatar.EnsureDimensions(0.35f, 1.75f));
        Assert.Equal(v1, avatar.GeometryVersion);

        Assert.True(avatar.EnsureDimensions(0.50f, 2.20f));
        Assert.Equal(v1 + 1, avatar.GeometryVersion);
        Assert.InRange(avatar.LocalBoundsMin.Y, -1e-4f, 1e-4f);
        Assert.InRange(avatar.LocalBoundsMax.Y, 2.19f, 2.21f);

        var verts = avatar.InterleavedPositionsAndNormals;
        for (int i = 0; i < verts.Length; i++)
        {
            Assert.True(float.IsFinite(verts[i]));
        }
        var indices = avatar.TriangleIndices;
        for (int i = 0; i < indices.Length; i++)
        {
            Assert.InRange(indices[i], 0, avatar.VertexCount - 1);
        }
    }

    [Fact]
    public void SpatialOverlays_ZeroBytesWhenOff_AndBuildsAllFourOverlayLayersCleanly()
    {
        using var index = BuildMixedTestWorld();
        var env = new Scene3DEnvironmentInfo
        {
            Cameras =
            [
                new Scene3DCameraInfo(
                    new Scene3DAssetRef("scene.assets", 10), "MainCamera",
                    new Vector3(0f, 2f, -8f), Vector3.UnitZ, Vector3.UnitY,
                    0.1f, 1000f, 60f, null, uint.MaxValue, true, true, false, null, null),
                new Scene3DCameraInfo(
                    new Scene3DAssetRef("scene.assets", 11), "OrthoCam",
                    new Vector3(5f, 5f, 0f), -Vector3.UnitX, Vector3.UnitY,
                    0.1f, 50f, 60f, 4f, uint.MaxValue, true, false, false, null, null)
            ],
            CameraVolumes = new Scene3DCameraVolumeStack(
                HdrGrading: true,
                InspectionGrading: null,
                Volumes:
                [
                    new Scene3DColorVolume(1f, 1.5f,
                        [new Scene3DVolumeCollider(new Vector3(1f, 1f, 1f), Quaternion.Identity, new Vector3(2f, 2f, 2f), 0f)],
                        0.5f, null, null, null),
                    new Scene3DColorVolume(1f, 0f, null, 0.2f, null, null, null) // Global volume
                ]),
            HdrpVolumes = new Scene3DHdrpVolumeStack(
                DefaultProfile: null,
                Volumes:
                [
                    new Scene3DHdrpVolume(IsGlobal: false, Priority: 1f, Weight: 1f, BlendDistance: 2f, Layer: 0,
                        Colliders: [new Scene3DVolumeCollider(new Vector3(-3f, 2f, 2f), Quaternion.Identity, Vector3.Zero, 3f)])
                ]),
            HeightFog = new Scene3DHeightFog(
                new Scene3DAssetRef("scene.assets", 20), 3000, null,
                [new Scene3DHeightFogVolume(new Scene3DVolumeCollider(Vector3.Zero, Quaternion.Identity, new Vector3(4f, 1f, 4f), 0f), 2f, new Dictionary<string, System.Numerics.Vector4>())])
        };

        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "OverlayTestScene",
            Environment = env,
            SceneLights =
            [
                new Scene3DLightInfo("Sun", LightType.Directional, new Vector3(0.4f, -0.8f, 0.4f), new Vector3(1f, 0.95f, 0.85f), 2f, 10f, true),
                new Scene3DLightInfo("Lamp", LightType.Point, new Vector3(2f, 3f, 1f), new Vector3(1f, 0.6f, 0.2f), 5f, 6f, true),
                new Scene3DLightInfo("Flashlight", LightType.Spot, new Vector3(-2f, 3f, -2f), new Vector3(0.4f, 0.8f, 1f), 4f, 10f, true, DirectionRH: -Vector3.UnitY, SpotAngle: 40f, InnerSpotAngle: 20f),
                new Scene3DLightInfo("Softbox", LightType.Area, new Vector3(0f, 4f, 3f), Vector3.One, 3f, 5f, true, DirectionRH: -Vector3.UnitY),
                new Scene3DLightInfo("CeilingDisc", LightType.Disc, new Vector3(3f, 4f, 3f), Vector3.One, 3f, 5f, true, DirectionRH: -Vector3.UnitY)
            ],
            FocusBoundsMin = new Vector3(-10f, 0f, -10f),
            FocusBoundsMax = new Vector3(10f, 5f, 10f)
        };

        using var overlay = new Scene3DSpatialOverlayBuffer();
        // OFF state -> 0 bytes, 0 segments, 0 vertices!
        overlay.Build(Scene3DSpatialOverlayFlags.None, snapshot, index);
        Assert.True(overlay.IsEmpty);
        Assert.Equal(0, overlay.TotalSegmentCount);
        Assert.Equal(0L, overlay.EstimatedRetainedBytes);

        // Turn ALL 4 layers ON
        var allFlags = Scene3DSpatialOverlayFlags.Colliders
            | Scene3DSpatialOverlayFlags.Volumes
            | Scene3DSpatialOverlayFlags.Cameras
            | Scene3DSpatialOverlayFlags.Lights;
        overlay.Build(allFlags, snapshot, index);

        Assert.True(overlay.ColliderSegmentCount > 50);
        Assert.True(overlay.VolumeSegmentCount > 30);
        Assert.True(overlay.CameraSegmentCount >= 30);
        Assert.True(overlay.LightSegmentCount > 60);
        Assert.Equal(
            overlay.ColliderSegmentCount + overlay.VolumeSegmentCount + overlay.CameraSegmentCount + overlay.LightSegmentCount,
            overlay.TotalSegmentCount);
        Assert.True(overlay.EstimatedRetainedBytes > 0);

        // Turn back OFF -> immediately releases pooled buffers to 0 retained bytes!
        overlay.Build(Scene3DSpatialOverlayFlags.None, snapshot, index);
        Assert.True(overlay.IsEmpty);
        Assert.Equal(0L, overlay.EstimatedRetainedBytes);
    }

    [Fact]
    public void MeshDebugAttributeBuffers_ExtractTangentsAndBoneWeightsAndReleasePool()
    {
        var mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
        mesh.m_VertexCount = 3;
        mesh.m_Tangents =
        [
             1f, 0f, 0f,  1f,
             0f, 1f, 0f, -1f,
             0f, 0f, 1f,  1f
        ];
        mesh.m_Skin =
        [
            new BoneWeights4 { boneIndex = [0, 1, 0, 0], weight = [0.75f, 0.25f, 0f, 0f] },
            new BoneWeights4 { boneIndex = [2, 0, 0, 0], weight = [1.0f, 0f, 0f, 0f] },
            new BoneWeights4 { boneIndex = [0, 0, 0, 0], weight = [0f, 0f, 0f, 0f] }
        ];

        using (var tanBuf = Scene3DMeshDebugAttributeBuffer.TryBuildTangentsFromUnityMesh(mesh))
        {
            Assert.NotNull(tanBuf);
            Assert.Equal(3, tanBuf!.VertexCount);
            var vals = tanBuf.Values;
            // Vertex 0: Unity (+1, 0, 0, +1) -> RH (-1, 0, 0, -1)
            Assert.Equal(-1f, vals[0], precision: 4);
            Assert.Equal(-1f, vals[3], precision: 4);
            // Vertex 1: Unity (0, +1, 0, -1) -> RH (0, +1, 0, +1)
            Assert.Equal(1f, vals[5], precision: 4);
            Assert.Equal(1f, vals[7], precision: 4);
            tanBuf.Dispose();
            Assert.Equal(0L, tanBuf.EstimatedRetainedBytes);
        }

        using (var boneBuf = Scene3DMeshDebugAttributeBuffer.TryBuildBoneWeightsFromUnityMesh(mesh))
        {
            Assert.NotNull(boneBuf);
            Assert.Equal(3, boneBuf!.VertexCount);
            var vals = boneBuf.Values;
            Assert.InRange(vals[3], 0.99f, 1.01f); // v0 weight sum = 1.0
            Assert.InRange(vals[7], 0.99f, 1.01f); // v1 weight sum = 1.0
            Assert.Equal(0f, vals[11]);            // v2 unskinned
            boneBuf.Dispose();
            Assert.Equal(0L, boneBuf.EstimatedRetainedBytes);
        }

        // Unskinned mesh returns null (zero bytes allocated!)
        mesh.m_Skin = null;
        Assert.Null(Scene3DMeshDebugAttributeBuffer.TryBuildBoneWeightsFromUnityMesh(mesh));
    }

    [Fact]
    public void Scene3DPreviewViewModel_WalkOverlaysAndMeshDebug_PureMvvmDefaultsAndReset()
    {
        var vm = new Scene3DPreviewViewModel(isShaderViewAvailable: () => false);

        // Defaults: Walk OFF, Overlays OFF, Mesh Debug OFF (0 overhead by default!)
        Assert.False(vm.IsWalkModeEnabled);
        Assert.True(vm.IsThirdPersonWalkCamera);
        Assert.False(vm.HasActiveSpatialOverlays);
        Assert.Equal(Scene3DSpatialOverlayFlags.None, vm.ActiveSpatialOverlayFlags);
        Assert.Equal(Scene3DMeshDebugMode.None, vm.MeshDebugMode);
        Assert.False(vm.IsMeshDebugModeActive);
        Assert.Equal(4, vm.MeshDebugModeOptions.Count);

        // Toggle Walk & perspective via Pure-MVVM commands
        Assert.True(vm.ToggleWalkModeCommand.CanExecute(null));
        vm.ToggleWalkModeCommand.Execute(null);
        Assert.True(vm.IsWalkModeEnabled);
        Assert.Contains("Walk 3rd-Person", vm.CameraModeBadgeText);

        Assert.True(vm.ToggleWalkPerspectiveCommand.CanExecute(null));
        vm.ToggleWalkPerspectiveCommand.Execute(null);
        Assert.False(vm.IsThirdPersonWalkCamera);
        Assert.Equal("1st Person", vm.WalkPerspectiveLabel);
        Assert.Contains("Walk 1st-Person", vm.CameraModeBadgeText);

        // Toggle spatial overlays & mesh debug mode
        vm.ShowColliderOverlay = true;
        vm.ShowLightOverlay = true;
        Assert.True(vm.HasActiveSpatialOverlays);
        Assert.Equal(Scene3DSpatialOverlayFlags.Colliders | Scene3DSpatialOverlayFlags.Lights, vm.ActiveSpatialOverlayFlags);

        vm.SelectedMeshDebugModeIndex = 2;
        Assert.Equal(Scene3DMeshDebugMode.Tangents, vm.MeshDebugMode);
        Assert.True(vm.IsMeshDebugModeActive);
        Assert.Contains("Tangents", vm.MeshDebugLegendText);

        // ClearScene resets Walk, Overlays, and Mesh Debug cleanly
        vm.ClearScene();
        Assert.False(vm.IsWalkModeEnabled);
        Assert.False(vm.HasActiveSpatialOverlays);
        Assert.Equal(Scene3DMeshDebugMode.None, vm.MeshDebugMode);
    }

    [Fact]
    public void Stress_TenThousandColliders_1025Terrain_100kTriMesh_FastBuildAndZeroAllocWalk()
    {
        const int primitiveCount = 10_000;
        const int terrainSize = 1025;
        const int gridSide = 224; // 224 * 224 * 2 = 100,352 triangles

        using var builder = new Scene3DColliderIndexBuilder(primitiveCount + 8);

        // 10,000 mixed Box/Sphere/Capsule colliders spread across a 500x500m map
        for (int i = 0; i < primitiveCount; i++)
        {
            float x = (i % 100) * 5.0f - 250f;
            float z = (i / 100) * 5.0f - 250f;
            var world = Matrix4x4.CreateTranslation(new Vector3(x, 1.0f, z));
            switch (i % 3)
            {
                case 0:
                    builder.AddBoxCollider(Vector3.Zero, new Vector3(0.6f, 1.0f, 0.6f), world, 0, true, false, i);
                    break;
                case 1:
                    builder.AddSphereCollider(Vector3.Zero, 0.7f, world, 0, true, false, i);
                    break;
                default:
                    builder.AddCapsuleCollider(Vector3.Zero, 0.4f, 1.8f, 1, world, 0, true, false, i);
                    break;
            }
        }

        // 1025 x 1025 TerrainCollider (1,050,625 height samples, ZERO tessellation!)
        var heights = new short[terrainSize * terrainSize];
        for (int gz = 0; gz < terrainSize; gz++)
        {
            int row = gz * terrainSize;
            for (int gx = 0; gx < terrainSize; gx++)
            {
                heights[row + gx] = (short)(500 + ((gx + gz) & 255));
            }
        }
        var terrainAsset = new Scene3DTerrainColliderAsset(heights, null, terrainSize, terrainSize, 0.5f, 0.5f, 0.002f, 2f, copyIntoPool: false);
        int tIdx = builder.RegisterTerrainAsset(terrainAsset);
        builder.AddTerrainColliderInstance(tIdx, Matrix4x4.CreateTranslation(new Vector3(256f, 0f, -256f)), 0, true, false, primitiveCount);

        // 100,352-triangle MeshCollider
        int vSide = gridSide + 1;
        var meshPos = new float[vSide * vSide * 3];
        for (int z = 0; z < vSide; z++)
        {
            for (int x = 0; x < vSide; x++)
            {
                int o = (z * vSide + x) * 3;
                meshPos[o + 0] = x * 0.25f;
                meshPos[o + 1] = 0.2f * MathF.Sin(x * 0.1f) * MathF.Cos(z * 0.1f);
                meshPos[o + 2] = z * 0.25f;
            }
        }
        var meshIdx = new int[gridSide * gridSide * 6];
        int cur = 0;
        for (int z = 0; z < gridSide; z++)
        {
            for (int x = 0; x < gridSide; x++)
            {
                int v00 = z * vSide + x;
                int v10 = v00 + 1;
                int v01 = v00 + vSide;
                int v11 = v01 + 1;
                meshIdx[cur++] = v00; meshIdx[cur++] = v10; meshIdx[cur++] = v11;
                meshIdx[cur++] = v00; meshIdx[cur++] = v11; meshIdx[cur++] = v01;
            }
        }

        var sw = Stopwatch.StartNew();
        var meshBvh = CompactMeshColliderBvh.BuildFromRightHandedTriangles(meshPos, meshIdx, floatStride: 3);
        Assert.NotNull(meshBvh);
        Assert.Equal(gridSide * gridSide * 2, meshBvh!.TriangleCount);
        int mId = builder.RegisterMeshColliderBvh(meshBvh);
        builder.AddMeshColliderInstance(mId, Matrix4x4.CreateTranslation(new Vector3(-30f, 3f, -30f)), 0, true, false, false, primitiveCount + 1);

        using var index = builder.Build();
        sw.Stop();

        Assert.Equal(primitiveCount + 2, index.ColliderCount);
        Assert.True(sw.ElapsedMilliseconds < 15_000, $"Stress index build unexpectedly slow: {sw.ElapsedMilliseconds} ms");

        // Zero-allocation walk loop across the 10k+ collider + 1025x1025 terrain + 100k-tri mesh stress world
        var walk = new Scene3DWalkController { IsThirdPerson = true };
        walk.Teleport(new Vector3(2f, 5f, 2f), yawRadians: 0.4f, pitchRadians: -0.1f);
        var filter = ColliderQueryFilter.SolidWalkDefault;
        var input = new WalkInputState(1f, 0.2f, sprintHeld: true);

        for (int i = 0; i < 120; i++)
        {
            walk.Step(index, in input, 1f / 60f, filter);
            walk.ComputeCameraPose(index, filter, out _, out _, out _);
        }

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        long startTs = Stopwatch.GetTimestamp();
        for (int i = 0; i < 1000; i++)
        {
            walk.Step(index, in input, 1f / 60f, filter);
            walk.ComputeCameraPose(index, filter, out _, out _, out _);
        }
        double elapsedMs = Stopwatch.GetElapsedTime(startTs).TotalMilliseconds;
        long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

        Assert.Equal(0L, allocDelta);
        // 1,000 ticks must easily exceed real-time 60 FPS (average < 1 ms/tick)
        Assert.True(elapsedMs < 1000.0, $"1000 stress walk ticks took {elapsedMs:F2} ms");

        index.Dispose();
        Assert.Equal(0L, index.EstimatedRetainedBytes);
    }

    [Fact]
    public void MeshDebugAttributes_CompactedSubMeshSlice_RemapsTangentsAndBoneWeightsBitExact()
    {
        // 12-vertex multi-submesh mesh where submesh 1 only uses 3 vertices [5, 7, 9] ->
        // Scene3DMeshGeometryBuilder.BuildFromMesh compacts the slice (3*4 < 12*3) in reversed RH order [5, 9, 7].
        const int totalVerts = 12;
        var mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
        typeof(Mesh).GetField("m_DataProcessed", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.SetValue(mesh, true);
        mesh.m_VertexCount = totalVerts;
        mesh.m_Vertices = new float[totalVerts * 3];
        mesh.m_Normals = new float[totalVerts * 3];
        mesh.m_Tangents = new float[totalVerts * 4];
        mesh.m_Skin = new BoneWeights4[totalVerts];

        for (int i = 0; i < totalVerts; i++)
        {
            mesh.m_Vertices[i * 3 + 0] = i * 1.0f;
            mesh.m_Vertices[i * 3 + 1] = (i % 3) * 0.5f;
            mesh.m_Vertices[i * 3 + 2] = (i / 3) * 1.0f;
            mesh.m_Normals[i * 3 + 0] = 0f;
            mesh.m_Normals[i * 3 + 1] = 1f;
            mesh.m_Normals[i * 3 + 2] = 0f;

            // Distinct unit tangent per vertex + alternating handedness
            float angle = i * 0.45f;
            mesh.m_Tangents[i * 4 + 0] = MathF.Cos(angle);
            mesh.m_Tangents[i * 4 + 1] = 0f;
            mesh.m_Tangents[i * 4 + 2] = MathF.Sin(angle);
            mesh.m_Tangents[i * 4 + 3] = (i % 2 == 0) ? 1f : -1f;

            mesh.m_Skin[i] = new BoneWeights4
            {
                weight = [1f, 0f, 0f, 0f],
                boneIndex = [i + 1, 0, 0, 0]
            };
        }

        // Submesh 0: [0,1,2], Submesh 1: [5,7,9] (compacted RH winding -> [5,9,7]), Submesh 2: [3,4,6]
        mesh.m_Indices = [0, 1, 2, 5, 7, 9, 3, 4, 6];
        mesh.m_SubMeshes =
        [
            new SubMesh { firstByte = 0, indexCount = 3, baseVertex = 0 },
            new SubMesh { firstByte = 6, indexCount = 3, baseVertex = 0 },
            new SubMesh { firstByte = 12, indexCount = 3, baseVertex = 0 }
        ];

        var payload = Scene3DMeshGeometryBuilder.BuildFromMesh(mesh, firstSubMesh: 1, subMeshCount: 1);
        int gpuVertexCount = payload.InterleavedPosNormUv.Length / Scene3DMeshGeometryBuilder.VertexFloatStride;
        Assert.Equal(3, gpuVertexCount);

        using var tanBuf = Scene3DMeshDebugAttributeBuffer.TryBuildTangentsFromUnityMesh(
            mesh, firstSubMesh: 1, subMeshCount: 1, expectedVertexCount: gpuVertexCount);
        Assert.NotNull(tanBuf);
        Assert.Equal(gpuVertexCount, tanBuf!.VertexCount);

        // Expected packed order matches reversed winding (i0=5, i2=9, i1=7)
        int[] expectedSrcVerts = [5, 9, 7];
        var tanVals = tanBuf.Values;
        for (int p = 0; p < expectedSrcVerts.Length; p++)
        {
            int src = expectedSrcVerts[p];
            float angle = src * 0.45f;
            float expTx = -MathF.Cos(angle);
            float expTz = MathF.Sin(angle);
            float expHand = (src % 2 == 0) ? -1f : 1f;
            Assert.InRange(tanVals[p * 4 + 0], expTx - 1e-4f, expTx + 1e-4f);
            Assert.InRange(tanVals[p * 4 + 2], expTz - 1e-4f, expTz + 1e-4f);
            Assert.Equal(expHand, tanVals[p * 4 + 3]);
        }

        using var boneBuf = Scene3DMeshDebugAttributeBuffer.TryBuildBoneWeightsFromUnityMesh(
            mesh, firstSubMesh: 1, subMeshCount: 1, expectedVertexCount: gpuVertexCount);
        Assert.NotNull(boneBuf);
        Assert.Equal(gpuVertexCount, boneBuf!.VertexCount);

        var boneVals = boneBuf.Values;
        for (int p = 0; p < expectedSrcVerts.Length; p++)
        {
            var expectedColor = Scene3DMeshDebugAttributeBuffer.BoneIndexToPaletteColor(expectedSrcVerts[p] + 1);
            Assert.InRange(boneVals[p * 4 + 0], expectedColor.X - 1e-4f, expectedColor.X + 1e-4f);
            Assert.InRange(boneVals[p * 4 + 1], expectedColor.Y - 1e-4f, expectedColor.Y + 1e-4f);
            Assert.InRange(boneVals[p * 4 + 2], expectedColor.Z - 1e-4f, expectedColor.Z + 1e-4f);
            Assert.Equal(1.0f, boneVals[p * 4 + 3], 3);
        }

        // Also verify explicit sourceVertexIndices span overload
        using var explicitTan = Scene3DMeshDebugAttributeBuffer.TryBuildTangentsFromUnityMesh(mesh, expectedSrcVerts);
        Assert.NotNull(explicitTan);
        Assert.Equal(3, explicitTan!.VertexCount);
        Assert.Equal(tanVals[4], explicitTan.Values[4], 5);
    }

    [Fact]
    public void MeshDebugAttributes_LazyLoadedFixtureMesh_RestoresUnprocessedStateAfterExtract()
    {
        string fixturePath = UnityFixtureCorpus.File("2022.3/fixture/StandaloneWindows64/lz4/fixture");
        using var am = new AssetsManager { LazyLoading = false, SpecifyUnityVersion = string.Empty };
        am.LoadFiles(fixturePath);

        int releasableMeshesChecked = 0;
        int extractedBuffers = 0;
        foreach (var sf in am.assetsFileList)
        {
            foreach (var obj in sf.Objects)
            {
                if (obj is not Mesh mesh || mesh.IsDataProcessed || !mesh.CanReleaseProcessedData)
                {
                    continue;
                }

                releasableMeshesChecked++;
                using (var tan = Scene3DMeshDebugAttributeBuffer.TryBuildTangentsFromUnityMesh(mesh))
                {
                    if (tan != null && tan.IsValid) extractedBuffers++;
                }
                Assert.False(mesh.IsDataProcessed, "TryBuildTangentsFromUnityMesh must release processed data on lazy meshes.");
                Assert.Equal(0L, mesh.EstimateProcessedByteSize());

                using (var bones = Scene3DMeshDebugAttributeBuffer.TryBuildBoneWeightsFromUnityMesh(mesh))
                {
                    if (bones != null && bones.IsValid) extractedBuffers++;
                }
                Assert.False(mesh.IsDataProcessed, "TryBuildBoneWeightsFromUnityMesh must release processed data on lazy meshes.");
                Assert.Equal(0L, mesh.EstimateProcessedByteSize());
            }
        }

        Assert.True(releasableMeshesChecked > 0, "Expected at least one lazy-releasable Mesh in fixture corpus.");
        Assert.True(extractedBuffers > 0, "Expected at least one Mesh debug attribute buffer to extract from fixture.");
    }

    [Fact]
    public void TerrainCollider_SampleTerrainHeightAndRaycastNormal_MatchUnderNonUniformScaleAndReflection()
    {
        // Linearly sloped heightfield: h(gx, gz) = 2000 + gx * 350 + gz * 220 -> strong non-vertical normal!
        const int w = 17;
        const int h = 17;
        var heights = new short[w * h];
        for (int gz = 0; gz < h; gz++)
        {
            for (int gx = 0; gx < w; gx++)
            {
                heights[gz * w + gx] = (short)(2000 + gx * 350 + gz * 220);
            }
        }

        Matrix4x4[] transforms =
        [
            Matrix4x4.CreateScale(3.5f, 0.4f, 1.25f) * Matrix4x4.CreateRotationY(0.35f) * Matrix4x4.CreateTranslation(new Vector3(5f, 2f, -3f)),
            Matrix4x4.CreateScale(-2.0f, 1.6f, 0.75f) * Matrix4x4.CreateTranslation(new Vector3(-10f, 1f, 4f))
        ];

        foreach (var world in transforms)
        {
            using var builder = new Scene3DColliderIndexBuilder(4);
            var terrain = new Scene3DTerrainColliderAsset(heights, null, w, h, scaleX: 1f, scaleZ: 1f, heightUnit: 0.002f, thickness: 2f, copyIntoPool: false);
            int tId = builder.RegisterTerrainAsset(terrain);
            builder.AddTerrainColliderInstance(tId, world, layer: 0, isActive: true, isTrigger: false, sourceItemIndex: 1);
            using var index = builder.Build();
            var filter = ColliderQueryFilter.SolidWalkDefault;

            // Pick an interior point of the terrain in local space -> transform to world space
            var localProbe = new Vector3(-8.3f, 0f, 7.6f);
            var worldProbe = Vector3.Transform(localProbe, world);

            bool sampled = index.SampleTerrainHeight(worldProbe, out float sampleY, out var sampleNormal, filter);
            Assert.True(sampled);

            bool rayHitOk = index.Raycast(
                new Vector3(worldProbe.X, sampleY + 25f, worldProbe.Z),
                -Vector3.UnitY,
                60f,
                out var rayHit,
                filter);
            Assert.True(rayHitOk);

            Assert.InRange(sampleY, rayHit.Point.Y - 1e-3f, rayHit.Point.Y + 1e-3f);
            float normalDot = Vector3.Dot(sampleNormal, rayHit.Normal);
            Assert.True(normalDot > 0.9999f, $"SampleTerrainHeight normal {sampleNormal} diverged from RaycastTerrain normal {rayHit.Normal} (dot={normalDot:F6})");

            // Verify true geometric orthogonality to scaled world surface tangents via finite differences
            const float eps = 0.05f;
            Assert.True(index.SampleTerrainHeight(worldProbe + new Vector3(eps, 0f, 0f), out float yPx, out _, filter));
            Assert.True(index.SampleTerrainHeight(worldProbe - new Vector3(eps, 0f, 0f), out float yMx, out _, filter));
            Assert.True(index.SampleTerrainHeight(worldProbe + new Vector3(0f, 0f, eps), out float yPz, out _, filter));
            Assert.True(index.SampleTerrainHeight(worldProbe - new Vector3(0f, 0f, eps), out float yMz, out _, filter));

            var tangentX = Vector3.Normalize(new Vector3(2f * eps, yPx - yMx, 0f));
            var tangentZ = Vector3.Normalize(new Vector3(0f, yPz - yMz, 2f * eps));
            Assert.True(MathF.Abs(Vector3.Dot(sampleNormal, tangentX)) < 1e-3f, $"Terrain normal not orthogonal to world X tangent: dot={Vector3.Dot(sampleNormal, tangentX)}");
            Assert.True(MathF.Abs(Vector3.Dot(sampleNormal, tangentZ)) < 1e-3f, $"Terrain normal not orthogonal to world Z tangent: dot={Vector3.Dot(sampleNormal, tangentZ)}");
        }
    }

    [Fact]
    public void WalkController_ThirdPersonSpringArm_InstantPullInAndSmoothRecovery_AndOrbitSyncRoundTrip()
    {
        using var builder = new Scene3DColliderIndexBuilder(4);
        builder.AddBoxCollider(new Vector3(0f, -0.5f, 0f), new Vector3(20f, 0.5f, 20f), Matrix4x4.Identity, 0, true, false, 1);
        // Solid wall right behind the avatar at z = -1.2 (surface at z = -1.0)
        builder.AddBoxCollider(Vector3.Zero, new Vector3(6f, 4f, 0.2f), Matrix4x4.CreateTranslation(new Vector3(0f, 2f, -1.2f)), 0, true, false, 2);
        using var index = builder.Build();
        var filter = ColliderQueryFilter.SolidWalkDefault;

        var walk = new Scene3DWalkController { IsThirdPerson = true };
        walk.Config.ThirdPersonDistance = 3.6f;
        walk.Teleport(new Vector3(0f, 0f, 0f), yawRadians: 0f, pitchRadians: 0f);
        // Land solidly on floor
        var idle = default(WalkInputState);
        for (int i = 0; i < 10; i++)
        {
            walk.Step(index, in idle, 1f / 60f, filter);
        }
        Assert.True(walk.IsGrounded);

        // 1) Wall behind avatar -> immediate pull-in (< 1.2m) so camera never clips behind wall
        walk.ComputeCameraPose(index, filter, out var eyeBlocked, out _, out _);
        float pulledInDist = walk.CurrentSpringArmDistance;
        Assert.True(pulledInDist < 1.2f, $"Expected immediate spring-arm pull-in < 1.2m, got {pulledInDist:F3}m");
        Assert.True(eyeBlocked.Z > -1.0f, $"Camera clipped behind wall: eye.Z={eyeBlocked.Z:F3}");

        // 2) Rotate 180° away from wall so view behind avatar (+Z) is now completely unobstructed.
        //    ComputeCameraPose alone must NOT snap back to 3.6m; recovery must happen smoothly across Step() ticks!
        walk.RotateLook(MathF.PI, 0f);
        walk.ComputeCameraPose(index, filter, out _, out _, out _);
        Assert.InRange(walk.CurrentSpringArmDistance, pulledInDist - 1e-4f, pulledInDist + 1e-4f);
        Assert.True(walk.IsPhysicsActive, "IsPhysicsActive should remain true while spring-arm is smoothly recovering.");

        // 3) Single tick expands partially (exponentially), NOT an instant snap
        walk.Step(index, in idle, 1f / 60f, filter);
        float afterOneTick = walk.CurrentSpringArmDistance;
        Assert.True(afterOneTick > pulledInDist + 0.1f && afterOneTick < 3.4f,
            $"Expected smooth partial expansion after 1 tick, got {afterOneTick:F3}m (from {pulledInDist:F3}m)");

        // 4) ~1 second of ticks smoothly converges to desired 3.6m and settles IsPhysicsActive to false
        for (int i = 0; i < 65; i++)
        {
            walk.Step(index, in idle, 1f / 60f, filter);
        }
        Assert.InRange(walk.CurrentSpringArmDistance, 3.55f, 3.61f);
        Assert.False(walk.IsPhysicsActive);

        // 5) Orbit Cam <-> Walk Mode exact pose preservation round-trip (both 1st-person and 3rd-person)
        foreach (bool thirdPerson in new[] { false, true })
        {
            var freeCam = new FreeFlyCameraState();
            var orbitTarget = new Vector3(12f, 3f, -7f);
            float orbitYaw = 0.85f;
            float orbitPitch = 0.32f;
            float orbitDist = 9.5f;

            float cosP = MathF.Cos(orbitPitch);
            var expectedOrbitEye = orbitTarget + new Vector3(
                MathF.Sin(orbitYaw) * cosP * orbitDist,
                MathF.Sin(orbitPitch) * orbitDist,
                MathF.Cos(orbitYaw) * cosP * orbitDist);
            var expectedOrbitFwd = Vector3.Normalize(orbitTarget - expectedOrbitEye);

            Scene3DWalkController.SyncFreeCameraFromOrbit(freeCam, orbitTarget, orbitYaw, orbitPitch, orbitDist);
            Assert.True(Vector3.Distance(expectedOrbitEye, freeCam.Position) < 1e-4f);
            Assert.True(Vector3.Dot(expectedOrbitFwd, freeCam.Forward) > 0.9999f);

            var orbitWalk = new Scene3DWalkController { IsThirdPerson = thirdPerson };
            orbitWalk.SyncFromFreeCamera(freeCam, null, filter, snapToGroundIfWithinProbe: false);
            orbitWalk.ComputeCameraPose(null, filter, out var walkEntryEye, out _, out var walkEntryFwd);
            Assert.True(Vector3.Distance(expectedOrbitEye, walkEntryEye) < 1e-3f,
                $"Orbit->Walk ({(thirdPerson ? "3rd" : "1st")}) entry eye jumped: {expectedOrbitEye} vs {walkEntryEye}");
            Assert.True(Vector3.Dot(expectedOrbitFwd, walkEntryFwd) > 0.9999f);

            // Walk somewhere else, rotate, then exit back to Orbit Cam
            orbitWalk.RotateLook(0.6f, -0.2f);
            orbitWalk.FeetPosition += new Vector3(4.5f, 1.2f, -3.0f);
            orbitWalk.ComputeCameraPose(null, filter, out var walkExitEye, out _, out var walkExitFwd);

            orbitWalk.SyncToFreeCamera(freeCam, null, filter);
            Scene3DWalkController.SyncOrbitFromFreeCamera(
                freeCam,
                thirdPerson ? orbitWalk.CurrentSpringArmDistance : orbitDist,
                out var outTarget,
                out float outYaw,
                out float outPitch,
                out float outDist);

            float outCosP = MathF.Cos(outPitch);
            var reconstructedEye = outTarget + new Vector3(
                MathF.Sin(outYaw) * outCosP * outDist,
                MathF.Sin(outPitch) * outDist,
                MathF.Cos(outYaw) * outCosP * outDist);
            var reconstructedFwd = Vector3.Normalize(outTarget - reconstructedEye);

            Assert.True(Vector3.Distance(walkExitEye, reconstructedEye) < 1e-3f,
                $"Walk->Orbit ({(thirdPerson ? "3rd" : "1st")}) exit eye snapped: {walkExitEye} vs {reconstructedEye}");
            Assert.True(Vector3.Dot(walkExitFwd, reconstructedFwd) > 0.9999f);
        }
    }

    [Fact]
    public void WalkController_ContinuousGravity_MidAirEntryEdgeGrazeAndLayerHide_NeverFloats()
    {
        // Verify upgraded responsive default physics tuning
        Assert.Equal(-18.0f, WalkAvatarConfig.Default.Gravity);
        Assert.Equal(6.8f, WalkAvatarConfig.Default.JumpSpeed);
        Assert.Equal(55.0f, WalkAvatarConfig.Default.SlopeLimitDegrees);

        using var builder = new Scene3DColliderIndexBuilder(4);
        // Flat floor on layer 0 at Y = 0
        builder.AddBoxCollider(new Vector3(0f, -0.5f, 0f), new Vector3(30f, 0.5f, 30f), Matrix4x4.Identity, layer: 0, isActive: true, isTrigger: false, sourceItemIndex: 1);
        // Elevated platform Y in [3.0, 3.4], X in [-3.0, 0.0], Z in [-3.0, 3.0]
        builder.AddBoxCollider(new Vector3(-1.5f, 3.2f, 0f), new Vector3(1.5f, 0.2f, 3.0f), Matrix4x4.Identity, layer: 0, isActive: true, isTrigger: false, sourceItemIndex: 2);
        using var index = builder.Build();
        var filter = ColliderQueryFilter.SolidWalkDefault;
        var idle = default(WalkInputState);

        // 1. Mid-air entry via SyncFromFreeCamera with ZERO WASD input falls immediately and lands on Y = 0
        var walkAir = new Scene3DWalkController { IsThirdPerson = false };
        var camAir = new FreeFlyCameraState { Position = new Vector3(6f, 6.0f + walkAir.Config.SafeEyeHeight(), 0f) };
        walkAir.SyncFromFreeCamera(camAir, index, filter, snapToGroundIfWithinProbe: false);
        Assert.False(walkAir.IsGrounded);
        Assert.True(walkAir.IsPhysicsActive);
        for (int i = 0; i < 120 && walkAir.IsPhysicsActive; i++)
        {
            walkAir.Step(index, in idle, 1f / 60f, filter);
        }
        Assert.True(walkAir.IsGrounded);
        Assert.InRange(walkAir.FeetPosition.Y, -0.03f, 0.03f);

        // 2. Edge-graze over empty air beside elevated platform lip must NOT hang floating
        var walkEdge = new Scene3DWalkController { IsThirdPerson = false };
        var camEdge = new FreeFlyCameraState { Position = new Vector3(0.31f, 3.22f + walkEdge.Config.SafeEyeHeight(), 0f) };
        walkEdge.SyncFromFreeCamera(camEdge, index, filter, snapToGroundIfWithinProbe: false);
        Assert.False(walkEdge.IsGrounded);
        Assert.True(walkEdge.IsPhysicsActive);
        for (int i = 0; i < 150 && walkEdge.IsPhysicsActive; i++)
        {
            walkEdge.Step(index, in idle, 1f / 60f, filter);
        }
        Assert.True(walkEdge.IsGrounded);
        Assert.InRange(walkEdge.FeetPosition.Y, -0.03f, 0.03f);

        // 3. Hiding ground layer while grounded + InvalidateGroundSupport drops avatar immediately without WASD
        var walkLayer = new Scene3DWalkController { IsThirdPerson = false };
        walkLayer.Teleport(new Vector3(6f, 0.01f, 0f), 0f, 0f);
        for (int i = 0; i < 20; i++) walkLayer.Step(index, in idle, 1f / 60f, filter);
        Assert.True(walkLayer.IsGrounded);

        var hiddenLayerFilter = new ColliderQueryFilter { LayerMask = 1u << 7, IncludeTriggers = false, IncludeInactive = false, IncludeVisualFallback = false };
        walkLayer.InvalidateGroundSupport();
        Assert.True(walkLayer.IsPhysicsActive);
        for (int i = 0; i < 30 && walkLayer.IsPhysicsActive; i++)
        {
            walkLayer.Step(index, in idle, 1f / 60f, hiddenLayerFilter);
        }
        Assert.False(walkLayer.IsGrounded);
        Assert.True(walkLayer.FeetPosition.Y < -1.0f, $"Avatar stayed floating after ground layer hide: Y={walkLayer.FeetPosition.Y:F3}");

        // RejectAllLayers also drops cleanly
        var walkReject = new Scene3DWalkController { IsThirdPerson = false };
        walkReject.Teleport(new Vector3(6f, 0.01f, 0f), 0f, 0f);
        for (int i = 0; i < 20; i++) walkReject.Step(index, in idle, 1f / 60f, filter);
        walkReject.InvalidateGroundSupport();
        var rejectAll = new ColliderQueryFilter { RejectAllLayers = true };
        for (int i = 0; i < 25; i++) walkReject.Step(index, in idle, 1f / 60f, rejectAll);
        Assert.True(walkReject.FeetPosition.Y < -0.5f);
    }

    [Fact]
    public void WalkController_CurvedMultiTriangleSlopes_FacetedRockSlide_SteepCliffGravity_AndSlopedStepUp()
    {
        var filter = ColliderQueryFilter.SolidWalkDefault;
        var fwd = new WalkInputState(1f, 0f);
        var idle = default(WalkInputState);

        // 1. Curved multi-triangle progressive ramp (35 -> 45 -> 52 deg with lateral curvature)
        {
            using var b = new Scene3DColliderIndexBuilder(8);
            b.AddBoxCollider(new Vector3(0f, -0.5f, 0f), new Vector3(30f, 0.5f, 30f), Matrix4x4.Identity, 0, true, false, 0);

            const int rows = 18;
            const int cols = 6;
            var verts = new float[(rows + 1) * (cols + 1) * 3];
            float y = 0f, z = 2.0f;
            for (int r = 0; r <= rows; r++)
            {
                if (r > 0)
                {
                    float deg = r <= 6 ? 35f : (r <= 12 ? 45f : 52f);
                    z += 0.5f;
                    y += 0.5f * MathF.Tan(deg * (MathF.PI / 180f));
                }
                for (int c = 0; c <= cols; c++)
                {
                    float u = (float)c / cols * 2f - 1f;
                    int o = (r * (cols + 1) + c) * 3;
                    verts[o + 0] = u * 4.0f;
                    verts[o + 1] = y + 0.12f * u * u;
                    verts[o + 2] = z;
                }
            }
            var tris = new int[rows * cols * 6];
            int k = 0;
            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    int v00 = r * (cols + 1) + c;
                    int v10 = v00 + 1;
                    int v01 = v00 + (cols + 1);
                    int v11 = v01 + 1;
                    tris[k++] = v00; tris[k++] = v10; tris[k++] = v11;
                    tris[k++] = v00; tris[k++] = v11; tris[k++] = v01;
                }
            }
            float rampTopY = y;
            int id = b.RegisterMeshColliderBvh(CompactMeshColliderBvh.BuildFromRightHandedTriangles(verts, tris, 3)!);
            b.AddMeshColliderInstance(id, Matrix4x4.Identity, 0, true, false, false, 1);
            using var idx = b.Build();

            var walk = new Scene3DWalkController { IsThirdPerson = false };
            walk.Teleport(new Vector3(0f, 0f, 0.8f), yawRadians: 0f, pitchRadians: 0f);
            float maxY = 0f;
            for (int t = 0; t < 240; t++)
            {
                walk.Step(idx, in fwd, 1f / 60f, filter);
                if (walk.FeetPosition.Y > maxY) maxY = walk.FeetPosition.Y;
            }
            Assert.True(maxY > rampTopY * 0.88f, $"Expected avatar to climb 35/45/52 deg curved multi-tri ramp (top={rampTopY:F2}m), reached maxY={maxY:F2}m");
        }

        // 2. Curved faceted steep rock wall (obtuse multi-triangle seams must slide cleanly, never freeze)
        {
            using var b = new Scene3DColliderIndexBuilder(8);
            b.AddBoxCollider(new Vector3(0f, -0.5f, 0f), new Vector3(30f, 0.5f, 30f), Matrix4x4.Identity, 0, true, false, 0);

            const int segs = 12;
            const float arcRadius = 7.0f;
            var verts = new float[(segs + 1) * 2 * 3];
            for (int s = 0; s <= segs; s++)
            {
                float angle = -0.35f + s * (12f * MathF.PI / 180f);
                float bx = MathF.Sin(angle) * arcRadius;
                float bz = MathF.Cos(angle) * arcRadius - 4.0f;
                float tx = bx + MathF.Sin(angle) * 0.8f;
                float tz = bz + MathF.Cos(angle) * 0.8f;
                int bOff = (s * 2 + 0) * 3;
                int tOff = (s * 2 + 1) * 3;
                verts[bOff + 0] = bx; verts[bOff + 1] = 0f; verts[bOff + 2] = bz;
                verts[tOff + 0] = tx; verts[tOff + 1] = 3.0f; verts[tOff + 2] = tz;
            }
            var tris = new int[segs * 6];
            int k = 0;
            for (int s = 0; s < segs; s++)
            {
                int b0 = s * 2, t0 = b0 + 1, b1 = b0 + 2, t1 = b0 + 3;
                tris[k++] = b0; tris[k++] = t0; tris[k++] = t1;
                tris[k++] = b0; tris[k++] = t1; tris[k++] = b1;
            }
            int id = b.RegisterMeshColliderBvh(CompactMeshColliderBvh.BuildFromRightHandedTriangles(verts, tris, 3)!);
            b.AddMeshColliderInstance(id, Matrix4x4.Identity, 0, true, false, false, 1);
            using var idx = b.Build();

            var walk = new Scene3DWalkController { IsThirdPerson = false };
            walk.Teleport(new Vector3(-1.5f, 0f, 1.8f), yawRadians: 0.72f, pitchRadians: 0f);
            var startPos = walk.FeetPosition;
            for (int t = 0; t < 150; t++)
            {
                walk.Step(idx, in fwd, 1f / 60f, filter);
            }
            float slideDist = Vector3.Distance(new Vector3(startPos.X, 0f, startPos.Z), new Vector3(walk.FeetPosition.X, 0f, walk.FeetPosition.Z));
            Assert.True(float.IsFinite(walk.FeetPosition.X) && float.IsFinite(walk.FeetPosition.Z));
            Assert.True(slideDist > 4.5f, $"Expected smooth multi-facet curved rock wall slide > 4.5m, got {slideDist:F3}m (end={walk.FeetPosition})");
        }

        // 3. 70-degree steep cliff: keeps IsPhysicsActive true, slides smoothly downhill, allows lateral strafe, blocks uphill climbing
        {
            using var b = new Scene3DColliderIndexBuilder(8);
            b.AddBoxCollider(new Vector3(0f, -0.5f, 0f), new Vector3(30f, 0.5f, 30f), Matrix4x4.Identity, 0, true, false, 0);
            float topY = 4.0f * MathF.Tan(70f * MathF.PI / 180f);
            float[] cliffVerts = [-8f, 0f, 2f, 8f, 0f, 2f, 8f, topY, 6f, -8f, topY, 6f];
            int[] cliffIdx = [0, 1, 2, 0, 2, 3];
            int id = b.RegisterMeshColliderBvh(CompactMeshColliderBvh.BuildFromRightHandedTriangles(cliffVerts, cliffIdx, 3)!);
            b.AddMeshColliderInstance(id, Matrix4x4.Identity, 0, true, false, false, 1);
            using var idx = b.Build();

            float zAtY55 = 2.0f + 5.5f / MathF.Tan(70f * MathF.PI / 180f);
            var walkSlide = new Scene3DWalkController { IsThirdPerson = false };
            walkSlide.Teleport(new Vector3(0f, 5.5f, zAtY55 - 0.36f), 0f, 0f);
            bool sawSteepActive = false;
            for (int t = 0; t < 180; t++)
            {
                walkSlide.Step(idx, in idle, 1f / 60f, filter);
                if (walkSlide.IsOnTooSteepSlope)
                {
                    Assert.True(walkSlide.IsPhysicsActive, "IsPhysicsActive MUST remain true while on a steep slope.");
                    sawSteepActive = true;
                }
                if (walkSlide.IsGrounded && walkSlide.FeetPosition.Y < 0.08f) break;
                Assert.True(walkSlide.IsPhysicsActive, $"Physics stopped while still elevated on cliff at Y={walkSlide.FeetPosition.Y:F3}");
            }
            Assert.True(sawSteepActive);
            Assert.True(walkSlide.IsGrounded && walkSlide.FeetPosition.Y < 0.08f);

            // Lateral strafe while sliding down steep cliff
            var walkStrafe = new Scene3DWalkController { IsThirdPerson = false };
            walkStrafe.Teleport(new Vector3(0f, 5.5f, zAtY55 - 0.36f), 0f, 0f);
            var strafeRight = new WalkInputState(0f, 1f);
            for (int t = 0; t < 90; t++) walkStrafe.Step(idx, in strafeRight, 1f / 60f, filter);
            Assert.True(MathF.Abs(walkStrafe.FeetPosition.X) > 1.5f);

            // Walking forward into 70-degree cliff from base cannot climb it
            var walkClimb = new Scene3DWalkController { IsThirdPerson = false };
            walkClimb.Teleport(new Vector3(0f, 0f, 0.5f), 0f, 0f);
            for (int t = 0; t < 120; t++) walkClimb.Step(idx, in fwd, 1f / 60f, filter);
            Assert.True(walkClimb.FeetPosition.Y < 0.6f, $"70-degree cliff must block climbing, got Y={walkClimb.FeetPosition.Y:F3}");
        }

        // 4. Sloped step-up: 0.22m vertical lip transitioning into a 28-degree walkable ramp
        {
            using var b = new Scene3DColliderIndexBuilder(8);
            b.AddBoxCollider(new Vector3(0f, -0.5f, 0f), new Vector3(20f, 0.5f, 20f), Matrix4x4.Identity, 0, true, false, 0);
            // Vertical riser + sloped walkable ramp starting at y = 0.22m, z = 2.0m rising to y = 2.4m at z = 6.0m
            float[] stepRampVerts =
            [
                -3f, 0.00f, 2.0f,  3f, 0.00f, 2.0f,  3f, 0.22f, 2.0f, -3f, 0.22f, 2.0f,
                -3f, 0.22f, 2.0f,  3f, 0.22f, 2.0f,  3f, 2.40f, 6.0f, -3f, 2.40f, 6.0f
            ];
            int[] stepRampIdx = [0, 1, 2, 0, 2, 3, 4, 5, 6, 4, 6, 7];
            int id = b.RegisterMeshColliderBvh(CompactMeshColliderBvh.BuildFromRightHandedTriangles(stepRampVerts, stepRampIdx, 3)!);
            b.AddMeshColliderInstance(id, Matrix4x4.Identity, 0, true, false, false, 1);
            using var idx = b.Build();

            var walk = new Scene3DWalkController { IsThirdPerson = false };
            walk.Teleport(new Vector3(0f, 0f, 0.8f), 0f, 0f);
            float maxStepRampY = 0f;
            for (int t = 0; t < 120; t++)
            {
                walk.Step(idx, in fwd, 1f / 60f, filter);
                if (walk.FeetPosition.Y > maxStepRampY) maxStepRampY = walk.FeetPosition.Y;
            }
            Assert.True(maxStepRampY > 2.0f, $"Expected avatar to step onto 0.22m sloped ramp lip and climb to top (~2.4m), reached maxY={maxStepRampY:F3}m (end={walk.FeetPosition})");
        }
    }

    [Fact]
    public void ColliderIndex_ProximityVisualMeshBubble_MemoryLessZeroAllocAndLazyMeshRelease()
    {
        // 1. 2,500-tile 200m x 200m visual mesh scene with 0 explicit colliders
        const int side = 50;
        const int instanceCount = side * side;
        float[] tileVerts =
        [
            -2f, 0f, -2f, 0f, 1f, 0f, 0f, 0f,
             2f, 0f, -2f, 0f, 1f, 0f, 1f, 0f,
             2f, 0f,  2f, 0f, 1f, 0f, 1f, 1f,
            -2f, 0f,  2f, 0f, 1f, 0f, 0f, 1f
        ];
        int[] tileIdx = [0, 2, 1, 0, 3, 2];
        var payload = new Scene3DMeshGeometryPayload
        {
            InterleavedPosNormUv = tileVerts,
            Indices = tileIdx,
            OccluderMesh = Scene3DOccluderMesh.FromInterleavedPosNormUv(tileVerts, tileIdx, 8)
        };
        var uMesh = new Scene3DUniqueMesh
        {
            MeshIndex = 0,
            Name = "VisualTile",
            PreparedGeometry = payload,
            LocalMin = new Vector3(-2f, 0f, -2f),
            LocalMax = new Vector3(2f, 0f, 2f)
        };
        var items = new List<Scene3DRenderItem>(instanceCount);
        for (int gz = 0; gz < side; gz++)
        {
            for (int gx = 0; gx < side; gx++)
            {
                float wx = (gx - side / 2) * 4f;
                float wz = (gz - side / 2) * 4f;
                items.Add(new Scene3DRenderItem
                {
                    Index = gz * side + gx,
                    MeshIndex = 0,
                    Name = $"Tile_{gx}_{gz}",
                    IsActive = true,
                    IsCollider = false,
                    WorldMatrix = Matrix4x4.CreateTranslation(new Vector3(wx, 0f, wz)),
                    WorldMin = new Vector3(wx - 2f, -0.05f, wz - 2f),
                    WorldMax = new Vector3(wx + 2f, 0.05f, wz + 2f)
                });
            }
        }
        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "LargeVisualTileMap",
            UniqueMeshes = [uMesh],
            Items = items,
            BoundsMin = new Vector3(-102f, -1f, -102f),
            BoundsMax = new Vector3(102f, 4f, 102f),
            FocusBoundsMin = new Vector3(-102f, -1f, -102f),
            FocusBoundsMax = new Vector3(102f, 4f, 102f),
            RendererItemCount = instanceCount,
            ColliderItemCount = 0
        };

        using var index = Scene3DColliderIndex.BuildFromSnapshot(snapshot, includeVisualMeshFallbackWhenNoColliders: false);
        Assert.Equal(0, index.ColliderCount);
        Assert.False(index.HasAnyColliders);
        Assert.Equal(0L, index.EstimatedRetainedBytes);

        // Activate 48m proximity bubble around origin
        Assert.True(index.NeedsVisualMeshBubbleUpdate(snapshot, Vector3.Zero, recenterThreshold: 16f));
        Assert.True(index.UpdateVisualMeshProximityBubble(snapshot, Vector3.Zero, bubbleRadius: 48f, recenterThreshold: 16f));
        Assert.True(index.HasVisualMeshProximityBubble);
        Assert.True(index.HasAnyColliders);
        Assert.Equal(0, index.ColliderCount); // Primary explicit collider count remains untouched for spatial overlay compatibility
        Assert.InRange(index.VisualMeshBubbleColliderCount, 400, 900); // Much less than 2,500 full-scene instances
        Assert.Equal(index.VisualMeshBubbleColliderCount, index.TotalEffectiveColliderCount);
        Assert.True(index.VisualMeshBubbleRetainedBytes > 0);
        Assert.False(index.NeedsVisualMeshBubbleUpdate(snapshot, new Vector3(5f, 0f, 5f), recenterThreshold: 16f));

        // Steady-state Walk inside the active bubble: strictly 0 B/tick GC allocation!
        var walk = new Scene3DWalkController { IsThirdPerson = true };
        walk.Teleport(new Vector3(0f, 1.0f, 0f), 0f, 0f);
        var filter = ColliderQueryFilter.SolidWalkDefault;
        var idle = default(WalkInputState);
        for (int i = 0; i < 60; i++) walk.Step(index, in idle, 1f / 60f, filter);
        Assert.True(walk.IsGrounded);
        Assert.InRange(walk.FeetPosition.Y, -0.05f, 0.05f);

        var orbitWalk = new WalkInputState(1f, 0f, deltaYawRadians: 0.05f);
        for (int i = 0; i < 60; i++)
        {
            walk.Step(index, in orbitWalk, 1f / 60f, filter);
            walk.ComputeCameraPose(index, filter, out _, out _, out _);
        }

        long alloc0 = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            Assert.False(index.NeedsVisualMeshBubbleUpdate(snapshot, walk.FeetPosition, recenterThreshold: 16f));
            walk.Step(index, in orbitWalk, 1f / 60f, filter);
            walk.ComputeCameraPose(index, filter, out _, out _, out _);
        }
        long allocDelta = GC.GetAllocatedBytesForCurrentThread() - alloc0;
        Assert.Equal(0L, allocDelta);
        Assert.True(walk.IsGrounded);

        // Moving > 16m triggers clean recenter
        var farPos = new Vector3(28f, 0f, 0f);
        Assert.True(index.NeedsVisualMeshBubbleUpdate(snapshot, farPos, recenterThreshold: 16f));
        Assert.True(index.UpdateVisualMeshProximityBubble(snapshot, farPos, bubbleRadius: 48f, recenterThreshold: 16f));
        Assert.True(index.Raycast(new Vector3(50f, 5f, 0f), -Vector3.UnitY, 10f, out var farHit, filter));
        Assert.InRange(farHit.Point.Y, -0.05f, 0.05f);

        // Toggle OFF immediately releases 100% of visual bubble buffers (0 bytes retained)
        index.ClearVisualMeshProximityBubble();
        Assert.False(index.HasVisualMeshProximityBubble);
        Assert.Equal(0, index.VisualMeshBubbleColliderCount);
        Assert.Equal(0L, index.VisualMeshBubbleRetainedBytes);
        Assert.Equal(0L, index.EstimatedRetainedBytes);

        // 2. Lazy fixture meshes MUST have Mesh.ReleaseProcessedData() restored after visual bubble extraction
        string fixturePath = UnityFixtureCorpus.File("2022.3/fixture/StandaloneWindows64/lz4/fixture");
        using var am = new AssetsManager { LazyLoading = false, SpecifyUnityVersion = string.Empty };
        am.LoadFiles(fixturePath);
        var lazyMeshes = new List<Mesh>();
        foreach (var sf in am.assetsFileList)
        {
            foreach (var obj in sf.Objects)
            {
                if (obj is Mesh m && !m.IsDataProcessed && m.CanReleaseProcessedData)
                {
                    lazyMeshes.Add(m);
                }
            }
        }
        Assert.True(lazyMeshes.Count > 0);
        var lazyUnique = new List<Scene3DUniqueMesh>(lazyMeshes.Count);
        var lazyItems = new List<Scene3DRenderItem>(lazyMeshes.Count);
        for (int i = 0; i < lazyMeshes.Count; i++)
        {
            lazyUnique.Add(new Scene3DUniqueMesh
            {
                MeshIndex = i,
                Name = lazyMeshes[i].m_Name ?? $"Lazy_{i}",
                SourceMesh = lazyMeshes[i],
                LocalMin = new Vector3(-2f),
                LocalMax = new Vector3(2f)
            });
            lazyItems.Add(new Scene3DRenderItem
            {
                Index = i,
                MeshIndex = i,
                Name = lazyMeshes[i].m_Name ?? $"Lazy_{i}",
                IsActive = true,
                IsCollider = false,
                WorldMatrix = Matrix4x4.CreateTranslation(new Vector3(i * 4f, 0f, 0f)),
                WorldMin = new Vector3(i * 4f - 2f, -2f, -2f),
                WorldMax = new Vector3(i * 4f + 2f, 2f, 2f)
            });
        }
        var lazySnap = new Scene3DPreviewSnapshot
        {
            SceneTitle = "LazyVisualFixture",
            UniqueMeshes = lazyUnique,
            Items = lazyItems,
            BoundsMin = new Vector3(-10f),
            BoundsMax = new Vector3(100f),
            FocusBoundsMin = new Vector3(-10f),
            FocusBoundsMax = new Vector3(100f),
            RendererItemCount = lazyItems.Count,
            ColliderItemCount = 0
        };
        using var lazyIdx = Scene3DColliderIndex.BuildFromSnapshot(lazySnap, includeVisualMeshFallbackWhenNoColliders: false);
        Assert.True(lazyIdx.UpdateVisualMeshProximityBubble(lazySnap, Vector3.Zero, bubbleRadius: 48f, recenterThreshold: 16f));
        Assert.Equal(lazyMeshes.Count, lazyIdx.VisualMeshBubbleColliderCount);
        foreach (var m in lazyMeshes)
        {
            Assert.False(m.IsDataProcessed, "Visual-mesh proximity collider extraction must restore lazy Mesh.ReleaseProcessedData().");
            Assert.Equal(0L, m.EstimateProcessedByteSize());
        }
    }

    [Fact]
    public void Scene3DPreviewViewModel_UseVisualMeshCollidersAndLayerMask_PureMvvm()
    {
        var vm = new Scene3DPreviewViewModel(isShaderViewAvailable: () => false);
        Assert.False(vm.UseVisualMeshColliders);
        Assert.Equal(uint.MaxValue, vm.VisibleLayerMask);
        Assert.False(vm.HasAllLayersHidden);

        int walkEvents = 0;
        int filterEvents = 0;
        vm.WalkSettingsChanged += () => walkEvents++;
        vm.FiltersChanged += () => filterEvents++;

        vm.UseVisualMeshColliders = true;
        Assert.True(vm.UseVisualMeshColliders);
        Assert.Equal(1, walkEvents);
        Assert.Equal(1, filterEvents);

        // Configure scene with two layers and verify zero-alloc cached VisibleLayerMask updates cleanly
        var snap = new Scene3DPreviewSnapshot
        {
            SceneTitle = "LayerMaskTest",
            Layers =
            [
                new SceneLayerSummary(0, "Default", 1),
                new SceneLayerSummary(3, "Terrain", 1)
            ],
            Items =
            [
                new Scene3DRenderItem { Index = 0, MeshIndex = -1, Name = "L0", Layer = 0, IsActive = true },
                new Scene3DRenderItem { Index = 1, MeshIndex = -1, Name = "L3", Layer = 3, IsActive = true }
            ]
        };
        vm.LoadSnapshot(snap);
        Assert.Equal(2, vm.LayerFilters.Count);
        Assert.Equal((1u << 0) | (1u << 3), vm.VisibleLayerMask);
        Assert.False(vm.HasAllLayersHidden);

        vm.LayerFilters[0].IsVisible = false;
        Assert.Equal(1u << 3, vm.VisibleLayerMask);
        Assert.False(vm.HasAllLayersHidden);

        vm.LayerFilters[1].IsVisible = false;
        Assert.Equal(0u, vm.VisibleLayerMask);
        Assert.True(vm.HasAllLayersHidden);

        vm.ClearScene();
        Assert.False(vm.UseVisualMeshColliders);
        Assert.Equal(uint.MaxValue, vm.VisibleLayerMask);
        Assert.False(vm.HasAllLayersHidden);
    }

    [Fact]
    public void WalkController_MeshColliderEdgeGraze_LowCeilingMeshShelf_AndDiagonal54DegCheckGroundSupport()
    {
        var filter = ColliderQueryFilter.SolidWalkDefault;
        var idle = default(WalkInputState);
        var fwd = new WalkInputState(1f, 0f);

        // 1. Horizontal MeshCollider platform edge-graze must NEVER hang floating in mid-air
        {
            using var b = new Scene3DColliderIndexBuilder(4);
            b.AddBoxCollider(new Vector3(0f, -0.5f, 0f), new Vector3(30f, 0.5f, 30f), Matrix4x4.Identity, 0, true, false, 0);
            float[] platVerts =
            [
                -3f, 3.4f, -3f,
                 0f, 3.4f, -3f,
                 0f, 3.4f,  3f,
                -3f, 3.4f,  3f
            ];
            int[] platIdx = [0, 2, 1, 0, 3, 2];
            int platId = b.RegisterMeshColliderBvh(CompactMeshColliderBvh.BuildFromRightHandedTriangles(platVerts, platIdx, 3)!);
            b.AddMeshColliderInstance(platId, Matrix4x4.Identity, 0, true, false, false, 1);
            using var idx = b.Build();

            foreach (var (spawnX, spawnFeetY) in new[] { (0.31f, 3.22f), (0.34f, 3.12f) })
            {
                var walk = new Scene3DWalkController { IsThirdPerson = false };
                var freeCam = new FreeFlyCameraState { Position = new Vector3(spawnX, spawnFeetY + walk.Config.SafeEyeHeight(), 0f) };
                walk.SyncFromFreeCamera(freeCam, idx, filter, snapToGroundIfWithinProbe: false);
                Assert.False(walk.IsGrounded);
                Assert.True(walk.IsPhysicsActive);
                for (int t = 0; t < 180 && walk.IsPhysicsActive; t++)
                {
                    walk.Step(idx, in idle, 1f / 60f, filter);
                }
                Assert.True(walk.IsGrounded, $"MeshCollider edge-graze ({spawnX}, {spawnFeetY}) failed to land on floor; pos={walk.FeetPosition}");
                Assert.InRange(walk.FeetPosition.Y, -0.04f, 0.04f);
            }
        }

        // 2. Low-ceiling horizontal MeshCollider shelf (floor Y=0, ceiling Y=1.90m, shelf Y=0.30m)
        //    must be blocked by TryStepUpStair headroom check — NEVER lift avatar into ceiling or float mid-air!
        {
            using var b = new Scene3DColliderIndexBuilder(6);
            b.AddBoxCollider(new Vector3(0f, -0.5f, 0f), new Vector3(20f, 0.5f, 20f), Matrix4x4.Identity, 0, true, false, 0);
            // Low ceiling bottom face at Y = 1.90m (0.15m headroom over 1.75m avatar)
            b.AddBoxCollider(new Vector3(0f, 2.40f, 0f), new Vector3(20f, 0.5f, 20f), Matrix4x4.Identity, 0, true, false, 1);
            // Thin horizontal MeshCollider shelf at Y = 0.30m, Z in [2, 6]
            float[] shelfVerts =
            [
                -4f, 0.30f, 2f,
                 4f, 0.30f, 2f,
                 4f, 0.30f, 6f,
                -4f, 0.30f, 6f
            ];
            int[] shelfIdx = [0, 2, 1, 0, 3, 2];
            int shelfId = b.RegisterMeshColliderBvh(CompactMeshColliderBvh.BuildFromRightHandedTriangles(shelfVerts, shelfIdx, 3)!);
            b.AddMeshColliderInstance(shelfId, Matrix4x4.Identity, 0, true, false, false, 2);
            using var idx = b.Build();

            var walk = new Scene3DWalkController { IsThirdPerson = false };
            walk.Teleport(new Vector3(0f, 0f, 0.5f), yawRadians: 0f, pitchRadians: 0f);
            float avatarHeight = walk.Config.SafeHeight();
            for (int t = 0; t < 120; t++)
            {
                walk.Step(idx, in fwd, 1f / 60f, filter);
                float headTopY = walk.FeetPosition.Y + avatarHeight;
                Assert.True(headTopY <= 1.905f, $"Low-ceiling MeshCollider shelf pushed avatar head into ceiling! headTopY={headTopY:F3}, pos={walk.FeetPosition}");
            }
            Assert.True(walk.IsGrounded);
            Assert.InRange(walk.FeetPosition.Y, -0.04f, 0.04f);
            Assert.True(walk.FeetPosition.Z < 1.75f, $"Low-ceiling shelf should block forward entry, got pos={walk.FeetPosition}");
        }

        // 3. CheckGroundSupport must return true when grounded on a diagonal 54-degree walkable ramp (<= 55 deg SlopeLimit)
        {
            using var b = new Scene3DColliderIndexBuilder(4);
            b.AddBoxCollider(new Vector3(0f, -0.5f, 0f), new Vector3(30f, 0.5f, 30f), Matrix4x4.Identity, 0, true, false, 0);
            float slopeRad = 54f * (MathF.PI / 180f);
            float topY = 6f * MathF.Tan(slopeRad);
            float[] rampVerts =
            [
                -4f, 0f,   2f,
                 4f, 0f,   2f,
                 4f, topY, 8f,
                -4f, topY, 8f
            ];
            int[] rampIdx = [0, 1, 2, 0, 2, 3];
            int rId = b.RegisterMeshColliderBvh(CompactMeshColliderBvh.BuildFromRightHandedTriangles(rampVerts, rampIdx, 3)!);
            // Rotate 45 deg around Y so the 54-degree ramp is diagonal in XZ!
            b.AddMeshColliderInstance(rId, Matrix4x4.CreateRotationY(MathF.PI * 0.25f), 0, true, false, false, 1);
            using var idx = b.Build();

            var walk = new Scene3DWalkController { IsThirdPerson = false };
            // Place avatar over middle of the rotated 54-deg ramp (local z=5 -> local y=3*tan(54°)=4.129m)
            var localMid = new Vector3(0f, 3f * MathF.Tan(slopeRad) + 0.5f, 5f);
            var worldMid = Vector3.Transform(localMid, Matrix4x4.CreateRotationY(MathF.PI * 0.25f));
            walk.Teleport(worldMid, yawRadians: MathF.PI * 0.25f, pitchRadians: 0f);
            for (int t = 0; t < 40; t++)
            {
                walk.Step(idx, in idle, 1f / 60f, filter);
            }
            Assert.True(walk.IsGrounded, $"Expected avatar to settle grounded on diagonal 54-deg ramp, pos={walk.FeetPosition}");
            Assert.InRange(walk.GroundNormal.Y, 0.575f, 0.61f);
            bool supported = walk.CheckGroundSupport(idx, filter, out var supportN, out _, out _);
            Assert.True(supported, $"CheckGroundSupport returned false on valid 54-deg walkable ramp (GroundNormal={walk.GroundNormal}, Feet={walk.FeetPosition})");
            Assert.True(supportN.Y >= walk.Config.SafeCosSlopeLimit());
        }
    }

    [Fact]
    public void VisualMeshOnlyMode_IgnoresGameColliders_ZeroAllocAndSkipNativeCollidersSavesRam()
    {
        float[] floorVerts =
        [
            -12f, 0f, -12f,  0f, 1f, 0f,  0f, 0f,
             12f, 0f, -12f,  0f, 1f, 0f,  1f, 0f,
             12f, 0f,  12f,  0f, 1f, 0f,  1f, 1f,
            -12f, 0f,  12f,  0f, 1f, 0f,  0f, 1f
        ];
        int[] floorIdx = [0, 2, 1, 0, 3, 2];
        var floorPayload = new Scene3DMeshGeometryPayload
        {
            InterleavedPosNormUv = floorVerts,
            Indices = floorIdx,
            OccluderMesh = Scene3DOccluderMesh.FromInterleavedPosNormUv(floorVerts, floorIdx, 8)
        };

        var wallGeom = new ColliderMeshGeometry
        {
            ColliderKind = ColliderKind.Box,
            Positions =
            [
                new AssetStudio.Vector3(-10f, 0f, -0.5f), new AssetStudio.Vector3(10f, 0f, -0.5f),
                new AssetStudio.Vector3(10f, 4f, -0.5f),  new AssetStudio.Vector3(-10f, 4f, -0.5f),
                new AssetStudio.Vector3(-10f, 0f,  0.5f), new AssetStudio.Vector3(10f, 0f,  0.5f),
                new AssetStudio.Vector3(10f, 4f,  0.5f),  new AssetStudio.Vector3(-10f, 4f,  0.5f)
            ],
            TriangleIndices = [0, 1, 2, 0, 2, 3]
        };

        var snap = new Scene3DPreviewSnapshot
        {
            SceneTitle = "VisualOnlyIgnoresGameColliders",
            UniqueMeshes =
            [
                new Scene3DUniqueMesh
                {
                    MeshIndex = 0,
                    Name = "VisualFloor",
                    PreparedGeometry = floorPayload,
                    LocalMin = new Vector3(-12f, -0.05f, -12f),
                    LocalMax = new Vector3(12f, 0.05f, 12f)
                },
                new Scene3DUniqueMesh
                {
                    MeshIndex = 1,
                    Name = "InvisibleGameWall",
                    ColliderGeometry = wallGeom,
                    LocalMin = new Vector3(-10f, 0f, -0.5f),
                    LocalMax = new Vector3(10f, 4f, 0.5f)
                }
            ],
            Items =
            [
                new Scene3DRenderItem
                {
                    Index = 0,
                    MeshIndex = 0,
                    Name = "VisualFloor",
                    Layer = 0,
                    IsActive = true,
                    IsCollider = false,
                    WorldMatrix = Matrix4x4.Identity,
                    WorldMin = new Vector3(-12f, -0.05f, -12f),
                    WorldMax = new Vector3(12f, 0.05f, 12f)
                },
                new Scene3DRenderItem
                {
                    Index = 1,
                    MeshIndex = 1,
                    Name = "InvisibleGameWall",
                    Layer = 0,
                    IsActive = true,
                    IsCollider = true,
                    ColliderKind = ColliderKind.Box,
                    ColliderGeometry = wallGeom,
                    WorldMatrix = Matrix4x4.CreateTranslation(new Vector3(0f, 0f, 3f)),
                    WorldMin = new Vector3(-10f, 0f, 2.5f),
                    WorldMax = new Vector3(10f, 4f, 3.5f)
                }
            ],
            BoundsMin = new Vector3(-12f, -1f, -12f),
            BoundsMax = new Vector3(12f, 5f, 12f),
            FocusBoundsMin = new Vector3(-12f, -1f, -12f),
            FocusBoundsMax = new Vector3(12f, 5f, 12f),
            RendererItemCount = 1,
            ColliderItemCount = 1
        };

        using (var fullIndex = Scene3DColliderIndex.BuildFromSnapshot(snap, includeVisualMeshFallbackWhenNoColliders: false))
        {
            Assert.Equal(1, fullIndex.ColliderCount);
            Assert.True(fullIndex.UpdateVisualMeshProximityBubble(snap, Vector3.Zero, bubbleRadius: 48f, recenterThreshold: 16f));
            Assert.Equal(1, fullIndex.VisualMeshBubbleColliderCount);

            Assert.True(fullIndex.Raycast(new Vector3(0f, 1f, 0f), Vector3.UnitZ, 6f, out var gameHit, ColliderQueryFilter.SolidWalkDefault));
            Assert.Equal(Scene3DColliderShapeType.Box, gameHit.ShapeType);
            Assert.InRange(gameHit.Point.Z, 2.45f, 2.55f);

            Assert.False(fullIndex.Raycast(new Vector3(0f, 1f, 0f), Vector3.UnitZ, 6f, out _, ColliderQueryFilter.VisualMeshOnlyDefault));
            Assert.True(fullIndex.Raycast(new Vector3(0f, 2f, 0f), -Vector3.UnitY, 5f, out var floorHit, ColliderQueryFilter.VisualMeshOnlyDefault));
            Assert.Equal(Scene3DColliderShapeType.Mesh, floorHit.ShapeType);
            Assert.InRange(floorHit.Point.Y, -0.02f, 0.02f);

            var walk = new Scene3DWalkController { IsThirdPerson = true };
            walk.Teleport(new Vector3(0f, 0.2f, 0f), yawRadians: 0f, pitchRadians: 0f);
            var fwd = new WalkInputState(1f, 0f);
            for (int t = 0; t < 120; t++)
            {
                walk.Step(fullIndex, in fwd, 1f / 60f, ColliderQueryFilter.VisualMeshOnlyDefault);
            }
            Assert.True(walk.IsGrounded);
            Assert.InRange(walk.FeetPosition.Y, -0.04f, 0.04f);
            Assert.True(walk.FeetPosition.Z > 6.0f, $"Visual-only Walk blocked by game collider: pos={walk.FeetPosition}");

            long alloc0 = GC.GetAllocatedBytesForCurrentThread();
            for (int t = 0; t < 300; t++)
            {
                walk.Step(fullIndex, in fwd, 1f / 60f, ColliderQueryFilter.VisualMeshOnlyDefault);
                walk.ComputeCameraPose(fullIndex, ColliderQueryFilter.VisualMeshOnlyDefault, out _, out _, out _);
            }
            Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - alloc0);
        }

        using (var visualOnlyIndex = Scene3DColliderIndex.BuildFromSnapshot(snap, includeVisualMeshFallbackWhenNoColliders: false, skipNativeColliders: true))
        {
            Assert.Equal(0, visualOnlyIndex.ColliderCount);
            Assert.Equal(0L, visualOnlyIndex.EstimatedRetainedBytes);
            Assert.True(visualOnlyIndex.UpdateVisualMeshProximityBubble(snap, Vector3.Zero, bubbleRadius: 48f, recenterThreshold: 16f));
            Assert.Equal(1, visualOnlyIndex.VisualMeshBubbleColliderCount);
            Assert.True(visualOnlyIndex.Raycast(new Vector3(0f, 2f, 0f), -Vector3.UnitY, 5f, out var hit, ColliderQueryFilter.VisualMeshOnlyDefault));
            Assert.InRange(hit.Point.Y, -0.02f, 0.02f);

            visualOnlyIndex.ClearVisualMeshProximityBubble();
            Assert.Equal(0L, visualOnlyIndex.EstimatedRetainedBytes);
        }
    }

    [Fact]
    public void WalkModeEntry_FiresFiltersChangedBeforeWalkModeChanged_AndOverlaysRespectLayerFilter()
    {
        var vm = new Scene3DPreviewViewModel(isShaderViewAvailable: () => true);
        var order = new List<string>(4);
        vm.FiltersChanged += () => order.Add("FiltersChanged");
        vm.WalkModeChanged += enabled => order.Add($"WalkModeChanged:{enabled}");

        vm.IsWalkModeEnabled = true;
        Assert.Equal(["FiltersChanged", "WalkModeChanged:True"], order);

        order.Clear();
        vm.IsWalkModeEnabled = false;
        Assert.Equal(["FiltersChanged", "WalkModeChanged:False"], order);

        using var b = new Scene3DColliderIndexBuilder(4);
        b.AddBoxCollider(Vector3.Zero, new Vector3(1f, 1f, 1f), Matrix4x4.Identity, layer: 0, isActive: true, isTrigger: false, sourceItemIndex: 0);
        b.AddBoxCollider(new Vector3(5f, 0f, 0f), new Vector3(1f, 1f, 1f), Matrix4x4.Identity, layer: 4, isActive: true, isTrigger: false, sourceItemIndex: 1);
        using var idx = b.Build();

        using var overlay = new Scene3DSpatialOverlayBuffer();
        overlay.Build(Scene3DSpatialOverlayFlags.Colliders, snapshot: null, colliderIndex: idx, visibleLayerMask: uint.MaxValue);
        Assert.Equal(24, overlay.ColliderSegmentCount);

        overlay.Build(Scene3DSpatialOverlayFlags.Colliders, snapshot: null, colliderIndex: idx, visibleLayerMask: 1u << 0);
        Assert.Equal(12, overlay.ColliderSegmentCount);

        overlay.Build(Scene3DSpatialOverlayFlags.Colliders, snapshot: null, colliderIndex: idx, visibleLayerMask: 0u, rejectAllLayers: true);
        Assert.Equal(0, overlay.ColliderSegmentCount);
        Assert.Equal(0L, overlay.EstimatedRetainedBytes);
    }

    [Fact]
    public void WalkController_ThirdPersonMouseLookDirection_HorizontalRightAndVerticalUp()
    {
        var walk = new Scene3DWalkController { IsThirdPerson = true };
        walk.Teleport(Vector3.Zero, yawRadians: 0f, pitchRadians: 0f);
        var initialRight = walk.HorizontalRight;

        walk.RotateLook(deltaYawRadians: -0.25f, deltaPitchRadians: 0f);
        Assert.True(Vector3.Dot(walk.CameraForward, initialRight) > 0.2f,
            $"Expected CameraForward to turn right, got fwd={walk.CameraForward}, right={initialRight}");

        walk.RotateLook(deltaYawRadians: 0f, deltaPitchRadians: 0.20f);
        Assert.True(walk.CameraForward.Y > 0.15f,
            $"Expected CameraForward to pitch up, got fwd={walk.CameraForward}");
    }

    private static CompactMeshColliderBvh BuildSubdividedWallMesh(
        float xMin, float xMax, float yMin, float yMax, float z, int cols, int rows)
    {
        var verts = new List<float>((cols + 1) * (rows + 1) * 3);
        var indices = new List<int>(cols * rows * 6);
        for (int r = 0; r <= rows; r++)
        {
            float y = yMin + (yMax - yMin) * r / rows;
            for (int c = 0; c <= cols; c++)
            {
                float x = xMin + (xMax - xMin) * c / cols;
                verts.Add(x);
                verts.Add(y);
                verts.Add(z);
            }
        }
        int stride = cols + 1;
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                int i00 = r * stride + c;
                int i10 = i00 + 1;
                int i01 = i00 + stride;
                int i11 = i01 + 1;
                indices.Add(i00); indices.Add(i10); indices.Add(i11);
                indices.Add(i00); indices.Add(i11); indices.Add(i01);
            }
        }
        var bvh = CompactMeshColliderBvh.BuildFromRightHandedTriangles(
            System.Runtime.InteropServices.CollectionsMarshal.AsSpan(verts),
            System.Runtime.InteropServices.CollectionsMarshal.AsSpan(indices),
            floatStride: 3);
        Assert.NotNull(bvh);
        return bvh!;
    }

    [Fact]
    public void WalkController_FrontalCollision_BoxDenseMeshAndThinMesh_NeverKnocksBackOrReversesVelocity()
    {
        var filter = ColliderQueryFilter.SolidWalkDefault;
        var fwd = new WalkInputState(1f, 0f);
        var sprintFwd = new WalkInputState(1f, 0f, sprintHeld: true);

        // 1. Thick BoxCollider wall at z = 3.0 (front face at z = 2.75)
        {
            using var b = new Scene3DColliderIndexBuilder(4);
            b.AddBoxCollider(new Vector3(0f, -0.5f, 0f), new Vector3(20f, 0.5f, 20f), Matrix4x4.Identity, 0, true, false, 0);
            b.AddBoxCollider(new Vector3(0f, 1.5f, 3.0f), new Vector3(6f, 2f, 0.25f), Matrix4x4.Identity, 0, true, false, 1);
            using var idx = b.Build();
            AssertFrontalNoKnockback(idx, filter, fwd, sprintFwd, wallFaceZ: 2.75f, "BoxWall");
        }

        // 2. Dense multi-triangle MeshCollider wall at z = 3.0 (8x4 grid = 64 triangles at identical plane)
        {
            using var b = new Scene3DColliderIndexBuilder(4);
            b.AddBoxCollider(new Vector3(0f, -0.5f, 0f), new Vector3(20f, 0.5f, 20f), Matrix4x4.Identity, 0, true, false, 0);
            int mId = b.RegisterMeshColliderBvh(BuildSubdividedWallMesh(-6f, 6f, 0f, 4f, 3.0f, cols: 8, rows: 4));
            b.AddMeshColliderInstance(mId, Matrix4x4.Identity, 0, true, false, false, 1);
            using var idx = b.Build();
            AssertFrontalNoKnockback(idx, filter, fwd, sprintFwd, wallFaceZ: 3.0f, "DenseMeshWall");
        }

        // 3. Thin single-plane MeshCollider wall (2 triangles, zero thickness) at z = 3.0, including extreme sprint speed
        {
            using var b = new Scene3DColliderIndexBuilder(4);
            b.AddBoxCollider(new Vector3(0f, -0.5f, 0f), new Vector3(20f, 0.5f, 20f), Matrix4x4.Identity, 0, true, false, 0);
            int mId = b.RegisterMeshColliderBvh(BuildSubdividedWallMesh(-6f, 6f, 0f, 4f, 3.0f, cols: 1, rows: 1));
            b.AddMeshColliderInstance(mId, Matrix4x4.Identity, 0, true, false, false, 1);
            using var idx = b.Build();
            AssertFrontalNoKnockback(idx, filter, fwd, sprintFwd, wallFaceZ: 3.0f, "ThinMeshWall");

            // High-speed sprint against thin wall must never tunnel to Z > 3.0
            var fast = new Scene3DWalkController { IsThirdPerson = false };
            fast.Config.WalkSpeed = 40f;
            fast.Config.SprintMultiplier = 2.5f; // 100 m/s
            fast.Teleport(new Vector3(0f, 0f, 1.0f), yawRadians: 0f, pitchRadians: 0f);
            for (int t = 0; t < 40; t++)
            {
                fast.Step(idx, in sprintFwd, 0.05f, filter);
                Assert.True(fast.FeetPosition.Z <= 3.0f - fast.Config.SafeRadius() + 0.02f,
                    $"High-speed thin wall tunnel at t={t}: pos={fast.FeetPosition}");
                Assert.True(fast.Velocity.Z >= -1e-4f,
                    $"High-speed thin wall reverse velocity at t={t}: vel={fast.Velocity}");
            }
        }

        // 4. Overlapping BoxCollider + 2 dense MeshColliders at the same wall plane (simulates explicit + visual fallback overlap)
        {
            using var b = new Scene3DColliderIndexBuilder(6);
            b.AddBoxCollider(new Vector3(0f, -0.5f, 0f), new Vector3(20f, 0.5f, 20f), Matrix4x4.Identity, 0, true, false, 0);
            b.AddBoxCollider(new Vector3(0f, 1.5f, 3.25f), new Vector3(6f, 2f, 0.25f), Matrix4x4.Identity, 0, true, false, 1);
            int m1 = b.RegisterMeshColliderBvh(BuildSubdividedWallMesh(-6f, 6f, 0f, 4f, 3.0f, cols: 8, rows: 4));
            b.AddMeshColliderInstance(m1, Matrix4x4.Identity, 0, true, false, false, 2);
            b.AddMeshColliderInstance(m1, Matrix4x4.Identity, 0, true, false, true, 3);
            using var idx = b.Build();
            AssertFrontalNoKnockback(idx, filter, fwd, sprintFwd, wallFaceZ: 3.0f, "OverlappingBoxAndMeshes");
        }

        static void AssertFrontalNoKnockback(
            Scene3DColliderIndex idx,
            ColliderQueryFilter filter,
            WalkInputState fwd,
            WalkInputState sprintFwd,
            float wallFaceZ,
            string label)
        {
            var walk = new Scene3DWalkController { IsThirdPerson = false };
            walk.Teleport(new Vector3(0f, 0f, 1.5f), yawRadians: 0f, pitchRadians: 0f);
            float maxZ = walk.FeetPosition.Z;
            float r = walk.Config.SafeRadius();
            float expectedStopZ = wallFaceZ - r;

            for (int t = 0; t < 180; t++)
            {
                float prevZ = walk.FeetPosition.Z;
                var input = t < 90 ? fwd : sprintFwd;
                walk.Step(idx, in input, 1f / 60f, filter);
                float z = walk.FeetPosition.Z;

                Assert.True(float.IsFinite(z) && float.IsFinite(walk.Velocity.Z), $"{label}: non-finite state at t={t}");
                Assert.True(z <= expectedStopZ + 0.02f, $"{label}: penetrated wall at t={t}: z={z:F4} > {expectedStopZ:F4}");
                Assert.True(z >= prevZ - 0.005f, $"{label}: knocked backward at t={t}: prevZ={prevZ:F4} -> z={z:F4}");
                Assert.True(walk.Velocity.Z >= -1e-4f, $"{label}: negative reverse velocity at t={t}: vel={walk.Velocity}");
                if (z > maxZ) maxZ = z;
            }

            Assert.InRange(maxZ, expectedStopZ - 0.05f, expectedStopZ + 0.02f);

            // Releasing movement while flush against the wall must stay put (zero recoil).
            float releaseZ = walk.FeetPosition.Z;
            var idle = default(WalkInputState);
            for (int t = 0; t < 30; t++)
            {
                walk.Step(idx, in idle, 1f / 60f, filter);
                Assert.InRange(walk.FeetPosition.Z, releaseZ - 0.005f, expectedStopZ + 0.02f);
                Assert.True(MathF.Abs(walk.Velocity.Z) <= 1e-3f, $"{label}: recoil velocity on release: {walk.Velocity}");
            }
        }
    }

    [Fact]
    public void WalkController_DiagonalSlideAndCorners_SmoothWithNoKnockbackOrTunnel()
    {
        var filter = ColliderQueryFilter.SolidWalkDefault;
        var fwd = new WalkInputState(1f, 0f);

        // 1. Diagonal slide along a dense multi-triangle MeshCollider wall (x = 2.0, facing -X)
        {
            using var b = new Scene3DColliderIndexBuilder(4);
            b.AddBoxCollider(new Vector3(0f, -0.5f, 0f), new Vector3(20f, 0.5f, 20f), Matrix4x4.Identity, 0, true, false, 0);
            int mId = b.RegisterMeshColliderBvh(BuildSubdividedWallMesh(-10f, 10f, 0f, 4f, 0f, cols: 10, rows: 4));
            b.AddMeshColliderInstance(mId, Matrix4x4.CreateRotationY(MathF.PI * 0.5f) * Matrix4x4.CreateTranslation(2.0f, 0f, 0f), 0, true, false, false, 1);
            using var idx = b.Build();

            var walk = new Scene3DWalkController { IsThirdPerson = false };
            walk.Teleport(new Vector3(1.0f, 0f, 0f), yawRadians: MathF.PI * 0.25f, pitchRadians: 0f); // Facing (+X, +Z)
            for (int t = 0; t < 120; t++)
            {
                float prevZ = walk.FeetPosition.Z;
                walk.Step(idx, in fwd, 1f / 60f, filter);
                Assert.True(walk.FeetPosition.X <= 2.0f - walk.Config.SafeRadius() + 0.02f, $"Diagonal slide penetrated X wall: {walk.FeetPosition}");
                Assert.True(walk.FeetPosition.Z >= prevZ - 1e-4f, $"Diagonal slide kicked backward along Z at t={t}: {prevZ:F4} -> {walk.FeetPosition.Z:F4}");
                Assert.True(walk.Velocity.X >= -1e-4f && walk.Velocity.Z >= -1e-4f, $"Diagonal slide reverse velocity: {walk.Velocity}");
            }
            Assert.True(walk.FeetPosition.Z > 3.0f, $"Expected smooth diagonal slide along +Z, got {walk.FeetPosition}");
        }

        // 2. Acute V-corner (two walls converging at 60 deg) + overlapping colliders at apex
        {
            using var b = new Scene3DColliderIndexBuilder(6);
            b.AddBoxCollider(new Vector3(0f, -0.5f, 0f), new Vector3(20f, 0.5f, 20f), Matrix4x4.Identity, 0, true, false, 0);
            var leftWall = Matrix4x4.CreateRotationY(0.5236f) * Matrix4x4.CreateTranslation(-1.5f, 1.5f, 4.0f);
            var rightWall = Matrix4x4.CreateRotationY(-0.5236f) * Matrix4x4.CreateTranslation(1.5f, 1.5f, 4.0f);
            b.AddBoxCollider(Vector3.Zero, new Vector3(0.25f, 2f, 6f), leftWall, 0, true, false, 1);
            b.AddBoxCollider(Vector3.Zero, new Vector3(0.25f, 2f, 6f), rightWall, 0, true, false, 2);
            // Extra overlapping thin mesh right across the apex
            int apexMesh = b.RegisterMeshColliderBvh(BuildSubdividedWallMesh(-2f, 2f, 0f, 4f, 5.2f, cols: 6, rows: 3));
            b.AddMeshColliderInstance(apexMesh, Matrix4x4.Identity, 0, true, false, false, 3);
            using var idx = b.Build();

            var walk = new Scene3DWalkController { IsThirdPerson = false };
            walk.Teleport(new Vector3(0f, 0f, 1.0f), yawRadians: 0f, pitchRadians: 0f);
            for (int t = 0; t < 180; t++)
            {
                float prevZ = walk.FeetPosition.Z;
                walk.Step(idx, in fwd, 1f / 60f, filter);
                Assert.True(float.IsFinite(walk.FeetPosition.X) && float.IsFinite(walk.FeetPosition.Z));
                Assert.True(walk.FeetPosition.Z <= 5.2f - walk.Config.SafeRadius() + 0.03f, $"V-corner tunneled past apex: {walk.FeetPosition}");
                Assert.True(walk.FeetPosition.Z >= prevZ - 0.01f, $"V-corner knocked backward at t={t}: {prevZ:F4} -> {walk.FeetPosition.Z:F4}");
                Assert.True(walk.Velocity.Z >= -1e-4f, $"V-corner reverse velocity at t={t}: {walk.Velocity}");
            }
        }
    }

    [Fact]
    public void WalkController_SmallDtDepenetration_NeverExplodesHorizontalVelocity()
    {
        using var b = new Scene3DColliderIndexBuilder(6);
        b.AddBoxCollider(new Vector3(0f, -0.5f, 0f), new Vector3(20f, 0.5f, 20f), Matrix4x4.Identity, 0, true, false, 0);
        b.AddBoxCollider(new Vector3(0f, 1.5f, 3.25f), new Vector3(6f, 2f, 0.25f), Matrix4x4.Identity, 0, true, false, 1);
        int denseMesh = b.RegisterMeshColliderBvh(BuildSubdividedWallMesh(-6f, 6f, 0f, 4f, 3.0f, cols: 8, rows: 4));
        b.AddMeshColliderInstance(denseMesh, Matrix4x4.Identity, 0, true, false, false, 2);
        using var idx = b.Build();

        var filter = ColliderQueryFilter.SolidWalkDefault;
        var idle = default(WalkInputState);
        var fwd = new WalkInputState(1f, 0f);
        var walk = new Scene3DWalkController { IsThirdPerson = false };

        // Start overlapping the dense wall by 0.20m and tick with dt = 1ms while idle
        walk.Teleport(new Vector3(0f, 0f, 2.85f), yawRadians: 0f, pitchRadians: 0f);
        for (int t = 0; t < 20; t++)
        {
            walk.Step(idx, in idle, 0.001f, filter);
            Assert.True(walk.HorizontalSpeed <= 1e-3f,
                $"1ms idle depenetration exploded HorizontalSpeed={walk.HorizontalSpeed}, vel={walk.Velocity}, pos={walk.FeetPosition}");
            Assert.True(walk.FeetPosition.Z >= 2.60f && walk.FeetPosition.Z <= 2.67f,
                $"1ms idle depenetration overshot position: {walk.FeetPosition}");
        }

        // Start overlapping while holding forward and tick with dt = 1ms
        walk.Teleport(new Vector3(0f, 0f, 2.85f), yawRadians: 0f, pitchRadians: 0f);
        for (int t = 0; t < 20; t++)
        {
            walk.Step(idx, in fwd, 0.001f, filter);
            Assert.True(walk.Velocity.Z >= -1e-4f,
                $"1ms forward depenetration produced reverse velocity: {walk.Velocity}");
            Assert.True(walk.HorizontalSpeed <= walk.Config.SafeWalkSpeed() + 0.05f,
                $"1ms forward depenetration exploded HorizontalSpeed={walk.HorizontalSpeed}, vel={walk.Velocity}");
        }
    }

    [Fact]
    public void WalkController_FallingGrazeOnFenceEdge82DegWallAndSteepRamp_NeverCatapultsBack()
    {
        var filter = ColliderQueryFilter.SolidWalkDefault;
        var idle = default(WalkInputState);

        // 1. Falling at vy = -12 m/s grazing the top edge of a 0.8m BoxCollider fence
        {
            using var b = new Scene3DColliderIndexBuilder(4);
            b.AddBoxCollider(new Vector3(0f, -0.5f, 0f), new Vector3(20f, 0.5f, 20f), Matrix4x4.Identity, 0, true, false, 0);
            b.AddBoxCollider(new Vector3(0f, 0.4f, 3.0f), new Vector3(6f, 0.4f, 0.15f), Matrix4x4.Identity, 0, true, false, 1);
            using var idx = b.Build();

            var walk = new Scene3DWalkController { IsThirdPerson = false };
            walk.Teleport(new Vector3(0f, 1.0f, 2.60f), yawRadians: 0f, pitchRadians: 0f);
            walk.Velocity = new Vector3(0f, -12f, 0f);
            float startZ = walk.FeetPosition.Z;
            for (int t = 0; t < 90; t++)
            {
                walk.Step(idx, in idle, 1f / 60f, filter);
                Assert.True(walk.HorizontalSpeed <= 1.0f, $"Fence edge graze catapulted avatar! t={t}, vel={walk.Velocity}, pos={walk.FeetPosition}");
                Assert.True(walk.FeetPosition.Z >= startZ - 0.35f, $"Fence edge graze pushed avatar far back! t={t}, pos={walk.FeetPosition}");
            }
            Assert.True(walk.IsGrounded);
        }

        // 2. Falling at vy = -12 m/s against an 82-degree nearly-vertical MeshCollider wall
        {
            using var b = new Scene3DColliderIndexBuilder(4);
            b.AddBoxCollider(new Vector3(0f, -0.5f, 0f), new Vector3(20f, 0.5f, 20f), Matrix4x4.Identity, 0, true, false, 0);
            float run = 4.0f / MathF.Tan(82f * (MathF.PI / 180f));
            float[] wallVerts =
            [
                -6f, 0f, 3.0f,
                 6f, 0f, 3.0f,
                 6f, 4f, 3.0f + run,
                -6f, 4f, 3.0f + run
            ];
            int[] wallIdx = [0, 1, 2, 0, 2, 3];
            int mId = b.RegisterMeshColliderBvh(CompactMeshColliderBvh.BuildFromRightHandedTriangles(wallVerts, wallIdx, 3)!);
            b.AddMeshColliderInstance(mId, Matrix4x4.Identity, 0, true, false, false, 1);
            using var idx = b.Build();

            var walk = new Scene3DWalkController { IsThirdPerson = false };
            walk.Teleport(new Vector3(0f, 2.2f, 2.95f), yawRadians: 0f, pitchRadians: 0f);
            walk.Velocity = new Vector3(0f, -12f, 0f);
            float startZ = walk.FeetPosition.Z;
            for (int t = 0; t < 90; t++)
            {
                walk.Step(idx, in idle, 1f / 60f, filter);
                Assert.True(walk.HorizontalSpeed <= 0.5f, $"82-deg wall treated as steep-slope catapult! t={t}, vel={walk.Velocity}, pos={walk.FeetPosition}");
                Assert.True(walk.FeetPosition.Z >= startZ - 0.50f, $"82-deg wall pushed avatar far back! t={t}, pos={walk.FeetPosition}");
            }
            Assert.True(walk.IsGrounded);
        }

        // 3. Falling at vy = -12 m/s onto a steep 65-degree MeshCollider ramp: must slide smoothly, never catapult
        {
            using var b = new Scene3DColliderIndexBuilder(4);
            b.AddBoxCollider(new Vector3(0f, -0.5f, 0f), new Vector3(20f, 0.5f, 20f), Matrix4x4.Identity, 0, true, false, 0);
            float[] steepVerts =
            [
                -6f, 0f,   2.0f,
                 6f, 0f,   2.0f,
                 6f, 6.4f, 5.0f,
                -6f, 6.4f, 5.0f
            ];
            int[] steepIdx = [0, 1, 2, 0, 2, 3];
            int sId = b.RegisterMeshColliderBvh(CompactMeshColliderBvh.BuildFromRightHandedTriangles(steepVerts, steepIdx, 3)!);
            b.AddMeshColliderInstance(sId, Matrix4x4.Identity, 0, true, false, false, 1);
            using var idx = b.Build();

            var walk = new Scene3DWalkController { IsThirdPerson = false };
            walk.Teleport(new Vector3(0f, 2.5f, 2.90f), yawRadians: 0f, pitchRadians: 0f);
            walk.Velocity = new Vector3(0f, -12f, 0f);
            for (int t = 0; t < 120; t++)
            {
                walk.Step(idx, in idle, 1f / 60f, filter);
                Assert.True(walk.HorizontalSpeed <= 7.55f, $"65-deg ramp catapulted avatar! t={t}, speed={walk.HorizontalSpeed:F2}, vel={walk.Velocity}");
                Assert.True(walk.FeetPosition.Z >= -2.5f, $"65-deg ramp launched avatar out of bounds! t={t}, pos={walk.FeetPosition}");
            }
            Assert.True(walk.IsGrounded);
        }
    }

    [Fact]
    public void WalkController_ThinHollowDoubleFacedMeshWall_NeverKnocksBackOrTeleportsThrough()
    {
        using var b = new Scene3DColliderIndexBuilder(6);
        b.AddBoxCollider(new Vector3(0f, -0.5f, 0f), new Vector3(20f, 0.5f, 20f), Matrix4x4.Identity, 0, true, false, 0);
        // Two closely spaced opposing thin MeshCollider faces (hollow prop/trunk/handrail at z=3.0 and z=3.15)
        int frontId = b.RegisterMeshColliderBvh(BuildSubdividedWallMesh(-12f, 12f, 0f, 4f, 3.00f, cols: 12, rows: 3));
        int backId = b.RegisterMeshColliderBvh(BuildSubdividedWallMesh(-12f, 12f, 0f, 4f, 3.15f, cols: 12, rows: 3));
        b.AddMeshColliderInstance(frontId, Matrix4x4.Identity, 0, true, false, false, 1);
        b.AddMeshColliderInstance(backId, Matrix4x4.CreateRotationY(MathF.PI) * Matrix4x4.CreateTranslation(0f, 0f, 6.30f), 0, true, false, false, 2);
        using var idx = b.Build();

        var filter = ColliderQueryFilter.SolidWalkDefault;
        var fwd = new WalkInputState(1f, 0f);
        var sprint = new WalkInputState(1f, 0f, sprintHeld: true);
        var walk = new Scene3DWalkController { IsThirdPerson = false };
        float r = walk.Config.SafeRadius();

        // Frontal walk + sprint against double-faced thin wall
        walk.Teleport(new Vector3(0f, 0f, 1.5f), yawRadians: 0f, pitchRadians: 0f);
        float maxZ = walk.FeetPosition.Z;
        for (int t = 0; t < 180; t++)
        {
            float prevZ = walk.FeetPosition.Z;
            var input = t < 90 ? fwd : sprint;
            walk.Step(idx, in input, 1f / 60f, filter);
            Assert.True(walk.FeetPosition.Z <= 3.00f - r + 0.02f, $"Double-faced thin wall tunneled at t={t}: pos={walk.FeetPosition}");
            Assert.True(walk.FeetPosition.Z >= prevZ - 0.005f, $"Double-faced thin wall knocked back at t={t}: {prevZ:F4} -> {walk.FeetPosition.Z:F4}");
            Assert.True(walk.Velocity.Z >= -1e-4f, $"Double-faced thin wall reverse velocity at t={t}: vel={walk.Velocity}");
            if (walk.FeetPosition.Z > maxZ) maxZ = walk.FeetPosition.Z;
        }
        Assert.InRange(maxZ, 3.00f - r - 0.05f, 3.00f - r + 0.02f);

        // Diagonal slide along double-faced thin wall must stay on front side and slide cleanly along +X
        walk.Teleport(new Vector3(0f, 0f, 1.8f), yawRadians: MathF.PI * 0.25f, pitchRadians: 0f);
        for (int t = 0; t < 120; t++)
        {
            float prevX = walk.FeetPosition.X;
            walk.Step(idx, in fwd, 1f / 60f, filter);
            Assert.True(walk.FeetPosition.Z <= 3.00f - r + 0.02f, $"Diagonal double-faced wall tunneled: pos={walk.FeetPosition}");
            Assert.True(walk.FeetPosition.X >= prevX - 1e-4f, $"Diagonal double-faced wall kicked back in X: {prevX:F4} -> {walk.FeetPosition.X:F4}");
        }
        Assert.True(walk.FeetPosition.X > 2.5f, $"Expected smooth diagonal slide along +X, got {walk.FeetPosition}");
    }

    [Fact]
    public void Scene3DPreviewViewModel_ControlsOverlayAndLayersToggle_RoundTripAndReset()
    {
        var vm = new Scene3DPreviewViewModel(isShaderViewAvailable: () => false);
        var changed = new List<string>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != null)
            {
                changed.Add(e.PropertyName);
            }
        };

        Assert.True(vm.IsControlsOverlayExpanded);
        Assert.False(vm.IsControlsOverlayCollapsed);
        Assert.Equal("Hide HUD ▴", vm.ControlsOverlayToggleText);
        Assert.Equal("Hide Scene 3D controls overlay", vm.ControlsOverlayToggleToolTip);
        Assert.True(vm.IsLayersExpanded);
        Assert.False(vm.HasLayerFilters);
        Assert.Equal("Layers (0) ▴", vm.LayersToggleText);
        Assert.Equal("Collapse scene layer filters", vm.LayersToggleToolTip);

        changed.Clear();
        Assert.True(vm.ToggleControlsOverlayCommand.CanExecute(null));
        vm.ToggleControlsOverlayCommand.Execute(null);
        Assert.False(vm.IsControlsOverlayExpanded);
        Assert.True(vm.IsControlsOverlayCollapsed);
        Assert.Equal("Controls ▾", vm.ControlsOverlayToggleText);
        Assert.Equal("Show Scene 3D controls overlay", vm.ControlsOverlayToggleToolTip);
        Assert.Contains(nameof(Scene3DPreviewViewModel.IsControlsOverlayExpanded), changed);
        Assert.Contains(nameof(Scene3DPreviewViewModel.IsControlsOverlayCollapsed), changed);
        Assert.Contains(nameof(Scene3DPreviewViewModel.ControlsOverlayToggleText), changed);
        Assert.Contains(nameof(Scene3DPreviewViewModel.ControlsOverlayToggleToolTip), changed);

        vm.ToggleControlsOverlayCommand.Execute(null);
        Assert.True(vm.IsControlsOverlayExpanded);
        Assert.False(vm.IsControlsOverlayCollapsed);
        Assert.Equal("Hide HUD ▴", vm.ControlsOverlayToggleText);

        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "OverlayHudTest",
            Layers =
            [
                new SceneLayerSummary(0, "Default", 5),
                new SceneLayerSummary(5, "UI", 2)
            ]
        };

        changed.Clear();
        vm.LoadSnapshot(snapshot, raiseFiltersChanged: false);
        Assert.True(vm.HasLayerFilters);
        Assert.Equal("Layers (2) ▴", vm.LayersToggleText);
        Assert.Contains(nameof(Scene3DPreviewViewModel.HasLayerFilters), changed);
        Assert.Contains(nameof(Scene3DPreviewViewModel.LayersToggleText), changed);

        changed.Clear();
        Assert.True(vm.ToggleLayersExpandedCommand.CanExecute(null));
        vm.ToggleLayersExpandedCommand.Execute(null);
        Assert.False(vm.IsLayersExpanded);
        Assert.Equal("Layers (2) ▾", vm.LayersToggleText);
        Assert.Equal("Expand scene layer filters", vm.LayersToggleToolTip);
        Assert.Contains(nameof(Scene3DPreviewViewModel.IsLayersExpanded), changed);
        Assert.Contains(nameof(Scene3DPreviewViewModel.LayersToggleText), changed);
        Assert.Contains(nameof(Scene3DPreviewViewModel.LayersToggleToolTip), changed);

        vm.ToggleControlsOverlayCommand.Execute(null);
        Assert.False(vm.IsControlsOverlayExpanded);
        vm.ClearScene();
        Assert.True(vm.IsControlsOverlayExpanded);
        Assert.True(vm.IsLayersExpanded);
        Assert.False(vm.HasLayerFilters);
        Assert.Equal("Layers (0) ▴", vm.LayersToggleText);

        vm.LoadSnapshot(snapshot, raiseFiltersChanged: false);
        vm.ToggleControlsOverlayCommand.Execute(null);
        vm.ToggleLayersExpandedCommand.Execute(null);
        Assert.False(vm.IsControlsOverlayExpanded);
        Assert.False(vm.IsLayersExpanded);
        Assert.True(vm.ExitSceneModeCommand.CanExecute(null));
        vm.ExitSceneModeCommand.Execute(null);
        Assert.True(vm.IsControlsOverlayExpanded);
        Assert.True(vm.IsLayersExpanded);
        Assert.False(vm.IsSceneModeActive);
    }

    [Fact]
    public void MainWindowAxaml_ResponsiveOverlaysAndTreeCheckBoxes_HaveNoHorizontalScrollbars()
    {
        string repoRoot = FindRepoRoot();
        string designSystem = File.ReadAllText(Path.Combine(repoRoot, "AssetStudio.Avalonia", "Themes", "DesignSystem.axaml"));
        string axaml = File.ReadAllText(Path.Combine(repoRoot, "AssetStudio.Avalonia", "MainWindow.axaml"));

        Assert.Contains("CheckBox.tree-checkbox", designSystem, StringComparison.Ordinal);
        Assert.Contains("CheckBox.tree-checkbox /template/ Grid#RootGrid > Grid", designSystem, StringComparison.Ordinal);
        Assert.Contains("CheckBox.tree-checkbox /template/ Grid#RootGrid > Grid > Viewbox", designSystem, StringComparison.Ordinal);
        Assert.Contains("CheckBox.overlay-checkbox", designSystem, StringComparison.Ordinal);
        Assert.Contains("CheckBox.overlay-checkbox /template/ Grid#RootGrid > Grid", designSystem, StringComparison.Ordinal);
        Assert.Contains("CheckBox.overlay-checkbox /template/ Grid#RootGrid > Grid > Viewbox", designSystem, StringComparison.Ordinal);
        Assert.Contains("Border#NormalRectangle", designSystem, StringComparison.Ordinal);
        Assert.DoesNotContain("#CheckGlyph", designSystem, StringComparison.Ordinal);

        Assert.Contains("x:Name=\"Scene3DControlsCollapsedPill\"", axaml, StringComparison.Ordinal);
        Assert.Contains("ToggleControlsOverlayCommand", axaml, StringComparison.Ordinal);
        Assert.Contains("ToggleLayersExpandedCommand", axaml, StringComparison.Ordinal);
        Assert.Contains("Classes=\"tree-checkbox\"", axaml, StringComparison.Ordinal);

        int treeGridStart = designSystem.IndexOf("Selector=\"CheckBox.tree-checkbox /template/ Grid#RootGrid > Grid\">", StringComparison.Ordinal);
        int treeGridEnd = designSystem.IndexOf("</Style>", treeGridStart, StringComparison.Ordinal);
        Assert.True(treeGridStart >= 0 && treeGridEnd > treeGridStart);
        string treeGridSection = designSystem.Substring(treeGridStart, treeGridEnd - treeGridStart);
        Assert.Contains("Property=\"Height\" Value=\"20\"", treeGridSection, StringComparison.Ordinal);
        Assert.Contains("Property=\"VerticalAlignment\" Value=\"Center\"", treeGridSection, StringComparison.Ordinal);

        int treeViewboxStart = designSystem.IndexOf("Selector=\"CheckBox.tree-checkbox /template/ Grid#RootGrid > Grid > Viewbox\">", StringComparison.Ordinal);
        int treeViewboxEnd = designSystem.IndexOf("</Style>", treeViewboxStart, StringComparison.Ordinal);
        Assert.True(treeViewboxStart >= 0 && treeViewboxEnd > treeViewboxStart);
        string treeViewboxSection = designSystem.Substring(treeViewboxStart, treeViewboxEnd - treeViewboxStart);
        Assert.Contains("Property=\"Width\" Value=\"12\"", treeViewboxSection, StringComparison.Ordinal);
        Assert.Contains("Property=\"Height\" Value=\"12\"", treeViewboxSection, StringComparison.Ordinal);
        Assert.Contains("Property=\"VerticalAlignment\" Value=\"Center\"", treeViewboxSection, StringComparison.Ordinal);
        Assert.Contains("Property=\"HorizontalAlignment\" Value=\"Center\"", treeViewboxSection, StringComparison.Ordinal);

        int overlayCheckStart = designSystem.IndexOf("Selector=\"CheckBox.overlay-checkbox\">", StringComparison.Ordinal);
        int overlayCheckEnd = designSystem.IndexOf("</Style>", overlayCheckStart, StringComparison.Ordinal);
        Assert.True(overlayCheckStart >= 0 && overlayCheckEnd > overlayCheckStart);
        string overlayCheckSection = designSystem.Substring(overlayCheckStart, overlayCheckEnd - overlayCheckStart);
        Assert.Contains("Property=\"Height\" Value=\"22\"", overlayCheckSection, StringComparison.Ordinal);
        Assert.Contains("Property=\"MinHeight\" Value=\"22\"", overlayCheckSection, StringComparison.Ordinal);

        int overlayGridStart = designSystem.IndexOf("Selector=\"CheckBox.overlay-checkbox /template/ Grid#RootGrid > Grid\">", StringComparison.Ordinal);
        int overlayGridEnd = designSystem.IndexOf("</Style>", overlayGridStart, StringComparison.Ordinal);
        Assert.True(overlayGridStart >= 0 && overlayGridEnd > overlayGridStart);
        string overlayGridSection = designSystem.Substring(overlayGridStart, overlayGridEnd - overlayGridStart);
        Assert.Contains("Property=\"Height\" Value=\"22\"", overlayGridSection, StringComparison.Ordinal);
        Assert.Contains("Property=\"VerticalAlignment\" Value=\"Center\"", overlayGridSection, StringComparison.Ordinal);

        int overlayViewboxStart = designSystem.IndexOf("Selector=\"CheckBox.overlay-checkbox /template/ Grid#RootGrid > Grid > Viewbox\">", StringComparison.Ordinal);
        int overlayViewboxEnd = designSystem.IndexOf("</Style>", overlayViewboxStart, StringComparison.Ordinal);
        Assert.True(overlayViewboxStart >= 0 && overlayViewboxEnd > overlayViewboxStart);
        string overlayViewboxSection = designSystem.Substring(overlayViewboxStart, overlayViewboxEnd - overlayViewboxStart);
        Assert.Contains("Property=\"Width\" Value=\"12\"", overlayViewboxSection, StringComparison.Ordinal);
        Assert.Contains("Property=\"Height\" Value=\"12\"", overlayViewboxSection, StringComparison.Ordinal);
        Assert.Contains("Property=\"VerticalAlignment\" Value=\"Center\"", overlayViewboxSection, StringComparison.Ordinal);
        Assert.Contains("Property=\"HorizontalAlignment\" Value=\"Center\"", overlayViewboxSection, StringComparison.Ordinal);

        int controlsStart = axaml.IndexOf("x:Name=\"Scene3DControlsOverlay\"", StringComparison.Ordinal);
        int controlsEnd = axaml.IndexOf("x:Name=\"Scene3DSelectionOverlay\"", controlsStart, StringComparison.Ordinal);
        Assert.True(controlsStart >= 0 && controlsEnd > controlsStart);
        string controlsSection = axaml.Substring(controlsStart, controlsEnd - controlsStart);
        Assert.DoesNotContain("HorizontalScrollBarVisibility=\"Auto\"", controlsSection, StringComparison.Ordinal);
        Assert.DoesNotContain("ColumnDefinitions=\"*,Auto\"", controlsSection, StringComparison.Ordinal);
        Assert.Contains("<WrapPanel Orientation=\"Horizontal\" />", controlsSection, StringComparison.Ordinal);

        int selectionStart = axaml.IndexOf("x:Name=\"Scene3DSelectionOverlay\"", StringComparison.Ordinal);
        int selectionEnd = axaml.IndexOf("x:Name=\"Scene3DLoadingOverlay\"", selectionStart, StringComparison.Ordinal);
        Assert.True(selectionStart >= 0 && selectionEnd > selectionStart);
        string selectionSection = axaml.Substring(selectionStart, selectionEnd - selectionStart);
        Assert.DoesNotContain("HorizontalScrollBarVisibility=\"Auto\"", selectionSection, StringComparison.Ordinal);
        Assert.Contains("<WrapPanel Orientation=\"Horizontal\"", selectionSection, StringComparison.Ordinal);

        int linkedStart = axaml.IndexOf("ItemsSource=\"{Binding PreviewSession.VisualLinkedTextures}\"", StringComparison.Ordinal);
        Assert.True(linkedStart > 0);
        int scrollStart = axaml.LastIndexOf("<ScrollViewer", linkedStart, StringComparison.Ordinal);
        int linkedEnd = axaml.IndexOf("</ScrollViewer>", linkedStart, StringComparison.Ordinal);
        Assert.True(scrollStart >= 0 && linkedEnd > scrollStart);
        string linkedSection = axaml.Substring(scrollStart, linkedEnd - scrollStart);
        Assert.DoesNotContain("HorizontalScrollBarVisibility=\"Auto\"", linkedSection, StringComparison.Ordinal);
        Assert.Contains("<WrapPanel Orientation=\"Horizontal\" />", linkedSection, StringComparison.Ordinal);
    }

    private static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && !string.IsNullOrEmpty(dir); i++)
        {
            if (File.Exists(Path.Combine(dir, "AssetStudio.sln")))
            {
                return dir;
            }
            dir = Path.GetDirectoryName(dir);
        }

        throw new DirectoryNotFoundException("Could not locate AssetStudio.sln from test base directory.");
    }
}
