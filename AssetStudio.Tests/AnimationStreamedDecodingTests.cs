#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using AssetStudio.Avalonia.Services;
using AssetStudio.Live2D;
using AssetStudio.Modding;
using AssetStudio.SpecializedExport;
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

    [Fact]
    public void StreamedClip_DirectHelpers_AndBindingLookup_BitExactParityWithReadData()
    {
        var streamed = BuildStreamedClip(
            curveCount: 4,
            frames: new (float Time, (int Idx, float C0, float C1, float C2, float C3)[] Keys)[]
            {
                (-3.4028235e38f, new[] { (0, 0f, 0f, 1f, 0.5f), (1, 0f, 0f, 0f, 2f) }),
                (0.0f, new[] { (0, 1.5f, -2.0f, 0.75f, 1.0f), (1, 0f, 0f, 0f, 3f) }),
                (0.5f, new[] { (0, -0.5f, 1.0f, 0.25f, 2.5f), (0, 0f, 0f, 0f, 99f), (1, 0f, 0f, 0f, 5f) }),
                (1.0f, new[] { (0, 0f, 0f, 0f, 4.0f), (1, 0f, 0f, 0f, 6f) }),
                (float.PositiveInfinity, new[] { (0, 0f, 0f, 0f, 4.0f), (1, 0f, 0f, 0f, 6f) }),
            });

        var refFrames = streamed.ReadData();
        Assert.True(streamed.TryValidateFrameLayout(out int frameCount));
        Assert.Equal(refFrames.Count, frameCount);

        var raw = streamed.data;
        int pos = 0;
        for (int f = 0; f < frameCount; f++)
        {
            Assert.True(streamed.TryReadNextFrame(ref pos, out var header));
            Assert.Equal(BitConverter.SingleToInt32Bits(refFrames[f].time), BitConverter.SingleToInt32Bits(header.Time));
            Assert.Equal(refFrames[f].keyList.Length, header.KeyCount);

            for (int k = 0; k < header.KeyCount; k++)
            {
                int kp = header.KeyOffset + k * 5;
                var rk = refFrames[f].keyList[k];
                Assert.Equal(rk.index, unchecked((int)raw[kp]));
                Assert.Equal(BitConverter.SingleToInt32Bits(rk.coeff[0]), BitConverter.SingleToInt32Bits(BitConverter.UInt32BitsToSingle(raw[kp + 1])));
                Assert.Equal(BitConverter.SingleToInt32Bits(rk.coeff[1]), BitConverter.SingleToInt32Bits(BitConverter.UInt32BitsToSingle(raw[kp + 2])));
                Assert.Equal(BitConverter.SingleToInt32Bits(rk.outSlope), BitConverter.SingleToInt32Bits(BitConverter.UInt32BitsToSingle(raw[kp + 3])));
                Assert.Equal(BitConverter.SingleToInt32Bits(rk.value), BitConverter.SingleToInt32Bits(BitConverter.UInt32BitsToSingle(raw[kp + 4])));
            }
        }
        Assert.False(streamed.TryReadNextFrame(ref pos, out _));

        // Direct CalculateNextInSlope matches StreamedCurveKey.CalculateNextInSlope bit-for-bit (cubic + stepped)
        var cubicPrev = refFrames[1].keyList[0];
        var cubicNext = refFrames[2].keyList[0];
        Assert.Equal(
            BitConverter.SingleToInt32Bits(cubicNext.inSlope),
            BitConverter.SingleToInt32Bits(StreamedClip.CalculateNextInSlope(
                cubicPrev.coeff[0], cubicPrev.coeff[1], cubicPrev.outSlope, cubicPrev.value,
                refFrames[2].time - refFrames[1].time, cubicNext.value)));
        var steppedPrev = refFrames[1].keyList[1];
        var steppedNext = refFrames[2].keyList[2];
        Assert.Equal(
            BitConverter.SingleToInt32Bits(steppedNext.inSlope),
            BitConverter.SingleToInt32Bits(StreamedClip.CalculateNextInSlope(
                steppedPrev.coeff[0], steppedPrev.coeff[1], steppedPrev.outSlope, steppedPrev.value,
                refFrames[2].time - refFrames[1].time, steppedNext.value)));

        // Malformed / truncated layout validation fails atomically
        var truncated = CreateUninitialized<StreamedClip>();
        truncated.curveCount = 4;
        truncated.data = streamed.data[..^3];
        Assert.False(truncated.TryValidateFrameLayout(out int badCount));
        Assert.Equal(0, badCount);

        // BindingLookupTable direct array path (small) & binary search fallback path (>262,144 slots, no artificial cap)
        var smallBindings = new AnimationClipBindingConstant
        {
            genericBindings = new[]
            {
                new GenericBinding { path = 1, attribute = 1, typeID = ClassIDType.Transform }, // 0..2
                new GenericBinding { path = 2, attribute = 2, typeID = ClassIDType.Transform }, // 3..6
                new GenericBinding { path = 3, attribute = 99, typeID = ClassIDType.MonoBehaviour }, // 7
            }
        };
        var smallLookup = smallBindings.BuildBindingLookup();
        Assert.Equal(8, smallLookup.TotalSlots);
        Assert.Same(smallBindings.genericBindings[0], smallBindings.FindBinding(2));
        Assert.Same(smallBindings.genericBindings[1], smallBindings.FindBinding(6));
        Assert.Same(smallBindings.genericBindings[2], smallBindings.FindBinding(7));
        Assert.Null(smallBindings.FindBinding(8));
        Assert.Null(smallBindings.FindBinding(-1));

        // >262,144 slots exercises binary search path without artificial limit
        const int largeBindingCount = 90_000;
        var largeArr = new GenericBinding[largeBindingCount];
        for (int i = 0; i < largeBindingCount; i++)
        {
            largeArr[i] = new GenericBinding { path = (uint)(i + 1), attribute = 1, typeID = ClassIDType.Transform }; // width 3 -> 270,000 slots
        }
        var largeBindings = new AnimationClipBindingConstant { genericBindings = largeArr };
        var largeLookup = largeBindings.BuildBindingLookup();
        Assert.Equal(largeBindingCount * 3, largeLookup.TotalSlots);
        Assert.Same(largeArr[0], largeBindings.FindBinding(0));
        Assert.Same(largeArr[45_000], largeBindings.FindBinding(45_000 * 3 + 2));
        Assert.Same(largeArr[largeBindingCount - 1], largeBindings.FindBinding(largeBindingCount * 3 - 1));
        Assert.Null(largeBindings.FindBinding(largeBindingCount * 3));
    }

    [Fact]
    public void ReconstructPPtrCurves_DirectStreamed_BitExactParityWithReadData()
    {
        var sf = CreateSerializedFile("pptr_parity.assets");
        var mappings = new[]
        {
            new PPtr<Object>(0, 1001, sf),
            new PPtr<Object>(0, 1002, sf),
            new PPtr<Object>(0, 1003, sf),
            new PPtr<Object>(0, 1004, sf),
        };

        // Slots:
        // 0..2: Transform Pos (streamed)
        // 3: PPtr sprite curve A (streamed)
        // 4..7: Transform Rot (streamed)
        // 8: PPtr sprite curve B (streamed)
        // 9: PPtr curve C (dense)
        // 10: PPtr curve D (constant)
        var bindings = new[]
        {
            new GenericBinding { path = 10u, attribute = 1u, typeID = ClassIDType.Transform },
            new GenericBinding { path = 20u, attribute = 2015549526u, typeID = ClassIDType.SpriteRenderer, isPPtrCurve = 1 },
            new GenericBinding { path = 30u, attribute = 2u, typeID = ClassIDType.Transform },
            new GenericBinding { path = 40u, attribute = 12345u, typeID = ClassIDType.MonoBehaviour, isPPtrCurve = 1 },
            new GenericBinding { path = 50u, attribute = 2015549526u, typeID = ClassIDType.SpriteRenderer, isPPtrCurve = 1 },
            new GenericBinding { path = 60u, attribute = 2015549526u, typeID = ClassIDType.SpriteRenderer, isPPtrCurve = 1 },
        };

        var streamed = BuildStreamedClip(9, new (float, (int, float, float, float, float)[])[]
        {
            (-3.4e38f, new[]
            {
                (0, 0f, 0f, 0f, 0f), (1, 0f, 0f, 0f, 0f), (2, 0f, 0f, 0f, 0f),
                (3, 0f, 0f, 0f, 0f),
                (4, 0f, 0f, 0f, 0f), (5, 0f, 0f, 0f, 0f), (6, 0f, 0f, 0f, 0f), (7, 0f, 0f, 0f, 1f),
                (8, 0f, 0f, 0f, 1f),
            }),
            (0.25f, new[]
            {
                (3, 0f, 0f, 0f, 2f),
                (8, 0f, 0f, 0f, 3f),
            }),
            (0.75f, new[]
            {
                (0, 0f, 0f, 0f, 1f), (1, 0f, 0f, 0f, 2f), (2, 0f, 0f, 0f, 3f),
                (3, 0f, 0f, 0f, 1f),
                (8, 0f, 0f, 0f, 99f), // out-of-range mapping index ignored
            }),
            (float.PositiveInfinity, new[]
            {
                (3, 0f, 0f, 0f, 3f),
                (8, 0f, 0f, 0f, 0f),
            }),
        });

        var dense = new DenseClip
        {
            m_FrameCount = 2,
            m_CurveCount = 1,
            m_SampleRate = 2f,
            m_BeginTime = 0f,
            m_SampleArray = new[] { 1f, 3f }
        };

        var constant = CreateUninitialized<ConstantClip>();
        constant.data = new[] { 2f };

        var inner = CreateUninitialized<Clip>();
        inner.m_StreamedClip = streamed;
        inner.m_DenseClip = dense;
        inner.m_ConstantClip = constant;

        var muscle = CreateUninitialized<ClipMuscleConstant>();
        muscle.m_Clip = inner;
        muscle.m_StartTime = 0f;
        muscle.m_StopTime = 1.0f;

        var clip = CreateUninitialized<AnimationClip>();
        clip.assetsFile = sf;
        clip.m_Name = "PPtrParityClip";
        clip.m_MuscleClip = muscle;
        clip.m_PPtrCurves = Array.Empty<PPtrCurve>();
        clip.m_ClipBindingConstant = new AnimationClipBindingConstant
        {
            genericBindings = bindings,
            pptrCurveMapping = mappings
        };

        clip.ReconstructPPtrCurves();

        // Build reference PPtr keyframes using StreamedClip.ReadData() oracle
        var refFrames = streamed.ReadData();
        var refMap = new Dictionary<GenericBinding, List<(float Time, long PathId)>>();
        void AddRef(GenericBinding b, float time, float val)
        {
            if (!refMap.TryGetValue(b, out var list))
            {
                refMap[b] = list = new List<(float, long)>();
            }
            int idx = (int)Math.Round(val);
            if (idx >= 0 && idx < mappings.Length)
            {
                list.Add((time < 0f ? 0f : time, mappings[idx].m_PathID));
            }
        }
        for (int f = 0; f < refFrames.Count - 1; f++)
        {
            var fr = refFrames[f];
            for (int c = 0; c < fr.keyList.Length;)
            {
                var b = clip.m_ClipBindingConstant.FindBinding(fr.keyList[c].index);
                if (b == null) { c++; continue; }
                if (b.isPPtrCurve == 1) { AddRef(b, fr.time, fr.keyList[c].value); c++; }
                else { c += AnimationClipBindingConstant.GetBindingCurveWidth(b); }
            }
        }
        AddRef(bindings[4], 0f, 1f);
        AddRef(bindings[4], 0.5f, 3f);
        AddRef(bindings[5], 0f, 2f);
        AddRef(bindings[5], 1f, 2f);

        Assert.Equal(4, clip.m_PPtrCurves.Length);
        var expectedList = refMap.ToList();
        for (int i = 0; i < expectedList.Count; i++)
        {
            var actualCurve = clip.m_PPtrCurves[i];
            var expBinding = expectedList[i].Key;
            var expKeys = expectedList[i].Value;
            Assert.Equal(expBinding.attribute == 2015549526u ? "m_Sprite" : $"unknown_{expBinding.attribute}", actualCurve.attribute);
            Assert.Equal($"path_{expBinding.path}", actualCurve.path);
            Assert.Equal((int)expBinding.typeID, actualCurve.classID);
            Assert.Equal(expKeys.Count, actualCurve.curve.Length);
            for (int k = 0; k < expKeys.Count; k++)
            {
                Assert.Equal(BitConverter.SingleToInt32Bits(expKeys[k].Time), BitConverter.SingleToInt32Bits(actualCurve.curve[k].time));
                Assert.Equal(expKeys[k].PathId, actualCurve.curve[k].value.m_PathID);
            }
        }
    }

    [Fact]
    public void ModelConverter_DirectStreamed_BitExactParityWithReadData()
    {
        var sf = CreateSerializedFile("mc_streamed_parity.assets");
        var rootGo = CreateBasicGameObject(sf, 1, "Root", out var rootTr, null);
        var armGo = CreateBasicGameObject(sf, 2, "Arm", out var armTr, rootTr);
        var faceGo = CreateBasicGameObject(sf, 3, "Face", out _, rootTr);
        var faceMesh = CreateMorphMesh(sf, 50, "FaceMesh", ("Smile", 0f, 1f, 0f));
        var smr = CreateUninitialized<SkinnedMeshRenderer>();
        smr.assetsFile = sf;
        smr.m_PathID = 51;
        smr.m_GameObject = new PPtr<GameObject>(0, faceGo.m_PathID, sf);
        smr.m_Mesh = new PPtr<Mesh>(0, faceMesh.m_PathID, sf);
        smr.m_Materials = Array.Empty<PPtr<Material>>();
        smr.m_Bones = new[] { new PPtr<Transform>(0, armTr.m_PathID, sf) };
        faceGo.m_SkinnedMeshRenderer = smr;
        faceGo.m_Components = faceGo.m_Components.Append(new PPtr<Component>(0, smr.m_PathID, sf)).ToArray();
        sf.AddObject(smr);

        uint armHash = ComputeUnityCrc32("Arm");
        uint faceHash = ComputeUnityCrc32("Face");
        uint smileHash = ComputeUnityCrc32("blendShape.Smile");

        // Slots:
        // 0..2: Arm Position (cubic Hermite)
        // 3..6: Arm Rotation (quaternion)
        // 7..9: Arm Scale (stepped)
        // 10: Face BlendShape Smile
        // 11: Face Visibility (GameObject m_IsActive)
        // 12..13: Unrelated MonoBehaviour curves (must be pre-filtered out)
        var bindings = new[]
        {
            new GenericBinding { path = armHash, attribute = 1u, typeID = ClassIDType.Transform },
            new GenericBinding { path = armHash, attribute = 2u, typeID = ClassIDType.Transform },
            new GenericBinding { path = armHash, attribute = 3u, typeID = ClassIDType.Transform },
            new GenericBinding { path = faceHash, attribute = smileHash, typeID = ClassIDType.SkinnedMeshRenderer },
            new GenericBinding { path = faceHash, attribute = 2086281974u, typeID = ClassIDType.GameObject },
            new GenericBinding { path = 99999u, attribute = 777u, typeID = ClassIDType.MonoBehaviour },
            new GenericBinding { path = 99998u, attribute = 778u, typeID = ClassIDType.MonoBehaviour },
        };

        var streamed = BuildStreamedClip(14, new (float, (int, float, float, float, float)[])[]
        {
            (-3.4e38f, new[] { (0, 0f, 0f, 0f, 99f), (10, 0f, 0f, 0f, 99f) }),
            (0.0f, new[]
            {
                (0, 2f, -3f, 2f, 0f), (1, 0f, 0f, 1f, 0f), (2, 0f, 0f, 0f, 0f),
                (3, 0f, 0f, 0f, 0f), (4, 0f, 0f, 0.5f, 0f), (5, 0f, 0f, 0f, 0f), (6, 0f, 0f, -0.1f, 1f),
                (7, 0f, 0f, 0f, 1f), (8, 0f, 0f, 0f, 1f), (9, 0f, 0f, 0f, 1f),
                (10, -50f, 150f, 0f, 0f),
                (11, 0f, 0f, 0f, 1f),
                (12, 1f, 2f, 3f, 4f), (13, 5f, 6f, 7f, 8f),
            }),
            (0.5f, new[]
            {
                (7, 0f, 0f, 0f, 2f), (8, 0f, 0f, 0f, 2f), (9, 0f, 0f, 0f, 2f),
                (11, 0f, 0f, 0f, 0f),
                (12, 0f, 0f, 0f, 9f),
            }),
            (1.0f, new[]
            {
                (0, 0f, 0f, 0f, 1f), (1, 0f, 0f, 0f, 1f), (2, 0f, 0f, 0f, 0f),
                (3, 0f, 0f, 0f, 0f), (4, 0f, 0f, 0f, 0.5f), (5, 0f, 0f, 0f, 0f), (6, 0f, 0f, 0f, 0.8660254f),
                (10, 0f, 0f, 0f, 100f),
                (11, 0f, 0f, 0f, 1f),
                (12, 0f, 0f, 0f, 10f), (13, 0f, 0f, 0f, 11f),
            }),
            (float.PositiveInfinity, new[] { (0, 0f, 0f, 0f, -99f), (10, 0f, 0f, 0f, -99f) }),
        });

        var inner = CreateUninitialized<Clip>();
        inner.m_StreamedClip = streamed;
        var muscle = CreateUninitialized<ClipMuscleConstant>();
        muscle.m_Clip = inner;
        muscle.m_StartTime = 0f;
        muscle.m_StopTime = 1.0f;

        var clip = CreateUninitialized<AnimationClip>();
        clip.assetsFile = sf;
        clip.m_PathID = 900;
        clip.m_Name = "DirectStreamedAnim";
        clip.m_SampleRate = 30f;
        clip.m_MuscleClip = muscle;
        clip.m_ClipBindingConstant = new AnimationClipBindingConstant { genericBindings = bindings };

        using var mc = new ModelConverter(rootGo, ImageFormat.Png, new[] { clip });
        var anim = Assert.Single(mc.AnimationList);
        Assert.NotEmpty(anim.TrackList);

        // Compare direct ModelConverter output against reference ReadStreamedClipCurves fed with ReadData()
        var refEval = new HumanoidMuscleDecoder.StreamedCurveEvaluator(streamed.ReadData());
        var refAnim = new ImportedKeyframedAnimation { Name = anim.Name, SampleRate = anim.SampleRate, TrackList = new List<ImportedAnimationKeyframedTrack>() };
        var readMethod = typeof(ModelConverter).GetMethod("ReadStreamedClipCurves", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var finalizeMethod = typeof(ModelConverter).GetMethod("FinalizeAnimationTracks", BindingFlags.Static | BindingFlags.NonPublic)!;
        readMethod.Invoke(mc, new object?[] { refAnim, clip, clip.m_ClipBindingConstant, refEval, 14, 30f });
        finalizeMethod.Invoke(null, new object?[] { refAnim });

        Assert.Equal(refAnim.TrackList.Count, anim.TrackList.Count);
        for (int t = 0; t < refAnim.TrackList.Count; t++)
        {
            var rt = refAnim.TrackList[t];
            var at = anim.TrackList[t];
            Assert.Equal(rt.Path, at.Path);
            AssertVector3KeysBitExact(rt.Translations, at.Translations);
            AssertVector3KeysBitExact(rt.Rotations, at.Rotations);
            AssertVector3KeysBitExact(rt.Scalings, at.Scalings);
            AssertFloatKeysBitExact(rt.Visibilities, at.Visibilities);
            Assert.Equal(rt.BlendShapes.Count, at.BlendShapes.Count);
            for (int b = 0; b < rt.BlendShapes.Count; b++)
            {
                Assert.Equal(rt.BlendShapes[b].ChannelName, at.BlendShapes[b].ChannelName);
                AssertFloatKeysBitExact(rt.BlendShapes[b].Keyframes, at.BlendShapes[b].Keyframes);
            }
        }
    }

    [Fact]
    public void AssetExportHelper_AnimExport_DirectStreamedAndStreamWriter_BitExactParityWithReadData()
    {
        var sf = CreateSerializedFile("anim_export_parity.assets");
        uint hipsHash = ComputeUnityCrc32("Hips");
        uint headHash = ComputeUnityCrc32("Hips/Head");
        uint smileHash = ComputeUnityCrc32("blendShape.Smile");

        var bindings = new[]
        {
            new GenericBinding { path = hipsHash, attribute = 1u, typeID = ClassIDType.Transform }, // 0..2
            new GenericBinding { path = hipsHash, attribute = 2u, typeID = ClassIDType.Transform }, // 3..6
            new GenericBinding { path = headHash, attribute = 3u, typeID = ClassIDType.Transform }, // 7..9
            new GenericBinding { path = headHash, attribute = 4u, typeID = ClassIDType.Transform }, // 10..12
            new GenericBinding { path = headHash, attribute = smileHash, typeID = ClassIDType.SkinnedMeshRenderer }, // 13
            new GenericBinding { path = headHash, attribute = 2086281974u, typeID = ClassIDType.GameObject }, // 14
            new GenericBinding { path = 424242u, attribute = 1u, typeID = ClassIDType.Transform }, // 15..17 unknown hash
            new GenericBinding { path = 777u, attribute = 555u, typeID = ClassIDType.MonoBehaviour }, // 18 skipped
            new GenericBinding { path = hipsHash, attribute = 1u, typeID = ClassIDType.Transform }, // 19..21 dense
            new GenericBinding { path = headHash, attribute = 8888u, typeID = ClassIDType.SkinnedMeshRenderer }, // 22 constant unknown morph
        };

        var streamed = BuildStreamedClip(19, new (float, (int, float, float, float, float)[])[]
        {
            (-3.4e38f, new[] { (0, 0f, 0f, 0f, -99f), (1, 0f, 0f, 0f, -99f), (2, 0f, 0f, 0f, -99f) }),
            (0.0f, new[]
            {
                (0, 0f, 0f, 0f, 1.25f), (1, 0f, 0f, 0f, -2.5f), (2, 0f, 0f, 0f, 3.75f),
                (3, 0f, 0f, 0f, 0f), (4, 0f, 0f, 0f, 0.25f), (5, 0f, 0f, 0f, 0f), (6, 0f, 0f, 0f, 0.9682458f),
                (7, 0f, 0f, 0f, 1f), (8, 0f, 0f, 0f, 1.5f), (9, 0f, 0f, 0f, 2f),
                (10, 0f, 0f, 0f, 10f), (11, 0f, 0f, 0f, 20f), (12, 0f, 0f, 0f, 30f),
                (13, 0f, 0f, 0f, 45.5f),
                (14, 0f, 0f, 0f, 0.75f),
                (15, 0f, 0f, 0f, 7f), (16, 0f, 0f, 0f, 8f), (17, 0f, 0f, 0f, 9f),
                (18, 0f, 0f, 0f, 123f),
            }),
            (0.5f, new[]
            {
                (0, 0f, 0f, 0f, 2.5f), (1, 0f, 0f, 0f, -1.25f), (2, 0f, 0f, 0f, 0.125f),
                (13, 0f, 0f, 0f, 100f),
                (14, 0f, 0f, 0f, 0.2f),
            }),
            (float.PositiveInfinity, new[] { (0, 0f, 0f, 0f, 999f), (1, 0f, 0f, 0f, 999f), (2, 0f, 0f, 0f, 999f) }),
        });

        var dense = new DenseClip
        {
            m_FrameCount = 2,
            m_CurveCount = 3,
            m_SampleRate = 4f,
            m_BeginTime = 0.25f,
            m_SampleArray = new[] { 0.1f, 0.2f, 0.3f, 0.4f, 0.5f, 0.6f }
        };

        var constant = CreateUninitialized<ConstantClip>();
        constant.data = new[] { 60f };

        var inner = CreateUninitialized<Clip>();
        inner.m_StreamedClip = streamed;
        inner.m_DenseClip = dense;
        inner.m_ConstantClip = constant;

        var muscle = CreateUninitialized<ClipMuscleConstant>();
        muscle.m_Clip = inner;
        muscle.m_StartTime = 0f;
        muscle.m_StopTime = 1.0f;
        muscle.m_LoopTime = true;

        var clip = CreateUninitialized<AnimationClip>();
        clip.assetsFile = sf;
        clip.m_PathID = 950;
        clip.m_Name = "ExportParity:Clip";
        clip.m_SampleRate = 30f;
        clip.m_MuscleClip = muscle;
        clip.m_ClipBindingConstant = new AnimationClipBindingConstant { genericBindings = bindings };

        var boneHash = new Dictionary<uint, string> { [hipsHash] = "Hips", [headHash] = "Hips/Head" };
        var morphNames = new Dictionary<uint, string> { [smileHash] = "blendShape.Smile" };

        string tempDir = Path.Combine(Path.GetTempPath(), "as_streamed_anim_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string animPath = Path.Combine(tempDir, "parity.anim");
            Assert.True(AssetExportHelper.ExportAnimationClipToFile(clip, animPath, boneHash, morphNames));

            byte[] rawBytes = File.ReadAllBytes(animPath);
            // ExportAnimationClipToFile writes UTF-8 without BOM
            Assert.False(rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF);
            string actualYaml = Encoding.UTF8.GetString(rawBytes);

            // Verify exact ReadData() curves are all present in the streamed YAML output
            var refFrames = streamed.ReadData();
            Assert.Equal(4, refFrames.Count);
            Assert.Contains("m_Name: \"ExportParity:Clip\"", actualYaml, StringComparison.Ordinal);
            Assert.Contains("value: {x: 1.25, y: -2.5, z: 3.75}", actualYaml, StringComparison.Ordinal);
            Assert.Contains("value: {x: 0, y: 0.25, z: 0, w: 0.9682458}", actualYaml, StringComparison.Ordinal);
            Assert.Contains("value: {x: 1, y: 1.5, z: 2}", actualYaml, StringComparison.Ordinal);
            Assert.Contains("value: {x: 10, y: 20, z: 30}", actualYaml, StringComparison.Ordinal);
            Assert.Contains("attribute: blendShape.Smile", actualYaml, StringComparison.Ordinal);
            Assert.Contains("value: 45.5", actualYaml, StringComparison.Ordinal);
            Assert.Contains("attribute: m_IsActive", actualYaml, StringComparison.Ordinal);
            Assert.Contains("path: unknown_424242", actualYaml, StringComparison.Ordinal);
            Assert.Contains("attribute: blendShape.unknown_8888", actualYaml, StringComparison.Ordinal);
            // Sentinel frames (-99 and 999) must NEVER appear
            Assert.DoesNotContain("-99", actualYaml, StringComparison.Ordinal);
            Assert.DoesNotContain("999", actualYaml, StringComparison.Ordinal);

            // Also verify ExportUnityAnimationClip direct StreamWriter path
            var imported = new ImportedKeyframedAnimation
            {
                Name = "ImportedStreamed",
                SampleRate = 60f,
                TrackList = new List<ImportedAnimationKeyframedTrack>
                {
                    new()
                    {
                        Path = "Hero/Hips",
                        Translations = { new ImportedKeyframe<Vector3>(0f, new Vector3(-1f, 2f, 3f)), new ImportedKeyframe<Vector3>(1f, new Vector3(-2f, 4f, 6f)) },
                        Rotations = { new ImportedKeyframe<Vector3>(0f, new Vector3(0f, 0f, 0f)), new ImportedKeyframe<Vector3>(1f, new Vector3(0f, 90f, 0f)) },
                        Scalings = { new ImportedKeyframe<Vector3>(0f, Vector3.One) },
                        Visibilities = { new ImportedKeyframe<float>(0f, 1f, isStepped: true) },
                    }
                }
            };
            string unityAnimPath = Path.Combine(tempDir, "imported.anim");
            AssetExportHelper.ExportUnityAnimationClip(imported, unityAnimPath, rootFrameName: "Hero");
            string importedYaml = File.ReadAllText(unityAnimPath, Encoding.UTF8);
            Assert.Contains("m_Name: ImportedStreamed", importedYaml, StringComparison.Ordinal);
            Assert.Contains("path: Hips", importedYaml, StringComparison.Ordinal);
            Assert.Contains("inSlope: Infinity", importedYaml, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Animation2DExporter_DirectStreamed_BitExactParityWithReadData()
    {
        var sf = CreateSerializedFile("anim2d_parity.assets");
        uint spritePathHash = ComputeUnityCrc32("SpriteRoot/Body");
        uint colorAlphaHash = 304273561u; // m_Color.a

        var bindings = new[]
        {
            new GenericBinding { path = spritePathHash, attribute = 1u, typeID = ClassIDType.Transform }, // 0..2
            new GenericBinding { path = spritePathHash, attribute = 2u, typeID = ClassIDType.Transform }, // 3..6
            new GenericBinding { path = spritePathHash, attribute = colorAlphaHash, typeID = ClassIDType.SpriteRenderer }, // 7
            new GenericBinding { path = spritePathHash, attribute = 3u, typeID = ClassIDType.Transform }, // 8..10 dense
            new GenericBinding { path = spritePathHash, attribute = 555744692u, typeID = ClassIDType.SpriteRenderer }, // 11 constant m_FlipX
        };

        var streamed = BuildStreamedClip(8, new (float, (int, float, float, float, float)[])[]
        {
            // Frame 0 negative time clamped to 0f (matching original Animation2DExporter loop 0..Count-2)
            (-1.0f, new[]
            {
                (0, 0f, 0f, 0f, 1f), (1, 0f, 0f, 0f, 2f), (2, 0f, 0f, 0f, 3f),
                (7, 0f, 0f, 0f, 0.5f),
            }),
            (0.5f, new[]
            {
                (0, 0f, 0f, 0f, 4f), (1, 0f, 0f, 0f, 5f), (2, 0f, 0f, 0f, 6f),
                (3, 0f, 0f, 0f, 0f), (4, 0f, 0f, 0f, 0f), (5, 0f, 0f, 0f, 0.70710677f), (6, 0f, 0f, 0f, 0.70710677f),
                (7, 0f, 0f, 0f, 1.0f),
            }),
            (float.PositiveInfinity, new[]
            {
                (0, 0f, 0f, 0f, 999f), (1, 0f, 0f, 0f, 999f), (2, 0f, 0f, 0f, 999f),
                (7, 0f, 0f, 0f, 999f),
            }),
        });

        var dense = new DenseClip
        {
            m_FrameCount = 2,
            m_CurveCount = 3,
            m_SampleRate = 2f,
            m_BeginTime = 0f,
            m_SampleArray = new[] { 1f, 1f, 1f, 2f, 2f, 1f }
        };

        var constant = CreateUninitialized<ConstantClip>();
        constant.data = new[] { 1f };

        var inner = CreateUninitialized<Clip>();
        inner.m_StreamedClip = streamed;
        inner.m_DenseClip = dense;
        inner.m_ConstantClip = constant;

        var muscle = CreateUninitialized<ClipMuscleConstant>();
        muscle.m_Clip = inner;
        muscle.m_StartTime = 0f;
        muscle.m_StopTime = 1.0f;

        var clip = CreateUninitialized<AnimationClip>();
        clip.assetsFile = sf;
        clip.m_PathID = 960;
        clip.m_Name = "Sprite2DAnim";
        clip.m_SampleRate = 30f;
        clip.m_MuscleClip = muscle;
        clip.m_ClipBindingConstant = new AnimationClipBindingConstant { genericBindings = bindings };

        var lookup = new Dictionary<uint, string> { [spritePathHash] = "SpriteRoot/Body" };
        var doc = Animation2DExporter.ExtractClip(clip, null, lookup);

        // Compare against ReadData() oracle
        var refFrames = streamed.ReadData();
        var refPos = new List<(float T, float X, float Y, float Z)>();
        var refRot = new List<(float T, float X, float Y, float Z, float W)>();
        var refAlpha = new List<(float T, float V)>();
        for (int f = 0; f < refFrames.Count - 1; f++)
        {
            var fr = refFrames[f];
            float t = fr.time < 0f ? 0f : fr.time;
            for (int c = 0; c < fr.keyList.Length;)
            {
                var b = clip.m_ClipBindingConstant.FindBinding(fr.keyList[c].index)!;
                int w = AnimationClipBindingConstant.GetBindingCurveWidth(b);
                if (b.typeID == ClassIDType.Transform && b.attribute == 1 && c + 3 <= fr.keyList.Length)
                    refPos.Add((t, fr.keyList[c].value, fr.keyList[c + 1].value, fr.keyList[c + 2].value));
                else if (b.typeID == ClassIDType.Transform && b.attribute == 2 && c + 4 <= fr.keyList.Length)
                    refRot.Add((t, fr.keyList[c].value, fr.keyList[c + 1].value, fr.keyList[c + 2].value, fr.keyList[c + 3].value));
                else if (b.typeID == ClassIDType.SpriteRenderer && b.attribute == colorAlphaHash)
                    refAlpha.Add((t, fr.keyList[c].value));
                c += w;
            }
        }

        var posCurve = Assert.Single(doc.TransformCurves, c => c.Property == "localPosition");
        Assert.Equal(refPos.Count, posCurve.Keyframes.Count);
        for (int i = 0; i < refPos.Count; i++)
        {
            Assert.Equal(BitConverter.SingleToInt32Bits(refPos[i].T), BitConverter.SingleToInt32Bits(posCurve.Keyframes[i].Time));
            Assert.Equal(BitConverter.SingleToInt32Bits(refPos[i].X), BitConverter.SingleToInt32Bits(posCurve.Keyframes[i].X));
            Assert.Equal(BitConverter.SingleToInt32Bits(refPos[i].Y), BitConverter.SingleToInt32Bits(posCurve.Keyframes[i].Y));
            Assert.Equal(BitConverter.SingleToInt32Bits(refPos[i].Z), BitConverter.SingleToInt32Bits(posCurve.Keyframes[i].Z));
        }

        var rotCurve = Assert.Single(doc.TransformCurves, c => c.Property == "localRotation");
        Assert.Equal(refRot.Count, rotCurve.Keyframes.Count);
        Assert.Equal(BitConverter.SingleToInt32Bits(refRot[0].W), BitConverter.SingleToInt32Bits(rotCurve.Keyframes[0].W!.Value));

        var alphaCurve = Assert.Single(doc.PropertyCurves, c => c.Attribute == "m_Color.a");
        Assert.Equal(refAlpha.Count, alphaCurve.Keyframes.Count);
        for (int i = 0; i < refAlpha.Count; i++)
        {
            Assert.Equal(BitConverter.SingleToInt32Bits(refAlpha[i].T), BitConverter.SingleToInt32Bits(alphaCurve.Keyframes[i].Time));
            Assert.Equal(BitConverter.SingleToInt32Bits(refAlpha[i].V), BitConverter.SingleToInt32Bits(alphaCurve.Keyframes[i].Value));
        }
    }

    [Fact]
    public void CubismMotion3Converter_DirectStreamed_BitExactInSlopeOutSlopeParityWithReadData()
    {
        uint angleXHash = ComputeUnityCrc32("Parameters/ParamAngleX");
        uint partBodyHash = ComputeUnityCrc32("Parts/PartBody");
        uint denseParamHash = ComputeUnityCrc32("Parameters/ParamBreath");
        uint constParamHash = ComputeUnityCrc32("Parameters/ParamEyeLOpen");

        // Mix 50 unrelated curves with 2 streamed Cubism curves (indices 0 and 25), 1 dense (index 52), 1 constant (index 53)
        var bindings = new GenericBinding[54];
        for (int i = 0; i < 52; i++)
        {
            bindings[i] = new GenericBinding { path = (uint)(8000 + i), attribute = 1u, typeID = ClassIDType.Transform };
        }
        bindings[0] = new GenericBinding { path = angleXHash, attribute = 1u, typeID = ClassIDType.MonoBehaviour };
        bindings[25] = new GenericBinding { path = partBodyHash, attribute = 1u, typeID = ClassIDType.MonoBehaviour };
        bindings[52] = new GenericBinding { path = denseParamHash, attribute = 1u, typeID = ClassIDType.MonoBehaviour };
        bindings[53] = new GenericBinding { path = constParamHash, attribute = 1u, typeID = ClassIDType.MonoBehaviour };

        // 6 frames (> 3 so ReadData calculates inSlopes on frames 2..4):
        // - cubic curve on index 0 (tests Bezier segments + duplicate index in frame 2)
        // - stepped curve on index 25 (tests c0==c1==c2==0 => PositiveInfinity inSlope => InverseStepped/Stepped)
        // - unrelated curve index 10 present on every frame (must be pre-filtered out)
        var streamed = BuildStreamedClip(52, new (float, (int, float, float, float, float)[])[]
        {
            (0.0f, new[]
            {
                (0, 1.0f, -2.0f, 3.0f, 0.0f),
                (10, 1f, 1f, 1f, 100f),
                (25, 0f, 0f, 0f, 1.0f),
            }),
            (0.25f, new[]
            {
                (0, -1.5f, 2.5f, 0.5f, 0.75f),
                (10, 1f, 1f, 1f, 200f),
                (25, 0f, 0f, 0f, 1.0f),
            }),
            (0.75f, new[]
            {
                // Duplicate curve 0 in same frame: first entry must win for next frame's prev-key tracking!
                (0, 2.0f, -1.0f, 4.0f, 2.0f),
                (0, 0f, 0f, 0f, 2.0f),
                (10, 1f, 1f, 1f, 300f),
                (25, 0f, 0f, 0f, 0.0f),
            }),
            (1.25f, new[]
            {
                (0, 0f, 0f, 1.0f, 3.5f),
                (10, 1f, 1f, 1f, 400f),
                (25, 0f, 0f, 1.0f, 0.5f),
            }),
            (1.75f, new[]
            {
                (0, 0f, 0f, 0f, 4.0f),
                (25, 0f, 0f, 0f, 1.0f),
            }),
            (float.PositiveInfinity, new[]
            {
                (0, 0f, 0f, 0f, 4.0f),
                (25, 0f, 0f, 0f, 1.0f),
            }),
        });

        var dense = new DenseClip
        {
            m_FrameCount = 3,
            m_CurveCount = 1,
            m_SampleRate = 2f,
            m_BeginTime = 0f,
            m_SampleArray = new[] { 0f, 0.5f, 1f }
        };

        var constant = CreateUninitialized<ConstantClip>();
        constant.data = new[] { 1.0f };

        var inner = CreateUninitialized<Clip>();
        inner.m_StreamedClip = streamed;
        inner.m_DenseClip = dense;
        inner.m_ConstantClip = constant;

        var muscle = CreateUninitialized<ClipMuscleConstant>();
        muscle.m_Clip = inner;
        muscle.m_StartTime = 0f;
        muscle.m_StopTime = 1.75f;

        var clip = CreateUninitialized<AnimationClip>();
        clip.m_Name = "CubismParity";
        clip.m_SampleRate = 30f;
        clip.m_MuscleClip = muscle;
        clip.m_ClipBindingConstant = new AnimationClipBindingConstant { genericBindings = bindings };

        var lookup = new Dictionary<uint, string>
        {
            [angleXHash] = "Parameters/ParamAngleX",
            [partBodyHash] = "Parts/PartBody",
            [denseParamHash] = "Parameters/ParamBreath",
            [constParamHash] = "Parameters/ParamEyeLOpen",
        };

        Assert.True(CubismMotion3Converter.TryConvertAnimationClip(clip, lookup, out string actualJson, out string? error), error);

        // Build an equivalent AnimationClip with explicit FloatCurves populated directly from StreamedClip.ReadData()
        // and verify bit-exact JSON equality for the streamed curves!
        var refFrames = streamed.ReadData();
        var refFloatCurves = new List<FloatCurve>();
        foreach (var (curveIdx, path) in new[] { (0, "Parameters/ParamAngleX"), (25, "Parts/PartBody") })
        {
            var keys = new List<Keyframe<float>>();
            foreach (var fr in refFrames)
            {
                if (float.IsInfinity(fr.time) || float.IsNaN(fr.time)) continue;
                foreach (var ck in fr.keyList)
                {
                    if (ck.index != curveIdx) continue;
                    var kf = CreateUninitialized<Keyframe<float>>();
                    kf.time = fr.time;
                    kf.value = ck.value;
                    kf.inSlope = ck.inSlope;
                    kf.outSlope = ck.outSlope;
                    keys.Add(kf);
                }
            }
            var ac = CreateUninitialized<AnimationCurve<float>>();
            ac.m_Curve = keys.ToArray();
            var fc = CreateUninitialized<FloatCurve>();
            fc.path = path;
            fc.attribute = "Value";
            fc.curve = ac;
            refFloatCurves.Add(fc);
        }

        // Test streamed-only clip parity bit-for-bit against FloatCurves built from ReadData()
        var streamedOnlyActualClip = CreateUninitialized<AnimationClip>();
        streamedOnlyActualClip.m_Name = "CubismParity";
        streamedOnlyActualClip.m_SampleRate = 30f;
        var streamedOnlyInner = CreateUninitialized<Clip>();
        streamedOnlyInner.m_StreamedClip = streamed;
        var streamedOnlyMuscle = CreateUninitialized<ClipMuscleConstant>();
        streamedOnlyMuscle.m_Clip = streamedOnlyInner;
        streamedOnlyMuscle.m_StopTime = 1.75f;
        streamedOnlyActualClip.m_MuscleClip = streamedOnlyMuscle;
        streamedOnlyActualClip.m_ClipBindingConstant = new AnimationClipBindingConstant { genericBindings = bindings[..52] };

        var streamedOnlyRefClip = CreateUninitialized<AnimationClip>();
        streamedOnlyRefClip.m_Name = "CubismParity";
        streamedOnlyRefClip.m_SampleRate = 30f;
        streamedOnlyRefClip.m_FloatCurves = refFloatCurves.ToArray();

        Assert.True(CubismMotion3Converter.TryConvertAnimationClip(streamedOnlyActualClip, lookup, out string streamedActualJson, out string? err1), err1);
        Assert.True(CubismMotion3Converter.TryConvertAnimationClip(streamedOnlyRefClip, lookup, out string streamedRefJson, out string? err2), err2);
        Assert.Equal(streamedRefJson, streamedActualJson);

        // Full mixed clip also contains Dense + Constant curves
        Assert.Contains("\"Id\": \"ParamAngleX\"", actualJson, StringComparison.Ordinal);
        Assert.Contains("\"Id\": \"PartBody\"", actualJson, StringComparison.Ordinal);
        Assert.Contains("\"Id\": \"ParamBreath\"", actualJson, StringComparison.Ordinal);
        Assert.Contains("\"Id\": \"ParamEyeLOpen\"", actualJson, StringComparison.Ordinal);
    }

    [Fact]
    public void LargeStreamedClip_DirectDecoding_StaysLowAllocationAndDoesNotPinSourceClip()
    {
        // Build a ~4 MB synthetic StreamedClip (500 curves x 400 interior frames = 200,000 keys)
        // where only 2 curves are targeted by PPtr / Cubism.
        var (pptrCount, cubismJsonLength, allocBytes, weakClip, weakData) = RunLargeSyntheticDecodeAndRelease();
        ForceFullGc();

        Assert.Equal(401, pptrCount);
        Assert.True(cubismJsonLength > 100);
        // ReadData() on a 4 MB uint[] allocates ~25-30 MB (byte[] + 200K StreamedCurveKey + 200K float[4]).
        // Direct streaming with pre-filtering should stay well under 4 MB total for BOTH PPtr and Cubism combined.
        Assert.True(allocBytes < 4 * 1024 * 1024, $"Expected direct streaming alloc < 4 MB, got {allocBytes:N0} bytes.");
        Assert.False(weakClip.IsAlive, "Outputs must not retain AnimationClip.");
        Assert.False(weakData.IsAlive, "Outputs must not retain StreamedClip.data.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (int PPtrKeyCount, int CubismJsonLength, long TotalAllocBytes, WeakReference WeakClip, WeakReference WeakData)
        RunLargeSyntheticDecodeAndRelease()
    {
        const int curveCount = 500;
        const int interiorFrames = 400;
        var sf = CreateSerializedFile("large_synth.assets");
        uint paramHash = ComputeUnityCrc32("Parameters/ParamTarget");

        var bindings = new GenericBinding[curveCount];
        for (int i = 0; i < curveCount; i++)
        {
            bindings[i] = new GenericBinding { path = (uint)(10000 + i), attribute = 10u, typeID = ClassIDType.Transform };
        }
        bindings[0] = new GenericBinding { path = paramHash, attribute = 1u, typeID = ClassIDType.MonoBehaviour };
        bindings[1] = new GenericBinding { path = 22222u, attribute = 2015549526u, typeID = ClassIDType.SpriteRenderer, isPPtrCurve = 1 };

        // Build raw uint[] directly (~4 MB)
        int wordsPerFrame = 2 + curveCount * 5;
        int totalFrames = interiorFrames + 2;
        var raw = new uint[totalFrames * wordsPerFrame];
        int w = 0;
        for (int f = 0; f < totalFrames; f++)
        {
            float t = f == 0 ? -3.4e38f : (f == totalFrames - 1 ? float.PositiveInfinity : (f - 1) * 0.01f);
            raw[w++] = BitConverter.SingleToUInt32Bits(t);
            raw[w++] = (uint)curveCount;
            for (int c = 0; c < curveCount; c++)
            {
                raw[w++] = (uint)c;
                raw[w++] = 0u;
                raw[w++] = 0u;
                raw[w++] = BitConverter.SingleToUInt32Bits(c == 0 ? 1.0f : 0f);
                raw[w++] = BitConverter.SingleToUInt32Bits(c == 1 ? (f % 2) : (f * 0.01f));
            }
        }

        var streamed = CreateUninitialized<StreamedClip>();
        streamed.curveCount = curveCount;
        streamed.data = raw;
        var inner = CreateUninitialized<Clip>();
        inner.m_StreamedClip = streamed;
        var muscle = CreateUninitialized<ClipMuscleConstant>();
        muscle.m_Clip = inner;
        muscle.m_StopTime = interiorFrames * 0.01f;

        var clip = CreateUninitialized<AnimationClip>();
        clip.assetsFile = sf;
        clip.m_Name = "LargeSynthClip";
        clip.m_SampleRate = 100f;
        clip.m_MuscleClip = muscle;
        clip.m_PPtrCurves = Array.Empty<PPtrCurve>();
        clip.m_ClipBindingConstant = new AnimationClipBindingConstant
        {
            genericBindings = bindings,
            pptrCurveMapping = new[] { new PPtr<Object>(0, 101, sf), new PPtr<Object>(0, 102, sf) }
        };

        var lookup = new Dictionary<uint, string> { [paramHash] = "Parameters/ParamTarget" };

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        clip.ReconstructPPtrCurves();
        Assert.True(CubismMotion3Converter.TryConvertAnimationClip(clip, lookup, out string motionJson, out string? err), err);
        long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

        int pptrCount = clip.m_PPtrCurves[0].curve.Length;
        return (pptrCount, motionJson.Length, allocDelta, new WeakReference(clip), new WeakReference(raw));
    }

    private static GameObject CreateBasicGameObject(SerializedFile sf, long pathId, string name, out Transform tr, Transform? parent)
    {
        var go = CreateUninitialized<GameObject>();
        go.assetsFile = sf;
        go.m_PathID = pathId;
        go.m_Name = name;
        go.m_IsActive = true;

        tr = CreateUninitialized<Transform>();
        tr.assetsFile = sf;
        tr.m_PathID = pathId + 1000;
        tr.m_GameObject = new PPtr<GameObject>(0, pathId, sf);
        tr.m_LocalPosition = Vector3.Zero;
        tr.m_LocalRotation = new Quaternion(0, 0, 0, 1);
        tr.m_LocalScale = Vector3.One;
        tr.m_Father = parent != null ? new PPtr<Transform>(0, parent.m_PathID, sf) : new PPtr<Transform>(0, 0, sf);
        tr.m_Children = Array.Empty<PPtr<Transform>>();
        go.m_Transform = tr;
        go.m_Components = new[] { new PPtr<Component>(0, tr.m_PathID, sf) };
        sf.AddObject(go);
        sf.AddObject(tr);
        if (parent != null)
        {
            parent.m_Children = parent.m_Children.Append(new PPtr<Transform>(0, tr.m_PathID, sf)).ToArray();
        }

        return go;
    }

    private static void AssertVector3KeysBitExact(List<ImportedKeyframe<Vector3>> expected, List<ImportedKeyframe<Vector3>> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            Assert.Equal(BitConverter.SingleToInt32Bits(expected[i].time), BitConverter.SingleToInt32Bits(actual[i].time));
            Assert.Equal(BitConverter.SingleToInt32Bits(expected[i].value.X), BitConverter.SingleToInt32Bits(actual[i].value.X));
            Assert.Equal(BitConverter.SingleToInt32Bits(expected[i].value.Y), BitConverter.SingleToInt32Bits(actual[i].value.Y));
            Assert.Equal(BitConverter.SingleToInt32Bits(expected[i].value.Z), BitConverter.SingleToInt32Bits(actual[i].value.Z));
            Assert.Equal(expected[i].isStepped, actual[i].isStepped);
        }
    }

    private static void AssertFloatKeysBitExact(List<ImportedKeyframe<float>> expected, List<ImportedKeyframe<float>> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            Assert.Equal(BitConverter.SingleToInt32Bits(expected[i].time), BitConverter.SingleToInt32Bits(actual[i].time));
            Assert.Equal(BitConverter.SingleToInt32Bits(expected[i].value), BitConverter.SingleToInt32Bits(actual[i].value));
            Assert.Equal(expected[i].isStepped, actual[i].isStepped);
        }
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
        typeof(SerializedFile).GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(sf, new object());
        sf.header = new SerializedFileHeader();
        sf.fileName = fileName;
        sf.fullName = fileName;
        sf.originalPath = fileName;
        sf.version = new[] { 2022, 3, 20, 1 };
        sf.Objects = new List<Object>();
        sf.ObjectsDic = new Dictionary<long, Object>();
        sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
        sf.m_Externals = new List<FileIdentifier>();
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
