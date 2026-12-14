#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using AssetStudio.Avalonia.Services;
using AssetStudio.Modding;
using Xunit;

namespace AssetStudio.Tests;

public sealed class AnimationStreamedDecodingTests
{
    [Fact]
    public void StreamedCurveEvaluator_DirectDecode_BitExactParityWithReadData()
    {
        var streamedClip = BuildStreamedClip(
            curveCount: 5,
            frames: new (float Time, (int Idx, float C0, float C1, float C2, float C3)[] Keys)[]
            {
                // Frame 0 sentinel (-3.4e38) must be skipped
                (-3.4028235e38f, new[]
                {
                    (0, 0f, 0f, 0f, 999f),
                    (1, 0f, 0f, 0f, 999f),
                    (2, 0f, 0f, 0f, 999f),
                    (3, 0f, 0f, 0f, 999f),
                }),
                // Negative time clamped to 0.0f
                (-0.25f, new[]
                {
                    (0, 0f, 0f, 0f, 1.5f),
                    (1, 2.0f, -3.0f, 4.0f, 0.25f),
                    (2, 0f, 0f, 0f, 10.0f),
                }),
                // Duplicate timestamp at 0.0f (within 1e-6f of clamped -0.25f): replaces curve 0, adds curve 3, skips non-finite curve 4
                (0.0f, new[]
                {
                    (0, 0f, 0f, 0f, 2.5f),
                    (3, -1.5f, 2.5f, -0.5f, 5.0f),
                    (4, 0f, 0f, 0f, float.NaN),
                }),
                // Out-of-range interior frame times must be skipped identically
                (-2e6f, new[] { (0, 0f, 0f, 0f, -777f) }),
                (2e6f, new[] { (1, 0f, 0f, 0f, 777f) }),
                (float.NaN, new[] { (2, 0f, 0f, 0f, 888f) }),
                // Sparse cubic & stepped interior frames
                (0.5f, new[]
                {
                    (1, -0.75f, 1.25f, -2.0f, 3.5f),
                    (2, 0f, 0f, 0f, 20.0f),
                    (4, 0f, 0f, 0f, float.PositiveInfinity),
                }),
                (1.0f, new[]
                {
                    (0, 0.5f, -1.0f, 1.5f, 4.0f),
                    (1, 0f, 0f, 0f, 1.0f),
                    (3, 0f, 0f, 0f, -2.0f),
                }),
                (1.5f, new[]
                {
                    (0, 0f, 0f, 0f, 6.0f),
                    (2, 0f, 0f, 0f, 30.0f),
                }),
                // Final sentinel (+Infinity) must be skipped
                (float.PositiveInfinity, new[]
                {
                    (0, 0f, 0f, 0f, -999f),
                    (1, 0f, 0f, 0f, -999f),
                    (2, 0f, 0f, 0f, -999f),
                    (3, 0f, 0f, 0f, -999f),
                }),
            });

        var referenceEval = new HumanoidMuscleDecoder.StreamedCurveEvaluator(streamedClip.ReadData());
        var directEval = new HumanoidMuscleDecoder.StreamedCurveEvaluator(streamedClip);
        var filteredEval = new HumanoidMuscleDecoder.StreamedCurveEvaluator(streamedClip, idx => idx == 1 || idx == 3);

        // InteriorTimes must match bit-for-bit (including on filtered evaluator)
        Assert.Equal(referenceEval.InteriorTimes.Count, directEval.InteriorTimes.Count);
        Assert.Equal(referenceEval.InteriorTimes.Count, filteredEval.InteriorTimes.Count);
        for (int i = 0; i < referenceEval.InteriorTimes.Count; i++)
        {
            Assert.Equal(
                BitConverter.SingleToInt32Bits(referenceEval.InteriorTimes[i]),
                BitConverter.SingleToInt32Bits(directEval.InteriorTimes[i]));
            Assert.Equal(
                BitConverter.SingleToInt32Bits(referenceEval.InteriorTimes[i]),
                BitConverter.SingleToInt32Bits(filteredEval.InteriorTimes[i]));
        }

        // Filtered evaluator stores ONLY requested curves
        Assert.Equal(2, filteredEval.CurveCount);
        Assert.False(filteredEval.HasCurve(0));
        Assert.True(filteredEval.HasCurve(1));
        Assert.False(filteredEval.HasCurve(2));
        Assert.True(filteredEval.HasCurve(3));
        Assert.False(filteredEval.HasCurve(4));

        // Curve key lists and evaluation must match bit-for-bit across all curves and timestamps
        float[] sampleTimes = { -0.5f, 0f, 0.1f, 0.25f, 0.4999f, 0.5f, 0.75f, 1.0f, 1.25f, 1.5f, 2.0f };
        for (int curveIdx = 0; curveIdx < 6; curveIdx++)
        {
            bool refHas = referenceEval.TryGetCurveKeys(curveIdx, out var refKeys);
            bool dirHas = directEval.TryGetCurveKeys(curveIdx, out var dirKeys);
            Assert.Equal(refHas, dirHas);

            if (refHas)
            {
                Assert.Equal(refKeys.Count, dirKeys.Count);
                for (int k = 0; k < refKeys.Count; k++)
                {
                    Assert.Equal(BitConverter.SingleToInt32Bits(refKeys[k].Time), BitConverter.SingleToInt32Bits(dirKeys[k].Time));
                    Assert.Equal(BitConverter.SingleToInt32Bits(refKeys[k].Value), BitConverter.SingleToInt32Bits(dirKeys[k].Value));
                    Assert.Equal(BitConverter.SingleToInt32Bits(refKeys[k].C0), BitConverter.SingleToInt32Bits(dirKeys[k].C0));
                    Assert.Equal(BitConverter.SingleToInt32Bits(refKeys[k].C1), BitConverter.SingleToInt32Bits(dirKeys[k].C1));
                    Assert.Equal(BitConverter.SingleToInt32Bits(refKeys[k].C2), BitConverter.SingleToInt32Bits(dirKeys[k].C2));
                    Assert.Equal(BitConverter.SingleToInt32Bits(refKeys[k].C3), BitConverter.SingleToInt32Bits(dirKeys[k].C3));
                    Assert.Equal(refKeys[k].IsStepped, dirKeys[k].IsStepped);
                }
            }

            var singleEval = directEval.CreateSingleCurveEvaluator(curveIdx, defaultValue: -12.5f);
            if (!refHas)
            {
                Assert.Null(singleEval);
            }
            else
            {
                Assert.NotNull(singleEval);
            }

            foreach (var t in sampleTimes)
            {
                bool refOk = referenceEval.TryEvaluate(curveIdx, t, out var refVal, out var refStepped);
                bool dirOk = directEval.TryEvaluate(curveIdx, t, out var dirVal, out var dirStepped);
                Assert.Equal(refOk, dirOk);
                Assert.Equal(refStepped, dirStepped);
                Assert.Equal(BitConverter.SingleToInt32Bits(refVal), BitConverter.SingleToInt32Bits(dirVal));

                if (singleEval != null)
                {
                    float singleVal = singleEval(t);
                    Assert.Equal(BitConverter.SingleToInt32Bits(refVal), BitConverter.SingleToInt32Bits(singleVal));
                }

                if (curveIdx == 1 || curveIdx == 3)
                {
                    bool filOk = filteredEval.TryEvaluate(curveIdx, t, out var filVal, out var filStepped);
                    Assert.Equal(refOk, filOk);
                    Assert.Equal(refStepped, filStepped);
                    Assert.Equal(BitConverter.SingleToInt32Bits(refVal), BitConverter.SingleToInt32Bits(filVal));
                }
            }
        }
    }

    [Fact]
    public void StreamedCurveEvaluator_DirectDecode_HandlesShortAndMalformedBuffersCleanly()
    {
        // Null & empty
        Assert.False(new HumanoidMuscleDecoder.StreamedCurveEvaluator((StreamedClip?)null).HasAnyKeys);

        // Fewer than 3 frames (2 sentinel frames only)
        var twoFrames = BuildStreamedClip(1, new[]
        {
            (-3.4e38f, new[] { (0, 0f, 0f, 0f, 1f) }),
            (float.PositiveInfinity, new[] { (0, 0f, 0f, 0f, 2f) }),
        });
        var twoEval = new HumanoidMuscleDecoder.StreamedCurveEvaluator(twoFrames);
        Assert.False(twoEval.HasAnyKeys);
        Assert.Empty(twoEval.InteriorTimes);

        // Truncated final frame rolls back cleanly without throwing
        var validClip = BuildStreamedClip(1, new[]
        {
            (-3.4e38f, new[] { (0, 0f, 0f, 0f, 1f) }),
            (0.5f, new[] { (0, 0f, 0f, 0f, 5f) }),
            (float.PositiveInfinity, new[] { (0, 0f, 0f, 0f, 2f) }),
        });
        var truncated = CreateUninitialized<StreamedClip>();
        truncated.curveCount = 1;
        truncated.data = validClip.data[..^2];
        var truncEval = new HumanoidMuscleDecoder.StreamedCurveEvaluator(truncated);
        Assert.False(truncEval.HasAnyKeys);
        Assert.Empty(truncEval.InteriorTimes);
    }

    [Fact]
    public void SingleCurveEvaluator_AndBlendShapeExtract_DoNotPinEvaluatorOrClipData()
    {
        // 1. Direct StreamedCurveEvaluator -> CreateSingleCurveEvaluator GC check
        var (directTrack, weakEvaluator) = BuildSingleCurveTrackFromLargeStream();
        ForceFullGc();
        Assert.False(weakEvaluator.IsAlive, "SingleCurveEvaluator must NOT keep StreamedCurveEvaluator alive.");
        Assert.Equal(0f, directTrack.Sample(0f), 4);
        Assert.Equal(50f, directTrack.Sample(0.5f), 4);
        Assert.Equal(100f, directTrack.Sample(1.0f), 4);

        // 2. End-to-end ExtractMuscleClipTracks + Scene3DBlendShapes.ExtractFromClip GC & target-type check
        var (blendShapes, extractedScalarTrack, weakClip, weakStreamData) = ExtractBlendShapeFrom500CurveClip();
        ForceFullGc();

        Assert.False(weakClip.IsAlive, "Retained Scene3DBlendShapes / AnimationScalarTrack must NOT pin AnimationClip.");
        Assert.False(weakStreamData.IsAlive, "Retained Scene3DBlendShapes / AnimationScalarTrack must NOT pin StreamedClip.data.");

        // Verify _evaluateCurve delegate target is the compact SingleCurveEvaluator (no outer closure).
        var evalField = typeof(AnimationScalarTrack).GetField("_evaluateCurve", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(evalField);
        var directDelegate = Assert.IsType<Func<float, float>>(evalField!.GetValue(extractedScalarTrack));
        Assert.IsType<HumanoidMuscleDecoder.StreamedCurveEvaluator.SingleCurveEvaluator>(directDelegate.Target);

        var bsTrack = blendShapes.FindTrack("blendShape.Smile");
        Assert.NotNull(bsTrack);
        var bsDelegate = Assert.IsType<Func<float, float>>(evalField.GetValue(bsTrack));
        Assert.IsType<HumanoidMuscleDecoder.StreamedCurveEvaluator.SingleCurveEvaluator>(bsDelegate.Target);

        // Verify evaluation accuracy after GC
        Assert.Equal(0f, extractedScalarTrack.Sample(0f), 4);
        Assert.Equal(50f, extractedScalarTrack.Sample(0.5f), 4);
        Assert.Equal(100f, extractedScalarTrack.Sample(1.0f), 4);

        var pos = new float[] { 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f };
        blendShapes.Apply(0.5f, pos, null);
        // Smile at weight 50% of +2.0 Y delta => +1.0 Y on vertex 0
        Assert.Equal(1.0f, pos[1], 4);

        // Estimated bytes should be modest (only 1 curve + 3 blendshape vertices), nowhere near 500 curves
        long estBytes = blendShapes.EstimateMemoryBytes();
        Assert.True(estBytes > 0 && estBytes < 64 * 1024, $"Unexpected BlendShapes memory estimate: {estBytes}");
    }

    [Fact]
    public void ExtractMuscleClipTracks_SkipsUnneededStreamedCurvesAndStillExtractsConstantCurves()
    {
        // StreamedClip with 20 curves that don't resolve to any bone/scalar track, plus 1 ConstantClip scalar track.
        var smileHash = ComputeUnityCrc32("blendShape.Smile");
        var bindings = new List<GenericBinding>();
        var frame0 = new List<(int, float, float, float, float)>();
        var frameMid = new List<(int, float, float, float, float)>();
        var frameEnd = new List<(int, float, float, float, float)>();
        for (int i = 0; i < 20; i++)
        {
            bindings.Add(new GenericBinding
            {
                path = (uint)(1000 + i),
                attribute = 1u,
                typeID = ClassIDType.Transform
            });
            for (int c = 0; c < 3; c++)
            {
                int slot = i * 3 + c;
                frame0.Add((slot, 0f, 0f, 0f, 0f));
                frameMid.Add((slot, 0f, 0f, 0f, 1f));
                frameEnd.Add((slot, 0f, 0f, 0f, 2f));
            }
        }

        // Constant curve at slot 60 (streamCount = 60, denseCount = 0)
        bindings.Add(new GenericBinding
        {
            path = 42u,
            attribute = smileHash,
            typeID = ClassIDType.SkinnedMeshRenderer
        });

        var innerClip = CreateUninitialized<Clip>();
        innerClip.m_StreamedClip = BuildStreamedClip(60, new[]
        {
            (-3.4e38f, frame0.ToArray()),
            (0.0f, frame0.ToArray()),
            (0.5f, frameMid.ToArray()),
            (1.0f, frameEnd.ToArray()),
            (float.PositiveInfinity, frameEnd.ToArray()),
        });
        var constClip = CreateUninitialized<ConstantClip>();
        constClip.data = new[] { 75f };
        innerClip.m_ConstantClip = constClip;

        var bindingConst = new AnimationClipBindingConstant { genericBindings = bindings.ToArray() };
        var tracks = new AnimationTrackSet();
        var scalarTrack = new AnimationScalarTrack();

        MeshPreviewAnimationEvaluator.ExtractMuscleClipTracks(
            innerClip,
            bindingConst,
            constantStopTime: 1.0f,
            (GenericBinding _, out int idx) => { idx = -1; return false; },
            static _ => false,
            tracks,
            resolveScalarTrack: b => b.typeID == ClassIDType.SkinnedMeshRenderer && b.attribute == smileHash ? scalarTrack : null);

        Assert.True(scalarTrack.HasSamples);
        Assert.Equal(75f, scalarTrack.Sample(0.5f), 4);
        Assert.Equal(1.0f, scalarTrack.EndTime, 4);
    }

    [Fact]
    public void Scene3DBlendShapes_ExtractFromClipBatch_BitExactParityWithExtractFromClip()
    {
        var sf = CreateSerializedFile("batch_morph.assets");
        var headMesh = CreateMorphMesh(sf, 101, "HeadMesh", ("Smile", 0f, 2f, 0f), ("Blink", 0f, 0f, 1f), ("CheekPuff", 1f, 0f, 0f));
        var bodyMesh = CreateMorphMesh(sf, 102, "BodyMesh", ("Breathe", 0f, 0.5f, 0f));
        var fallbackMesh = CreateMorphMesh(sf, 103, "FallbackMesh", ("Smile", 0f, 3f, 0f), ("Breathe", 0f, 0.25f, 0f));
        var noPathMesh = CreateMorphMesh(sf, 104, "NoPathMesh", ("Smile", 0f, 1.5f, 0f), ("Blink", 0f, 0f, 0.8f));
        var staticOnlyMesh = CreateMorphMesh(sf, 105, "StaticOnlyMesh", ("UnanimatedChannel", 0f, 1f, 0f));
        var emptyMesh = CreateMorphMesh(sf, 106, "EmptyMesh", ("OtherUnanimated", 0f, 1f, 0f));

        string headPath = "Character/Head";
        string bodyPath = "Character/Body";
        uint headPathHash = SemanticGraphService.ComputeUnityBonePathHash(headPath);

        uint smileHash = ComputeUnityCrc32("blendShape.Smile");
        uint blinkHash = ComputeUnityCrc32("blendShape.Blink");
        uint cheekHash = ComputeUnityCrc32("blendShape.CheekPuff");

        // Layout:
        // StreamedClip slots 0..2: unrelated Transform Pos
        // StreamedClip slot 3: Head Smile (cubic curve: 0 -> 100 over [0, 1])
        // DenseClip slot 4 (denseIdx 0): Head Blink (3 frames: 0, 60, 100 at 2 fps)
        // ConstantClip slot 5 (constIdx 0): Head CheekPuff = 40
        // FloatCurve: Character/Body Breathe (0 -> 80 over [0, 1])
        var bindings = new[]
        {
            new GenericBinding { path = 9999u, attribute = 1u, typeID = ClassIDType.Transform }, // slots 0,1,2
            new GenericBinding { path = headPathHash, attribute = smileHash, typeID = ClassIDType.SkinnedMeshRenderer }, // slot 3 (streamed)
            new GenericBinding { path = headPathHash, attribute = blinkHash, typeID = ClassIDType.SkinnedMeshRenderer }, // slot 4 (dense)
            new GenericBinding { path = headPathHash, attribute = cheekHash, typeID = ClassIDType.SkinnedMeshRenderer }, // slot 5 (constant)
        };

        var streamedClip = BuildStreamedClip(4, new[]
        {
            (-3.4e38f, new[] { (0, 0f, 0f, 0f, 0f), (3, 0f, 0f, 0f, 0f) }),
            (0.0f, new[]
            {
                (0, 0f, 0f, 1f, 0f),
                (3, -100f, 200f, 0f, 0f), // smooth cubic: at dt=0.5 -> -12.5 + 50 = 37.5
            }),
            (1.0f, new[]
            {
                (0, 0f, 0f, 0f, 1f),
                (3, 0f, 0f, 0f, 100f),
            }),
            (float.PositiveInfinity, new[] { (0, 0f, 0f, 0f, 1f), (3, 0f, 0f, 0f, 100f) }),
        });

        var denseClip = new DenseClip
        {
            m_FrameCount = 3,
            m_CurveCount = 1,
            m_SampleRate = 2f,
            m_BeginTime = 0f,
            m_SampleArray = new[] { 0f, 60f, 100f }
        };

        var constantClip = CreateUninitialized<ConstantClip>();
        constantClip.data = new[] { 40f };

        var innerClip = CreateUninitialized<Clip>();
        innerClip.m_StreamedClip = streamedClip;
        innerClip.m_DenseClip = denseClip;
        innerClip.m_ConstantClip = constantClip;

        var muscleClip = CreateUninitialized<ClipMuscleConstant>();
        muscleClip.m_Clip = innerClip;
        muscleClip.m_StartTime = 0f;
        muscleClip.m_StopTime = 1.0f;

        var clip = CreateUninitialized<AnimationClip>();
        clip.assetsFile = sf;
        clip.m_PathID = 500;
        clip.m_Name = "MultiPartFacialClip";
        clip.m_SampleRate = 30f;
        clip.m_MuscleClip = muscleClip;
        clip.m_ClipBindingConstant = new AnimationClipBindingConstant { genericBindings = bindings };
        clip.m_FloatCurves = new[]
        {
            CreateBlendShapeFloatCurve(bodyPath, "Breathe", (0f, 0f), (1f, 80f))
        };

        var parts = new (Mesh Mesh, float[]? BaseWeights, string? RendererPath)[]
        {
            (headMesh, null, headPath),
            (bodyMesh, null, bodyPath),
            (fallbackMesh, null, "Character/UnmatchedRenderer"),
            (noPathMesh, null, null),
            (staticOnlyMesh, new[] { 35f }, "Character/StaticOnly"),
            (emptyMesh, null, "Character/NoMorphs"),
        };

        var batchResults = Scene3DBlendShapes.ExtractFromClipBatch(clip, parts);
        Assert.Equal(parts.Length, batchResults.Length);

        for (int p = 0; p < parts.Length; p++)
        {
            var expected = Scene3DBlendShapes.ExtractFromClip(parts[p].Mesh, clip, parts[p].BaseWeights, parts[p].RendererPath);
            var actual = batchResults[p];

            if (expected == null)
            {
                Assert.Null(actual);
                continue;
            }

            Assert.NotNull(actual);
            Assert.Equal(expected.ChannelCount, actual!.ChannelCount);
            Assert.Equal(expected.HasAnimatedWeights, actual.HasAnimatedWeights);
            Assert.Equal(expected.HasBaseWeights, actual.HasBaseWeights);
            Assert.Equal(BitConverter.SingleToInt32Bits(expected.EndTime), BitConverter.SingleToInt32Bits(actual.EndTime));
            Assert.True(actual.EstimateMemoryBytes() > 0);

            for (int step = 0; step <= 10; step++)
            {
                float t = step * 0.1f;

                var expPos = new float[9];
                var actPos = new float[9];
                expected.Apply(t, expPos, null);
                actual.Apply(t, actPos, null);
                for (int k = 0; k < expPos.Length; k++)
                {
                    Assert.Equal(BitConverter.SingleToInt32Bits(expPos[k]), BitConverter.SingleToInt32Bits(actPos[k]));
                }

                var expPos3 = new global::OpenTK.Mathematics.Vector3[3];
                var actPos3 = new global::OpenTK.Mathematics.Vector3[3];
                expected.ApplyAtTimeToVector3(t, expPos3, null);
                actual.ApplyAtTimeToVector3(t, actPos3, null);
                for (int k = 0; k < expPos3.Length; k++)
                {
                    Assert.Equal(BitConverter.SingleToInt32Bits(expPos3[k].X), BitConverter.SingleToInt32Bits(actPos3[k].X));
                    Assert.Equal(BitConverter.SingleToInt32Bits(expPos3[k].Y), BitConverter.SingleToInt32Bits(actPos3[k].Y));
                    Assert.Equal(BitConverter.SingleToInt32Bits(expPos3[k].Z), BitConverter.SingleToInt32Bits(actPos3[k].Z));
                }
            }
        }

        // Verify strict match, fallback match, base-weight-only, and null expectations explicitly
        Assert.NotNull(batchResults[0]);
        Assert.True(batchResults[0]!.HasAnimatedWeights);
        Assert.NotNull(batchResults[1]);
        Assert.True(batchResults[1]!.HasAnimatedWeights);
        Assert.NotNull(batchResults[2]); // fallback matched Smile + Breathe
        Assert.True(batchResults[2]!.HasAnimatedWeights);
        Assert.NotNull(batchResults[3]); // no-path matched Smile + Blink
        Assert.True(batchResults[3]!.HasAnimatedWeights);
        Assert.NotNull(batchResults[4]); // static-only kept for baseWeights
        Assert.False(batchResults[4]!.HasAnimatedWeights);
        Assert.True(batchResults[4]!.HasBaseWeights);
        Assert.Null(batchResults[5]); // no animated weights and no base weights
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (AnimationScalarTrack Track, WeakReference WeakEval) BuildSingleCurveTrackFromLargeStream()
    {
        const int totalCurves = 501;
        const int targetCurve = 500;
        var f0 = new (int, float, float, float, float)[totalCurves];
        var f1 = new (int, float, float, float, float)[totalCurves];
        var f2 = new (int, float, float, float, float)[totalCurves];
        for (int i = 0; i < totalCurves; i++)
        {
            f0[i] = (i, 0f, 0f, 100f, 0f);
            f1[i] = (i, 0f, 0f, 100f, 50f);
            f2[i] = (i, 0f, 0f, 0f, 100f);
        }

        var streamed = BuildStreamedClip(totalCurves, new[]
        {
            (-3.4e38f, f0),
            (0.0f, f0),
            (0.5f, f1),
            (1.0f, f2),
            (float.PositiveInfinity, f2),
        });

        var eval = new HumanoidMuscleDecoder.StreamedCurveEvaluator(streamed);
        var single = eval.CreateSingleCurveEvaluator(targetCurve);
        Assert.NotNull(single);

        var track = new AnimationScalarTrack();
        track.SetCurve(1.0f, single!);
        return (track, new WeakReference(eval));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (Scene3DBlendShapes BlendShapes, AnimationScalarTrack DirectTrack, WeakReference WeakClip, WeakReference WeakData)
        ExtractBlendShapeFrom500CurveClip()
    {
        const int unrelatedCount = 500;
        var sf = CreateSerializedFile("pin_regression.assets");
        var mesh = CreateMorphMesh(sf, 700, "FaceMesh", ("Smile", 0f, 2f, 0f));

        string rendererPath = "Character/Face";
        uint rendererPathHash = SemanticGraphService.ComputeUnityBonePathHash(rendererPath);
        uint smileHash = ComputeUnityCrc32("blendShape.Smile");

        var bindings = new GenericBinding[unrelatedCount + 1];
        var f0 = new (int, float, float, float, float)[unrelatedCount + 1];
        var f1 = new (int, float, float, float, float)[unrelatedCount + 1];
        var f2 = new (int, float, float, float, float)[unrelatedCount + 1];

        for (int i = 0; i < unrelatedCount; i++)
        {
            bindings[i] = new GenericBinding
            {
                path = (uint)(5000 + i),
                attribute = 100u + (uint)i,
                typeID = ClassIDType.MonoBehaviour
            };
            f0[i] = (i, 1f, 2f, 3f, i * 0.1f);
            f1[i] = (i, 1f, 2f, 3f, i * 0.2f);
            f2[i] = (i, 0f, 0f, 0f, i * 0.3f);
        }

        bindings[unrelatedCount] = new GenericBinding
        {
            path = rendererPathHash,
            attribute = smileHash,
            typeID = ClassIDType.SkinnedMeshRenderer
        };
        f0[unrelatedCount] = (unrelatedCount, 0f, 0f, 100f, 0f);
        f1[unrelatedCount] = (unrelatedCount, 0f, 0f, 100f, 50f);
        f2[unrelatedCount] = (unrelatedCount, 0f, 0f, 0f, 100f);

        var streamedClip = BuildStreamedClip((uint)(unrelatedCount + 1), new[]
        {
            (-3.4e38f, f0),
            (0.0f, f0),
            (0.5f, f1),
            (1.0f, f2),
            (float.PositiveInfinity, f2),
        });

        var innerClip = CreateUninitialized<Clip>();
        innerClip.m_StreamedClip = streamedClip;

        var muscleClip = CreateUninitialized<ClipMuscleConstant>();
        muscleClip.m_Clip = innerClip;
        muscleClip.m_StartTime = 0f;
        muscleClip.m_StopTime = 1.0f;

        var clip = CreateUninitialized<AnimationClip>();
        clip.assetsFile = sf;
        clip.m_PathID = 701;
        clip.m_Name = "LargeClipWithOneBlendShape";
        clip.m_SampleRate = 30f;
        clip.m_MuscleClip = muscleClip;
        clip.m_ClipBindingConstant = new AnimationClipBindingConstant { genericBindings = bindings };

        var directTrack = new AnimationScalarTrack();
        MeshPreviewAnimationEvaluator.ExtractMuscleClipTracks(
            innerClip,
            clip.m_ClipBindingConstant,
            1.0f,
            (GenericBinding _, out int idx) => { idx = -1; return false; },
            static _ => false,
            new AnimationTrackSet(),
            resolveScalarTrack: b => b.typeID == ClassIDType.SkinnedMeshRenderer && b.attribute == smileHash ? directTrack : null);

        var blendShapes = Scene3DBlendShapes.ExtractFromClip(mesh, clip, rendererPath: rendererPath);
        Assert.NotNull(blendShapes);

        return (blendShapes!, directTrack, new WeakReference(clip), new WeakReference(streamedClip.data));
    }

    private static void ForceFullGc()
    {
        for (int i = 0; i < 3; i++)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
    }

    private static StreamedClip BuildStreamedClip(
        uint curveCount,
        (float Time, (int Idx, float C0, float C1, float C2, float C3)[] Keys)[] frames)
    {
        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms))
        {
            foreach (var frame in frames)
            {
                bw.Write(frame.Time);
                bw.Write(frame.Keys.Length);
                foreach (var k in frame.Keys)
                {
                    bw.Write(k.Idx);
                    bw.Write(k.C0);
                    bw.Write(k.C1);
                    bw.Write(k.C2);
                    bw.Write(k.C3);
                }
            }
        }

        var bytes = ms.ToArray();
        var words = new uint[bytes.Length / 4];
        Buffer.BlockCopy(bytes, 0, words, 0, bytes.Length);

        var streamed = CreateUninitialized<StreamedClip>();
        streamed.data = words;
        streamed.curveCount = curveCount;
        return streamed;
    }

    private static FloatCurve CreateBlendShapeFloatCurve(string path, string channelName, params (float Time, float Value)[] points)
    {
        var keys = new Keyframe<float>[points.Length];
        for (int i = 0; i < points.Length; i++)
        {
            float slope = 0f;
            if (points.Length > 1)
            {
                int left = Math.Max(0, i - 1);
                int right = Math.Min(points.Length - 1, i + 1);
                float dt = points[right].Time - points[left].Time;
                slope = dt > 0f ? (points[right].Value - points[left].Value) / dt : 0f;
            }

            var k = CreateUninitialized<Keyframe<float>>();
            k.time = points[i].Time;
            k.value = points[i].Value;
            k.inSlope = slope;
            k.outSlope = slope;
            keys[i] = k;
        }

        var curve = CreateUninitialized<AnimationCurve<float>>();
        curve.m_Curve = keys;

        var fc = CreateUninitialized<FloatCurve>();
        fc.path = path;
        fc.attribute = "blendShape." + channelName;
        fc.classID = ClassIDType.SkinnedMeshRenderer;
        fc.curve = curve;
        return fc;
    }

    private static Mesh CreateMorphMesh(
        SerializedFile sf,
        long pathId,
        string name,
        params (string ChannelName, float Dx, float Dy, float Dz)[] channels)
    {
        var mesh = CreateUninitialized<Mesh>();
        mesh.assetsFile = sf;
        mesh.m_PathID = pathId;
        mesh.m_Name = name;
        mesh.type = ClassIDType.Mesh;
        mesh.m_VertexCount = 3;
        mesh.m_Vertices = new[]
        {
            0f, 0f, 0f,
            1f, 0f, 0f,
            0f, 1f, 0f
        };
        mesh.m_Normals = new[]
        {
            0f, 0f, 1f,
            0f, 0f, 1f,
            0f, 0f, 1f
        };
        mesh.m_Indices = new List<uint> { 0, 1, 2 };

        var vertices = new BlendShapeVertex[channels.Length];
        var shapes = new MeshBlendShape[channels.Length];
        var channelDefs = new MeshBlendShapeChannel[channels.Length];
        var fullWeights = new float[channels.Length];

        for (int i = 0; i < channels.Length; i++)
        {
            var v = CreateUninitialized<BlendShapeVertex>();
            v.index = 0;
            v.vertex = new Vector3(channels[i].Dx, channels[i].Dy, channels[i].Dz);
            v.normal = Vector3.Zero;
            v.tangent = Vector3.Zero;
            vertices[i] = v;

            var s = CreateUninitialized<MeshBlendShape>();
            s.firstVertex = (uint)i;
            s.vertexCount = 1;
            s.hasNormals = false;
            s.hasTangents = false;
            shapes[i] = s;

            var c = CreateUninitialized<MeshBlendShapeChannel>();
            c.name = channels[i].ChannelName;
            c.frameIndex = i;
            c.frameCount = 1;
            channelDefs[i] = c;

            fullWeights[i] = 100f;
        }

        var data = CreateUninitialized<BlendShapeData>();
        data.vertices = vertices;
        data.shapes = shapes;
        data.channels = channelDefs;
        data.fullWeights = fullWeights;
        mesh.m_Shapes = data;

        typeof(Mesh).GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, true);
        typeof(Mesh).GetField("m_ProcessLock", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, new object());
        return mesh;
    }

    private static SerializedFile CreateSerializedFile(string fileName)
    {
        var sf = CreateUninitialized<SerializedFile>();
        sf.fileName = fileName;
        sf.fullName = fileName;
        sf.version = new[] { 2022, 3, 20, 1 };
        sf.Objects = new List<Object>();
        sf.ObjectsDic = new Dictionary<long, Object>();
        return sf;
    }

    private static uint ComputeUnityCrc32(string text)
    {
        var crc = new SevenZip.CRC();
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        crc.Update(bytes, 0, (uint)bytes.Length);
        return crc.GetDigest();
    }

    private static T CreateUninitialized<T>() where T : class =>
        (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
}
