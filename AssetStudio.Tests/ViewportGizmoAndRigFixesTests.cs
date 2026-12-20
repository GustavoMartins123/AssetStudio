#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AssetStudio;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Xunit;
using NumMat4 = System.Numerics.Matrix4x4;
using NumQuat = System.Numerics.Quaternion;
using NumVec3 = System.Numerics.Vector3;

namespace AssetStudio.Tests
{
    public sealed class ViewportGizmoAndRigFixesTests
    {
        [Fact]
        public void MeshPreviewControl_ApplyPreparedAvatarPreview_ClearsUnifiedAssetPreviewMode()
        {
            var control = new MeshPreviewControl();
            var mesh = CreateSyntheticCubeMesh(invertedWinding: false);
            var snapshot = UnifiedSingleAssetSceneBuilder.BuildMeshOrGroupSnapshot(
                new[] { new UnifiedMeshPartInput { Mesh = mesh, Name = "TestProp" } },
                "TestProp");

            control.LoadUnifiedAssetScene(snapshot);
            Assert.True(control.IsUnifiedAssetPreviewActive);
            Assert.True(control.IsUnifiedSceneRendererActive);

            var prepared = MeshPreviewControl.PrepareSkeletonOnlyAvatarGLData(
                new[] { OpenTK.Mathematics.Vector3.Zero, new OpenTK.Mathematics.Vector3(0f, 1f, 0f) },
                new[] { -1, 0 },
                new[] { "Root", "Spine" },
                boneScale: 1f);
            Assert.NotNull(prepared);

            control.ApplyPreparedAvatarPreview(prepared!);
            Assert.False(control.IsUnifiedAssetPreviewActive);
            Assert.False(control.IsUnifiedSceneRendererActive);
        }

        [Fact]
        public void Scene3DMeshGeometryBuilder_AutoRepairsInvertedWindingAgainstOutwardNormals()
        {
            var normalCube = CreateSyntheticCubeMesh(invertedWinding: false);
            var invertedCube = CreateSyntheticCubeMesh(invertedWinding: true);

            var builtNormal = Scene3DMeshGeometryBuilder.BuildFromMesh(normalCube);
            var builtRepaired = Scene3DMeshGeometryBuilder.BuildFromMesh(invertedCube);

            Assert.True(builtNormal.IsValid);
            Assert.True(builtRepaired.IsValid);

            Assert.True(CountPositiveWindingNormalDots(builtNormal) == builtNormal.Indices.Length / 3);
            Assert.True(CountPositiveWindingNormalDots(builtRepaired) == builtRepaired.Indices.Length / 3);
        }

        [Fact]
        public void MaterialPbrApproximationResolver_DetectsIntCullOffAndShaderLabCullOff()
        {
            var matIntCull = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
            matIntCull.m_Name = "SyntheticPropMat";
            matIntCull.m_SavedProperties = (UnityPropertySheet)RuntimeHelpers.GetUninitializedObject(typeof(UnityPropertySheet));
            matIntCull.m_SavedProperties.m_TexEnvs = Array.Empty<KeyValuePair<string, UnityTexEnv>>();
            matIntCull.m_SavedProperties.m_Floats = Array.Empty<KeyValuePair<string, float>>();
            matIntCull.m_SavedProperties.m_Ints = new[] { new KeyValuePair<string, int>("_Cull", 0) };
            matIntCull.m_SavedProperties.m_Colors = Array.Empty<KeyValuePair<string, Color>>();

            var surface = MaterialPbrApproximationResolver.Resolve(matIntCull, "Universal Render Pipeline/Lit");
            Assert.True(surface.IsDoubleSided);
        }

        [Fact]
        public void Scene3DGizmoMath_AnchorParentWorldMatrix_PreventsTeleportWhenAncestorsMissing()
        {
            var realParentLH = NumMat4.CreateScale(2f)
                * NumMat4.CreateRotationY(0.6f)
                * NumMat4.CreateTranslation(new NumVec3(12f, -3f, 25f));
            var localPos = new NumVec3(1.5f, 2.0f, -0.5f);
            var localRot = NumQuat.CreateFromYawPitchRoll(0.35f, -0.2f, 0.1f);
            var localScale = new NumVec3(1f, 1.25f, 1f);

            var trueWorldLH = Scene3DGizmoMath.BuildUnityLocalMatrixLH(localPos, localRot, localScale) * realParentLH;
            var itemWorldRH = Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(trueWorldLH);

            // Simulate streaming mode where parent Transform was NOT loaded in memory (resolvedParentWorldLH = null)
            var anchoredParent = Scene3DGizmoMath.AnchorParentWorldMatrixLH(
                itemWorldRH,
                localPos,
                localRot,
                localScale,
                resolvedParentWorldLH: null);

            var vm = new SceneTransformEditorViewModel(
                "Crate",
                "level0",
                gameObjectPathId: 10,
                transformPathId: 20,
                initialLocalPos: localPos,
                initialLocalRot: localRot,
                initialLocalScale: localScale,
                initialIsActive: true,
                initialLayer: 0,
                parentWorldMatrixLH: anchoredParent);

            var liveWorldRH = vm.ComputeLiveWorldMatrixRH();
            Assert.True(NumVec3.Distance(liveWorldRH.Translation, itemWorldRH.Translation) < 1e-3f);

            // Move in right-handed viewport along +X by +3m and verify world pivot moves by exactly +3m
            var movedWorldRH = itemWorldRH.Translation + new NumVec3(3f, 0f, 0f);
            var nextLocalPos = Scene3DGizmoMath.WorldPositionRHToLocalPositionLH(movedWorldRH, anchoredParent);
            vm.ApplyFromGizmo(nextLocalPos, localRot, localScale);

            var updatedWorldRH = vm.ComputeLiveWorldMatrixRH();
            Assert.True(NumVec3.Distance(updatedWorldRH.Translation, movedWorldRH) < 1e-3f);
            Assert.Contains("World:", vm.WorldPositionReadout, StringComparison.Ordinal);
        }

        [Fact]
        public void Scene3DGizmoMath_HitTestAndRotationDelta_MatchAllThreeAxes()
        {
            var pivot = new NumVec3(5f, 2f, -3f);
            float scale = 2.0f;

            // Translate mode: ray aiming directly through X arrow midpoint
            var camOrigin = pivot + new NumVec3(0.9f, 0f, 8f);
            var hitX = Scene3DGizmoMath.HitTestGizmo(
                camOrigin,
                NumVec3.Normalize((pivot + new NumVec3(1.0f, 0f, 0f)) - camOrigin),
                pivot, NumVec3.UnitX, NumVec3.UnitY, NumVec3.UnitZ, scale, Scene3DGizmoMode.Translate);
            Assert.Equal(Scene3DGizmoAxis.X, hitX);

            // Translate mode: ray aiming directly through Y arrow midpoint
            var hitY = Scene3DGizmoMath.HitTestGizmo(
                camOrigin,
                NumVec3.Normalize((pivot + new NumVec3(0f, 1.0f, 0f)) - camOrigin),
                pivot, NumVec3.UnitX, NumVec3.UnitY, NumVec3.UnitZ, scale, Scene3DGizmoMode.Translate);
            Assert.Equal(Scene3DGizmoAxis.Y, hitY);

            // Rotate mode: ray aiming directly at Z ring point (pivot + radius * UnitX)
            var zRingCam = pivot + new NumVec3(0f, 0f, 10f);
            var zRingTarget = pivot + new NumVec3(scale * 0.95f, 0f, 0f);
            var hitZRing = Scene3DGizmoMath.HitTestGizmo(
                zRingCam,
                NumVec3.Normalize(zRingTarget - zRingCam),
                pivot, NumVec3.UnitX, NumVec3.UnitY, NumVec3.UnitZ, scale, Scene3DGizmoMode.Rotate);
            Assert.Equal(Scene3DGizmoAxis.Z, hitZRing);

            // Scale mode: ray aiming directly at center cube returns Uniform
            var hitUniform = Scene3DGizmoMath.HitTestGizmo(
                zRingCam,
                NumVec3.Normalize(pivot - zRingCam),
                pivot, NumVec3.UnitX, NumVec3.UnitY, NumVec3.UnitZ, scale, Scene3DGizmoMode.Scale);
            Assert.Equal(Scene3DGizmoAxis.Uniform, hitUniform);

            // Verify right-handed +90deg rotation around world Y matches viewport rotation after LH->RH conversion
            var parentLH = NumMat4.Identity;
            var newLocalRotLH = Scene3DGizmoMath.ApplyWorldRotationDeltaRHToLocalLH(
                NumQuat.Identity,
                parentLH,
                NumVec3.UnitY,
                MathF.PI * 0.5f);
            var rotatedRH = Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(NumMat4.CreateFromQuaternion(newLocalRotLH));
            var expectedRH = NumMat4.CreateFromAxisAngle(NumVec3.UnitY, MathF.PI * 0.5f);
            var vActual = NumVec3.TransformNormal(NumVec3.UnitX, rotatedRH);
            var vExpected = NumVec3.TransformNormal(NumVec3.UnitX, expectedRH);
            Assert.True(NumVec3.Distance(vActual, vExpected) < 1e-4f);
        }

        [Fact]
        public void SceneTransformEditorViewModel_AcceptsDecimalCommaAndTracksGizmoMode()
        {
            var vm = new SceneTransformEditorViewModel(
                "Lamp",
                "level0",
                gameObjectPathId: 1,
                transformPathId: 2,
                initialLocalPos: NumVec3.Zero,
                initialLocalRot: NumQuat.Identity,
                initialLocalScale: NumVec3.One,
                initialIsActive: true,
                initialLayer: 0,
                parentWorldMatrixLH: NumMat4.Identity);

            vm.PositionXText = "2,5";
            Assert.False(vm.HasValidationErrors);
            Assert.Equal(2.5f, vm.PositionX, 4);

            vm.SetRotateModeCommand.Execute(null);
            Assert.True(vm.IsRotateMode);
            Assert.Equal(Scene3DGizmoMode.Rotate, vm.GizmoMode);

            vm.ToggleGizmoSpaceCommand.Execute(null);
            Assert.True(vm.IsLocalSpace);
            Assert.Equal("Local", vm.GizmoSpaceLabel);
        }

        [Fact]
        public void ModelConverter_StandaloneSkinnedMeshWithoutRendererOrAvatar_SynthesizesBindPoseBonesAndExportsFbxAndGlb()
        {
            var mesh = CreateSyntheticStandaloneSkinnedMesh();
            var conv = ModelConverter.CreateFromModelGroup(
                "StandaloneOutfit",
                rootGameObject: null,
                new[] { mesh },
                renderers: null,
                avatar: null,
                animationClips: null,
                imageFormat: ImageFormat.Png);

            Assert.Single(conv.MeshList);
            var importedMesh = conv.MeshList[0];
            Assert.NotNull(importedMesh.BoneList);
            Assert.Equal(2, importedMesh.BoneList.Count);
            Assert.All(importedMesh.BoneList, b => Assert.False(string.IsNullOrWhiteSpace(b.Path)));

            var skeletonNode = conv.RootFrame.FindChild("BindPoseSkeleton", recursive: false);
            Assert.NotNull(skeletonNode);
            Assert.Equal(2, skeletonNode!.Count);

            var tmpDir = Path.Combine(Path.GetTempPath(), "as_bindpose_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            try
            {
                var fbxPath = Path.Combine(tmpDir, "outfit.fbx");
                ModelExporter.ExportFbx(fbxPath, conv, skins: true, animation: false, blendShape: false, castToBone: false, boneSize: 10f, scaleFactor: 1f, versionIndex: 3, isAscii: false, writeExportReport: true);
                Assert.True(File.Exists(fbxPath));
                Assert.True(new FileInfo(fbxPath).Length > 0);
                var reportPath = Path.Combine(tmpDir, "outfit.fbx-export-report.txt");
                Assert.True(File.Exists(reportPath));
                var reportText = File.ReadAllText(reportPath);
                Assert.Contains("Exported skins: 1", reportText, StringComparison.Ordinal);
                Assert.Contains("Candidate bone bindings: 2", reportText, StringComparison.Ordinal);
                Assert.Contains("Active FBX skin clusters: 2", reportText, StringComparison.Ordinal);

                var glbPath = Path.Combine(tmpDir, "outfit.glb");
                ModelExporter.ExportGltf(glbPath, conv, binary: true, skins: true, animation: false, blendShape: false, scaleFactor: 1f);
                Assert.True(File.Exists(glbPath));
                Assert.True(new FileInfo(glbPath).Length > 0);
                var glbText = System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(glbPath));
                Assert.Contains("\"skins\"", glbText, StringComparison.Ordinal);
                Assert.Contains("BindPoseSkeleton", glbText, StringComparison.Ordinal);
            }
            finally
            {
                try { Directory.Delete(tmpDir, recursive: true); } catch { }
            }
        }

        private static int CountPositiveWindingNormalDots(Scene3DMeshGeometryPayload payload)
        {
            int pos = 0;
            var v = payload.InterleavedPosNormUv;
            var idx = payload.Indices;
            const int stride = Scene3DMeshGeometryBuilder.VertexFloatStride;
            for (int i = 0; i + 2 < idx.Length; i += 3)
            {
                int a = idx[i] * stride;
                int b = idx[i + 1] * stride;
                int c = idx[i + 2] * stride;
                var p0 = new NumVec3(v[a], v[a + 1], v[a + 2]);
                var p1 = new NumVec3(v[b], v[b + 1], v[b + 2]);
                var p2 = new NumVec3(v[c], v[c + 1], v[c + 2]);
                var n = new NumVec3(v[a + 3] + v[b + 3] + v[c + 3], v[a + 4] + v[b + 4] + v[c + 4], v[a + 5] + v[b + 5] + v[c + 5]);
                if (NumVec3.Dot(NumVec3.Cross(p1 - p0, p2 - p0), n) > 0f)
                {
                    pos++;
                }
            }
            return pos;
        }

        private static Mesh CreateSyntheticCubeMesh(bool invertedWinding)
        {
            var mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
            typeof(Mesh).GetField("m_ProcessLock", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.SetValue(mesh, new object());
            typeof(Mesh).GetField("m_DataProcessed", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.SetValue(mesh, true);
            mesh.m_Name = invertedWinding ? "InvertedCube" : "NormalCube";
            var verts = new List<float>();
            var norms = new List<float>();
            var uvs = new List<float>();
            var indices = new List<uint>();

            void AddQuad(NumVec3 p0, NumVec3 p1, NumVec3 p2, NumVec3 p3, NumVec3 n)
            {
                uint baseIdx = (uint)(verts.Count / 3);
                foreach (var p in new[] { p0, p1, p2, p3 })
                {
                    verts.Add(p.X); verts.Add(p.Y); verts.Add(p.Z);
                    norms.Add(n.X); norms.Add(n.Y); norms.Add(n.Z);
                    uvs.Add(0f); uvs.Add(0f);
                }

                // Unity LH CW triangles have RH_Cross(p1-p0, p2-p0) aligned with outward normal n
                if (!invertedWinding)
                {
                    indices.Add(baseIdx + 0); indices.Add(baseIdx + 1); indices.Add(baseIdx + 2);
                    indices.Add(baseIdx + 0); indices.Add(baseIdx + 2); indices.Add(baseIdx + 3);
                }
                else
                {
                    indices.Add(baseIdx + 0); indices.Add(baseIdx + 2); indices.Add(baseIdx + 1);
                    indices.Add(baseIdx + 0); indices.Add(baseIdx + 3); indices.Add(baseIdx + 2);
                }
            }

            AddQuad(new(-1, -1, 1), new(1, -1, 1), new(1, 1, 1), new(-1, 1, 1), new(0, 0, 1));
            AddQuad(new(1, -1, -1), new(-1, -1, -1), new(-1, 1, -1), new(1, 1, -1), new(0, 0, -1));
            AddQuad(new(1, -1, 1), new(1, -1, -1), new(1, 1, -1), new(1, 1, 1), new(1, 0, 0));
            AddQuad(new(-1, -1, -1), new(-1, -1, 1), new(-1, 1, 1), new(-1, 1, -1), new(-1, 0, 0));
            AddQuad(new(-1, 1, 1), new(1, 1, 1), new(1, 1, -1), new(-1, 1, -1), new(0, 1, 0));
            AddQuad(new(-1, -1, -1), new(1, -1, -1), new(1, -1, 1), new(-1, -1, 1), new(0, -1, 0));

            mesh.m_VertexCount = verts.Count / 3;
            mesh.m_Vertices = verts.ToArray();
            mesh.m_Normals = norms.ToArray();
            mesh.m_UV0 = uvs.ToArray();
            mesh.m_Indices = indices;
            mesh.m_SubMeshes = new[]
            {
                new SubMesh
                {
                    firstByte = 0,
                    indexCount = (uint)indices.Count,
                    topology = (GfxPrimitiveType)0,
                    firstVertex = 0,
                    vertexCount = (uint)mesh.m_VertexCount
                }
            };
            return mesh;
        }

        private static Mesh CreateSyntheticStandaloneSkinnedMesh()
        {
            var mesh = CreateSyntheticCubeMesh(invertedWinding: false);
            mesh.m_Name = "StandaloneOutfit";

            var skin = new BoneWeights4[mesh.m_VertexCount];
            for (int i = 0; i < mesh.m_VertexCount; i++)
            {
                bool upper = mesh.m_Vertices![i * 3 + 1] >= 0f;
                skin[i] = new BoneWeights4
                {
                    boneIndex = new[] { upper ? 1 : 0, upper ? 0 : 1, 0, 0 },
                    weight = new[] { 0.75f, 0.25f, 0f, 0f }
                };
            }
            mesh.m_Skin = skin;
            mesh.m_BoneNameHashes = new[] { 0x11111111u, 0x22222222u };

            // BindPose is inverse(boneRestWorld): bone0 at (0, -0.5, 0), bone1 at (0, +0.5, 0)
            var bp0 = AssetStudio.Matrix4x4.Translate(new AssetStudio.Vector3(0f, 0.5f, 0f));
            var bp1 = AssetStudio.Matrix4x4.Translate(new AssetStudio.Vector3(0f, -0.5f, 0f));
            mesh.m_BindPose = new[] { bp0, bp1 };
            return mesh;
        }

        [Fact]
        public void RealFixture60005_BindPosePositionAndGltfExportIbm_MatchCanonicalColumnVectorLayout()
        {
            using var manager = new AssetsManager();
            manager.LoadFiles(UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture"));

            var skinnedMesh = manager.assetsFileList
                .SelectMany(sf => sf.Objects.OfType<Mesh>())
                .Single(m => m.m_Name == "fixture_skinned");
            skinnedMesh.EnsureProcessed();

            Assert.NotNull(skinnedMesh.m_BindPose);
            Assert.Equal(2, skinnedMesh.m_BindPose!.Length);
            Assert.Equal(-0.5f, skinnedMesh.m_BindPose[1].M03, 5);
            Assert.Equal(0f, skinnedMesh.m_BindPose[1].M30, 5);

            var bone1Pos = MeshPreviewSkeletonBuilder.GetBindPosePosition(skinnedMesh.m_BindPose[1]);
            Assert.Equal(0.5f, bone1Pos.X, 4);
            Assert.Equal(0f, bone1Pos.Y, 4);
            Assert.Equal(0f, bone1Pos.Z, 4);

            var bindPoseInverses = MeshPreviewSkeletonBuilder.BuildBindPoseInverses(skinnedMesh.m_BindPose, 2, out var restPositions);
            Assert.Equal(2, bindPoseInverses.Length);
            Assert.Equal(0.5f, restPositions[1].X, 4);
            Assert.Equal(0f, restPositions[1].Y, 4);
            Assert.Equal(0f, restPositions[1].Z, 4);

            var rootGo = manager.assetsFileList
                .SelectMany(sf => sf.Objects.OfType<GameObject>())
                .Single(go => go.m_Name == "FixtureRoot");

            var tmpDir = Path.Combine(Path.GetTempPath(), "as_fixture_bindpose_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            try
            {
                using var conv = new ModelConverter(rootGo, ImageFormat.Png);
                var glbPath = Path.Combine(tmpDir, "fixture.glb");
                ModelExporter.ExportGltf(glbPath, conv, binary: true, skins: true, animation: false, blendShape: false, scaleFactor: 1f);

                byte[] glb = File.ReadAllBytes(glbPath);
                int jsonLength = BinaryPrimitives.ReadInt32LittleEndian(glb.AsSpan(12, 4));
                using var doc = JsonDocument.Parse(glb.AsMemory(20, jsonLength));
                var root = doc.RootElement;
                var nodes = root.GetProperty("nodes");
                var skin = root.GetProperty("skins")[0];
                var joints = skin.GetProperty("joints");

                int bone1JointIndex = -1;
                for (int j = 0; j < joints.GetArrayLength(); j++)
                {
                    int nodeIdx = joints[j].GetInt32();
                    if (nodes[nodeIdx].TryGetProperty("name", out var nameEl) && nameEl.GetString() == "bone1")
                    {
                        bone1JointIndex = j;
                        break;
                    }
                }
                Assert.True(bone1JointIndex >= 0, "Expected 'bone1' in exported glTF skin joints.");

                var ibmAccessor = root.GetProperty("accessors")[skin.GetProperty("inverseBindMatrices").GetInt32()];
                var ibmView = root.GetProperty("bufferViews")[ibmAccessor.GetProperty("bufferView").GetInt32()];
                int viewOffset = ibmView.TryGetProperty("byteOffset", out var vo) ? vo.GetInt32() : 0;
                int accessorOffset = ibmAccessor.TryGetProperty("byteOffset", out var ao) ? ao.GetInt32() : 0;
                int binChunkDataStart = 28 + jsonLength;
                int matStart = binChunkDataStart + viewOffset + accessorOffset + bone1JointIndex * 64;

                float tx = BinaryPrimitives.ReadSingleLittleEndian(glb.AsSpan(matStart + 12 * 4, 4));
                float ty = BinaryPrimitives.ReadSingleLittleEndian(glb.AsSpan(matStart + 13 * 4, 4));
                float tz = BinaryPrimitives.ReadSingleLittleEndian(glb.AsSpan(matStart + 14 * 4, 4));
                Assert.True(MathF.Abs(tx) > 0.1f, $"Expected non-zero glTF IBM X translation for bone1, got ({tx}, {ty}, {tz}).");
                Assert.Equal(0.5f, tx, 4);
                Assert.Equal(0f, ty, 4);
                Assert.Equal(0f, tz, 4);
            }
            finally
            {
                try { Directory.Delete(tmpDir, recursive: true); } catch { }
            }
        }
    }
}
