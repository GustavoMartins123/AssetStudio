#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Text.Json;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Models;
using Xunit;

namespace AssetStudio.Tests;

using Matrix4x4 = System.Numerics.Matrix4x4;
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
        Assert.Equal(64260, asset.VertexCount);
        Assert.Equal(99348 * 3, asset.IndexCount);
        Assert.Equal(36, asset.DrawBatches.Length);
        Assert.Equal(36, asset.Materials.Length);
        Assert.Equal(22, asset.Images.Count);
        Assert.Equal(10, asset.Animations.Count);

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

        // 2. Accelerate to Walk -> enters Idle_to_Walk bridge, then hands off seamlessly to Walk
        var walkMotion = new WalkCharacterMotionInput(1.5f, 0f, true, false, true, false, false, false, 0.5735f, identityWorld);
        animator.Update(1f / 60f, in walkMotion, null, filter);
        Assert.Equal(WalkLocomotionState.Walk, animator.CurrentState);
        Assert.Equal("Idle_to_Walk", animator.ActiveClipName);
        Assert.True(animator.IsPlayingBridge);

        for (int i = 0; i < 40; i++)
        {
            animator.Update(1f / 60f, in walkMotion, null, filter);
        }
        Assert.Equal("Walk", animator.ActiveClipName);
        Assert.False(animator.IsPlayingBridge);

        // 3. Sprint -> enters Walk_to_Run bridge, then hands off to Run
        var runMotion = new WalkCharacterMotionInput(4.2f, 0f, true, true, true, false, false, false, 0.5735f, identityWorld);
        animator.Update(1f / 60f, in runMotion, null, filter);
        Assert.Equal(WalkLocomotionState.Run, animator.CurrentState);
        Assert.Equal("Walk_to_Run", animator.ActiveClipName);

        for (int i = 0; i < 60; i++)
        {
            animator.Update(1f / 60f, in runMotion, null, filter);
        }
        Assert.Equal("Run", animator.ActiveClipName);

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
}
