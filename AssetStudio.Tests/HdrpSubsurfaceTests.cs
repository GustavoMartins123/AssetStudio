#nullable enable
using System.Collections;
using System.IO;
using System.Runtime.CompilerServices;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Indexing;
using AssetStudio.Models;
using Xunit;
using Vec3 = System.Numerics.Vector3;

namespace AssetStudio.Tests;

public sealed class HdrpSubsurfaceTests
{
    private const ulong Scattering = 1UL << 46;
    private const ulong Mode = 1UL << 47;
    private const ulong Level = 1UL << 48;
    private const ulong Samples = 1UL << 49;

    private static HdrpFrameSettings Pipeline()
    {
        var levels = HdrpFrameSettings.ReadSubsurfaceLevels(new Hashtable
        {
            ["supportSubsurfaceScattering"] = true,
            ["sssSampleBudget"] = new Hashtable { ["m_Values"] = new[] { 17, 41, 83 } }
        });
        var camera = new Hashtable
        {
            ["bitDatas"] = new Hashtable { ["data1"] = Scattering, ["data2"] = 0UL },
            ["sssQualityMode"] = 0, ["sssQualityLevel"] = 1, ["sssCustomSampleBudget"] = 57
        };
        var globals = new Hashtable { ["m_RenderingPathDefaultCameraFrameSettings"] = camera };
        var (d1, d2) = HdrpFrameSettings.ReadGlobalFrameBits(globals, out var quality);
        return new(new(false, false, 0, HdrpGeneration: 17), d1, d2, levels, quality);
    }

    private static Hashtable Camera(ulong mask, int samples = 109) => new()
    {
        ["customRenderingSettings"] = true,
        ["renderingPathCustomFrameSettingsOverrideMask"] = new Hashtable
        {
            ["mask"] = new Hashtable { ["data1"] = mask, ["data2"] = 0UL }
        },
        ["m_RenderingPathCustomFrameSettings"] = new Hashtable
        {
            ["bitDatas"] = new Hashtable { ["data1"] = 0UL, ["data2"] = 0UL },
            ["sssQualityMode"] = 1, ["sssQualityLevel"] = 2, ["sssCustomSampleBudget"] = samples
        }
    };

    [Fact]
    public void CameraQualityAndOverridesSurviveSceneCache()
    {
        var pipeline = Pipeline();
        var globals = pipeline.ForCamera(null);
        Assert.Equal(41, globals.SubsurfaceSampleBudget);
        Assert.Equal(83, pipeline.ForCamera(Camera(Level)).SubsurfaceSampleBudget);
        Assert.Equal(57, pipeline.ForCamera(Camera(Mode)).SubsurfaceSampleBudget);
        Assert.Equal(0, pipeline.ForCamera(Camera(Scattering)).SubsurfaceSampleBudget);
        var active = pipeline.ForCamera(Camera(Mode | Samples));
        Assert.Equal(109, active.SubsurfaceSampleBudget);
        var camera = new Scene3DCameraInfo(new("scene", 1), "SSS", Vec3.Zero, -Vec3.UnitZ, Vec3.UnitY,
            .1f, 100, 60, null, uint.MaxValue, true, true, false, null, null)
        {
            Hdrp = new Scene3DHdrpCameraData(Scene3DHdrpClearColorMode.Sky, default, uint.MaxValue,
                SubsurfaceSampleBudget: active.SubsurfaceSampleBudget)
        };
        var snapshot = new Scene3DPreviewSnapshot
        {
            Environment = new Scene3DEnvironmentInfo { HdrpSettings = globals, Cameras = [camera] }
        };
        var blob = SQLiteProjectIndexCache.SerializeScene3DLayoutBlob(snapshot, out _);
        var restored = SQLiteProjectIndexCache.DeserializeScene3DLayoutBlob(blob, "sss")!;
        Assert.Equal(globals, restored.Environment!.HdrpSettings);
        Assert.Equal(camera.Hdrp, Assert.Single(restored.Environment.Cameras).Hdrp);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StrippedCameraUsesTheSerializedQualityLevels(bool hasAttenuation)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(new byte[5 * sizeof(int)]);
        writer.Write(1); // supportSubsurfaceScattering
        if (hasAttenuation) writer.Write(1);
        writer.Write(3);
        writer.Write(20);
        writer.Write(40);
        writer.Write(80);
        writer.Write(11);
        writer.Write("With3Levels"u8);
        writer.Write((byte)0);
        writer.Write(new byte[6 * sizeof(int)]);
        writer.Write(0);
        writer.Write(2);
        writer.Write(55);
        stream.Position = 0;
        var file = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        file.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
        using var binary = new EndianBinaryReader(stream, EndianType.LittleEndian);
        using var reader = new ObjectReader(binary, file, new ObjectInfo { byteSize = (uint)stream.Length });
        var levels = HdrpFrameSettings.ReadSubsurfaceLevels(reader, hasAttenuation);
        var selection = HdrpFrameSettings.ReadSubsurfaceSelection(reader);
        Assert.Equal(new HdrpSubsurfaceLevels(20, 40, 80), levels);
        Assert.Equal(new HdrpSubsurfaceSelection(0, 2, 55), selection);
        Assert.Equal(80, selection.Resolve(levels!.Value));
        Assert.Equal(stream.Length, reader.Position);
    }

    [Fact]
    public void OpenGlUsesTheOriginalAngleWhenSineOverwritesItsInput()
    {
        var program = DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(
            SceneRendererBuiltinShaders.FullscreenVs, HdrpDeferredLighting.Subsurface.Value, GlslTargetProfile.OpenGl45Core));
        // The diffusion shader emits sincos r0.x, r3.x, r0.x.
        Assert.Matches(@"float (dxbc_angle_\d+) = [^;]+;\s*[^;]+ = sin\(\1\);\s*[^;]+ = cos\(\1\);",
            program.Fragment!.GlslSource);
    }

    [Fact]
    public void InvalidCameraQualityIsRejected()
    {
        var pipeline = Pipeline();
        Assert.Throws<InvalidDataException>(() => pipeline.ForCamera(Camera(Mode | Samples, 0)));
        Assert.Throws<InvalidDataException>(() => (pipeline with { SubsurfaceSelection = null }).ForCamera(null));
        Assert.Throws<InvalidDataException>(() => HdrpFrameSettings.ReadSubsurfaceLevels(new Hashtable
        {
            ["supportSubsurfaceScattering"] = true,
            ["sssSampleBudget"] = new Hashtable { ["m_Values"] = new[] { 20, 40 } }
        }));
    }
}
