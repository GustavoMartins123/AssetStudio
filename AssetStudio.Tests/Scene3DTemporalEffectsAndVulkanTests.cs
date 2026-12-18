#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Vulkan;
using Smolv;
using Xunit;
using Mat4 = System.Numerics.Matrix4x4;
using NQuaternion = System.Numerics.Quaternion;
using Vec2 = System.Numerics.Vector2;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class Scene3DTemporalEffectsAndVulkanTests
{
    // =========================================================================
    // 1. BlendShapes with Tangent Deformation & Gram-Schmidt Orthogonality
    // =========================================================================

    [Fact]
    public void BlendShapes_DeformTangents_PreservesHandednessAndGramSchmidtOrthogonalityUnderLateralLight()
    {
        var mesh = CreateUninitialized<Mesh>();
        mesh.m_VertexCount = 2;
        mesh.m_Vertices = [0f, 0f, 0f, 1f, 0f, 0f];
        mesh.m_Normals = [0f, 0f, 1f, 0f, 0f, 1f];
        mesh.m_Tangents = [1f, 0f, 0f, 1f, 1f, 0f, 0f, -1f];

        var d0 = CreateUninitialized<BlendShapeVertex>();
        d0.vertex = new Vector3(0f, 0.25f, 0.1f);
        d0.normal = new Vector3(0.45f, 0.2f, -0.15f);
        d0.tangent = new Vector3(-0.3f, 0.8f, 0.35f);
        d0.index = 0;

        var d1 = CreateUninitialized<BlendShapeVertex>();
        d1.vertex = new Vector3(0.1f, -0.2f, 0.05f);
        d1.normal = new Vector3(-0.35f, 0.3f, -0.1f);
        d1.tangent = new Vector3(-0.25f, -0.75f, 0.4f);
        d1.index = 1;

        var shape0 = CreateUninitialized<MeshBlendShape>();
        shape0.firstVertex = 0;
        shape0.vertexCount = 2;
        shape0.hasNormals = true;
        shape0.hasTangents = true;

        var channel0 = CreateUninitialized<MeshBlendShapeChannel>();
        channel0.name = "CheekTwist";
        channel0.nameHash = 12345u;
        channel0.frameIndex = 0;
        channel0.frameCount = 1;

        var shapes = CreateUninitialized<BlendShapeData>();
        shapes.vertices = [d0, d1];
        shapes.shapes = [shape0];
        shapes.channels = [channel0];
        shapes.fullWeights = [100f];
        mesh.m_Shapes = shapes;

        var bs = Scene3DBlendShapes.Create(mesh);
        Assert.NotNull(bs);
        Assert.True(bs!.HasTangents);

        float[] positions = [0f, 0f, 0f, 1f, 0f, 0f];
        float[] normals = [0f, 0f, 1f, 0f, 0f, 1f];
        float[] tangents = [1f, 0f, 0f, 1f, 1f, 0f, 0f, -1f];

        // Lateral light coming from +Y/+X direction and a tangent-space normal map bump tilted along +T.
        var lateralLight = Vec3.Normalize(new Vec3(0.2f, 0.95f, 0.24f));
        var tsBump = Vec3.Normalize(new Vec3(0.6f, 0f, 0.8f));
        var restN0 = new Vec3(0f, 0f, 1f);
        var restT0 = new Vec3(1f, 0f, 0f);
        var restB0 = Vec3.Cross(restN0, restT0) * 1f;
        var restWorldBump0 = Vec3.Normalize(restT0 * tsBump.X + restB0 * tsBump.Y + restN0 * tsBump.Z);
        float restLateralDot = Vec3.Dot(restWorldBump0, lateralLight);

        bs.ApplyWeights([100f], positions, normals, tangents, reorthogonalizeTangents: true);

        // Verify vertex 0 (+1 handedness) and vertex 1 (-1 handedness)
        for (int v = 0; v < 2; v++)
        {
            var n = new Vec3(normals[v * 3], normals[v * 3 + 1], normals[v * 3 + 2]);
            var t = new Vec3(tangents[v * 4], tangents[v * 4 + 1], tangents[v * 4 + 2]);
            float w = tangents[v * 4 + 3];

            Assert.InRange(MathF.Abs(n.Length() - 1f), 0f, 1e-4f);
            Assert.InRange(MathF.Abs(t.Length() - 1f), 0f, 1e-4f);
            Assert.InRange(MathF.Abs(Vec3.Dot(n, t)), 0f, 1e-4f);
            Assert.Equal(v == 0 ? 1f : -1f, w);
        }

        // Verify deformed tangent actually rotated toward +Y and produces distinct physically accurate lateral lighting.
        var defN0 = new Vec3(normals[0], normals[1], normals[2]);
        var defT0 = new Vec3(tangents[0], tangents[1], tangents[2]);
        Assert.True(defT0.Y > 0.5f, $"Expected tangent Y to deform strongly upward, got {defT0}.");

        var defB0 = Vec3.Cross(defN0, defT0) * tangents[3];
        var defWorldBump0 = Vec3.Normalize(defT0 * tsBump.X + defB0 * tsBump.Y + defN0 * tsBump.Z);
        float deformedLateralDot = Vec3.Dot(defWorldBump0, lateralLight);
        Assert.True(deformedLateralDot > restLateralDot + 0.25f,
            $"Expected lateral lighting response to increase significantly after tangent deformation ({restLateralDot:F3} -> {deformedLateralDot:F3}).");

        // Also test OpenTK Vector3/Vector4 overload parity
        var otkPos = new[] { new OpenTK.Mathematics.Vector3(0f, 0f, 0f), new OpenTK.Mathematics.Vector3(1f, 0f, 0f) };
        var otkNorm = new[] { new OpenTK.Mathematics.Vector3(0f, 0f, 1f), new OpenTK.Mathematics.Vector3(0f, 0f, 1f) };
        var otkTang = new[] { new OpenTK.Mathematics.Vector4(1f, 0f, 0f, 1f), new OpenTK.Mathematics.Vector4(1f, 0f, 0f, -1f) };
        var bsWithBase = Scene3DBlendShapes.Create(mesh, [100f])!;
        bsWithBase.ApplyAtTimeToVector3(0f, otkPos, otkNorm, otkTang);
        Assert.InRange(MathF.Abs(otkTang[0].X - tangents[0]), 0f, 1e-5f);
        Assert.InRange(MathF.Abs(otkTang[0].Y - tangents[1]), 0f, 1e-5f);
        Assert.InRange(MathF.Abs(otkTang[0].Z - tangents[2]), 0f, 1e-5f);
        Assert.Equal(1f, otkTang[0].W);
        Assert.Equal(-1f, otkTang[1].W);
    }

    // =========================================================================
    // 2. GPU Skinning (>4 Bone Weights/Vertex: 6 & 8 Weights) + Zero Truncation
    // =========================================================================

    [Theory]
    [InlineData(6)]
    [InlineData(8)]
    public void GpuSkinning_VariableWeightsPerVertex_MatchesCpuReferenceWithZeroTruncationTo4Weights(int weightsPerVertex)
    {
        const int vertexCount = 16;
        const int boneCount = 10;

        var boneWeights = new BoneWeights4[vertexCount];
        var restPos = new float[vertexCount * 3];
        var restNorm = new float[vertexCount * 3];
        var restTang = new float[vertexCount * 4];

        for (int v = 0; v < vertexCount; v++)
        {
            restPos[v * 3 + 0] = (v - 8) * 0.25f;
            restPos[v * 3 + 1] = 1.0f + (v % 4) * 0.3f;
            restPos[v * 3 + 2] = -0.5f + v * 0.1f;

            var n = Vec3.Normalize(new Vec3(0.2f * (v % 3 - 1), 1f, 0.3f));
            restNorm[v * 3 + 0] = n.X;
            restNorm[v * 3 + 1] = n.Y;
            restNorm[v * 3 + 2] = n.Z;

            Scene3DBlendShapes.BuildFallbackOrthogonalTangent(n.X, n.Y, n.Z, out float tx, out float ty, out float tz);
            restTang[v * 4 + 0] = tx;
            restTang[v * 4 + 1] = ty;
            restTang[v * 4 + 2] = tz;
            restTang[v * 4 + 3] = (v & 1) == 0 ? 1f : -1f;

            var indices = new int[weightsPerVertex];
            var weights = new float[weightsPerVertex];
            float sum = 0f;
            for (int j = 0; j < weightsPerVertex; j++)
            {
                indices[j] = (v + j) % boneCount;
                // Deliberately assign significant weight to bones 4..N so truncation to 4 would cause large error!
                weights[j] = 1f + 0.35f * j;
                sum += weights[j];
            }
            for (int j = 0; j < weightsPerVertex; j++)
            {
                weights[j] /= sum;
            }
            boneWeights[v] = new BoneWeights4 { boneIndex = indices, weight = weights };
        }

        var table = Scene3DGpuSkinningWeightTable.FromMeshWeights(boneWeights, vertexCount);
        Assert.Equal(weightsPerVertex, table.MaxInfluencesPerVertex);
        Assert.True(table.HasMoreThanFourWeights);
        Assert.Equal(vertexCount * weightsPerVertex, table.TotalInfluenceCount);

        using var fakeDevice = new CountingMockPreviewDevice();
        using var bufferSet = new Scene3DGpuSkinningBufferSet(table, restPos, restNorm, restTang, boneCount);
        bufferSet.AttachDevice(fakeDevice);
        Assert.True(bufferSet.IsUploadedToGpu);

        var poseFrame0 = new Mat4[boneCount];
        var poseFrame1 = new Mat4[boneCount];
        for (int b = 0; b < boneCount; b++)
        {
            poseFrame0[b] = Mat4.CreateRotationY(0.18f * b) * Mat4.CreateTranslation(b * 0.4f, b * 0.15f, -b * 0.25f);
            poseFrame1[b] = Mat4.CreateRotationZ(0.25f * b) * Mat4.CreateRotationX(-0.12f * b) * Mat4.CreateTranslation(b * 0.7f, -b * 0.2f, b * 0.35f);
        }

        var outPos0 = new float[vertexCount * 3];
        var outNorm0 = new float[vertexCount * 3];
        var outTang0 = new float[vertexCount * 4];
        bufferSet.EvaluateAndUpload(poseFrame0, ReadOnlySpan<float>.Empty, ReadOnlySpan<float>.Empty, ReadOnlySpan<float>.Empty, outPos0, outNorm0, outTang0, resetHistory: true);

        var outPos1 = new float[vertexCount * 3];
        var outNorm1 = new float[vertexCount * 3];
        var outTang1 = new float[vertexCount * 4];
        bufferSet.EvaluateAndUpload(poseFrame1, ReadOnlySpan<float>.Empty, ReadOnlySpan<float>.Empty, ReadOnlySpan<float>.Empty, outPos1, outNorm1, outTang1, resetHistory: false);

        float maxErrorVsFullRef = 0f;
        float maxDiffVsTruncated4 = 0f;

        for (int v = 0; v < vertexCount; v++)
        {
            var p = new Vec3(restPos[v * 3], restPos[v * 3 + 1], restPos[v * 3 + 2]);
            var n = new Vec3(restNorm[v * 3], restNorm[v * 3 + 1], restNorm[v * 3 + 2]);
            var t = new Vec3(restTang[v * 4], restTang[v * 4 + 1], restTang[v * 4 + 2]);

            Vec3 refPos = Vec3.Zero;
            Vec3 refNorm = Vec3.Zero;
            Vec3 refTang = Vec3.Zero;
            Vec3 trunc4Pos = Vec3.Zero;
            float trunc4Sum = 0f;

            var bw = boneWeights[v];
            for (int j = 0; j < weightsPerVertex; j++)
            {
                int b = bw.boneIndex[j];
                float w = bw.weight[j];
                var tp = Vec3.Transform(p, poseFrame1[b]);
                refPos += tp * w;
                refNorm += Vec3.TransformNormal(n, poseFrame1[b]) * w;
                refTang += Vec3.TransformNormal(t, poseFrame1[b]) * w;
                if (j < 4)
                {
                    trunc4Pos += tp * w;
                    trunc4Sum += w;
                }
            }
            trunc4Pos /= trunc4Sum;
            refNorm = Vec3.Normalize(refNorm);
            refTang = Vec3.Normalize(refTang - refNorm * Vec3.Dot(refNorm, refTang));

            var gotPos = new Vec3(outPos1[v * 3], outPos1[v * 3 + 1], outPos1[v * 3 + 2]);
            var gotNorm = new Vec3(outNorm1[v * 3], outNorm1[v * 3 + 1], outNorm1[v * 3 + 2]);
            var gotTang = new Vec3(outTang1[v * 4], outTang1[v * 4 + 1], outTang1[v * 4 + 2]);

            maxErrorVsFullRef = MathF.Max(maxErrorVsFullRef, Vec3.Distance(refPos, gotPos));
            maxErrorVsFullRef = MathF.Max(maxErrorVsFullRef, Vec3.Distance(refNorm, gotNorm));
            maxErrorVsFullRef = MathF.Max(maxErrorVsFullRef, Vec3.Distance(refTang, gotTang));
            maxDiffVsTruncated4 = MathF.Max(maxDiffVsTruncated4, Vec3.Distance(trunc4Pos, gotPos));

            Assert.Equal((v & 1) == 0 ? 1f : -1f, outTang1[v * 4 + 3]);
            Assert.InRange(MathF.Abs(Vec3.Dot(gotNorm, gotTang)), 0f, 1e-4f);

            // Verify previous-frame vertex position matches frame 0 output for motion vectors!
            var frame0Pos = new Vec3(outPos0[v * 3], outPos0[v * 3 + 1], outPos0[v * 3 + 2]);
            Assert.InRange(Vec3.Distance(frame0Pos, bufferSet.DeformedVertices[v].PreviousPosition), 0f, 1e-5f);
        }

        Assert.True(maxErrorVsFullRef < 1e-4f, $"GPU skinning exceeded tolerance: {maxErrorVsFullRef}");
        Assert.True(maxDiffVsTruncated4 > 0.25f, $"Expected strong divergence from 4-weight truncation, got {maxDiffVsTruncated4}");

        // Verify zero per-frame managed heap allocations in steady state.
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        bufferSet.EvaluateAndUpload(poseFrame1, ReadOnlySpan<float>.Empty, ReadOnlySpan<float>.Empty, ReadOnlySpan<float>.Empty, outPos1, outNorm1, outTang1, resetHistory: false);
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0L, allocAfter - allocBefore);
    }

    // =========================================================================
    // 3. Motion Vectors (Previous Matrices) & Per-Camera TAA Convergence/Reset
    // =========================================================================

    [Fact]
    public void MotionHistoryTracker_TracksPreviousMatricesAndResetsOnCutResizeAndSceneSwap()
    {
        var tracker = new Scene3DMotionHistoryTracker();
        var proj = Mat4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 16f / 9f, 0.1f, 500f);

        var eye0 = new Vec3(0f, 2f, -10f);
        var view0 = Mat4.CreateLookAt(eye0, Vec3.Zero, Vec3.UnitY);
        var cam0 = tracker.BeginCameraFrame(0, in view0, in proj, in proj, eye0, 1280, 720, Vec2.Zero);
        Assert.True(cam0.WasCutThisFrame);
        Assert.Equal(cam0.CurrentViewProj, cam0.PreviousViewProj);

        ulong instKey = Scene3DMotionHistoryTracker.ComputeInstanceKey(7, 42, 3);
        var model0 = Mat4.CreateTranslation(1f, 0f, 0f);
        Mat4.Invert(model0, out var invModel0);
        tracker.ResolveInstancePreviousMatrices(instKey, in model0, in invModel0, out var prevM0, out var prevMi0);
        Assert.Equal(model0, prevM0);
        Assert.Equal(invModel0, prevMi0);

        // Frame 1: camera moves and object moves.
        var eye1 = new Vec3(0.5f, 2f, -9.5f);
        var view1 = Mat4.CreateLookAt(eye1, Vec3.Zero, Vec3.UnitY);
        var cam1 = tracker.BeginCameraFrame(0, in view1, in proj, in proj, eye1, 1280, 720, Vec2.Zero);
        Assert.False(cam1.WasCutThisFrame);
        Assert.Equal(view0 * proj, cam1.PreviousViewProj);
        Assert.NotEqual(cam1.CurrentViewProj, cam1.PreviousViewProj);

        var model1 = Mat4.CreateTranslation(2.5f, 0.25f, 0f);
        Mat4.Invert(model1, out var invModel1);
        tracker.ResolveInstancePreviousMatrices(instKey, in model1, in invModel1, out var prevM1a, out var prevMi1a);
        // Second call within same frame (e.g. fragment stage or forward pass) must remain idempotent!
        tracker.ResolveInstancePreviousMatrices(instKey, in model1, in invModel1, out var prevM1b, out var prevMi1b);
        Assert.Equal(model0, prevM1a);
        Assert.Equal(invModel0, prevMi1a);
        Assert.Equal(model0, prevM1b);
        Assert.Equal(invModel0, prevMi1b);

        // Frame 2: viewport resize -> resets camera history and instance previous matrices cleanly.
        var eye2 = new Vec3(0.6f, 2f, -9.4f);
        var view2 = Mat4.CreateLookAt(eye2, Vec3.Zero, Vec3.UnitY);
        var cam2 = tracker.BeginCameraFrame(0, in view2, in proj, in proj, eye2, 1920, 1080, Vec2.Zero);
        Assert.True(cam2.WasCutThisFrame);
        Assert.Equal(cam2.CurrentViewProj, cam2.PreviousViewProj);

        var model2 = Mat4.CreateTranslation(3.0f, 0.5f, 0f);
        Mat4.Invert(model2, out var invModel2);
        tracker.ResolveInstancePreviousMatrices(instKey, in model2, in invModel2, out var prevM2, out var prevMi2);
        Assert.Equal(model2, prevM2);
        Assert.Equal(invModel2, prevMi2);

        // Camera cut reset
        tracker.NotifyCameraCut(0);
        var cam3 = tracker.BeginCameraFrame(0, in view2, in proj, in proj, eye2, 1920, 1080, Vec2.Zero);
        Assert.True(cam3.WasCutThisFrame);
        Assert.Equal(0, cam3.FramesSinceReset);

        // Verify URP & HDRP pipeline uniform providers return real previous matrices when supplied.
        var drawMatrices = new Dictionary<string, Mat4>(StringComparer.Ordinal)
        {
            ["unity_ObjectToWorld"] = model1,
            ["unity_WorldToObject"] = invModel1,
            ["unity_MatrixPreviousM"] = model0,
            ["unity_MatrixPreviousMI"] = invModel0,
            ["unity_MatrixPrevVP"] = view0 * proj,
            ["_PrevViewProjMatrix"] = view0 * proj
        };
        var ctx = BuildUniformContext("MotionTest", new Dictionary<string, Vec4>(), drawMatrices, view1, proj, eye1, 1280, 720);

        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveMatrix("unity_MatrixPreviousM", 1, 0, in ctx, out var urpPrevM));
        Assert.Equal(model0, urpPrevM);
        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveMatrix("unity_MatrixPrevVP", 1, 0, in ctx, out var urpPrevVp));
        Assert.Equal(view0 * proj, urpPrevVp);

        Assert.True(HdrpRenderPipelineProvider.Instance.TryResolveMatrix("unity_MatrixPreviousM", 1, 0, in ctx, out var hdrpPrevM));
        Assert.Equal(model0, hdrpPrevM);
        Assert.True(HdrpRenderPipelineProvider.Instance.TryResolveMatrix("_PrevViewProjMatrix", 1, 0, in ctx, out var hdrpPrevVp));
        Assert.Equal(view0 * proj, hdrpPrevVp);
    }

    [Fact]
    public void PerCameraTaa_HaltonJitterProgressiveConvergenceClampingAndCutReset()
    {
        var taa = new TemporalAntialiasingCameraState(cameraId: 0);
        var proj = Mat4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, 0.1f, 100f);

        var j0 = taa.AdvanceFrame(64, 64, cameraCut: false, cameraStatic: true);
        Assert.True(taa.WasHistoryReset);
        var j1 = taa.AdvanceFrame(64, 64, cameraCut: false, cameraStatic: true);
        Assert.False(taa.WasHistoryReset);
        Assert.NotEqual(j0, j1);
        Assert.Equal(1, taa.ConvergedFrames);

        var jitteredProj = taa.ApplyJitterToProjection(in proj);
        Assert.NotEqual(proj.M31, jitteredProj.M31);
        Assert.NotEqual(proj.M32, jitteredProj.M32);
        Assert.Equal(proj.M33, jitteredProj.M33);
        Assert.Equal(proj.M43, jitteredProj.M43);

        // Static camera progressive convergence on sub-pixel jittered edge/checkerboard signal:
        // adjacent pixels span [truth - 0.25, truth + 0.25] while the center pixel alternates sub-pixel samples across frames.
        const int w = 8, h = 8;
        var truth = new Vec4(0.5f, 0.4f, 0.3f, 1f);
        var current = new Vec4[w * h];
        var history = new Vec4[w * h];
        var output = new Vec4[w * h];
        var velocity = new Vec2[w * h];

        float frame0Err = 0f;
        float finalErr = 0f;
        for (int frame = 0; frame < 10; frame++)
        {
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                float sign = ((x + y + frame) & 1) == 0 ? 1f : -1f;
                float delta = 0.24f * sign;
                current[y * w + x] = new Vec4(truth.X + delta, truth.Y - delta * 0.5f, truth.Z + delta * 0.25f, 1f);
            }

            TemporalAntialiasingPreview.ResolveBuffer(
                current,
                history,
                velocity,
                output,
                w,
                h,
                historyValid: frame > 0,
                baseHistoryWeight: 0.85f);

            var center = output[w * 4 + 4];
            float err = Vec3.Distance(new Vec3(center.X, center.Y, center.Z), new Vec3(truth.X, truth.Y, truth.Z));
            if (frame == 0) frame0Err = err;
            finalErr = err;
            Array.Copy(output, history, output.Length);
        }
        Assert.True(finalErr < frame0Err * 0.45f,
            $"Expected static-camera TAA error to converge strongly ({frame0Err:F4} -> {finalErr:F4}).");
        Assert.True(finalErr < 0.08f, $"Expected converged TAA error < 0.08, got {finalErr:F4}");

        // Anti-ghosting neighborhood clamping: history has bright red (1,0,0), current neighborhood is uniform blue (0,0,1).
        Array.Fill(history, new Vec4(1f, 0f, 0f, 1f));
        Array.Fill(current, new Vec4(0f, 0f, 1f, 1f));
        TemporalAntialiasingPreview.ResolveBuffer(current, history, velocity, output, w, h, historyValid: true, baseHistoryWeight: 0.9f);
        Assert.InRange(output[w * 4 + 4].X, 0f, 1e-4f);
        Assert.InRange(output[w * 4 + 4].Z, 0.99f, 1.01f);

        // Resize & Cut reset
        taa.AdvanceFrame(128, 128, cameraCut: false, cameraStatic: true);
        Assert.True(taa.WasHistoryReset);
        Assert.Equal(0, taa.ConvergedFrames);

        taa.AdvanceFrame(128, 128, cameraCut: true, cameraStatic: true);
        Assert.True(taa.WasHistoryReset);
        Assert.Equal(0, taa.ConvergedFrames);
    }

    // =========================================================================
    // 4. Advanced Scene Effects: SSR, Planar Reflections, APV, Volumetric Fog,
    //    HDRP 17 Water, Terrain Vegetation Batcher, Scene-Integrated VFX
    // =========================================================================

    [Fact]
    public void Ssr_UsesMaterialRoughnessHiZAndTemporalHistoryWithCutReset()
    {
        // When authored roughness = 0.72 exists, smoothness MUST be 0.28 (NOT hardcoded 0.85!).
        float roughMaterialSmoothness = ScreenSpaceReflectionPreview.ResolveSceneSmoothness(authoredRoughness: 0.72f, authoredSmoothness: null, minSmoothness: 0.1f);
        Assert.InRange(MathF.Abs(roughMaterialSmoothness - 0.28f), 0f, 1e-5f);
        Assert.NotEqual(0.85f, roughMaterialSmoothness);

        // Hi-Z conservative Reversed-Z downsample picks max (closest) depth in each 2x2 quad.
        float[] srcDepth =
        [
            0.10f, 0.25f, 0.40f, 0.90f,
            0.60f, 0.20f, 0.30f, 0.50f,
            0.05f, 0.15f, 0.75f, 0.70f,
            0.02f, 0.08f, 0.65f, 0.80f
        ];
        float[] mip1 = new float[4];
        ScreenSpaceReflectionPreview.DownsampleHiZDepthMip(srcDepth, 4, 4, mip1, 2, 2, reversedZ: true);
        Assert.Equal(0.60f, mip1[0]);
        Assert.Equal(0.90f, mip1[1]);
        Assert.Equal(0.15f, mip1[2]);
        Assert.Equal(0.80f, mip1[3]);

        // Temporal weight drops to 0 on camera cut and stabilizes smoothly otherwise.
        Assert.Equal(0f, ScreenSpaceReflectionPreview.ComputeTemporalBlendWeight(hasHistory: true, cameraCut: true, smoothness: 0.9f, screenMotionPixels: 0f));
        float w = ScreenSpaceReflectionPreview.ComputeTemporalBlendWeight(hasHistory: true, cameraCut: false, smoothness: 0.9f, screenMotionPixels: 0.5f);
        Assert.InRange(w, 0.5f, 0.92f);

        var stabilized = ScreenSpaceReflectionPreview.ResolveSsrTemporalPixel(
            currentReflection: new Vec4(0.5f, 0.5f, 0.5f, 1f),
            historyReflection: new Vec4(5.0f, 0f, 0f, 1f),
            neighborhoodMin: new Vec4(0.4f, 0.4f, 0.4f, 1f),
            neighborhoodMax: new Vec4(0.6f, 0.6f, 0.6f, 1f),
            temporalWeight: w);
        Assert.InRange(stabilized.X, 0.4f, 0.6f);
    }

    [Fact]
    public void PlanarReflections_ResolvesMirroredCameraAndTransparentDrawsWithoutCubemapProbe()
    {
        var mainEye = new Vec3(0f, 3f, -6f);
        var mainView = Mat4.CreateLookAt(mainEye, new Vec3(0f, 1f, 0f), Vec3.UnitY);
        var mainProj = Mat4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 16f / 9f, 0.1f, 200f);

        var mirrorCam = ScenePlanarCamera.BuildMirroredReflectionCamera(
            in mainView,
            in mainProj,
            mainEye,
            planeOrigin: new Vec3(0f, 0f, 0f),
            planeNormal: Vec3.UnitY,
            clipPlaneOffset: 0.02f,
            includeTransparents: true);

        // Eye at Y=+3 reflected across Y=0 must be at Y=-3.
        Assert.InRange(Vec3.Distance(mirrorCam.ReflectedEye, new Vec3(0f, -3f, -6f)), 0f, 1e-4f);
        Assert.True(mirrorCam.SupportsTransparentReflections);

        var sceneItems = new (string Name, Vec3 Min, Vec3 Max, bool IsMirror, bool IsTransparent)[]
        {
            ("FloorMirror", new Vec3(-5f, -0.01f, -5f), new Vec3(5f, 0.01f, 5f), true, false),
            ("OpaqueStatue", new Vec3(-1f, 0.5f, -1f), new Vec3(1f, 3f, 1f), false, false),
            ("GlassVase", new Vec3(1f, 0.5f, 0f), new Vec3(2f, 2f, 1f), false, true),
            ("BasementBox", new Vec3(-2f, -4f, -2f), new Vec3(2f, -1f, 2f), false, false)
        };

        var opaqueRefl = new List<(string Name, Vec3 Min, Vec3 Max, bool IsMirror, bool IsTransparent)>();
        var transRefl = new List<(string Name, Vec3 Min, Vec3 Max, bool IsMirror, bool IsTransparent)>();
        ScenePlanarCamera.FilterReflectionDraws(in mirrorCam, sceneItems, static x => (x.Min, x.Max, x.IsMirror, x.IsTransparent), opaqueRefl, transRefl);

        Assert.Single(opaqueRefl);
        Assert.Equal("OpaqueStatue", opaqueRefl[0].Name);
        Assert.Single(transRefl);
        Assert.Equal("GlassVase", transRefl[0].Name);

        // Verify SceneRenderer accepts a planar probe with ZERO cubemap probes (Cubemap == null).
        using var mockDevice = new CountingMockPreviewDevice();
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(mockDevice);
        var planarInfo = new Scene3DReflectionProbeInfo(
            Name: "MirrorPlaneProbe",
            WorldPositionRH: Vec3.Zero,
            BoxSize: new Vec3(10f, 1f, 10f),
            BoxOffsetRH: Vec3.Zero,
            Intensity: 1f,
            BlendDistance: 0.5f,
            BoxProjection: false,
            Importance: 1,
            IsHdr: true,
            Mode: 1,
            IsEnabled: true,
            BakedTexture: default,
            CustomBakedTexture: default)
        {
            ProbeType = 1
        };
        renderer.SetReflectionProbes([new Scene3DReflectionProbeGpuEntry(
            WorldPositionUnity: Vec3.Zero,
            BoxMinUnity: new Vec3(-5f, -0.5f, -5f),
            BoxMaxUnity: new Vec3(5f, 0.5f, 5f),
            Intensity: 1f,
            BlendDistance: 0.5f,
            BoxProjection: false,
            Importance: 1,
            IsHdr: true,
            Cubemap: null!)
        {
            SourceProbeInfo = planarInfo
        }]);
        Assert.Equal(0, renderer.ReflectionProbeCount); // Zero cubemap probes required!
    }

    [Fact]
    public void AdaptiveProbeVolume_SamplesL1AndL2AndBindsEnableProbeVolumesFlagCorrectly()
    {
        var l0 = new Vec3[8];
        var l1y = new Vec3[8];
        var l2_0 = new Vec3[8];
        var l2_1 = new Vec3[8];
        var l2_2 = new Vec3[8];
        var l2_3 = new Vec3[8];
        var l2_c = new Vec3[8];
        for (int i = 0; i < 8; i++)
        {
            l0[i] = new Vec3(0.2f + 0.1f * i, 0.3f, 0.4f);
            l1y[i] = new Vec3(0.05f, 0.12f, 0.08f);
            l2_0[i] = new Vec3(0.02f, 0.03f, 0.04f);
            l2_c[i] = new Vec3(0.01f, 0.02f, 0.03f);
        }

        var apv = AdaptiveProbeVolumeData.FromBrickGrid(
            new Vec3(-4f, 0f, -4f),
            new Vec3(4f, 4f, 4f),
            2, 2, 2,
            l0,
            l1y: l1y,
            intensity: 1.2f,
            brickCount: 8,
            l2_0: l2_0, l2_1: l2_1, l2_2: l2_2, l2_3: l2_3, l2_c: l2_c);

        Assert.True(apv.IsValid);
        Assert.True(apv.HasL2Bands);
        Assert.True(apv.TryEvaluateSh(new Vec3(0f, 2f, 0f), out var sh, out float weight));
        Assert.True(weight > 0.99f);
        Assert.True(sh.ShAr.W > 0.3f);
        Assert.True(sh.ShBr.X > 0.01f); // L2 band present!

        var shaderParams = apv.BuildShaderSamplingParameters(weight);
        Assert.Equal(1f, shaderParams.EnableProbeVolumes);
        Assert.Equal(8f, shaderParams.ProbeVolumeCount);

        // Verify URP & HDRP providers return _EnableProbeVolumes == 1 when APV values are bound, and 0 when absent.
        var valuesPresent = new Dictionary<string, Vec4>(StringComparer.Ordinal)
        {
            ["_EnableProbeVolumes"] = new Vec4(shaderParams.EnableProbeVolumes, 0f, 0f, 0f),
            ["_ProbeVolumeCount"] = new Vec4(shaderParams.ProbeVolumeCount, 0f, 0f, 0f),
            ["_PoolDim_CellInMeters"] = shaderParams.PoolDimCellInMeters
        };
        var valuesAbsent = new Dictionary<string, Vec4>(StringComparer.Ordinal);
        var ctxPresent = BuildUniformContext("ApvPresent", valuesPresent, null, Mat4.Identity, Mat4.Identity, Vec3.Zero, 64, 64);
        var ctxAbsent = BuildUniformContext("ApvAbsent", valuesAbsent, null, Mat4.Identity, Mat4.Identity, Vec3.Zero, 64, 64);

        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("_EnableProbeVolumes", 1, 0, in ctxPresent, out var urpOn));
        Assert.Equal(1f, urpOn.X);
        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("_EnableProbeVolumes", 1, 0, in ctxAbsent, out var urpOff));
        Assert.Equal(0f, urpOff.X);

        Assert.True(HdrpRenderPipelineProvider.Instance.TryResolveVector("_EnableProbeVolumes", 1, 0, in ctxPresent, out var hdrpOn));
        Assert.Equal(1f, hdrpOn.X);
        Assert.True(HdrpRenderPipelineProvider.Instance.TryResolveVector("_EnableProbeVolumes", 1, 0, in ctxAbsent, out var hdrpOff));
        Assert.Equal(0f, hdrpOff.X);
    }

    [Fact]
    public void VolumetricFog_IntegratesLocalPointSpotLightsShadowsAndTemporalHistory()
    {
        const int gw = 4, gh = 4, gd = 8;
        var eye = new Vec3(0f, 2f, -5f);
        var view = Mat4.CreateLookAt(eye, new Vec3(0f, 2f, 10f), Vec3.UnitY);
        var proj = Mat4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, 0.1f, 100f);
        var vp = view * proj;
        Mat4.Invert(vp, out var invVp);

        var baseParams = new VolumetricFroxelParams(
            GridWidth: gw, GridHeight: gh, GridDepth: gd,
            NearClip: 0.1f, DepthExtent: 32f, SliceUniformity: 0.5f,
            BaseExtinction: 0.12f, BaseHeight: 0f, MaximumHeight: 10f,
            Anisotropy: 0.45f, AlbedoLinear: new Vec3(0.9f, 0.92f, 0.95f),
            MainLightDirToLight: Vec3.Normalize(new Vec3(0.2f, 0.7f, 0.65f)),
            MainLightColorLinear: new Vec3(1.5f, 1.3f, 1.1f),
            MainLightShadowAttenuation: 1f,
            AmbientColorLinear: new Vec3(0.05f, 0.06f, 0.08f),
            TemporalBlendWeight: 0f,
            TemporalHistoryValid: false);

        var noLocal = new Vec4[gw * gh * gd];
        var withLocal = new Vec4[gw * gh * gd];
        var shadowed = new Vec4[gw * gh * gd];
        var temporal = new Vec4[gw * gh * gd];

        VolumetricFroxelIntegrator.IntegrateFroxelGrid(in baseParams, in invVp, in vp, eye, ReadOnlySpan<VolumetricLocalLightSample>.Empty, ReadOnlySpan<Vec4>.Empty, noLocal);

        var localLights = new[]
        {
            new VolumetricLocalLightSample(
                PositionWorld: new Vec3(0f, 2f, 0f),
                ColorLinear: new Vec3(12f, 6f, 2f),
                Range: 14f,
                IsSpot: false,
                SpotDirection: -Vec3.UnitY,
                SpotInnerCos: 0.9f,
                SpotOuterCos: 0.7f,
                ShadowAttenuation: 1f),
            new VolumetricLocalLightSample(
                PositionWorld: new Vec3(0f, 5f, 3f),
                ColorLinear: new Vec3(3f, 10f, 14f),
                Range: 16f,
                IsSpot: true,
                SpotDirection: -Vec3.UnitY,
                SpotInnerCos: 0.85f,
                SpotOuterCos: 0.55f,
                ShadowAttenuation: 1f)
        };
        VolumetricFroxelIntegrator.IntegrateFroxelGrid(in baseParams, in invVp, in vp, eye, localLights, ReadOnlySpan<Vec4>.Empty, withLocal);

        // Directional + local shadow attenuation
        var shadowedLights = new[] { localLights[0] with { ShadowAttenuation = 0.1f }, localLights[1] with { ShadowAttenuation = 0.1f } };
        VolumetricFroxelIntegrator.IntegrateFroxelGrid(in baseParams, in invVp, in vp, eye, shadowedLights, ReadOnlySpan<Vec4>.Empty, shadowed,
            directionalShadowEvaluator: static _ => 0.1f);

        int centerFarIdx = ((gd - 1) * gh + 2) * gw + 2;
        Assert.True(withLocal[centerFarIdx].X > noLocal[centerFarIdx].X + 0.05f,
            $"Expected local point/spot lights to increase volumetric inscattering ({noLocal[centerFarIdx]} -> {withLocal[centerFarIdx]}).");
        Assert.True(shadowed[centerFarIdx].X < withLocal[centerFarIdx].X * 0.5f,
            $"Expected shadows to strongly attenuate volumetric scattering ({withLocal[centerFarIdx]} -> {shadowed[centerFarIdx]}).");

        // Temporal froxel reprojection blends previous history cleanly.
        var temporalParams = baseParams with { TemporalBlendWeight = 0.75f, TemporalHistoryValid = true };
        VolumetricFroxelIntegrator.IntegrateFroxelGrid(in temporalParams, in invVp, in vp, eye, ReadOnlySpan<VolumetricLocalLightSample>.Empty, withLocal, temporal);
        Assert.True(temporal[centerFarIdx].X > noLocal[centerFarIdx].X,
            "Expected temporal reprojection to blend previous froxel scattering history.");
    }

    [Fact]
    public void Hdrp17Water_BindsSurfaceAndUnderwaterStateThroughHdrpProvider()
    {
        var water = new Scene3DHdrpWaterSurfaceParams(
            SurfaceIndex: 2,
            WaterLevelY: 5.0f,
            WaveAmplitude: 0.6f,
            WaveFrequency: 1.8f,
            FoamIntensity: 0.7f,
            CausticsIntensity: 0.9f,
            AbsorptionDistance: 4.5f,
            RefractionIndex: 1.333f);

        var above = water.EvaluateCameraState(new Vec3(0f, 8.0f, 0f));
        Assert.True(above.IsEnabled);
        Assert.False(above.IsUnderwater);
        Assert.Equal(-1, above.UnderwaterSurfaceIndex);
        Assert.Equal(0f, above.SubmergeDepth);
        Assert.True(above.ScatteringExtinction.X > above.ScatteringExtinction.Z); // Red absorbs faster than blue.

        var under = water.EvaluateCameraState(new Vec3(0f, 2.5f, 0f));
        Assert.True(under.IsEnabled);
        Assert.True(under.IsUnderwater);
        Assert.Equal(2, under.UnderwaterSurfaceIndex);
        Assert.InRange(MathF.Abs(under.SubmergeDepth - 2.5f), 0f, 1e-5f);

        // Verify HDRP provider exposes real bound water uniforms.
        var values = new Dictionary<string, Vec4>(StringComparer.Ordinal)
        {
            ["_EnableWater"] = new Vec4(1f, 0f, 0f, 0f),
            ["_UnderWaterSurfaceIndex"] = new Vec4(under.UnderwaterSurfaceIndex, 0f, 0f, 0f),
            ["_UnderWaterCausticsIntensity"] = new Vec4(under.CausticsIntensity, 0f, 0f, 0f),
            ["_WaterWaveParameters"] = under.WaveParams
        };
        var ctx = BuildUniformContext("WaterScene", values, null, Mat4.Identity, Mat4.Identity, new Vec3(0f, 2.5f, 0f), 64, 64);

        Assert.True(HdrpRenderPipelineProvider.Instance.TryResolveVector("_EnableWater", 1, 0, in ctx, out var en));
        Assert.Equal(1f, en.X);
        Assert.True(HdrpRenderPipelineProvider.Instance.TryResolveVector("_UnderWaterSurfaceIndex", 1, 0, in ctx, out var uwIdx));
        Assert.Equal(2f, uwIdx.X);
        Assert.True(HdrpRenderPipelineProvider.Instance.TryResolveVector("_WaterWaveParameters", 1, 0, in ctx, out var waves));
        Assert.Equal(0.6f, waves.X);
    }

    [Fact]
    public void TerrainVegetationBatcher_SupportsUnboundedInstancesWithHoleMaskFrustumAndLodAndZeroSteadyStateAlloc()
    {
        var prototypes = new List<Scene3DVegetationPrototype>
        {
            new(0, Scene3DVegetationKind.Tree, BoundingRadius: 2f, Lod0MaxDistance: 30f, Lod1MaxDistance: 80f, CullDistance: 250f),
            new(1, Scene3DVegetationKind.Grass, BoundingRadius: 0.5f, Lod0MaxDistance: 20f, Lod1MaxDistance: 50f, CullDistance: 120f)
        };

        // 12,000 instances (proves zero arbitrary cap) distributed across 10x10 terrain grid.
        const int totalInstances = 12_000;
        var instances = new List<Scene3DVegetationSourceInstance>(totalInstances);
        for (int i = 0; i < totalInstances; i++)
        {
            float nx = (i % 100 + 0.5f) / 100f;
            float nz = ((i / 100) % 120 + 0.5f) / 120f;
            bool behindCamera = i % 10 == 0;
            float zWorld = behindCamera ? -30f : 5f + nz * 200f;
            float xWorld = (nx - 0.5f) * 40f;
            instances.Add(new Scene3DVegetationSourceInstance(
                PrototypeIndex: i & 1,
                NormalizedTerrainPos: new Vec3(nx, 0f, nz),
                WorldPosition: new Vec3(xWorld, 0f, zWorld),
                RotationY: (i % 360) * 0.01745f,
                WidthScale: 1f,
                HeightScale: 1f,
                ColorTint: Vec4.One));
        }

        // Hole mask: mark first quarter (nx < 0.5, nz < 0.5) as holes (0).
        const int holeCells = 10;
        var holeMask = new byte[holeCells * holeCells];
        Array.Fill(holeMask, (byte)1);
        for (int z = 0; z < 5; z++)
        for (int x = 0; x < 5; x++)
        {
            holeMask[z * holeCells + x] = 0;
        }

        // Simple 6-plane forward frustum facing +Z from origin.
        var eye = new Vec3(0f, 5f, 0f);
        Span<Vec4> frustum =
        [
            new Vec4(0f, 0f, 1f, -1f),     // Near z >= 1
            new Vec4(0f, 0f, -1f, 300f),   // Far z <= 300
            new Vec4(1f, 0f, 1f, 50f),     // Left
            new Vec4(-1f, 0f, 1f, 50f),    // Right
            new Vec4(0f, 1f, 1f, 50f),     // Bottom
            new Vec4(0f, -1f, 1f, 50f)     // Top
        ];

        var batcher = new Scene3DTerrainVegetationBatcher();
        batcher.BuildVisibleBatches(prototypes, instances, frustum, eye, holeMask, holeCells, holeCells);

        Assert.True(batcher.VisibleInstanceCount > 5000, $"Expected >5000 visible vegetation instances, got {batcher.VisibleInstanceCount}.");
        Assert.True(batcher.CulledByHoleMaskCount > 2000, $"Expected >2000 instances culled by hole mask, got {batcher.CulledByHoleMaskCount}.");
        Assert.True(batcher.CulledByFrustumCount > 500, $"Expected >500 instances culled by frustum, got {batcher.CulledByFrustumCount}.");
        Assert.True(batcher.CulledByDistanceCount > 500, $"Expected >500 grass instances culled by distance, got {batcher.CulledByDistanceCount}.");
        Assert.Contains(batcher.ActiveBatches, static b => b.Kind == Scene3DVegetationKind.Tree && b.LodLevel == 0);
        Assert.Contains(batcher.ActiveBatches, static b => b.Kind == Scene3DVegetationKind.Tree && b.LodLevel == 1);
        Assert.Contains(batcher.ActiveBatches, static b => b.Kind == Scene3DVegetationKind.Grass);

        // Warm up steady-state clear/reuse path once, then prove ZERO heap allocations!
        batcher.BuildVisibleBatches(prototypes, instances, frustum, eye, holeMask, holeCells, holeCells);
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        batcher.BuildVisibleBatches(prototypes, instances, frustum, eye, holeMask, holeCells, holeCells);
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0L, allocAfter - allocBefore);
    }

    [Fact]
    public void SceneVfxIntegrator_OrdersParticlesMeshParticlesTrailsAndVfxGraphWithSceneLightingAndDepth()
    {
        var integrator = new Scene3DSceneVfxIntegrator();
        integrator.RegisterVfxGraphProgram(new Scene3DVfxGraphProgramDescriptor(
            AssetName: "FireSparkVfx",
            SystemName: "SparkSystem",
            EventNames: ["OnPlay", "OnStop"],
            KernelNames: ["CSMain_Update", "CSMain_Output"],
            AliveCapacity: 4096,
            UsesSceneDepth: true,
            UsesSceneLighting: true,
            BlendMode: ParticleBlendMode.Additive));

        var elements = new List<Scene3DVfxDrawElement>
        {
            new(1, Scene3DVfxElementKind.BillboardParticle, new Vec3(0f, 1f, 4f), Vec3.UnitY, Vec3.One, NQuaternion.Identity, new Vec4(1f, 0.5f, 0.2f, 0.8f), ParticleBlendMode.AlphaBlend),
            new(2, Scene3DVfxElementKind.MeshParticle, new Vec3(0f, 1f, 12f), Vec3.Zero, Vec3.One, NQuaternion.Identity, new Vec4(0.8f, 0.8f, 0.9f, 1f), ParticleBlendMode.AlphaBlend, MeshIndex: 5),
            new(3, Scene3DVfxElementKind.TrailRibbon, new Vec3(0f, 1f, 8f), Vec3.UnitX, Vec3.One, NQuaternion.Identity, new Vec4(0.2f, 0.9f, 1f, 0.7f), ParticleBlendMode.Additive),
            new(4, Scene3DVfxElementKind.VfxGraphOutput, new Vec3(0f, 1f, 15f), Vec3.UnitY, Vec3.One, NQuaternion.Identity, new Vec4(1f, 1f, 0.4f, 0.9f), ParticleBlendMode.Additive)
        };

        var cameraEye = Vec3.Zero;
        integrator.IntegrateAndSortForSceneCamera(
            elements,
            cameraEye,
            mainLightDirToLight: Vec3.Normalize(new Vec3(0f, 1f, -1f)),
            mainLightColorLinear: new Vec3(2f, 1.8f, 1.5f),
            ambientColorLinear: new Vec3(0.2f, 0.25f, 0.3f));

        Assert.Equal(4, integrator.OrderedDraws.Count);
        // Must be strictly back-to-front: z=15 (id 4), z=12 (id 2), z=8 (id 3), z=4 (id 1)
        Assert.Equal(4, integrator.OrderedDraws[0].SourceId);
        Assert.Equal(2, integrator.OrderedDraws[1].SourceId);
        Assert.Equal(3, integrator.OrderedDraws[2].SourceId);
        Assert.Equal(1, integrator.OrderedDraws[3].SourceId);
        Assert.All(integrator.OrderedDraws, static d =>
        {
            Assert.True(d.DepthTestEnabled);
            Assert.False(d.DepthWriteEnabled);
            Assert.True(d.FlowsToPostProcessing);
        });

        // Camera-facing trail ribbon generation
        var trailNodes = new[]
        {
            new Scene3DTrailRibbonNode(new Vec3(0f, 0f, 5f), 0.5f, Vec4.One, 0f),
            new Scene3DTrailRibbonNode(new Vec3(1f, 0.5f, 5f), 0.35f, Vec4.One, 0.5f),
            new Scene3DTrailRibbonNode(new Vec3(2f, 1.0f, 5f), 0.1f, Vec4.One, 1f)
        };
        integrator.BuildCameraFacingTrailRibbon(trailNodes, cameraEye);
        Assert.Equal(6, integrator.RibbonVertices.Count);
        Assert.Equal(12, integrator.RibbonIndices.Count);
    }

    // =========================================================================
    // 5. Vulkan Specialization Constants, Cache Keys, Fail-Closed Diagnostics,
    //    ABI Struct Sizes, and Compute Queue Discovery / Parallel Lanes
    // =========================================================================

    [Fact]
    public void VulkanSpecialization_ParsesSpirVSpecIdsResolvesOverridesSeparatesCacheKeysAndFailsClosed()
    {
        // Verify exact Vulkan 64-bit C ABI struct sizes
        Assert.Equal(16, Unsafe.SizeOf<VulkanApi.VkSpecializationMapEntry>());
        Assert.Equal(32, Unsafe.SizeOf<VulkanApi.VkSpecializationInfo>());

        byte[] spirv = BuildComputeSpirVWithSpecConstants(localX: 8, localY: 8, localZ: 1);
        var reflected = VulkanShaderTranslator.ReflectSpecializationConstants(spirv);

        Assert.Equal(3, reflected.Count);
        Assert.Equal(0u, reflected[0].ConstantId);
        Assert.Equal(PreviewSpecializationConstantType.Bool, reflected[0].Type);
        Assert.Equal(4u, reflected[0].ByteSize);
        Assert.Equal(1UL, reflected[0].DefaultRawBits);

        Assert.Equal(1u, reflected[1].ConstantId);
        Assert.Equal(PreviewSpecializationConstantType.Int32, reflected[1].Type);
        Assert.Equal(4u, reflected[1].ByteSize);
        Assert.Equal(4UL, reflected[1].DefaultRawBits);

        Assert.Equal(2u, reflected[2].ConstantId);
        Assert.Equal(PreviewSpecializationConstantType.Float32, reflected[2].Type);
        Assert.Equal(4u, reflected[2].ByteSize);
        Assert.Equal(BitConverter.SingleToUInt32Bits(1.5f), (uint)reflected[2].DefaultRawBits);

        // Two distinct SpecId values -> two distinct canonical cache keys & binary data buffers.
        var packedA = VulkanShaderTranslator.ResolveSpecialization(
            reflected,
            [
                PreviewSpecializationConstantOverride.FromFloat(2, 2.5f),
                PreviewSpecializationConstantOverride.FromInt32(1, 16),
                PreviewSpecializationConstantOverride.FromBool(0, false)
            ],
            ShaderPreviewProgramKind.Compute);

        var packedAReordered = VulkanShaderTranslator.ResolveSpecialization(
            reflected,
            [
                PreviewSpecializationConstantOverride.FromBool(0, false),
                PreviewSpecializationConstantOverride.FromInt32(1, 16),
                PreviewSpecializationConstantOverride.FromFloat(2, 2.5f)
            ],
            ShaderPreviewProgramKind.Compute);

        var packedB = VulkanShaderTranslator.ResolveSpecialization(
            reflected,
            [
                PreviewSpecializationConstantOverride.FromBool(0, true),
                PreviewSpecializationConstantOverride.FromInt32(1, 32),
                PreviewSpecializationConstantOverride.FromFloat(2, 2.5f)
            ],
            ShaderPreviewProgramKind.Compute);

        Assert.Equal(3, packedA.MapEntries.Length);
        Assert.Equal(12, packedA.Data.Length);
        Assert.Equal(0u, packedA.MapEntries[0].ConstantID);
        Assert.Equal(1u, packedA.MapEntries[1].ConstantID);
        Assert.Equal(2u, packedA.MapEntries[2].ConstantID);
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(packedA.Data.AsSpan(0, 4)));
        Assert.Equal(16, BinaryPrimitives.ReadInt32LittleEndian(packedA.Data.AsSpan(4, 4)));
        Assert.Equal(2.5f, BinaryPrimitives.ReadSingleLittleEndian(packedA.Data.AsSpan(8, 4)));

        // Reordered identical overrides normalize to identical canonical cache key!
        Assert.Equal(packedA.CanonicalKey, packedAReordered.CanonicalKey);
        Assert.Equal(packedA.SignatureHash, packedAReordered.SignatureHash);

        // Distinct values produce distinct cache keys!
        Assert.NotEqual(packedA.CanonicalKey, packedB.CanonicalKey);
        Assert.NotEqual(packedA.SignatureHash, packedB.SignatureHash);

        // Fail closed: unknown SpecId
        var exUnknown = Assert.Throws<InvalidDataException>(() => VulkanShaderTranslator.ResolveSpecialization(
            reflected,
            [PreviewSpecializationConstantOverride.FromInt32(99, 1)],
            ShaderPreviewProgramKind.Compute));
        Assert.Contains("99", exUnknown.Message);

        // Fail closed: incompatible type (Float32 passed for Int32 SpecId 1)
        var exType = Assert.Throws<InvalidDataException>(() => VulkanShaderTranslator.ResolveSpecialization(
            reflected,
            [PreviewSpecializationConstantOverride.FromFloat(1, 3.14f)],
            ShaderPreviewProgramKind.Compute));
        Assert.Contains("Int32", exType.Message);
        Assert.Contains("Float32", exType.Message);

        // Fail closed: duplicate SpecId override
        var exDup = Assert.Throws<InvalidDataException>(() => VulkanShaderTranslator.ResolveSpecialization(
            reflected,
            [
                PreviewSpecializationConstantOverride.FromInt32(1, 4),
                PreviewSpecializationConstantOverride.FromInt32(1, 8)
            ],
            ShaderPreviewProgramKind.Compute));
        Assert.Contains("Duplicate", exDup.Message);
    }

    [Fact]
    public void VulkanComputeQueueTopology_DetectsDedicatedComputeAndPreservesSingleQueueFallback()
    {
        // Multi-family physical device: Family 0 (Graphics+Compute+Transfer), Family 1 (Dedicated Compute-only!)
        Span<VulkanApi.VkQueueFamilyProperties> multiFamily =
        [
            new VulkanApi.VkQueueFamilyProperties { QueueFlags = VulkanApi.VK_QUEUE_GRAPHICS_BIT | VulkanApi.VK_QUEUE_COMPUTE_BIT | VulkanApi.VK_QUEUE_TRANSFER_BIT, QueueCount = 2 },
            new VulkanApi.VkQueueFamilyProperties { QueueFlags = VulkanApi.VK_QUEUE_COMPUTE_BIT | VulkanApi.VK_QUEUE_TRANSFER_BIT, QueueCount = 4 }
        ];
        var topoDedicated = VulkanComputeQueueTopology.Analyze(0, multiFamily, deviceCreatedAsyncComputeQueue: true);
        Assert.True(topoDedicated.HasIndependentComputeFamily);
        Assert.Equal(1u, topoDedicated.DedicatedComputeQueueFamilyIndex);
        Assert.True(topoDedicated.CanUseAsyncComputeSubmission);
        Assert.Equal(6u, topoDedicated.ComputeCapableQueueCount);

        // Single-queue physical device: only Family 0 with 1 unified queue -> preserves single-queue fallback cleanly!
        Span<VulkanApi.VkQueueFamilyProperties> singleQueue =
        [
            new VulkanApi.VkQueueFamilyProperties { QueueFlags = VulkanApi.VK_QUEUE_GRAPHICS_BIT | VulkanApi.VK_QUEUE_COMPUTE_BIT, QueueCount = 1 }
        ];
        var topoSingle = VulkanComputeQueueTopology.Analyze(0, singleQueue, deviceCreatedAsyncComputeQueue: false);
        Assert.False(topoSingle.HasIndependentComputeFamily);
        Assert.Null(topoSingle.DedicatedComputeQueueFamilyIndex);
        Assert.False(topoSingle.CanUseAsyncComputeSubmission);
        Assert.Equal(1u, topoSingle.ComputeCapableQueueCount);
    }

    [Fact]
    public void VulkanLiveDevice_SpecializationPipelinesAndQueueTopology_WhenVulkanAvailable()
    {
        VulkanPreviewDevice? device = null;
        try
        {
            device = new VulkanPreviewDevice();
        }
        catch
        {
            return;
        }
        using (device)
        {
            var topo = device.QueryComputeQueueTopology();
            Assert.True(topo.TotalQueueFamilies >= 1);

            if (!device.Capabilities.SupportsCompute)
            {
                return;
            }

            byte[] spirv = BuildComputeSpirVWithSpecConstants(localX: 8, localY: 8, localZ: 1);
            var dummyStage = new ShaderPreviewStage(spirv, [], []);
            var dummyKernel = new ShaderPreviewComputeKernel("SpecTest", "main", dummyStage, 8, 8, 1, []);

            var pipeA = device.CreateComputePipeline(new PreviewComputePipelineDesc(
                dummyKernel,
                NativeCompute: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, spirv, "main",
                    SpecializationConstants: [PreviewSpecializationConstantOverride.FromInt32(1, 8)])));

            var pipeB = device.CreateComputePipeline(new PreviewComputePipelineDesc(
                dummyKernel,
                NativeCompute: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, spirv, "main",
                    SpecializationConstants: [PreviewSpecializationConstantOverride.FromInt32(1, 16)])));

            Assert.NotEqual(pipeA.Id, pipeB.Id);
            Assert.NotEqual(device.GetComputePipelineSpecializationCacheKey(pipeA), device.GetComputePipelineSpecializationCacheKey(pipeB));

            // Invalid SpecId fails closed even on live Vulkan device!
            Assert.Throws<InvalidDataException>(() => device.CreateComputePipeline(new PreviewComputePipelineDesc(
                dummyKernel,
                NativeCompute: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, spirv, "main",
                    SpecializationConstants: [PreviewSpecializationConstantOverride.FromFloat(1, 3.5f)]))));
        }
    }

    // =========================================================================
    // 6. Multi-Version & Multi-API ComputeShader Reader (Unity 5.6 - 6000.3)
    // =========================================================================

    [Fact]
    public void SerializedComputeShaderPreview_ParsesUnity56To6000AcrossDxbcDxilSpirvSmolvGlslMetalAndDiagnosesUnsupported()
    {
        // A. Unity 5.6 (DX11 DXBC with dcl_thread_group in SHEX; authentic 5.6 has builtinSamplers, threadGroupSize, and resourcesResolved)
        byte[] dxbc56 = BuildSyntheticDxbcCompute(16, 8, 1, includeUavCounterSlot0: true);
        byte[] payload56 = SerializeComputeVariantsLegacy(
            hasBuiltinSamplers: true,
            hasThreadGroupArray: true,
            hasResourcesResolved: true,
            variants:
            [
                (ComputeShaderRenderer.Direct3D11, 50, "CSMain", dxbc56, [0u, 0u, 0u], true)
            ]);

        var cs56 = SerializedComputeShaderPreview.ReadFromPayload("Legacy56Compute", [5, 6, 4, 1], payload56);
        var k56 = cs56.GetKernel("CSMain", TargetGraphicsBackend.Direct3D11);
        Assert.Equal(ShaderIrFormat.Dxbc, k56.IrFormat);
        Assert.Equal(16u, k56.ThreadsX);
        Assert.Equal(8u, k56.ThreadsY);
        Assert.Equal(1u, k56.ThreadsZ);
        Assert.NotEmpty(k56.Counters);
        Assert.NotEmpty(k56.IndirectArgsBuffers);

        // B. Unity 2019.4 (DX11 DXBC + OpenGLCore GLSL with layout(local_size) + atomic_uint)
        byte[] glslBytes = Encoding.UTF8.GetBytes("#version 430\nlayout(local_size_x = 16, local_size_y = 16, local_size_z = 1) in;\nlayout(binding = 0) uniform atomic_uint _AtomicCounter;\nvoid main() {}\n");
        byte[] payload19 = SerializeComputeVariantsLegacy(
            hasBuiltinSamplers: true,
            hasThreadGroupArray: true,
            hasResourcesResolved: true,
            variants:
            [
                (ComputeShaderRenderer.Direct3D11, 50, "CSFilter", dxbc56, [8u, 8u, 1u], true),
                (ComputeShaderRenderer.OpenGLCore, 43, "CSFilter", glslBytes, [0u, 0u, 0u], true)
            ]);

        var cs19 = SerializedComputeShaderPreview.ReadFromPayload("PostFx2019", [2019, 4, 30, 1], payload19);
        var k19Dx = cs19.GetKernel("CSFilter");
        Assert.Equal(ShaderIrFormat.Dxbc, k19Dx.IrFormat);
        Assert.Equal(8u, k19Dx.ThreadsX);

        var k19Gl = cs19.GetKernel("CSFilter", TargetGraphicsBackend.OpenGL);
        Assert.Equal(ShaderIrFormat.GlslCore, k19Gl.IrFormat);
        Assert.Equal(16u, k19Gl.ThreadsX);
        Assert.Equal(16u, k19Gl.ThreadsY);
        Assert.Contains(k19Gl.Counters, static c => c.BufferName == "_AtomicCounter");

        // C. Unity 2022.3 (DX12 DXIL + Vulkan SMOL-V compressed SPIR-V + Metal MSL)
        byte[] dxil22 = BuildSyntheticDxilContainer();
        byte[] rawSpirv = BuildComputeSpirVWithSpecConstants(localX: 8, localY: 4, localZ: 2);
        byte[] smolvSpirv = BuildSyntheticComputeSmolv(localX: 8, localY: 4, localZ: 2);
        byte[] metalMsl = BuildMetalComputeBlob("// numthreads(8, 8, 1)\nkernel void CSSkin(uint tid [[thread_position_in_grid]]) {}\n");

        byte[] payload22 = SerializeComputeVariants2020Plus(
            is2021_1OrUp: true,
            is2022_1OrUp: true,
            is6000_3OrUp: false,
            variants:
            [
                (ComputeShaderRenderer.Direct3D12, 60, "CSSkin", dxil22, [64u, 1u, 1u], ["SKIN_8WEIGHTS"]),
                (ComputeShaderRenderer.Vulkan, 50, "CSSkin", smolvSpirv, [0u, 0u, 0u], ["SKIN_8WEIGHTS"]),
                (ComputeShaderRenderer.Metal, 50, "CSSkin", metalMsl, [0u, 0u, 0u], ["SKIN_8WEIGHTS"])
            ]);

        var cs22 = SerializedComputeShaderPreview.ReadFromPayload("Skinning2022", [2022, 3, 21, 1], payload22);
        var k22Dx12 = cs22.GetKernel("CSSkin", TargetGraphicsBackend.Direct3D12);
        Assert.Equal(ShaderIrFormat.Dxil, k22Dx12.IrFormat);
        Assert.Equal(64u, k22Dx12.ThreadsX);

        var k22Vk = cs22.GetKernel("CSSkin", TargetGraphicsBackend.Vulkan);
        Assert.Equal(ShaderIrFormat.SpirV, k22Vk.IrFormat);
        Assert.Equal(0x07230203u, BinaryPrimitives.ReadUInt32LittleEndian(k22Vk.Stage.Bytecode)); // Decoded from SMOL-V!
        Assert.Equal(8u, k22Vk.ThreadsX);
        Assert.Equal(4u, k22Vk.ThreadsY);
        Assert.Equal(2u, k22Vk.ThreadsZ);

        var k22Mtl = cs22.GetKernel("CSSkin", TargetGraphicsBackend.Metal);
        Assert.Equal(ShaderIrFormat.MetalSource, k22Mtl.IrFormat);
        Assert.Equal(8u, k22Mtl.ThreadsX);
        Assert.Equal(8u, k22Mtl.ThreadsY);
        Assert.Contains("kernel void CSSkin", k22Mtl.SourceText);

        // D. Unity 6000.3 (Vulkan SPIR-V + DX12 DXIL + Metal AIR)
        byte[] metalAir = [0x4D, 0x54, 0x4C, 0x42, 0x01, 0x00, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00]; // 'MTLB'
        byte[] payload6000 = SerializeComputeVariants2020Plus(
            is2021_1OrUp: true,
            is2022_1OrUp: true,
            is6000_3OrUp: true,
            variants:
            [
                (ComputeShaderRenderer.Vulkan, 50, "CSVoxelFog", rawSpirv, [8u, 8u, 1u], ["VOLUMETRIC_LOCAL_LIGHTS"]),
                (ComputeShaderRenderer.Direct3D12, 65, "CSVoxelFog", dxil22, [8u, 8u, 1u], ["VOLUMETRIC_LOCAL_LIGHTS"]),
                (ComputeShaderRenderer.Metal, 50, "CSVoxelFog", metalAir, [8u, 8u, 1u], ["VOLUMETRIC_LOCAL_LIGHTS"])
            ]);

        var cs6000 = SerializedComputeShaderPreview.ReadFromPayload("Volumetric6000", [6000, 3, 1, 1], payload6000);
        Assert.Equal(3, cs6000.Variants.Count);
        Assert.Equal(ShaderIrFormat.MetalAir, cs6000.GetKernel("CSVoxelFog", TargetGraphicsBackend.Metal).IrFormat);
        Assert.Equal(ShaderIrFormat.SpirV, cs6000.GetKernel("CSVoxelFog", TargetGraphicsBackend.Vulkan).IrFormat);

        // E. Explicit diagnostic on unsupported console-only platform variant
        byte[] payloadUnsupported = SerializeComputeVariants2020Plus(
            is2021_1OrUp: true,
            is2022_1OrUp: true,
            is6000_3OrUp: false,
            variants:
            [
                (ComputeShaderRenderer.Switch, 50, "CSConsoleOnly", rawSpirv, [8u, 8u, 1u], [])
            ]);
        var exUnsup = Assert.Throws<NotSupportedException>(() =>
            SerializedComputeShaderPreview.ReadFromPayload("ConsoleOnly", [2022, 3, 1, 1], payloadUnsupported));
        Assert.Contains("Switch", exUnsup.Message);
    }

    // =========================================================================
    // 7. Shared Scene3DRenderGraph Transient Aliasing & Before-vs-After Benchmark
    // =========================================================================

    [Fact]
    public void Scene3DRenderGraph_TransientAliasingEliminatesCopiesAndCutsVramWithZeroSteadyStateAlloc()
    {
        const int width = 1920;
        const int height = 1080;
        const int passCount = 8;
        var hdrDesc = new RenderGraphTextureDesc(
            width, height,
            PreviewTextureFormat.Rgba16Float,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource);

        // --- ANTES (Naive: dedicated render target per post-fx pass + intermediate full-screen CopyColor) ---
        using var naiveDevice = new CountingMockPreviewDevice();
        var naiveTargets = new GpuTextureHandle[passCount];
        long naiveVramBytes = 0;
        int naiveCopies = 0;
        var naiveSw = Stopwatch.StartNew();
        for (int p = 0; p < passCount; p++)
        {
            naiveTargets[p] = naiveDevice.CreateTexture(hdrDesc.ToPreviewDesc());
            naiveVramBytes += hdrDesc.EstimateBytes();
            if (p > 0)
            {
                naiveDevice.CopyColor(naiveTargets[p - 1], naiveTargets[p], resolveMultisample: false);
                naiveCopies++;
            }
        }
        naiveSw.Stop();
        int naiveAllocatedTargets = naiveDevice.CreatedTextures;

        // --- DEPOIS (Scene3DRenderGraph: interval-based transient aliasing + ping-pong, zero copies!) ---
        using var graphDevice = new CountingMockPreviewDevice();
        using var graph = new Scene3DRenderGraph(graphDevice);
        var sceneColor = graphDevice.CreateTexture(hdrDesc.ToPreviewDesc());
        string[] passNames = Enumerable.Range(0, passCount).Select(static p => $"PostFxPass{p}").ToArray();
        string[] targetNames = Enumerable.Range(0, passCount).Select(static p => $"PostFxPass{p}Out").ToArray();

        void RunGraphFrame()
        {
            graph.BeginFrame();
            var current = graph.ImportTexture("SceneHdr", sceneColor, hdrDesc);
            Span<RenderGraphResourceHandle> readBuf = stackalloc RenderGraphResourceHandle[1];
            Span<RenderGraphResourceHandle> writeBuf = stackalloc RenderGraphResourceHandle[1];
            for (int p = 0; p < passCount; p++)
            {
                var next = graph.CreateTransientTexture(targetNames[p], hdrDesc);
                readBuf[0] = current;
                writeBuf[0] = next;
                graph.AddPass(passNames[p], readBuf, writeBuf, null, eliminatedCopies: p > 0 ? 1 : 0);
                current = next;
            }
            graph.Compile();
            graph.Execute();
        }

        // Warmup frame 1 (allocates aliased physical targets once)
        RunGraphFrame();
        var metrics = graph.LastFrameMetrics;

        Assert.Equal(passCount, metrics.PassCount);
        Assert.Equal(passCount, metrics.LogicalTransientResourceCount);
        Assert.Equal(2, metrics.PhysicalTargetsUsedThisFrame); // 8 logical transient targets aliased into ONLY 2 physical targets!
        Assert.Equal(passCount - 2, metrics.AliasedResourceReuseCount);
        Assert.Equal(passCount - 1, metrics.EliminatedCopyCount);
        Assert.Equal(0, graphDevice.CopyColorCalls);
        Assert.True(metrics.SavedVramBytes >= hdrDesc.EstimateBytes() * 6,
            $"Expected >= 6x full-screen RGBA16F VRAM savings, saved {metrics.SavedVramBytes} bytes.");

        // Measure steady-state per-frame heap allocation (must be ZERO bytes!) and timing across 100 frames.
        const int benchFrames = 100;
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        long startTs = Stopwatch.GetTimestamp();
        for (int f = 0; f < benchFrames; f++)
        {
            RunGraphFrame();
        }
        long elapsedTs = Stopwatch.GetTimestamp() - startTs;
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        long steadyStateAllocBytes = allocAfter - allocBefore;
        Assert.Equal(0L, steadyStateAllocBytes);

        // Also benchmark GPU skinning (8 weights/vertex, 4096 vertices) & Terrain vegetation batcher (12,000 instances)
        var skinBench = RunSkinningBenchmark(vertexCount: 4096, weightsPerVertex: 8, frames: 20);
        var vegBench = RunVegetationBenchmark(instanceCount: 12_000, frames: 20);

        // Write real benchmark JSON to gitignored scratch/benchmarks/scene3d-vulkan/benchmarks.json
        WriteBenchmarkJson(
            naiveAllocatedTargets,
            naiveVramBytes,
            naiveCopies,
            metrics,
            steadyStateAllocBytes,
            (elapsedTs * 1000.0 / Stopwatch.Frequency) / benchFrames,
            skinBench,
            vegBench);
    }

    // =========================================================================
    // Helpers (Synthetic SPIR-V, DXBC, DXIL, Metal, ComputeShader Serializers, Mock Device)
    // =========================================================================

    private static T CreateUninitialized<T>() where T : class =>
        (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    private static PipelineUniformContext BuildUniformContext(
        string name,
        IReadOnlyDictionary<string, Vec4> values,
        IReadOnlyDictionary<string, Mat4>? matrices,
        Mat4 view,
        Mat4 proj,
        Vec3 eye,
        int width,
        int height)
    {
        var dummyStage = new ShaderPreviewStage([], [], []);
        var dummyPass = new LegacyShaderPreviewPass(name, "Forward", "Forward", [], new ShaderPreviewState(), dummyStage, dummyStage);
        var light = new ShaderPreviewLight(Vec3.UnitY, Vec3.One);
        var draw = new ShaderPreviewDraw(dummyPass, light) { Matrices = matrices };
        var scene = new ShaderPreviewScene(
            name,
            ShaderPreviewGeometry.Sphere,
            true,
            [draw],
            Vec3.Zero,
            [light],
            values,
            new Dictionary<string, ShaderPreviewTexture>(),
            [],
            BuiltInLightingPass.None,
            null,
            new HashSet<string>());
        return new PipelineUniformContext(scene, draw, view, proj, eye, width, 0.1f, 0.016f, null, null, null, height);
    }

    private static byte[] BuildSyntheticComputeSmolv(uint localX, uint localY, uint localZ)
    {
        // Encodes a minimal valid SPIR-V 1.3 compute shader with OpExecutionMode LocalSize(localX, localY, localZ)
        // in genuine SMOL-V wire format so SmolvDecoder.Decode reconstructs valid SPIR-V.
        var body = new List<byte>(64);
        int totalDecodedWords = 5; // 5-word SPIR-V header

        void WriteVarint(uint v)
        {
            while (v >= 0x80u)
            {
                body.Add((byte)((v & 0x7Fu) | 0x80u));
                v >>= 7;
            }
            body.Add((byte)v);
        }

        void WriteLengthOp(uint wordLen, uint spvOp)
        {
            uint encodedLen = wordLen - 1u;
            uint remappedOp = spvOp switch
            {
                14u => 32u, // MemoryModel <-> TypePointer
                15u => 127u, // EntryPoint <-> FNegate
                _ => spvOp
            };
            uint packed = ((encodedLen >> 4) << 20)
                | ((remappedOp & 0xFFF0u) << 4)
                | ((encodedLen & 0xFu) << 4)
                | (remappedOp & 0xFu);
            WriteVarint(packed);
            totalDecodedWords += (int)wordLen;
        }

        // OpCapability(17) Shader(1) — OpVarRest=true
        WriteLengthOp(2, 17);
        WriteVarint(1);

        // OpMemoryModel(14) Logical(0) GLSL450(1) — OpVarRest=true
        WriteLengthOp(3, 14);
        WriteVarint(0);
        WriteVarint(1);

        // OpEntryPoint(15) GLCompute(5) %1 "main" (wordLen = 5: op, 5, 1, 'main', 0) — OpVarRest=true (varints)
        WriteLengthOp(5, 15);
        WriteVarint(5u);
        WriteVarint(1u);
        WriteVarint(0x6E69616Du);
        WriteVarint(0u);

        // OpExecutionMode(16) %1 LocalSize(17) localX localY localZ — OpVarRest=true
        WriteLengthOp(6, 16);
        WriteVarint(1);
        WriteVarint(17);
        WriteVarint(localX);
        WriteVarint(localY);
        WriteVarint(localZ);

        var buf = new byte[24 + body.Count];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0), 0x534D4F4Cu); // 'SMOL'
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4), 0x00010300u); // SPIR-V 1.3
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12), 8u); // bound
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16), 0u); // schema
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20), (uint)(totalDecodedWords * 4));
        body.CopyTo(buf, 24);
        return buf;
    }

    private sealed record SkinBenchResult(int VertexCount, int WeightsPerVertex, double AvgFrameMs, long SteadyStateAllocBytes);
    private sealed record VegBenchResult(int TotalInstances, int VisibleInstances, double AvgFrameMs, long SteadyStateAllocBytes);

    private static SkinBenchResult RunSkinningBenchmark(int vertexCount, int weightsPerVertex, int frames)
    {
        const int boneCount = 32;
        var bw = new BoneWeights4[vertexCount];
        var pos = new float[vertexCount * 3];
        var norm = new float[vertexCount * 3];
        var tang = new float[vertexCount * 4];
        for (int v = 0; v < vertexCount; v++)
        {
            pos[v * 3] = v * 0.01f;
            norm[v * 3 + 1] = 1f;
            tang[v * 4] = 1f;
            tang[v * 4 + 3] = 1f;
            var idx = new int[weightsPerVertex];
            var w = new float[weightsPerVertex];
            for (int j = 0; j < weightsPerVertex; j++)
            {
                idx[j] = (v + j) % boneCount;
                w[j] = 1f / weightsPerVertex;
            }
            bw[v] = new BoneWeights4 { boneIndex = idx, weight = w };
        }
        var table = Scene3DGpuSkinningWeightTable.FromMeshWeights(bw, vertexCount);
        using var set = new Scene3DGpuSkinningBufferSet(table, pos, norm, tang, boneCount);
        var bones = new Mat4[boneCount];
        Array.Fill(bones, Mat4.CreateRotationY(0.3f));
        var outP = new float[vertexCount * 3];
        var outN = new float[vertexCount * 3];
        var outT = new float[vertexCount * 4];

        // Warmup
        set.EvaluateAndUpload(bones, default, default, default, outP, outN, outT, resetHistory: true);

        long before = GC.GetAllocatedBytesForCurrentThread();
        long ts = Stopwatch.GetTimestamp();
        for (int f = 0; f < frames; f++)
        {
            set.EvaluateAndUpload(bones, default, default, default, outP, outN, outT, resetHistory: false);
        }
        long elapsedTs = Stopwatch.GetTimestamp() - ts;
        long after = GC.GetAllocatedBytesForCurrentThread();
        return new SkinBenchResult(vertexCount, weightsPerVertex, (elapsedTs * 1000.0 / Stopwatch.Frequency) / frames, after - before);
    }

    private static VegBenchResult RunVegetationBenchmark(int instanceCount, int frames)
    {
        var protos = new List<Scene3DVegetationPrototype>
        {
            new(0, Scene3DVegetationKind.Tree, 2f, 40f, 100f, 250f)
        };
        var insts = new List<Scene3DVegetationSourceInstance>(instanceCount);
        for (int i = 0; i < instanceCount; i++)
        {
            insts.Add(new Scene3DVegetationSourceInstance(0, new Vec3(0.5f, 0f, 0.5f), new Vec3((i % 100) - 50f, 0f, 10f + (i / 100) * 1.5f), 0f, 1f, 1f, Vec4.One));
        }
        Span<Vec4> frustum =
        [
            new Vec4(0f, 0f, 1f, -1f),
            new Vec4(0f, 0f, -1f, 300f),
            new Vec4(1f, 0f, 1f, 100f),
            new Vec4(-1f, 0f, 1f, 100f),
            new Vec4(0f, 1f, 1f, 100f),
            new Vec4(0f, -1f, 1f, 100f)
        ];
        var batcher = new Scene3DTerrainVegetationBatcher();
        batcher.BuildVisibleBatches(protos, insts, frustum, Vec3.Zero);

        long before = GC.GetAllocatedBytesForCurrentThread();
        long ts = Stopwatch.GetTimestamp();
        for (int f = 0; f < frames; f++)
        {
            batcher.BuildVisibleBatches(protos, insts, frustum, Vec3.Zero);
        }
        long elapsedTs = Stopwatch.GetTimestamp() - ts;
        long after = GC.GetAllocatedBytesForCurrentThread();
        return new VegBenchResult(instanceCount, batcher.VisibleInstanceCount, (elapsedTs * 1000.0 / Stopwatch.Frequency) / frames, after - before);
    }

    private static void WriteBenchmarkJson(
        int naiveTargets,
        long naiveVramBytes,
        int naiveCopies,
        RenderGraphFrameMetrics graphMetrics,
        long graphSteadyAllocBytes,
        double graphAvgFrameMs,
        SkinBenchResult skinBench,
        VegBenchResult vegBench)
    {
        string? repoRoot = FindWorktreeRoot();
        if (repoRoot == null) return;
        string dir = Path.Combine(repoRoot, "scratch", "benchmarks", "scene3d-vulkan");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "benchmarks.json");

        var payload = new
        {
            renderGraph1080pRgba16f8Passes = new
            {
                before = new
                {
                    allocatedTransientTargets = naiveTargets,
                    transientVramBytes = naiveVramBytes,
                    transientVramMB = Math.Round(naiveVramBytes / (1024.0 * 1024.0), 2),
                    intermediateFullScreenCopies = naiveCopies
                },
                after = new
                {
                    allocatedTransientTargets = graphMetrics.PhysicalTargetsUsedThisFrame,
                    logicalTransientResources = graphMetrics.LogicalTransientResourceCount,
                    aliasedReuses = graphMetrics.AliasedResourceReuseCount,
                    transientVramBytes = graphMetrics.ActiveTransientVramBytes,
                    transientVramMB = Math.Round(graphMetrics.ActiveTransientVramBytes / (1024.0 * 1024.0), 2),
                    savedVramBytes = graphMetrics.SavedVramBytes,
                    savedVramMB = Math.Round(graphMetrics.SavedVramBytes / (1024.0 * 1024.0), 2),
                    vramReductionPercent = Math.Round(100.0 * graphMetrics.SavedVramBytes / Math.Max(1L, naiveVramBytes), 1),
                    intermediateFullScreenCopies = 0,
                    eliminatedCopies = graphMetrics.EliminatedCopyCount,
                    steadyStateAllocBytesPer100Frames = graphSteadyAllocBytes,
                    avgGraphCompileExecuteMs = Math.Round(graphAvgFrameMs, 4)
                }
            },
            gpuSkinning8Weights4096Verts = new
            {
                vertexCount = skinBench.VertexCount,
                weightsPerVertex = skinBench.WeightsPerVertex,
                avgFrameMs = Math.Round(skinBench.AvgFrameMs, 4),
                steadyStateAllocBytesPer20Frames = skinBench.SteadyStateAllocBytes
            },
            terrainVegetationBatcher12kInstances = new
            {
                totalInstances = vegBench.TotalInstances,
                visibleInstances = vegBench.VisibleInstances,
                avgFrameMs = Math.Round(vegBench.AvgFrameMs, 4),
                steadyStateAllocBytesPer20Frames = vegBench.SteadyStateAllocBytes
            }
        };

        File.WriteAllText(path, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static string? FindWorktreeRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Directory.Build.props")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        return null;
    }

    private static byte[] BuildComputeSpirVWithSpecConstants(uint localX, uint localY, uint localZ)
    {
        var words = new List<uint>
        {
            0x07230203u, // Magic
            0x00010300u, // SPIR-V 1.3
            0u,          // Generator
            20u,         // Bound
            0u           // Schema
        };

        void Emit(uint opcode, params uint[] ops)
        {
            words.Add(((uint)(ops.Length + 1) << 16) | (opcode & 0xFFFFu));
            words.AddRange(ops);
        }

        // OpCapability Shader (1)
        Emit(17, 1);
        // OpMemoryModel Logical(0) GLSL450(1)
        Emit(14, 0, 1);
        // OpEntryPoint GLCompute(5) %4 "main"
        Emit(15, 5, 4, 0x6E69616Du, 0u);
        // OpExecutionMode %4 LocalSize(17) localX localY localZ
        Emit(16, 4, 17, localX, localY, localZ);
        // OpName %10 "kEnableFlag"
        Emit(5, 10, 0x616E456Bu, 0x00656C62u);
        // OpDecorate %10 SpecId(1) 0
        Emit(71, 10, 1, 0);
        // OpDecorate %11 SpecId(1) 1
        Emit(71, 11, 1, 1);
        // OpDecorate %12 SpecId(1) 2
        Emit(71, 12, 1, 2);

        // Types: %1 = void, %2 = func()->void, %6 = bool, %7 = int32 (signed=1), %8 = float32
        Emit(19, 1);
        Emit(33, 2, 1);
        Emit(20, 6);
        Emit(21, 7, 32, 1);
        Emit(22, 8, 32);

        // Specialization constants:
        // %10 = OpSpecConstantTrue %6 (SpecId 0, default true)
        Emit(48, 6, 10);
        // %11 = OpSpecConstant %7 4 (SpecId 1, default 4)
        Emit(50, 7, 11, 4u);
        // %12 = OpSpecConstant %8 1.5f (SpecId 2, default 1.5f)
        Emit(50, 8, 12, BitConverter.SingleToUInt32Bits(1.5f));

        // %4 = OpFunction %1 None %2
        Emit(54, 1, 4, 0, 2);
        // %5 = OpLabel
        Emit(248, 5);
        // OpReturn
        Emit(253);
        // OpFunctionEnd
        Emit(56);

        var bytes = new byte[words.Count * 4];
        MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(words)).CopyTo(bytes);
        return bytes;
    }

    private static byte[] BuildSyntheticDxbcCompute(uint tx, uint ty, uint tz, bool includeUavCounterSlot0)
    {
        var shexWords = new List<uint>
        {
            0x00050050u, // cs_5_0
            0u           // placeholder word count
        };

        // dcl_thread_group (opcode 155, length 4)
        shexWords.Add((4u << 24) | 155u);
        shexWords.Add(tx);
        shexWords.Add(ty);
        shexWords.Add(tz);

        if (includeUavCounterSlot0)
        {
            // dcl_uav_structured (opcode 165, length 4, HasOrderPreservingCounter = bit 23)
            shexWords.Add((4u << 24) | (1u << 23) | 165u);
            shexWords.Add(0x00100000u);
            shexWords.Add(0u); // slot u0
            shexWords.Add(16u); // stride
        }

        // ret (opcode 62, length 1)
        shexWords.Add((1u << 24) | 62u);
        shexWords[1] = (uint)shexWords.Count;

        int shexLen = shexWords.Count * 4;
        int totalLen = 32 + 4 + 8 + shexLen;
        var buf = new byte[totalLen];
        "DXBC"u8.CopyTo(buf);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(24), (uint)totalLen);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(28), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(32), 36u);
        "SHEX"u8.CopyTo(buf.AsSpan(36));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(40), (uint)shexLen);
        MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(shexWords)).CopyTo(buf.AsSpan(44));
        return buf;
    }

    private static byte[] BuildSyntheticDxilContainer()
    {
        byte[] dxilBody = new byte[16];
        int totalLen = 32 + 4 + 8 + dxilBody.Length;
        var buf = new byte[totalLen];
        "DXBC"u8.CopyTo(buf);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(24), (uint)totalLen);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(28), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(32), 36u);
        "DXIL"u8.CopyTo(buf.AsSpan(36));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(40), (uint)dxilBody.Length);
        return buf;
    }

    private static byte[] BuildMetalComputeBlob(string source)
    {
        var text = Encoding.UTF8.GetBytes(source);
        var buf = new byte[4 + text.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, 0xF00DCAFEu);
        text.CopyTo(buf, 4);
        return buf;
    }

    private static byte[] SerializeComputeVariantsLegacy(
        bool hasBuiltinSamplers,
        bool hasThreadGroupArray,
        bool hasResourcesResolved,
        (ComputeShaderRenderer Renderer, int Level, string KernelName, byte[] Code, uint[] Threads, bool Resolved)[] variants)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(variants.Length);
        foreach (var v in variants)
        {
            bw.Write((int)v.Renderer);
            bw.Write(v.Level);
            bw.Write(1); // 1 kernel
            WriteAlignedString(bw, v.KernelName);

            // cbs (1)
            bw.Write(1);
            WriteResource(bw, "$Globals", "$Globals", 0, -1, -1);
            // textures (1)
            bw.Write(1);
            WriteResource(bw, "_InputTex", "_InputTex", 0, 0, (int)ShaderPreviewTextureDimension.Texture2D);
            // builtinSamplers
            if (hasBuiltinSamplers)
            {
                bw.Write(0);
            }
            // inBuffers (1 indirect args buffer)
            bw.Write(1);
            WriteResource(bw, "_DispatchIndirectArgs", "_DispatchIndirectArgs", 1, -1, -1);
            // outBuffers (1 append/counter RWStructuredBuffer)
            bw.Write(1);
            WriteResource(bw, "_AppendParticles", "_AppendParticles", 0, 1, -1);

            // code
            bw.Write(v.Code.Length);
            bw.Write(v.Code);
            Align4(bw);

            // threads
            if (hasThreadGroupArray)
            {
                bw.Write(v.Threads.Length);
                foreach (uint t in v.Threads) bw.Write(t);
            }

            // constantBuffers (1)
            bw.Write(1);
            WriteAlignedString(bw, "$Globals");
            bw.Write(16);
            bw.Write(1); // 1 param
            WriteAlignedString(bw, "_DeltaTime");
            bw.Write(0); // type float
            bw.Write(0); // offset
            bw.Write(0); // arraySize
            bw.Write(1); // rows
            bw.Write(1); // cols

            if (hasResourcesResolved)
            {
                bw.Write(v.Resolved);
                Align4(bw);
            }
        }
        return ms.ToArray();
    }

    private static byte[] SerializeComputeVariants2020Plus(
        bool is2021_1OrUp,
        bool is2022_1OrUp,
        bool is6000_3OrUp,
        (ComputeShaderRenderer Renderer, int Level, string KernelName, byte[] Code, uint[] Threads, string[] Keywords)[] variants)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(variants.Length);
        foreach (var v in variants)
        {
            bw.Write((int)v.Renderer);
            bw.Write(v.Level);
            bw.Write(1); // 1 kernel parent
            WriteAlignedString(bw, v.KernelName);
            bw.Write(1); // 1 unique variant

            if (!is2022_1OrUp)
            {
                WriteAlignedString(bw, string.Join(" ", v.Keywords)); // cacheKey
            }

            // cbVariantIndices (1 -> constantBuffers[0])
            bw.Write(1);
            bw.Write(0u);

            // cbs (1)
            bw.Write(1);
            WriteResource(bw, "$Globals", "$Globals", 0, -1, -1, is6000_3OrUp);
            // textures (0)
            bw.Write(0);
            // builtinSamplers (0)
            bw.Write(0);
            // inBuffers (1)
            bw.Write(1);
            WriteResource(bw, "_BonePoses", "_BonePoses", 0, -1, -1, is6000_3OrUp);
            // outBuffers (2: RWStructuredBuffer + IndirectArgs)
            bw.Write(2);
            WriteResource(bw, "_OutputVertices", "_OutputVertices", 0, -1, -1, is6000_3OrUp);
            WriteResource(bw, "_DrawIndirectArgs", "_DrawIndirectArgs", 1, -1, -1, is6000_3OrUp);

            // code
            bw.Write(v.Code.Length);
            bw.Write(v.Code);
            Align4(bw);

            // threads
            bw.Write(v.Threads.Length);
            foreach (uint t in v.Threads) bw.Write(t);

            if (is2021_1OrUp)
            {
                bw.Write(0L); // requirements
            }

            if (is2022_1OrUp)
            {
                // variantIndices (pair<string, uint32>[])
                bw.Write(1);
                WriteAlignedString(bw, string.Join(" ", v.Keywords));
                bw.Write(0u);
                // globalKeywords
                bw.Write(v.Keywords.Length);
                foreach (string kw in v.Keywords) WriteAlignedString(bw, kw);
                // localKeywords
                bw.Write(0);
                // dynamicKeywords
                bw.Write(0);
            }
            else
            {
                // validKeywords
                bw.Write(v.Keywords.Length);
                foreach (string kw in v.Keywords) WriteAlignedString(bw, kw);
                // invalidKeywords
                bw.Write(0);
            }

            // constantBuffers (1) - never contains structs in any Unity version
            bw.Write(1);
            WriteAlignedString(bw, "$Globals");
            bw.Write(64);
            bw.Write(1);
            WriteAlignedString(bw, "_VertexCount");
            bw.Write(1); // int
            bw.Write(0);
            bw.Write(0);
            bw.Write(1);
            bw.Write(1);

            // resourcesResolved
            bw.Write(true);
            Align4(bw);
        }
        return ms.ToArray();
    }

    private static void WriteResource(BinaryWriter bw, string name, string genName, int slot, int secondary, int dim, bool includeResType = false)
    {
        WriteAlignedString(bw, name);
        WriteAlignedString(bw, genName);
        bw.Write(slot);
        bw.Write(secondary);
        bw.Write(dim);
        if (includeResType)
        {
            bw.Write(0);
        }
    }

    private static void WriteAlignedString(BinaryWriter bw, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        bw.Write(bytes.Length);
        bw.Write(bytes);
        Align4(bw);
    }

    private static void Align4(BinaryWriter bw)
    {
        long rem = bw.BaseStream.Position & 3L;
        if (rem != 0)
        {
            for (long i = 0; i < 4 - rem; i++) bw.Write((byte)0);
        }
    }

    private sealed class CountingMockPreviewDevice : IShaderPreviewDevice
    {
        private int _nextId = 1;
        public int CreatedTextures { get; private set; }
        public int ReleasedTextures { get; private set; }
        public int CreatedBuffers { get; private set; }
        public int UpdatedBuffers { get; private set; }
        public int CopyColorCalls { get; private set; }

        public string BackendName => "MockPreviewDevice";
        public ShaderPreviewBackendKind BackendKind => ShaderPreviewBackendKind.Direct3D11;
        public PreviewDeviceCapabilities Capabilities { get; } = new(
            SupportsCompute: true,
            SupportsAppendBuffer: true,
            SupportsVertexRenderTargetArrayIndex: true,
            SupportsClipControlZeroToOne: true,
            SupportsS3tc: true,
            SupportsRgtc: true,
            SupportsBptc: true,
            MaxMsaaSamples: 4,
            IsSoftwareRenderer: true);

        public IDisposable EnterContextScope() => DummyDisposable.Instance;
        public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind kind, bool mutable = false, int structureStride = 0)
        {
            CreatedBuffers++;
            return new GpuBufferHandle(_nextId++);
        }
        public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data) => UpdatedBuffers++;
        public void DestroyBuffer(GpuBufferHandle buffer) { }

        public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride) => new(_nextId++);
        public void DestroyComputeBuffer(GpuComputeBufferHandle buffer) { }

        public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride) => new(_nextId++);

        public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default, ReadOnlySpan<PreviewTextureSubresource> subresources = default)
        {
            CreatedTextures++;
            return new GpuTextureHandle(_nextId++);
        }
        public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0) { }
        public void DestroyTexture(GpuTextureHandle texture) => ReleasedTextures++;

        public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc) => new(_nextId++);
        public void DestroySampler(GpuSamplerHandle sampler) { }

        public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc) => new(_nextId++);
        public void DestroyGraphicsPipeline(GpuGraphicsPipelineHandle pipeline) { }

        public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc) => new(_nextId++);

        public void SetRenderPass(PreviewRenderPassDesc desc) { }
        public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology) { }
        public void SetTopology(PreviewPrimitiveTopology topology) { }
        public void SetConstantBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) { }
        public void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture) { }
        public void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer) { }
        public void ClearBindings() { }
        public void ClearFrame(GpuTextureHandle colorTarget, GpuTextureHandle depthTarget, int size, bool showBackgroundPattern, float background = 0.18f, float depthValue = 1f) { }
        public void ClearColor(GpuTextureHandle target, Vec4 color) { }
        public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false) { }
        public void ClearComputeOutput(GpuComputeBufferHandle buffer) { }
        public void ClearComputeOutput(GpuTextureHandle texture) { }
        public void DrawIndexed(int indexCount, int startIndex = 0) { }
        public void DrawVertices(int vertexCount) { }
        public void DrawAppendPoints(GpuAppendBufferHandle appendBuffer) { }
        public void BindComputePipeline(GpuComputePipelineHandle pipeline) { }
        public void SetComputeOutput(int slot, GpuTextureHandle texture) { }
        public void SetComputeOutput(int slot, GpuComputeBufferHandle buffer) { }
        public void Dispatch(uint groupsX, uint groupsY, uint groupsZ) { }
        public void CopyColor(GpuTextureHandle source, GpuTextureHandle destination, bool resolveMultisample) => CopyColorCalls++;
        public void CopySubresource(GpuTextureHandle source, int sourceMip, int sourceSlice, GpuTextureHandle destination, int destinationMip, int destinationSlice) { }
        public void RequireMultisampling(PreviewTextureFormat format, int sampleCount) { }
        public void RequireVertexRenderTargetArrayIndex() { }
        public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format) => Array.Empty<byte>();
        public void Flush() { }
        public void Dispose() { }

        private sealed class DummyDisposable : IDisposable
        {
            public static readonly DummyDisposable Instance = new();
            public void Dispose() { }
        }
    }
}
