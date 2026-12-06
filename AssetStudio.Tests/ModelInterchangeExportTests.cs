using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using AssetStudio.Interchange;
using SkiaSharp;
using Xunit;
using NumMat4 = System.Numerics.Matrix4x4;
using NumQuat = System.Numerics.Quaternion;
using NumVec2 = System.Numerics.Vector2;
using NumVec3 = System.Numerics.Vector3;
using NumVec4 = System.Numerics.Vector4;

namespace AssetStudio.Tests
{
    public sealed class ModelInterchangeExportTests
    {
        private sealed class SyntheticImported : IImported
        {
            public ImportedFrame RootFrame { get; set; } = new();
            public List<ImportedMesh> MeshList { get; set; } = new();
            public List<ImportedMaterial> MaterialList { get; set; } = new();
            public List<ImportedTexture> TextureList { get; set; } = new();
            public List<ImportedKeyframedAnimation> AnimationList { get; set; } = new();
            public List<ImportedMorph> MorphList { get; set; } = new();
            public List<ImportedCamera> CameraList { get; set; } = new();
            public List<ImportedLight> LightList { get; set; } = new();
        }

        // ------------------------------------------------------------------
        // 1. Coordinate convention, handedness, TRS, tangent, bindpose math
        // ------------------------------------------------------------------

        [Fact]
        public void CoordinateConvention_UnityToGltf_PreservesTransformsTangentsAndBindPoses()
        {
            var conv = ExportCoordinateConvention.GltfRightHandedYUpMeters;
            Assert.True(conv.IsHandednessFlipped);
            Assert.Equal(1f, conv.EffectivePositionScale, 5);

            var pos = new NumVec3(2f, 3f, 4f);
            var convPos = conv.ConvertPosition(pos);
            Assert.Equal(new NumVec3(-2f, 3f, 4f), convPos);

            var norm = NumVec3.Normalize(new NumVec3(1f, 2f, -3f));
            var convNorm = conv.ConvertNormal(norm);
            Assert.Equal(-norm.X, convNorm.X, 5);
            Assert.Equal(norm.Y, convNorm.Y, 5);
            Assert.Equal(norm.Z, convNorm.Z, 5);

            // Tangent handedness W sign must flip when handedness flips.
            var tanPosW = new NumVec4(1f, 0f, 0f, 1f);
            var convTan = conv.ConvertTangent(tanPosW);
            Assert.Equal(-1f, convTan.X, 5);
            Assert.Equal(-1f, convTan.W, 5);

            // Triangle winding must flip.
            Assert.Equal((0, 2, 1), conv.ConvertTriangleWinding(0, 1, 2));

            // TRS matrix similarity invariant: ConvertPosition(Transform(v, M)) == Transform(ConvertPosition(v), ConvertMatrix(M)).
            var rot = NumQuat.Normalize(NumQuat.CreateFromYawPitchRoll(0.4f, -0.3f, 0.25f));
            var trs = NumMat4.CreateScale(1.2f, 0.8f, 1.5f)
                      * NumMat4.CreateFromQuaternion(rot)
                      * NumMat4.CreateTranslation(1.5f, -2.0f, 3.25f);
            var convTrs = conv.ConvertMatrix(trs);

            var lhs = conv.ConvertPosition(NumVec3.Transform(pos, trs));
            var rhs = NumVec3.Transform(conv.ConvertPosition(pos), convTrs);
            AssertVec3Near(lhs, rhs, 1e-4f);

            // Bindpose skinning invariant.
            Assert.True(NumMat4.Invert(trs, out var bindPose));
            var convBindPose = conv.ConvertBindPose(bindPose);
            var bpLhs = conv.ConvertPosition(NumVec3.Transform(pos, bindPose));
            var bpRhs = NumVec3.Transform(conv.ConvertPosition(pos), convBindPose);
            AssertVec3Near(bpLhs, bpRhs, 1e-4f);

            // Quaternion similarity invariant.
            var convQuat = conv.ConvertQuaternion(rot);
            var qLhs = conv.ConvertDirection(NumVec3.Transform(pos, rot));
            var qRhs = NumVec3.Transform(conv.ConvertDirection(pos), convQuat);
            AssertVec3Near(qLhs, qRhs, 1e-4f);

            // UV flip for glTF top-left origin.
            var uv = ExportCoordinateConvention.ConvertUv(new NumVec2(0.25f, 0.2f), flipV: true);
            Assert.Equal(0.25f, uv.X, 5);
            Assert.Equal(0.8f, uv.Y, 5);
        }

        [Fact]
        public void CoordinateConvention_UnityToFbxZUp_MapsUpAxisAndPreservesInvariants()
        {
            var zUpCm = ExportCoordinateConvention.FbxRightHandedZUpCentimeters;
            var zUpM = ExportCoordinateConvention.FbxRightHandedZUpMeters;
            var yUpCm = ExportCoordinateConvention.FbxRightHandedYUpCentimeters;

            Assert.True(zUpCm.IsHandednessFlipped);

            var zUpMeta = zUpCm.GetFbxAxisMetadata();
            Assert.Equal(2, zUpMeta.UpAxis);
            Assert.Equal(1, zUpMeta.UpAxisSign);
            Assert.Equal(1, zUpMeta.FrontAxis);
            Assert.Equal(-1, zUpMeta.FrontAxisSign);
            Assert.Equal(100.0, zUpMeta.UnitScaleFactor, 5);

            Assert.Equal(1.0, zUpM.GetFbxAxisMetadata().UnitScaleFactor, 5);
            Assert.Equal(1, yUpCm.GetFbxAxisMetadata().UpAxis);
            Assert.Equal(100.0, yUpCm.GetFbxAxisMetadata().UnitScaleFactor, 5);

            // Unity +Y (up) maps to +Z (up) in Z-up convention.
            var upVec = zUpM.ConvertPosition(new NumVec3(0f, 5f, 0f));
            AssertVec3Near(new NumVec3(0f, 0f, 5f), upVec, 1e-5f);

            // Bindpose & TRS invariants in Z-up with scale.
            var scaledZUp = new ExportCoordinateConvention("ScaledZUp", CoordinateHandedness.RightHanded, UpAxisKind.ZUp, ExportUnitScale.Centimeters, 1f, applyUnitScaleToGeometry: true);
            var v = new NumVec3(0.5f, 1.2f, -0.7f);
            var rot = NumQuat.Normalize(NumQuat.CreateFromYawPitchRoll(-0.6f, 0.2f, 0.8f));
            var trs = NumMat4.CreateFromQuaternion(rot) * NumMat4.CreateTranslation(0.3f, 1.1f, -0.4f);
            Assert.True(NumMat4.Invert(trs, out var bindPose));

            AssertVec3Near(
                scaledZUp.ConvertPosition(NumVec3.Transform(v, trs)),
                NumVec3.Transform(scaledZUp.ConvertPosition(v), scaledZUp.ConvertMatrix(trs)),
                1e-3f);

            AssertVec3Near(
                scaledZUp.ConvertPosition(NumVec3.Transform(v, bindPose)),
                NumVec3.Transform(scaledZUp.ConvertPosition(v), scaledZUp.ConvertBindPose(bindPose)),
                1e-3f);
        }

        // ------------------------------------------------------------------
        // 2. Named export profiles
        // ------------------------------------------------------------------

        [Fact]
        public void ModelExportProfile_BuiltInWorkflows_CoverModelingGameEngineAndVisualization()
        {
            var profiles = ModelExportProfile.GetBuiltInProfiles();
            Assert.True(profiles.Count >= 7);
            Assert.Contains(profiles, p => p.Workflow == ModelWorkflowKind.Modeling);
            Assert.Contains(profiles, p => p.Workflow == ModelWorkflowKind.GameEngine);
            Assert.Contains(profiles, p => p.Workflow == ModelWorkflowKind.Visualization);

            Assert.True(ModelExportProfile.TryGetByName("Modeling-Blender", out var blender));
            Assert.NotNull(blender);
            Assert.Equal(ModelExportFormat.Fbx, blender!.Format);
            Assert.Equal(UpAxisKind.ZUp, blender.CoordinateConvention.UpAxis);

            Assert.True(ModelExportProfile.TryGetByName("Visualization-Web-GLB", out var webGlb));
            Assert.NotNull(webGlb);
            Assert.Equal(ModelExportFormat.Glb, webGlb!.Format);
            Assert.Equal(UpAxisKind.YUp, webGlb.CoordinateConvention.UpAxis);
        }

        // ------------------------------------------------------------------
        // 3. Synthetic rigged + blend-shape + UV0..UV7 + animations -> glTF/GLB & FBX
        // ------------------------------------------------------------------

        [Fact]
        public void ModelInterchangeExporter_FullFeaturedRiggedModel_PassesGltfAndGlbValidatorsWith8UvsColorsTangents()
        {
            var tempDir = CreateTempDirectory("interchange_gltf_full");
            try
            {
                var imported = BuildFullFeaturedSyntheticRig(uvChannelCount: 8, includeSecondClip: true);

                var glbPath = Path.Combine(tempDir, "character.glb");
                var glbReport = ModelInterchangeExporter.Export(imported, glbPath, ModelExportProfile.GameEngineGodot);

                Assert.True(glbReport.IsValid, string.Join("; ", glbReport.GltfValidation?.Errors ?? new List<string>()));
                Assert.NotNull(glbReport.GltfValidation);
                Assert.True(glbReport.GltfValidation!.IsValid);
                Assert.Equal(1, glbReport.GltfValidation.SkinCount);
                Assert.Equal(2, glbReport.GltfValidation.AnimationCount);
                Assert.True(glbReport.OutputBytes > 0);
                Assert.Equal(64, glbReport.Sha256Hex.Length);

                // Inspect GLB JSON to verify UV0..UV7, COLOR_0, TANGENT, and morph targets.
                Assert.True(Gltf2StructuralValidator.TryExtractGlbParts(File.ReadAllBytes(glbPath), out var jsonText, out _));
                using (var doc = JsonDocument.Parse(jsonText))
                {
                    var prim0 = doc.RootElement.GetProperty("meshes")[0].GetProperty("primitives")[0];
                    var attrs = prim0.GetProperty("attributes");
                    for (int u = 0; u < 8; u++)
                    {
                        Assert.True(attrs.TryGetProperty($"TEXCOORD_{u}", out _), $"Missing TEXCOORD_{u}");
                    }
                    Assert.True(attrs.TryGetProperty("COLOR_0", out _), "Missing COLOR_0");
                    Assert.True(attrs.TryGetProperty("TANGENT", out _), "Missing TANGENT");
                    Assert.True(prim0.TryGetProperty("targets", out var targets));
                    Assert.Equal(2, targets.GetArrayLength());
                }

                // Also verify split .gltf + .bin export passes validator.
                var gltfPath = Path.Combine(tempDir, "character.gltf");
                var gltfReport = ModelInterchangeExporter.Export(imported, gltfPath, ModelExportProfile.VisualizationWebGltf);
                Assert.True(gltfReport.IsValid, string.Join("; ", gltfReport.GltfValidation?.Errors ?? new List<string>()));
                Assert.True(File.Exists(Path.Combine(tempDir, "character.bin")));
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public void ModelInterchangeExporter_FullFeaturedRiggedModel_PassesFbxValidatorForYUpZUp7500AndAscii()
        {
            var tempDir = CreateTempDirectory("interchange_fbx_full");
            try
            {
                var imported = BuildFullFeaturedSyntheticRig(uvChannelCount: 8, includeSecondClip: true);

                // 1. Maya Y-up centimeters (Binary 7400)
                var mayaPath = Path.Combine(tempDir, "character_maya.fbx");
                var mayaReport = ModelInterchangeExporter.Export(imported, mayaPath, ModelExportProfile.ModelingMaya);
                Assert.True(mayaReport.IsValid, string.Join("; ", mayaReport.FbxValidation?.Errors ?? new List<string>()));
                Assert.NotNull(mayaReport.FbxValidation);
                Assert.True(mayaReport.FbxValidation!.IsBinary);
                Assert.Equal(7400, mayaReport.FbxValidation.Version);
                Assert.Equal(1, mayaReport.FbxValidation.UpAxis);
                Assert.Equal(100.0, mayaReport.FbxValidation.UnitScaleFactor, 5);
                Assert.True(mayaReport.FbxValidation.HasFooter);
                Assert.True(mayaReport.FbxValidation.HasBindPose);
                Assert.True(mayaReport.FbxValidation.HasTakes);
                Assert.Equal(9, mayaReport.FbxValidation.UvLayerCount); // 8 on HeroMesh + 1 on UnrelatedProp
                Assert.True(mayaReport.FbxValidation.NormalLayerCount >= 1);
                Assert.True(mayaReport.FbxValidation.TangentLayerCount >= 1);
                Assert.True(mayaReport.FbxValidation.BinormalLayerCount >= 1);
                Assert.True(mayaReport.FbxValidation.ColorLayerCount >= 1);
                Assert.Equal(1, mayaReport.FbxValidation.SkinCount);
                Assert.True(mayaReport.FbxValidation.ClusterCount >= 2);
                Assert.Equal(1, mayaReport.FbxValidation.BlendShapeCount);
                Assert.Equal(2, mayaReport.FbxValidation.BlendShapeChannelCount);
                Assert.Equal(2, mayaReport.FbxValidation.AnimStackCount);
                Assert.True(mayaReport.FbxValidation.AnimCurveCount > 0);

                // 2. Blender Z-up meters (Binary 7400)
                var blenderPath = Path.Combine(tempDir, "character_blender.fbx");
                var blenderReport = ModelInterchangeExporter.Export(imported, blenderPath, ModelExportProfile.ModelingBlender);
                Assert.True(blenderReport.IsValid, string.Join("; ", blenderReport.FbxValidation?.Errors ?? new List<string>()));
                Assert.Equal(2, blenderReport.FbxValidation!.UpAxis);
                Assert.Equal(1.0, blenderReport.FbxValidation.UnitScaleFactor, 5);

                // 3. Binary FBX 7500 (64-bit offsets)
                var fbx7500Profile = new ModelExportProfile
                {
                    Name = "Custom-FBX7500",
                    Format = ModelExportFormat.Fbx,
                    FbxAscii = false,
                    FbxVersionIndex = 5,
                    CoordinateConvention = ExportCoordinateConvention.FbxRightHandedYUpMeters
                };
                var fbx7500Path = Path.Combine(tempDir, "character_7500.fbx");
                var fbx7500Report = ModelInterchangeExporter.Export(imported, fbx7500Path, fbx7500Profile);
                Assert.True(fbx7500Report.IsValid, string.Join("; ", fbx7500Report.FbxValidation?.Errors ?? new List<string>()));
                Assert.Equal(7500, fbx7500Report.FbxValidation!.Version);
                Assert.True(fbx7500Report.FbxValidation.HasFooter);

                // 4. ASCII FBX
                var asciiProfile = new ModelExportProfile
                {
                    Name = "Custom-FBX-ASCII",
                    Format = ModelExportFormat.Fbx,
                    FbxAscii = true,
                    FbxVersionIndex = 4,
                    CoordinateConvention = ExportCoordinateConvention.FbxRightHandedYUpCentimeters
                };
                var asciiPath = Path.Combine(tempDir, "character_ascii.fbx");
                var asciiReport = ModelInterchangeExporter.Export(imported, asciiPath, asciiProfile);
                Assert.True(asciiReport.IsValid, string.Join("; ", asciiReport.FbxValidation?.Errors ?? new List<string>()));
                Assert.False(asciiReport.FbxValidation!.IsBinary);
                Assert.Equal(9, asciiReport.FbxValidation.UvLayerCount); // 8 on HeroMesh + 1 on UnrelatedProp
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        // ------------------------------------------------------------------
        // 4. Individual animation clip, animation set, and selected scene dependencies
        // ------------------------------------------------------------------

        [Fact]
        public void ModelInterchangeExporter_AnimationClipAnimationSetAndSceneSelection_ExportExpectedSubsets()
        {
            var tempDir = CreateTempDirectory("interchange_subsets");
            try
            {
                var imported = BuildFullFeaturedSyntheticRig(uvChannelCount: 2, includeSecondClip: true);

                // Single animation clip by name -> GLB
                var clipPath = Path.Combine(tempDir, "idle_only.glb");
                var clipReport = ModelInterchangeExporter.ExportAnimationClip(imported, "Idle", clipPath, ModelExportProfile.GameEngineGodot);
                Assert.True(clipReport.IsValid);
                Assert.Equal(1, clipReport.ExportedSummary.AnimationClipCount);
                Assert.Equal(1, clipReport.GltfValidation!.AnimationCount);

                // Animation set -> FBX
                var setPath = Path.Combine(tempDir, "clip_set.fbx");
                var setReport = ModelInterchangeExporter.ExportAnimationSet(imported, new[] { "Idle", "Wave" }, setPath, ModelExportProfile.ModelingMaya);
                Assert.True(setReport.IsValid);
                Assert.Equal(2, setReport.ExportedSummary.AnimationClipCount);
                Assert.Equal(2, setReport.FbxValidation!.AnimStackCount);

                // Scene selection with dependencies: select only HeroMesh (should pull in its ancestor Root + skinning bones Hips/Spine, excluding UnrelatedProp).
                var scenePath = Path.Combine(tempDir, "selected_scene.glb");
                var sceneReport = ModelInterchangeExporter.ExportScene(
                    imported,
                    scenePath,
                    ModelExportProfile.GameEngineGodot,
                    selectedFramePaths: new[] { "SceneRoot/HeroMesh" });

                Assert.True(sceneReport.IsValid);
                Assert.Equal(1, sceneReport.ExportedSummary.MeshCount);
                Assert.Equal(1, sceneReport.ExportedSummary.MaterialCount);
                Assert.Equal(1, sceneReport.GltfValidation!.SkinCount);
                Assert.True(sceneReport.ExportedSummary.FrameCount < imported.RootFrame.Count + 4);
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        // ------------------------------------------------------------------
        // 5. Explicit loss reporting
        // ------------------------------------------------------------------

        [Fact]
        public void ModelInterchangeExporter_ExplicitLossReporting_FlagsExtraUvsUnsupportedShadersAndFormatLimits()
        {
            var tempDir = CreateTempDirectory("interchange_losses");
            try
            {
                var imported = BuildFullFeaturedSyntheticRig(uvChannelCount: 6, includeSecondClip: false);

                // Cap UVs to 2, disable vertex colors & tangents, export to FBX (which also cannot serialize PBR metallic/roughness or cameras/lights).
                var restrictedFbxProfile = new ModelExportProfile
                {
                    Name = "Restricted-FBX",
                    Format = ModelExportFormat.Fbx,
                    CoordinateConvention = ExportCoordinateConvention.FbxRightHandedYUpCentimeters,
                    MaxUvChannels = 2,
                    IncludeVertexColors = false,
                    IncludeTangents = false,
                    IncludeSkins = true,
                    IncludeAnimations = true,
                    IncludeBlendShapes = true
                };

                var fbxPath = Path.Combine(tempDir, "restricted.fbx");
                var report = ModelInterchangeExporter.Export(imported, fbxPath, restrictedFbxProfile);
                Assert.True(report.IsValid);
                Assert.True(report.HasFormatLosses);

                Assert.Contains(report.Losses, l => l.Category == InterchangeLossCategory.UvChannel && l.Severity == InterchangeLossSeverity.Loss);
                Assert.Contains(report.Losses, l => l.Category == InterchangeLossCategory.VertexAttribute && l.Message.Contains("Vertex colors", StringComparison.Ordinal));
                Assert.Contains(report.Losses, l => l.Category == InterchangeLossCategory.VertexAttribute && l.Message.Contains("Tangents", StringComparison.Ordinal));
                Assert.Contains(report.Losses, l => l.Category == InterchangeLossCategory.ShaderProperty && l.Severity == InterchangeLossSeverity.Loss);
                Assert.Contains(report.Losses, l => l.Category == InterchangeLossCategory.CameraOrLight && l.Subject == "CameraList");
                Assert.Contains(report.Losses, l => l.Category == InterchangeLossCategory.CameraOrLight && l.Subject == "LightList");

                // Verify FBX wrote 2 capped UV layers on HeroMesh + 1 on UnrelatedProp = 3 total, and 0 color/tangent layers.
                Assert.Equal(3, report.FbxValidation!.UvLayerCount);
                Assert.Equal(0, report.FbxValidation.ColorLayerCount);
                Assert.Equal(0, report.FbxValidation.TangentLayerCount);
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        // ------------------------------------------------------------------
        // 6. FbxFormatValidator negative / corruption checks
        // ------------------------------------------------------------------

        [Fact]
        public void FbxFormatValidator_RejectsCorruptedBinaryAndAsciiPayloads()
        {
            var truncated = FbxFormatValidator.ValidateBytes(new byte[] { 1, 2, 3, 4 });
            Assert.False(truncated.IsValid);

            var badVersion = new byte[64];
            Encoding.ASCII.GetBytes("Kaydara FBX Binary  \0\u001a\0").CopyTo(badVersion, 0);
            BitConverter.GetBytes(9999).CopyTo(badVersion, 23);
            var badVersionResult = FbxFormatValidator.ValidateBytes(badVersion);
            Assert.False(badVersionResult.IsValid);

            var brokenAscii = Encoding.UTF8.GetBytes("; FBX 7.4.0 project file\nFBXHeaderExtension: {\nGlobalSettings: {\n");
            var brokenAsciiResult = FbxFormatValidator.ValidateBytes(brokenAscii);
            Assert.False(brokenAsciiResult.IsValid);
            Assert.Contains(brokenAsciiResult.Errors, e => e.Contains("unbalanced braces", StringComparison.OrdinalIgnoreCase));
        }

        // ------------------------------------------------------------------
        // 7. Byte-for-byte determinism across repeated exports
        // ------------------------------------------------------------------

        [Fact]
        public void ModelInterchangeExporter_RepeatedExports_AreByteForByteDeterministic()
        {
            var tempDir = CreateTempDirectory("interchange_determinism");
            try
            {
                var imported = BuildFullFeaturedSyntheticRig(uvChannelCount: 4, includeSecondClip: true);

                var profiles = new[]
                {
                    ModelExportProfile.GameEngineGodot,
                    ModelExportProfile.VisualizationWebGltf,
                    ModelExportProfile.ModelingMaya,
                    ModelExportProfile.ModelingBlender,
                    new ModelExportProfile
                    {
                        Name = "Deterministic-ASCII-FBX",
                        Format = ModelExportFormat.Fbx,
                        FbxAscii = true,
                        CoordinateConvention = ExportCoordinateConvention.FbxRightHandedYUpCentimeters
                    }
                };

                foreach (var profile in profiles)
                {
                    string ext = ModelExporter.GetModelFileExtension(profile.Format);
                    string dirA = Path.Combine(tempDir, profile.Name + "_A");
                    string dirB = Path.Combine(tempDir, profile.Name + "_B");
                    string pathA = Path.Combine(dirA, "asset" + ext);
                    string pathB = Path.Combine(dirB, "asset" + ext);

                    var repA = ModelInterchangeExporter.Export(imported, pathA, profile);
                    var repB = ModelInterchangeExporter.Export(imported, pathB, profile);

                    Assert.True(repA.IsValid, $"Profile {profile.Name} A invalid");
                    Assert.True(repB.IsValid, $"Profile {profile.Name} B invalid");
                    Assert.Equal(repA.Sha256Hex, repB.Sha256Hex);
                    Assert.Equal(File.ReadAllBytes(pathA), File.ReadAllBytes(pathB));

                    if (profile.Format == ModelExportFormat.Gltf)
                    {
                        Assert.Equal(
                            File.ReadAllBytes(Path.Combine(dirA, "asset.bin")),
                            File.ReadAllBytes(Path.Combine(dirB, "asset.bin")));
                    }
                }
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        // ------------------------------------------------------------------
        // 8. Real Unity fixtures under AssetStudio.Tests/Fixtures/Unity/
        // ------------------------------------------------------------------

        [Theory]
        [InlineData("2022.3/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("6000.0/fixture/StandaloneWindows64/lz4/fixture")]
        public void ModelInterchangeExporter_RealUnityFixtures_ValidateAndAreDeterministicInGlbAndFbx(string relativeFixturePath)
        {
            string fixturePath = ResolveFixturePath(relativeFixturePath);
            Assert.True(File.Exists(fixturePath), $"Unity fixture not found: {fixturePath}");

            var tempDir = CreateTempDirectory("interchange_real_fixture");
            try
            {
                using var manager = new AssetsManager();
                manager.LoadFiles(fixturePath);

                var gameObjects = manager.assetsFileList
                    .SelectMany(f => f.Objects)
                    .OfType<GameObject>()
                    .Where(go => go.m_MeshRenderer != null || go.m_SkinnedMeshRenderer != null || go.m_Transform != null)
                    .ToList();

                Assert.NotEmpty(gameObjects);

                var clips = manager.assetsFileList
                    .SelectMany(f => f.Objects)
                    .OfType<AnimationClip>()
                    .ToArray();

                var roots = gameObjects
                    .Where(go => go.m_Transform == null || !go.m_Transform.m_Father.TryGet(out _))
                    .ToList();
                if (roots.Count == 0)
                {
                    roots = new List<GameObject> { gameObjects[0] };
                }

                var converter = new ModelConverter("FixtureScene", roots, ImageFormat.Png, clips.Length > 0 ? clips : null);

                string glbA = Path.Combine(tempDir, "fixture_a.glb");
                string glbB = Path.Combine(tempDir, "fixture_b.glb");
                var glbRepA = ModelInterchangeExporter.Export(converter, glbA, ModelExportProfile.VisualizationWebGlb);
                var glbRepB = ModelInterchangeExporter.Export(converter, glbB, ModelExportProfile.VisualizationWebGlb);

                Assert.True(glbRepA.IsValid, string.Join("; ", glbRepA.GltfValidation?.Errors ?? new List<string>()));
                Assert.Equal(glbRepA.Sha256Hex, glbRepB.Sha256Hex);
                Assert.Equal(File.ReadAllBytes(glbA), File.ReadAllBytes(glbB));

                string fbxA = Path.Combine(tempDir, "fixture_a.fbx");
                string fbxB = Path.Combine(tempDir, "fixture_b.fbx");
                var fbxRepA = ModelInterchangeExporter.Export(converter, fbxA, ModelExportProfile.ModelingMaya);
                var fbxRepB = ModelInterchangeExporter.Export(converter, fbxB, ModelExportProfile.ModelingMaya);

                Assert.True(fbxRepA.IsValid, string.Join("; ", fbxRepA.FbxValidation?.Errors ?? new List<string>()));
                Assert.Equal(fbxRepA.Sha256Hex, fbxRepB.Sha256Hex);
                Assert.Equal(File.ReadAllBytes(fbxA), File.ReadAllBytes(fbxB));
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        // ------------------------------------------------------------------
        // Helpers
        // ------------------------------------------------------------------

        private static SyntheticImported BuildFullFeaturedSyntheticRig(int uvChannelCount, bool includeSecondClip)
        {
            var root = new ImportedFrame { Name = "SceneRoot", LocalPosition = Vector3.Zero, LocalRotation = Vector3.Zero, LocalScale = Vector3.One };
            var hips = new ImportedFrame { Name = "Hips", LocalPosition = new Vector3(0f, 1f, 0f), LocalRotation = Vector3.Zero, LocalScale = Vector3.One };
            var spine = new ImportedFrame { Name = "Spine", LocalPosition = new Vector3(0f, 0.5f, 0f), LocalRotation = Vector3.Zero, LocalScale = Vector3.One };
            var heroMeshFrame = new ImportedFrame { Name = "HeroMesh", LocalPosition = Vector3.Zero, LocalRotation = Vector3.Zero, LocalScale = Vector3.One };
            var propFrame = new ImportedFrame { Name = "UnrelatedProp", LocalPosition = new Vector3(3f, 0f, 0f), LocalRotation = Vector3.Zero, LocalScale = Vector3.One };

            root.AddChild(hips);
            hips.AddChild(spine);
            root.AddChild(heroMeshFrame);
            root.AddChild(propFrame);

            var hasUv = new bool[8];
            for (int u = 0; u < Math.Clamp(uvChannelCount, 0, 8); u++)
            {
                hasUv[u] = true;
            }

            float[][] MakeUvs(float baseU, float baseV)
            {
                var uvs = new float[8][];
                for (int u = 0; u < 8; u++)
                {
                    uvs[u] = hasUv[u]
                        ? new[] { baseU + u * 0.05f, baseV + u * 0.03f }
                        : Array.Empty<float>();
                }
                return uvs;
            }

            var heroMesh = new ImportedMesh
            {
                Path = heroMeshFrame.Path,
                SourceMeshName = "HeroBody",
                GeometryKey = "hero_body_geo",
                TargetFrame = heroMeshFrame,
                hasNormal = true,
                hasTangent = true,
                hasColor = true,
                hasUV = hasUv,
                VertexList = new List<ImportedVertex>
                {
                    new()
                    {
                        Vertex = new Vector3(-0.5f, 0f, 0f),
                        Normal = new Vector3(0f, 0f, 1f),
                        Tangent = new Vector4(1f, 0f, 0f, 1f),
                        Color = new Color(1f, 0.2f, 0.2f, 1f),
                        UV = MakeUvs(0.1f, 0.2f),
                        BoneIndices = new[] { 0, 1, 0, 0 },
                        Weights = new[] { 0.75f, 0.25f, 0f, 0f }
                    },
                    new()
                    {
                        Vertex = new Vector3(0.5f, 0f, 0f),
                        Normal = new Vector3(0f, 0f, 1f),
                        Tangent = new Vector4(1f, 0f, 0f, 1f),
                        Color = new Color(0.2f, 1f, 0.2f, 1f),
                        UV = MakeUvs(0.9f, 0.2f),
                        BoneIndices = new[] { 0, 1, 0, 0 },
                        Weights = new[] { 0.5f, 0.5f, 0f, 0f }
                    },
                    new()
                    {
                        Vertex = new Vector3(0f, 1.5f, 0f),
                        Normal = new Vector3(0f, 0f, 1f),
                        Tangent = new Vector4(1f, 0f, 0f, 1f),
                        Color = new Color(0.2f, 0.2f, 1f, 1f),
                        UV = MakeUvs(0.5f, 0.9f),
                        BoneIndices = new[] { 1, 0, 0, 0 },
                        Weights = new[] { 1f, 0f, 0f, 0f }
                    }
                },
                SubmeshList = new List<ImportedSubmesh>
                {
                    new()
                    {
                        Material = "HeroPbrMat",
                        FaceList = new List<ImportedFace>
                        {
                            new() { VertexIndices = new[] { 0, 1, 2 } }
                        }
                    }
                },
                BoneList = new List<ImportedBone>
                {
                    new() { Path = hips.Path, Matrix = CreateTranslationBindPose(0f, -1f, 0f) },
                    new() { Path = spine.Path, Matrix = CreateTranslationBindPose(0f, -1.5f, 0f) }
                }
            };

            var propMesh = new ImportedMesh
            {
                Path = propFrame.Path,
                SourceMeshName = "PropCube",
                GeometryKey = "prop_cube_geo",
                TargetFrame = propFrame,
                hasNormal = true,
                hasUV = new[] { true },
                VertexList = new List<ImportedVertex>
                {
                    new() { Vertex = new Vector3(0f, 0f, 0f), Normal = new Vector3(0f, 1f, 0f), UV = new[] { new[] { 0f, 0f } } },
                    new() { Vertex = new Vector3(1f, 0f, 0f), Normal = new Vector3(0f, 1f, 0f), UV = new[] { new[] { 1f, 0f } } },
                    new() { Vertex = new Vector3(0f, 0f, 1f), Normal = new Vector3(0f, 1f, 0f), UV = new[] { new[] { 0f, 1f } } }
                },
                SubmeshList = new List<ImportedSubmesh>
                {
                    new()
                    {
                        Material = "PropMat",
                        FaceList = new List<ImportedFace> { new() { VertexIndices = new[] { 0, 1, 2 } } }
                    }
                }
            };

            var albedoPng = CreateTinyPngBytes(220, 180, 140, 255);
            var imported = new SyntheticImported
            {
                RootFrame = root,
                MeshList = new List<ImportedMesh> { heroMesh, propMesh },
                MaterialList = new List<ImportedMaterial>
                {
                    new()
                    {
                        Name = "HeroPbrMat",
                        Diffuse = new Color(0.9f, 0.85f, 0.8f, 1f),
                        Metallic = 0.6f,
                        Roughness = 0.35f,
                        Ior = 1.5f,
                        DoubleSided = true,
                        UnityShaderMetadata = new ImportedUnityShaderMetadata
                        {
                            ShaderName = "Universal Render Pipeline/Lit",
                            FloatProperties = new Dictionary<string, float> { ["_CustomRimPower"] = 2.5f },
                            Keywords = new List<string> { "_METALLICSPECGLOSSMAP" }
                        },
                        Textures = new List<ImportedMaterialTexture>
                        {
                            new() { Name = "HeroAlbedo.png", Dest = 0, Scale = new Vector2(1f, 1f) }
                        }
                    },
                    new()
                    {
                        Name = "PropMat",
                        Diffuse = new Color(0.5f, 0.5f, 0.5f, 1f)
                    }
                },
                TextureList = new List<ImportedTexture>
                {
                    new(new MemoryStream(albedoPng), "HeroAlbedo.png")
                },
                MorphList = new List<ImportedMorph>
                {
                    new()
                    {
                        Path = heroMeshFrame.Path,
                        Channels = new List<ImportedMorphChannel>
                        {
                            new()
                            {
                                Name = "Smile",
                                KeyframeList = new List<ImportedMorphKeyframe>
                                {
                                    new()
                                    {
                                        Weight = 100f,
                                        hasNormals = true,
                                        hasTangents = true,
                                        VertexList = new List<ImportedMorphVertex>
                                        {
                                            new()
                                            {
                                                Index = 2,
                                                Vertex = new ImportedVertex
                                                {
                                                    Vertex = new Vector3(0f, 0.2f, 0.05f),
                                                    Normal = new Vector3(0f, 0.1f, 0f),
                                                    Tangent = new Vector4(0.05f, 0f, 0f, 1f)
                                                }
                                            }
                                        }
                                    }
                                }
                            },
                            new()
                            {
                                Name = "Blink",
                                KeyframeList = new List<ImportedMorphKeyframe>
                                {
                                    new()
                                    {
                                        Weight = 100f,
                                        hasNormals = true,
                                        VertexList = new List<ImportedMorphVertex>
                                        {
                                            new()
                                            {
                                                Index = 1,
                                                Vertex = new ImportedVertex
                                                {
                                                    Vertex = new Vector3(0f, -0.05f, 0f),
                                                    Normal = new Vector3(0f, 0f, 0.1f)
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                },
                CameraList = new List<ImportedCamera>
                {
                    new() { Name = "MainCam", Path = root.Path, FieldOfViewDegrees = 60f }
                },
                LightList = new List<ImportedLight>
                {
                    new() { Name = "Sun", Path = root.Path, Type = ImportedLightType.Directional, Intensity = 1.5f }
                }
            };

            var idleClip = new ImportedKeyframedAnimation { Name = "Idle", SampleRate = 30f };
            var spineTrack = idleClip.FindTrack(spine.Path);
            spineTrack.Translations.Add(new ImportedKeyframe<Vector3>(0f, new Vector3(0f, 0.5f, 0f)));
            spineTrack.Translations.Add(new ImportedKeyframe<Vector3>(1f, new Vector3(0f, 0.55f, 0f)));
            spineTrack.Rotations.Add(new ImportedKeyframe<Vector3>(0f, new Vector3(0f, 0f, 0f)));
            spineTrack.Rotations.Add(new ImportedKeyframe<Vector3>(1f, new Vector3(0f, 15f, 0f)));
            var morphTrack = idleClip.FindTrack(heroMeshFrame.Path);
            var smileBs = morphTrack.FindOrCreateBlendShape("Smile");
            smileBs.Keyframes.Add(new ImportedKeyframe<float>(0f, 0f));
            smileBs.Keyframes.Add(new ImportedKeyframe<float>(1f, 80f));
            imported.AnimationList.Add(idleClip);

            if (includeSecondClip)
            {
                var waveClip = new ImportedKeyframedAnimation { Name = "Wave", SampleRate = 60f };
                var waveTrack = waveClip.FindTrack(hips.Path);
                waveTrack.Rotations.Add(new ImportedKeyframe<Vector3>(0f, new Vector3(0f, 0f, 0f)));
                waveTrack.Rotations.Add(new ImportedKeyframe<Vector3>(0.5f, new Vector3(10f, 0f, 0f)));
                waveTrack.Rotations.Add(new ImportedKeyframe<Vector3>(1.0f, new Vector3(0f, 0f, 0f)));
                imported.AnimationList.Add(waveClip);
            }

            return imported;
        }

        private static Matrix4x4 CreateTranslationBindPose(float tx, float ty, float tz)
        {
            var m = new Matrix4x4();
            m.M00 = 1f; m.M11 = 1f; m.M22 = 1f; m.M33 = 1f;
            m.M30 = tx; m.M31 = ty; m.M32 = tz;
            return m;
        }

        private static byte[] CreateTinyPngBytes(byte r, byte g, byte b, byte a)
        {
            using var bmp = new SKBitmap(4, 4, SKColorType.Rgba8888, SKAlphaType.Unpremul);
            bmp.Erase(new SKColor(r, g, b, a));
            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Png, 100);
            return data.ToArray();
        }

        private static string ResolveFixturePath(string relativePath)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                var candidate = Path.Combine(dir.FullName, "AssetStudio.Tests", "Fixtures", "Unity", relativePath.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(candidate))
                {
                    return candidate;
                }
                dir = dir.Parent;
            }
            return Path.Combine("AssetStudio.Tests", "Fixtures", "Unity", relativePath.Replace('/', Path.DirectorySeparatorChar));
        }

        private static void AssertVec3Near(NumVec3 expected, NumVec3 actual, float tol)
        {
            Assert.InRange(MathF.Abs(expected.X - actual.X), 0f, tol);
            Assert.InRange(MathF.Abs(expected.Y - actual.Y), 0f, tol);
            Assert.InRange(MathF.Abs(expected.Z - actual.Z), 0f, tol);
        }

        private static string CreateTempDirectory(string prefix)
        {
            var path = Path.Combine(Path.GetTempPath(), $"as_{prefix}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(path);
            return path;
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup for test temp directories.
            }
        }
    }
}
