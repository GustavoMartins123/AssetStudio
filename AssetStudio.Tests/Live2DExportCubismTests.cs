#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using AssetStudio.CLI;
using AssetStudio.Live2D;
using SkiaSharp;
using Xunit;

namespace AssetStudio.Tests
{
    [Collection("ResourceReaderXorHeuristic")]
    public sealed class Live2DExportCubismTests
    {
        [Theory]
        [InlineData((byte)1, "Cubism 3", "Cubism 3.0", true, false, false, false)]
        [InlineData((byte)2, "Cubism 3", "Cubism 3.3", true, false, false, false)]
        [InlineData((byte)3, "Cubism 4", "Cubism 4.0", true, true, false, false)]
        [InlineData((byte)4, "Cubism 4", "Cubism 4.2", true, true, true, false)]
        [InlineData((byte)5, "Cubism 5", "Cubism 5.0-5.3", true, true, true, true)]
        [InlineData((byte)99, "Unverified", "Unverified Cubism", false, true, true, true)]
        public void Moc3HeaderAndCapabilities_DetectsCubism3Through5AndFlagsUnverifiedVersions(
            byte version,
            string expectedGeneration,
            string expectedLabelFragment,
            bool expectedVerified,
            bool expectedInvertedMasks,
            bool expectedMultiplyScreen,
            bool expectedBlendShapes)
        {
            byte[] moc = BuildHeaderOnlyMoc3(version, size: 128);

            Assert.True(CubismMoc3Parser.TryParse(moc, out var header, out var parseErr), parseErr);
            Assert.NotNull(header);
            Assert.Equal(version, header!.FormatVersion);
            Assert.Equal(expectedVerified, header.IsVerifiedVersion);
            Assert.Contains(expectedLabelFragment, header.CubismVersionLabel, StringComparison.Ordinal);

            Assert.True(Live2DInteractiveEvaluator.TryInspectMoc3Capabilities(moc, out var caps, out var capErr), capErr);
            Assert.NotNull(caps);
            Assert.Equal(expectedGeneration, caps!.CubismGeneration);
            Assert.Equal(expectedVerified, caps.IsVerifiedVersion);
            Assert.Equal(expectedInvertedMasks, caps.SupportsInvertedMasks);
            Assert.Equal(expectedMultiplyScreen, caps.SupportsMultiplyScreenColor);
            Assert.Equal(expectedBlendShapes, caps.SupportsBlendShapes);

            if (!expectedVerified)
            {
                Assert.False(string.IsNullOrWhiteSpace(header.Warning));
                Assert.Contains(caps.Diagnostics, d => d.Contains("99", StringComparison.Ordinal));
            }
            else
            {
                Assert.Null(header.Warning);
            }
        }

        [Fact]
        public void Live2DExporter_DiagnosesTruncatedAndCorruptedMoc3HeadersWithoutSilentOmission()
        {
            var tempDir = Directory.CreateTempSubdirectory("as_l2d_trunc_");
            try
            {
                // 1) Truncated MOC3 binary (< 64 bytes) -> Failed status + Live2DTruncatedMoc3 diagnostic
                var sfTrunc = CreateSerializedFile("truncated.assets");
                byte[] truncatedMoc = new byte[16];
                "MOC3"u8.CopyTo(truncatedMoc);
                truncatedMoc[4] = 5;
                sfTrunc.Objects = new List<Object> { CreateTextAsset("broken_avatar.moc3", truncatedMoc, sfTrunc, 101) };

                var truncResult = Live2DExporter.ExportModels(new[] { sfTrunc }, Path.Combine(tempDir.FullName, "trunc"));
                Assert.Empty(truncResult.Models);
                Assert.Equal(ExportOutcomeStatus.Failed, truncResult.Report.Status);
                Assert.Equal(1, truncResult.Report.FailedCount);
                var truncDiag = Assert.Single(truncResult.Report.Diagnostics, d => d.Code == "Live2DTruncatedMoc3");
                Assert.Equal(ExportDiagnosticSeverity.Error, truncDiag.Severity);
                Assert.Equal(ExportItemOutcome.Failed, truncDiag.Outcome);
                Assert.Equal("broken_avatar", truncDiag.AssetName);
                Assert.Equal(101L, truncDiag.PathId);

                // 2) .moc3-named TextAsset with invalid magic -> Failed status + Live2DInvalidMoc3Header diagnostic
                var sfBadMagic = CreateSerializedFile("bad_magic.assets");
                sfBadMagic.Objects = new List<Object>
                {
                    CreateTextAsset("corrupt_char.moc3", Encoding.ASCII.GetBytes("NOT_A_MOC3_PAYLOAD_DATA"), sfBadMagic, 102)
                };

                var badMagicResult = Live2DExporter.ExportModels(new[] { sfBadMagic }, Path.Combine(tempDir.FullName, "badmagic"));
                Assert.Empty(badMagicResult.Models);
                Assert.Equal(ExportOutcomeStatus.Failed, badMagicResult.Report.Status);
                Assert.Equal(1, badMagicResult.Report.FailedCount);
                Assert.Contains(badMagicResult.Report.Diagnostics, d => d.Code == "Live2DInvalidMoc3Header" && d.PathId == 102L);
            }
            finally
            {
                tempDir.Delete(recursive: true);
            }
        }

        [Fact]
        public void Live2DExporter_FullStructuredCubism5Export_ProducesValidSchemaTexturesCurvesGroupsAndHitAreas()
        {
            var tempDir = Directory.CreateTempSubdirectory("as_l2d_full5_");
            try
            {
                var sf = CreateSerializedFile("cubism5_full.assets");
                byte[] cubism5Moc = BuildSyntheticCubism5Moc3(maxTextureIndex: 2);

                // Provide textures out of order with numeric slots (0, 2, 10) to verify deterministic numeric slot sorting
                var tex10 = CreateRgbaTexture("texture_10", 8, 8, new SKColor(30, 60, 220, 255), sf, 12);
                var tex2 = CreateRgbaTexture("texture_2", 8, 8, new SKColor(40, 200, 90, 255), sf, 11);
                var tex0 = CreateRgbaTexture("texture_0", 8, 8, new SKColor(230, 80, 40, 255), sf, 10);

                var mocAsset = CreateTextAsset("heroine.moc3", cubism5Moc, sf, 1);
                var physAsset = CreateTextAsset("heroine.physics3.json", Encoding.UTF8.GetBytes("""{"Version":3,"Meta":{"PhysicsSettingCount":1,"Fps":60.0},"PhysicsSettings":[]}"""), sf, 2);
                var poseAsset = CreateTextAsset("heroine.pose3.json", Encoding.UTF8.GetBytes("""{"Type":"Live2D Pose","FadeInTime":0.5,"Groups":[[{"Id":"PartArmA","Link":[]}]]}"""), sf, 3);
                var cdiAsset = CreateTextAsset("heroine.cdi3.json", Encoding.UTF8.GetBytes("""{"Version":3,"Parameters":[{"Id":"ParamEyeLOpen","Name":"Eye L Open"},{"Id":"ParamMouthOpenY","Name":"Mouth Open"}],"Parts":[{"Id":"PartHead","Name":"Head"}]}"""), sf, 4);
                var userDataAsset = CreateTextAsset("heroine.userdata3.json", Encoding.UTF8.GetBytes("""{"Version":3,"Meta":{"UserDataCount":1,"TotalUserDataSize":4},"UserData":[{"Target":"ArtMesh","Id":"ArtMeshFace","Value":"skin"}]}"""), sf, 5);
                var expAsset = CreateTextAsset("joy.exp3.json", Encoding.UTF8.GetBytes("""{"Type":"Live2D Expression","FadeInTime":0.25,"FadeOutTime":0.3,"Parameters":[{"Id":"ParamBlendShapeSmile","Value":1.0,"Blend":"Add"}]}"""), sf, 6);

                var sourceModel3Json = """
                {
                  "Version": 3,
                  "FileReferences": {
                    "Moc": "heroine.moc3",
                    "Textures": ["textures/texture_0.png", "textures/texture_2.png", "textures/texture_10.png"],
                    "Physics": "heroine.physics3.json",
                    "Pose": "heroine.pose3.json",
                    "DisplayInfo": "heroine.cdi3.json",
                    "UserData": "heroine.userdata3.json",
                    "Expressions": [{ "Name": "joy", "File": "expressions/joy.exp3.json" }],
                    "Motions": {
                      "Idle": [{ "File": "motions/idle_all_segments.motion3.json", "FadeInTime": 0.4, "FadeOutTime": 0.6 }]
                    }
                  },
                  "Groups": [
                    { "Target": "Parameter", "Name": "EyeBlink", "Ids": ["ParamEyeLOpen", "ParamEyeROpen"] },
                    { "Target": "Parameter", "Name": "LipSync", "Ids": ["ParamMouthOpenY"] }
                  ],
                  "HitAreas": [
                    { "Id": "HitAreaHead", "Name": "Head" },
                    { "Id": "HitAreaBody", "Name": "Body" }
                  ]
                }
                """;
                var model3Asset = CreateTextAsset("heroine.model3.json", Encoding.UTF8.GetBytes(sourceModel3Json), sf, 7);

                // AnimationClip exercising all 4 Cubism segment types: Linear (0), Bezier (1), Stepped (2), InverseStepped (3)
                var clip = (AnimationClip)RuntimeHelpers.GetUninitializedObject(typeof(AnimationClip));
                clip.m_Name = "idle_all_segments";
                clip.m_SampleRate = 60f;
                clip.m_WrapMode = 2; // Loop
                clip.assetsFile = sf;
                clip.m_PathID = 8;
                clip.m_FloatCurves = new[]
                {
                    CreateFloatCurve("Parameters/ParamAngleX", "Value", new[]
                    {
                        MakeKey(0f, 0f, 10f, 10f),                     // Linear -> (1, 10)
                        MakeKey(1f, 10f, 10f, 0f),                     // Bezier -> (2, 0)
                        MakeKey(2f, 0f, 0f, float.PositiveInfinity),   // Stepped -> (3, -5)
                        MakeKey(3f, -5f, 0f, 0f),                      // InverseStepped -> (4, 8) because next key has Inf inSlope
                        MakeKey(4f, 8f, float.PositiveInfinity, 0f)
                    }),
                    CreateFloatCurve("Parts/PartHead", "Opacity", new[]
                    {
                        MakeKey(0f, 1f, 0f, 0f),
                        MakeKey(4f, 1f, 0f, 0f)
                    })
                };
                clip.m_Events = new[] { CreateEvent(2.0f, "OnMarker", "peak") };

                sf.Objects = new List<Object>
                {
                    mocAsset, tex10, tex2, tex0, physAsset, poseAsset, cdiAsset, userDataAsset, expAsset, model3Asset, clip
                };

                string outDir = Path.Combine(tempDir.FullName, "out");
                var result = Live2DExporter.ExportModels(new[] { sf }, outDir, inputPath: "cubism5_full.assets");

                Assert.Equal(ExportOutcomeStatus.Completed, result.Report.Status);
                Assert.Equal(1, result.Report.ExportedCount);
                Assert.Equal(0, result.Report.PartialCount);
                Assert.Equal(0, result.Report.FailedCount);
                Assert.Empty(result.Report.MissingDependencies);

                var model = Assert.Single(result.Models);
                Assert.Equal("heroine", model.ModelName);
                Assert.Equal(5, model.Moc3Header!.FormatVersion);
                Assert.True(model.Moc3Header.IsVerifiedVersion);
                Assert.NotNull(model.Capabilities);
                Assert.True(model.Capabilities!.SupportsBlendShapes);
                Assert.True(model.Capabilities.SupportsMultiplyScreenColor);
                Assert.True(model.Capabilities.BlendShapeParameterBindingCount > 0);
                Assert.True(model.Capabilities.MultiplyColorEntryCount > 0);
                Assert.True(model.Capabilities.ScreenColorEntryCount > 0);
                Assert.Empty(model.MissingComponents);
                Assert.Empty(model.Warnings);

                // Verify exported binary & component files
                Assert.Equal(cubism5Moc, File.ReadAllBytes(model.Moc3Path));
                Assert.Equal(3, model.TexturePaths.Count);
                Assert.NotNull(model.PhysicsPath);
                Assert.NotNull(model.PosePath);
                Assert.NotNull(model.DisplayInfoPath);
                Assert.NotNull(model.UserDataPath);
                Assert.True(File.Exists(model.PhysicsPath!));
                Assert.True(File.Exists(model.PosePath!));
                Assert.True(File.Exists(model.DisplayInfoPath!));
                Assert.True(File.Exists(model.UserDataPath!));
                Assert.Single(model.ExpressionPaths);
                Assert.Single(model.MotionPaths);

                // Verify numeric texture slot order via pixel colors (slot 0 = red, slot 2 = green, slot 10 = blue)
                using (var b0 = SKBitmap.Decode(model.TexturePaths[0])) Assert.Equal(new SKColor(230, 80, 40, 255), b0!.GetPixel(0, 0));
                using (var b1 = SKBitmap.Decode(model.TexturePaths[1])) Assert.Equal(new SKColor(40, 200, 90, 255), b1!.GetPixel(0, 0));
                using (var b2 = SKBitmap.Decode(model.TexturePaths[2])) Assert.Equal(new SKColor(30, 60, 220, 255), b2!.GetPixel(0, 0));

                // Verify .model3.json schema, relative paths, Groups, and HitAreas
                using var modelDoc = JsonDocument.Parse(File.ReadAllText(model.Model3JsonPath));
                var root = modelDoc.RootElement;
                Assert.Equal(3, root.GetProperty("Version").GetInt32());

                var refs = root.GetProperty("FileReferences");
                Assert.Equal("heroine.moc3", refs.GetProperty("Moc").GetString());
                var texturesJson = refs.GetProperty("Textures").EnumerateArray().Select(e => e.GetString()).ToArray();
                Assert.Equal(new[] { "textures/texture_00.png", "textures/texture_01.png", "textures/texture_02.png" }, texturesJson);
                Assert.Equal("heroine.physics3.json", refs.GetProperty("Physics").GetString());
                Assert.Equal("heroine.pose3.json", refs.GetProperty("Pose").GetString());
                Assert.Equal("heroine.cdi3.json", refs.GetProperty("DisplayInfo").GetString());
                Assert.Equal("heroine.userdata3.json", refs.GetProperty("UserData").GetString());
                Assert.Equal("expressions/joy.exp3.json", refs.GetProperty("Expressions")[0].GetProperty("File").GetString());

                var idleMotion = refs.GetProperty("Motions").GetProperty("Idle")[0];
                Assert.Equal("motions/idle_all_segments.motion3.json", idleMotion.GetProperty("File").GetString());
                Assert.Equal(0.4, idleMotion.GetProperty("FadeInTime").GetDouble(), 3);
                Assert.Equal(0.6, idleMotion.GetProperty("FadeOutTime").GetDouble(), 3);

                var groups = root.GetProperty("Groups").EnumerateArray().ToList();
                var eyeBlink = Assert.Single(groups, g => g.GetProperty("Name").GetString() == "EyeBlink");
                Assert.Equal(new[] { "ParamEyeLOpen", "ParamEyeROpen" }, eyeBlink.GetProperty("Ids").EnumerateArray().Select(e => e.GetString()).ToArray());
                var lipSync = Assert.Single(groups, g => g.GetProperty("Name").GetString() == "LipSync");
                Assert.Equal(new[] { "ParamMouthOpenY" }, lipSync.GetProperty("Ids").EnumerateArray().Select(e => e.GetString()).ToArray());

                var hitAreas = root.GetProperty("HitAreas").EnumerateArray().ToList();
                Assert.Equal(2, hitAreas.Count);
                Assert.Contains(hitAreas, h => h.GetProperty("Id").GetString() == "HitAreaHead" && h.GetProperty("Name").GetString() == "Head");
                Assert.Contains(hitAreas, h => h.GetProperty("Id").GetString() == "HitAreaBody" && h.GetProperty("Name").GetString() == "Body");

                // Verify .motion3.json content (Duration, FPS, Loop, all 4 segment types, UserData)
                using var motionDoc = JsonDocument.Parse(File.ReadAllText(model.MotionPaths[0]));
                var meta = motionDoc.RootElement.GetProperty("Meta");
                Assert.Equal(4.0, meta.GetProperty("Duration").GetDouble(), 4);
                Assert.Equal(60.0, meta.GetProperty("Fps").GetDouble(), 2);
                Assert.True(meta.GetProperty("Loop").GetBoolean());
                Assert.Equal(2, meta.GetProperty("CurveCount").GetInt32());

                var segs = motionDoc.RootElement.GetProperty("Curves")[0].GetProperty("Segments")
                    .EnumerateArray().Select(e => e.GetDouble()).ToArray();
                Assert.Equal(0.0, segs[2]);  // Linear (0)
                Assert.Equal(1.0, segs[5]);  // Bezier (1)
                Assert.Equal(2.0, segs[12]); // Stepped (2)
                Assert.Equal(3.0, segs[15]); // InverseStepped (3)
                Assert.Equal("peak", motionDoc.RootElement.GetProperty("UserData")[0].GetProperty("Value").GetString());
            }
            finally
            {
                tempDir.Delete(recursive: true);
            }
        }

        [Fact]
        public void Live2DExporter_AutoPopulatesGroupsHitAreasAndNumericTextureOrderWithoutSourceModel3Json()
        {
            var tempDir = Directory.CreateTempSubdirectory("as_l2d_auto_");
            try
            {
                var sf = CreateSerializedFile("auto_model.assets");
                byte[] mocBytes = BuildSyntheticCubism5Moc3(maxTextureIndex: 1);

                var tex10 = CreateRgbaTexture("tex_10", 4, 4, new SKColor(10, 20, 250, 255), sf, 20);
                var tex2 = CreateRgbaTexture("tex_2", 4, 4, new SKColor(250, 20, 10, 255), sf, 21);
                var mocAsset = CreateTextAsset("auto_avatar.moc3", mocBytes, sf, 1);
                var physAsset = CreateTextAsset("auto_avatar.physics3.json", Encoding.UTF8.GetBytes("""{"Version":3,"PhysicsSettings":[]}"""), sf, 2);
                var expAsset = CreateTextAsset("blink.exp3.json", Encoding.UTF8.GetBytes("""{"Type":"Live2D Expression","Parameters":[]}"""), sf, 3);
                var motAsset = CreateTextAsset("idle.motion3.json", Encoding.UTF8.GetBytes("""{"Version":3,"Meta":{"Duration":1.0,"Fps":30,"Loop":true},"Curves":[]}"""), sf, 4);

                sf.Objects = new List<Object> { mocAsset, tex10, tex2, physAsset, expAsset, motAsset };

                var result = Live2DExporter.ExportModels(new[] { sf }, tempDir.FullName);
                Assert.Equal(ExportOutcomeStatus.Completed, result.Report.Status);
                var model = Assert.Single(result.Models);

                // Numeric slot ordering: tex_2 before tex_10
                using (var first = SKBitmap.Decode(model.TexturePaths[0])) Assert.Equal(new SKColor(250, 20, 10, 255), first!.GetPixel(0, 0));
                using (var second = SKBitmap.Decode(model.TexturePaths[1])) Assert.Equal(new SKColor(10, 20, 250, 255), second!.GetPixel(0, 0));

                // Auto-inferred EyeBlink/LipSync parameters and HitArea from .moc3 tables
                Assert.Contains("ParamEyeLOpen", model.EyeBlinkParameterIds);
                Assert.Contains("ParamEyeROpen", model.EyeBlinkParameterIds);
                Assert.Contains("ParamMouthOpenY", model.LipSyncParameterIds);
                Assert.Contains(model.HitAreas, h => h.Id == "HitAreaHead" && h.Name == "Head");

                using var doc = JsonDocument.Parse(File.ReadAllText(model.Model3JsonPath));
                var hitAreas = doc.RootElement.GetProperty("HitAreas").EnumerateArray().ToList();
                Assert.Single(hitAreas);
                Assert.Equal("HitAreaHead", hitAreas[0].GetProperty("Id").GetString());
            }
            finally
            {
                tempDir.Delete(recursive: true);
            }
        }

        [Fact]
        public void Live2DExporter_ConvertsCubismFadeMotionCurvesWithAllSegmentTypesAndEvaluatesAccurately()
        {
            var fadeDict = new Dictionary<string, object?>
            {
                ["MotionName"] = "nod_fade",
                ["MotionLength"] = 3.0f,
                ["Fps"] = 30.0f,
                ["Loop"] = true,
                ["ParameterIds"] = new List<object?> { "ParamAngleY" },
                ["ParameterFadeInTimes"] = new List<object?> { 0.35f },
                ["ParameterFadeOutTimes"] = new List<object?> { 0.45f },
                ["ParameterCurves"] = new List<object?>
                {
                    new Dictionary<string, object?>
                    {
                        ["m_Curve"] = new List<object?>
                        {
                            new Dictionary<string, object?> { ["time"] = 0f, ["value"] = 0f, ["inSlope"] = 10f, ["outSlope"] = 10f },
                            new Dictionary<string, object?> { ["time"] = 1f, ["value"] = 10f, ["inSlope"] = 10f, ["outSlope"] = 0f },
                            new Dictionary<string, object?> { ["time"] = 2f, ["value"] = 0f, ["inSlope"] = 0f, ["outSlope"] = float.PositiveInfinity },
                            new Dictionary<string, object?> { ["time"] = 2.5f, ["value"] = -4f, ["inSlope"] = 0f, ["outSlope"] = 0f },
                            new Dictionary<string, object?> { ["time"] = 3f, ["value"] = 6f, ["inSlope"] = float.PositiveInfinity, ["outSlope"] = 0f }
                        }
                    }
                }
            };

            Assert.True(Live2DExporter.TryConvertFadeMotionDictionary(fadeDict, out string motionJson, out string? name, out string? error), error);
            Assert.Equal("nod_fade", name);

            Assert.True(Live2DInteractiveEvaluator.TryParseMotionJson(name!, motionJson, out var parsed));
            Assert.NotNull(parsed);
            Assert.Equal(3.0, parsed!.Duration, 4);
            Assert.Equal(30.0, parsed.Fps, 2);
            Assert.True(parsed.Loop);
            var curve = Assert.Single(parsed.Curves);
            Assert.Equal(0.35, curve.FadeInTime!.Value, 3);
            Assert.Equal(0.45, curve.FadeOutTime!.Value, 3);

            // Evaluate Linear midpoint (t=0.5 -> 5.0), Stepped hold (t=2.25 -> 0.0), InverseStepped jump (t=2.75 -> 6.0)
            Assert.Equal(5.0, Live2DInteractiveEvaluator.EvaluateMotionCurve(curve.Segments, 0.5), 3);
            Assert.Equal(0.0, Live2DInteractiveEvaluator.EvaluateMotionCurve(curve.Segments, 2.25), 3);
            Assert.Equal(6.0, Live2DInteractiveEvaluator.EvaluateMotionCurve(curve.Segments, 2.75), 3);
        }

        [Fact]
        public void Live2DExporter_MissingReferencedTextureOrPhysics_ProducesPartialStatusAndStructuredDiagnostics()
        {
            var tempDir = Directory.CreateTempSubdirectory("as_l2d_partial_");
            try
            {
                // Case A: Source .model3.json references 2 textures + physics, but texture_01 and physics are missing
                var sf = CreateSerializedFile("partial_refs.assets");
                byte[] mocBytes = BuildSyntheticCubism5Moc3(maxTextureIndex: 1);

                var mocAsset = CreateTextAsset("nurse.moc3", mocBytes, sf, 1);
                var tex0 = CreateRgbaTexture("texture_00", 8, 8, new SKColor(200, 180, 160, 255), sf, 2);
                var expAsset = CreateTextAsset("neutral.exp3.json", Encoding.UTF8.GetBytes("""{"Type":"Live2D Expression","Parameters":[]}"""), sf, 3);
                var motAsset = CreateTextAsset("idle.motion3.json", Encoding.UTF8.GetBytes("""{"Version":3,"Meta":{"Duration":1.0,"Fps":30,"Loop":true},"Curves":[]}"""), sf, 4);
                var sourceModel3 = """
                {
                  "Version": 3,
                  "FileReferences": {
                    "Moc": "nurse.moc3",
                    "Textures": ["textures/texture_00.png", "textures/texture_01.png"],
                    "Physics": "nurse.physics3.json"
                  }
                }
                """;
                var model3Asset = CreateTextAsset("nurse.model3.json", Encoding.UTF8.GetBytes(sourceModel3), sf, 5);
                // Also include a malformed .pose3.json TextAsset to ensure corrupt JSON is diagnosed, not silently ignored
                var corruptPose = CreateTextAsset("nurse.pose3.json", Encoding.UTF8.GetBytes("{ invalid json"), sf, 6);

                sf.Objects = new List<Object> { mocAsset, tex0, expAsset, motAsset, model3Asset, corruptPose };

                var result = Live2DExporter.ExportModels(new[] { sf }, tempDir.FullName);

                Assert.Equal(ExportOutcomeStatus.Partial, result.Report.Status);
                Assert.Equal(1, result.Report.PartialCount);
                Assert.Equal(0, result.Report.FailedCount);
                Assert.Contains(result.Report.Diagnostics, d => d.Code == "Live2DMissingReferencedTexture" && d.Outcome == ExportItemOutcome.Partial);
                Assert.Contains(result.Report.Diagnostics, d => d.Code == "Live2DMissingTextureSlot" && d.Outcome == ExportItemOutcome.Partial);
                Assert.Contains(result.Report.Diagnostics, d => d.Code == "Live2DMissingPhysics" && d.Outcome == ExportItemOutcome.Partial);
                Assert.Contains(result.Report.Diagnostics, d => d.Code == "Live2DInvalidCubismJson" && d.Outcome == ExportItemOutcome.Partial);
                Assert.Contains(result.Report.MissingDependencies, m => m.Contains("texture_01.png", StringComparison.OrdinalIgnoreCase));
                Assert.Contains(result.Report.MissingDependencies, m => m.Contains("Physics", StringComparison.OrdinalIgnoreCase));

                var model = Assert.Single(result.Models);
                Assert.Contains("Physics", model.MissingComponents);
                Assert.Contains(model.MissingComponents, m => m.Contains("texture_01.png", StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                tempDir.Delete(recursive: true);
            }
        }

        [Fact]
        public void Live2DInteractiveEvaluator_Cubism5MultiplyScreenColorsAndBlendShapes_EvaluateAndRenderAccurately()
        {
            byte[] moc5 = BuildSyntheticCubism5Moc3(maxTextureIndex: 0);
            Assert.True(CubismMoc3ModelReader.TryReadModel(moc5, out var model, out var err), err);
            Assert.NotNull(model);

            Assert.True(Live2DInteractiveEvaluator.TryExtractDrawableColors(moc5, model!, out var colors));
            Assert.True(colors.TryGetValue("ArtMeshFace", out var faceColor));
            Assert.Equal(0.5f, faceColor!.MultiplyColor.R, 3);
            Assert.Equal(0.25f, faceColor.MultiplyColor.G, 3);
            Assert.Equal(0.0f, faceColor.MultiplyColor.B, 3);
            Assert.Equal(0.2f, faceColor.ScreenColor.R, 3);
            Assert.Equal(0.0f, faceColor.ScreenColor.G, 3);
            Assert.Equal(0.5f, faceColor.ScreenColor.B, 3);

            // Evaluate BlendShape parameter + Model target curves
            string motionJson = """
            {
              "Version": 3,
              "Meta": { "Duration": 2.0, "Fps": 30.0, "Loop": true },
              "Curves": [
                { "Target": "Model", "Id": "Opacity", "Segments": [0.0, 1.0, 0, 2.0, 1.0] },
                { "Target": "Parameter", "Id": "ParamBlendShapeSmile", "Segments": [0.0, 0.0, 0, 1.0, 0.8] }
              ]
            }
            """;
            Assert.True(Live2DInteractiveEvaluator.TryParseMotionJson("bs_motion", motionJson, out var motion));
            var pose = Live2DInteractiveEvaluator.EvaluatePose(model!, motion, timeSeconds: 1.0, expression: null);
            Assert.Equal(1f, pose.ModelOpacity, 3);
            Assert.Equal(0.8f, pose.BlendShapeWeights["ParamBlendShapeSmile"], 3);

            // Render a solid white texture quad through Multiply (0.5, 0.25, 0.0) + Screen (0.2, 0.0, 0.5):
            // Expected RGB = 1.0 * mul * (1 - scr) + scr:
            //   R = 0.5 * 0.8 + 0.2 = 0.6  (~153)
            //   G = 0.25 * 1.0 + 0.0 = 0.25 (~64)
            //   B = 0.0 * 0.5 + 0.5 = 0.5  (~128)
            using var whiteTex = new SKBitmap(32, 32, SKColorType.Rgba8888, SKAlphaType.Premul);
            whiteTex.Erase(new SKColor(255, 255, 255, 255));

            using var rendered = Live2DInteractiveEvaluator.RenderFrame(
                model!,
                new[] { whiteTex },
                pose,
                width: 128,
                height: 128,
                zoom: 1f,
                panX: 0f,
                panY: 0f,
                drawableColorOverrides: colors);

            var centerPixel = rendered.GetPixel(64, 64);
            Assert.InRange(centerPixel.Red, 145, 162);
            Assert.InRange(centerPixel.Green, 56, 72);
            Assert.InRange(centerPixel.Blue, 120, 136);
        }

        [Fact]
        public void CliLive2DExport_JsonAndReportOptions_EmitStructuredReportRouteLogsToStderrAndReturnAccurateExitCodes()
        {
            var tempDir = Directory.CreateTempSubdirectory("as_l2d_cli_");
            try
            {
                // 1) Unverified v99 MOC3 with missing textures -> ExitPartialFailure (3) + valid JSON on stdout + warnings on stderr
                byte[] futureMoc = BuildHeaderOnlyMoc3(version: 99, size: 96);
                string partialInput = Path.Combine(tempDir.FullName, "future.assets");
                string partialOut = Path.Combine(tempDir.FullName, "out_partial");
                string partialReport = Path.Combine(tempDir.FullName, "report_partial.json");
                File.WriteAllBytes(partialInput, SyntheticSerializedFile.BuildTextAssets(
                    new (long, string, string)[] { (10L, "future_unit.moc3", Encoding.Latin1.GetString(futureMoc)) },
                    out _));

                using (var stdout = new StringWriter())
                using (var stderr = new StringWriter())
                {
                    int exit = CliRunner.Run(
                        new[] { "export-live2d", partialInput, "--output", partialOut, "--report", partialReport, "--json" },
                        stdout,
                        stderr);

                    Assert.Equal(CliRunner.ExitPartialFailure, exit);
                    Assert.Contains("UnverifiedCubismVersion", stderr.ToString(), StringComparison.Ordinal);
                    Assert.Contains("Live2DMissingTextures", stderr.ToString(), StringComparison.Ordinal);

                    // stdout must parse cleanly as single valid JSON with standardized ExportReport + models fields
                    using var stdoutDoc = JsonDocument.Parse(stdout.ToString());
                    var root = stdoutDoc.RootElement;
                    Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
                    Assert.Equal("export-live2d", root.GetProperty("operation").GetString());
                    Assert.Equal("Partial", root.GetProperty("status").GetString());
                    Assert.Equal(1, root.GetProperty("partialCount").GetInt32());
                    Assert.Equal(0, root.GetProperty("failedCount").GetInt32());
                    Assert.Contains(root.GetProperty("diagnostics").EnumerateArray(), d => d.GetProperty("code").GetString() == "UnverifiedCubismVersion");

                    var models = root.GetProperty("models");
                    Assert.Equal(1, models.GetArrayLength());
                    Assert.Equal("future_unit", models[0].GetProperty("modelName").GetString());
                    Assert.Equal(99, models[0].GetProperty("moc3FormatVersion").GetInt32());
                    Assert.False(models[0].GetProperty("isVerifiedVersion").GetBoolean());

                    // --report file must match canonical ExportReport JSON
                    Assert.True(File.Exists(partialReport));
                    using var reportDoc = JsonDocument.Parse(File.ReadAllText(partialReport));
                    Assert.Equal("Partial", reportDoc.RootElement.GetProperty("status").GetString());
                    Assert.Equal(Path.GetFullPath(partialInput), reportDoc.RootElement.GetProperty("inputPath").GetString());
                }

                // 2) Truncated MOC3 header -> ExitRuntimeError (1) + Failed report in --json stdout & --report file
                byte[] truncatedMoc = new byte[20];
                "MOC3"u8.CopyTo(truncatedMoc);
                truncatedMoc[4] = 5;
                string failInput = Path.Combine(tempDir.FullName, "truncated.assets");
                string failOut = Path.Combine(tempDir.FullName, "out_fail");
                string failReport = Path.Combine(tempDir.FullName, "report_fail.json");
                File.WriteAllBytes(failInput, SyntheticSerializedFile.BuildTextAssets(
                    new (long, string, string)[] { (20L, "trunc_unit.moc3", Encoding.Latin1.GetString(truncatedMoc)) },
                    out _));

                using (var stdout = new StringWriter())
                using (var stderr = new StringWriter())
                {
                    int exit = CliRunner.Run(
                        new[] { "export-live2d", failInput, "--output", failOut, "--report", failReport, "--format", "json" },
                        stdout,
                        stderr);

                    Assert.Equal(CliRunner.ExitRuntimeError, exit);
                    Assert.Contains("Live2DTruncatedMoc3", stderr.ToString(), StringComparison.Ordinal);

                    using var doc = JsonDocument.Parse(stdout.ToString());
                    Assert.Equal("Failed", doc.RootElement.GetProperty("status").GetString());
                    Assert.Equal(1, doc.RootElement.GetProperty("failedCount").GetInt32());
                    Assert.Contains(doc.RootElement.GetProperty("diagnostics").EnumerateArray(), d => d.GetProperty("code").GetString() == "Live2DTruncatedMoc3");

                    Assert.True(File.Exists(failReport));
                    using var rDoc = JsonDocument.Parse(File.ReadAllText(failReport));
                    Assert.Equal("Failed", rDoc.RootElement.GetProperty("status").GetString());
                }

                // 3) Cancelled token -> ExitCancelled (130) + Cancelled report
                using (var cts = new CancellationTokenSource())
                using (var stdout = new StringWriter())
                using (var stderr = new StringWriter())
                {
                    cts.Cancel();
                    int exit = CliRunner.Run(
                        new[] { "export-live2d", partialInput, "--output", partialOut, "--json" },
                        stdout,
                        stderr,
                        cts.Token);

                    Assert.Equal(CliRunner.ExitCancelled, exit);
                    Assert.Contains("cancelled", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
                    using var doc = JsonDocument.Parse(stdout.ToString());
                    Assert.Equal("Cancelled", doc.RootElement.GetProperty("status").GetString());
                }

                // 4) Invalid arguments -> ExitInvalidArguments (2)
                using (var stdout = new StringWriter())
                using (var stderr = new StringWriter())
                {
                    int exit = CliRunner.Run(new[] { "export-live2d", partialInput, "--output", partialOut, "--format", "xml" }, stdout, stderr);
                    Assert.Equal(CliRunner.ExitInvalidArguments, exit);
                    Assert.Contains("Unsupported format", stderr.ToString(), StringComparison.Ordinal);
                }
            }
            finally
            {
                tempDir.Delete(recursive: true);
            }
        }

        private static SerializedFile CreateSerializedFile(string fileName)
        {
            var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
            sf.fileName = fileName;
            sf.Objects = new List<Object>();
            return sf;
        }

        private static byte[] BuildHeaderOnlyMoc3(byte version, int size)
        {
            var data = new byte[size];
            "MOC3"u8.CopyTo(data);
            data[4] = version;
            data[5] = 0; // little-endian
            return data;
        }

        /// <summary>
        /// Builds a complete synthetic Cubism 5.0-5.3 (MOC3 v5) binary containing a 35-slot section offset table,
        /// 31-slot CountInfoTable (including BlendShape counts), CanvasInfo, Parameters (EyeBlink/LipSync/BlendShape),
        /// Parts, ArtMeshes (including HitAreaHead), MultiplyColor/ScreenColor sections, and triangle geometry.
        /// </summary>
        private static byte[] BuildSyntheticCubism5Moc3(int maxTextureIndex)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);

            // 64B header + 35 uint32 section offset slots (140B) = 204B
            const int sectionSlots = 35;
            bw.Write(new byte[64 + sectionSlots * 4]);

            void WriteFixedId(string id)
            {
                byte[] buf = new byte[64];
                Encoding.ASCII.GetBytes(id).CopyTo(buf, 0);
                bw.Write(buf);
            }

            // Section 0: CountInfoTable (31 uint32s for Cubism 5.0-5.3)
            int countInfoOff = (int)ms.Position;
            uint[] counts = new uint[31];
            counts[0] = 1;  // Parts
            counts[4] = 2;  // ArtMeshes: ArtMeshFace (tex 0), HitAreaHead (tex maxTextureIndex)
            counts[5] = 5;  // Parameters
            counts[6] = 1;  // PartKeyforms
            counts[9] = 2;  // ArtMeshKeyforms
            counts[10] = 16; // KeyformPositions floats (8 vertices * 2)
            counts[15] = 16; // UVs floats (8 vertices * 2)
            counts[16] = 12; // VertexIndices uint16 (2 quads = 12 indices)
            counts[23] = 2;  // BlendShapeKeyformBindings
            counts[24] = 1;  // BlendShapeParameterBindings
            counts[25] = 0;  // BlendShapesWarpDeformers
            counts[26] = 1;  // BlendShapesArtMeshes
            counts[30] = 1;  // BlendShapesParts
            foreach (uint c in counts) bw.Write(c);

            // Section 1: CanvasInfo (ppu, originX, originY, width, height)
            int canvasInfoOff = (int)ms.Position;
            bw.Write(200f); bw.Write(0.5f); bw.Write(0.5f); bw.Write(2f); bw.Write(2f);

            // Parameters
            int paramIdsOff = (int)ms.Position;
            WriteFixedId("ParamAngleX");
            WriteFixedId("ParamEyeLOpen");
            WriteFixedId("ParamEyeROpen");
            WriteFixedId("ParamMouthOpenY");
            WriteFixedId("ParamBlendShapeSmile");

            int paramMaxOff = (int)ms.Position;
            bw.Write(30f); bw.Write(1f); bw.Write(1f); bw.Write(1f); bw.Write(1f);
            int paramMinOff = (int)ms.Position;
            bw.Write(-30f); bw.Write(0f); bw.Write(0f); bw.Write(0f); bw.Write(0f);
            int paramDefOff = (int)ms.Position;
            bw.Write(0f); bw.Write(1f); bw.Write(1f); bw.Write(0f); bw.Write(0f);

            int parametersOff = (int)ms.Position;
            bw.Write(0u); bw.Write((uint)paramIdsOff); bw.Write((uint)paramMaxOff); bw.Write((uint)paramMinOff); bw.Write((uint)paramDefOff);

            // PartKeyforms
            int pkOpOff = (int)ms.Position;
            bw.Write(1f);
            int partKeyformsOff = (int)ms.Position;
            bw.Write((uint)pkOpOff);

            // Parts
            int partIdsOff = (int)ms.Position;
            WriteFixedId("PartHead");
            int partKfBeginOff = (int)ms.Position;
            bw.Write(0);
            int partParentOff = (int)ms.Position;
            bw.Write(-1);
            int partsOff = (int)ms.Position;
            bw.Write(0u); bw.Write((uint)partIdsOff); bw.Write(0u); bw.Write((uint)partKfBeginOff);
            bw.Write(0u); bw.Write(0u); bw.Write(0u); bw.Write((uint)partParentOff);

            // Geometry buffers
            int posDataOff = (int)ms.Position;
            float[] allPos =
            {
                -1.0f, -1.0f,  1.0f, -1.0f,  1.0f,  1.0f, -1.0f,  1.0f,
                -0.2f,  0.6f,  0.2f,  0.6f,  0.2f,  0.9f, -0.2f,  0.9f
            };
            foreach (float f in allPos) bw.Write(f);
            int keyformPositionsSecOff = (int)ms.Position;
            bw.Write((uint)posDataOff);

            int uvDataOff = (int)ms.Position;
            float[] allUv =
            {
                0f, 0f, 1f, 0f, 1f, 1f, 0f, 1f,
                0f, 0f, 1f, 0f, 1f, 1f, 0f, 1f
            };
            foreach (float f in allUv) bw.Write(f);
            int uvsSecOff = (int)ms.Position;
            bw.Write((uint)uvDataOff);

            int idxDataOff = (int)ms.Position;
            ushort[] allIdx = { 0, 1, 2, 0, 2, 3, 0, 1, 2, 0, 2, 3 };
            foreach (ushort u in allIdx) bw.Write(u);
            while (ms.Position % 4 != 0) bw.Write((byte)0);
            int vertexIndicesSecOff = (int)ms.Position;
            bw.Write((uint)idxDataOff);

            // ArtMeshKeyforms
            int amKfOpOff = (int)ms.Position; bw.Write(1f); bw.Write(0f); // HitAreaHead invisible by default
            int amKfDoOff = (int)ms.Position; bw.Write(100f); bw.Write(200f);
            int amKfPbOff = (int)ms.Position; bw.Write(0); bw.Write(4);
            int artMeshKeyformsOff = (int)ms.Position;
            bw.Write((uint)amKfOpOff); bw.Write((uint)amKfDoOff); bw.Write((uint)amKfPbOff);

            // ArtMeshes
            int amIdsOff = (int)ms.Position; WriteFixedId("ArtMeshFace"); WriteFixedId("HitAreaHead");
            int amKfBeginOff = (int)ms.Position; bw.Write(0); bw.Write(1);
            int amParentPartOff = (int)ms.Position; bw.Write(0); bw.Write(0);
            int amTexNoOff = (int)ms.Position; bw.Write(0); bw.Write(maxTextureIndex);
            int amFlagsOff = (int)ms.Position; bw.Write((byte)0x04); bw.Write((byte)0x04);
            while (ms.Position % 4 != 0) bw.Write((byte)0);
            int amVCountOff = (int)ms.Position; bw.Write(4); bw.Write(4);
            int amUvBeginOff = (int)ms.Position; bw.Write(0); bw.Write(4);
            int amIdxBeginOff = (int)ms.Position; bw.Write(0); bw.Write(6);
            int amIdxCountOff = (int)ms.Position; bw.Write(6); bw.Write(6);

            int artMeshesOff = (int)ms.Position;
            bw.Write(0u);                    // [0] runtime
            bw.Write((uint)amIdsOff);        // [1] Ids
            bw.Write(0u);                    // [2]
            bw.Write((uint)amKfBeginOff);    // [3] KeyformSourcesBegin
            bw.Write(0u);                    // [4]
            bw.Write(0u);                    // [5]
            bw.Write(0u);                    // [6]
            bw.Write((uint)amParentPartOff); // [7] ParentPartIndices
            bw.Write(0u);                    // [8]
            bw.Write((uint)amTexNoOff);      // [9] TextureNos
            bw.Write((uint)amFlagsOff);      // [10] DrawableFlags
            bw.Write((uint)amVCountOff);     // [11] VertexCounts
            bw.Write((uint)amUvBeginOff);    // [12] UvSourcesBeginIndices
            bw.Write((uint)amIdxBeginOff);   // [13] PositionIndexSourcesBeginIndices
            bw.Write((uint)amIdxCountOff);   // [14] PositionIndexSourcesCounts

            // Cubism 4.2/5.x MultiplyColor (slot 25): ArtMeshFace=(0.5, 0.25, 0.0), HitAreaHead=(1,1,1)
            int mulROff = (int)ms.Position; bw.Write(0.5f); bw.Write(1.0f);
            int mulGOff = (int)ms.Position; bw.Write(0.25f); bw.Write(1.0f);
            int mulBOff = (int)ms.Position; bw.Write(0.0f); bw.Write(1.0f);
            int mulSecOff = (int)ms.Position;
            bw.Write((uint)mulROff); bw.Write((uint)mulGOff); bw.Write((uint)mulBOff);

            // Cubism 4.2/5.x ScreenColor (slot 26): ArtMeshFace=(0.2, 0.0, 0.5), HitAreaHead=(0,0,0)
            int scrROff = (int)ms.Position; bw.Write(0.2f); bw.Write(0.0f);
            int scrGOff = (int)ms.Position; bw.Write(0.0f); bw.Write(0.0f);
            int scrBOff = (int)ms.Position; bw.Write(0.5f); bw.Write(0.0f);
            int scrSecOff = (int)ms.Position;
            bw.Write((uint)scrROff); bw.Write((uint)scrGOff); bw.Write((uint)scrBOff);

            byte[] data = ms.ToArray();
            "MOC3"u8.CopyTo(data);
            data[4] = 5; // Cubism 5.0-5.3
            data[5] = 0; // little-endian

            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(64 + 0 * 4, 4), (uint)countInfoOff);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(64 + 1 * 4, 4), (uint)canvasInfoOff);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(64 + 2 * 4, 4), (uint)partsOff);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(64 + 8 * 4, 4), (uint)artMeshesOff);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(64 + 9 * 4, 4), (uint)parametersOff);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(64 + 10 * 4, 4), (uint)partKeyformsOff);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(64 + 13 * 4, 4), (uint)artMeshKeyformsOff);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(64 + 14 * 4, 4), (uint)keyformPositionsSecOff);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(64 + 19 * 4, 4), (uint)uvsSecOff);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(64 + 20 * 4, 4), (uint)vertexIndicesSecOff);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(64 + 25 * 4, 4), (uint)mulSecOff);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(64 + 26 * 4, 4), (uint)scrSecOff);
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
