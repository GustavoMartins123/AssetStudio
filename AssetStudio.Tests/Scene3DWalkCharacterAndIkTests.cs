#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Text;
using System.Text.Json;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Models;
using Xunit;

namespace AssetStudio.Tests;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Quaternion = System.Numerics.Quaternion;
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;

public sealed class Scene3DWalkCharacterAndIkTests
{
    private static string ResolveWalkAvatarPath()
    {
        string? resolved = Scene3DWalkCharacterAsset.TryResolveDefaultAssetPath();
        Assert.False(string.IsNullOrWhiteSpace(resolved), "WalkAvatar.glb must exist in Assets.");
        Assert.True(File.Exists(resolved), $"WalkAvatar.glb missing at {resolved}");
        return resolved!;
    }

    [Fact]
    public void WalkCharacterAsset_LoadsRealGlb_ExactRigBindPoseAndMemoryLessRelease()
    {
        string path = ResolveWalkAvatarPath();
        using var asset = Scene3DWalkCharacterAsset.LoadFromGlbFile(path);

        Assert.Equal(65, asset.JointCount);
        Assert.True(asset.VertexCount >= 50_000, $"Expected VertexCount >= 50000, got {asset.VertexCount}");
        Assert.True(asset.IndexCount >= 240_000 && asset.IndexCount % 3 == 0, $"Expected IndexCount >= 240000 and divisible by 3, got {asset.IndexCount}");
        Assert.True(asset.DrawBatches.Length >= 30, $"Expected DrawBatches.Length >= 30, got {asset.DrawBatches.Length}");
        Assert.True(asset.Materials.Length >= 30, $"Expected Materials.Length >= 30, got {asset.Materials.Length}");
        Assert.True(asset.Images.Count >= 20, $"Expected Images.Count >= 20, got {asset.Images.Count}");
        Assert.True(asset.Animations.Count >= 10, $"Expected Animations.Count >= 10, got {asset.Animations.Count}");

        string[] expectedClips =
        [
            "Idle", "Walk", "Run", "Jump",
            "Idle_to_Walk", "Walk_to_Idle",
            "Idle_to_Run", "Run_to_Idle",
            "Walk_to_Run", "Run_to_Walk"
        ];
        foreach (string clipName in expectedClips)
        {
            Assert.True(asset.Animations.ContainsKey(clipName), $"Missing animation clip '{clipName}'.");
            Assert.True(asset.Animations[clipName].DurationSeconds > 0.2f);
        }

        Assert.True(asset.HumanoidRig.HasValidLegs);
        Assert.InRange(asset.HumanoidRig.CharacterHeight, 1.65f, 1.75f);
        Assert.InRange(asset.HumanoidRig.LeftThighLength, 0.30f, 0.45f);
        Assert.InRange(asset.HumanoidRig.LeftShinLength, 0.30f, 0.45f);
        Assert.InRange(asset.HumanoidRig.LeftFootRestAnkleHeight, 0.08f, 0.16f);

        // Verify bind pose skin matrices are exact Identity across all 65 joints
        var animator = new Scene3DWalkCharacterAnimator(asset);
        animator.EvaluateBindPose();
        var skins = animator.SkinMatrices;
        for (int j = 0; j < asset.JointCount; j++)
        {
            var m = skins[j];
            Assert.InRange(m.M11, 0.999f, 1.001f);
            Assert.InRange(m.M22, 0.999f, 1.001f);
            Assert.InRange(m.M33, 0.999f, 1.001f);
            Assert.InRange(m.M44, 0.999f, 1.001f);
            Assert.InRange(MathF.Abs(m.M41), 0f, 0.002f);
            Assert.InRange(MathF.Abs(m.M42), 0f, 0.002f);
            Assert.InRange(MathF.Abs(m.M43), 0f, 0.002f);
        }

        // Verify memory-less CPU geometry + image release right after GPU upload
        long beforeRelease = asset.EstimatedRetainedCpuBytes;
        Assert.True(beforeRelease > 5_000_000L);
        asset.ReleaseCpuGeometryAndImageData();
        Assert.False(asset.HasCpuGeometry);
        long afterRelease = asset.EstimatedRetainedCpuBytes;
        Assert.True(afterRelease < beforeRelease / 4, $"Expected >75% CPU drop after upload release: {beforeRelease} -> {afterRelease}");

        asset.Dispose();
        Assert.True(asset.IsDisposed);
        Assert.Equal(0L, asset.EstimatedRetainedCpuBytes);
    }

    [Fact]
    public void WalkCharacterAnimator_StateMachineBridgesAndJumpRootYCompensation()
    {
        using var asset = Scene3DWalkCharacterAsset.LoadFromGlbFile(ResolveWalkAvatarPath());
        asset.ReleaseCpuGeometryAndImageData();
        var animator = new Scene3DWalkCharacterAnimator(asset) { EnableFootIk = false };

        var identityWorld = Matrix4x4.Identity;
        var filter = ColliderQueryFilter.SolidWalkDefault;

        // 1. Starts in Idle
        var idleMotion = new WalkCharacterMotionInput(0f, 0f, true, false, false, false, false, false, 0.5735f, identityWorld);
        animator.Update(1f / 60f, in idleMotion, null, filter);
        Assert.Equal(WalkLocomotionState.Idle, animator.CurrentState);
        Assert.Equal("Idle", animator.ActiveClipName);

        // 2. Accelerate to Walk (without Shift) -> enters Idle_to_Walk bridge, then hands off seamlessly to Walk
        //    Even at brisk speed (4.5 m/s), plain WASD without Shift MUST stay in Walk (never auto-switch to Run)!
        var walkMotion = new WalkCharacterMotionInput(4.5f, 0f, true, false, true, false, false, false, 0.5735f, identityWorld);
        animator.Update(1f / 60f, in walkMotion, null, filter);
        Assert.Equal(WalkLocomotionState.Walk, animator.CurrentState);
        Assert.Equal("Idle_to_Walk", animator.ActiveClipName);
        Assert.True(animator.IsPlayingBridge);

        for (int i = 0; i < 40; i++)
        {
            animator.Update(1f / 60f, in walkMotion, null, filter);
        }
        Assert.Equal(WalkLocomotionState.Walk, animator.CurrentState);
        Assert.Equal("Walk", animator.ActiveClipName);
        Assert.False(animator.IsPlayingBridge);

        // 3. Hold Shift -> enters Walk_to_Run bridge, then hands off to Run
        var runMotion = new WalkCharacterMotionInput(4.4f, 0f, true, true, true, false, false, false, 0.5735f, identityWorld);
        animator.Update(1f / 60f, in runMotion, null, filter);
        Assert.Equal(WalkLocomotionState.Run, animator.CurrentState);
        Assert.Equal("Walk_to_Run", animator.ActiveClipName);

        for (int i = 0; i < 60; i++)
        {
            animator.Update(1f / 60f, in runMotion, null, filter);
        }
        Assert.Equal("Run", animator.ActiveClipName);

        // 3b. Release Shift while still moving -> enters Run_to_Walk bridge, then hands off back to Walk
        animator.Update(1f / 60f, in walkMotion, null, filter);
        Assert.Equal(WalkLocomotionState.Walk, animator.CurrentState);
        Assert.Equal("Run_to_Walk", animator.ActiveClipName);
        for (int i = 0; i < 60; i++)
        {
            animator.Update(1f / 60f, in walkMotion, null, filter);
        }
        Assert.Equal("Walk", animator.ActiveClipName);

        // 4. Jump -> enters Jump immediately and strips positive Root.Y lift so physics never doubles jump height
        var jumpStart = new WalkCharacterMotionInput(2.0f, 6.8f, false, false, true, true, false, false, 0.5735f, identityWorld);
        animator.Update(1f / 60f, in jumpStart, null, filter);
        Assert.Equal(WalkLocomotionState.Jump, animator.CurrentState);
        Assert.Equal("Jump", animator.ActiveClipName);

        var airborne = new WalkCharacterMotionInput(2.0f, 1.5f, false, false, true, false, false, false, 0.5735f, identityWorld);
        int rootIdx = asset.HumanoidRig.RootJoint;
        for (int i = 0; i < 45; i++)
        {
            animator.Update(1f / 60f, in airborne, null, filter);
            Assert.True(animator.WorldMatrices[rootIdx].Translation.Y <= 0.001f,
                $"Jump animation must strip positive Root.Y lift to avoid doubling jump height; got Y={animator.WorldMatrices[rootIdx].Translation.Y}");
        }

        // Verify all 65 skin matrices remain finite
        var skins = animator.SkinMatrices;
        for (int j = 0; j < asset.JointCount; j++)
        {
            var m = skins[j];
            Assert.True(float.IsFinite(m.M11) && float.IsFinite(m.M41) && float.IsFinite(m.M42) && float.IsFinite(m.M43));
        }

        // 5. Land and stop -> returns to Idle cleanly
        var land = new WalkCharacterMotionInput(0f, 0f, true, false, false, false, true, false, 0.5735f, identityWorld);
        animator.Update(1f / 60f, in land, null, filter);
        for (int i = 0; i < 90; i++)
        {
            animator.Update(1f / 60f, in idleMotion, null, filter);
        }
        Assert.Equal(WalkLocomotionState.Idle, animator.CurrentState);
        Assert.Equal("Idle", animator.ActiveClipName);
    }

    [Fact]
    public void AnalyticalFootIk_AdaptsPelvisLegsAndFootNormalsOnRampAndStep_WithZeroPerTickAllocations()
    {
        using var asset = Scene3DWalkCharacterAsset.LoadFromGlbFile(ResolveWalkAvatarPath());
        asset.ReleaseCpuGeometryAndImageData();
        var rig = asset.HumanoidRig;
        var filter = ColliderQueryFilter.SolidWalkDefault;

        // 1. Stair step world: right side (X < 0) at Y = 0.0m, left side (X >= 0) raised step at Y = 0.22m
        using (var stepBuilder = new Scene3DColliderIndexBuilder(4))
        {
            stepBuilder.AddBoxCollider(new Vector3(-5f, -0.5f, 0f), new Vector3(5f, 0.5f, 5f), Matrix4x4.Identity, 0, true, false, 0);
            stepBuilder.AddBoxCollider(new Vector3(5f, 0.11f - 0.5f, 0f), new Vector3(5f, 0.5f + 0.11f, 5f), Matrix4x4.Identity, 0, true, false, 1);
            using var stepIndex = stepBuilder.Build();

            var animator = new Scene3DWalkCharacterAnimator(asset) { EnableFootIk = true };
            var motion = new WalkCharacterMotionInput(0f, 0f, true, false, false, false, false, false, 0.5735f, Matrix4x4.Identity);
            for (int i = 0; i < 45; i++)
            {
                animator.Update(1f / 60f, in motion, stepIndex, filter);
            }

            var ik = animator.LastIkTelemetry;
            Assert.True(ik.LeftFootHit && ik.RightFootHit);
            Assert.True(ik.LeftFootTargetOffsetY > 0.18f, $"Expected left foot lifted onto 0.22m step, got {ik.LeftFootTargetOffsetY}");
            Assert.InRange(ik.RightFootTargetOffsetY, -0.03f, 0.03f);

            // Verify solved left ankle sits notably higher than right ankle and bone lengths are preserved (zero stretching)
            var wm = animator.WorldMatrices;
            float lAnkleY = wm[rig.LeftFootJoint].Translation.Y;
            float rAnkleY = wm[rig.RightFootJoint].Translation.Y;
            Assert.True(lAnkleY - rAnkleY > 0.15f, $"Expected left ankle lifted above right ankle on stair: L={lAnkleY}, R={rAnkleY}");

            float solvedL1 = Vector3.Distance(wm[rig.LeftThighJoint].Translation, wm[rig.LeftShinJoint].Translation);
            float solvedL2 = Vector3.Distance(wm[rig.LeftShinJoint].Translation, wm[rig.LeftFootJoint].Translation);
            Assert.InRange(solvedL1, rig.LeftThighLength - 0.015f, rig.LeftThighLength + 0.015f);
            Assert.InRange(solvedL2, rig.LeftShinLength - 0.015f, rig.LeftShinLength + 0.015f);
        }

        // 2. 30-degree lateral ramp: verifies pelvis drop + surface normal alignment + zero heap allocations per tick
        using (var rampBuilder = new Scene3DColliderIndexBuilder(4))
        {
            float slopeRad = 30f * (MathF.PI / 180f);
            var rampMat = Matrix4x4.CreateRotationZ(slopeRad) * Matrix4x4.CreateTranslation(new Vector3(0f, -0.5f / MathF.Cos(slopeRad), 0f));
            rampBuilder.AddBoxCollider(Vector3.Zero, new Vector3(10f, 0.5f, 10f), rampMat, 0, true, false, 0);
            using var rampIndex = rampBuilder.Build();

            var walk = new Scene3DWalkController { IsThirdPerson = true };
            walk.Teleport(new Vector3(0f, 0.4f, 0f), yawRadians: 0f, pitchRadians: 0f);
            var idle = new WalkInputState(0f, 0f);
            for (int i = 0; i < 60; i++)
            {
                walk.Step(rampIndex, in idle, 1f / 60f, filter);
            }
            Assert.True(walk.IsGrounded);

            var animator = new Scene3DWalkCharacterAnimator(asset) { EnableFootIk = true };
            for (int i = 0; i < 45; i++)
            {
                var m = walk.CreateMotionInput();
                animator.Update(1f / 60f, in m, rampIndex, filter);
            }

            var ik = animator.LastIkTelemetry;
            Assert.True(ik.LeftFootHit && ik.RightFootHit);
            Assert.True(ik.PelvisOffsetY < -0.02f, $"Expected pelvis drop on 30-deg slope, got {ik.PelvisOffsetY}");
            Assert.True(MathF.Abs(ik.LeftGroundNormalLocal.X) > 0.35f, $"Expected sloped normal alignment, got {ik.LeftGroundNormalLocal}");

            // Hot-loop zero-allocation & performance benchmark (600 ticks = 10s @ 60 FPS)
            // Flush this thread's open TLAB allocation quantum from setup allocations above so a
            // concurrent GC triggered by parallel xUnit tests cannot fold the unused ~8 KiB TLAB tail
            // into GC.GetAllocatedBytesForCurrentThread() during the zero-alloc measurement window.
            GC.Collect(0, GCCollectionMode.Forced, blocking: true);
            long alloc0 = GC.GetAllocatedBytesForCurrentThread();
            long ts0 = Stopwatch.GetTimestamp();
            const int ticks = 600;
            for (int i = 0; i < ticks; i++)
            {
                walk.Step(rampIndex, in idle, 1f / 60f, filter);
                var m = walk.CreateMotionInput();
                animator.Update(1f / 60f, in m, rampIndex, filter);
            }
            double elapsedMs = Stopwatch.GetElapsedTime(ts0).TotalMilliseconds;
            long allocDelta = GC.GetAllocatedBytesForCurrentThread() - alloc0;
            Assert.Equal(0L, allocDelta);

            WriteBenchmarkReportIfScratchWritable(asset, ticks, elapsedMs, allocDelta);
        }
    }

    [Fact]
    public void WalkModeEntry_DefaultsVisColOn_AndResponsiveFrictionPlusAngularVisualMeshClimbingWork()
    {
        // 1. Vis Col defaults ON when entering Walk Mode, respects user toggle, and turns OFF on Walk exit
        var vm = new Scene3DPreviewViewModel(isShaderViewAvailable: () => true);
        Assert.False(vm.UseVisualMeshColliders);

        var order = new List<string>(4);
        vm.FiltersChanged += () => order.Add($"Filters:VisCol={vm.UseVisualMeshColliders}");
        vm.WalkModeChanged += enabled => order.Add($"Walk:{enabled}:VisCol={vm.UseVisualMeshColliders}");

        vm.IsWalkModeEnabled = true;
        Assert.True(vm.UseVisualMeshColliders);
        Assert.Equal(["Filters:VisCol=True", "Walk:True:VisCol=True"], order);

        // User can toggle Vis Col off manually while in Walk Mode
        vm.UseVisualMeshColliders = false;
        Assert.False(vm.UseVisualMeshColliders);

        // Exiting Walk Mode keeps Vis Col off (and turns it off if still active)
        vm.UseVisualMeshColliders = true;
        vm.IsWalkModeEnabled = false;
        Assert.False(vm.UseVisualMeshColliders);

        // 2. Turn/pivot friction brakes sharply on direction reversal + static slope hold has zero downhill slip
        using var slopeBuilder = new Scene3DColliderIndexBuilder(4);
        float rampRad = 32f * (MathF.PI / 180f);
        var rampMat = Matrix4x4.CreateRotationX(-rampRad) * Matrix4x4.CreateTranslation(new Vector3(0f, -0.5f / MathF.Cos(rampRad), 0f));
        slopeBuilder.AddBoxCollider(Vector3.Zero, new Vector3(15f, 0.5f, 15f), rampMat, 0, true, false, 0);
        using var slopeIndex = slopeBuilder.Build();

        var walk = new Scene3DWalkController { IsThirdPerson = true };
        walk.Teleport(new Vector3(0f, 0.5f, 0f), yawRadians: 0f, pitchRadians: 0f);
        var filter = ColliderQueryFilter.SolidWalkDefault;
        var idle = new WalkInputState(0f, 0f);
        for (int i = 0; i < 60; i++) walk.Step(slopeIndex, in idle, 1f / 60f, filter);
        Assert.True(walk.IsGrounded);

        // Stand idle on 32-deg slope for 2s -> zero downhill slip
        Vector3 settledPos = walk.FeetPosition;
        for (int i = 0; i < 120; i++) walk.Step(slopeIndex, in idle, 1f / 60f, filter);
        Assert.True(Vector3.Distance(settledPos, walk.FeetPosition) < 0.01f,
            $"Idle avatar drifted on 32-deg slope: {settledPos} -> {walk.FeetPosition}");

        // Build flat world to verify turn reversal braking speed
        using var flatBuilder = new Scene3DColliderIndexBuilder(2);
        flatBuilder.AddBoxCollider(new Vector3(0f, -0.5f, 0f), new Vector3(30f, 0.5f, 30f), Matrix4x4.Identity, 0, true, false, 0);
        using var flatIndex = flatBuilder.Build();
        walk.Teleport(new Vector3(0f, 0.02f, 0f), yawRadians: 0f, pitchRadians: 0f);
        var fwd = new WalkInputState(1f, 0f);
        var back = new WalkInputState(-1f, 0f);
        for (int i = 0; i < 30; i++) walk.Step(flatIndex, in fwd, 1f / 60f, filter);
        Assert.True(walk.Velocity.Z > 4.0f);

        // Reverse direction: elevated TurnFrictionMultiplier must cross zero within <= 6 frames (0.10s)
        for (int i = 0; i < 6; i++) walk.Step(flatIndex, in back, 1f / 60f, filter);
        Assert.True(walk.Velocity.Z < 0f, $"Expected razor-sharp direction reversal within 0.10s, got Vz={walk.Velocity.Z}");

        // 3. Angular beveled multi-step visual mesh (4 diagonal-angled 0.18m steps + top landing at Y=0.72m)
        using var angularBuilder = new Scene3DColliderIndexBuilder(8);
        angularBuilder.AddBoxCollider(new Vector3(0f, -0.5f, 0f), new Vector3(15f, 0.5f, 15f), Matrix4x4.Identity, 0, true, false, 0);
        // 4 diagonal-angled 0.18m steps rotated 25 deg around Y, with step 4 extending as a landing platform
        var stepRot = Matrix4x4.CreateRotationY(25f * (MathF.PI / 180f));
        for (int s = 0; s < 4; s++)
        {
            float stepY = (s + 1) * 0.18f;
            float halfDepth = s == 3 ? 3.5f : 0.45f;
            float centerZ = s == 3 ? 2.0f + s * 0.85f + 3.05f : 2.0f + s * 0.85f;
            var m = stepRot * Matrix4x4.CreateTranslation(new Vector3(0f, stepY * 0.5f, centerZ));
            angularBuilder.AddBoxCollider(Vector3.Zero, new Vector3(4f, stepY * 0.5f, halfDepth), m, 0, true, false, s + 1);
        }
        using var angularIndex = angularBuilder.Build();

        walk.Teleport(new Vector3(0f, 0.02f, 0f), yawRadians: 0f, pitchRadians: 0f);
        float peakStepY = 0f;
        for (int i = 0; i < 90; i++)
        {
            walk.Step(angularIndex, in fwd, 1f / 60f, filter);
            if (walk.FeetPosition.Y > peakStepY) peakStepY = walk.FeetPosition.Y;
        }
        Assert.True(peakStepY > 0.68f && walk.FeetPosition.Y > 0.68f,
            $"Expected avatar to climb all 4 diagonal angular steps onto 0.72m landing, got pos={walk.FeetPosition}, peakY={peakStepY}");
        Assert.True(walk.FeetPosition.Z > 4.2f,
            $"Expected avatar to traverse angular steps without snagging, got pos={walk.FeetPosition}");
    }

    [Fact]
    public void DepthOcclusionTriangles_ProximityBubbleVersionTransformsAndZeroRetainedDispose()
    {
        // 1. Visual-mesh proximity bubble version increments + exact world-transformed mesh triangle extraction
        float[] tileVerts =
        [
            -1f, 0f, -1f,  0f, 1f, 0f,  0f, 0f,
             1f, 0f, -1f,  0f, 1f, 0f,  1f, 0f,
             1f, 0f,  1f,  0f, 1f, 0f,  1f, 1f,
            -1f, 0f,  1f,  0f, 1f, 0f,  0f, 1f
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
            Name = "WallQuad",
            PreparedGeometry = payload,
            LocalMin = new Vector3(-1f, 0f, -1f),
            LocalMax = new Vector3(1f, 0f, 1f)
        };
        var rotMat = Matrix4x4.CreateRotationX(MathF.PI * 0.5f) * Matrix4x4.CreateTranslation(new Vector3(5f, 2f, 3f));
        var farMat = Matrix4x4.CreateTranslation(new Vector3(120f, 0f, 0f));
        var snap = new Scene3DPreviewSnapshot
        {
            SceneTitle = "DepthOcclusionBubbleScene",
            UniqueMeshes = [uMesh],
            Items =
            [
                new Scene3DRenderItem
                {
                    Index = 0, MeshIndex = 0, Name = "NearWall", IsActive = true, IsCollider = false,
                    WorldMatrix = rotMat,
                    WorldMin = new Vector3(4f, 1f, 2.5f), WorldMax = new Vector3(6f, 3f, 3.5f)
                },
                new Scene3DRenderItem
                {
                    Index = 1, MeshIndex = 0, Name = "FarWall", IsActive = true, IsCollider = false,
                    WorldMatrix = farMat,
                    WorldMin = new Vector3(119f, -0.5f, -1f), WorldMax = new Vector3(121f, 0.5f, 1f)
                }
            ],
            BoundsMin = new Vector3(-10f, -5f, -10f),
            BoundsMax = new Vector3(130f, 10f, 10f),
            FocusBoundsMin = new Vector3(-10f, -5f, -10f),
            FocusBoundsMax = new Vector3(130f, 10f, 10f),
            RendererItemCount = 2,
            ColliderItemCount = 0
        };

        using var bubbleIndex = Scene3DColliderIndex.BuildFromSnapshot(snap, includeVisualMeshFallbackWhenNoColliders: false);
        Assert.Equal(0, bubbleIndex.VisualMeshBubbleVersion);

        Assert.True(bubbleIndex.UpdateVisualMeshProximityBubble(snap, Vector3.Zero, bubbleRadius: 48f, recenterThreshold: 16f));
        Assert.Equal(1, bubbleIndex.VisualMeshBubbleVersion);
        Assert.Equal(1, bubbleIndex.VisualMeshBubbleColliderCount);

        // Staying within recenterThreshold keeps version unchanged
        Assert.False(bubbleIndex.UpdateVisualMeshProximityBubble(snap, new Vector3(4f, 0f, 0f), bubbleRadius: 48f, recenterThreshold: 16f));
        Assert.Equal(1, bubbleIndex.VisualMeshBubbleVersion);

        using var triBuf = new Scene3DDepthOcclusionTriangleBuffer();
        int bubbleTris = bubbleIndex.ExportDepthOcclusionTriangles(triBuf, ColliderQueryFilter.VisualMeshOnlyDefault);
        Assert.Equal(2, bubbleTris);
        Assert.Equal(6, triBuf.VertexCount);
        Assert.Equal(18, triBuf.FloatCount);
        Assert.True(triBuf.EstimatedRetainedBytes > 0);

        // Verify world transform applied to vertices: local (-1, 0, -1) rotated +90 deg around X -> (-1, 1, 0) + (5, 2, 3) = (4, 3, 3)
        var verts = triBuf.WorldTrianglePositions;
        bool foundExpectedCorner = false;
        for (int v = 0; v < triBuf.VertexCount; v++)
        {
            var p = new Vector3(verts[v * 3], verts[v * 3 + 1], verts[v * 3 + 2]);
            Assert.True(float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z));
            if (Vector3.Distance(p, Vector3.Transform(new Vector3(-1f, 0f, -1f), rotMat)) < 1e-3f)
            {
                foundExpectedCorner = true;
            }
        }
        Assert.True(foundExpectedCorner, "Expected exact world-transformed vertex from visual-mesh proximity bubble.");

        // Moving > 16m recenters and bumps version to 2
        Assert.True(bubbleIndex.UpdateVisualMeshProximityBubble(snap, new Vector3(115f, 0f, 0f), bubbleRadius: 48f, recenterThreshold: 16f));
        Assert.Equal(2, bubbleIndex.VisualMeshBubbleVersion);

        // Clearing bubble bumps version to 3 and exports 0 triangles
        bubbleIndex.ClearVisualMeshProximityBubble();
        Assert.Equal(3, bubbleIndex.VisualMeshBubbleVersion);
        Assert.Equal(0, bubbleIndex.ExportDepthOcclusionTriangles(triBuf, ColliderQueryFilter.VisualMeshOnlyDefault));

        // 2. All 5 solid collider types export cleanly (triggers excluded)
        using var solidBuilder = new Scene3DColliderIndexBuilder(8);
        solidBuilder.AddBoxCollider(Vector3.Zero, new Vector3(1f, 2f, 0.5f), Matrix4x4.CreateTranslation(new Vector3(0f, 2f, 4f)), 0, true, false, 0);
        solidBuilder.AddSphereCollider(Vector3.Zero, 1.0f, Matrix4x4.CreateTranslation(new Vector3(4f, 1f, 0f)), 0, true, false, 1);
        solidBuilder.AddCapsuleCollider(Vector3.Zero, 0.5f, 2.5f, 1, Matrix4x4.CreateTranslation(new Vector3(-4f, 1.25f, 0f)), 0, true, false, 2);
        solidBuilder.AddBoxCollider(Vector3.Zero, new Vector3(2f, 2f, 2f), Matrix4x4.Identity, 0, true, isTrigger: true, 3);

        // 5x5 terrain (16 cells, 1 hole -> 15 cells * 2 = 30 triangles)
        var heights = new short[25];
        var holes = new byte[16];
        Array.Fill(holes, (byte)1);
        holes[0] = 0; // punch 1 hole
        var terrain = new Scene3DTerrainColliderAsset(heights, holes, 5, 5, 1f, 1f, 0.001f, 2f, copyIntoPool: true);
        int tId = solidBuilder.RegisterTerrainAsset(terrain);
        solidBuilder.AddTerrainColliderInstance(tId, Matrix4x4.Identity, 0, true, false, 4);

        using var solidIndex = solidBuilder.Build();
        int solidTris = solidIndex.ExportDepthOcclusionTriangles(triBuf, ColliderQueryFilter.SolidWalkDefault);
        // Box (12) + Sphere (120) + Capsule (120) + Terrain (30) = 282 triangles; trigger box must NOT be included
        Assert.Equal(12 + 120 + 120 + 30, solidTris);

        // Release / Dispose deterministically zeroes retained bytes
        triBuf.Release();
        Assert.Equal(0L, triBuf.EstimatedRetainedBytes);
        Assert.True(triBuf.IsEmpty);
        triBuf.Dispose();
        Assert.True(triBuf.IsDisposed);
        Assert.Equal(0L, triBuf.EstimatedRetainedBytes);
    }

    [Fact]
    public void ContactShadow_AttenuationJumpFadeTiltedNormalAndLightBias_ArePhysicallyAccurate()
    {
        // 1. Pure attenuation formula: Height == 0 -> 1.0, Height == 1.0 -> exp(-1.8)
        Assert.Equal(1.0f, WalkContactShadowParams.ComputeHeightAttenuation(0f), precision: 5);
        Assert.Equal(MathF.Exp(-1.8f), WalkContactShadowParams.ComputeHeightAttenuation(1.0f), precision: 5);

        // 2. Grounded vs Jump apex in real WalkController
        using var flatBuilder = new Scene3DColliderIndexBuilder(2);
        flatBuilder.AddBoxCollider(new Vector3(0f, -0.5f, 0f), new Vector3(20f, 0.5f, 20f), Matrix4x4.Identity, 0, true, false, 0);
        using var flatIndex = flatBuilder.Build();

        var walk = new Scene3DWalkController { IsThirdPerson = true };
        var filter = ColliderQueryFilter.SolidWalkDefault;
        var idle = new WalkInputState(0f, 0f);
        walk.Teleport(new Vector3(0f, 0.05f, 0f), yawRadians: 0f, pitchRadians: 0f);
        for (int i = 0; i < 30; i++) walk.Step(flatIndex, in idle, 1f / 60f, filter);

        Assert.True(walk.IsGrounded);
        Assert.Equal(0f, walk.HeightAboveGround, precision: 4);
        Assert.True(walk.HasGroundBeneath);

        var sunDir = Vector3.Normalize(new Vector3(0.6f, 0.6f, 0.4f));
        var groundedShadow = walk.ComputeContactShadow(sunDir);
        Assert.True(groundedShadow.IsVisible);
        Assert.Equal(WalkContactShadowParams.BaseGroundedOpacity, groundedShadow.Opacity, precision: 4);
        Assert.True(groundedShadow.GroundNormal.Y > 0.999f);
        Assert.InRange(groundedShadow.CenterWorld.Y, 0.004f, 0.015f);
        // Sun is at (+X, +Y, +Z), so shadow center must shift away from sun toward (-X, -Z)
        Assert.True(groundedShadow.CenterWorld.X < -0.01f && groundedShadow.CenterWorld.Z < -0.01f,
            $"Expected shadow biased away from sun (+X,+Z), got center={groundedShadow.CenterWorld}");

        // Jump and track peak apex shadow fade + widening
        var jump = new WalkInputState(0f, 0f, jumpPressed: true, jumpHeld: true);
        walk.Step(flatIndex, in jump, 1f / 60f, filter);
        float maxHeight = 0f;
        WalkContactShadowParams apexShadow = default;
        for (int i = 0; i < 40; i++)
        {
            walk.Step(flatIndex, in idle, 1f / 60f, filter);
            if (walk.HeightAboveGround > maxHeight)
            {
                maxHeight = walk.HeightAboveGround;
                apexShadow = walk.ComputeContactShadow(sunDir);
            }
        }
        Assert.True(maxHeight > 1.0f, $"Expected jump apex height > 1.0m, got {maxHeight:F3}m");
        Assert.True(apexShadow.IsVisible);
        Assert.True(apexShadow.Opacity < groundedShadow.Opacity * 0.25f,
            $"Expected apex shadow opacity smoothly attenuated: grounded={groundedShadow.Opacity:F3}, apex={apexShadow.Opacity:F3}");
        Assert.True(apexShadow.Radius > groundedShadow.Radius * 1.15f,
            $"Expected apex shadow radius wider than grounded: grounded={groundedShadow.Radius:F3}, apex={apexShadow.Radius:F3}");

        // 3. Tilted 30-degree ramp alignment + dual foot-sole contact telemetry
        using var rampBuilder = new Scene3DColliderIndexBuilder(2);
        float slopeRad = 30f * (MathF.PI / 180f);
        var rampMat = Matrix4x4.CreateRotationZ(slopeRad) * Matrix4x4.CreateTranslation(new Vector3(0f, -0.5f / MathF.Cos(slopeRad), 0f));
        rampBuilder.AddBoxCollider(Vector3.Zero, new Vector3(12f, 0.5f, 12f), rampMat, 0, true, false, 0);
        using var rampIndex = rampBuilder.Build();

        walk.Teleport(new Vector3(0f, 0.4f, 0f), yawRadians: 0f, pitchRadians: 0f);
        for (int i = 0; i < 50; i++) walk.Step(rampIndex, in idle, 1f / 60f, filter);
        Assert.True(walk.IsGrounded);

        var ik = new WalkFootIkTelemetry(
            pelvisOffsetY: -0.05f,
            leftFootTargetOffsetY: 0.05f,
            rightFootTargetOffsetY: -0.05f,
            leftFootWeight: 0.95f,
            rightFootWeight: 0.90f,
            leftFootHit: true,
            rightFootHit: true,
            leftGroundNormalLocal: Vector3.UnitY,
            rightGroundNormalLocal: Vector3.UnitY);

        var rampShadow = walk.ComputeContactShadow(
            sunDir,
            in ik,
            leftFootWorldPosition: walk.FeetPosition + new Vector3(0.15f, 0f, 0.05f),
            rightFootWorldPosition: walk.FeetPosition + new Vector3(-0.15f, 0f, -0.05f),
            includeFootContacts: true);
        Assert.True(rampShadow.IsVisible);
        Assert.True(Vector3.Dot(rampShadow.GroundNormal, Vector3.Normalize(walk.GroundNormal)) > 0.999f);
        Assert.True(MathF.Abs(rampShadow.GroundNormal.X) > 0.45f, $"Expected 30-deg tilted normal, got {rampShadow.GroundNormal}");
        Assert.True(rampShadow.LeftFootContactStrength > 0.85f && rampShadow.RightFootContactStrength > 0.80f);

        // 4. Empty void -> shadow hidden
        walk.Step(null, in idle, 1f / 60f, filter);
        Assert.False(walk.HasGroundBeneath);
        Assert.False(walk.ComputeContactShadow(sunDir).IsVisible);
    }

    [Fact]
    public void TurnLeanAndIrregularVisualMeshCameraDamping_ClampCleanlyAndAllocateZeroBytes()
    {
        using var asset = Scene3DWalkCharacterAsset.LoadFromGlbFile(ResolveWalkAvatarPath());
        asset.ReleaseCpuGeometryAndImageData();
        var animator = new Scene3DWalkCharacterAnimator(asset) { EnableFootIk = true };
        var filter = ColliderQueryFilter.SolidWalkDefault;

        // 1. Irregular stepped rocky visual-mesh ramp (10 small uneven 0.08..0.14m bumpy ridges)
        using var rockyBuilder = new Scene3DColliderIndexBuilder(16);
        rockyBuilder.AddBoxCollider(new Vector3(0f, -0.5f, 0f), new Vector3(30f, 0.5f, 30f), Matrix4x4.Identity, 0, true, false, 0);
        for (int i = 0; i < 10; i++)
        {
            float ridgeH = 0.12f + (i % 2 == 0 ? 0.04f : -0.02f);
            float baseH = i * 0.10f + ridgeH;
            rockyBuilder.AddBoxCollider(
                new Vector3(0f, baseH * 0.5f, 2.0f + i * 0.60f),
                new Vector3(5f, baseH * 0.5f, 0.30f),
                Matrix4x4.Identity,
                0, true, false, i + 1);
        }
        using var rockyIndex = rockyBuilder.Build();

        var walk = new Scene3DWalkController { IsThirdPerson = true };
        walk.Teleport(new Vector3(0f, 0.02f, 0.5f), yawRadians: 0f, pitchRadians: -0.1f);
        var fwd = new WalkInputState(1f, 0f, sprintHeld: false);
        walk.ComputeCameraPose(rockyIndex, filter, out _, out _, out _);

        float prevRawY = walk.FeetPosition.Y;
        float prevCamY = walk.SmoothedCameraPivotY;
        float maxRawJump = 0f;
        float maxCamJump = 0f;
        float sumRawSq = 0f;
        float sumCamSq = 0f;

        for (int t = 0; t < 120; t++)
        {
            walk.Step(rockyIndex, in fwd, 1f / 60f, filter);
            float dRaw = MathF.Abs(walk.FeetPosition.Y - prevRawY);
            float dCam = MathF.Abs(walk.SmoothedCameraPivotY - prevCamY);
            if (dRaw > maxRawJump) maxRawJump = dRaw;
            if (dCam > maxCamJump) maxCamJump = dCam;
            sumRawSq += dRaw * dRaw;
            sumCamSq += dCam * dCam;
            prevRawY = walk.FeetPosition.Y;
            prevCamY = walk.SmoothedCameraPivotY;
        }
        float rawRms = MathF.Sqrt(sumRawSq / 120f);
        float camRms = MathF.Sqrt(sumCamSq / 120f);
        Assert.True(maxCamJump < maxRawJump, $"Expected vertical camera pivot damping to reduce peak step spike: raw={maxRawJump:F4}, cam={maxCamJump:F4}");
        Assert.True(camRms < rawRms, $"Expected damped camera pivot RMS jitter ({camRms:F5}) < raw feet RMS ({rawRms:F5})");

        // 2. Sharp running turns produce smooth spine/pelvis lean strictly clamped within +/-8 deg
        using var flatBuilder = new Scene3DColliderIndexBuilder(2);
        flatBuilder.AddBoxCollider(new Vector3(0f, -0.5f, 0f), new Vector3(40f, 0.5f, 40f), Matrix4x4.Identity, 0, true, false, 0);
        using var flatIndex = flatBuilder.Build();

        walk.Teleport(new Vector3(0f, 0.02f, 0f), yawRadians: 0f, pitchRadians: 0f);
        var sprintFwd = new WalkInputState(1f, 0f, sprintHeld: true);
        for (int t = 0; t < 25; t++)
        {
            walk.Step(flatIndex, in sprintFwd, 1f / 60f, filter);
            var m = walk.CreateMotionInput();
            animator.Update(1f / 60f, in m, flatIndex, filter);
        }

        // Sharp right/left turn input while sprinting
        var sharpTurn = new WalkInputState(0f, 1f, sprintHeld: true, deltaYawRadians: 0.08f);
        float peakAbsLean = 0f;
        for (int t = 0; t < 40; t++)
        {
            walk.Step(flatIndex, in sharpTurn, 1f / 60f, filter);
            var m = walk.CreateMotionInput();
            animator.Update(1f / 60f, in m, flatIndex, filter);
            float absLean = MathF.Abs(animator.CurrentTurnLeanRadians);
            Assert.True(absLean <= Scene3DWalkCharacterAnimator.MaxTurnLeanRadians + 1e-5f,
                $"Turn lean exceeded +/-8 deg clamp: {absLean * 180f / MathF.PI:F2} deg");
            if (absLean > peakAbsLean) peakAbsLean = absLean;
        }
        Assert.True(peakAbsLean > 0.015f, $"Expected noticeable smooth turn lean during sharp sprinting turn, got {peakAbsLean:F4} rad");

        // 3. Hot-loop zero-allocation & benchmark capture (600 ticks: physics + damping + turn lean + Foot IK + contact shadow)
        var sunDir = Vector3.Normalize(new Vector3(0.45f, 0.80f, 0.40f));
        var orbitInput = new WalkInputState(1f, 0.35f, sprintHeld: true, deltaYawRadians: 0.03f);
        for (int w = 0; w < 30; w++)
        {
            walk.Step(flatIndex, in orbitInput, 1f / 60f, filter);
            walk.ComputeCameraPose(flatIndex, filter, out _, out _, out _);
            var m = walk.CreateMotionInput();
            animator.Update(1f / 60f, in m, flatIndex, filter);
            _ = walk.ComputeContactShadow(sunDir, animator.LastIkTelemetry, includeFootContacts: true);
        }

        long alloc0 = GC.GetAllocatedBytesForCurrentThread();
        long ts0 = Stopwatch.GetTimestamp();
        const int benchTicks = 600;
        for (int i = 0; i < benchTicks; i++)
        {
            walk.Step(flatIndex, in orbitInput, 1f / 60f, filter);
            walk.ComputeCameraPose(flatIndex, filter, out _, out _, out _);
            var m = walk.CreateMotionInput();
            animator.Update(1f / 60f, in m, flatIndex, filter);
            var avatarWorld = walk.ComputeAvatarWorldMatrix();
            animator.GetSolvedFootWorldPositions(in avatarWorld, out var lf, out var rf);
            _ = walk.ComputeContactShadow(sunDir, animator.LastIkTelemetry, lf, rf, includeFootContacts: true);
        }
        double benchMs = Stopwatch.GetElapsedTime(ts0).TotalMilliseconds;
        long allocDelta = GC.GetAllocatedBytesForCurrentThread() - alloc0;
        Assert.Equal(0L, allocDelta);

        WriteDepthShadowBenchmarkReportIfScratchWritable(
            benchTicks,
            benchMs,
            allocDelta,
            rawRms,
            camRms,
            peakAbsLean * 180f / MathF.PI);
    }

    [Fact]
    public void CustomGlbAvatars_StaticAndNonHumanoidRiggedNormalizeToCapsule_AndPureMvvmSelectorSwitchesCleanly()
    {
        const float targetCapsuleHeight = 1.70f;

        // 1. Synthetic static (non-skinned) GLB spanning Y in [-0.5, 3.5] (height = 4.0m)
        byte[] staticGlb = BuildSyntheticGlb(
            minY: -0.5f,
            maxY: 3.5f,
            includeSkin: false,
            includeAnimation: false);
        using (var ms = new MemoryStream(staticGlb))
        using (var staticAsset = Scene3DWalkCharacterAsset.LoadFromGlbStream(ms, "synthetic_static.glb", normalizeToHeight: targetCapsuleHeight))
        {
            Assert.False(staticAsset.IsSkinned);
            Assert.Equal(1, staticAsset.JointCount);
            Assert.False(staticAsset.HumanoidRig.HasValidLegs);
            Assert.InRange(staticAsset.NormalizationScale, (targetCapsuleHeight / 4.0f) - 1e-4f, (targetCapsuleHeight / 4.0f) + 1e-4f);
            Assert.InRange(staticAsset.NormalizedBoundsMin.Y, -1e-4f, 1e-4f);
            Assert.InRange(staticAsset.NormalizedBoundsMax.Y, targetCapsuleHeight - 1e-3f, targetCapsuleHeight + 1e-3f);

            var animator = new Scene3DWalkCharacterAnimator(staticAsset) { EnableFootIk = true };
            var motion = new WalkCharacterMotionInput(2.0f, 0f, true, false, true, false, false, false, 0.5735f, Matrix4x4.Identity);
            animator.Update(1f / 60f, in motion, null, ColliderQueryFilter.SolidWalkDefault);
            Assert.Equal(Matrix4x4.Identity, animator.SkinMatrices[0]);

            long alloc0 = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 60; i++)
            {
                animator.Update(1f / 60f, in motion, null, ColliderQueryFilter.SolidWalkDefault);
            }
            Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - alloc0);
        }

        // 2. Synthetic non-humanoid rigged + animated GLB (bones "WingRoot"/"WingTip", clip "Flutter", Y in [0.2, 2.2] -> height = 2.0m)
        byte[] riggedGlb = BuildSyntheticGlb(
            minY: 0.2f,
            maxY: 2.2f,
            includeSkin: true,
            includeAnimation: true);
        using (var ms = new MemoryStream(riggedGlb))
        using (var riggedAsset = Scene3DWalkCharacterAsset.LoadFromGlbStream(ms, "synthetic_creature.glb", normalizeToHeight: targetCapsuleHeight))
        {
            Assert.True(riggedAsset.IsSkinned);
            Assert.Equal(2, riggedAsset.JointCount);
            Assert.False(riggedAsset.HumanoidRig.HasValidLegs);
            Assert.True(riggedAsset.Animations.ContainsKey("Flutter"));
            Assert.InRange(riggedAsset.NormalizationScale, (targetCapsuleHeight / 2.0f) - 1e-4f, (targetCapsuleHeight / 2.0f) + 1e-4f);
            Assert.InRange(riggedAsset.NormalizedBoundsMin.Y, -1e-4f, 1e-4f);
            Assert.InRange(riggedAsset.NormalizedBoundsMax.Y, targetCapsuleHeight - 1e-3f, targetCapsuleHeight + 1e-3f);

            var animator = new Scene3DWalkCharacterAnimator(riggedAsset) { EnableFootIk = true };
            Assert.Equal("Flutter", animator.ActiveClipName);
            var motion = new WalkCharacterMotionInput(1.5f, 0f, true, false, true, false, false, false, 0.5735f, Matrix4x4.Identity);
            for (int i = 0; i < 15; i++)
            {
                animator.Update(1f / 60f, in motion, null, ColliderQueryFilter.SolidWalkDefault);
            }
            // Foot IK safely disabled without crashing, while WingTip bone animates!
            Assert.False(animator.LastIkTelemetry.LeftFootHit || animator.LastIkTelemetry.RightFootHit);
            Assert.NotEqual(Matrix4x4.Identity, animator.SkinMatrices[1]);
        }

        // 3. Malformed GLB fails cleanly with InvalidDataException
        using (var badMs = new MemoryStream(Encoding.ASCII.GetBytes("NOT_A_VALID_GLB_FILE")))
        {
            Assert.Throws<InvalidDataException>(() => Scene3DWalkCharacterAsset.LoadFromGlbStream(badMs, "corrupt.glb"));
        }

        // 4. Pure-MVVM Scene3DPreviewViewModel avatar mode switching (Character <-> Capsule <-> Custom .glb)
        var vm = new Scene3DPreviewViewModel(isShaderViewAvailable: () => true);
        Assert.Equal(["Character", "Capsule", "Custom .glb"], vm.WalkAvatarModeOptions);
        Assert.Equal(Scene3DWalkAvatarMode.Character, vm.WalkAvatarMode);
        Assert.False(vm.BrowseCustomWalkAvatarCommand.CanExecute(null));

        vm.IsWalkModeEnabled = true;
        Assert.True(vm.BrowseCustomWalkAvatarCommand.CanExecute(null));

        int avatarChangedCount = 0;
        int browseRequestedCount = 0;
        vm.WalkAvatarChanged += () => avatarChangedCount++;
        vm.BrowseCustomWalkAvatarRequested += () => browseRequestedCount++;

        // Switch to Capsule
        vm.SelectedWalkAvatarModeIndex = 1;
        Assert.Equal(Scene3DWalkAvatarMode.Capsule, vm.WalkAvatarMode);
        Assert.Equal(1, avatarChangedCount);
        Assert.Equal(0, browseRequestedCount);

        // Switch to Custom .glb with no path triggers browse request; cancelling reverts cleanly to Character
        vm.SelectedWalkAvatarModeIndex = 2;
        Assert.Equal(Scene3DWalkAvatarMode.CustomGlb, vm.WalkAvatarMode);
        Assert.Equal(1, browseRequestedCount);
        vm.ResetCustomWalkAvatarSelectionIfEmpty();
        Assert.Equal(Scene3DWalkAvatarMode.Character, vm.WalkAvatarMode);

        // Apply custom path sets mode without triggering duplicate browse request
        vm.ApplyCustomWalkAvatarPath("custom_avatar.glb");
        Assert.Equal(Scene3DWalkAvatarMode.CustomGlb, vm.WalkAvatarMode);
        Assert.Equal("custom_avatar.glb", vm.CustomWalkAvatarPath);
        Assert.Equal(1, browseRequestedCount);
        Assert.Contains("custom_avatar.glb", vm.WalkAvatarToolTip);

        // Graceful error reporting updates tooltip & walk status
        vm.ReportCustomWalkAvatarLoadFailed("Corrupt GLB header");
        Assert.Equal("Corrupt GLB header", vm.CustomWalkAvatarError);
        Assert.Contains("Corrupt GLB header", vm.WalkStatusText);

        // Browse command explicitly triggers browse request
        vm.BrowseCustomWalkAvatarCommand.Execute(null);
        Assert.Equal(2, browseRequestedCount);
    }

    private static byte[] BuildSyntheticGlb(float minY, float maxY, bool includeSkin, bool includeAnimation)
    {
        // Build binary chunk: 3 vertices (positions + normals), 3 ushort indices, optional joints/weights/IBMs/anim
        using var bin = new MemoryStream();
        void Align4()
        {
            while ((bin.Length & 3) != 0) bin.WriteByte(0);
        }
        int WriteBytes(ReadOnlySpan<byte> data)
        {
            Align4();
            int off = (int)bin.Position;
            bin.Write(data);
            return off;
        }
        int WriteFloats(params float[] vals)
        {
            var bytes = new byte[vals.Length * 4];
            for (int i = 0; i < vals.Length; i++)
                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 4, 4), vals[i]);
            return WriteBytes(bytes);
        }
        int WriteUShorts(params ushort[] vals)
        {
            var bytes = new byte[vals.Length * 2];
            for (int i = 0; i < vals.Length; i++)
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i * 2, 2), vals[i]);
            return WriteBytes(bytes);
        }

        int posOff = WriteFloats(
            -0.5f, minY, 0f,
             0.5f, minY, 0f,
             0.0f, maxY, 0f);
        int nrmOff = WriteFloats(
            0f, 0f, 1f,
            0f, 0f, 1f,
            0f, 0f, 1f);
        int idxOff = WriteUShorts(0, 1, 2);

        var bufferViews = new List<object>
        {
            new { buffer = 0, byteOffset = posOff, byteLength = 36 },
            new { buffer = 0, byteOffset = nrmOff, byteLength = 36 },
            new { buffer = 0, byteOffset = idxOff, byteLength = 6 }
        };
        var accessors = new List<object>
        {
            new { bufferView = 0, componentType = 5126, count = 3, type = "VEC3" },
            new { bufferView = 1, componentType = 5126, count = 3, type = "VEC3" },
            new { bufferView = 2, componentType = 5123, count = 3, type = "SCALAR" }
        };

        var attrs = new Dictionary<string, int>
        {
            ["POSITION"] = 0,
            ["NORMAL"] = 1
        };

        List<object>? skins = null;
        List<object>? animations = null;
        var nodes = new List<object>();

        if (includeSkin)
        {
            int jntOff = WriteBytes([0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0]);
            int wgtOff = WriteFloats(1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0);
            int ibmOff = WriteFloats(
                1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1,
                1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1);

            int jBv = bufferViews.Count;
            bufferViews.Add(new { buffer = 0, byteOffset = jntOff, byteLength = 12 });
            int wBv = bufferViews.Count;
            bufferViews.Add(new { buffer = 0, byteOffset = wgtOff, byteLength = 48 });
            int ibmBv = bufferViews.Count;
            bufferViews.Add(new { buffer = 0, byteOffset = ibmOff, byteLength = 128 });

            int jAcc = accessors.Count;
            accessors.Add(new { bufferView = jBv, componentType = 5121, count = 3, type = "VEC4" });
            int wAcc = accessors.Count;
            accessors.Add(new { bufferView = wBv, componentType = 5126, count = 3, type = "VEC4" });
            int ibmAcc = accessors.Count;
            accessors.Add(new { bufferView = ibmBv, componentType = 5126, count = 2, type = "MAT4" });

            attrs["JOINTS_0"] = jAcc;
            attrs["WEIGHTS_0"] = wAcc;

            nodes.Add(new { name = "WingRoot", children = new[] { 1 } });
            nodes.Add(new { name = "WingTip", translation = new[] { 0f, 1f, 0f } });
            nodes.Add(new { name = "CreatureMesh", mesh = 0, skin = 0 });
            skins = [new { joints = new[] { 0, 1 }, inverseBindMatrices = ibmAcc }];

            if (includeAnimation)
            {
                var q0 = Quaternion.Identity;
                var q1 = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.8f);
                int tOff = WriteFloats(0f, 0.5f);
                int rOff = WriteFloats(q0.X, q0.Y, q0.Z, q0.W, q1.X, q1.Y, q1.Z, q1.W);

                int tBv = bufferViews.Count;
                bufferViews.Add(new { buffer = 0, byteOffset = tOff, byteLength = 8 });
                int rBv = bufferViews.Count;
                bufferViews.Add(new { buffer = 0, byteOffset = rOff, byteLength = 32 });

                int tAcc = accessors.Count;
                accessors.Add(new { bufferView = tBv, componentType = 5126, count = 2, type = "SCALAR" });
                int rAcc = accessors.Count;
                accessors.Add(new { bufferView = rBv, componentType = 5126, count = 2, type = "VEC4" });

                animations =
                [
                    new
                    {
                        name = "Flutter",
                        samplers = new[] { new { input = tAcc, output = rAcc, interpolation = "LINEAR" } },
                        channels = new[] { new { sampler = 0, target = new { node = 1, path = "rotation" } } }
                    }
                ];
            }
        }
        else
        {
            nodes.Add(new { name = "StaticAvatar", mesh = 0 });
        }

        Align4();
        byte[] binBytes = bin.ToArray();

        var gltfObj = new Dictionary<string, object>
        {
            ["asset"] = new { version = "2.0" },
            ["buffers"] = new[] { new { byteLength = binBytes.Length } },
            ["bufferViews"] = bufferViews,
            ["accessors"] = accessors,
            ["nodes"] = nodes,
            ["meshes"] = new[]
            {
                new
                {
                    name = "AvatarMesh",
                    primitives = new[] { new { attributes = attrs, indices = 2 } }
                }
            }
        };
        if (skins != null) gltfObj["skins"] = skins;
        if (animations != null) gltfObj["animations"] = animations;

        byte[] rawJson = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(gltfObj));
        int paddedJsonLen = (rawJson.Length + 3) & ~3;
        var jsonBytes = new byte[paddedJsonLen];
        Buffer.BlockCopy(rawJson, 0, jsonBytes, 0, rawJson.Length);
        for (int i = rawJson.Length; i < paddedJsonLen; i++) jsonBytes[i] = 0x20;

        int totalLen = 12 + 8 + jsonBytes.Length + 8 + binBytes.Length;
        var glb = new byte[totalLen];
        glb[0] = (byte)'g'; glb[1] = (byte)'l'; glb[2] = (byte)'T'; glb[3] = (byte)'F';
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(4, 4), 2u);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(8, 4), (uint)totalLen);

        int cursor = 12;
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(cursor, 4), (uint)jsonBytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(cursor + 4, 4), 0x4E4F534Au);
        cursor += 8;
        Buffer.BlockCopy(jsonBytes, 0, glb, cursor, jsonBytes.Length);
        cursor += jsonBytes.Length;

        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(cursor, 4), (uint)binBytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(cursor + 4, 4), 0x004E4942u);
        cursor += 8;
        Buffer.BlockCopy(binBytes, 0, glb, cursor, binBytes.Length);
        return glb;
    }

    private static void WriteDepthShadowBenchmarkReportIfScratchWritable(
        int ticks,
        double totalMs,
        long allocDelta,
        float rawCameraStepRms,
        float dampedCameraStepRms,
        float peakTurnLeanDeg)
    {
        try
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            string? repoRoot = null;
            for (int depth = 0; depth < 8 && dir != null; depth++, dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "AssetStudio.sln")))
                {
                    repoRoot = dir.FullName;
                    break;
                }
            }
            if (repoRoot == null) return;

            // Measure depth-occlusion triangle export throughput on a 100-box + 400-tri proximity bubble
            using var b = new Scene3DColliderIndexBuilder(104);
            for (int i = 0; i < 100; i++)
            {
                b.AddBoxCollider(Vector3.Zero, new Vector3(1f, 2f, 1f), Matrix4x4.CreateTranslation(new Vector3((i % 10) * 3f, 1f, (i / 10) * 3f)), 0, true, false, i);
            }
            using var idx = b.Build();
            using var triBuf = new Scene3DDepthOcclusionTriangleBuffer();
            long dTs0 = Stopwatch.GetTimestamp();
            int exportedTris = idx.ExportDepthOcclusionTriangles(triBuf, ColliderQueryFilter.SolidWalkDefault);
            double exportMs = Stopwatch.GetElapsedTime(dTs0).TotalMilliseconds;
            triBuf.Release();
            long retainedAfterRelease = triBuf.EstimatedRetainedBytes;

            string outDir = Path.Combine(repoRoot, "scratch", "benchmarks", "walk-depth-shadow");
            Directory.CreateDirectory(outDir);
            string outPath = Path.Combine(outDir, "benchmarks.json");
            var payload = new
            {
                generatedUtc = DateTime.UtcNow,
                before = new
                {
                    unifiedShaderDepthOcclusionSupported = false,
                    contactShadowSupported = false,
                    heightAboveGroundProbeSupported = false,
                    turnLeanSupported = false,
                    cameraVerticalPivotDampingSupported = false,
                    customGlbStaticAndNonHumanoidSupported = false,
                    physicsPlusAnimPlusFootIkAvgFrameMs = 0.0426,
                    physicsPlusAnimPlusFootIkPerFrameAllocBytes = 0,
                    rockyRampRawCameraVerticalRmsMeters = Math.Round(rawCameraStepRms, 5)
                },
                after = new
                {
                    unifiedShaderDepthOcclusionSupported = true,
                    depthOcclusionExportTriangles = exportedTris,
                    depthOcclusionExportMs = Math.Round(exportMs, 4),
                    depthOcclusionRetainedBytesAfterRelease = retainedAfterRelease,
                    contactShadowSupported = true,
                    heightAboveGroundProbeSupported = true,
                    turnLeanSupported = true,
                    peakTurnLeanDegrees = Math.Round(peakTurnLeanDeg, 2),
                    cameraVerticalPivotDampingSupported = true,
                    rockyRampDampedCameraVerticalRmsMeters = Math.Round(dampedCameraStepRms, 5),
                    cameraJitterReductionPercent = rawCameraStepRms > 1e-6f
                        ? Math.Round((1.0 - (dampedCameraStepRms / rawCameraStepRms)) * 100.0, 2)
                        : 0.0,
                    customGlbStaticAndNonHumanoidSupported = true,
                    fullWalkTickCount = ticks,
                    fullWalkTotalElapsedMs = Math.Round(totalMs, 3),
                    fullWalkAvgFrameMs = Math.Round(totalMs / ticks, 4),
                    fullWalkPerFrameAllocatedBytes = allocDelta
                }
            };
            File.WriteAllText(outPath, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // Non-fatal in read-only or sandboxed test environments.
        }
    }

    private static void WriteBenchmarkReportIfScratchWritable(
        Scene3DWalkCharacterAsset asset,
        int ticks,
        double totalMs,
        long allocDelta)
    {
        try
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            string? repoRoot = null;
            for (int depth = 0; depth < 8 && dir != null; depth++, dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "AssetStudio.sln")))
                {
                    repoRoot = dir.FullName;
                    break;
                }
            }
            if (repoRoot == null) return;

            string outDir = Path.Combine(repoRoot, "scratch", "benchmarks", "walk-character");
            Directory.CreateDirectory(outDir);
            string outPath = Path.Combine(outDir, "benchmarks.json");
            var payload = new
            {
                generatedUtc = DateTime.UtcNow,
                assetBytesOnDisk = File.Exists(asset.SourcePath) ? new FileInfo(asset.SourcePath).Length : 0L,
                vertexCount = asset.VertexCount,
                triangleCount = asset.IndexCount / 3,
                jointCount = asset.JointCount,
                materialBatches = asset.DrawBatches.Length,
                animationClips = asset.Animations.Count,
                retainedCpuBytesAfterGpuUpload = asset.EstimatedRetainedCpuBytes,
                physicsPlusAnimPlusFootIkTicks = ticks,
                totalElapsedMs = Math.Round(totalMs, 3),
                avgFrameMs = Math.Round(totalMs / ticks, 4),
                perFrameAllocatedBytes = allocDelta
            };
            File.WriteAllText(outPath, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // Non-fatal in read-only or sandboxed test environments.
        }
    }

    [Fact]
    public void WalkModeEntry_UnresolvedGiantVisualMeshesAndEnclosingNativeBoxes_NeverTeleportAvatarOutOfMap()
    {
        // 1. Visual-mesh proximity bubble with an unresolved 2000m skybox mesh, an unresolved 1000m terrain,
        //    and a real ground mesh quad beneath the camera at (44.8, 36.0, 116.3).
        float[] groundVerts =
        [
            -20f, 0f, -20f, 0f, 1f, 0f, 0f, 0f,
             20f, 0f, -20f, 0f, 1f, 0f, 1f, 0f,
             20f, 0f,  20f, 0f, 1f, 0f, 1f, 1f,
            -20f, 0f,  20f, 0f, 1f, 0f, 0f, 1f
        ];
        int[] groundIdx = [0, 2, 1, 0, 3, 2];
        var groundPayload = new Scene3DMeshGeometryPayload
        {
            InterleavedPosNormUv = groundVerts,
            Indices = groundIdx,
            OccluderMesh = Scene3DOccluderMesh.FromInterleavedPosNormUv(groundVerts, groundIdx, 8)
        };

        var skyDomeUnresolved = new Scene3DUniqueMesh
        {
            MeshIndex = 0,
            Name = "GiantSkyDome_Unresolved",
            LocalMin = new Vector3(-1000f, -1000f, -1000f),
            LocalMax = new Vector3(1000f, 1000f, 1000f)
        };
        var terrainUnresolved = new Scene3DUniqueMesh
        {
            MeshIndex = 1,
            Name = "Terrain_Unresolved",
            MeshSourceFileName = "level0",
            MeshPathId = 999999,
            LocalMin = new Vector3(-500f, 0f, 0f),
            LocalMax = new Vector3(500f, 150f, 1000f)
        };
        var groundMesh = new Scene3DUniqueMesh
        {
            MeshIndex = 2,
            Name = "MeadowGround",
            PreparedGeometry = groundPayload,
            LocalMin = new Vector3(-20f, 0f, -20f),
            LocalMax = new Vector3(20f, 0f, 20f)
        };

        var camPos = new Vector3(44.8f, 36.0f, 116.3f);
        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "OpenWorldLazySpawn",
            UniqueMeshes = [skyDomeUnresolved, terrainUnresolved, groundMesh],
            Items =
            [
                new Scene3DRenderItem
                {
                    Index = 0, MeshIndex = 0, Name = "SkyDome", IsActive = true, IsCollider = false,
                    WorldMatrix = Matrix4x4.Identity,
                    WorldMin = new Vector3(-1000f, -1000f, -1000f), WorldMax = new Vector3(1000f, 1000f, 1000f)
                },
                new Scene3DRenderItem
                {
                    Index = 1, MeshIndex = 1, Name = "Terrain", TerrainDataId = "terrain_1", IsActive = true, IsCollider = false,
                    WorldMatrix = Matrix4x4.Identity,
                    WorldMin = new Vector3(-500f, 0f, 0f), WorldMax = new Vector3(500f, 150f, 1000f)
                },
                new Scene3DRenderItem
                {
                    Index = 2, MeshIndex = 2, Name = "Meadow", IsActive = true, IsCollider = false,
                    WorldMatrix = Matrix4x4.CreateTranslation(new Vector3(45f, 20f, 116f)),
                    WorldMin = new Vector3(25f, 19.9f, 96f), WorldMax = new Vector3(65f, 20.1f, 136f)
                }
            ],
            BoundsMin = new Vector3(-1000f, -1000f, -1000f),
            BoundsMax = new Vector3(1000f, 1000f, 1000f),
            FocusBoundsMin = new Vector3(25f, 19.9f, 96f),
            FocusBoundsMax = new Vector3(65f, 40f, 136f),
            RendererItemCount = 3,
            ColliderItemCount = 0
        };

        using (var visIndex = Scene3DColliderIndex.BuildFromSnapshot(snapshot, includeVisualMeshFallbackWhenNoColliders: false, skipNativeColliders: true))
        {
            Assert.True(visIndex.UpdateVisualMeshProximityBubble(snapshot, camPos, bubbleRadius: 48f, recenterThreshold: 16f));
            // Only the real resolved triangle mesh enters the bubble; unresolved skybox/terrain never turn into giant solid boxes.
            Assert.Equal(1, visIndex.VisualMeshBubbleColliderCount);

            var freeCam = new FreeFlyCameraState { Position = camPos, YawRadians = 0.25f, PitchRadians = -0.35f };
            var walk = new Scene3DWalkController { IsThirdPerson = true };
            var filter = ColliderQueryFilter.SolidWalkDefault with { IncludeVisualFallback = true, OnlyVisualFallback = true };

            walk.SyncFromFreeCamera(freeCam, visIndex, filter, snapToGroundIfWithinProbe: false);
            walk.ComputeCameraPose(visIndex, filter, out var spawnEye, out _, out _);

            Assert.True(Vector3.Distance(spawnEye, camPos) < 0.25f, $"Camera must stay at spawn pose, got {spawnEye}");
            Assert.InRange(walk.FeetPosition.X, camPos.X - 4f, camPos.X + 4f);
            Assert.InRange(walk.FeetPosition.Z, camPos.Z - 4f, camPos.Z + 4f);

            var idle = default(WalkInputState);
            for (int i = 0; i < 180; i++)
            {
                walk.Step(visIndex, in idle, 1f / 60f, filter);
            }

            Assert.True(walk.IsGrounded);
            Assert.InRange(walk.FeetPosition.Y, 19.95f, 20.10f);
            Assert.InRange(walk.FeetPosition.Z, camPos.Z - 4f, camPos.Z + 4f);
        }

        // 2. Explicit native giant enclosing BoxCollider (2000m cube) surrounding a real floor at Y = 20:
        //    spawning inside the giant non-trigger box must never eject the avatar to Z = 1000 or collapse the 3rd-person camera.
        using (var nativeBuilder = new Scene3DColliderIndexBuilder(4))
        {
            nativeBuilder.AddBoxCollider(Vector3.Zero, new Vector3(1000f, 1000f, 1000f), Matrix4x4.Identity, 0, true, isTrigger: false, 0);
            nativeBuilder.AddBoxCollider(new Vector3(45f, 19.5f, 116f), new Vector3(20f, 0.5f, 20f), Matrix4x4.Identity, 0, true, isTrigger: false, 1);
            using var nativeIndex = nativeBuilder.Build();

            var freeCam = new FreeFlyCameraState { Position = camPos, YawRadians = 0.2f, PitchRadians = -0.3f };
            var walk = new Scene3DWalkController { IsThirdPerson = true };
            var filter = ColliderQueryFilter.SolidWalkDefault;

            walk.SyncFromFreeCamera(freeCam, nativeIndex, filter, snapToGroundIfWithinProbe: false);
            Assert.InRange(walk.FeetPosition.Z, camPos.Z - 4f, camPos.Z + 4f);

            var idle = default(WalkInputState);
            for (int i = 0; i < 180; i++)
            {
                walk.Step(nativeIndex, in idle, 1f / 60f, filter);
            }

            Assert.True(walk.IsGrounded);
            Assert.InRange(walk.FeetPosition.Y, 19.95f, 20.10f);
            Assert.InRange(walk.FeetPosition.Z, camPos.Z - 4f, camPos.Z + 4f);

            walk.ComputeCameraPose(nativeIndex, filter, out var settledEye, out _, out _);
            Assert.True(Vector3.Distance(settledEye, walk.FeetPosition) > 1.5f,
                $"3rd-person camera arm should not collapse inside an enclosing box (dist={Vector3.Distance(settledEye, walk.FeetPosition):F2}m)");
        }
    }

    [Fact]
    public void WalkLocomotion_ClutterFilteringCalibratedSpeedBridgeStepUpAndSmoothToonNormals()
    {
        // 1. Non-solid visual clutter (foliage/grass/water/particles/lower LODs) skipped while opaque bridge/floor stays solid
        var opaqueFloor = new Scene3DRenderItem { Name = "StoneBridge", AlphaMode = 0, Layer = 0, LodGroupIndex = 0, LodMask = 1u };
        var lod1Dup = new Scene3DRenderItem { Name = "StoneBridge_LOD1", AlphaMode = 0, Layer = 0, LodGroupIndex = 0, LodMask = 2u };
        var grassCard = new Scene3DRenderItem { Name = "MeadowGrass_01", AlphaMode = 1, IsDoubleSided = true, Layer = 0 };
        var bushCutout = new Scene3DRenderItem { Name = "Bush_A", AlphaMode = 1, Layer = 0 };
        var waterPlane = new Scene3DRenderItem { Name = "PondWater", AlphaMode = 2, Layer = 4 };
        var vfxParticle = new Scene3DRenderItem { Name = "Sparkles", AlphaMode = 0, ShaderName = "Universal Render Pipeline/Particles/Unlit" };

        Assert.False(Scene3DColliderIndex.ShouldSkipNonSolidVisualMeshForWalk(opaqueFloor));
        Assert.True(Scene3DColliderIndex.ShouldSkipNonSolidVisualMeshForWalk(lod1Dup));
        Assert.True(Scene3DColliderIndex.ShouldSkipNonSolidVisualMeshForWalk(grassCard));
        Assert.True(Scene3DColliderIndex.ShouldSkipNonSolidVisualMeshForWalk(bushCutout));
        Assert.True(Scene3DColliderIndex.ShouldSkipNonSolidVisualMeshForWalk(waterPlane));
        Assert.True(Scene3DColliderIndex.ShouldSkipNonSolidVisualMeshForWalk(vfxParticle));

        // 2. Calibrated default Walk (4.5 m/s) & Run (9.0 m/s) speeds match animation calibration at ~1.0x cadence
        var cfg = WalkAvatarConfig.Default;
        Assert.Equal(4.5f, cfg.WalkSpeed, 3);
        Assert.Equal(9.0f, cfg.WalkSpeed * cfg.SprintMultiplier, 3);
        Assert.Equal(4.5f, Scene3DWalkCharacterAnimator.CalibratedWalkSpeed, 3);
        Assert.Equal(9.0f, Scene3DWalkCharacterAnimator.CalibratedRunSpeed, 3);

        var vm = new Scene3DPreviewViewModel(isShaderViewAvailable: () => true);
        Assert.Equal(4.5, vm.WalkMoveSpeed, 3);
        Assert.Equal(0.42, vm.WalkStepOffset, 3);

        // 3. Stepping onto a 0.30m bridge lip while brushing an adjacent bridge handrail succeeds cleanly
        using (var b = new Scene3DColliderIndexBuilder(8))
        {
            // Ground floor at Y=0
            b.AddBoxCollider(new Vector3(0f, -0.5f, 0f), new Vector3(20f, 0.5f, 20f), Matrix4x4.Identity, 0, true, false, 0);
            // Elevated bridge deck at Y=0.30 starting at Z=1.2
            b.AddBoxCollider(new Vector3(0f, 0.15f, 5.2f), new Vector3(2.0f, 0.15f, 4.0f), Matrix4x4.Identity, 0, true, false, 1);
            // Bridge handrail along X=+0.34 right next to the character shoulder
            b.AddBoxCollider(new Vector3(0.84f, 0.75f, 5.2f), new Vector3(0.5f, 0.75f, 4.5f), Matrix4x4.Identity, 0, true, false, 2);
            using var idx = b.Build();

            var walk = new Scene3DWalkController { IsThirdPerson = true };
            walk.Teleport(new Vector3(0f, 0.02f, 0.2f), yawRadians: 0f, pitchRadians: 0f);
            var filter = ColliderQueryFilter.SolidWalkDefault;
            var walkForwardRight = new WalkInputState(moveForward: 1f, moveRight: 0.25f);
            for (int i = 0; i < 90; i++)
            {
                walk.Step(idx, in walkForwardRight, 1f / 60f, filter);
            }

            Assert.True(walk.IsGrounded);
            Assert.True(walk.FeetPosition.Z > 2.5f, $"Character should walk onto bridge while brushing handrail, got Z={walk.FeetPosition.Z:F2}");
            Assert.InRange(walk.FeetPosition.Y, 0.28f, 0.36f);
        }

        // 4. Built-in WalkAvatar.glb packs unit smooth normals at stride 19 for seamless inverted-hull Toon outline
        string glbPath = ResolveWalkAvatarPath();
        using var asset = Scene3DWalkCharacterAsset.LoadFromGlbFile(glbPath);
        Assert.Equal(19, Scene3DWalkCharacterAsset.VertexFloatStride);
        var verts = asset.InterleavedVertices;
        Assert.Equal(asset.VertexCount * 19, verts.Length);
        for (int v = 0; v < Math.Min(asset.VertexCount, 512); v++)
        {
            int o = v * 19;
            var sn = new Vector3(verts[o + 16], verts[o + 17], verts[o + 18]);
            float len = sn.Length();
            Assert.InRange(len, 0.98f, 1.02f);
        }
    }

    [Fact]
    public void WalkLocomotion_IntentDrivenStopsImmediateInterruptsAndZeroStaleIdleState_AllocateZeroBytes()
    {
        using var asset = Scene3DWalkCharacterAsset.LoadFromGlbFile(ResolveWalkAvatarPath());
        asset.ReleaseCpuGeometryAndImageData();
        var filter = ColliderQueryFilter.SolidWalkDefault;

        using var flatBuilder = new Scene3DColliderIndexBuilder(4);
        flatBuilder.AddBoxCollider(new Vector3(0f, -0.5f, 0f), new Vector3(140f, 0.5f, 140f), Matrix4x4.Identity, 0, true, false, 0);
        // Solid wall at Z = 5.0m for wall-stop stale-intent verification
        flatBuilder.AddBoxCollider(new Vector3(0f, 2f, 5.5f), new Vector3(10f, 2f, 0.5f), Matrix4x4.Identity, 0, true, false, 1);
        using var flatIndex = flatBuilder.Build();

        const float dt = 1f / 60f;
        var idleIn = default(WalkInputState);
        var walkIn = new WalkInputState(1f, 0f);
        var runIn = new WalkInputState(1f, 0f, sprintHeld: true);

        // 0. Animator Reset() immediately evaluates Idle pose (never stuck in Bind/A-pose)
        var anim = new Scene3DWalkCharacterAnimator(asset) { EnableFootIk = true };
        var bindCheckAnim = new Scene3DWalkCharacterAnimator(asset) { EnableFootIk = false };
        bindCheckAnim.EvaluateBindPose();
        Assert.Equal(WalkLocomotionState.Idle, anim.CurrentState);
        Assert.Equal("Idle", anim.ActiveClipName);
        int rightArmIdx = asset.HumanoidRig.PelvisJoint >= 0 ? Math.Min(asset.JointCount - 1, 10) : 0;
        bool differsFromBind = false;
        for (int j = 0; j < asset.JointCount; j++)
        {
            if (MathF.Abs(anim.SkinMatrices[j].M11 - bindCheckAnim.SkinMatrices[j].M11) > 0.01f
                || MathF.Abs(anim.SkinMatrices[j].M12 - bindCheckAnim.SkinMatrices[j].M12) > 0.01f)
            {
                differsFromBind = true;
                break;
            }
        }
        Assert.True(differsFromBind && rightArmIdx >= 0, "Animator Reset() should initialize directly to Idle pose instead of Bind pose.");

        // 1. Walk -> Idle: starts stopping on frame 1 when keys release and settles to full Idle within <= 350 ms
        var walk = new Scene3DWalkController { IsThirdPerson = true };
        walk.Teleport(new Vector3(0f, 0.02f, -30f), 0f, 0f);
        for (int i = 0; i < 60; i++)
        {
            walk.Step(flatIndex, in walkIn, dt, filter);
            var m = walk.CreateMotionInput();
            anim.Update(dt, in m, flatIndex, filter);
        }
        Assert.Equal(WalkLocomotionState.Walk, anim.CurrentState);
        Assert.Equal("Walk", anim.ActiveClipName);

        var walkStopClips = new List<string> { anim.ActiveClipName };
        int walkStartIdleFrame = -1;
        int walkFramesToIdle = -1;
        for (int f = 1; f <= 120; f++)
        {
            walk.Step(flatIndex, in idleIn, dt, filter);
            var m = walk.CreateMotionInput();
            anim.Update(dt, in m, flatIndex, filter);
            if (walkStopClips[^1] != anim.ActiveClipName) walkStopClips.Add(anim.ActiveClipName);
            if (walkStartIdleFrame < 0 && anim.CurrentState == WalkLocomotionState.Idle) walkStartIdleFrame = f;
            if (anim.ActiveClipName == "Idle" && !anim.IsPlayingBridge)
            {
                walkFramesToIdle = f;
                break;
            }
        }
        double walkToIdleMs = walkFramesToIdle * dt * 1000.0;
        Assert.Equal(1, walkStartIdleFrame);
        Assert.Equal(["Walk", "Walk_to_Idle", "Idle"], walkStopClips);
        Assert.InRange(walkToIdleMs, 150.0, 350.0);

        // 2. Run -> Idle: transitions directly Run -> Run_to_Idle -> Idle (NEVER Run_to_Walk -> Walk_to_Idle) within <= 350 ms
        walk.Teleport(new Vector3(0f, 0.02f, -50f), 0f, 0f);
        anim.Reset();
        for (int i = 0; i < 60; i++)
        {
            walk.Step(flatIndex, in runIn, dt, filter);
            var m = walk.CreateMotionInput();
            anim.Update(dt, in m, flatIndex, filter);
        }
        Assert.Equal(WalkLocomotionState.Run, anim.CurrentState);
        Assert.Equal("Run", anim.ActiveClipName);

        var runStopClips = new List<string> { anim.ActiveClipName };
        int runStartIdleFrame = -1;
        int runFramesToIdle = -1;
        for (int f = 1; f <= 120; f++)
        {
            walk.Step(flatIndex, in idleIn, dt, filter);
            var m = walk.CreateMotionInput();
            anim.Update(dt, in m, flatIndex, filter);
            if (runStopClips[^1] != anim.ActiveClipName) runStopClips.Add(anim.ActiveClipName);
            if (runStartIdleFrame < 0 && anim.CurrentState == WalkLocomotionState.Idle) runStartIdleFrame = f;
            if (anim.ActiveClipName == "Idle" && !anim.IsPlayingBridge)
            {
                runFramesToIdle = f;
                break;
            }
        }
        double runToIdleMs = runFramesToIdle * dt * 1000.0;
        Assert.Equal(1, runStartIdleFrame);
        Assert.Equal(["Run", "Run_to_Idle", "Idle"], runStopClips);
        Assert.DoesNotContain("Run_to_Walk", runStopClips);
        Assert.DoesNotContain("Walk_to_Idle", runStopClips);
        Assert.InRange(runToIdleMs, 150.0, 350.0);

        // 2b. Run -> Idle under slower deceleration (12 m/s^2) still goes directly Run -> Run_to_Idle -> Idle within <= 350 ms
        walk.Config.GroundDeceleration = 12f;
        walk.Teleport(new Vector3(0f, 0.02f, -80f), 0f, 0f);
        anim.Reset();
        for (int i = 0; i < 60; i++)
        {
            walk.Step(flatIndex, in runIn, dt, filter);
            var m = walk.CreateMotionInput();
            anim.Update(dt, in m, flatIndex, filter);
        }
        var runSlowStopClips = new List<string> { anim.ActiveClipName };
        int runSlowFramesToIdle = -1;
        for (int f = 1; f <= 120; f++)
        {
            walk.Step(flatIndex, in idleIn, dt, filter);
            var m = walk.CreateMotionInput();
            anim.Update(dt, in m, flatIndex, filter);
            if (runSlowStopClips[^1] != anim.ActiveClipName) runSlowStopClips.Add(anim.ActiveClipName);
            if (anim.ActiveClipName == "Idle" && !anim.IsPlayingBridge)
            {
                runSlowFramesToIdle = f;
                break;
            }
        }
        double runSlowToIdleMs = runSlowFramesToIdle * dt * 1000.0;
        Assert.Equal(["Run", "Run_to_Idle", "Idle"], runSlowStopClips);
        Assert.InRange(runSlowToIdleMs, 150.0, 350.0);

        // 2c. Stopping from Run when already moving slowly (< 1.8 m/s) crossfades crisply straight to Idle without skid bridge
        walk.Config = WalkAvatarConfig.Default;
        var slowStopFromRun = new WalkCharacterMotionInput(0.9f, 0f, true, false, false, false, false, false, 0.5735f, Matrix4x4.Identity);
        anim.Reset();
        var activeRunM = new WalkCharacterMotionInput(9.0f, 0f, true, true, true, false, false, false, 0.5735f, Matrix4x4.Identity);
        for (int i = 0; i < 35; i++) anim.Update(dt, in activeRunM, null, filter);
        Assert.Equal("Run", anim.ActiveClipName);
        anim.Update(dt, in slowStopFromRun, null, filter);
        Assert.Equal(WalkLocomotionState.Idle, anim.CurrentState);
        Assert.Equal("Idle", anim.ActiveClipName);
        Assert.False(anim.IsPlayingBridge);
        Assert.True(anim.IsCrossfading);

        // 3. Immediate interrupt of Walk_to_Idle and Run_to_Idle when movement keys are pressed again
        walk.Teleport(new Vector3(0f, 0.02f, -30f), 0f, 0f);
        anim.Reset();
        for (int i = 0; i < 45; i++)
        {
            walk.Step(flatIndex, in walkIn, dt, filter);
            var m = walk.CreateMotionInput();
            anim.Update(dt, in m, flatIndex, filter);
        }
        // Release W for 3 frames -> in Walk_to_Idle bridge
        for (int i = 0; i < 3; i++)
        {
            walk.Step(flatIndex, in idleIn, dt, filter);
            var m = walk.CreateMotionInput();
            anim.Update(dt, in m, flatIndex, filter);
        }
        Assert.Equal("Walk_to_Idle", anim.ActiveClipName);
        Assert.True(anim.IsPlayingBridge);
        // Press W again -> interrupts Walk_to_Idle immediately on frame 1 into smooth-crossfaded Walk
        walk.Step(flatIndex, in walkIn, dt, filter);
        var resumeWalkM = walk.CreateMotionInput();
        anim.Update(dt, in resumeWalkM, flatIndex, filter);
        Assert.Equal(WalkLocomotionState.Walk, anim.CurrentState);
        Assert.Equal("Walk", anim.ActiveClipName);
        Assert.False(anim.IsPlayingBridge);
        Assert.True(anim.IsCrossfading);

        // Same immediate interrupt for Run_to_Idle -> Run
        for (int i = 0; i < 45; i++)
        {
            walk.Step(flatIndex, in runIn, dt, filter);
            var m = walk.CreateMotionInput();
            anim.Update(dt, in m, flatIndex, filter);
        }
        for (int i = 0; i < 3; i++)
        {
            walk.Step(flatIndex, in idleIn, dt, filter);
            var m = walk.CreateMotionInput();
            anim.Update(dt, in m, flatIndex, filter);
        }
        Assert.Equal("Run_to_Idle", anim.ActiveClipName);
        Assert.True(anim.IsPlayingBridge);
        walk.Step(flatIndex, in runIn, dt, filter);
        var resumeRunM = walk.CreateMotionInput();
        anim.Update(dt, in resumeRunM, flatIndex, filter);
        Assert.Equal(WalkLocomotionState.Run, anim.CurrentState);
        Assert.Equal("Run", anim.ActiveClipName);
        Assert.False(anim.IsPlayingBridge);
        Assert.True(anim.IsCrossfading);

        // 4. Zero stale HasMoveIntent / IsSprinting / residual Velocity when physics settles against a solid wall
        walk.Teleport(new Vector3(0f, 0.02f, 4.6f), 0f, 0f);
        for (int i = 0; i < 30; i++)
        {
            walk.Step(flatIndex, in runIn, dt, filter);
        }
        Assert.True(walk.HasMoveIntent);
        Assert.True(walk.IsSprinting);
        // Even with Velocity == 0 against the wall, IsPhysicsActive stays true until a zero-input settle step clears intent
        Assert.True(walk.IsPhysicsActive, "IsPhysicsActive must stay true while HasMoveIntent/IsSprinting are set so timer executes the stop step.");

        walk.Step(flatIndex, in idleIn, dt, filter);
        Assert.False(walk.HasMoveIntent);
        Assert.False(walk.IsSprinting);
        Assert.Equal(0f, walk.HorizontalSpeed, precision: 5);
        for (int i = 0; i < 5 && walk.IsPhysicsActive; i++)
        {
            walk.Step(flatIndex, in idleIn, dt, filter);
        }
        Assert.False(walk.IsPhysicsActive);
        Assert.Equal(Vector3.Zero, walk.Velocity);

        // ClearIdleMotionInput also scrubs residual sub-threshold velocity & flags in one zero-alloc call
        walk.Velocity = new Vector3(0.005f, 0f, -0.004f);
        walk.ClearIdleMotionInput();
        var cleanIdleMotion = walk.CreateMotionInput();
        Assert.False(cleanIdleMotion.HasMoveIntent);
        Assert.False(cleanIdleMotion.IsSprinting);
        Assert.False(cleanIdleMotion.JustJumped);
        Assert.False(cleanIdleMotion.JustLanded);
        Assert.Equal(0f, cleanIdleMotion.HorizontalSpeed);
        Assert.Equal(0f, cleanIdleMotion.TurnAngularVelocity);

        // 5. Zero heap allocations (0 B/frame) across a full locomotion cycle + interrupts + Foot IK
        walk.Teleport(new Vector3(0f, 0.02f, -60f), 0f, 0f);
        anim.Reset();
        var jumpIn = new WalkInputState(1f, 0f, jumpPressed: true, jumpHeld: true);
        // Warm up JIT across all code paths
        for (int i = 0; i < 15; i++) { walk.Step(flatIndex, in walkIn, dt, filter); var m = walk.CreateMotionInput(); anim.Update(dt, in m, flatIndex, filter); }
        for (int i = 0; i < 15; i++) { walk.Step(flatIndex, in runIn, dt, filter); var m = walk.CreateMotionInput(); anim.Update(dt, in m, flatIndex, filter); }
        for (int i = 0; i < 10; i++) { walk.Step(flatIndex, in idleIn, dt, filter); var m = walk.CreateMotionInput(); anim.Update(dt, in m, flatIndex, filter); }
        walk.Step(flatIndex, in jumpIn, dt, filter);
        { var m = walk.CreateMotionInput(); anim.Update(dt, in m, flatIndex, filter); }
        for (int i = 0; i < 50; i++) { walk.Step(flatIndex, in idleIn, dt, filter); var m = walk.CreateMotionInput(); anim.Update(dt, in m, flatIndex, filter); }

        walk.Teleport(new Vector3(0f, 0.02f, -60f), 0f, 0f);
        anim.Reset();
        const int cycleTicks = 300;
        long alloc0 = GC.GetAllocatedBytesForCurrentThread();
        long ts0 = Stopwatch.GetTimestamp();
        for (int t = 0; t < cycleTicks; t++)
        {
            WalkInputState inp = t switch
            {
                < 40 => walkIn,
                < 50 => idleIn,          // start Walk_to_Idle
                < 90 => runIn,           // interrupt Walk_to_Idle -> Run
                < 96 => idleIn,          // start Run_to_Idle
                < 130 => walkIn,         // interrupt Run_to_Idle -> Walk
                < 175 => runIn,          // Walk -> Run
                < 205 => idleIn,         // Run -> Run_to_Idle -> Idle
                205 => jumpIn,           // Idle -> Jump
                < 265 => idleIn,         // Jump -> Land -> Idle
                _ => idleIn
            };
            walk.Step(flatIndex, in inp, dt, filter);
            var m = walk.CreateMotionInput();
            anim.Update(dt, in m, flatIndex, filter);
        }
        double cycleMs = Stopwatch.GetElapsedTime(ts0).TotalMilliseconds;
        long cycleAlloc = GC.GetAllocatedBytesForCurrentThread() - alloc0;
        Assert.Equal(0L, cycleAlloc);

        // Verify all skin matrices remain finite at the end of the full multi-transition cycle
        for (int j = 0; j < asset.JointCount; j++)
        {
            var m = anim.SkinMatrices[j];
            Assert.True(float.IsFinite(m.M11) && float.IsFinite(m.M41) && float.IsFinite(m.M42) && float.IsFinite(m.M43));
        }

        // 6. Stylized Cel-Toon + Material-Tinted Outline shader source checks & Corridor depth-occlusion savings
        string outlineVs = AssetStudio.Avalonia.MeshPreviewControl.WalkCharacterOutlineVertexShaderSource;
        string outlineFs = AssetStudio.Avalonia.MeshPreviewControl.WalkCharacterOutlineFragmentShaderSource;
        string surfaceFs = AssetStudio.Avalonia.MeshPreviewControl.WalkCharacterSurfaceFragmentShaderSource;

        Assert.InRange(AssetStudio.Avalonia.MeshPreviewControl.WalkCharacterOutlineBaseWidth, 0.0030f, 0.0036f);
        Assert.Contains("out vec2 vUv;", outlineVs);
        Assert.Contains("aSmoothNormal", outlineVs);
        Assert.Contains("uBaseColorMap", outlineFs);
        Assert.Contains("uBaseColorFactor", outlineFs);
        Assert.Contains("uHasBaseColorMap", outlineFs);
        Assert.DoesNotContain("uOutlineColor", outlineFs);

        Assert.Contains("celLit", surfaceFs);
        Assert.Contains("celMid", surfaceFs);
        Assert.Contains("celBright", surfaceFs);
        Assert.Contains("warmTerminatorShift", surfaceFs);
        Assert.Contains("darkFoldLift", surfaceFs);
        Assert.Contains("fresnel", surfaceFs);

        // Depth-occlusion corridor calculation and triangle reduction on a populated 96m x 96m world
        var avatarFeet = new Vector3(0f, 0f, 0f);
        var defaultCamPos = new Vector3(0f, 1.85f, -3.5f);
        AssetStudio.Avalonia.MeshPreviewControl.ComputeDepthOcclusionCorridor(avatarFeet, defaultCamPos, out var corridorCenter, out float corridorRadius);
        var expectedMid = (avatarFeet + new Vector3(0f, 0.85f, 0f) + defaultCamPos) * 0.5f;
        Assert.True(Vector3.Distance(corridorCenter, expectedMid) < 1e-4f);
        Assert.InRange(corridorRadius, 10.0f, 14.0f);

        // Far camera zoom expands corridor cleanly so distant occluders remain covered
        var farCamPos = new Vector3(0f, 2.5f, -16.0f);
        AssetStudio.Avalonia.MeshPreviewControl.ComputeDepthOcclusionCorridor(avatarFeet, farCamPos, out _, out float farCorridorRadius);
        Assert.InRange(farCorridorRadius, 13.5f, 15.0f);

        using var worldBuilder = new Scene3DColliderIndexBuilder(625);
        int cid = 0;
        for (int gx = -11; gx <= 11; gx++)
        {
            for (int gz = -11; gz <= 11; gz++)
            {
                worldBuilder.AddBoxCollider(
                    Vector3.Zero,
                    new Vector3(1.2f, 2.0f, 1.2f),
                    Matrix4x4.CreateTranslation(new Vector3(gx * 4f, 1f, gz * 4f)),
                    0, true, false, cid++);
            }
        }
        using var worldIdx = worldBuilder.Build();
        using var triBuf = new Scene3DDepthOcclusionTriangleBuffer();

        long fullT0 = Stopwatch.GetTimestamp();
        int fullBubble48mTris = worldIdx.ExportDepthOcclusionTriangles(triBuf, ColliderQueryFilter.SolidWalkDefault, regionCenter: null, regionRadius: 0f);
        double fullBubble48mMs = Stopwatch.GetElapsedTime(fullT0).TotalMilliseconds;

        long corT0 = Stopwatch.GetTimestamp();
        int corridorTris = worldIdx.ExportDepthOcclusionTriangles(triBuf, ColliderQueryFilter.SolidWalkDefault, regionCenter: corridorCenter, regionRadius: corridorRadius);
        double corridorMs = Stopwatch.GetElapsedTime(corT0).TotalMilliseconds;

        long cor12T0 = Stopwatch.GetTimestamp();
        int corridor12mTris = worldIdx.ExportDepthOcclusionTriangles(triBuf, ColliderQueryFilter.SolidWalkDefault, regionCenter: corridorCenter, regionRadius: 12f);
        double corridor12mMs = Stopwatch.GetElapsedTime(cor12T0).TotalMilliseconds;

        double corridorReductionPct = (1.0 - (double)corridorTris / fullBubble48mTris) * 100.0;
        double corridor12ReductionPct = (1.0 - (double)corridor12mTris / fullBubble48mTris) * 100.0;
        Assert.True(corridorReductionPct > 85.0, $"Expected >85% corridor triangle reduction, got {corridorReductionPct:F1}% ({fullBubble48mTris} -> {corridorTris})");
        Assert.True(corridor12ReductionPct > 85.0, $"Expected >85% 12m corridor triangle reduction, got {corridor12ReductionPct:F1}% ({fullBubble48mTris} -> {corridor12mTris})");
        // Verify an occluder sitting directly between camera and avatar at (0, 1, -2) is included in corridor triangles
        bool foundBetweenOccluder = false;
        var exportedVerts = triBuf.WorldTrianglePositions;
        for (int v = 0; v < triBuf.VertexCount; v++)
        {
            float vx = exportedVerts[v * 3];
            float vz = exportedVerts[v * 3 + 2];
            if (MathF.Abs(vx) <= 1.3f && vz >= -1.3f && vz <= 1.3f)
            {
                foundBetweenOccluder = true;
                break;
            }
        }
        Assert.True(foundBetweenOccluder, "Corridor export must retain geometry directly around the avatar-camera line of sight.");

        WriteLocomotionToonBenchmarkReportIfScratchWritable(
            walkToIdleFrames: walkFramesToIdle,
            walkToIdleMs: walkToIdleMs,
            walkStartIdleFrame: walkStartIdleFrame,
            walkStopClips: walkStopClips,
            runToIdleFrames: runFramesToIdle,
            runToIdleMs: runToIdleMs,
            runStartIdleFrame: runStartIdleFrame,
            runStopClips: runStopClips,
            runSlowToIdleFrames: runSlowFramesToIdle,
            runSlowToIdleMs: runSlowToIdleMs,
            runSlowStopClips: runSlowStopClips,
            cycleTicks: cycleTicks,
            cycleTotalMs: cycleMs,
            cycleAllocBytes: cycleAlloc,
            fullBubble48mTris: fullBubble48mTris,
            fullBubble48mMs: fullBubble48mMs,
            corridorRadiusMeters: corridorRadius,
            corridorTris: corridorTris,
            corridorMs: corridorMs,
            corridor12mTris: corridor12mTris,
            corridor12mMs: corridor12mMs);
    }

    private static void WriteLocomotionToonBenchmarkReportIfScratchWritable(
        int walkToIdleFrames,
        double walkToIdleMs,
        int walkStartIdleFrame,
        List<string> walkStopClips,
        int runToIdleFrames,
        double runToIdleMs,
        int runStartIdleFrame,
        List<string> runStopClips,
        int runSlowToIdleFrames,
        double runSlowToIdleMs,
        List<string> runSlowStopClips,
        int cycleTicks,
        double cycleTotalMs,
        long cycleAllocBytes,
        int fullBubble48mTris,
        double fullBubble48mMs,
        float corridorRadiusMeters,
        int corridorTris,
        double corridorMs,
        int corridor12mTris,
        double corridor12mMs)
    {
        try
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            string? repoRoot = null;
            for (int depth = 0; depth < 8 && dir != null; depth++, dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "AssetStudio.sln")))
                {
                    repoRoot = dir.FullName;
                    break;
                }
            }
            if (repoRoot == null) return;

            string outDir = Path.Combine(repoRoot, "scratch", "benchmarks", "locomotion-toon");
            Directory.CreateDirectory(outDir);
            string outPath = Path.Combine(outDir, "benchmarks.json");
            var payload = new
            {
                generatedUtc = DateTime.UtcNow,
                before = new
                {
                    walkToIdleFrames = 32,
                    walkToIdleMs = 533.3,
                    walkStartIdleDelayFrames = 6,
                    walkStopTransitionCount = 2,
                    walkStopClipSequence = new[] { "Walk", "Walk_to_Idle", "Idle" },
                    runToIdleUsedRunToWalkBridge = true,
                    runToIdleStartIdleDelayFrames = 11,
                    runToIdleFramesDefaultDecel = 11,
                    runToIdleMsDefaultDecelPlusBlend = 303.3,
                    runToIdleClipSequence = new[] { "Run", "Run_to_Walk", "Idle" },
                    runSlowDecelToIdleFrames = 45,
                    runSlowDecelToIdleMs = 750.0,
                    runSlowDecelClipSequence = new[] { "Run", "Run_to_Walk", "Idle" },
                    wallBlockedStaleHasMoveIntentWhenPhysicsInactive = true,
                    outlineBaseWidth = 0.0052,
                    outlineMaterialTinted = false,
                    celShadingBands = 2,
                    warmShadowTerminatorShift = false,
                    depthOcclusionRadiusMeters = 48.0,
                    depthOcclusionExportTriangles = fullBubble48mTris,
                    depthOcclusionExportMs = Math.Round(fullBubble48mMs, 4),
                    perFrameAllocatedBytes = 0L
                },
                after = new
                {
                    walkToIdleFrames,
                    walkToIdleMs = Math.Round(walkToIdleMs, 1),
                    walkStartIdleDelayFrames = walkStartIdleFrame,
                    walkStopTransitionCount = Math.Max(0, walkStopClips.Count - 1),
                    walkStopClipSequence = walkStopClips,
                    runToIdleUsedRunToWalkBridge = false,
                    runToIdleStartIdleDelayFrames = runStartIdleFrame,
                    runToIdleFrames,
                    runToIdleMs = Math.Round(runToIdleMs, 1),
                    runStopTransitionCount = Math.Max(0, runStopClips.Count - 1),
                    runToIdleClipSequence = runStopClips,
                    runSlowDecelToIdleFrames = runSlowToIdleFrames,
                    runSlowDecelToIdleMs = Math.Round(runSlowToIdleMs, 1),
                    runSlowDecelClipSequence = runSlowStopClips,
                    wallBlockedStaleHasMoveIntentWhenPhysicsInactive = false,
                    outlineBaseWidth = Math.Round(AssetStudio.Avalonia.MeshPreviewControl.WalkCharacterOutlineBaseWidth, 4),
                    outlineMaterialTinted = true,
                    celShadingBands = 3,
                    warmShadowTerminatorShift = true,
                    depthOcclusionCorridorRadiusMeters = Math.Round(corridorRadiusMeters, 2),
                    depthOcclusionCorridorTriangles = corridorTris,
                    depthOcclusionCorridorExportMs = Math.Round(corridorMs, 4),
                    depthOcclusionCorridorReductionPercent = Math.Round((1.0 - (double)corridorTris / fullBubble48mTris) * 100.0, 2),
                    depthOcclusion12mCorridorTriangles = corridor12mTris,
                    depthOcclusion12mCorridorExportMs = Math.Round(corridor12mMs, 4),
                    depthOcclusion12mCorridorReductionPercent = Math.Round((1.0 - (double)corridor12mTris / fullBubble48mTris) * 100.0, 2),
                    fullLocomotionCycleTicks = cycleTicks,
                    fullLocomotionCycleTotalMs = Math.Round(cycleTotalMs, 3),
                    fullLocomotionCycleAvgFrameMs = Math.Round(cycleTotalMs / cycleTicks, 4),
                    perFrameAllocatedBytes = cycleAllocBytes
                }
            };
            File.WriteAllText(outPath, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // Non-fatal in read-only or sandboxed test environments.
        }
    }

    [Fact]
    public void WalkVisualPolish_MaterialRegionsLocalLightsPureMvvmToolsSafeTeleportAndShaders()
    {
        // 1. Material region classification on real WalkAvatar.glb + generic custom avatar names
        using var asset = Scene3DWalkCharacterAsset.LoadFromGlbFile(ResolveWalkAvatarPath());
        Assert.Equal(39, asset.Materials.Length);

        int defaultCount = 0;
        int faceSkinCount = 0;
        int eyesCount = 0;
        int hairCount = 0;
        var regionByName = new Dictionary<string, WalkCharacterMaterialRegion>(StringComparer.Ordinal);
        foreach (var mat in asset.Materials)
        {
            regionByName[mat.Name] = mat.Region;
            switch (mat.Region)
            {
                case WalkCharacterMaterialRegion.Default: defaultCount++; break;
                case WalkCharacterMaterialRegion.FaceSkin: faceSkinCount++; break;
                case WalkCharacterMaterialRegion.Eyes: eyesCount++; break;
                case WalkCharacterMaterialRegion.Hair: hairCount++; break;
            }
        }

        Assert.Equal(WalkCharacterMaterialRegion.FaceSkin, regionByName["Skin"]);
        Assert.Equal(WalkCharacterMaterialRegion.FaceSkin, regionByName["Porcelain"]);
        Assert.Equal(WalkCharacterMaterialRegion.FaceSkin, regionByName["Brow"]);
        Assert.Equal(WalkCharacterMaterialRegion.FaceSkin, regionByName["Eyelid fold"]);
        Assert.Equal(WalkCharacterMaterialRegion.FaceSkin, regionByName["Lip line"]);
        Assert.Equal(WalkCharacterMaterialRegion.FaceSkin, regionByName["Nose line"]);
        Assert.Equal(WalkCharacterMaterialRegion.FaceSkin, regionByName["Inner pinna"]);
        Assert.Equal(WalkCharacterMaterialRegion.Eyes, regionByName["Sclera"]);
        Assert.Equal(WalkCharacterMaterialRegion.Eyes, regionByName["Lash"]);
        Assert.Equal(WalkCharacterMaterialRegion.Eyes, regionByName["Lower lash"]);
        Assert.Equal(WalkCharacterMaterialRegion.Eyes, regionByName["Amber"]);
        Assert.Equal(WalkCharacterMaterialRegion.Hair, regionByName["Hair | Nightfall"]);
        Assert.Equal(WalkCharacterMaterialRegion.Hair, regionByName["Hair | Shadow root"]);
        Assert.Equal(WalkCharacterMaterialRegion.Default, regionByName["Leather"]);
        Assert.Equal(WalkCharacterMaterialRegion.Default, regionByName["Jacket"]);
        Assert.Equal(WalkCharacterMaterialRegion.Default, regionByName["Pants"]);
        Assert.Equal(WalkCharacterMaterialRegion.Default, regionByName["Metal"]);
        Assert.Equal(10, faceSkinCount);
        Assert.Equal(4, eyesCount);
        Assert.Equal(2, hairCount);
        Assert.Equal(23, defaultCount);

        // Generic custom avatar material/image naming checks
        Assert.Equal(WalkCharacterMaterialRegion.Hair, Scene3DWalkCharacterAsset.ClassifyMaterialRegion("Head_Hair", "HairStrand_Color"));
        Assert.Equal(WalkCharacterMaterialRegion.Hair, Scene3DWalkCharacterAsset.ClassifyMaterialRegion("Ponytail_01"));
        Assert.Equal(WalkCharacterMaterialRegion.Eyes, Scene3DWalkCharacterAsset.ClassifyMaterialRegion("Face_Eye_Iris"));
        Assert.Equal(WalkCharacterMaterialRegion.Eyes, Scene3DWalkCharacterAsset.ClassifyMaterialRegion("CorneaMat"));
        Assert.Equal(WalkCharacterMaterialRegion.FaceSkin, Scene3DWalkCharacterAsset.ClassifyMaterialRegion("CheekBlush"));
        Assert.Equal(WalkCharacterMaterialRegion.FaceSkin, Scene3DWalkCharacterAsset.ClassifyMaterialRegion("CustomMat", "FacialTone_Albedo"));
        Assert.Equal(WalkCharacterMaterialRegion.FaceSkin, Scene3DWalkCharacterAsset.ClassifyMaterialRegion("EyelidUpper"));
        Assert.Equal(WalkCharacterMaterialRegion.Default, Scene3DWalkCharacterAsset.ClassifyMaterialRegion("LeatherBoots", "Leather_BaseColor"));

        // 2. Local Point/Spot scene light collection: top-4 strongest/nearest, skips inactive/out-of-range/outside-cone, 0 B/frame
        var torsoPos = new Vector3(0f, 1.0f, 0f);
        var sceneLights = new List<Scene3DLightInfo>(64)
        {
            // Ignored: Directional light
            new("Sun", LightType.Directional, Vector3.UnitY, new Vector3(1f, 0.98f, 0.92f), 2.0f, 100f, IsEnabled: true, DirectionRH: -Vector3.UnitY, IsSun: true),
            // Ignored: Inactive point light right next to character
            new("DisabledLamp", LightType.Point, new Vector3(0.5f, 1.2f, 0f), new Vector3(1f, 0.2f, 0.2f), 4.0f, 10f, IsEnabled: false),
            // Ignored: Out-of-range point light
            new("FarLamp", LightType.Point, new Vector3(25f, 1.0f, 0f), new Vector3(1f, 1f, 1f), 5.0f, 10f, IsEnabled: true),
            // Ignored: Spotlight pointing AWAY from character
            new("SpotAway", LightType.Spot, new Vector3(0f, 3.0f, 0f), new Vector3(1f, 0.9f, 0.4f), 4.0f, 12f, IsEnabled: true, DirectionRH: Vector3.UnitY, SpotAngle: 45f),
            // #1 strongest: close bright warm lantern
            new("Top1_Lantern", LightType.Point, new Vector3(1.0f, 1.2f, 0f), new Vector3(1.0f, 0.85f, 0.55f), 3.0f, 12f, IsEnabled: true),
            // #2: spotlight aimed straight down at character torso
            new("Top2_OverheadSpot", LightType.Spot, new Vector3(0f, 3.0f, 0f), new Vector3(0.8f, 0.9f, 1.0f), 3.2f, 10f, IsEnabled: true, DirectionRH: -Vector3.UnitY, SpotAngle: 60f),
            // #3: medium cyan lamp
            new("Top3_CyanLamp", LightType.Point, new Vector3(-2.5f, 1.4f, 0f), new Vector3(0.3f, 0.85f, 1.0f), 2.5f, 12f, IsEnabled: true),
            // #4: weaker distant candle
            new("Top4_Candle", LightType.Point, new Vector3(0f, 1.2f, 4.0f), new Vector3(1.0f, 0.7f, 0.3f), 1.8f, 10f, IsEnabled: true),
            // #5: weakest distant lamp (must be displaced by top 4)
            new("Weak5_Torch", LightType.Point, new Vector3(0f, 1.2f, -6.5f), new Vector3(0.6f, 0.5f, 0.4f), 0.7f, 10f, IsEnabled: true)
        };
        for (int i = sceneLights.Count; i < 64; i++)
        {
            sceneLights.Add(new Scene3DLightInfo(
                $"AmbientDistant_{i}",
                LightType.Point,
                new Vector3(40f + i * 2f, 2f, -30f),
                new Vector3(0.9f, 0.8f, 0.7f),
                1.5f,
                15f,
                IsEnabled: true));
        }

        var posRangeOut = new float[AssetStudio.Avalonia.MeshPreviewControl.MaxWalkCharacterLocalLights * 4];
        var colorOut = new float[AssetStudio.Avalonia.MeshPreviewControl.MaxWalkCharacterLocalLights * 3];
        int gatheredCount = AssetStudio.Avalonia.MeshPreviewControl.CollectWalkCharacterLocalLights(
            sceneLights, torsoPos, posRangeOut, colorOut);
        Assert.Equal(4, gatheredCount);
        // Slot 0 must be Top1_Lantern at (1.0, 1.2, 0.0)
        Assert.Equal(1.0f, posRangeOut[0], precision: 3);
        Assert.Equal(1.2f, posRangeOut[1], precision: 3);
        Assert.Equal(12.0f, posRangeOut[3], precision: 3);
        // Slot 1 must be Top2_OverheadSpot at (0.0, 3.0, 0.0)
        Assert.Equal(0.0f, posRangeOut[4], precision: 3);
        Assert.Equal(3.0f, posRangeOut[5], precision: 3);
        // Slot 2 must be Top3_CyanLamp at (-2.5, 1.4, 0.0)
        Assert.Equal(-2.5f, posRangeOut[8], precision: 3);
        // Slot 3 must be Top4_Candle at (0.0, 1.2, 4.0)
        Assert.Equal(4.0f, posRangeOut[14], precision: 3);
        // Verify all collected colors are positive & finite
        for (int c = 0; c < gatheredCount * 3; c++)
        {
            Assert.True(float.IsFinite(colorOut[c]) && colorOut[c] >= 0f);
        }

        // Benchmark 0 B/frame local light gather over 64 scene lights
        for (int w = 0; w < 100; w++)
        {
            _ = AssetStudio.Avalonia.MeshPreviewControl.CollectWalkCharacterLocalLights(sceneLights, torsoPos, posRangeOut, colorOut);
        }
        const int lightBenchIters = 10_000;
        long lightAlloc0 = GC.GetAllocatedBytesForCurrentThread();
        long lightTs0 = Stopwatch.GetTimestamp();
        int accumCount = 0;
        for (int i = 0; i < lightBenchIters; i++)
        {
            accumCount += AssetStudio.Avalonia.MeshPreviewControl.CollectWalkCharacterLocalLights(sceneLights, torsoPos, posRangeOut, colorOut);
        }
        double lightGatherTotalMs = Stopwatch.GetElapsedTime(lightTs0).TotalMilliseconds;
        long lightGatherAllocBytes = GC.GetAllocatedBytesForCurrentThread() - lightAlloc0;
        Assert.Equal(lightBenchIters * 4, accumCount);
        Assert.Equal(0L, lightGatherAllocBytes);

        // 3. Pure-MVVM ViewModel controls (Toon/PBR, Outline Width, Walk Speed, TeleportWalkToSelectedCommand)
        var vm = new Scene3DPreviewViewModel(isShaderViewAvailable: () => true);
        Assert.Equal(["Toon", "PBR"], vm.WalkAvatarShaderModeOptions);
        Assert.Equal(WalkCharacterShadingMode.Toon, vm.WalkAvatarShaderMode);
        Assert.True(vm.IsWalkAvatarToonMode);
        Assert.Equal(0.0033, vm.WalkAvatarOutlineWidth, precision: 4);
        Assert.Equal(2, vm.SelectedWalkAvatarOutlinePresetIndex);
        Assert.Equal("Walk: 4.5", vm.WalkSpeedText);
        Assert.Contains("9.0 m/s", vm.WalkSpeedToolTip);

        vm.SelectedWalkAvatarShaderModeIndex = 1;
        Assert.Equal(WalkCharacterShadingMode.Pbr, vm.WalkAvatarShaderMode);
        Assert.False(vm.IsWalkAvatarToonMode);
        vm.WalkAvatarShaderMode = WalkCharacterShadingMode.Toon;
        Assert.Equal(0, vm.SelectedWalkAvatarShaderModeIndex);
        Assert.True(vm.IsWalkAvatarToonMode);

        vm.SelectedWalkAvatarOutlinePresetIndex = 0;
        Assert.Equal(0.0, vm.WalkAvatarOutlineWidth, precision: 5);
        vm.SelectedWalkAvatarOutlinePresetIndex = 3;
        Assert.Equal(0.0056, vm.WalkAvatarOutlineWidth, precision: 4);
        vm.WalkAvatarOutlineWidth = 0.0019;
        Assert.Equal(1, vm.SelectedWalkAvatarOutlinePresetIndex);
        vm.WalkAvatarOutlineWidth = 0.02; // clamps at 0.008
        Assert.Equal(0.008, vm.WalkAvatarOutlineWidth, precision: 4);

        vm.WalkMoveSpeed = 6.5;
        Assert.Equal("Walk: 6.5", vm.WalkSpeedText);
        Assert.Contains("13.0 m/s", vm.WalkSpeedToolTip);

        var targetItem = new Scene3DRenderItem
        {
            Index = 0,
            Name = "TowerPillar",
            WorldMin = new Vector3(20f, 0f, 20f),
            WorldMax = new Vector3(22f, 6f, 22f),
            IsActive = true
        };
        int teleportCanExecChanges = 0;
        Scene3DRenderItem? teleportedItem = null;
        vm.TeleportWalkToSelectedCommand.CanExecuteChanged += (_, _) => teleportCanExecChanges++;
        vm.TeleportWalkToSelectedRequested += it => teleportedItem = it;

        Assert.False(vm.TeleportWalkToSelectedCommand.CanExecute(null));
        vm.IsWalkModeEnabled = true;
        Assert.False(vm.TeleportWalkToSelectedCommand.CanExecute(null));
        vm.SelectItem(targetItem);
        Assert.True(vm.TeleportWalkToSelectedCommand.CanExecute(null));
        Assert.True(teleportCanExecChanges > 0);
        vm.TeleportWalkToSelectedCommand.Execute(null);
        Assert.Same(targetItem, teleportedItem);

        vm.ClearSelectionCommand.Execute(null);
        Assert.False(vm.TeleportWalkToSelectedCommand.CanExecute(null));
        vm.SelectItem(targetItem);
        Assert.True(vm.TeleportWalkToSelectedCommand.CanExecute(null));
        vm.IsWalkModeEnabled = false;
        Assert.False(vm.TeleportWalkToSelectedCommand.CanExecute(null));

        // 4. Safe Teleport Placement: walkable elevated platform + tall solid pillar + cornered wall + 0 B alloc
        using var worldBuilder = new Scene3DColliderIndexBuilder(8);
        // Main ground floor at Y = 0
        worldBuilder.AddBoxCollider(new Vector3(0f, -0.5f, 0f), new Vector3(60f, 0.5f, 60f), Matrix4x4.Identity, 0, true, false, 0);
        // Elevated walkable platform: X in [10, 18], Y in [4.5, 5.0], Z in [10, 18]
        worldBuilder.AddBoxCollider(new Vector3(14f, 4.75f, 14f), new Vector3(4f, 0.25f, 4f), Matrix4x4.Identity, 0, true, false, 1);
        // Tall solid pillar: X in [20, 22], Y in [0, 6], Z in [20, 22]
        worldBuilder.AddBoxCollider(new Vector3(21f, 3f, 21f), new Vector3(1f, 3f, 1f), Matrix4x4.Identity, 0, true, false, 2);
        // Blocking neighbor wall right on the pillar's -X/-Z approach side at (18.8, 2, 18.8)
        worldBuilder.AddBoxCollider(new Vector3(18.8f, 2f, 18.8f), new Vector3(1.1f, 2f, 1.1f), Matrix4x4.Identity, 0, true, false, 3);
        using var worldIndex = worldBuilder.Build();

        var walk = new Scene3DWalkController { IsThirdPerson = true };
        var filter = ColliderQueryFilter.SolidWalkDefault;
        float capsuleR = walk.Config.SafeRadius();

        // 4a. Elevated walkable platform -> lands cleanly on top at (14, ~5.02, 14)
        var platformMin = new Vector3(10f, 4.5f, 10f);
        var platformMax = new Vector3(18f, 5.0f, 18f);
        var platformFeet = walk.ComputeSafeTeleportFeetPosition(
            platformMin, platformMax, new Vector3(0f, 0f, 0f), worldIndex, filter, out _);
        Assert.InRange(platformFeet.X, 13.5f, 14.5f);
        Assert.InRange(platformFeet.Z, 13.5f, 14.5f);
        Assert.InRange(platformFeet.Y, 4.98f, 5.08f);

        walk.Teleport(platformFeet);
        var idle = default(WalkInputState);
        for (int i = 0; i < 20; i++) walk.Step(worldIndex, in idle, 1f / 60f, filter);
        Assert.True(walk.IsGrounded);
        Assert.InRange(walk.FeetPosition.Y, 4.98f, 5.04f);

        // 4b. Tall solid pillar with blocked primary approach -> places safely beside pillar on floor facing pillar!
        var pillarMin = new Vector3(20f, 0f, 20f);
        var pillarMax = new Vector3(22f, 6f, 22f);
        var pillarCenter = new Vector3(21f, 3f, 21f);
        var pillarFeet = walk.ComputeSafeTeleportFeetPosition(
            pillarMin, pillarMax, new Vector3(0f, 0f, 0f), worldIndex, filter, out float pillarFacingYaw);
        Assert.InRange(pillarFeet.Y, -0.02f, 0.08f);
        // Must NEVER be inside pillar AABB or blocking neighbor wall AABB
        bool insidePillar = pillarFeet.X >= pillarMin.X - capsuleR * 0.5f && pillarFeet.X <= pillarMax.X + capsuleR * 0.5f
            && pillarFeet.Z >= pillarMin.Z - capsuleR * 0.5f && pillarFeet.Z <= pillarMax.Z + capsuleR * 0.5f;
        Assert.False(insidePillar, $"Avatar spawned inside solid pillar: {pillarFeet}");

        // Must have zero solid collider overlap at landed capsule position
        walk.GetCapsuleSegment(pillarFeet, out var tp0, out var tp1, out float tr);
        Span<ColliderContact> verifyContacts = stackalloc ColliderContact[32];
        int overlapCount = worldIndex.ComputeCapsuleContacts(tp0, tp1, tr * 0.95f, verifyContacts, filter);
        for (int c = 0; c < overlapCount; c++)
        {
            Assert.True(verifyContacts[c].PenetrationDepth <= 0.04f || verifyContacts[c].Normal.Y >= 0.6f,
                $"Unexpected solid penetration at teleport target: depth={verifyContacts[c].PenetrationDepth}, N={verifyContacts[c].Normal}");
        }

        float pillarHorizDist = Vector2.Distance(new Vector2(pillarFeet.X, pillarFeet.Z), new Vector2(pillarCenter.X, pillarCenter.Z));
        float expectedMinDist = MathF.Sqrt(1f + 1f) + capsuleR + 0.45f;
        Assert.True(pillarHorizDist >= expectedMinDist,
            $"Expected safe standoff >= {expectedMinDist:F2}m from pillar center, got {pillarHorizDist:F2}m");

        // Facing yaw must look directly toward pillar center
        var facingDir = new Vector2(MathF.Sin(pillarFacingYaw), MathF.Cos(pillarFacingYaw));
        var toPillarDir = Vector2.Normalize(new Vector2(pillarCenter.X - pillarFeet.X, pillarCenter.Z - pillarFeet.Z));
        float facingDot = Vector2.Dot(facingDir, toPillarDir);
        Assert.True(facingDot > 0.99f, $"Expected teleport facing yaw toward pillar, dot={facingDot:F4}");

        // Zero allocations for ComputeSafeTeleportFeetPosition
        long tpAlloc0 = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 200; i++)
        {
            _ = walk.ComputeSafeTeleportFeetPosition(pillarMin, pillarMax, Vector3.Zero, worldIndex, filter, out _);
            _ = walk.ComputeSafeTeleportFeetPosition(platformMin, platformMax, Vector3.Zero, worldIndex, filter, out _);
        }
        long tpAllocDelta = GC.GetAllocatedBytesForCurrentThread() - tpAlloc0;
        Assert.Equal(0L, tpAllocDelta);

        // 5. Shader source verification: FaceSkin/Eyes/Hair Toon handling, PBR branch, outline region scale, local scene lights
        string outlineVs = AssetStudio.Avalonia.MeshPreviewControl.WalkCharacterOutlineVertexShaderSource;
        string surfaceFs = AssetStudio.Avalonia.MeshPreviewControl.WalkCharacterSurfaceFragmentShaderSource;
        Assert.Contains("uMaterialRegion", outlineVs);
        Assert.Contains("0.55", outlineVs);
        Assert.Contains("uniform int uMaterialRegion;", surfaceFs);
        Assert.Contains("uniform int uShadingMode;", surfaceFs);
        Assert.Contains("uniform int uLocalLightCount;", surfaceFs);
        Assert.Contains("uniform vec4 uLocalLightPosRange[4];", surfaceFs);
        Assert.Contains("uniform vec3 uLocalLightColor[4];", surfaceFs);
        Assert.Contains("faceHalfLambert", surfaceFs);
        Assert.Contains("smoothstep(0.32, 0.56, faceHalfLambert)", surfaceFs);
        Assert.Contains("eyeCatchlight", surfaceFs);
        Assert.Contains("angelRingBand", surfaceFs);
        Assert.Contains("evalCookTorrancePbr", surfaceFs);

        WriteWalkVisualUxBenchmarkReportIfScratchWritable(
            faceSkinCount: faceSkinCount,
            eyesCount: eyesCount,
            hairCount: hairCount,
            defaultCount: defaultCount,
            lightBenchIters: lightBenchIters,
            lightGatherTotalMs: lightGatherTotalMs,
            lightGatherAllocBytes: lightGatherAllocBytes,
            platformLandingErrorMeters: MathF.Abs(platformFeet.Y - 5.02f),
            pillarStandoffMeters: pillarHorizDist,
            pillarFacingDot: facingDot,
            teleportAllocBytes: tpAllocDelta);
    }

    private static void WriteWalkVisualUxBenchmarkReportIfScratchWritable(
        int faceSkinCount,
        int eyesCount,
        int hairCount,
        int defaultCount,
        int lightBenchIters,
        double lightGatherTotalMs,
        long lightGatherAllocBytes,
        float platformLandingErrorMeters,
        float pillarStandoffMeters,
        float pillarFacingDot,
        long teleportAllocBytes)
    {
        try
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            string? repoRoot = null;
            for (int depth = 0; depth < 8 && dir != null; depth++, dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "AssetStudio.sln")))
                {
                    repoRoot = dir.FullName;
                    break;
                }
            }
            if (repoRoot == null) return;

            string outDir = Path.Combine(repoRoot, "scratch", "benchmarks", "walk-visual-ux");
            Directory.CreateDirectory(outDir);
            string outPath = Path.Combine(outDir, "benchmarks.json");
            var payload = new
            {
                generatedUtc = DateTime.UtcNow,
                before = new
                {
                    materialRegionClassificationSupported = false,
                    walkAvatarFaceSkinMaterials = 0,
                    walkAvatarEyeMaterials = 0,
                    walkAvatarHairMaterials = 0,
                    walkAvatarDefaultMaterials = faceSkinCount + eyesCount + hairCount + defaultCount,
                    pbrShadingToggleSupported = false,
                    outlineWidthControlSupported = false,
                    walkSpeedToolbarControlSupported = false,
                    localSceneLightsSupported = false,
                    maxLocalSceneLights = 0,
                    teleportToSelectedSupported = false
                },
                after = new
                {
                    materialRegionClassificationSupported = true,
                    walkAvatarTotalMaterials = faceSkinCount + eyesCount + hairCount + defaultCount,
                    walkAvatarFaceSkinMaterials = faceSkinCount,
                    walkAvatarEyeMaterials = eyesCount,
                    walkAvatarHairMaterials = hairCount,
                    walkAvatarDefaultMaterials = defaultCount,
                    pbrShadingToggleSupported = true,
                    outlineWidthControlSupported = true,
                    walkSpeedToolbarControlSupported = true,
                    localSceneLightsSupported = true,
                    maxLocalSceneLights = AssetStudio.Avalonia.MeshPreviewControl.MaxWalkCharacterLocalLights,
                    localLightGatherIterations = lightBenchIters,
                    localLightGatherSourceLightCount = 64,
                    localLightGatherTotalMs = Math.Round(lightGatherTotalMs, 3),
                    localLightGatherAvgMicroseconds = Math.Round((lightGatherTotalMs * 1000.0) / lightBenchIters, 3),
                    localLightGatherAllocatedBytes = lightGatherAllocBytes,
                    teleportToSelectedSupported = true,
                    teleportPlatformLandingErrorMeters = Math.Round(platformLandingErrorMeters, 4),
                    teleportPillarStandoffMeters = Math.Round(pillarStandoffMeters, 3),
                    teleportPillarFacingDot = Math.Round(pillarFacingDot, 4),
                    teleportZeroInsideSolidGeometry = true,
                    teleportAllocatedBytes = teleportAllocBytes
                }
            };
            File.WriteAllText(outPath, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // Non-fatal in read-only or sandboxed test environments.
        }
    }
}
