using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using AssetStudio.AnimationExport;
using Xunit;

namespace AssetStudio.Tests;

public sealed class AnimationClipExportPipelineTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("animation-export-");

    public void Dispose() => root.Delete(recursive: true);

    [Theory]
    [InlineData(false, "70EA64A18FB78CEFC53933410823964182E29DEF3FAFB5C055ACE133A8954B7E")]
    [InlineData(true, "93215916B6FD288A086CDE5869DFECF820E1713D6F9924524AA830C303B5B5AD")]
    public void NativeYamlMatchesReferenceBytes(bool sampled, string referenceDigest)
    {
        var clip = sampled ? MuscleSample() : NativeSample();
        string file = Path.Combine(root.FullName, "native.anim");
        Assert.True(AssetExportHelper.ExportAnimationClipToFile(clip, file, new() { [7] = "Hero/Face" },
            new() { [11] = "blendShape.Smile" }));

        // Reference digests from the original exporter. Normalize platform line endings only.
        byte[] bytes = File.ReadAllBytes(file);
        Assert.False(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble));
        string yaml = Encoding.UTF8.GetString(bytes).Replace("\r\n", "\n");
        Assert.Equal(referenceDigest, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(yaml))));
    }

    [Theory]
    [InlineData(0.25f, 1)]
    [InlineData(1.75f, 2)]
    public void BindingsKeepSharedHumanoidSlotsAndConstantEndpoints(float stop, int passes)
    {
        var clip = MuscleSample();
        clip.m_MuscleClip!.m_StopTime = stop;
        var curves = UnityAnimationCurves.Convert(clip, new() { [7] = "Hero/Face" }, new() { [11] = "blendShape.Smile" });

        Assert.True(curves.HasGenericRootTransform);
        Assert.True(curves.HasMotionFloatCurves);
        Assert.Equal(new[] { "MotionT.x", "MotionT.y", "RootT.x", "RootT.y", "m_IsActive", "blendShape.Smile" },
            curves.Floats.Select(c => c.Attribute));
        Assert.Equal(curves.Floats[0].Keys.ToArray(), curves.Floats[1].Keys.ToArray());
        Assert.Equal(new[] { 0.75f, 1f }, curves.Floats[0].Keys.Select(k => k.Value));
        Assert.Equal(new[] { 0.49f, 0.5f }, curves.Floats[2].Keys.Select(k => k.Value));
        Assert.Equal(new[] { 0f, 1f }, curves.Floats[4].Keys.Select(k => k.Value));
        Assert.Equal(new[] { 0.125f, 0.375f }, Assert.Single(curves.Positions).Keys.Select(k => k.Time));
        foreach (int index in new[] { 3, 5 })
        {
            Assert.Equal(passes, curves.Floats[index].Keys.Count);
            Assert.Equal(0.25f, curves.Floats[index].Keys[0].Time);
            Assert.Equal(stop, curves.Floats[index].Keys[^1].Time);
        }
    }

    [Fact]
    public void ImportedYamlRetainsVersionEncodingRelativePathsAndSteppedVisibility()
    {
        var sample = ImportedSample();
        string inferred = Path.Combine(root.FullName, "inferred.anim");
        string explicitRoot = Path.Combine(root.FullName, "explicit.anim");
        AssetExportHelper.ExportUnityAnimationClip(sample, inferred);
        AssetExportHelper.ExportUnityAnimationClip(sample, explicitRoot, "/Hero/");

        byte[] bytes = File.ReadAllBytes(inferred);
        Assert.Equal(bytes, File.ReadAllBytes(explicitRoot));
        Assert.True(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble));
        string yaml = File.ReadAllText(inferred);
        Assert.Contains("serializedVersion: 7", yaml);
        Assert.Contains("value: {x: -1, y: -1, z: 2}", yaml);
        Assert.Contains("path: Arm", yaml);
        Assert.Contains("attribute: blendShape.Smile", yaml);
        Assert.Contains("inSlope: Infinity", yaml);
        Assert.Contains("m_StopTime: 1.25", yaml);
        Assert.Contains("m_HasGenericRootTransform: 1", yaml);
        Assert.Equal("Hero\\Arm", sample.TrackList[1].Path);
        Assert.Equal(1f, sample.TrackList[0].Translations[0].value.X);
    }

    [Fact]
    public void PointerBindingsUseFirstMatchingPathAndIgnoreOtherBindings()
    {
        var clip = NativeSample();
        var first = clip.m_ClipBindingConstant!.genericBindings[0];
        clip.m_ClipBindingConstant.genericBindings =
        [
            new GenericBinding { path = first.path, attribute = 4343 },
            first,
            new GenericBinding { path = first.path, attribute = 9999, isPPtrCurve = 1 }
        ];
        string file = Path.Combine(root.FullName, "sprite.anim");
        Assert.True(AssetExportHelper.ExportAnimationClipToFile(clip, file, [], []));
        string yaml = File.ReadAllText(file);
        Assert.Contains("attribute: 1234", yaml);
        Assert.DoesNotContain("attribute: 9999", yaml);
        Assert.DoesNotContain("attribute: 4343", yaml);
        Assert.Contains("customType: 23", yaml);
    }

    [Fact]
    public void InvalidCompressedRotationLeavesNoPartialFileAndDoesNotAffectRetry()
    {
        var clip = NativeSample();
        var values = clip.m_CompressedRotationCurves[0].m_Values;
        var original = values.m_Data;
        values.m_Data = [1];
        string file = Path.Combine(root.FullName, "nested", "retry.anim");
        Assert.Throws<InvalidDataException>(() => AssetExportHelper.ExportAnimationClipToFile(clip, file, [], []));
        Assert.False(File.Exists(file));
        values.m_Data = original;
        Assert.True(AssetExportHelper.ExportAnimationClipToFile(clip, file, [], []));
        Assert.Contains("functionName: \"On:Contact\"", File.ReadAllText(file));
    }

    [Fact]
    public void FailingExportPreservesExistingAnimationFileAndLeavesNoTempFiles()
    {
        var clip = NativeSample();
        var values = clip.m_CompressedRotationCurves[0].m_Values;
        values.m_Data = [1];
        string file = Path.Combine(root.FullName, "existing.anim");
        byte[] sentinel = Encoding.UTF8.GetBytes("existing-valid-animation-content");
        File.WriteAllBytes(file, sentinel);

        Assert.Throws<InvalidDataException>(() => AssetExportHelper.ExportAnimationClipToFile(clip, file, [], []));
        Assert.Equal(sentinel, File.ReadAllBytes(file));
        Assert.Empty(Directory.GetFiles(root.FullName, "*.tmp.*"));
    }

    private static T Bare<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    private static AnimationClip NativeSample()
    {
        var clip = Bare<AnimationClip>();
        clip.m_Name = "Native: Élan #1";
        clip.version = [2022, 3, 0, 1];
        clip.m_SampleRate = 24;
        clip.m_UseHighQualityCurve = true;
        clip.m_WrapMode = 2;
        var packed = Bare<CompressedAnimationCurve>();
        packed.m_Path = "Arm/Hand";
        packed.m_Times = new PackedIntVector { m_NumItems = 2, m_BitSize = 8, m_Data = [25, 50] };
        packed.m_Values = new PackedQuatVector { m_NumItems = 2, m_Data = [3, 8, 4, 3, 5, 8, 7, 6] };
        clip.m_CompressedRotationCurves = [packed];

        var speed = Bare<FloatCurve>();
        speed.path = "Arm/Hand";
        speed.classID = ClassIDType.Animator;
        speed.attribute = "Speed";
        speed.curve = Bare<AnimationCurve<float>>();
        var key = Bare<Keyframe<float>>();
        key.time = 0.25f;
        key.value = 0.12345678f;
        key.inSlope = 1.25f;
        key.outSlope = float.NaN;
        speed.curve.m_Curve = [key];
        clip.m_FloatCurves = [speed];

        var evt = Bare<AnimationEvent>();
        evt.functionName = "On:Contact";
        evt.data = "line\nnext";
        evt.time = 0.75f;
        evt.intParameter = 12;
        evt.floatParameter = 2.5f;
        clip.m_Events = [evt];

        var pointer = new PPtr<AssetStudio.Object>(0, 0, null!);
        clip.m_PPtrCurves = [new PPtrCurve { path = "", classID = 212, attribute = "m_Sprite", curve = [new PPtrKeyframe(0.25f, pointer)] }];
        clip.m_ClipBindingConstant = new AnimationClipBindingConstant
        {
            genericBindings = [new GenericBinding { typeID = ClassIDType.SpriteRenderer, isPPtrCurve = 1, attribute = 1234, customType = 23 }],
            pptrCurveMapping = [pointer]
        };
        return clip;
    }

    private static AnimationClip MuscleSample()
    {
        var clip = Bare<AnimationClip>();
        clip.m_Name = "Motion";
        clip.version = [2022, 3, 0, 1];
        clip.m_SampleRate = 30;
        var stream = Bare<StreamedClip>();
        stream.curveCount = 1;
        static uint Bits(float f) => BitConverter.SingleToUInt32Bits(f);
        stream.data =
        [
            Bits(float.MinValue), 0,
            Bits(0f), 1, 0, Bits(0.5f), Bits(0.3f), Bits(1.25f), Bits(0.75f),
            Bits(0.5f), 1, 0, Bits(0.4f), Bits(0.1f), Bits(2.5f), Bits(1f),
            Bits(float.PositiveInfinity), 0
        ];
        var muscle = Bare<ClipMuscleConstant>();
        muscle.m_Clip = Bare<Clip>();
        muscle.m_Clip.m_StreamedClip = stream;
        muscle.m_Clip.m_DenseClip = new DenseClip
        {
            m_BeginTime = 0.125f, m_SampleRate = 4, m_FrameCount = 2, m_CurveCount = 4,
            m_SampleArray = [1, 2, 3, 0.49f, 4, 5, 6, 0.5f]
        };
        var constant = Bare<ConstantClip>();
        constant.data = [30, 0.875f];
        muscle.m_Clip.m_ConstantClip = constant;
        muscle.m_StartTime = 0.25f;
        muscle.m_StopTime = 1.75f;
        muscle.m_KeepOriginalPositionY = true;
        muscle.m_LoopTime = true;
        muscle.m_IndexArray = [0, 0, -1, -1, -1, -1, -1, 4, 6];
        clip.m_MuscleClip = muscle;
        clip.m_ClipBindingConstant = new AnimationClipBindingConstant
        {
            genericBindings =
            [
                new GenericBinding { typeID = ClassIDType.Animator, customType = 8, attribute = 0 },
                new GenericBinding { typeID = ClassIDType.Transform, attribute = 1 },
                new GenericBinding { typeID = ClassIDType.GameObject, attribute = 2086281974, path = 7 },
                new GenericBinding { typeID = ClassIDType.SkinnedMeshRenderer, attribute = 11, customType = 20, path = 7 }
            ]
        };
        return clip;
    }

    private static ImportedKeyframedAnimation ImportedSample()
    {
        var anim = new ImportedKeyframedAnimation { Name = "Hero:Take", SampleRate = 60 };
        var root = anim.FindTrack("Hero");
        root.Translations.Add(new ImportedKeyframe<Vector3>(0.125f, new Vector3(1f, -1f, 2f)));
        root.Rotations.Add(new ImportedKeyframe<Vector3>(0, Vector3.Zero));
        root.Rotations.Add(new ImportedKeyframe<Vector3>(0.5f, new Vector3(0f, 359f, 0f)));
        var body = anim.FindTrack("Hero\\Arm");
        body.Scalings.Add(new ImportedKeyframe<Vector3>(0.25f, Vector3.One));
        body.FindOrCreateBlendShape("blendShape.Smile").Keyframes.Add(new ImportedKeyframe<float>(1f, 50f));
        body.Visibilities.Add(new ImportedKeyframe<float>(1.25f, 0f, isStepped: true));
        return anim;
    }
}
