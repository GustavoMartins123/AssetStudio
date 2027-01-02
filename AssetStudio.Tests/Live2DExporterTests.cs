#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AssetStudio.CLI;
using AssetStudio.Live2D;
using SkiaSharp;
using Xunit;

namespace AssetStudio.Tests
{
    [Collection("ResourceReaderXorHeuristic")]
    public sealed class Live2DExporterTests
    {
        [Theory]
        [InlineData((byte)1, true, "Cubism 3.0")]
        [InlineData((byte)3, true, "Cubism 4.0")]
        [InlineData((byte)4, true, "Cubism 4.2")]
        [InlineData((byte)5, true, "Cubism 5.0-5.3")]
        [InlineData((byte)9, false, "Unverified Cubism")]
        public void CubismMoc3Parser_IdentifiesVerifiedAndUnverifiedVersions(byte version, bool expectedVerified, string expectedLabelFragment)
        {
            var moc = BuildSyntheticMoc3(version, size: 128);
            Assert.True(CubismMoc3Parser.TryParse(moc, out var header, out var error), error);
            Assert.NotNull(header);
            Assert.Equal(version, header!.FormatVersion);
            Assert.Equal(expectedVerified, header.IsVerifiedVersion);
            Assert.Contains(expectedLabelFragment, header.CubismVersionLabel, StringComparison.Ordinal);
            if (!expectedVerified)
            {
                Assert.False(string.IsNullOrWhiteSpace(header.Warning));
            }
        }

        [Fact]
        public void CubismMotion3Converter_ConvertsLinearBezierSteppedCurvesAndEventsAccurately()
        {
            var clip = (AnimationClip)RuntimeHelpers.GetUninitializedObject(typeof(AnimationClip));
            clip.m_Name = "idle_wave";
            clip.m_SampleRate = 30f;
            clip.m_WrapMode = 2;
            clip.m_FloatCurves = new[]
            {
                CreateFloatCurve("Parameters/ParamAngleX", "Value", new[]
                {
                    MakeKey(0f, 0f, 10f, 10f),      // Linear to (1, 10)
                    MakeKey(1f, 10f, 10f, 0f),      // Bezier to (2, 0) because slope != -10
                    MakeKey(2f, 0f, 0f, float.PositiveInfinity), // Stepped to (3, -5)
                    MakeKey(3f, -5f, 0f, 0f)
                }),
                CreateFloatCurve("Parts/PartArmL", "Opacity", new[]
                {
                    MakeKey(0f, 1f, 0f, 0f),
                    MakeKey(2f, 1f, 0f, 0f)
                })
            };
            clip.m_Events = new[]
            {
                CreateEvent(1.5f, "OnCue", "wave_peak")
            };

            Assert.True(CubismMotion3Converter.TryConvertAnimationClip(clip, null, out var json, out var error), error);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            Assert.Equal(3, root.GetProperty("Version").GetInt32());

            var meta = root.GetProperty("Meta");
            Assert.Equal(3.0, meta.GetProperty("Duration").GetDouble(), 4);
            Assert.Equal(30.0, meta.GetProperty("Fps").GetDouble(), 2);
            Assert.True(meta.GetProperty("Loop").GetBoolean());
            Assert.Equal(2, meta.GetProperty("CurveCount").GetInt32());
            Assert.Equal(4, meta.GetProperty("TotalSegmentCount").GetInt32()); // 3 + 1
            Assert.Equal(8, meta.GetProperty("TotalPointCount").GetInt32());   // (1+1+3+1) + (1+1)
            Assert.Equal(1, meta.GetProperty("UserDataCount").GetInt32());
            Assert.Equal("wave_peak".Length, meta.GetProperty("TotalUserDataSize").GetInt32());

            var curves = root.GetProperty("Curves");
            Assert.Equal("Parameter", curves[0].GetProperty("Target").GetString());
            Assert.Equal("ParamAngleX", curves[0].GetProperty("Id").GetString());
            var segs0 = curves[0].GetProperty("Segments").EnumerateArray().Select(e => e.GetDouble()).ToArray();
            Assert.Equal(0.0, segs0[2]); // Linear segment type 0
            Assert.Equal(1.0, segs0[5]); // Bezier segment type 1
            Assert.Equal(2.0, segs0[12]); // Stepped segment type 2

            Assert.Equal("PartOpacity", curves[1].GetProperty("Target").GetString());
            Assert.Equal("PartArmL", curves[1].GetProperty("Id").GetString());
            Assert.Equal("wave_peak", root.GetProperty("UserData")[0].GetProperty("Value").GetString());
        }

        [Fact]
        public void CubismPhysicsAndExpressionConverter_ProducesValidCubismV3Json()
        {
            var expDict = new Dictionary<string, object?>
            {
                ["FadeInTime"] = 0.25f,
                ["FadeOutTime"] = 0.4f,
                ["Parameters"] = new List<object?>
                {
                    new Dictionary<string, object?> { ["Id"] = "ParamEyeLSmile", ["Value"] = 1.0f, ["Blend"] = 0 },
                    new Dictionary<string, object?> { ["Id"] = "ParamMouthOpenY", ["Value"] = 0.8f, ["Blend"] = 2 }
                }
            };
            Assert.True(CubismPhysicsAndExpressionConverter.TryConvertExpressionDictionary(expDict, out var expJson, out var expErr), expErr);
            using (var doc = JsonDocument.Parse(expJson))
            {
                Assert.Equal("Live2D Expression", doc.RootElement.GetProperty("Type").GetString());
                var ps = doc.RootElement.GetProperty("Parameters");
                Assert.Equal(2, ps.GetArrayLength());
                Assert.Equal("Add", ps[0].GetProperty("Blend").GetString());
                Assert.Equal("Overwrite", ps[1].GetProperty("Blend").GetString());
            }

            var physDict = new Dictionary<string, object?>
            {
                ["Gravity"] = new Dictionary<string, object?> { ["x"] = 0f, ["y"] = -1f },
                ["_rig"] = new Dictionary<string, object?>
                {
                    ["SubRigs"] = new List<object?>
                    {
                        new Dictionary<string, object?>
                        {
                            ["Input"] = new List<object?>
                            {
                                new Dictionary<string, object?> { ["Id"] = "ParamAngleX", ["Weight"] = 80f, ["SourceComponent"] = 0, ["IsInverted"] = false }
                            },
                            ["Output"] = new List<object?>
                            {
                                new Dictionary<string, object?> { ["Id"] = "ParamHairFront", ["ParticleIndex"] = 1, ["AngleScale"] = 15f, ["Weight"] = 100f, ["DestinationType"] = 2 }
                            },
                            ["Particles"] = new List<object?>
                            {
                                new Dictionary<string, object?> { ["InitialPosition"] = new Dictionary<string, object?> { ["x"] = 0f, ["y"] = 0f }, ["Mobility"] = 1f, ["Delay"] = 1f, ["Acceleration"] = 1f, ["Radius"] = 0f },
                                new Dictionary<string, object?> { ["InitialPosition"] = new Dictionary<string, object?> { ["x"] = 0f, ["y"] = 5f }, ["Mobility"] = 0.9f, ["Delay"] = 0.8f, ["Acceleration"] = 1.2f, ["Radius"] = 5f }
                            }
                        }
                    }
                }
            };
            Assert.True(CubismPhysicsAndExpressionConverter.TryConvertPhysicsDictionary(physDict, out var physJson, out var physErr), physErr);
            using (var doc = JsonDocument.Parse(physJson))
            {
                Assert.Equal(3, doc.RootElement.GetProperty("Version").GetInt32());
                var meta = doc.RootElement.GetProperty("Meta");
                Assert.Equal(1, meta.GetProperty("PhysicsSettingCount").GetInt32());
                Assert.Equal(1, meta.GetProperty("TotalInputCount").GetInt32());
                Assert.Equal(1, meta.GetProperty("TotalOutputCount").GetInt32());
                Assert.Equal(2, meta.GetProperty("VertexCount").GetInt32());
            }
        }

        [Fact]
        public void Live2DExporter_ExportsCompleteConsumableModelSetAndReportsMissingComponentsAndUnverifiedVersions()
        {
            var tempDir = Directory.CreateTempSubdirectory("as_live2d_");
            try
            {
                // 1) Complete model set (Cubism 5.3 MOC3 v5 + Texture + Motion + Expression + Physics + Pose)
                var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
                sf.fileName = "live2d_model.assets";

                var mocAsset = CreateTextAsset("avatar.moc3", BuildSyntheticMoc3(version: 5, size: 128), sf, 1);
                var tex = CreateRgbaTexture("texture_00", 8, 8, new SKColor(200, 100, 50, 255), sf, 2);
                var physAsset = CreateTextAsset("avatar.physics3.json", Encoding.UTF8.GetBytes("{\"Version\":3,\"Meta\":{\"PhysicsSettingCount\":0},\"PhysicsSettings\":[]}"), sf, 3);
                var expAsset = CreateTextAsset("smile.exp3.json", Encoding.UTF8.GetBytes("{\"Type\":\"Live2D Expression\",\"Parameters\":[]}"), sf, 4);
                var poseAsset = CreateTextAsset("avatar.pose3.json", Encoding.UTF8.GetBytes("{\"Type\":\"Live2D Pose\",\"Groups\":[]}"), sf, 5);
                var clip = (AnimationClip)RuntimeHelpers.GetUninitializedObject(typeof(AnimationClip));
                clip.m_Name = "breath";
                clip.m_SampleRate = 30f;
                clip.assetsFile = sf;
                clip.m_PathID = 6;
                clip.m_FloatCurves = new[] { CreateFloatCurve("Parameters/ParamBreath", "Value", new[] { MakeKey(0f, 0f, 1f, 1f), MakeKey(1f, 1f, 1f, 1f) }) };
                clip.m_Events = Array.Empty<AnimationEvent>();

                sf.Objects = new List<Object> { mocAsset, tex, physAsset, expAsset, poseAsset, clip };

                string completeOut = Path.Combine(tempDir.FullName, "complete");
                var result = Live2DExporter.ExportModels(new[] { sf }, completeOut);

                Assert.Equal(ExportOutcomeStatus.Completed, result.Report.Status);
                var model = Assert.Single(result.Models);
                Assert.Equal("avatar", model.ModelName);
                Assert.Equal(5, model.Moc3Header!.FormatVersion);
                Assert.True(model.Moc3Header.IsVerifiedVersion);
                Assert.Empty(model.MissingComponents);
                Assert.True(File.Exists(model.Moc3Path));
                Assert.True(File.Exists(model.Model3JsonPath));
                Assert.Single(model.TexturePaths);
                Assert.Single(model.MotionPaths);
                Assert.Single(model.ExpressionPaths);
                Assert.NotNull(model.PhysicsPath);
                Assert.NotNull(model.PosePath);

                using var modelDoc = JsonDocument.Parse(File.ReadAllText(model.Model3JsonPath));
                var refs = modelDoc.RootElement.GetProperty("FileReferences");
                Assert.Equal("avatar.moc3", refs.GetProperty("Moc").GetString());
                Assert.Equal("textures/texture_00.png", refs.GetProperty("Textures")[0].GetString());
                Assert.Equal("avatar.physics3.json", refs.GetProperty("Physics").GetString());
                Assert.Equal("avatar.pose3.json", refs.GetProperty("Pose").GetString());
                Assert.Equal("expressions/smile.exp3.json", refs.GetProperty("Expressions")[0].GetProperty("File").GetString());
                Assert.Equal("motions/breath.motion3.json", refs.GetProperty("Motions").GetProperty("")[0].GetProperty("File").GetString());

                // Verify exported PNG pixels match source texture
                using var exportedBmp = SKBitmap.Decode(model.TexturePaths[0]);
                Assert.NotNull(exportedBmp);
                Assert.Equal(8, exportedBmp!.Width);
                Assert.Equal(new SKColor(200, 100, 50, 255), exportedBmp.GetPixel(0, 0));

                // 2) Minimal model with unverified Cubism version (v9) and missing components -> Partial + explicit diagnostics
                var sfPartial = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
                sfPartial.fileName = "future_model.assets";
                sfPartial.Objects = new List<Object> { CreateTextAsset("future.moc3", BuildSyntheticMoc3(version: 9, size: 128), sfPartial, 10) };

                string partialOut = Path.Combine(tempDir.FullName, "partial");
                var partialRes = Live2DExporter.ExportModels(new[] { sfPartial }, partialOut);
                Assert.Equal(ExportOutcomeStatus.Partial, partialRes.Report.Status);
                var partialModel = Assert.Single(partialRes.Models);
                Assert.False(partialModel.Moc3Header!.IsVerifiedVersion);
                Assert.Contains("Textures", partialModel.MissingComponents);
                Assert.Contains("Physics", partialModel.MissingComponents);
                Assert.Contains("Motions", partialModel.MissingComponents);
                Assert.Contains("Expressions", partialModel.MissingComponents);
                Assert.Contains(partialRes.Report.Diagnostics, d => d.Code == "UnverifiedCubismVersion");
                Assert.Contains(partialRes.Report.Diagnostics, d => d.Code == "Live2DMissingTextures");

                // 3) CLI export-live2d end-to-end with a serialized file containing a .moc3 TextAsset
                var mocBytes = BuildSyntheticMoc3(version: 4, size: 96);
                var cliSf = SyntheticSerializedFile.BuildTextAssets([(1L, "cli_avatar.moc3", Encoding.Latin1.GetString(mocBytes))], out _);
                string cliIn = Path.Combine(tempDir.FullName, "cli_live2d.assets");
                string cliOut = Path.Combine(tempDir.FullName, "cli_out");
                string cliReport = Path.Combine(tempDir.FullName, "cli_report.json");
                File.WriteAllBytes(cliIn, cliSf);

                using var stdout = new StringWriter();
                using var stderr = new StringWriter();
                int exit = CliRunner.Run(["export-live2d", cliIn, "--output", cliOut, "--report", cliReport], stdout, stderr);
                Assert.Equal(CliRunner.ExitPartialFailure, exit); // missing textures -> Partial
                Assert.True(File.Exists(Path.Combine(cliOut, "cli_avatar", "cli_avatar.model3.json")));
                Assert.True(File.Exists(cliReport));
            }
            finally
            {
                tempDir.Delete(recursive: true);
            }
        }

        private static byte[] BuildSyntheticMoc3(byte version, int size)
        {
            var data = new byte[size];
            "MOC3"u8.CopyTo(data);
            data[4] = version;
            data[5] = 0; // little endian
            return data;
        }

        private static TextAsset CreateTextAsset(string name, byte[] script, SerializedFile sf, long pathId)
        {
            var ta = (TextAsset)RuntimeHelpers.GetUninitializedObject(typeof(TextAsset));
            ta.m_Name = name;
            ta.m_Script = script;
            ta.assetsFile = sf;
            ta.m_PathID = pathId;
            return ta;
        }

        private static Texture2D CreateRgbaTexture(string name, int width, int height, SKColor color, SerializedFile sf, long pathId)
        {
            var pixels = new byte[width * height * 4];
            for (int i = 0; i < width * height; i++)
            {
                pixels[i * 4 + 0] = color.Red;
                pixels[i * 4 + 1] = color.Green;
                pixels[i * 4 + 2] = color.Blue;
                pixels[i * 4 + 3] = color.Alpha;
            }
            var tex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
            tex.m_Name = name;
            tex.m_Width = width;
            tex.m_Height = height;
            tex.m_TextureFormat = TextureFormat.RGBA32;
            tex.m_MipCount = 1;
            tex.version = new[] { 2022, 3, 42, 1 };
            tex.platform = BuildTarget.StandaloneWindows64;
            tex.image_data = new ResourceReader(pixels);
            tex.assetsFile = sf;
            tex.m_PathID = pathId;
            return tex;
        }

        private static FloatCurve CreateFloatCurve(string path, string attribute, Keyframe<float>[] keys)
        {
            var ac = (AnimationCurve<float>)RuntimeHelpers.GetUninitializedObject(typeof(AnimationCurve<float>));
            ac.m_Curve = keys;
            var fc = (FloatCurve)RuntimeHelpers.GetUninitializedObject(typeof(FloatCurve));
            fc.path = path;
            fc.attribute = attribute;
            fc.curve = ac;
            return fc;
        }

        private static Keyframe<float> MakeKey(float time, float value, float inSlope, float outSlope)
        {
            var k = (Keyframe<float>)RuntimeHelpers.GetUninitializedObject(typeof(Keyframe<float>));
            k.time = time;
            k.value = value;
            k.inSlope = inSlope;
            k.outSlope = outSlope;
            return k;
        }

        private static AnimationEvent CreateEvent(float time, string fn, string data)
        {
            var ev = (AnimationEvent)RuntimeHelpers.GetUninitializedObject(typeof(AnimationEvent));
            ev.time = time;
            ev.functionName = fn;
            ev.data = data;
            return ev;
        }
    }
}
