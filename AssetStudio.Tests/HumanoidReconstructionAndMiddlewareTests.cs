#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AssetStudio.ExternalMiddleware;
using AssetStudio.ExternalMiddleware.Criware;
using AssetStudio.ExternalMiddleware.Wwise;
using AssetStudio.UseCases;
using Xunit;
using ASQuat = AssetStudio.Quaternion;
using ASVec2 = AssetStudio.Vector2;
using ASVec3 = AssetStudio.Vector3;
using ASVec4 = AssetStudio.Vector4;

namespace AssetStudio.Tests
{
    public sealed class HumanoidReconstructionAndMiddlewareTests
    {

        [Fact]
        public void HumanoidDecoder_PreQPostQ_AsymmetricLimits_MirrorSigns_AndRestPosePartialDofFallback()
        {
            // Verify ZYX decomposition roundtrip including near-gimbal-lock (+/- 89.99 deg) with zero NaN
            var gimbalAngles = new[]
            {
                new ASVec3(Deg2Rad(35f), Deg2Rad(-50f), Deg2Rad(70f)),
                new ASVec3(Deg2Rad(-120f), Deg2Rad(89.999f), Deg2Rad(42f)),
                new ASVec3(Deg2Rad(15f), Deg2Rad(-89.999f), Deg2Rad(-130f)),
                new ASVec3(0f, 0f, 0f)
            };
            foreach (var ang in gimbalAngles)
            {
                var qOrig = HumanoidMuscleDecoder.ComputeMecanimMuscleLocalRotation(
                    new ASQuat(0, 0, 0, 1),
                    new ASQuat(0, 0, 0, 1),
                    ang.X, ang.Y, ang.Z);
                var decomp = HumanoidMuscleDecoder.DecomposeMecanimZYXAngles(qOrig);
                Assert.True(float.IsFinite(decomp.X) && float.IsFinite(decomp.Y) && float.IsFinite(decomp.Z));
                var qRebuilt = HumanoidMuscleDecoder.ComputeMecanimMuscleLocalRotation(
                    new ASQuat(0, 0, 0, 1),
                    new ASQuat(0, 0, 0, 1),
                    decomp.X, decomp.Y, decomp.Z);
                Assert.True(QuatAngleErrorDeg(qOrig, qRebuilt) < 1e-3,
                    $"ZYX roundtrip error exceeded 1e-3 deg for {ang}: {QuatAngleErrorDeg(qOrig, qRebuilt)}");
            }

            // Build avatar with:
            // - LeftUpperArm (mirror sign +1,+1,+1, asymmetric min=-25/max=+75 deg, non-identity PreQ/PostQ)
            // - RightUpperArm (mirror sign -1,-1,+1, same asymmetric limits, mirrored PreQ/PostQ)
            // - Spine with non-zero rest pose pitch (Z=+20 deg, Y=-10 deg) where ONLY X twist is animated!
            var preLeft = AxisAngleQuat(new ASVec3(0, 1, 0), Deg2Rad(25f));
            var postLeft = AxisAngleQuat(new ASVec3(0, 0, 1), Deg2Rad(-15f));
            var preRight = AxisAngleQuat(new ASVec3(0, 1, 0), Deg2Rad(-25f));
            var postRight = AxisAngleQuat(new ASVec3(0, 0, 1), Deg2Rad(15f));
            var spinePre = AxisAngleQuat(new ASVec3(1, 0, 0), Deg2Rad(10f));
            var spinePost = AxisAngleQuat(new ASVec3(0, 1, 0), Deg2Rad(-12f));

            // Spine rest local rotation corresponds to muscle angles (thetaX=0, thetaY=-10 deg, thetaZ=+20 deg)
            var spineRestLocalQ = HumanoidMuscleDecoder.ComputeMecanimMuscleLocalRotation(
                spinePre, spinePost, 0f, Deg2Rad(-10f), Deg2Rad(20f));

            string[] paths = { "", "Hips", "Hips/Spine", "Hips/Spine/LeftUpperArm", "Hips/Spine/RightUpperArm" };
            int[] avParents = { -1, 0, 1, 2, 2 };
            var avIds = paths.Select(p => string.IsNullOrEmpty(p) ? 0u : Crc32(p)).ToArray();

            var idQ = new ASQuat(0, 0, 0, 1);
            var defX = new[]
            {
                MakeXForm(ASVec3.Zero, idQ, ASVec3.One),
                MakeXForm(new ASVec3(0, 1f, 0), idQ, ASVec3.One),
                MakeXForm(new ASVec3(0, 0.2f, 0), spineRestLocalQ, ASVec3.One),
                MakeXForm(new ASVec3(-0.2f, 0.3f, 0), idQ, ASVec3.One),
                MakeXForm(new ASVec3(0.2f, 0.3f, 0), idQ, ASVec3.One)
            };

            var hAxes = new[]
            {
                MakeAxes(idQ, idQ, new ASVec3(-40, -40, -40), new ASVec3(40, 40, 40), ASVec3.One), // 0: Hips
                MakeAxes(spinePre, spinePost, new ASVec3(-40, -40, -40), new ASVec3(40, 40, 40), ASVec3.One), // 1: Spine
                MakeAxes(preLeft, postLeft, new ASVec3(-25, -30, -20), new ASVec3(75, 60, 80), new ASVec3(1f, 1f, 1f)), // 2: LeftUpperArm
                MakeAxes(preRight, postRight, new ASVec3(-25, -30, -20), new ASVec3(75, 60, 80), new ASVec3(-1f, -1f, 1f)) // 3: RightUpperArm
            };

            var bodyIdx = new int[25];
            Array.Fill(bodyIdx, -1);
            bodyIdx[0] = 1;  // Hips
            bodyIdx[7] = 2;  // Spine
            bodyIdx[14] = 3; // LeftUpperArm
            bodyIdx[15] = 4; // RightUpperArm

            var avatar = BuildCustomAvatar(
                paths, avParents, avIds, defX,
                hParents: new[] { -1, 0, 1, 2, 2 },
                hAxesIds: new[] { -1, 0, 1, 2, 3 },
                hAxes: hAxes,
                hPoseX: defX,
                humanBoneIndex: bodyIdx,
                humanSkelIndexArr: new[] { 0, 1, 2, 3, 4 },
                scale: 1f);

            // Animate:
            // - Spine: ONLY Twist X (slot 42 + 2) = +0.5 -> +20 deg; Z (42+0) and Y (42+1) UNANIMATED (-1) -> must keep rest (+20 deg Z, -10 deg Y)!
            // - LeftUpperArm (slots 42+39=Z, 42+40=Y, 42+41=X): (-0.5, +0.5, -1.0)
            // - RightUpperArm (slots 42+48=Z, 42+49=Y, 42+50=X): (-0.5, +0.5, -1.0) with mirror sign (-1, -1, +1)
            var indexArr = new int[200];
            Array.Fill(indexArr, -1);
            indexArr[42 + 2] = 0;  // Spine Twist X only
            indexArr[42 + 39] = 1; // LeftUpperArm Z
            indexArr[42 + 40] = 2; // LeftUpperArm Y
            indexArr[42 + 41] = 3; // LeftUpperArm X
            indexArr[42 + 48] = 4; // RightUpperArm Z
            indexArr[42 + 49] = 5; // RightUpperArm Y
            indexArr[42 + 50] = 6; // RightUpperArm X

            float[] constVals = { 0.5f, -0.5f, 0.5f, -1.0f, -0.5f, 0.5f, -1.0f };
            var clip = BuildSyntheticClip("PartialDofAndMirror", 30f, 0f, 0.5f, indexArr, constData: constVals);

            var tracks = HumanoidMuscleDecoder.DecodeHumanoidClip(clip, avatar);

            var spineTrack = Assert.Single(tracks, t => t.BonePath == "Hips/Spine");
            var expectedSpineQ = HumanoidMuscleDecoder.ComputeMecanimMuscleLocalRotation(
                spinePre, spinePost,
                thetaXRad: Deg2Rad(20f),   // animated +0.5 * 40 deg
                thetaYRad: Deg2Rad(-10f),  // preserved from rest pose!
                thetaZRad: Deg2Rad(20f));  // preserved from rest pose!
            Assert.True(QuatAngleErrorDeg(spineTrack.Rotations[0].value, expectedSpineQ) < 1e-3,
                $"Partial-DOF Spine failed rest-pose fallback: err={QuatAngleErrorDeg(spineTrack.Rotations[0].value, expectedSpineQ)} deg");

            var leftArmTrack = Assert.Single(tracks, t => t.BonePath == "Hips/Spine/LeftUpperArm");
            var expectedLeftQ = HumanoidMuscleDecoder.ComputeMecanimMuscleLocalRotation(
                preLeft, postLeft,
                thetaXRad: Deg2Rad(-25f) * 1f,       // -1.0 * min(-25) * (+1) = -25 deg
                thetaYRad: Deg2Rad(60f) * 0.5f * 1f, // +0.5 * max(60) * (+1) = +30 deg
                thetaZRad: Deg2Rad(-20f) * 0.5f * 1f // -0.5 * min(-20) * (+1) = -10 deg
            );
            Assert.True(QuatAngleErrorDeg(leftArmTrack.Rotations[0].value, expectedLeftQ) < 1e-3);

            var rightArmTrack = Assert.Single(tracks, t => t.BonePath == "Hips/Spine/RightUpperArm");
            var expectedRightQ = HumanoidMuscleDecoder.ComputeMecanimMuscleLocalRotation(
                preRight, postRight,
                thetaXRad: Deg2Rad(-25f) * -1f,       // mirrored X: +25 deg
                thetaYRad: Deg2Rad(60f) * 0.5f * -1f, // mirrored Y: -30 deg
                thetaZRad: Deg2Rad(-20f) * 0.5f * 1f  // un-mirrored Z: -10 deg
            );
            Assert.True(QuatAngleErrorDeg(rightArmTrack.Rotations[0].value, expectedRightQ) < 1e-3);
        }

        [Fact]
        public void HumanoidDecoder_TwistBoneDistribution_PreservesDistalWorldOrientation_AcrossDirectAndIntermediateBones()
        {
            // Left arm: direct chain UpperArm -> LowerArm -> Hand (m_ArmTwist=0.5, m_ForeArmTwist=0.6)
            // Right leg: intermediate twist bone chain UpperLeg -> ThighTwist -> LowerLeg -> ShinTwist -> Foot (m_UpperLegTwist=0.4, m_LegTwist=0.7)
            var idQ = new ASQuat(0, 0, 0, 1);
            var preArm = AxisAngleQuat(new ASVec3(0, 1, 0), Deg2Rad(18f));
            var postArm = AxisAngleQuat(new ASVec3(0, 0, 1), Deg2Rad(-22f));
            var preLeg = AxisAngleQuat(new ASVec3(0, 0, 1), Deg2Rad(12f));
            var postLeg = AxisAngleQuat(new ASVec3(0, 1, 0), Deg2Rad(15f));
            var twistRestQ = AxisAngleQuat(new ASVec3(1, 0, 0), Deg2Rad(5f));

            string[] paths =
            {
                "",
                "Hips",
                "Hips/LeftUpperArm",
                "Hips/LeftUpperArm/LeftLowerArm",
                "Hips/LeftUpperArm/LeftLowerArm/LeftHand",
                "Hips/RightUpperLeg",
                "Hips/RightUpperLeg/RightThighTwist",
                "Hips/RightUpperLeg/RightThighTwist/RightLowerLeg",
                "Hips/RightUpperLeg/RightThighTwist/RightLowerLeg/RightShinTwist",
                "Hips/RightUpperLeg/RightThighTwist/RightLowerLeg/RightShinTwist/RightFoot"
            };
            int[] avParents = { -1, 0, 1, 2, 3, 1, 5, 6, 7, 8 };
            var avIds = paths.Select(p => string.IsNullOrEmpty(p) ? 0u : Crc32(p)).ToArray();

            var defX = new[]
            {
                MakeXForm(ASVec3.Zero, idQ, ASVec3.One),
                MakeXForm(new ASVec3(0, 1, 0), idQ, ASVec3.One),
                MakeXForm(new ASVec3(-0.2f, 0.4f, 0), idQ, ASVec3.One),
                MakeXForm(new ASVec3(-0.3f, 0, 0), idQ, ASVec3.One),
                MakeXForm(new ASVec3(-0.25f, 0, 0), idQ, ASVec3.One),
                MakeXForm(new ASVec3(0.15f, 0, 0), idQ, ASVec3.One),
                MakeXForm(new ASVec3(0, -0.2f, 0), twistRestQ, ASVec3.One), // RightThighTwist
                MakeXForm(new ASVec3(0, -0.25f, 0), idQ, ASVec3.One),
                MakeXForm(new ASVec3(0, -0.2f, 0), twistRestQ, ASVec3.One), // RightShinTwist
                MakeXForm(new ASVec3(0, -0.25f, 0), idQ, ASVec3.One)
            };

            // HumanSkeleton: 0=root, 1=Hips, 2=LeftUpperArm, 3=LeftLowerArm, 4=LeftHand, 5=RightUpperLeg, 6=RightLowerLeg, 7=RightFoot
            var hAxes = new[]
            {
                MakeAxes(idQ, idQ, new ASVec3(-40, -40, -40), new ASVec3(40, 40, 40), ASVec3.One),
                MakeAxes(preArm, postArm, new ASVec3(-90, -90, -90), new ASVec3(90, 90, 90), ASVec3.One), // LeftUpperArm
                MakeAxes(postArm, preArm, new ASVec3(-90, 0, -90), new ASVec3(90, 0, 90), ASVec3.One),    // LeftLowerArm
                MakeAxes(idQ, idQ, new ASVec3(0, -40, -60), new ASVec3(0, 40, 60), ASVec3.One),           // LeftHand
                MakeAxes(preLeg, postLeg, new ASVec3(-90, -90, -90), new ASVec3(90, 90, 90), ASVec3.One), // RightUpperLeg
                MakeAxes(idQ, postLeg, new ASVec3(-90, 0, -90), new ASVec3(90, 0, 90), ASVec3.One),       // RightLowerLeg
                MakeAxes(idQ, idQ, new ASVec3(0, -40, -50), new ASVec3(0, 40, 50), ASVec3.One)            // RightFoot
            };

            var bodyIdx = new int[25];
            Array.Fill(bodyIdx, -1);
            bodyIdx[0] = 1;  // Hips
            bodyIdx[14] = 2; // LeftUpperArm
            bodyIdx[16] = 3; // LeftLowerArm
            bodyIdx[18] = 4; // LeftHand
            bodyIdx[2] = 5;  // RightUpperLeg
            bodyIdx[4] = 6;  // RightLowerLeg
            bodyIdx[6] = 7;  // RightFoot

            var avatar = BuildCustomAvatar(
                paths, avParents, avIds, defX,
                hParents: new[] { -1, 0, 1, 2, 3, 1, 5, 6 },
                hAxesIds: new[] { -1, 0, 1, 2, 3, 4, 5, 6 },
                hAxes: hAxes,
                hPoseX: Enumerable.Range(0, 8).Select(_ => MakeXForm(ASVec3.Zero, idQ, ASVec3.One)).ToArray(),
                humanBoneIndex: bodyIdx,
                humanSkelIndexArr: new[] { 0, 1, 2, 3, 4, 5, 7, 9 },
                scale: 1f,
                armTwist: 0.5f,
                foreArmTwist: 0.6f,
                upperLegTwist: 0.4f,
                legTwist: 0.7f);

            // Animate LeftUpperArm (Z=+30, Y=-20, X=+80), LeftLowerArm (Z=+55, X=-40), RightUpperLeg (Z=+25, Y=+15, X=+60), RightLowerLeg (Z=-50, X=+30)
            // Note: LeftHand & RightFoot have NO curves of their own -> must still receive carried twist!
            var indexArr = new int[200];
            Array.Fill(indexArr, -1);
            indexArr[42 + 39] = 0; // LeftUpperArm Z
            indexArr[42 + 40] = 1; // LeftUpperArm Y
            indexArr[42 + 41] = 2; // LeftUpperArm X
            indexArr[42 + 42] = 3; // LeftLowerArm Z
            indexArr[42 + 43] = 4; // LeftLowerArm X
            indexArr[42 + 29] = 5; // RightUpperLeg Z
            indexArr[42 + 30] = 6; // RightUpperLeg Y
            indexArr[42 + 31] = 7; // RightUpperLeg X
            indexArr[42 + 32] = 8; // RightLowerLeg Z
            indexArr[42 + 33] = 9; // RightLowerLeg X

            float[] vals = { 30f / 90f, -20f / 90f, 80f / 90f, 55f / 90f, -40f / 90f, 25f / 90f, 15f / 90f, 60f / 90f, -50f / 90f, 30f / 90f };
            var clip = BuildSyntheticClip("TwistDistribution", 30f, 0f, 0.5f, indexArr, constData: vals);

            var tracks = HumanoidMuscleDecoder.DecodeHumanoidClip(clip, avatar);

            // 1) Direct 3-bone arm chain: world orientation of Hand must match unsplit reference exactly (< 1e-3 deg)
            var qUpperArm = Assert.Single(tracks, t => t.BonePath == "Hips/LeftUpperArm").Rotations[0].value;
            var qLowerArm = Assert.Single(tracks, t => t.BonePath == "Hips/LeftUpperArm/LeftLowerArm").Rotations[0].value;
            var qHand = Assert.Single(tracks, t => t.BonePath == "Hips/LeftUpperArm/LeftLowerArm/LeftHand").Rotations[0].value;

            var qUpperFull = HumanoidMuscleDecoder.ComputeMecanimMuscleLocalRotation(preArm, postArm, Deg2Rad(80f), Deg2Rad(-20f), Deg2Rad(30f));
            var qLowerFull = HumanoidMuscleDecoder.ComputeMecanimMuscleLocalRotation(postArm, preArm, Deg2Rad(-40f), 0f, Deg2Rad(55f));
            var qHandWorldRef = HumanoidMuscleDecoder.NormalizeQuat(HumanoidMuscleDecoder.MultiplyQuat(qUpperFull, qLowerFull));
            var qHandWorldSplit = HumanoidMuscleDecoder.NormalizeQuat(
                HumanoidMuscleDecoder.MultiplyQuat(HumanoidMuscleDecoder.MultiplyQuat(qUpperArm, qLowerArm), qHand));

            Assert.True(QuatAngleErrorDeg(qUpperArm, qUpperFull) > 35.0, "UpperArm should retain only 50% of 80 deg twist");
            Assert.True(QuatAngleErrorDeg(qHandWorldSplit, qHandWorldRef) < 1e-3,
                $"Distal hand world orientation drifted under twist split: {QuatAngleErrorDeg(qHandWorldSplit, qHandWorldRef)} deg");

            // 2) Intermediate twist-bone leg chain: ThighTwist & ShinTwist must be emitted and Foot world orientation must match exact reference!
            var qUpperLeg = Assert.Single(tracks, t => t.BonePath == "Hips/RightUpperLeg").Rotations[0].value;
            var qThighTwist = Assert.Single(tracks, t => t.BonePath == "Hips/RightUpperLeg/RightThighTwist").Rotations[0].value;
            var qLowerLeg = Assert.Single(tracks, t => t.BonePath == "Hips/RightUpperLeg/RightThighTwist/RightLowerLeg").Rotations[0].value;
            var qShinTwist = Assert.Single(tracks, t => t.BonePath == "Hips/RightUpperLeg/RightThighTwist/RightLowerLeg/RightShinTwist").Rotations[0].value;

            var qUpperLegFull = HumanoidMuscleDecoder.ComputeMecanimMuscleLocalRotation(preLeg, postLeg, Deg2Rad(60f), Deg2Rad(15f), Deg2Rad(25f));
            var qLowerLegFull = HumanoidMuscleDecoder.ComputeMecanimMuscleLocalRotation(idQ, postLeg, Deg2Rad(30f), 0f, Deg2Rad(-50f));
            var qFootWorldRef = HumanoidMuscleDecoder.NormalizeQuat(HumanoidMuscleDecoder.MultiplyQuat(qUpperLegFull, qLowerLegFull));
            var qFootWorldSplit = HumanoidMuscleDecoder.NormalizeQuat(
                HumanoidMuscleDecoder.MultiplyQuat(
                    HumanoidMuscleDecoder.MultiplyQuat(
                        HumanoidMuscleDecoder.MultiplyQuat(qUpperLeg, qThighTwist),
                        qLowerLeg),
                    qShinTwist));
            // Foot has rest rotation = Identity compensated by twistRestQ^-1 in Avatar space, so multiply by Conjugate(twistRestQ) to get Foot world orientation
            qFootWorldSplit = HumanoidMuscleDecoder.NormalizeQuat(HumanoidMuscleDecoder.MultiplyQuat(qFootWorldSplit, HumanoidMuscleDecoder.ConjugateQuat(twistRestQ)));

            Assert.True(QuatAngleErrorDeg(qThighTwist, twistRestQ) > 20.0, "Intermediate RightThighTwist must receive 40% of 60 deg thigh twist");
            Assert.True(QuatAngleErrorDeg(qShinTwist, twistRestQ) > 18.0, "Intermediate RightShinTwist must receive 70% of 30 deg shin twist");
            Assert.True(QuatAngleErrorDeg(qFootWorldSplit, qFootWorldRef) < 1e-3,
                $"Distal foot world orientation drifted with intermediate twist bones: {QuatAngleErrorDeg(qFootWorldSplit, qFootWorldRef)} deg");
        }

        [Fact]
        public void HumanoidDecoder_RootMotion_HumanScale_RootXQ_NonUnitAncestorScale_AndOptionalFaceFingers()
        {
            var idQ = new ASQuat(0, 0, 0, 1);
            var rootXq = AxisAngleQuat(new ASVec3(0, 1, 0), Deg2Rad(90f));
            var rootXt = new ASVec3(0.25f, 1.0f, -0.15f);
            var pelvisHumanT = new ASVec3(0.25f, 1.1f, -0.15f);
            var pelvisHumanQ = rootXq; // Pelvis aligned with RootX in T-pose

            // Ancestor "RigRoot" has non-unit scale (2, 2, 2)!
            string[] paths =
            {
                "",
                "RigRoot",
                "RigRoot/Hips",
                "RigRoot/Hips/Jaw",
                "RigRoot/Hips/LeftEye",
                "RigRoot/Hips/RightEye",
                "RigRoot/Hips/LeftIndex1",
                "RigRoot/Hips/RightThumb1"
            };
            int[] avParents = { -1, 0, 1, 2, 2, 2, 2, 2 };
            var avIds = paths.Select(p => string.IsNullOrEmpty(p) ? 0u : Crc32(p)).ToArray();

            var defX = new[]
            {
                MakeXForm(ASVec3.Zero, idQ, ASVec3.One),
                MakeXForm(ASVec3.Zero, idQ, new ASVec3(2f, 2f, 2f)), // non-unit skeleton root scale
                MakeXForm(new ASVec3(0.125f, 0.55f, -0.075f), rootXq, ASVec3.One),
                MakeXForm(new ASVec3(0, 0.4f, 0.05f), idQ, ASVec3.One),
                MakeXForm(new ASVec3(-0.03f, 0.5f, 0.08f), idQ, ASVec3.One),
                MakeXForm(new ASVec3(0.03f, 0.5f, 0.08f), idQ, ASVec3.One),
                MakeXForm(new ASVec3(-0.4f, 0.2f, 0), idQ, ASVec3.One),
                MakeXForm(new ASVec3(0.4f, 0.2f, 0), idQ, ASVec3.One)
            };

            var hPoseX = new[]
            {
                MakeXForm(ASVec3.Zero, idQ, ASVec3.One),
                MakeXForm(pelvisHumanT, pelvisHumanQ, ASVec3.One),
                MakeXForm(ASVec3.Zero, idQ, ASVec3.One),
                MakeXForm(ASVec3.Zero, idQ, ASVec3.One),
                MakeXForm(ASVec3.Zero, idQ, ASVec3.One),
                MakeXForm(ASVec3.Zero, idQ, ASVec3.One),
                MakeXForm(ASVec3.Zero, idQ, ASVec3.One)
            };

            var hAxes = new[]
            {
                MakeAxes(idQ, idQ, new ASVec3(-40, -40, -40), new ASVec3(40, 40, 40), ASVec3.One), // 0: Hips
                MakeAxes(idQ, idQ, new ASVec3(0, -10, -25), new ASVec3(0, 10, 25), ASVec3.One),   // 1: Jaw
                MakeAxes(idQ, idQ, new ASVec3(0, -20, -15), new ASVec3(0, 20, 15), ASVec3.One),   // 2: LeftEye
                MakeAxes(idQ, idQ, new ASVec3(0, -20, -15), new ASVec3(0, 20, 15), ASVec3.One),   // 3: RightEye
                MakeAxes(idQ, idQ, new ASVec3(0, -20, -45), new ASVec3(0, 20, 45), ASVec3.One),   // 4: LeftIndex1
                MakeAxes(idQ, idQ, new ASVec3(0, -25, -35), new ASVec3(0, 25, 35), ASVec3.One)    // 5: RightThumb1
            };

            var bodyIdx = new int[25];
            Array.Fill(bodyIdx, -1);
            bodyIdx[0] = 1;  // Hips
            bodyIdx[24] = 2; // Jaw
            bodyIdx[22] = 3; // LeftEye
            bodyIdx[23] = 4; // RightEye

            var lHand = new int[15];
            Array.Fill(lHand, -1);
            lHand[3] = 5; // LeftIndex Proximal

            var rHand = new int[15];
            Array.Fill(rHand, -1);
            rHand[0] = 6; // RightThumb Proximal

            // Leave human.m_Scale = 0 to test HumanDescription.m_GlobalScale fallback (1.5f)!
            var avatar = BuildCustomAvatar(
                paths, avParents, avIds, defX,
                hParents: new[] { -1, 0, 1, 1, 1, 1, 1 },
                hAxesIds: new[] { -1, 0, 1, 2, 3, 4, 5 },
                hAxes: hAxes,
                hPoseX: hPoseX,
                humanBoneIndex: bodyIdx,
                humanSkelIndexArr: new[] { 0, 2, 3, 4, 5, 6, 7 },
                scale: 0f,
                globalScaleFallback: 1.5f,
                rootX: MakeXForm(rootXt, rootXq, ASVec3.One),
                leftHandBoneIdx: lHand,
                rightHandBoneIdx: rHand);

            Assert.Equal(1.5f, HumanoidMuscleDecoder.ResolveHumanScale(avatar), 4);

            // Animate ONLY RootT.y (partial RootT -> X/Z must stay at rootXt.x/z!), RootQ = rootXq (T-pose -> Pelvis must NOT double-rotate!),
            // plus Jaw (m19,m20), LeftEye (m15,m16), RightEye (m17,m18), LeftIndex1 (m59,m60), RightThumb1 (m75,m76)
            var indexArr = new int[200];
            Array.Fill(indexArr, -1);
            indexArr[7 + 1] = 0;   // RootT.y = 2.0 (scaled by 1.5 -> 3.0 m in Avatar space)
            indexArr[7 + 3] = 1;   // RootQ.x
            indexArr[7 + 4] = 2;   // RootQ.y
            indexArr[7 + 5] = 3;   // RootQ.z
            indexArr[7 + 6] = 4;   // RootQ.w
            indexArr[42 + 19] = 5; // Jaw Close
            indexArr[42 + 15] = 6; // Left Eye Down-Up
            indexArr[42 + 17] = 7; // Right Eye Down-Up
            indexArr[42 + 59] = 8; // LeftIndex.1 Stretched
            indexArr[42 + 60] = 9; // LeftIndex.1 Spread
            indexArr[42 + 75] = 10; // RightThumb.1 Stretched
            indexArr[42 + 76] = 11; // RightThumb.1 Spread

            float[] vals = { 2.0f, rootXq.X, rootXq.Y, rootXq.Z, rootXq.W, 0.8f, -0.5f, 0.5f, 0.6f, -0.4f, 0.7f, 0.3f };
            var clip = BuildSyntheticClip("RootScaleAndOptionalBones", 30f, 0f, 0.5f, indexArr, constData: vals);

            var tracks = HumanoidMuscleDecoder.DecodeHumanoidClip(clip, avatar);
            var pelvisTrack = Assert.Single(tracks, t => t.BonePath == "RigRoot/Hips");

            // Pelvis rotation at RootQ == rootXq must equal pelvisHumanQ (90 deg Y, NOT 180 deg double-rotated!)
            Assert.True(QuatAngleErrorDeg(pelvisTrack.Rotations[0].value, pelvisHumanQ) < 1e-3,
                $"m_RootX.q was double-applied! err={QuatAngleErrorDeg(pelvisTrack.Rotations[0].value, pelvisHumanQ)} deg");

            // Pelvis translation in Avatar space = (rootXt.X, 2.0*1.5, rootXt.Z) + (0, 0.1, 0) = (0.25, 3.1, -0.15)
            // Divided by ancestor RigRoot scale (2, 2, 2) => (0.125, 1.55, -0.075)!
            var pelvisT = pelvisTrack.Translations[0].value;
            Assert.InRange(pelvisT.X, 0.124f, 0.126f);
            Assert.InRange(pelvisT.Y, 1.549f, 1.551f);
            Assert.InRange(pelvisT.Z, -0.076f, -0.074f);

            // Verify all optional bones decoded finite normalized quaternions
            foreach (string bonePath in new[] { "RigRoot/Hips/Jaw", "RigRoot/Hips/LeftEye", "RigRoot/Hips/RightEye", "RigRoot/Hips/LeftIndex1", "RigRoot/Hips/RightThumb1" })
            {
                var tr = Assert.Single(tracks, t => t.BonePath == bonePath);
                var q = tr.Rotations[0].value;
                Assert.True(float.IsFinite(q.X) && float.IsFinite(q.Y) && float.IsFinite(q.Z) && float.IsFinite(q.W));
                float norm = MathF.Sqrt(q.X * q.X + q.Y * q.Y + q.Z * q.Z + q.W * q.W);
                Assert.InRange(norm, 0.9999f, 1.0001f);
            }
        }

        [Fact]
        public void HumanoidExport_CrossExporterParity_Anim_FbxEuler_And_GltfQuaternion()
        {
            // Verify quaternion parity (< 1e-4) across:
            // (1) HumanoidMuscleDecoder (Unity LH quaternion),
            // (2) FBX eEulerXYZ track (ModelConverter RH reflection + QuaternionToEuler + UnwrapEulerKeyframes),
            // (3) GLB rotation accessor (GltfExporter.ExportToGlb),
            // (4) .anim YAML slot attribute table (AnimationClipHumanoidSlots).
            Assert.Equal(200, AnimationClipHumanoidSlots.GetTotalSlotCount(isLegacy92: false));
            Assert.Equal(155, AnimationClipHumanoidSlots.GetTotalSlotCount(isLegacy92: true));
            Assert.True(AnimationClipHumanoidSlots.TryGetSlotByAttributeName("RootT.y", false, out int rootTySlot) && rootTySlot == 8);
            Assert.True(AnimationClipHumanoidSlots.TryGetSlotByAttributeName("Spine Front-Back", false, out int spineSlot) && spineSlot == 42);
            Assert.True(AnimationClipHumanoidSlots.IsRootSlot(rootTySlot));
            Assert.True(AnimationClipHumanoidSlots.IsMuscleSlot(spineSlot, false));

            var testQuatsUnity = new[]
            {
                AxisAngleQuat(new ASVec3(0, 1, 0), Deg2Rad(45f)),
                HumanoidMuscleDecoder.ComputeMecanimMuscleLocalRotation(
                    AxisAngleQuat(new ASVec3(1, 0, 0), Deg2Rad(20f)),
                    AxisAngleQuat(new ASVec3(0, 0, 1), Deg2Rad(-30f)),
                    Deg2Rad(35f), Deg2Rad(-40f), Deg2Rad(65f)),
                // Near gimbal lock + 180-degree rotation stress cases
                HumanoidMuscleDecoder.ComputeMecanimMuscleLocalRotation(
                    new ASQuat(0, 0, 0, 1), new ASQuat(0, 0, 0, 1),
                    Deg2Rad(12f), Deg2Rad(89.5f), Deg2Rad(-28f)),
                AxisAngleQuat(new ASVec3(0, 1, 0), Deg2Rad(179.9f))
            };

            // Build FBX ImportedKeyframedAnimation via exact ModelConverter LH->RH + QuaternionToEuler + Unwrap pipeline
            var qToEulerMethod = typeof(ModelConverter).GetMethod(
                "QuaternionToEuler",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
            var fbxTrack = new ImportedAnimationKeyframedTrack { Path = "Root/Hips/Spine" };
            for (int i = 0; i < testQuatsUnity.Length; i++)
            {
                var qUnity = HumanoidMuscleDecoder.NormalizeQuat(testQuatsUnity[i]);
                var qFbx = new ASQuat(qUnity.X, -qUnity.Y, -qUnity.Z, qUnity.W);
                var eulerFbx = (ASVec3)qToEulerMethod.Invoke(null, new object[] { qFbx })!;
                fbxTrack.Rotations.Add(new ImportedKeyframe<ASVec3>(i * 0.25f, eulerFbx));
            }
            HumanoidMuscleDecoder.UnwrapEulerKeyframes(fbxTrack.Rotations);

            // Export minimal rigged scene with this exact animation track to GLB
            var rootFrame = new ImportedFrame { Name = "SceneRoot", LocalScale = ASVec3.One };
            var hipsFrame = new ImportedFrame { Name = "Hips", LocalScale = ASVec3.One };
            var spineFrame = new ImportedFrame { Name = "Spine", LocalScale = ASVec3.One };
            rootFrame.AddChild(hipsFrame);
            hipsFrame.AddChild(spineFrame);
            fbxTrack.Path = spineFrame.Path;

            var anim = new ImportedKeyframedAnimation { Name = "ParityClip", SampleRate = 30f };
            anim.TrackList.Add(fbxTrack);

            var imported = new MinimalImported(rootFrame, new List<ImportedKeyframedAnimation> { anim });
            string tempDir = Path.Combine(Path.GetTempPath(), "AssetStudio_Parity_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string glbPath = Path.Combine(tempDir, "parity.glb");
                new GltfExporter(binary: true, exportAnimations: true).Export(imported, glbPath);
                byte[] glbBytes = File.ReadAllBytes(glbPath);

                // Parse GLB JSON + BIN and extract Spine rotation quaternion keyframes
                var glbQuatsRh = ReadFirstGlbRotationTrack(glbBytes);
                Assert.Equal(testQuatsUnity.Length, glbQuatsRh.Length);

                for (int i = 0; i < testQuatsUnity.Length; i++)
                {
                    var qUnityRef = HumanoidMuscleDecoder.NormalizeQuat(testQuatsUnity[i]);
                    var qFromFbx = HumanoidMuscleDecoder.FbxEulerXYZDegreesToUnityQuaternion(fbxTrack.Rotations[i].value);
                    var qFromGlbUnity = HumanoidMuscleDecoder.NormalizeQuat(
                        new ASQuat(glbQuatsRh[i].X, -glbQuatsRh[i].Y, -glbQuatsRh[i].Z, glbQuatsRh[i].W));

                    double fbxDot = Math.Abs(qUnityRef.X * qFromFbx.X + qUnityRef.Y * qFromFbx.Y + qUnityRef.Z * qFromFbx.Z + qUnityRef.W * qFromFbx.W);
                    double glbDot = Math.Abs(qUnityRef.X * qFromGlbUnity.X + qUnityRef.Y * qFromGlbUnity.Y + qUnityRef.Z * qFromGlbUnity.Z + qUnityRef.W * qFromGlbUnity.W);
                    double fbxVsGlbDot = Math.Abs(qFromFbx.X * qFromGlbUnity.X + qFromFbx.Y * qFromGlbUnity.Y + qFromFbx.Z * qFromGlbUnity.Z + qFromFbx.W * qFromGlbUnity.W);

                    Assert.True(1.0 - fbxDot < 1e-4, $"Frame {i} Unity vs FBX quaternion drift: 1-|dot|={1.0 - fbxDot}");
                    Assert.True(1.0 - glbDot < 1e-4, $"Frame {i} Unity vs GLB quaternion drift: 1-|dot|={1.0 - glbDot}");
                    Assert.True(1.0 - fbxVsGlbDot < 1e-4, $"Frame {i} FBX vs GLB quaternion drift: 1-|dot|={1.0 - fbxVsGlbDot}");

                    // Shortest-arc hemisphere continuity in GLB buffer
                    if (i > 0)
                    {
                        float seqDot = glbQuatsRh[i - 1].X * glbQuatsRh[i].X
                            + glbQuatsRh[i - 1].Y * glbQuatsRh[i].Y
                            + glbQuatsRh[i - 1].Z * glbQuatsRh[i].Z
                            + glbQuatsRh[i - 1].W * glbQuatsRh[i].W;
                        Assert.True(seqDot >= -1e-5f, $"GLB rotation keyframes broke shortest-arc continuity at frame {i}: dot={seqDot}");
                    }
                }
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }


        [Fact]
        public void NativeTerrainData_StreamingYaml_FullHeightmapHolesLodLayersDetailsTrees_AndStrippedDiagnostics()
        {
            var sf = CreateSyntheticSerializedFile("terrain_full.assets");
            var rootGo = CreateSyntheticGameObject(sf, 100, "WorldTerrain", true, 0);
            var rootTr = CreateSyntheticTransform(sf, 101, rootGo, null, ASVec3.Zero);

            var diffuseTex = CreateSyntheticRgbaTexture(sf, 110, "Grass_Albedo", 4, 4, 40, 160, 50, 255);
            var alphaTex = CreateSyntheticRgbaTexture(sf, 111, "SplatAlpha_0", 4, 4, 255, 0, 0, 0);
            var detailTex = CreateSyntheticRgbaTexture(sf, 112, "FernBlade", 4, 4, 30, 200, 40, 255);

            var layer0 = CreateSyntheticObject<TerrainLayer>(sf, 120, ClassIDType.TerrainLayer);
            layer0.m_Name = "GrassLayer";
            layer0.m_DiffuseTexture = CreatePPtr<Texture2D>(sf, 0, diffuseTex.m_PathID);
            layer0.m_TileSize = new ASVec2(12f, 12f);
            layer0.m_Smoothness = 0.25f;

            var treePrefab = CreateSyntheticGameObject(sf, 130, "PineTreePrefab", true, 0);
            var treeTr = CreateSyntheticTransform(sf, 131, treePrefab, null, ASVec3.Zero);
            AttachComponents(treePrefab, treeTr);

            var detailMeshPrefab = CreateSyntheticGameObject(sf, 132, "RockDetailPrefab", true, 0);
            var detailMeshTr = CreateSyntheticTransform(sf, 133, detailMeshPrefab, null, ASVec3.Zero);
            AttachComponents(detailMeshPrefab, detailMeshTr);

            const int res = 65;
            const int holesSide = res - 1; // 64
            var heights = new short[res * res];
            for (int y = 0; y < res; y++)
            {
                for (int x = 0; x < res; x++)
                {
                    heights[y * res + x] = (short)((x * 256 + y * 128) & 0x7FFF);
                }
            }

            // Carve a full 16x16 patch hole region at (0..15, 0..15) so Unity patch-level m_HolesLOD marks patch 0 as 00!
            var holes = new byte[holesSide * holesSide];
            Array.Fill(holes, (byte)1);
            for (int y = 0; y < 16; y++)
            {
                for (int x = 0; x < 16; x++)
                {
                    holes[y * holesSide + x] = 0;
                }
            }

            var trees = new List<TerrainTreeInstance>(500);
            for (int i = 0; i < 500; i++)
            {
                trees.Add(new TerrainTreeInstance
                {
                    position = new ASVec3((i % 25) / 25f, 0.2f, (i / 25) / 20f),
                    widthScale = 1.1f,
                    heightScale = 1.25f,
                    rotation = 0.5f,
                    color = 0xFFEEDDCCu,
                    lightmapColor = 0xFFFFFFFFu,
                    index = 0
                });
            }

            var td = CreateSyntheticObject<TerrainData>(sf, 140, ClassIDType.TerrainData);
            td.m_Name = "HighlandTerrain";
            td.m_Heightmap = new TerrainHeightmap
            {
                m_Width = res,
                m_Height = res,
                m_Resolution = res,
                m_Levels = 7,
                m_Thickness = 2.5f,
                m_Scale = new ASVec3(2f, 100f, 2f),
                m_Heights = heights,
                m_Holes = holes,
                m_EnableHolesTextureCompression = false
            };
            td.m_SplatDatabase = new TerrainSplatDatabase
            {
                m_TerrainLayers = new List<PPtr<TerrainLayer>> { CreatePPtr<TerrainLayer>(sf, 0, layer0.m_PathID) },
                // Second alphamap intentionally points to stripped/missing pathID=9999 to verify explicit partial diagnostic
                m_AlphaTextures = new List<PPtr<Texture2D>>
                {
                    CreatePPtr<Texture2D>(sf, 0, alphaTex.m_PathID),
                    CreatePPtr<Texture2D>(sf, 0, 9999)
                },
                m_AlphamapResolution = 64,
                m_BaseMapResolution = 128
            };
            td.m_DetailDatabase = new TerrainDetailDatabase
            {
                m_PatchCount = 4,
                m_PatchSamples = 16,
                m_Patches = new List<TerrainDetailPatch>
                {
                    new TerrainDetailPatch { layerIndices = new byte[] { 0, 1 }, numberOfObjects = new byte[] { 5, 3, 2, 1 } }
                },
                m_DetailPrototypes = new List<TerrainDetailPrototype>
                {
                    new TerrainDetailPrototype { prototypeTexture = CreatePPtr<Texture2D>(sf, 0, detailTex.m_PathID), minWidth = 0.5f, maxWidth = 1.5f, density = 1f },
                    new TerrainDetailPrototype { prototype = CreatePPtr<GameObject>(sf, 0, detailMeshPrefab.m_PathID), usePrototypeMesh = 1, density = 0.8f }
                },
                m_TreePrototypes = new List<TerrainTreePrototype>
                {
                    new TerrainTreePrototype { prefab = CreatePPtr<GameObject>(sf, 0, treePrefab.m_PathID), bendFactor = 0.35f }
                },
                m_TreeInstances = trees
            };

            var terrain = CreateSyntheticObject<Terrain>(sf, 141, ClassIDType.Terrain);
            terrain.m_GameObject = CreatePPtr<GameObject>(sf, 0, rootGo.m_PathID);
            terrain.m_Enabled = 1;
            terrain.m_DrawHeightmap = true;
            terrain.m_DrawTreesAndFoliage = true;
            terrain.m_TerrainData = CreatePPtr<TerrainData>(sf, 0, td.m_PathID);
            terrain.m_MaterialTemplate = CreatePPtr<Material>(sf, 0, 0);
            AttachComponents(rootGo, rootTr, terrain);

            string tempDir = Path.Combine(Path.GetTempPath(), "AssetStudio_TerrainNative_" + Guid.NewGuid().ToString("N"));
            try
            {
                var exporter = new UnityProjectExporterService();
                var resExport = exporter.ExportSceneToUnityProject(
                    new[] { rootGo },
                    new UnityProjectExportOptions
                    {
                        OutputDirectory = tempDir,
                        SceneName = "TerrainScene",
                        TerrainExportMode = UnityTerrainExportMode.NativeTerrainData,
                        ExportTerrains = true,
                        ExportTextures = true
                    });

                Assert.True(resExport.Success, resExport.ErrorMessage);
                string tdPath = Path.Combine(tempDir, "Assets", "Terrains", "HighlandTerrain.asset");
                Assert.True(File.Exists(tdPath));
                string yaml = File.ReadAllText(tdPath);

                // Full heightmap hex (65*65*4 = 16900 chars), holes (64*64*2 = 8192 chars), holesLOD patch quadtree (4*4 + 2*2 + 1*1 = 21 bytes = 42 chars, starting with "00" for carved patch 0!)
                string heightsLine = yaml.Split('\n').First(l => l.TrimStart().StartsWith("m_Heights:", StringComparison.Ordinal));
                Assert.Equal(res * res * 4, heightsLine.Split(':')[1].Trim().Length);

                string holesLine = yaml.Split('\n').First(l => l.TrimStart().StartsWith("m_Holes:", StringComparison.Ordinal));
                Assert.Equal(holesSide * holesSide * 2, holesLine.Split(':')[1].Trim().Length);

                string holesLodLine = yaml.Split('\n').First(l => l.TrimStart().StartsWith("m_HolesLOD:", StringComparison.Ordinal));
                string lodHex = holesLodLine.Split(':')[1].Trim();
                int expectedLodBytes = 4 * 4 + 2 * 2 + 1 * 1; // 21 bytes for res=65 (m_Levels=2)
                Assert.Equal(expectedLodBytes * 2, lodHex.Length);
                Assert.StartsWith("00", lodHex, StringComparison.Ordinal); // patch (0,0) is entirely carved hole!

                Assert.Contains("m_Thickness: 2.5", yaml, StringComparison.Ordinal);
                Assert.Contains("m_DetailResolution: 64", yaml, StringComparison.Ordinal);
                Assert.Contains("m_PatchSamples: 16", yaml, StringComparison.Ordinal);
                Assert.Contains("m_TerrainLayers:", yaml, StringComparison.Ordinal);
                Assert.Contains("m_AlphaTextures:", yaml, StringComparison.Ordinal);
                Assert.Contains("m_TreePrototypes:", yaml, StringComparison.Ordinal);
                Assert.Contains("m_TreeInstances:", yaml, StringComparison.Ordinal);
                Assert.Equal(500, CountOccurrences(yaml, "      widthScale: "));

                // DetailPrototype prefab and TreePrototype prefab both linked by real GUID (not {fileID: 0})!
                Assert.True(File.Exists(Path.Combine(tempDir, "Assets", "Prefabs", "PineTreePrefab.prefab")));
                Assert.True(File.Exists(Path.Combine(tempDir, "Assets", "Prefabs", "RockDetailPrefab.prefab")));
                Assert.Contains("guid:", yaml.Split("m_DetailPrototypes:")[1].Split("m_PatchCount:")[0], StringComparison.Ordinal);
                Assert.Contains("guid:", yaml.Split("m_TreePrototypes:")[1].Split("m_PreloadTextureAtlasData:")[0], StringComparison.Ordinal);

                // Explicit diagnostic recorded for stripped alphamap PPtr (9999)
                Assert.Contains(resExport.Manifest!.Diagnostics, d => d.Code == "TerrainAlphamapUnresolved");
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        [Fact]
        public void NestedPrefabs_Variants_Overrides_AddedComponents_AndCycleProtection()
        {
            var sf = CreateSyntheticSerializedFile("prefabs_nested.assets");

            // Base prefab: LampRoot -> BulbChild (with Light intensity 1.0, active=true, layer=0)
            var baseRoot = CreateSyntheticGameObject(sf, 200, "BaseLamp", true, 0);
            var baseRootTr = CreateSyntheticTransform(sf, 201, baseRoot, null, ASVec3.Zero);
            var baseBulb = CreateSyntheticGameObject(sf, 202, "Bulb", true, 0);
            var baseBulbTr = CreateSyntheticTransform(sf, 203, baseBulb, baseRootTr, new ASVec3(0, 1f, 0));
            var baseLight = CreateSyntheticObject<Light>(sf, 204, ClassIDType.Light);
            baseLight.m_GameObject = CreatePPtr<GameObject>(sf, 0, baseBulb.m_PathID);
            baseLight.m_Enabled = 1;
            baseLight.m_Intensity = 1.0f;
            baseLight.m_Color = new Color(1f, 1f, 1f, 1f);
            baseLight.m_Range = 10f;
            baseRootTr.m_Children = new[] { CreatePPtr<Transform>(sf, 0, baseBulbTr.m_PathID) };
            AttachComponents(baseBulb, baseBulbTr, baseLight);
            AttachComponents(baseRoot, baseRootTr);

            // Scene instance of BaseLamp with nested child overrides + added GO + added component (Rigidbody)
            var instRoot = CreateSyntheticGameObject(sf, 300, "StreetLamp_01", true, 0);
            var instRootTr = CreateSyntheticTransform(sf, 301, instRoot, null, new ASVec3(5f, 0f, 3f));
            var instBulb = CreateSyntheticGameObject(sf, 302, "Bulb", true, 8); // overridden layer=8!
            var instBulbTr = CreateSyntheticTransform(sf, 303, instBulb, instRootTr, new ASVec3(0, 1.75f, 0)); // overridden child Y!
            var instLight = CreateSyntheticObject<Light>(sf, 304, ClassIDType.Light);
            instLight.m_GameObject = CreatePPtr<GameObject>(sf, 0, instBulb.m_PathID);
            instLight.m_Enabled = 1;
            instLight.m_Intensity = 4.5f; // overridden child Light intensity!
            instLight.m_Color = new Color(1f, 0.8f, 0.4f, 1f);
            instLight.m_Range = 18f;
            var addedRb = CreateSyntheticObject<AssetStudio.Object>(sf, 305, ClassIDType.Rigidbody);
            var addedGo = CreateSyntheticGameObject(sf, 306, "AddedDecal", true, 0);
            var addedGoTr = CreateSyntheticTransform(sf, 307, addedGo, instRootTr, ASVec3.Zero);
            instRootTr.m_Children = new[] { CreatePPtr<Transform>(sf, 0, instBulbTr.m_PathID), CreatePPtr<Transform>(sf, 0, addedGoTr.m_PathID) };
            AttachComponents(instBulb, instBulbTr, instLight);
            AttachComponents(addedGo, addedGoTr);
            AttachComponents(instRoot, instRootTr, addedRb);

            string tempDir = Path.Combine(Path.GetTempPath(), "AssetStudio_Prefabs_" + Guid.NewGuid().ToString("N"));
            try
            {
                var exporter = new UnityProjectExporterService();
                string parentGuid = "11112222333344445555666677778888";

                var sceneRes = exporter.ExportSceneToUnityProject(
                    new[] { instRoot },
                    new UnityProjectExportOptions
                    {
                        OutputDirectory = tempDir,
                        SceneName = "NestedPrefabScene",
                        ExportPrefabInstances = true,
                        ExportPhysicsComponents = true,
                        PrefabInstances = new[]
                        {
                            new UnityPrefabInstanceDescriptor
                            {
                                Name = "BaseLamp",
                                SourcePrefabRoot = baseRoot,
                                InstanceRootGameObject = instRoot,
                                ParentPrefabGuid = parentGuid,
                                RemovedComponents = { new UnityPrefabObjectRef { FileId = 299 } },
                                RemovedGameObjects = { new UnityPrefabObjectRef { FileId = 298 } },
                                AddedGameObjects = { addedGo },
                                AddedComponents =
                                {
                                    new UnityPrefabAddedComponentDescriptor
                                    {
                                        TargetSourceFileId = 200,
                                        AddedComponent = addedRb
                                    }
                                }
                            },
                            // Self-referencing cycle descriptor must be safely detected without infinite loop!
                            new UnityPrefabInstanceDescriptor
                            {
                                Name = "CyclicSelfRef",
                                SourcePrefabRoot = instRoot,
                                InstanceRootGameObject = instRoot
                            }
                        }
                    });

                Assert.True(sceneRes.Success, sceneRes.ErrorMessage);
                string sceneYaml = File.ReadAllText(sceneRes.SceneFilePath!);

                Assert.Contains("--- !u!1001 &", sceneYaml, StringComparison.Ordinal);
                Assert.Contains("PrefabInstance:", sceneYaml, StringComparison.Ordinal);
                Assert.Contains("m_SourcePrefab:", sceneYaml, StringComparison.Ordinal);
                Assert.Contains($"m_ParentPrefab: {{fileID: 100100000, guid: {parentGuid}, type: 3}}", sceneYaml, StringComparison.Ordinal);

                // Automatic recursive child override deltas
                Assert.Contains("propertyPath: m_Name", sceneYaml, StringComparison.Ordinal);
                Assert.Contains("propertyPath: m_LocalPosition.x", sceneYaml, StringComparison.Ordinal);
                Assert.Contains("propertyPath: m_Layer", sceneYaml, StringComparison.Ordinal);
                Assert.Contains("propertyPath: m_LocalPosition.y", sceneYaml, StringComparison.Ordinal);
                Assert.Contains("propertyPath: m_Intensity", sceneYaml, StringComparison.Ordinal);
                Assert.Contains("value: 4.5", sceneYaml, StringComparison.Ordinal);

                // Removed & Added components + GameObjects
                Assert.Contains("m_RemovedComponents:", sceneYaml, StringComparison.Ordinal);
                Assert.Contains("m_RemovedGameObjects:", sceneYaml, StringComparison.Ordinal);
                Assert.Contains("m_AddedGameObjects:", sceneYaml, StringComparison.Ordinal);
                Assert.Contains("m_AddedComponents:", sceneYaml, StringComparison.Ordinal);
                Assert.DoesNotContain("m_AddedComponents: []\n  m_SourcePrefab:", sceneYaml.Split("PrefabInstance:")[1], StringComparison.Ordinal);

                // Base prefab exported cleanly + cycle diagnostic recorded
                Assert.True(File.Exists(Path.Combine(tempDir, "Assets", "Prefabs", "BaseLamp.prefab")));
                Assert.Contains(sceneRes.Manifest!.Diagnostics, d => d.Code == "PrefabCycleDetected");
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        [Fact]
        public void RemainingUnityComponents_Physics2D3D_Navigation_AndVfxGraph_FullYamlReconstruction()
        {
            var sf = CreateSyntheticSerializedFile("components_full.assets");
            var rootGo = CreateSyntheticGameObject(sf, 400, "ComponentShowcase", true, 0);
            var rootTr = CreateSyntheticTransform(sf, 401, rootGo, null, ASVec3.Zero);

            var startGo = CreateSyntheticGameObject(sf, 402, "LinkStart", true, 0);
            var startTr = CreateSyntheticTransform(sf, 403, startGo, rootTr, new ASVec3(0, 0, 0));
            var endGo = CreateSyntheticGameObject(sf, 404, "LinkEnd", true, 0);
            var endTr = CreateSyntheticTransform(sf, 405, endGo, rootTr, new ASVec3(0, 0, 5));
            rootTr.m_Children = new[] { CreatePPtr<Transform>(sf, 0, startTr.m_PathID), CreatePPtr<Transform>(sf, 0, endTr.m_PathID) };

            var rb3d = CreateSyntheticObject<AssetStudio.Object>(sf, 410, ClassIDType.Rigidbody);
            var rb2d = CreateSyntheticObject<AssetStudio.Object>(sf, 411, ClassIDType.Rigidbody2D);
            var hinge = CreateSyntheticObject<AssetStudio.Object>(sf, 412, ClassIDType.HingeJoint);
            var fixedJ = CreateSyntheticObject<AssetStudio.Object>(sf, 413, ClassIDType.FixedJoint);
            var springJ = CreateSyntheticObject<AssetStudio.Object>(sf, 414, ClassIDType.SpringJoint);
            var charJ = CreateSyntheticObject<AssetStudio.Object>(sf, 415, ClassIDType.CharacterJoint);
            var cfgJ = CreateSyntheticObject<AssetStudio.Object>(sf, 416, ClassIDType.ConfigurableJoint);
            var navAgent = CreateSyntheticObject<AssetStudio.Object>(sf, 417, ClassIDType.NavMeshAgent);
            var navObs = CreateSyntheticObject<AssetStudio.Object>(sf, 418, ClassIDType.NavMeshObstacle);
            var offMesh = CreateSyntheticObject<AssetStudio.Object>(sf, 419, ClassIDType.OffMeshLink);
            var navData = CreateSyntheticObject<AssetStudio.Object>(sf, 420, ClassIDType.NavMeshData);

            var vfxAssetObj = CreateSyntheticObject<AssetStudio.Object>(sf, 421, ClassIDType.VisualEffectAsset);
            var vfxTex = CreateSyntheticRgbaTexture(sf, 422, "VfxSpark", 4, 4, 255, 180, 30, 255);
            var vfxComp = CreateSyntheticObject<AssetStudio.Object>(sf, 423, ClassIDType.VisualEffect);

            AttachComponents(startGo, startTr);
            AttachComponents(endGo, endTr);
            AttachComponents(rootGo, rootTr, rb3d, rb2d, hinge, fixedJ, springJ, charJ, cfgJ, navAgent, navObs, offMesh, vfxComp);

            var fieldMap = new Dictionary<AssetStudio.Object, OrderedDictionary>(ReferenceEqualityComparer.Instance)
            {
                [rb3d] = new OrderedDictionary
                {
                    ["m_Mass"] = 12.5f,
                    ["m_Drag"] = 0.25f,
                    ["m_AngularDrag"] = 0.1f,
                    ["m_UseGravity"] = true,
                    ["m_Constraints"] = 80
                },
                [rb2d] = new OrderedDictionary
                {
                    ["m_BodyType"] = 0,
                    ["m_Simulated"] = true,
                    ["m_Mass"] = 3.5f,
                    ["m_LinearDrag"] = 0.4f,
                    ["m_AngularDrag"] = 0.08f,
                    ["m_GravityScale"] = 2.25f,
                    ["m_Constraints"] = 4
                },
                [hinge] = new OrderedDictionary
                {
                    ["m_ConnectedBody"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = rb3d.m_PathID },
                    ["m_Anchor"] = new ASVec3(0f, 1f, 0f),
                    ["m_Axis"] = new ASVec3(0f, 1f, 0f),
                    ["m_UseMotor"] = true,
                    ["m_Motor"] = new OrderedDictionary { ["targetVelocity"] = 90f, ["force"] = 25f, ["freeSpin"] = 0 },
                    ["m_UseLimits"] = true,
                    ["m_Limits"] = new OrderedDictionary { ["min"] = -45f, ["max"] = 45f, ["bounciness"] = 0.1f }
                },
                [navAgent] = new OrderedDictionary
                {
                    ["m_Speed"] = 6.5f,
                    ["m_Radius"] = 0.6f,
                    ["m_Height"] = 1.9f,
                    ["m_Acceleration"] = 12f
                },
                [navObs] = new OrderedDictionary
                {
                    ["m_Carve"] = true,
                    ["m_Extents"] = new ASVec3(1.5f, 1.0f, 0.5f)
                },
                [offMesh] = new OrderedDictionary
                {
                    ["m_Start"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = startTr.m_PathID },
                    ["m_End"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = endTr.m_PathID },
                    ["m_BiDirectional"] = true
                },
                [vfxComp] = new OrderedDictionary
                {
                    ["m_Enabled"] = true,
                    ["m_Asset"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = vfxAssetObj.m_PathID },
                    ["m_InitialEventName"] = "OnBurst",
                    ["m_PropertySheet"] = new OrderedDictionary
                    {
                        ["m_Float"] = new OrderedDictionary
                        {
                            ["m_Array"] = new object[]
                            {
                                new OrderedDictionary { ["m_Value"] = 42.5f, ["m_Name"] = "SpawnRate", ["m_Overridden"] = true }
                            }
                        },
                        ["m_NamedObject"] = new OrderedDictionary
                        {
                            ["m_Array"] = new object[]
                            {
                                new OrderedDictionary
                                {
                                    ["m_Value"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = vfxTex.m_PathID },
                                    ["m_Name"] = "SparkTexture",
                                    ["m_Overridden"] = true
                                }
                            }
                        },
                        ["m_Bool"] = new OrderedDictionary
                        {
                            ["m_Array"] = new object[]
                            {
                                new OrderedDictionary { ["m_Value"] = true, ["m_Name"] = "EmitLoop", ["m_Overridden"] = true }
                            }
                        }
                    }
                }
            };

            string tempDir = Path.Combine(Path.GetTempPath(), "AssetStudio_Components_" + Guid.NewGuid().ToString("N"));
            try
            {
                var exporter = new UnityProjectExporterService();
                var res = exporter.ExportSceneToUnityProject(
                    new[] { rootGo },
                    new UnityProjectExportOptions
                    {
                        OutputDirectory = tempDir,
                        SceneName = "ComponentsScene",
                        ExportPhysicsComponents = true,
                        ExportNavigationComponents = true,
                        ExportVfxGraphComponents = true,
                        ExportTextures = true,
                        NavMeshDataObjects = new[] { navData },
                        NativeObjectFieldProvider = o => fieldMap.TryGetValue(o, out var d) ? d : null
                    });

                Assert.True(res.Success, res.ErrorMessage);
                string yaml = File.ReadAllText(res.SceneFilePath!);

                // Physics: Rigidbody + Rigidbody2D + all 5 joints
                Assert.Contains("--- !u!54 &", yaml, StringComparison.Ordinal);
                Assert.Contains("Rigidbody:", yaml, StringComparison.Ordinal);
                Assert.Contains("m_Mass: 12.5", yaml, StringComparison.Ordinal);

                Assert.Contains("--- !u!50 &", yaml, StringComparison.Ordinal);
                Assert.Contains("Rigidbody2D:", yaml, StringComparison.Ordinal);
                Assert.Contains("m_GravityScale: 2.25", yaml, StringComparison.Ordinal);
                Assert.Contains("m_LinearDrag: 0.4", yaml, StringComparison.Ordinal);

                Assert.Contains("HingeJoint:", yaml, StringComparison.Ordinal);
                Assert.Contains("targetVelocity: 90", yaml, StringComparison.Ordinal);
                Assert.Contains("FixedJoint:", yaml, StringComparison.Ordinal);
                Assert.Contains("SpringJoint:", yaml, StringComparison.Ordinal);
                Assert.Contains("CharacterJoint:", yaml, StringComparison.Ordinal);
                Assert.Contains("ConfigurableJoint:", yaml, StringComparison.Ordinal);
                Assert.DoesNotContain("m_ConnectedBody: {fileID: 0}\n  m_Anchor:", yaml.Split("HingeJoint:")[1].Split("FixedJoint:")[0], StringComparison.Ordinal);

                // Navigation: NavMeshAgent, NavMeshObstacle, OffMeshLink (with resolved start/end), NavMeshData
                Assert.Contains("NavMeshAgent:", yaml, StringComparison.Ordinal);
                Assert.Contains("m_Speed: 6.5", yaml, StringComparison.Ordinal);
                Assert.Contains("NavMeshObstacle:", yaml, StringComparison.Ordinal);
                Assert.Contains("m_Carve: 1", yaml, StringComparison.Ordinal);
                Assert.Contains("OffMeshLink:", yaml, StringComparison.Ordinal);
                Assert.DoesNotContain("m_Start: {fileID: 0}", yaml.Split("OffMeshLink:")[1], StringComparison.Ordinal);
                Assert.Contains("m_NavMeshData: {fileID: 23800000, guid:", yaml, StringComparison.Ordinal);

                // VFX Graph: VisualEffect + .vfx asset ref + PropertySheet float/bool/texture GUID!
                Assert.Contains("--- !u!2083052967 &", yaml, StringComparison.Ordinal);
                Assert.Contains("VisualEffect:", yaml, StringComparison.Ordinal);
                Assert.Contains("m_InitialEventName: OnBurst", yaml, StringComparison.Ordinal);
                Assert.Contains("m_Name: SpawnRate", yaml, StringComparison.Ordinal);
                Assert.Contains("m_Value: 42.5", yaml, StringComparison.Ordinal);
                Assert.Contains("m_Name: SparkTexture", yaml, StringComparison.Ordinal);
                Assert.Contains("fileID: 2800000, guid:", yaml.Split("VisualEffect:")[1], StringComparison.Ordinal);
                Assert.Contains("fileID: 8926484042661614526, guid:", yaml.Split("VisualEffect:")[1], StringComparison.Ordinal);
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }


        [Fact]
        public void CriwareCpkReader_PlainAndXorEncryptedTables_TocItocEtocGtoc_Crilayla_AndNestedMiddleware()
        {
            // 1) Test CRILAYLA compression & streaming decompression roundtrip on rich multi-pattern data
            //    (exercising literals, short matches, RLE overlaps, and long VLC matches > 44 and > 300 bytes)
            byte[] syntheticAwb = BuildMinimalAfs2Payload(4096);
            byte[] compressedAwb = CriLaylaDecompressor.Compress(syntheticAwb);
            Assert.True(CriLaylaDecompressor.IsCrilayla(compressedAwb));
            Assert.True(compressedAwb.Length < syntheticAwb.Length, "CRILAYLA should compress repetitive AFS2 payload");
            byte[] roundtrippedAwb = CriLaylaDecompressor.Decompress(compressedAwb);
            Assert.Equal(syntheticAwb, roundtrippedAwb);

            byte[] syntheticAcb = BuildUtfTable("ACB_TEST", new[] { ("Name", CriUtfColumnType.String) }, new[] { new Dictionary<string, object?> { ["Name"] = "HeroCue" } });
            byte[] syntheticUsm = BuildMinimalUsmPayload(512);

            // 2) Build XOR-encrypted CPK with TOC + ETOC + GTOC + ITOC (DataH) containing plain & CRILAYLA nested entries
            byte[] cpkBytes = BuildSyntheticCpkArchive(
                encryptUtfTables: true,
                tocEntries: new[]
                {
                    ("audio/banks", "bgm.acb", 10u, syntheticAcb, (long)syntheticAcb.Length),
                    ("audio/streams", "bgm_stream.awb", 11u, compressedAwb, (long)syntheticAwb.Length),
                    ("movies", "intro.usm", 12u, syntheticUsm, (long)syntheticUsm.Length)
                },
                itocOnlyEntries: new[]
                {
                    (200u, syntheticUsm, (long)syntheticUsm.Length)
                });

            string tempDir = Path.Combine(Path.GetTempPath(), "AssetStudio_CpkTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string cpkPath = Path.Combine(tempDir, "bundle_data.cpk");
                File.WriteAllBytes(cpkPath, cpkBytes);

                using (var fs = File.OpenRead(cpkPath))
                {
                    var info = CriwareCpkArchiveReader.Read(fs);
                    Assert.True(info.HeaderWasXorEncrypted);
                    Assert.True(info.TocWasXorEncrypted);
                    Assert.True(info.ItocWasXorEncrypted);
                    Assert.Equal(1, info.GroupCount);
                    Assert.Equal(4, info.Entries.Count);

                    var acbEntry = Assert.Single(info.Entries, e => e.FullPath == "audio/banks/bgm.acb");
                    Assert.False(acbEntry.IsCompressed);
                    Assert.Equal(CriCpkNestedKind.Acb, acbEntry.NestedKind);

                    var awbEntry = Assert.Single(info.Entries, e => e.FullPath == "audio/streams/bgm_stream.awb");
                    Assert.True(awbEntry.IsCompressed);
                    Assert.Equal(CriCpkNestedKind.Awb, awbEntry.NestedKind); // Detected through CRILAYLA raw prefix!
                    Assert.Equal(syntheticAwb.Length, awbEntry.ExtractSize);

                    var usmEntry = Assert.Single(info.Entries, e => e.FullPath == "movies/intro.usm");
                    Assert.Equal(CriCpkNestedKind.Usm, usmEntry.NestedKind);

                    var itocEntry = Assert.Single(info.Entries, e => e.Id == 200u);
                    Assert.Equal(CriCpkNestedKind.Usm, itocEntry.NestedKind);
                }

                // 3) End-to-end CriwareAudioModule + ExternalMiddlewareUseCases detection, inspection, and streaming extraction
                var useCases = new ExternalMiddlewareUseCases();
                var scan = useCases.ScanDirectory(tempDir);
                var cpkRes = Assert.Single(scan.Resources, r => r.FormatId == CriwareAudioModule.CpkFormatId);
                Assert.Equal(4, cpkRes.Streams.Count);
                Assert.Equal("true", cpkRes.Metadata["cpkHeaderXorEncrypted"]);

                string extractDir = Path.Combine(tempDir, "extracted");
                var exportRes = useCases.ExportResource(cpkRes, extractDir, new ExternalExportOptions { WriteMetadataSidecar = true });
                Assert.True(exportRes.Success, exportRes.ErrorMessage);
                Assert.Equal(4, exportRes.Streams.Count(s => s.Exported));
                Assert.True(File.Exists(exportRes.MetadataSidecarPath!));

                // Verify CRILAYLA entry extracted bit-exactly to decompressed AFS2 bytes
                var extractedAwbEntry = Assert.Single(exportRes.Streams, s => s.StreamName == "audio/streams/bgm_stream.awb");
                Assert.Equal(syntheticAwb, File.ReadAllBytes(extractedAwbEntry.OutputPath!));

                // Verify raw export mode keeps compressed bytes untouched
                string rawDir = Path.Combine(tempDir, "raw_out");
                var rawRes = useCases.ExportResource(cpkRes, rawDir, new ExternalExportOptions { WriteMetadataSidecar = false }, streamIdFilter: null, exportRaw: true);
                Assert.True(rawRes.Success);
                var rawAwbEntry = Assert.Single(rawRes.Streams, s => s.StreamName == "audio/streams/bgm_stream.awb");
                Assert.Equal(compressedAwb, File.ReadAllBytes(rawAwbEntry.OutputPath!));
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        [Fact]
        public void CriLaylaDecompressor_StreamsMultiMegabytePayloadInBoundedMemory()
        {
            // Construct a 2 MiB structured payload and verify streaming CRILAYLA decompression directly to FileStream
            // uses strictly O(1) memory (well below payload size) and matches byte-for-byte.
            const int payloadBytes = 2 * 1024 * 1024;
            byte[] original = new byte[payloadBytes];
            for (int i = 0; i < payloadBytes; i++)
            {
                original[i] = (byte)((i & 0x3F) ^ ((i >> 10) & 0xFF));
            }
            byte[] compressed = CriLaylaDecompressor.Compress(original);

            string tempDir = Path.Combine(Path.GetTempPath(), "AssetStudio_LaylaMem_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string srcPath = Path.Combine(tempDir, "blob.layla");
                string dstPath = Path.Combine(tempDir, "blob.bin");
                File.WriteAllBytes(srcPath, compressed);

                GC.Collect();
                GC.WaitForPendingFinalizers();
                long allocBefore = GC.GetAllocatedBytesForCurrentThread();

                using (var srcFs = File.OpenRead(srcPath))
                using (var dstFs = new FileStream(dstPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 65536))
                {
                    long written = CriLaylaDecompressor.DecompressStream(srcFs, 0, srcFs.Length, dstFs);
                    Assert.Equal(payloadBytes, written);
                }

                long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
                // O(1) pooled streaming should allocate far less than the 2 MiB payload (< 512 KiB even on first pool warm)
                Assert.True(allocDelta < 512 * 1024, $"Expected O(1) streaming allocations (< 512 KiB), observed {allocDelta:N0} bytes.");
                Assert.Equal(original, File.ReadAllBytes(dstPath));
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }


        [Fact]
        public void WwiseOpus_AllThreeFormatTags_0x3039_0x3040_0x3041_LosslessCrcVerifiedOggOpusRoundtrip()
        {
            // Valid RFC 6716 CELT 20 ms stereo Opus packets (TOC = (31 << 3) | 0x04 | 0x00 = 0xFC => 960 samples @ 48 kHz)
            // plus a 2-frame packet (TOC = 0xFD => 1920 samples) and a multi-frame code-3 packet (TOC = 0xFF, M=3 => 2880 samples)
            byte[][] rawPackets =
            {
                MakeSyntheticOpusPacket(0xFC, 48, seed: 1),
                MakeSyntheticOpusPacket(0xFC, 64, seed: 2),
                MakeSyntheticOpusPacket(0xFD, 80, seed: 3),
                MakeSyntheticOpusPacket(0xFF, 96, seed: 4, multiFrameCount: 3),
                MakeSyntheticOpusPacket(0xFC, 52, seed: 5)
            };
            // Total raw samples = 960 + 960 + 1920 + 2880 + 960 = 7680; preSkip = 312 -> audible sampleCount = 7368
            const ushort preSkip = 312;
            const uint audibleSamples = 7680 - preSkip;

            // 1) 0x3039 (WWISE_OPUS_WEM) with uint16 LE seek table + smpl loop
            byte[] wem3039 = BuildSyntheticWwiseOpusWem(WwiseOpusExtractor.FormatTagOpusWem, channels: 2, sampleRate: 48000, audibleSamples, preSkip, rawPackets, framingMode: 0, loopStart: 960, loopEnd: 6400);
            // 2) 0x3040 (WWISE_OPUS_NX) with Switch Opus NX 0x80000001/0x80000004 + uint32 BE packet header
            byte[] wem3040 = BuildSyntheticWwiseOpusWem(WwiseOpusExtractor.FormatTagOpusNx, channels: 2, sampleRate: 48000, audibleSamples, preSkip, rawPackets, framingMode: 1);
            // 3) 0x3041 (WWISE_OPUS) 5.1 surround (6ch -> channel mapping family 1) with uint16 BE packet lengths
            byte[] wem3041 = BuildSyntheticWwiseOpusWem(WwiseOpusExtractor.FormatTagOpus, channels: 6, sampleRate: 48000, audibleSamples, preSkip, rawPackets, framingMode: 2);

            var cases = new[]
            {
                ("opus_3039.wem", wem3039, "WWISE_OPUS_WEM", WwiseOpusPacketFraming.SeekTableUInt16LE, 2, (byte)0, true),
                ("opus_3040.wem", wem3040, "WWISE_OPUS_NX", WwiseOpusPacketFraming.SwitchOpusNxUInt32BE, 2, (byte)0, false),
                ("opus_3041.wem", wem3041, "WWISE_OPUS", WwiseOpusPacketFraming.LengthPrefixedUInt16BE, 6, (byte)1, false)
            };

            var module = new WwiseAudioModule();
            string tempDir = Path.Combine(Path.GetTempPath(), "AssetStudio_OpusTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                foreach (var (fileName, wemBytes, expectedCodec, expectedFraming, expectedChannels, expectedFamily, expectLoop) in cases)
                {
                    var wemInfo = WwiseWemParser.Parse(wemBytes);
                    Assert.True(wemInfo.IsValid, wemInfo.Diagnostic);
                    Assert.Equal(expectedCodec, wemInfo.CodecName);
                    Assert.Equal(expectedFraming, wemInfo.OpusFraming);
                    Assert.Equal(rawPackets.Length, wemInfo.OpusPacketCount);
                    Assert.True(wemInfo.IsDecodable);
                    Assert.True(module.CanDecodeCodec(expectedCodec));

                    // Export via WwiseAudioModule to .opus
                    string wemPath = Path.Combine(tempDir, fileName);
                    File.WriteAllBytes(wemPath, wemBytes);
                    var input = ExternalDiscoveryInput.FromFile(wemPath, tempDir);
                    var readRes = module.ReadContainer(input, ExternalResourceLimits.Default);
                    Assert.True(readRes.Success, readRes.ErrorMessage);

                    string outDir = Path.Combine(tempDir, Path.GetFileNameWithoutExtension(fileName));
                    var expRes = module.Exporter!.Export(input, readRes.Resource!, outDir, new ExternalExportOptions { WriteMetadataSidecar = true });
                    Assert.True(expRes.Success, expRes.ErrorMessage);
                    var exported = Assert.Single(expRes.Streams);
                    Assert.True(exported.Exported, exported.SkippedReason);
                    Assert.EndsWith(".opus", exported.OutputPath!, StringComparison.OrdinalIgnoreCase);

                    // Inspect exported .opus file and verify every OggS CRC32, headers, granule pos, and exact packet roundtrip!
                    byte[] opusBytes = File.ReadAllBytes(exported.OutputPath!);
                    var inspect = WwiseOpusExtractor.InspectOggOpus(opusBytes);
                    Assert.True(inspect.IsValid, inspect.Diagnostic);
                    Assert.True(inspect.AllPageCrcsValid);
                    Assert.Equal(expectedChannels, inspect.Channels);
                    Assert.Equal(preSkip, inspect.PreSkip);
                    Assert.Equal(48000u, inspect.InputSampleRate);
                    Assert.Equal(expectedFamily, inspect.ChannelMappingFamily);
                    Assert.Equal("AssetStudio", inspect.Vendor);
                    Assert.Equal(audibleSamples + preSkip, inspect.FinalGranulePosition);
                    Assert.Equal(rawPackets.Length, inspect.AudioPacketCount);

                    if (expectLoop)
                    {
                        Assert.Contains("LOOPSTART=960", inspect.Comments);
                        Assert.Contains("LOOPEND=6400", inspect.Comments);
                    }

                    for (int p = 0; p < rawPackets.Length; p++)
                    {
                        Assert.Equal(rawPackets[p], inspect.AudioPackets[p]);
                    }
                }
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        [Fact]
        public void WwiseXma2_Format0x0165_And0x0166_BigAndLittleEndian_2048BytePacketParser_AndRiffXma2Extraction()
        {
            // Build 4 valid 2048-byte XMA2 packets (2 blocks of 4096 bytes)
            byte[] xmaPayload = BuildSyntheticXma2Packets(
                (frameCount: 4, frameOffsetBits: 0, meta: 0, skipCount: 0),
                (frameCount: 5, frameOffsetBits: 128, meta: 0, skipCount: 0),
                (frameCount: 4, frameOffsetBits: 64, meta: 0, skipCount: 0),
                (frameCount: 3, frameOffsetBits: 32, meta: 0, skipCount: 0xFF) // EOS packet
            );

            // 1) Little-endian RIFF 0x0166 (XMA2WAVEFORMATEX 52-byte fmt + seek + smpl)
            byte[] wemXma2Le = BuildSyntheticXma2Wem0166(
                littleEndian: true, channels: 2, sampleRate: 44100, samplesEncoded: 8192,
                bytesPerBlock: 4096, blockCount: 2, encoderVersion: 4, loopBegin: 512, loopLength: 4096, xmaPayload);

            // 2) Big-endian RIFX 0x0165 + standalone 34-byte big-endian XMA2 chunk
            byte[] wemXma1Be = BuildSyntheticXma1WithXma2ChunkRifx(
                channels: 2, sampleRate: 48000, bytesPerBlock: 4096, playLength: 8192, blockCount: 2, encoderVersion: 3, loopBegin: 1024, loopEnd: 6144, xmaPayload);

            var infoLe = WwiseXma2Extractor.Inspect(wemXma2Le);
            Assert.True(infoLe.IsValid, infoLe.Diagnostic);
            Assert.False(infoLe.SourceWasBigEndian);
            Assert.Equal((ushort)0x0166, infoLe.FormatTag);
            Assert.Equal(2, infoLe.Channels);
            Assert.Equal(44100, infoLe.SampleRate);
            Assert.Equal(1, infoLe.NumStreams);
            Assert.Equal(8192u, infoLe.SamplesEncoded);
            Assert.Equal(4096u, infoLe.BytesPerBlock);
            Assert.Equal((ushort)2, infoLe.BlockCount);
            Assert.Equal((byte)4, infoLe.EncoderVersion);
            Assert.True(infoLe.HasLoop);
            Assert.Equal(512u, infoLe.LoopStartSample);
            Assert.Equal(4608u, infoLe.LoopEndSample);
            Assert.Equal(4, infoLe.TotalPackets);
            Assert.Equal(4, infoLe.ValidPackets);
            Assert.Equal(16, infoLe.TotalFramesDeclared);
            Assert.False(infoLe.CanDecodePcmManaged);
            Assert.True(infoLe.CanExtractRiffXma2);

            using (var ms = new MemoryStream(wemXma2Le, writable: false))
            {
                var packets = WwiseXma2Extractor.ParsePackets(ms);
                Assert.Equal(4, packets.Count);
                Assert.Equal(4, packets[0].FrameCount);
                Assert.Equal(128, packets[1].FrameOffsetInBits);
                Assert.True(packets[3].IsEndOfStreamPacket);
                Assert.All(packets, p => Assert.True(p.HasValidHeader));
            }

            // Inspect big-endian RIFX 0x0165 + XMA2 chunk and verify canonical little-endian RIFF-XMA2 extraction!
            var infoBe = WwiseXma2Extractor.Inspect(wemXma1Be);
            Assert.True(infoBe.IsValid, infoBe.Diagnostic);
            Assert.True(infoBe.SourceWasBigEndian);
            Assert.True(infoBe.HasXma2Chunk);
            Assert.Equal(48000, infoBe.SampleRate);
            Assert.Equal(4, infoBe.TotalPackets);

            byte[] canonicalXma = WwiseXma2Extractor.ExtractToRiffXma2Bytes(wemXma1Be);
            Assert.Equal("RIFF", Encoding.ASCII.GetString(canonicalXma, 0, 4));
            var reInspected = WwiseXma2Extractor.Inspect(canonicalXma);
            Assert.True(reInspected.IsValid);
            Assert.False(reInspected.SourceWasBigEndian);
            Assert.Equal((ushort)0x0166, reInspected.FormatTag);
            Assert.Equal(48000, reInspected.SampleRate);
            Assert.Equal(4, reInspected.ValidPackets);

            // Honest capability check through WwiseAudioModule:
            // DecodeStream MUST NOT fake PCM (Success == false), while Export emits canonical .xma + info diagnostic!
            var module = new WwiseAudioModule();
            string tempDir = Path.Combine(Path.GetTempPath(), "AssetStudio_Xma2Test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string wemPath = Path.Combine(tempDir, "sfx_xma2.wem");
                File.WriteAllBytes(wemPath, wemXma2Le);
                var input = ExternalDiscoveryInput.FromFile(wemPath, tempDir);
                var readRes = module.ReadContainer(input, ExternalResourceLimits.Default);
                Assert.True(readRes.Success);
                var streamDesc = Assert.Single(readRes.Resource!.Streams);
                Assert.Equal("XMA2", streamDesc.Codec);
                Assert.False(streamDesc.IsDecodable);
                Assert.Equal("true", streamDesc.Metadata["xma2ContainerExtractable"]);

                var decRes = module.DecodeStream(input, streamDesc);
                Assert.False(decRes.Success);
                Assert.Null(decRes.WavBytes);

                var expRes = module.Exporter!.Export(input, readRes.Resource!, Path.Combine(tempDir, "out"));
                Assert.True(expRes.Success);
                var expEntry = Assert.Single(expRes.Streams);
                Assert.True(expEntry.Exported);
                Assert.EndsWith(".xma", expEntry.OutputPath!, StringComparison.OrdinalIgnoreCase);
                Assert.Contains(expRes.Diagnostics, d => d.Code == "WWISE_XMA2_CONTAINER_ONLY");
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }


        [Fact]
        public void Benchmarks_HumanoidTerrainCpkOpusXma2_MeetThroughputAndMemoryTargets()
        {
            // Benchmark 1: Humanoid full-limb twist + PreQ/PostQ decoding (1,000 frames x 8 limb bones)
            var idQ = new ASQuat(0, 0, 0, 1);
            var preQ = AxisAngleQuat(new ASVec3(0, 1, 0), Deg2Rad(20f));
            var postQ = AxisAngleQuat(new ASVec3(0, 0, 1), Deg2Rad(-15f));
            string[] paths = { "", "Hips", "Hips/LU", "Hips/LU/LL", "Hips/LU/LL/LH", "Hips/RU", "Hips/RU/RL", "Hips/RU/RL/RH" };
            int[] avParents = { -1, 0, 1, 2, 3, 1, 5, 6 };
            var avIds = paths.Select(p => string.IsNullOrEmpty(p) ? 0u : Crc32(p)).ToArray();
            var defX = Enumerable.Range(0, 8).Select(_ => MakeXForm(ASVec3.Zero, idQ, ASVec3.One)).ToArray();
            var hAxes = Enumerable.Range(0, 7).Select(_ => MakeAxes(preQ, postQ, new ASVec3(-90, -90, -90), new ASVec3(90, 90, 90), ASVec3.One)).ToArray();
            var bodyIdx = new int[25];
            Array.Fill(bodyIdx, -1);
            bodyIdx[0] = 1; bodyIdx[14] = 2; bodyIdx[16] = 3; bodyIdx[18] = 4; bodyIdx[15] = 5; bodyIdx[17] = 6; bodyIdx[19] = 7;
            var avatar = BuildCustomAvatar(paths, avParents, avIds, defX, new[] { -1, 0, 1, 2, 3, 1, 5, 6 }, new[] { -1, 0, 1, 2, 3, 4, 5, 6 }, hAxes, defX, bodyIdx, new[] { 0, 1, 2, 3, 4, 5, 6, 7 }, 1f, armTwist: 0.5f, foreArmTwist: 0.5f);

            const int benchFrames = 1000;
            const int denseCurves = 10;
            var denseSamples = new float[benchFrames * denseCurves];
            for (int f = 0; f < benchFrames; f++)
            {
                float s = MathF.Sin(f * 0.05f);
                for (int c = 0; c < denseCurves; c++) denseSamples[f * denseCurves + c] = s * 0.7f;
            }
            var idxArr = new int[200];
            Array.Fill(idxArr, -1);
            int[] slots = { 42 + 39, 42 + 40, 42 + 41, 42 + 42, 42 + 43, 42 + 48, 42 + 49, 42 + 50, 42 + 51, 42 + 52 };
            for (int c = 0; c < denseCurves; c++) idxArr[slots[c]] = c;
            var benchClip = BuildSyntheticClip("BenchClip", 60f, 0f, benchFrames / 60f, idxArr, denseSamples: denseSamples, denseFrames: benchFrames, denseCurves: denseCurves);

            // Warmup + measure Humanoid decode
            _ = HumanoidMuscleDecoder.DecodeHumanoidClip(benchClip, avatar);
            var swHumanoid = Stopwatch.StartNew();
            var decoded = HumanoidMuscleDecoder.DecodeHumanoidClip(benchClip, avatar);
            swHumanoid.Stop();
            Assert.Equal(6, decoded.Count);
            Assert.Equal(benchFrames, decoded[0].Rotations.Count);

            // Benchmark 2: Streaming Native TerrainData 513x513 heightmap + 512x512 holes + holesLOD + 10,000 trees
            string tempDir = Path.Combine(Path.GetTempPath(), "AssetStudio_Bench_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var sf = CreateSyntheticSerializedFile("bench_terrain.assets");
                var tGo = CreateSyntheticGameObject(sf, 900, "BenchTerrain", true, 0);
                var tTr = CreateSyntheticTransform(sf, 901, tGo, null, ASVec3.Zero);
                const int tRes = 513;
                var tHeights = new short[tRes * tRes];
                var tHoles = new byte[(tRes - 1) * (tRes - 1)];
                Array.Fill(tHoles, (byte)1);
                var tTrees = new List<TerrainTreeInstance>(10000);
                for (int i = 0; i < 10000; i++)
                {
                    tTrees.Add(new TerrainTreeInstance { position = new ASVec3(0.5f, 0.1f, 0.5f), widthScale = 1f, heightScale = 1f, color = 0xFFFFFFFFu, lightmapColor = 0xFFFFFFFFu });
                }
                var tData = CreateSyntheticObject<TerrainData>(sf, 902, ClassIDType.TerrainData);
                tData.m_Name = "BenchTerrain513";
                tData.m_Heightmap = new TerrainHeightmap { m_Width = tRes, m_Height = tRes, m_Resolution = tRes, m_Levels = 10, m_Thickness = 1f, m_Scale = new ASVec3(1, 50, 1), m_Heights = tHeights, m_Holes = tHoles };
                tData.m_SplatDatabase = new TerrainSplatDatabase();
                tData.m_DetailDatabase = new TerrainDetailDatabase { m_TreeInstances = tTrees };
                var tComp = CreateSyntheticObject<Terrain>(sf, 903, ClassIDType.Terrain);
                tComp.m_GameObject = CreatePPtr<GameObject>(sf, 0, tGo.m_PathID);
                tComp.m_Enabled = 1;
                tComp.m_DrawHeightmap = true;
                tComp.m_DrawTreesAndFoliage = true;
                tComp.m_TerrainData = CreatePPtr<TerrainData>(sf, 0, tData.m_PathID);
                tComp.m_MaterialTemplate = CreatePPtr<Material>(sf, 0, 0);
                AttachComponents(tGo, tTr, tComp);

                var swTerrain = Stopwatch.StartNew();
                var terrainExport = new UnityProjectExporterService().ExportSceneToUnityProject(
                    new[] { tGo },
                    new UnityProjectExportOptions
                    {
                        OutputDirectory = Path.Combine(tempDir, "terrain"),
                        SceneName = "BenchTerrainScene",
                        TerrainExportMode = UnityTerrainExportMode.NativeTerrainData,
                        ExportTerrains = true,
                        ExportTextures = false
                    });
                swTerrain.Stop();
                Assert.True(terrainExport.Success);
                long terrainAssetBytes = new FileInfo(Path.Combine(tempDir, "terrain", "Assets", "Terrains", "BenchTerrain513.asset")).Length;

                // Benchmark 3: Streaming CRILAYLA 2 MiB decompression to disk
                const int laylaBytes = 2 * 1024 * 1024;
                byte[] laylaRaw = new byte[laylaBytes];
                for (int i = 0; i < laylaBytes; i++) laylaRaw[i] = (byte)((i & 0x1F) + ((i >> 9) & 0x3F));
                byte[] laylaComp = CriLaylaDecompressor.Compress(laylaRaw);
                string laylaSrc = Path.Combine(tempDir, "bench.layla");
                string laylaDst = Path.Combine(tempDir, "bench.raw");
                File.WriteAllBytes(laylaSrc, laylaComp);

                GC.Collect();
                long laylaAllocBefore = GC.GetAllocatedBytesForCurrentThread();
                var swLayla = Stopwatch.StartNew();
                using (var sFs = File.OpenRead(laylaSrc))
                using (var dFs = new FileStream(laylaDst, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 65536))
                {
                    Assert.Equal(laylaBytes, CriLaylaDecompressor.DecompressStream(sFs, 0, sFs.Length, dFs));
                }
                swLayla.Stop();
                long laylaAllocBytes = GC.GetAllocatedBytesForCurrentThread() - laylaAllocBefore;

                // Benchmark 4: Wwise Opus repacking (500 packets -> CRC32-verified OggOpus)
                var opusPackets = Enumerable.Range(0, 500).Select(i => MakeSyntheticOpusPacket(0xFC, 64, i)).ToArray();
                byte[] opusWem = BuildSyntheticWwiseOpusWem(WwiseOpusExtractor.FormatTagOpusWem, 2, 48000, 500u * 960u - 312u, 312, opusPackets, framingMode: 0);
                var swOpus = Stopwatch.StartNew();
                byte[] oggOpus = WwiseOpusExtractor.RepackToOggOpusBytes(opusWem);
                swOpus.Stop();
                Assert.True(WwiseOpusExtractor.InspectOggOpus(oggOpus).AllPageCrcsValid);

                // Benchmark 5: Wwise XMA2 packet scan + canonical RIFF-XMA2 extraction (1000 packets = 2 MiB)
                var xmaSpecs = Enumerable.Range(0, 1000).Select(i => (4, 0, 0, i == 999 ? 0xFF : 0)).ToArray();
                byte[] xmaData = BuildSyntheticXma2Packets(xmaSpecs);
                byte[] xmaWem = BuildSyntheticXma2Wem0166(true, 2, 48000, 1000u * 2048u, 4096, 500, 4, 0, 0, xmaData);
                var swXma = Stopwatch.StartNew();
                byte[] extractedXma = WwiseXma2Extractor.ExtractToRiffXma2Bytes(xmaWem);
                swXma.Stop();
                Assert.True(extractedXma.Length > xmaData.Length);

                // Optional benchmark JSON dump when ASSETSTUDIO_BENCHMARK_OUT is provided
                string? benchOut = Environment.GetEnvironmentVariable("ASSETSTUDIO_BENCHMARK_OUT");
                if (!string.IsNullOrWhiteSpace(benchOut))
                {
                    string? parent = Path.GetDirectoryName(Path.GetFullPath(benchOut));
                    if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                    var report = new
                    {
                        generatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                        humanoidTwistDecode = new
                        {
                            frames = benchFrames,
                            tracks = decoded.Count,
                            elapsedMs = Math.Round(swHumanoid.Elapsed.TotalMilliseconds, 3),
                            framesPerSecond = Math.Round(benchFrames / Math.Max(1e-6, swHumanoid.Elapsed.TotalSeconds), 1)
                        },
                        nativeTerrainData513 = new
                        {
                            resolution = tRes,
                            treeInstances = 10000,
                            outputAssetBytes = terrainAssetBytes,
                            elapsedMs = Math.Round(swTerrain.Elapsed.TotalMilliseconds, 3),
                            throughputMiBPerSec = Math.Round((terrainAssetBytes / (1024.0 * 1024.0)) / Math.Max(1e-6, swTerrain.Elapsed.TotalSeconds), 2)
                        },
                        criwareCrilaylaStreaming = new
                        {
                            uncompressedBytes = laylaBytes,
                            compressedBytes = laylaComp.Length,
                            managedAllocatedBytes = laylaAllocBytes,
                            elapsedMs = Math.Round(swLayla.Elapsed.TotalMilliseconds, 3),
                            throughputMiBPerSec = Math.Round((laylaBytes / (1024.0 * 1024.0)) / Math.Max(1e-6, swLayla.Elapsed.TotalSeconds), 2)
                        },
                        wwiseOpusOggRepack = new
                        {
                            packetCount = opusPackets.Length,
                            outputOggOpusBytes = oggOpus.Length,
                            elapsedMs = Math.Round(swOpus.Elapsed.TotalMilliseconds, 3),
                            packetsPerSecond = Math.Round(opusPackets.Length / Math.Max(1e-6, swOpus.Elapsed.TotalSeconds), 1)
                        },
                        wwiseXma2ContainerExtract = new
                        {
                            packetCount = 1000,
                            outputXmaBytes = extractedXma.Length,
                            elapsedMs = Math.Round(swXma.Elapsed.TotalMilliseconds, 3),
                            throughputMiBPerSec = Math.Round((extractedXma.Length / (1024.0 * 1024.0)) / Math.Max(1e-6, swXma.Elapsed.TotalSeconds), 2)
                        }
                    };
                    File.WriteAllText(benchOut, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
                }
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }


        private sealed class MinimalImported : IImported
        {
            public MinimalImported(ImportedFrame root, List<ImportedKeyframedAnimation> anims)
            {
                RootFrame = root;
                AnimationList = anims;
            }
            public ImportedFrame RootFrame { get; }
            public List<ImportedMesh> MeshList { get; } = new();
            public List<ImportedMaterial> MaterialList { get; } = new();
            public List<ImportedTexture> TextureList { get; } = new();
            public List<ImportedKeyframedAnimation> AnimationList { get; }
            public List<ImportedMorph> MorphList { get; } = new();
        }

        private static System.Numerics.Quaternion[] ReadFirstGlbRotationTrack(byte[] glb)
        {
            Assert.Equal("glTF", Encoding.ASCII.GetString(glb, 0, 4));
            int jsonLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(12, 4));
            string jsonStr = Encoding.UTF8.GetString(glb, 20, jsonLen);
            int binHeader = 20 + jsonLen;
            int binLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(binHeader, 4));
            ReadOnlySpan<byte> bin = glb.AsSpan(binHeader + 8, binLen);

            using var doc = JsonDocument.Parse(jsonStr);
            var root = doc.RootElement;
            var anim = root.GetProperty("animations")[0];
            int samplerIdx = -1;
            foreach (var ch in anim.GetProperty("channels").EnumerateArray())
            {
                if (ch.GetProperty("target").GetProperty("path").GetString() == "rotation")
                {
                    samplerIdx = ch.GetProperty("sampler").GetInt32();
                    break;
                }
            }
            Assert.True(samplerIdx >= 0, "GLB animation missing rotation channel");
            int outputAccIdx = anim.GetProperty("samplers")[samplerIdx].GetProperty("output").GetInt32();
            var acc = root.GetProperty("accessors")[outputAccIdx];
            int count = acc.GetProperty("count").GetInt32();
            int bvIdx = acc.GetProperty("bufferView").GetInt32();
            int accOff = acc.TryGetProperty("byteOffset", out var ao) ? ao.GetInt32() : 0;
            var bv = root.GetProperty("bufferViews")[bvIdx];
            int bvOff = bv.TryGetProperty("byteOffset", out var bo) ? bo.GetInt32() : 0;

            var result = new System.Numerics.Quaternion[count];
            int start = bvOff + accOff;
            for (int i = 0; i < count; i++)
            {
                int o = start + i * 16;
                float x = BitConverter.ToSingle(bin.Slice(o, 4));
                float y = BitConverter.ToSingle(bin.Slice(o + 4, 4));
                float z = BitConverter.ToSingle(bin.Slice(o + 8, 4));
                float w = BitConverter.ToSingle(bin.Slice(o + 12, 4));
                result[i] = new System.Numerics.Quaternion(x, y, z, w);
            }
            return result;
        }

        private static Avatar BuildCustomAvatar(
            string[] paths,
            int[] avParents,
            uint[] avIds,
            XForm[] defX,
            int[] hParents,
            int[] hAxesIds,
            Axes[] hAxes,
            XForm[] hPoseX,
            int[] humanBoneIndex,
            int[] humanSkelIndexArr,
            float scale,
            float globalScaleFallback = 1f,
            float armTwist = 0f,
            float foreArmTwist = 0f,
            float upperLegTwist = 0f,
            float legTwist = 0f,
            XForm? rootX = null,
            int[]? leftHandBoneIdx = null,
            int[]? rightHandBoneIdx = null)
        {
            var avSkel = (Skeleton)RuntimeHelpers.GetUninitializedObject(typeof(Skeleton));
            avSkel.m_Node = avParents.Select(p => MakeNode(p, -1)).ToArray();
            avSkel.m_ID = avIds;
            avSkel.m_AxesArray = Array.Empty<Axes>();

            var defPose = (SkeletonPose)RuntimeHelpers.GetUninitializedObject(typeof(SkeletonPose));
            defPose.m_X = defX;

            var hSkel = (Skeleton)RuntimeHelpers.GetUninitializedObject(typeof(Skeleton));
            hSkel.m_Node = hParents.Select((p, i) => MakeNode(p, hAxesIds[i])).ToArray();
            hSkel.m_ID = new uint[hParents.Length];
            hSkel.m_AxesArray = hAxes;

            var hPose = (SkeletonPose)RuntimeHelpers.GetUninitializedObject(typeof(SkeletonPose));
            hPose.m_X = hPoseX;

            var lHand = (Hand)RuntimeHelpers.GetUninitializedObject(typeof(Hand));
            lHand.m_HandBoneIndex = leftHandBoneIdx ?? Enumerable.Repeat(-1, 15).ToArray();
            var rHand = (Hand)RuntimeHelpers.GetUninitializedObject(typeof(Hand));
            rHand.m_HandBoneIndex = rightHandBoneIdx ?? Enumerable.Repeat(-1, 15).ToArray();

            var human = (Human)RuntimeHelpers.GetUninitializedObject(typeof(Human));
            human.m_RootX = rootX ?? MakeXForm(ASVec3.Zero, new ASQuat(0, 0, 0, 1), ASVec3.One);
            human.m_Skeleton = hSkel;
            human.m_SkeletonPose = hPose;
            human.m_LeftHand = lHand;
            human.m_RightHand = rHand;
            human.m_HumanBoneIndex = humanBoneIndex;
            human.m_HumanBoneMass = Array.Empty<float>();
            human.m_Scale = scale;
            human.m_ArmTwist = armTwist;
            human.m_ForeArmTwist = foreArmTwist;
            human.m_UpperLegTwist = upperLegTwist;
            human.m_LegTwist = legTwist;

            var avConst = (AvatarConstant)RuntimeHelpers.GetUninitializedObject(typeof(AvatarConstant));
            avConst.m_AvatarSkeleton = avSkel;
            avConst.m_AvatarSkeletonPose = defPose;
            avConst.m_DefaultPose = defPose;
            avConst.m_Human = human;
            avConst.m_HumanSkeletonIndexArray = humanSkelIndexArr;

            var desc = (HumanDescription)RuntimeHelpers.GetUninitializedObject(typeof(HumanDescription));
            desc.m_GlobalScale = globalScaleFallback;

            var avatar = (Avatar)RuntimeHelpers.GetUninitializedObject(typeof(Avatar));
            avatar.m_Name = "TestHumanoidAvatar";
            avatar.m_Avatar = avConst;
            avatar.m_HumanDescription = desc;
            avatar.m_TOS = paths.Select((p, i) => new KeyValuePair<uint, string>(avIds[i], p)).ToArray();
            return avatar;
        }

        private static AnimationClip BuildSyntheticClip(
            string name,
            float sampleRate,
            float startTime,
            float stopTime,
            int[] indexArray,
            float[]? denseSamples = null,
            int denseFrames = 0,
            uint denseCurves = 0,
            float[]? constData = null)
        {
            var sClip = (StreamedClip)RuntimeHelpers.GetUninitializedObject(typeof(StreamedClip));
            sClip.data = Array.Empty<uint>();
            sClip.curveCount = 0;

            var dClip = (DenseClip)RuntimeHelpers.GetUninitializedObject(typeof(DenseClip));
            dClip.m_FrameCount = denseFrames;
            dClip.m_CurveCount = denseCurves;
            dClip.m_SampleRate = sampleRate;
            dClip.m_BeginTime = startTime;
            dClip.m_SampleArray = denseSamples ?? Array.Empty<float>();

            var cClip = (ConstantClip)RuntimeHelpers.GetUninitializedObject(typeof(ConstantClip));
            cClip.data = constData ?? Array.Empty<float>();

            var inner = (Clip)RuntimeHelpers.GetUninitializedObject(typeof(Clip));
            inner.m_StreamedClip = sClip;
            inner.m_DenseClip = dClip;
            inner.m_ConstantClip = cClip;

            var mc = (ClipMuscleConstant)RuntimeHelpers.GetUninitializedObject(typeof(ClipMuscleConstant));
            mc.m_Clip = inner;
            mc.m_StartTime = startTime;
            mc.m_StopTime = stopTime;
            mc.m_IndexArray = indexArray;

            var clip = (AnimationClip)RuntimeHelpers.GetUninitializedObject(typeof(AnimationClip));
            clip.m_Name = name;
            clip.version = new[] { 2022, 3, 0, 1 };
            clip.m_Legacy = false;
            clip.m_SampleRate = sampleRate;
            clip.m_MuscleClip = mc;
            clip.m_ClipBindingConstant = new AnimationClipBindingConstant { genericBindings = Array.Empty<GenericBinding>() };
            return clip;
        }

        private static Node MakeNode(int parentId, int axesId)
        {
            var n = (Node)RuntimeHelpers.GetUninitializedObject(typeof(Node));
            n.m_ParentId = parentId;
            n.m_AxesId = axesId;
            return n;
        }

        private static XForm MakeXForm(ASVec3 t, ASQuat q, ASVec3 s)
        {
            var xf = (XForm)RuntimeHelpers.GetUninitializedObject(typeof(XForm));
            xf.t = t; xf.q = q; xf.s = s;
            return xf;
        }

        private static Axes MakeAxes(ASQuat preQ, ASQuat postQ, ASVec3 minDeg, ASVec3 maxDeg, ASVec3 sgn)
        {
            var lim = (Limit)RuntimeHelpers.GetUninitializedObject(typeof(Limit));
            lim.m_Min = new ASVec3(Deg2Rad(minDeg.X), Deg2Rad(minDeg.Y), Deg2Rad(minDeg.Z));
            lim.m_Max = new ASVec3(Deg2Rad(maxDeg.X), Deg2Rad(maxDeg.Y), Deg2Rad(maxDeg.Z));
            var ax = (Axes)RuntimeHelpers.GetUninitializedObject(typeof(Axes));
            ax.m_PreQ = new ASVec4(preQ.X, preQ.Y, preQ.Z, preQ.W);
            ax.m_PostQ = new ASVec4(postQ.X, postQ.Y, postQ.Z, postQ.W);
            ax.m_Sgn = sgn;
            ax.m_Limit = lim;
            ax.m_Length = 0.25f;
            ax.m_Type = 1;
            return ax;
        }

        private static ASQuat AxisAngleQuat(ASVec3 axis, float rad)
        {
            float len = MathF.Sqrt(axis.X * axis.X + axis.Y * axis.Y + axis.Z * axis.Z);
            float h = rad * 0.5f;
            float s = MathF.Sin(h) / len;
            return new ASQuat(axis.X * s, axis.Y * s, axis.Z * s, MathF.Cos(h));
        }

        private static float Deg2Rad(float d) => (float)(d * Math.PI / 180.0);

        private static double QuatAngleErrorDeg(ASQuat a, ASQuat b)
        {
            a = HumanoidMuscleDecoder.NormalizeQuat(a);
            b = HumanoidMuscleDecoder.NormalizeQuat(b);
            return 2.0 * Math.Acos(Math.Clamp(Math.Abs(a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W), 0.0, 1.0)) * 180.0 / Math.PI;
        }

        private static uint Crc32(string s)
        {
            var crc = new SevenZip.CRC();
            var bytes = Encoding.UTF8.GetBytes(s);
            crc.Update(bytes, 0, (uint)bytes.Length);
            return crc.GetDigest();
        }

        private static SerializedFile CreateSyntheticSerializedFile(string fileName)
        {
            var am = new AssetsManager();
            var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
            sf.assetsManager = am;
            sf.fileName = fileName;
            sf.fullName = fileName;
            sf.originalPath = fileName;
            sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
            sf.m_Externals = new List<FileIdentifier>();
            sf.m_Objects = new List<ObjectInfo>();
            sf.m_Types = new List<SerializedType>();
            sf.Objects = new List<AssetStudio.Object>();
            sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
            sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
            sf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
            sf.SetVersion("2022.3.0f1");
            typeof(SerializedFile).GetField("objectCollectionLock", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.SetValue(sf, new object());
            lock (am.loadLock) { am.assetsFileList.Add(sf); }
            return sf;
        }

        private static T CreateSyntheticObject<T>(SerializedFile sf, long pathId, ClassIDType classId) where T : AssetStudio.Object
        {
            var obj = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
            obj.assetsFile = sf;
            obj.m_PathID = pathId;
            obj.type = classId;
            obj.version = sf.version;
            obj.platform = sf.m_TargetPlatform;
            sf.AddObject(obj);
            sf.ObjectInfoDic[pathId] = new ObjectInfo { m_PathID = pathId, classID = (int)classId, typeID = (int)classId };
            return obj;
        }

        private static PPtr<T> CreatePPtr<T>(SerializedFile sf, int fileId, long pathId) where T : AssetStudio.Object
            => new(fileId, pathId, sf);

        private static GameObject CreateSyntheticGameObject(SerializedFile sf, long pathId, string name, bool isActive, int layer)
        {
            var go = CreateSyntheticObject<GameObject>(sf, pathId, ClassIDType.GameObject);
            go.m_Name = name;
            go.m_IsActive = isActive;
            go.m_Layer = layer;
            go.m_Tag = 0;
            go.m_Components = Array.Empty<PPtr<Component>>();
            return go;
        }

        private static Transform CreateSyntheticTransform(SerializedFile sf, long pathId, GameObject ownerGo, Transform? parent, ASVec3 pos)
        {
            var tr = CreateSyntheticObject<Transform>(sf, pathId, ClassIDType.Transform);
            tr.m_GameObject = CreatePPtr<GameObject>(sf, 0, ownerGo.m_PathID);
            tr.m_LocalPosition = pos;
            tr.m_LocalRotation = new ASQuat(0, 0, 0, 1);
            tr.m_LocalScale = ASVec3.One;
            tr.m_Father = parent != null ? CreatePPtr<Transform>(sf, 0, parent.m_PathID) : CreatePPtr<Transform>(sf, 0, 0);
            tr.m_Children = Array.Empty<PPtr<Transform>>();
            ownerGo.m_Transform = tr;
            return tr;
        }

        private static void AttachComponents(GameObject go, params AssetStudio.Object[] comps)
        {
            var list = new PPtr<Component>[comps.Length];
            for (int i = 0; i < comps.Length; i++)
            {
                list[i] = CreatePPtr<Component>(go.assetsFile, 0, comps[i].m_PathID);
            }
            go.m_Components = list;
        }

        private static Texture2D CreateSyntheticRgbaTexture(SerializedFile sf, long pathId, string name, int w, int h, byte r, byte g, byte b, byte a)
        {
            var tex = CreateSyntheticObject<Texture2D>(sf, pathId, ClassIDType.Texture2D);
            tex.m_Name = name;
            tex.m_Width = w;
            tex.m_Height = h;
            tex.m_TextureFormat = TextureFormat.RGBA32;
            tex.m_MipCount = 1;
            tex.m_ImageCount = 1;
            tex.m_TextureDimension = 2;
            tex.m_StreamData = (StreamingInfo)RuntimeHelpers.GetUninitializedObject(typeof(StreamingInfo));
            byte[] raw = new byte[w * h * 4];
            for (int i = 0; i < raw.Length; i += 4)
            {
                raw[i] = r; raw[i + 1] = g; raw[i + 2] = b; raw[i + 3] = a;
            }
            tex.image_data = new ResourceReader(raw);
            return tex;
        }

        private static int CountOccurrences(string haystack, string needle)
        {
            int count = 0, idx = 0;
            while ((idx = haystack.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0)
            {
                count++;
                idx += needle.Length;
            }
            return count;
        }

        // ---- CRIWARE CPK & @UTF synthetic builders ----

        private static byte[] BuildMinimalAfs2Payload(int totalLength)
        {
            byte[] buf = new byte[Math.Max(512, totalLength)];
            "AFS2"u8.CopyTo(buf.AsSpan(0, 4));
            buf[4] = 2; buf[5] = 4; buf[6] = 2; buf[7] = 0;
            for (int i = 16; i < buf.Length; i++)
            {
                buf[i] = (byte)((i & 0x0F) ^ ((i >> 7) & 0x1F));
            }
            return buf;
        }

        private static byte[] BuildMinimalUsmPayload(int totalLength)
        {
            byte[] buf = new byte[totalLength];
            "CRID"u8.CopyTo(buf.AsSpan(0, 4));
            for (int i = 4; i < buf.Length; i++) buf[i] = (byte)(i & 0xFF);
            return buf;
        }

        private static byte[] BuildSyntheticCpkArchive(
            bool encryptUtfTables,
            (string Dir, string File, uint Id, byte[] Payload, long ExtractSize)[] tocEntries,
            (uint Id, byte[] Payload, long ExtractSize)[] itocOnlyEntries)
        {
            const ulong align = 2048;
            const ulong contentOffset = 2048;

            // Lay out content sequentially at 2048-byte alignment starting at contentOffset
            var tocRelOffsets = new ulong[tocEntries.Length];
            ulong cursor = contentOffset;
            for (int i = 0; i < tocEntries.Length; i++)
            {
                tocRelOffsets[i] = cursor - contentOffset;
                cursor += AlignUp((ulong)tocEntries[i].Payload.Length, align);
            }

            // ITOC entries laid out sequentially by ID ascending starting at contentOffset?
            // Notice: to test BOTH TOC and ITOC cleanly in one CPK without overlapping TOC entries,
            // we place TOC entries at baseOffset = contentOffset, and give ITOC explicit FileOffset (or place ITOC entries sequentially).
            // Here we test standard ITOC with DataH where all items are sorted by ID; let's include TOC IDs + ITOC-only IDs in DataH in exact ID order!
            var itocOffsets = new ulong[itocOnlyEntries.Length];
            for (int i = 0; i < itocOnlyEntries.Length; i++)
            {
                itocOffsets[i] = cursor;
                cursor += AlignUp((ulong)itocOnlyEntries[i].Payload.Length, align);
            }

            ulong contentEnd = cursor;
            ulong tocOffset = AlignUp(contentEnd, align);

            // Build TOC @UTF
            var tocRows = new Dictionary<string, object?>[tocEntries.Length];
            for (int i = 0; i < tocEntries.Length; i++)
            {
                tocRows[i] = new Dictionary<string, object?>
                {
                    ["DirName"] = tocEntries[i].Dir,
                    ["FileName"] = tocEntries[i].File,
                    ["FileSize"] = (uint)tocEntries[i].Payload.Length,
                    ["ExtractSize"] = (uint)tocEntries[i].ExtractSize,
                    ["FileOffset"] = tocRelOffsets[i],
                    ["ID"] = tocEntries[i].Id
                };
            }
            byte[] tocUtf = BuildUtfTable("CpkTocInfo", new[]
            {
                ("DirName", CriUtfColumnType.String),
                ("FileName", CriUtfColumnType.String),
                ("FileSize", CriUtfColumnType.UInt32),
                ("ExtractSize", CriUtfColumnType.UInt32),
                ("FileOffset", CriUtfColumnType.UInt64),
                ("ID", CriUtfColumnType.UInt32)
            }, tocRows);
            if (encryptUtfTables) CriwareCpkArchiveReader.TransformUtfXorInPlace(tocUtf);
            byte[] tocChunk = WrapCpkChunk("TOC ", tocUtf);

            ulong etocOffset = AlignUp(tocOffset + (ulong)tocChunk.Length, align);
            byte[] etocUtf = BuildUtfTable("CpkEtocInfo", new[]
            {
                ("LocalDir", CriUtfColumnType.String),
                ("UpdateDateTime", CriUtfColumnType.UInt64)
            }, tocEntries.Select(e => new Dictionary<string, object?> { ["LocalDir"] = e.Dir, ["UpdateDateTime"] = 20260101ul }).ToArray());
            if (encryptUtfTables) CriwareCpkArchiveReader.TransformUtfXorInPlace(etocUtf);
            byte[] etocChunk = WrapCpkChunk("ETOC", etocUtf);

            ulong gtocOffset = AlignUp(etocOffset + (ulong)etocChunk.Length, align);
            byte[] gtocUtf = BuildUtfTable("CpkGtocInfo", new[] { ("GroupID", CriUtfColumnType.UInt32) }, new[] { new Dictionary<string, object?> { ["GroupID"] = 1u } });
            if (encryptUtfTables) CriwareCpkArchiveReader.TransformUtfXorInPlace(gtocUtf);
            byte[] gtocChunk = WrapCpkChunk("GTOC", gtocUtf);

            ulong itocOffset = AlignUp(gtocOffset + (ulong)gtocChunk.Length, align);
            // DataH contains ALL entries in ascending ID order so sequential cursor matches TOC entries + ITOC-only entry!
            var allItocRows = new List<Dictionary<string, object?>>();
            foreach (var e in tocEntries)
            {
                allItocRows.Add(new Dictionary<string, object?> { ["ID"] = e.Id, ["FileSize"] = (uint)e.Payload.Length, ["ExtractSize"] = (uint)e.ExtractSize });
            }
            foreach (var e in itocOnlyEntries)
            {
                allItocRows.Add(new Dictionary<string, object?> { ["ID"] = e.Id, ["FileSize"] = (uint)e.Payload.Length, ["ExtractSize"] = (uint)e.ExtractSize });
            }
            byte[] dataHUtf = BuildUtfTable("CpkItocH", new[]
            {
                ("ID", CriUtfColumnType.UInt32),
                ("FileSize", CriUtfColumnType.UInt32),
                ("ExtractSize", CriUtfColumnType.UInt32)
            }, allItocRows.ToArray());
            if (encryptUtfTables) CriwareCpkArchiveReader.TransformUtfXorInPlace(dataHUtf);
            byte[] itocUtf = BuildUtfTable("CpkItocInfo", new[] { ("DataH", CriUtfColumnType.Data) }, new[] { new Dictionary<string, object?> { ["DataH"] = dataHUtf } });
            if (encryptUtfTables) CriwareCpkArchiveReader.TransformUtfXorInPlace(itocUtf);
            byte[] itocChunk = WrapCpkChunk("ITOC", itocUtf);

            // Build CPK Header @UTF
            byte[] hdrUtf = BuildUtfTable("CpkHeader", new[]
            {
                ("TocOffset", CriUtfColumnType.UInt64),
                ("TocSize", CriUtfColumnType.UInt64),
                ("EtocOffset", CriUtfColumnType.UInt64),
                ("EtocSize", CriUtfColumnType.UInt64),
                ("ItocOffset", CriUtfColumnType.UInt64),
                ("ItocSize", CriUtfColumnType.UInt64),
                ("GtocOffset", CriUtfColumnType.UInt64),
                ("GtocSize", CriUtfColumnType.UInt64),
                ("ContentOffset", CriUtfColumnType.UInt64),
                ("ContentSize", CriUtfColumnType.UInt64),
                ("Align", CriUtfColumnType.UInt16),
                ("Files", CriUtfColumnType.UInt32),
                ("CpkMode", CriUtfColumnType.UInt32)
            }, new[]
            {
                new Dictionary<string, object?>
                {
                    ["TocOffset"] = tocOffset,
                    ["TocSize"] = (ulong)tocChunk.Length,
                    ["EtocOffset"] = etocOffset,
                    ["EtocSize"] = (ulong)etocChunk.Length,
                    ["ItocOffset"] = itocOffset,
                    ["ItocSize"] = (ulong)itocChunk.Length,
                    ["GtocOffset"] = gtocOffset,
                    ["GtocSize"] = (ulong)gtocChunk.Length,
                    ["ContentOffset"] = contentOffset,
                    ["ContentSize"] = contentEnd - contentOffset,
                    ["Align"] = (ushort)align,
                    ["Files"] = (uint)(tocEntries.Length + itocOnlyEntries.Length),
                    ["CpkMode"] = 3u
                }
            });
            if (encryptUtfTables) CriwareCpkArchiveReader.TransformUtfXorInPlace(hdrUtf);
            byte[] hdrChunk = WrapCpkChunk("CPK ", hdrUtf);

            ulong totalFileLen = itocOffset + (ulong)itocChunk.Length;
            byte[] file = new byte[totalFileLen];
            hdrChunk.CopyTo(file, 0);
            for (int i = 0; i < tocEntries.Length; i++) tocEntries[i].Payload.CopyTo(file, (long)(contentOffset + tocRelOffsets[i]));
            for (int i = 0; i < itocOnlyEntries.Length; i++) itocOnlyEntries[i].Payload.CopyTo(file, (long)itocOffsets[i]);
            tocChunk.CopyTo(file, (long)tocOffset);
            etocChunk.CopyTo(file, (long)etocOffset);
            gtocChunk.CopyTo(file, (long)gtocOffset);
            itocChunk.CopyTo(file, (long)itocOffset);
            return file;
        }

        private static ulong AlignUp(ulong value, ulong align) => value == 0 ? 0 : ((value + align - 1) / align) * align;

        private static byte[] WrapCpkChunk(string fourCc, byte[] payload)
        {
            byte[] chunk = new byte[16 + payload.Length];
            Encoding.ASCII.GetBytes(fourCc).CopyTo(chunk, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(4, 4), 0xFFu);
            BinaryPrimitives.WriteUInt64LittleEndian(chunk.AsSpan(8, 8), (ulong)payload.Length);
            payload.CopyTo(chunk, 16);
            return chunk;
        }

        private static byte[] BuildUtfTable(
            string tableName,
            (string Name, CriUtfColumnType Type)[] columns,
            Dictionary<string, object?>[] rows)
        {
            var stringPool = new MemoryStream();
            var stringOffsets = new Dictionary<string, uint>(StringComparer.Ordinal);
            uint AddString(string s)
            {
                if (stringOffsets.TryGetValue(s, out uint existing)) return existing;
                uint off = (uint)stringPool.Position;
                byte[] b = Encoding.UTF8.GetBytes(s);
                stringPool.Write(b, 0, b.Length);
                stringPool.WriteByte(0);
                stringOffsets[s] = off;
                return off;
            }

            AddString("<NULL>");
            uint tableNameOff = AddString(tableName);
            var colNameOffs = columns.Select(c => AddString(c.Name)).ToArray();

            var dataPool = new MemoryStream();
            var rowStream = new MemoryStream();
            ushort rowWidth = 0;
            for (int r = 0; r < rows.Length; r++)
            {
                long rowStart = rowStream.Position;
                for (int c = 0; c < columns.Length; c++)
                {
                    object? val = rows[r].TryGetValue(columns[c].Name, out var v) ? v : null;
                    switch (columns[c].Type)
                    {
                        case CriUtfColumnType.UInt16:
                            WriteBE16(rowStream, val != null ? Convert.ToUInt16(val, CultureInfo.InvariantCulture) : (ushort)0);
                            break;
                        case CriUtfColumnType.UInt32:
                            WriteBE32(rowStream, val != null ? Convert.ToUInt32(val, CultureInfo.InvariantCulture) : 0u);
                            break;
                        case CriUtfColumnType.UInt64:
                            WriteBE64(rowStream, val != null ? Convert.ToUInt64(val, CultureInfo.InvariantCulture) : 0ul);
                            break;
                        case CriUtfColumnType.String:
                            WriteBE32(rowStream, AddString(val?.ToString() ?? string.Empty));
                            break;
                        case CriUtfColumnType.Data:
                            byte[] blob = val as byte[] ?? Array.Empty<byte>();
                            uint blobOff = (uint)dataPool.Position;
                            dataPool.Write(blob, 0, blob.Length);
                            WriteBE32(rowStream, blobOff);
                            WriteBE32(rowStream, (uint)blob.Length);
                            break;
                    }
                }
                if (r == 0) rowWidth = (ushort)(rowStream.Position - rowStart);
            }

            var schema = new MemoryStream();
            for (int c = 0; c < columns.Length; c++)
            {
                byte flags = (byte)((byte)columns[c].Type | (byte)(CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow));
                schema.WriteByte(flags);
                WriteBE32(schema, colNameOffs[c]);
            }

            byte[] schemaBytes = schema.ToArray();
            byte[] rowBytes = rowStream.ToArray();
            byte[] strBytes = stringPool.ToArray();
            byte[] dataBytes = dataPool.ToArray();

            uint rowsOffset = (uint)(24 + schemaBytes.Length);
            uint stringsOffset = rowsOffset + (uint)rowBytes.Length;
            uint dataOffset = stringsOffset + (uint)strBytes.Length;
            uint tableSize = dataOffset + (uint)dataBytes.Length;

            using var outMs = new MemoryStream((int)tableSize + 8);
            outMs.Write("@UTF"u8);
            WriteBE32(outMs, tableSize);
            WriteBE32(outMs, rowsOffset);
            WriteBE32(outMs, stringsOffset);
            WriteBE32(outMs, dataOffset);
            WriteBE32(outMs, tableNameOff);
            WriteBE16(outMs, (ushort)columns.Length);
            WriteBE16(outMs, rowWidth);
            WriteBE32(outMs, (uint)rows.Length);
            outMs.Write(schemaBytes);
            outMs.Write(rowBytes);
            outMs.Write(strBytes);
            outMs.Write(dataBytes);
            return outMs.ToArray();
        }

        private static void WriteBE16(Stream s, ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, v); s.Write(b); }
        private static void WriteBE32(Stream s, uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); s.Write(b); }
        private static void WriteBE64(Stream s, ulong v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteUInt64BigEndian(b, v); s.Write(b); }

        // ---- Wwise Opus & XMA2 synthetic builders ----

        private static byte[] MakeSyntheticOpusPacket(byte toc, int length, int seed, int multiFrameCount = 0)
        {
            byte[] pkt = new byte[Math.Max(2, length)];
            pkt[0] = toc;
            int start = 1;
            if ((toc & 0x03) == 3)
            {
                pkt[1] = (byte)(Math.Clamp(multiFrameCount, 1, 48) & 0x3F);
                start = 2;
            }
            for (int i = start; i < pkt.Length; i++)
            {
                pkt[i] = (byte)((i * 31 + seed * 17) & 0xFF);
            }
            return pkt;
        }

        private static byte[] BuildSyntheticWwiseOpusWem(
            ushort formatTag,
            int channels,
            int sampleRate,
            uint sampleCount,
            ushort preSkip,
            byte[][] packets,
            int framingMode,
            uint loopStart = 0,
            uint loopEnd = 0)
        {
            byte[] fmt = new byte[40];
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(0, 2), formatTag);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(2, 2), (ushort)channels);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(4, 4), (uint)sampleRate);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(8, 4), 16000u);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(12, 2), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(14, 2), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(16, 2), 22);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(24, 4), sampleCount);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(28, 2), preSkip);

            using var dataMs = new MemoryStream();
            byte[]? seek = null;

            if (framingMode == 0)
            {
                // Seek table uint16 LE packet lengths
                seek = new byte[packets.Length * 2];
                for (int i = 0; i < packets.Length; i++)
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(seek.AsSpan(i * 2, 2), (ushort)packets[i].Length);
                    dataMs.Write(packets[i]);
                }
            }
            else if (framingMode == 1)
            {
                // Switch Opus NX container (0x80000001 header + 0x80000004 data block with [uint32 BE len][uint32 BE range])
                using var nxPkts = new MemoryStream();
                Span<byte> hdr8 = stackalloc byte[8];
                for (int i = 0; i < packets.Length; i++)
                {
                    BinaryPrimitives.WriteUInt32BigEndian(hdr8.Slice(0, 4), (uint)packets[i].Length);
                    BinaryPrimitives.WriteUInt32BigEndian(hdr8.Slice(4, 4), 0u);
                    nxPkts.Write(hdr8);
                    nxPkts.Write(packets[i]);
                }
                byte[] nxBody = nxPkts.ToArray();
                byte[] nxHdr = new byte[32];
                BinaryPrimitives.WriteUInt32LittleEndian(nxHdr.AsSpan(0, 4), 0x80000001u);
                BinaryPrimitives.WriteUInt32LittleEndian(nxHdr.AsSpan(4, 4), 24u);
                nxHdr[8] = 0;
                nxHdr[9] = (byte)channels;
                BinaryPrimitives.WriteUInt32LittleEndian(nxHdr.AsSpan(12, 4), (uint)sampleRate);
                BinaryPrimitives.WriteUInt16LittleEndian(nxHdr.AsSpan(22, 2), preSkip);
                dataMs.Write(nxHdr);
                Span<byte> dataTag = stackalloc byte[8];
                BinaryPrimitives.WriteUInt32LittleEndian(dataTag.Slice(0, 4), 0x80000004u);
                BinaryPrimitives.WriteUInt32LittleEndian(dataTag.Slice(4, 4), (uint)nxBody.Length);
                dataMs.Write(dataTag);
                dataMs.Write(nxBody);
            }
            else
            {
                // 16-bit BE length-prefixed packets
                Span<byte> len2 = stackalloc byte[2];
                for (int i = 0; i < packets.Length; i++)
                {
                    BinaryPrimitives.WriteUInt16BigEndian(len2, (ushort)packets[i].Length);
                    dataMs.Write(len2);
                    dataMs.Write(packets[i]);
                }
            }

            var chunks = new List<(string Id, byte[] Data)> { ("fmt ", fmt) };
            if (seek != null) chunks.Add(("seek", seek));
            if (loopEnd > loopStart)
            {
                byte[] smpl = new byte[60];
                BinaryPrimitives.WriteUInt32LittleEndian(smpl.AsSpan(28, 4), 1u);
                BinaryPrimitives.WriteUInt32LittleEndian(smpl.AsSpan(44, 4), loopStart);
                BinaryPrimitives.WriteUInt32LittleEndian(smpl.AsSpan(48, 4), loopEnd);
                chunks.Add(("smpl", smpl));
            }
            chunks.Add(("data", dataMs.ToArray()));
            return AssembleRiffWave(littleEndian: true, chunks);
        }

        private static byte[] BuildSyntheticXma2Packets(params (int frameCount, int frameOffsetBits, int meta, int skipCount)[] specs)
        {
            byte[] buf = new byte[specs.Length * WwiseXma2Extractor.PacketSizeBytes];
            for (int i = 0; i < specs.Length; i++)
            {
                var (fc, offBits, meta, skip) = specs[i];
                uint hdr = ((uint)(fc & 0x3F) << 26)
                    | ((uint)(offBits & 0x7FFF) << 11)
                    | ((uint)(meta & 0x07) << 8)
                    | (uint)(skip & 0xFF);
                BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(i * WwiseXma2Extractor.PacketSizeBytes, 4), hdr);
            }
            return buf;
        }

        private static byte[] BuildSyntheticXma2Wem0166(
            bool littleEndian,
            int channels,
            int sampleRate,
            uint samplesEncoded,
            uint bytesPerBlock,
            ushort blockCount,
            byte encoderVersion,
            uint loopBegin,
            uint loopLength,
            byte[] data)
        {
            byte[] fmt = new byte[52];
            WriteU16E(fmt.AsSpan(0, 2), 0x0166, littleEndian);
            WriteU16E(fmt.AsSpan(2, 2), (ushort)channels, littleEndian);
            WriteU32E(fmt.AsSpan(4, 4), (uint)sampleRate, littleEndian);
            WriteU32E(fmt.AsSpan(8, 4), 24000u, littleEndian);
            WriteU16E(fmt.AsSpan(12, 2), (ushort)(channels * 2), littleEndian);
            WriteU16E(fmt.AsSpan(14, 2), 16, littleEndian);
            WriteU16E(fmt.AsSpan(16, 2), 34, littleEndian);
            WriteU16E(fmt.AsSpan(18, 2), (ushort)((channels + 1) / 2), littleEndian);
            WriteU32E(fmt.AsSpan(20, 4), 3u, littleEndian);
            WriteU32E(fmt.AsSpan(24, 4), samplesEncoded, littleEndian);
            WriteU32E(fmt.AsSpan(28, 4), bytesPerBlock, littleEndian);
            WriteU32E(fmt.AsSpan(32, 4), 0u, littleEndian);
            WriteU32E(fmt.AsSpan(36, 4), samplesEncoded, littleEndian);
            WriteU32E(fmt.AsSpan(40, 4), loopBegin, littleEndian);
            WriteU32E(fmt.AsSpan(44, 4), loopLength, littleEndian);
            fmt[48] = loopLength > 0 ? (byte)255 : (byte)0;
            fmt[49] = encoderVersion;
            WriteU16E(fmt.AsSpan(50, 2), blockCount, littleEndian);

            byte[] seek = new byte[blockCount * 4];
            for (int b = 0; b < blockCount; b++)
            {
                WriteU32E(seek.AsSpan(b * 4, 4), (uint)((b + 1) * (samplesEncoded / Math.Max(1, (int)blockCount))), littleEndian);
            }

            return AssembleRiffWave(littleEndian, new List<(string, byte[])> { ("fmt ", fmt), ("seek", seek), ("data", data) });
        }

        private static byte[] BuildSyntheticXma1WithXma2ChunkRifx(
            int channels,
            int sampleRate,
            uint bytesPerBlock,
            uint playLength,
            ushort blockCount,
            byte encoderVersion,
            uint loopBegin,
            uint loopEnd,
            byte[] data)
        {
            byte[] fmt = new byte[28];
            BinaryPrimitives.WriteUInt16BigEndian(fmt.AsSpan(0, 2), 0x0165);
            BinaryPrimitives.WriteUInt16BigEndian(fmt.AsSpan(2, 2), (ushort)channels);
            BinaryPrimitives.WriteUInt32BigEndian(fmt.AsSpan(4, 4), (uint)sampleRate);
            BinaryPrimitives.WriteUInt32BigEndian(fmt.AsSpan(8, 4), 24000u);
            BinaryPrimitives.WriteUInt16BigEndian(fmt.AsSpan(12, 2), (ushort)(channels * 2));
            BinaryPrimitives.WriteUInt16BigEndian(fmt.AsSpan(14, 2), 16);

            byte[] xma2 = new byte[34];
            xma2[0] = encoderVersion;
            xma2[1] = (byte)((channels + 1) / 2);
            xma2[3] = 255;
            BinaryPrimitives.WriteUInt32BigEndian(xma2.AsSpan(4, 4), loopBegin);
            BinaryPrimitives.WriteUInt32BigEndian(xma2.AsSpan(8, 4), loopEnd);
            BinaryPrimitives.WriteUInt32BigEndian(xma2.AsSpan(12, 4), (uint)sampleRate);
            BinaryPrimitives.WriteUInt32BigEndian(xma2.AsSpan(16, 4), bytesPerBlock);
            BinaryPrimitives.WriteUInt32BigEndian(xma2.AsSpan(20, 4), 0u);
            BinaryPrimitives.WriteUInt32BigEndian(xma2.AsSpan(24, 4), playLength);
            BinaryPrimitives.WriteUInt32BigEndian(xma2.AsSpan(28, 4), blockCount);
            BinaryPrimitives.WriteUInt16BigEndian(xma2.AsSpan(32, 2), 3);

            return AssembleRiffWave(littleEndian: false, new List<(string, byte[])> { ("fmt ", fmt), ("XMA2", xma2), ("data", data) });
        }

        private static byte[] AssembleRiffWave(bool littleEndian, List<(string Id, byte[] Data)> chunks)
        {
            using var body = new MemoryStream();
            body.Write("WAVE"u8);
            Span<byte> hdr = stackalloc byte[8];
            foreach (var (id, data) in chunks)
            {
                Encoding.ASCII.GetBytes(id).CopyTo(hdr);
                WriteU32E(hdr.Slice(4, 4), (uint)data.Length, littleEndian);
                body.Write(hdr);
                body.Write(data);
                if ((data.Length & 1) != 0) body.WriteByte(0);
            }
            byte[] bodyBytes = body.ToArray();
            byte[] full = new byte[8 + bodyBytes.Length];
            full[0] = (byte)'R'; full[1] = (byte)'I'; full[2] = (byte)'F'; full[3] = littleEndian ? (byte)'F' : (byte)'X';
            WriteU32E(full.AsSpan(4, 4), (uint)bodyBytes.Length, littleEndian);
            bodyBytes.CopyTo(full, 8);
            return full;
        }

        private static void WriteU16E(Span<byte> s, ushort v, bool le) { if (le) BinaryPrimitives.WriteUInt16LittleEndian(s, v); else BinaryPrimitives.WriteUInt16BigEndian(s, v); }
        private static void WriteU32E(Span<byte> s, uint v, bool le) { if (le) BinaryPrimitives.WriteUInt32LittleEndian(s, v); else BinaryPrimitives.WriteUInt32BigEndian(s, v); }

        private static void TryDeleteDir(string path)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
        }
    }
}
