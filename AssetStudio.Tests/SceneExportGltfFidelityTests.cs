#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using Xunit;
using NumMat4 = System.Numerics.Matrix4x4;
using NumQuat = System.Numerics.Quaternion;
using NumVec3 = System.Numerics.Vector3;

namespace AssetStudio.Tests
{
    /// <summary>
    /// Engine-generic synthetic tests covering glTF skeleton isolation, shared-skeleton multi-part merging,
    /// keyword-gated emission handling, stale _Mode=0 alpha override protection, and submesh material slot clamping.
    /// </summary>
    public sealed class SceneExportGltfFidelityTests
    {
        // =====================================================================
        // 1. Skeleton Isolation Under Shared Environment & Static Mesh Parents
        // =====================================================================

        [Fact]
        public void UnrelatedSkinnedRigsUnderEnvironment_DoNotMergeAcrossContainer_AndStaticMeshParentStaysNonBone()
        {
            var tempRoot = CreateTempDirectory("gltf_rig_isolation");
            try
            {
                var sceneRoot = new ImportedFrame { Name = "SceneRoot", LocalScale = Vector3.One };
                var environment = new ImportedFrame { Name = "Environment", LocalScale = Vector3.One };
                var roomA = new ImportedFrame { Name = "RoomA", LocalPosition = new Vector3(10f, 0f, 0f), LocalScale = Vector3.One };
                var staticFloor = new ImportedFrame { Name = "StaticFloor", LocalPosition = new Vector3(0f, -0.5f, 0f), LocalScale = Vector3.One };
                var props = new ImportedFrame { Name = "Props", LocalPosition = new Vector3(-5f, 0f, 3f), LocalScale = Vector3.One };

                // Static mesh parent holding a skinned child rig (must NOT become a bone or Armature!)
                var propHouse = new ImportedFrame { Name = "PropHouse", LocalPosition = new Vector3(2f, 0.3f, -1f), LocalScale = Vector3.One };
                var catSpine = new ImportedFrame { Name = "CatSpine", LocalPosition = new Vector3(0f, 0.25f, 0f), LocalScale = Vector3.One };
                var catTail = new ImportedFrame { Name = "CatTail", LocalPosition = new Vector3(0f, 0.1f, -0.4f), LocalScale = Vector3.One };
                var catMeshFrame = new ImportedFrame { Name = "CatMesh", LocalScale = Vector3.One };

                // Small scaled multi-part rig under Props
                var critter = new ImportedFrame { Name = "Critter", LocalPosition = new Vector3(-1f, 0f, 2f), LocalScale = new Vector3(0.05f, 0.05f, 0.05f) };
                var critterRoot = new ImportedFrame { Name = "CritterRoot", LocalPosition = new Vector3(0f, 1f, 0f), LocalScale = Vector3.One };
                var critterTip = new ImportedFrame { Name = "CritterTip", LocalPosition = new Vector3(0f, 0f, 2f), LocalScale = Vector3.One };
                var critterBodyFrame = new ImportedFrame { Name = "CritterBody", LocalScale = Vector3.One };
                var critterHeadFrame = new ImportedFrame { Name = "CritterHead", LocalScale = Vector3.One };

                // Separate multi-part character under RoomA (Body uses [Hips, Spine], Hair uses [Head] under Spine)
                var characterA = new ImportedFrame { Name = "CharacterA", LocalPosition = new Vector3(4f, 0f, -2f), LocalRotation = new Vector3(0f, 45f, 0f), LocalScale = Vector3.One };
                var charHips = new ImportedFrame { Name = "Hips", LocalPosition = new Vector3(0f, 1f, 0f), LocalScale = Vector3.One };
                var charSpine = new ImportedFrame { Name = "Spine", LocalPosition = new Vector3(0f, 0.5f, 0f), LocalScale = Vector3.One };
                var charHead = new ImportedFrame { Name = "Head", LocalPosition = new Vector3(0f, 0.4f, 0f), LocalScale = Vector3.One };
                var charBodyFrame = new ImportedFrame { Name = "CharBody", LocalScale = Vector3.One };
                var charHairFrame = new ImportedFrame { Name = "CharHair", LocalPosition = new Vector3(0f, 0.1f, 0f), LocalScale = Vector3.One };

                // Independent ribbon rig whose root bone hangs directly off Props (container with static children!)
                var ribbonBone1 = new ImportedFrame { Name = "RibbonBone1", LocalPosition = new Vector3(0.5f, 1.2f, 0f), LocalScale = Vector3.One };
                var ribbonBone2 = new ImportedFrame { Name = "RibbonBone2", LocalPosition = new Vector3(0f, -0.3f, 0f), LocalScale = Vector3.One };
                var ribbonMeshFrame = new ImportedFrame { Name = "RibbonMesh", LocalScale = Vector3.One };

                sceneRoot.AddChild(environment);
                environment.AddChild(roomA);
                environment.AddChild(props);

                roomA.AddChild(staticFloor);
                roomA.AddChild(characterA);
                characterA.AddChild(charHips);
                charHips.AddChild(charSpine);
                charSpine.AddChild(charHead);
                characterA.AddChild(charBodyFrame);
                characterA.AddChild(charHairFrame);

                props.AddChild(propHouse);
                propHouse.AddChild(catSpine);
                catSpine.AddChild(catTail);
                propHouse.AddChild(catMeshFrame);

                props.AddChild(critter);
                critter.AddChild(critterRoot);
                critterRoot.AddChild(critterTip);
                critter.AddChild(critterBodyFrame);
                critter.AddChild(critterHeadFrame);

                props.AddChild(ribbonBone1);
                ribbonBone1.AddChild(ribbonBone2);
                props.AddChild(ribbonMeshFrame);

                var imported = new SyntheticImported(sceneRoot);
                imported.MaterialList.Add(new ImportedMaterial { Name = "Default", Diffuse = new Color(0.8f, 0.8f, 0.8f, 1f) });

                // Static meshes
                imported.MeshList.Add(CreateStaticTriangleMesh(staticFloor, "Default"));
                imported.MeshList.Add(CreateStaticTriangleMesh(propHouse, "Default"));

                // Skinned meshes with exact bind poses G_mesh * inv(G_joint)
                imported.MeshList.Add(CreateSkinnedTriangleMesh(catMeshFrame, new[] { catSpine, catTail }, "Default"));
                imported.MeshList.Add(CreateSkinnedTriangleMesh(critterBodyFrame, new[] { critterRoot, critterTip }, "Default"));
                imported.MeshList.Add(CreateSkinnedTriangleMesh(critterHeadFrame, new[] { critterTip }, "Default"));
                imported.MeshList.Add(CreateSkinnedTriangleMesh(charBodyFrame, new[] { charHips, charSpine }, "Default"));
                imported.MeshList.Add(CreateSkinnedTriangleMesh(charHairFrame, new[] { charHead }, "Default"));
                imported.MeshList.Add(CreateSkinnedTriangleMesh(ribbonMeshFrame, new[] { ribbonBone1, ribbonBone2 }, "Default"));

                var glbPath = Path.Combine(tempRoot, "rig_isolation.glb");
                ModelExporter.ExportGltf(glbPath, imported, binary: true, skins: true, animation: false, blendShape: false, scaleFactor: 1f);

                var validation = Gltf2StructuralValidator.ValidateGlbFile(glbPath);
                Assert.True(validation.IsValid, string.Join(Environment.NewLine, validation.Errors));

                using var doc = ParseGlbJson(glbPath);
                var root = doc.RootElement;
                var nodes = root.GetProperty("nodes").EnumerateArray().ToList();
                var skins = root.GetProperty("skins").EnumerateArray().ToList();

                int IndexOfNode(string name) => nodes.FindIndex(n => n.GetProperty("name").GetString() == name);
                int envIdx = IndexOfNode("Environment");
                int propsIdx = IndexOfNode("Props");
                int roomAIdx = IndexOfNode("RoomA");
                int propHouseIdx = IndexOfNode("PropHouse");
                int critterIdx = IndexOfNode("Critter");
                int charAIdx = IndexOfNode("CharacterA");
                int catSpineIdx = IndexOfNode("CatSpine");
                int ribbonBone1Idx = IndexOfNode("RibbonBone1");

                Assert.True(envIdx >= 0 && propsIdx >= 0 && propHouseIdx >= 0);

                // PropHouse MUST keep its own static mesh directly on the node!
                Assert.True(nodes[propHouseIdx].TryGetProperty("mesh", out _));

                // Map skin by skinned mesh node name
                var skinByNodeName = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                for (int i = 0; i < nodes.Count; i++)
                {
                    if (nodes[i].TryGetProperty("skin", out var skinProp))
                    {
                        var name = nodes[i].GetProperty("name").GetString()!;
                        skinByNodeName[name] = skins[skinProp.GetInt32()];
                    }
                }

                Assert.Equal(6, skinByNodeName.Count);

                // NEVER use Environment, Props, RoomA, or static-mesh PropHouse as skin.skeleton or joint!
                foreach (var kv in skinByNodeName)
                {
                    var skin = kv.Value;
                    int skelIdx = skin.GetProperty("skeleton").GetInt32();
                    Assert.NotEqual(envIdx, skelIdx);
                    Assert.NotEqual(propsIdx, skelIdx);
                    Assert.NotEqual(roomAIdx, skelIdx);
                    Assert.NotEqual(propHouseIdx, skelIdx);

                    var joints = skin.GetProperty("joints").EnumerateArray().Select(j => j.GetInt32()).ToList();
                    Assert.DoesNotContain(envIdx, joints);
                    Assert.DoesNotContain(propsIdx, joints);
                    Assert.DoesNotContain(propHouseIdx, joints);
                }

                // Multi-part Critter (shared joint) merges cleanly under Critter
                int critterBodySkel = skinByNodeName["CritterBody"].GetProperty("skeleton").GetInt32();
                int critterHeadSkel = skinByNodeName["CritterHead"].GetProperty("skeleton").GetInt32();
                Assert.Equal(critterIdx, critterBodySkel);
                Assert.Equal(critterIdx, critterHeadSkel);

                // Multi-part CharacterA (Body + Hair via bone hierarchy) merges cleanly under CharacterA
                int charBodySkel = skinByNodeName["CharBody"].GetProperty("skeleton").GetInt32();
                int charHairSkel = skinByNodeName["CharHair"].GetProperty("skeleton").GetInt32();
                Assert.Equal(charAIdx, charBodySkel);
                Assert.Equal(charAIdx, charHairSkel);

                // Cat rig under static-mesh PropHouse gets an isolated identity Armature wrapper child of PropHouse
                int catSkel = skinByNodeName["CatMesh"].GetProperty("skeleton").GetInt32();
                Assert.Equal("CatSpine_Armature", nodes[catSkel].GetProperty("name").GetString());
                Assert.Contains(catSkel, GetChildIndices(nodes[propHouseIdx]));
                Assert.Contains(catSpineIdx, GetChildIndices(nodes[catSkel]));
                Assert.DoesNotContain(catSpineIdx, GetChildIndices(nodes[propHouseIdx]));

                // Ribbon rig directly under mixed Props container gets its own isolated wrapper child of Props
                int ribbonSkel = skinByNodeName["RibbonMesh"].GetProperty("skeleton").GetInt32();
                Assert.Equal("RibbonBone1_Armature", nodes[ribbonSkel].GetProperty("name").GetString());
                Assert.Contains(ribbonSkel, GetChildIndices(nodes[propsIdx]));
                Assert.Contains(ribbonBone1Idx, GetChildIndices(nodes[ribbonSkel]));

                // All 4 unrelated rigs have 4 distinct skeleton roots
                var distinctSkeletons = new HashSet<int> { catSkel, critterBodySkel, charBodySkel, ribbonSkel };
                Assert.Equal(4, distinctSkeletons.Count);

                // Verify every skin's IBMs satisfy exact Armature-space identity: IBM * LocalJointInArma == I
                var globalMats = ComputeNodeGlobalRowMatrices(root);
                var binChunk = ExtractGlbBinChunk(glbPath);
                foreach (var kv in skinByNodeName)
                {
                    var skin = kv.Value;
                    int skelIdx = skin.GetProperty("skeleton").GetInt32();
                    Assert.True(NumMat4.Invert(globalMats[skelIdx], out var invArma));
                    var ibms = ReadMat4AccessorAsRowVector(root, binChunk, skin.GetProperty("inverseBindMatrices").GetInt32());
                    var joints = skin.GetProperty("joints").EnumerateArray().Select(j => j.GetInt32()).ToList();
                    for (int j = 0; j < joints.Count; j++)
                    {
                        var localJointInArma = globalMats[joints[j]] * invArma;
                        AssertMatrixNear(NumMat4.Identity, ibms[j] * localJointInArma, 1e-3f);
                    }
                }
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        }

        [Fact]
        public void SharedJointMultiPartCharacter_AndSiblingRootsInDedicatedContainer_MergeCleanly_WhileMixedContainerSplits()
        {
            var tempRoot = CreateTempDirectory("gltf_rig_merge_rules");
            try
            {
                var rootFrame = new ImportedFrame { Name = "SceneRoot", LocalScale = Vector3.One };

                // 1) Shared-joint multi-part character (Body + Hair sharing Spine/Head under Armature)
                var hero = new ImportedFrame { Name = "Hero", LocalPosition = new Vector3(1f, 0f, 0f), LocalScale = Vector3.One };
                var arma = new ImportedFrame { Name = "Armature", LocalScale = Vector3.One };
                var hips = new ImportedFrame { Name = "Hips", LocalPosition = new Vector3(0f, 1f, 0f), LocalScale = Vector3.One };
                var spine = new ImportedFrame { Name = "Spine", LocalPosition = new Vector3(0f, 0.5f, 0f), LocalScale = Vector3.One };
                var head = new ImportedFrame { Name = "Head", LocalPosition = new Vector3(0f, 0.4f, 0f), LocalScale = Vector3.One };
                var heroBody = new ImportedFrame { Name = "HeroBody", LocalScale = Vector3.One };
                var heroHair = new ImportedFrame { Name = "HeroHair", LocalScale = Vector3.One };
                rootFrame.AddChild(hero);
                hero.AddChild(arma);
                arma.AddChild(hips);
                hips.AddChild(spine);
                spine.AddChild(head);
                hero.AddChild(heroBody);
                hero.AddChild(heroHair);

                // 2) Dedicated container with two sibling bone roots and zero static meshes
                var dedicatedRig = new ImportedFrame { Name = "DedicatedRig", LocalPosition = new Vector3(5f, 0f, 0f), LocalScale = Vector3.One };
                var upperRoot = new ImportedFrame { Name = "UpperRoot", LocalPosition = new Vector3(0f, 1f, 0f), LocalScale = Vector3.One };
                var lowerRoot = new ImportedFrame { Name = "LowerRoot", LocalPosition = new Vector3(0f, 0.2f, 0f), LocalScale = Vector3.One };
                var upperMesh = new ImportedFrame { Name = "UpperMesh", LocalScale = Vector3.One };
                var lowerMesh = new ImportedFrame { Name = "LowerMesh", LocalScale = Vector3.One };
                rootFrame.AddChild(dedicatedRig);
                dedicatedRig.AddChild(upperRoot);
                dedicatedRig.AddChild(lowerRoot);
                dedicatedRig.AddChild(upperMesh);
                dedicatedRig.AddChild(lowerMesh);

                // 3) Mixed container with a static crate AND two sibling bone roots -> MUST NOT merge!
                var mixedContainer = new ImportedFrame { Name = "MixedContainer", LocalPosition = new Vector3(-5f, 0f, 0f), LocalScale = Vector3.One };
                var staticCrate = new ImportedFrame { Name = "StaticCrate", LocalPosition = new Vector3(2f, 0f, 0f), LocalScale = Vector3.One };
                var soloBoneA = new ImportedFrame { Name = "SoloBoneA", LocalPosition = new Vector3(0f, 0.5f, 0f), LocalScale = Vector3.One };
                var soloBoneB = new ImportedFrame { Name = "SoloBoneB", LocalPosition = new Vector3(-2f, 0.5f, 0f), LocalScale = Vector3.One };
                var soloMeshA = new ImportedFrame { Name = "SoloMeshA", LocalScale = Vector3.One };
                var soloMeshB = new ImportedFrame { Name = "SoloMeshB", LocalScale = Vector3.One };
                rootFrame.AddChild(mixedContainer);
                mixedContainer.AddChild(staticCrate);
                mixedContainer.AddChild(soloBoneA);
                mixedContainer.AddChild(soloBoneB);
                mixedContainer.AddChild(soloMeshA);
                mixedContainer.AddChild(soloMeshB);

                var imported = new SyntheticImported(rootFrame);
                imported.MaterialList.Add(new ImportedMaterial { Name = "Default", Diffuse = new Color(0.8f, 0.8f, 0.8f, 1f) });
                imported.MeshList.Add(CreateStaticTriangleMesh(staticCrate, "Default"));
                imported.MeshList.Add(CreateSkinnedTriangleMesh(heroBody, new[] { hips, spine }, "Default"));
                imported.MeshList.Add(CreateSkinnedTriangleMesh(heroHair, new[] { spine, head }, "Default"));
                imported.MeshList.Add(CreateSkinnedTriangleMesh(upperMesh, new[] { upperRoot }, "Default"));
                imported.MeshList.Add(CreateSkinnedTriangleMesh(lowerMesh, new[] { lowerRoot }, "Default"));
                imported.MeshList.Add(CreateSkinnedTriangleMesh(soloMeshA, new[] { soloBoneA }, "Default"));
                imported.MeshList.Add(CreateSkinnedTriangleMesh(soloMeshB, new[] { soloBoneB }, "Default"));

                var glbPath = Path.Combine(tempRoot, "rig_merge_rules.glb");
                ModelExporter.ExportGltf(glbPath, imported, binary: true, skins: true, animation: false, blendShape: false, scaleFactor: 1f);

                var validation = Gltf2StructuralValidator.ValidateGlbFile(glbPath);
                Assert.True(validation.IsValid, string.Join(Environment.NewLine, validation.Errors));

                using var doc = ParseGlbJson(glbPath);
                var root = doc.RootElement;
                var nodes = root.GetProperty("nodes").EnumerateArray().ToList();
                var skins = root.GetProperty("skins").EnumerateArray().ToList();

                int IndexOfNode(string name) => nodes.FindIndex(n => n.GetProperty("name").GetString() == name);
                int SkeletonOf(string meshNodeName)
                {
                    int nodeIdx = IndexOfNode(meshNodeName);
                    int skinIdx = nodes[nodeIdx].GetProperty("skin").GetInt32();
                    return skins[skinIdx].GetProperty("skeleton").GetInt32();
                }

                // HeroBody and HeroHair share the exact same Armature skeleton
                int armaIdx = IndexOfNode("Armature");
                Assert.Equal(armaIdx, SkeletonOf("HeroBody"));
                Assert.Equal(armaIdx, SkeletonOf("HeroHair"));

                // UpperMesh and LowerMesh under dedicated zero-static container share DedicatedRig
                int dedicatedIdx = IndexOfNode("DedicatedRig");
                Assert.Equal(dedicatedIdx, SkeletonOf("UpperMesh"));
                Assert.Equal(dedicatedIdx, SkeletonOf("LowerMesh"));

                // SoloMeshA and SoloMeshB under MixedContainer do NOT merge and do NOT claim MixedContainer
                int mixedIdx = IndexOfNode("MixedContainer");
                int soloASkel = SkeletonOf("SoloMeshA");
                int soloBSkel = SkeletonOf("SoloMeshB");
                Assert.NotEqual(mixedIdx, soloASkel);
                Assert.NotEqual(mixedIdx, soloBSkel);
                Assert.NotEqual(soloASkel, soloBSkel);
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        }

        // =====================================================================
        // 2. Spurious Emission Suppression Without _EMISSION Keyword
        // =====================================================================

        [Fact]
        public void KeywordGatedEmission_SuppressesStaleEmissionColorWithoutKeyword_AndPreservesEnabledEmission()
        {
            var tempRoot = CreateTempDirectory("gltf_emission_gating");
            try
            {
                using var am = new AssetsManager();
                var sf = CreateSyntheticSerializedFile(am, "level0", "6000.0.10f1");

                var urpLit = CreateSyntheticShader(sf, 10, "Universal Render Pipeline/Lit");
                var builtInStd = CreateSyntheticShader(sf, 11, "Standard");
                var realToon = CreateSyntheticShader(sf, 12, "RealToon/Version 5/URP/Default");
                var hdrpLit = CreateSyntheticShader(sf, 13, "HDRP/Lit");
                var customNeon = CreateSyntheticShader(sf, 14, "Custom/NeonPanel");

                var emTex = CreateSolidRgbaTexture2D(sf, 20, "T_EmissivePanel", 255, 220, 120, 255);

                // Materials with stale non-black emission color and emission DISABLED -> must export zero emissiveFactor
                var urpDisabled = CreateSyntheticMaterial(
                    sf, 30, "Mat_UrpStaleEmission", urpLit,
                    colors: new[] { ("_BaseColor", new Color(0.7f, 0.7f, 0.7f, 1f)), ("_EmissionColor", new Color(0.58f, 0.58f, 0.58f, 1f)) });

                var stdDisabled = CreateSyntheticMaterial(
                    sf, 31, "Mat_StdStaleEmission", builtInStd,
                    colors: new[] { ("_Color", new Color(0.6f, 0.6f, 0.6f, 1f)), ("_EmissionColor", new Color(0.9f, 0.2f, 0.1f, 1f)) });

                var realToonDisabled = CreateSyntheticMaterial(
                    sf, 32, "Mat_RealToonStaleEmission", realToon,
                    colors: new[] { ("_MainColor", new Color(0.5f, 0.4f, 0.4f, 1f)), ("_EmissionColor", new Color(0.86f, 0.69f, 0.69f, 1f)) },
                    floats: new[] { ("_N_F_SL", 0f) });

                var realToonSelfLitStale = CreateSyntheticMaterial(
                    sf, 38, "Mat_RealToonSelfLitStaleEmission", realToon,
                    colors: new[] { ("_MainColor", new Color(0.5f, 0.4f, 0.4f, 1f)), ("_EmissionColor", new Color(0.86f, 0.69f, 0.69f, 1f)) },
                    floats: new[] { ("_N_F_SL", 1f) },
                    keywords: new[] { "N_F_SL_ON" });

                var hdrpDisabled = CreateSyntheticMaterial(
                    sf, 33, "Mat_HdrpStaleEmission", hdrpLit,
                    colors: new[] { ("_BaseColor", new Color(0.5f, 0.5f, 0.5f, 1f)), ("_EmissiveColor", new Color(0.5f, 0.5f, 0.5f, 1f)) });

                // Materials with emission genuinely ENABLED -> must export non-zero emissiveFactor
                var urpEnabled = CreateSyntheticMaterial(
                    sf, 34, "Mat_UrpEnabledEmission", urpLit,
                    colors: new[] { ("_BaseColor", new Color(0.2f, 0.2f, 0.2f, 1f)), ("_EmissionColor", new Color(0.8f, 0.4f, 0.1f, 1f)) },
                    keywords: new[] { "_EMISSION" });

                var realToonEnabled = CreateSyntheticMaterial(
                    sf, 35, "Mat_RealToonEnabledEmission", realToon,
                    colors: new[] { ("_EmissionColor", new Color(0.3f, 0.7f, 0.9f, 1f)) },
                    keywords: new[] { "_EMISSION" });

                var urpEmissiveMap = CreateSyntheticMaterial(
                    sf, 36, "Mat_UrpWithEmissionMap", urpLit,
                    texEnvs: new[] { ("_EmissionMap", emTex) },
                    colors: new[] { ("_EmissionColor", new Color(0.5f, 0.9f, 0.2f, 1f)) });

                var customEnabled = CreateSyntheticMaterial(
                    sf, 37, "Mat_CustomNeon", customNeon,
                    colors: new[] { ("_EmissionColor", new Color(0.2f, 0.9f, 1.0f, 1f)) });

                var rootGo = BuildMaterialShowcaseScene(
                    sf,
                    new[]
                    {
                        ("UrpDisabled", urpDisabled),
                        ("StdDisabled", stdDisabled),
                        ("RealToonDisabled", realToonDisabled),
                        ("RealToonSelfLitStale", realToonSelfLitStale),
                        ("HdrpDisabled", hdrpDisabled),
                        ("UrpEnabled", urpEnabled),
                        ("RealToonEnabled", realToonEnabled),
                        ("UrpEmissiveMap", urpEmissiveMap),
                        ("CustomEnabled", customEnabled)
                    });

                var glbPath = Path.Combine(tempRoot, "emission_gating.glb");
                var service = new SceneGlbExportService();
                var result = service.ExportScene(
                    new[] { rootGo },
                    new SceneGlbExportOptions { OutputPath = glbPath, SceneName = "EmissionScene", WriteManifest = false });

                Assert.True(result.Success, result.ErrorMessage);
                var validation = Gltf2StructuralValidator.ValidateGlbFile(glbPath);
                Assert.True(validation.IsValid, string.Join(Environment.NewLine, validation.Errors));

                using var doc = ParseGlbJson(glbPath);
                var matsByName = doc.RootElement.GetProperty("materials")
                    .EnumerateArray()
                    .ToDictionary(m => m.GetProperty("name").GetString() ?? string.Empty, m => m);

                // Disabled emission on Standard/URP/RealToon (incl. Self-Lit without _EMISSION)/HDRP -> zero emissiveFactor
                AssertZeroEmission(matsByName["Mat_UrpStaleEmission"]);
                AssertZeroEmission(matsByName["Mat_StdStaleEmission"]);
                AssertZeroEmission(matsByName["Mat_RealToonStaleEmission"]);
                AssertZeroEmission(matsByName["Mat_RealToonSelfLitStaleEmission"]);
                AssertZeroEmission(matsByName["Mat_HdrpStaleEmission"]);

                // Enabled emission -> real emissiveFactor exported
                AssertEmissionNear(matsByName["Mat_UrpEnabledEmission"], 0.8f, 0.4f, 0.1f);
                AssertEmissionNear(matsByName["Mat_RealToonEnabledEmission"], 0.3f, 0.7f, 0.9f);
                AssertEmissionNear(matsByName["Mat_UrpWithEmissionMap"], 0.5f, 0.9f, 0.2f);
                Assert.True(matsByName["Mat_UrpWithEmissionMap"].TryGetProperty("emissiveTexture", out _));
                AssertEmissionNear(matsByName["Mat_CustomNeon"], 0.2f, 0.9f, 1.0f);
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        }

        // =====================================================================
        // 3. Stale _Mode = 0 Must Not Override URP/RealToon/Unlit Transparency/Cutout
        // =====================================================================

        [Fact]
        public void StaleStandardModeZero_DoesNotBlockUrpRealToonOrUnlitTransparencyAndCutout()
        {
            var tempRoot = CreateTempDirectory("gltf_stale_mode_zero");
            try
            {
                using var am = new AssetsManager();
                var sf = CreateSyntheticSerializedFile(am, "level0", "6000.0.10f1");

                var urpLit = CreateSyntheticShader(sf, 10, "Universal Render Pipeline/Lit");
                var realToon = CreateSyntheticShader(sf, 11, "RealToon/Version 5/URP/Default");
                var unlitTransparent = CreateSyntheticShader(sf, 12, "Unlit/Transparent");
                var builtInStd = CreateSyntheticShader(sf, 13, "Standard");

                var leafTex = CreateSolidRgbaTexture2D(sf, 20, "T_LeafCutout", 70, 150, 50, 180);
                var shadowTex = CreateSolidRgbaTexture2D(sf, 21, "T_BlobShadow", 10, 10, 10, 140);

                var urpGlass = CreateSyntheticMaterial(
                    sf, 30, "Mat_UrpGlass", urpLit,
                    colors: new[] { ("_BaseColor", new Color(0.9f, 0.95f, 1f, 0.19f)) },
                    floats: new[] { ("_Mode", 0f), ("_Surface", 1f), ("_ZWrite", 0f) },
                    renderQueue: 3000,
                    tags: new[] { ("RenderType", "Transparent") });

                var realToonTransparent = CreateSyntheticMaterial(
                    sf, 31, "Mat_RealToonGem", realToon,
                    colors: new[] { ("_MainColor", new Color(0.8f, 0.9f, 1f, 0.45f)) },
                    floats: new[] { ("_Mode", 0f), ("_Surface", 1f) },
                    renderQueue: 3000,
                    tags: new[] { ("RenderType", "Transparent") });

                var realToonCutout = CreateSyntheticMaterial(
                    sf, 32, "Mat_RealToonBranch", realToon,
                    texEnvs: new[] { ("_MainTex", leafTex) },
                    floats: new[] { ("_Mode", 0f), ("_AlphaClip", 1f), ("_Cutoff", 0.4f) },
                    renderQueue: 2450,
                    tags: new[] { ("RenderType", "TransparentCutout") });

                var unlitShadow = CreateSyntheticMaterial(
                    sf, 33, "Mat_UnlitShadow", unlitTransparent,
                    texEnvs: new[] { ("_MainTex", shadowTex) },
                    floats: new[] { ("_Mode", 0f) },
                    renderQueue: 2450);

                var genuineStdOpaque = CreateSyntheticMaterial(
                    sf, 34, "Mat_StdOpaque", builtInStd,
                    colors: new[] { ("_Color", new Color(0.7f, 0.7f, 0.7f, 0.5f)) },
                    floats: new[] { ("_Mode", 0f) },
                    renderQueue: 2000);

                var genuineUrpOpaque = CreateSyntheticMaterial(
                    sf, 35, "Mat_UrpOpaque", urpLit,
                    colors: new[] { ("_BaseColor", new Color(0.6f, 0.6f, 0.6f, 0.5f)) },
                    floats: new[] { ("_Mode", 0f), ("_Surface", 0f), ("_AlphaClip", 0f) },
                    renderQueue: 2000,
                    tags: new[] { ("RenderType", "Opaque") });

                var rootGo = BuildMaterialShowcaseScene(
                    sf,
                    new[]
                    {
                        ("UrpGlass", urpGlass),
                        ("RealToonGem", realToonTransparent),
                        ("RealToonBranch", realToonCutout),
                        ("UnlitShadow", unlitShadow),
                        ("StdOpaque", genuineStdOpaque),
                        ("UrpOpaque", genuineUrpOpaque)
                    });

                var glbPath = Path.Combine(tempRoot, "stale_mode_zero.glb");
                var service = new SceneGlbExportService();
                var result = service.ExportScene(
                    new[] { rootGo },
                    new SceneGlbExportOptions { OutputPath = glbPath, SceneName = "AlphaModeScene", WriteManifest = false });

                Assert.True(result.Success, result.ErrorMessage);
                var validation = Gltf2StructuralValidator.ValidateGlbFile(glbPath);
                Assert.True(validation.IsValid, string.Join(Environment.NewLine, validation.Errors));

                using var doc = ParseGlbJson(glbPath);
                var matsByName = doc.RootElement.GetProperty("materials")
                    .EnumerateArray()
                    .ToDictionary(m => m.GetProperty("name").GetString() ?? string.Empty, m => m);

                Assert.Equal("BLEND", matsByName["Mat_UrpGlass"].GetProperty("alphaMode").GetString());
                Assert.Equal("BLEND", matsByName["Mat_RealToonGem"].GetProperty("alphaMode").GetString());
                Assert.Equal("MASK", matsByName["Mat_RealToonBranch"].GetProperty("alphaMode").GetString());
                Assert.Equal(0.4f, matsByName["Mat_RealToonBranch"].GetProperty("alphaCutoff").GetSingle(), 3);
                Assert.Equal("BLEND", matsByName["Mat_UnlitShadow"].GetProperty("alphaMode").GetString());

                // Genuine opaque materials stay OPAQUE (alphaMode omitted or "OPAQUE")
                AssertOpaqueAlphaMode(matsByName["Mat_StdOpaque"]);
                AssertOpaqueAlphaMode(matsByName["Mat_UrpOpaque"]);
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        }

        // =====================================================================
        // 4. Multi-Submesh Material Slot Clamping
        // =====================================================================

        [Fact]
        public void MultiSubmeshRenderer_WithFewerMaterialSlots_ClampsToLastMaterialInsteadOfGrayFallback()
        {
            var tempRoot = CreateTempDirectory("gltf_submesh_slot_clamp");
            try
            {
                using var am = new AssetsManager();
                var sf = CreateSyntheticSerializedFile(am, "level0", "6000.0.10f1");

                var urpLit = CreateSyntheticShader(sf, 10, "Universal Render Pipeline/Lit");
                var matPrimary = CreateSyntheticMaterial(
                    sf, 20, "Mat_Primary", urpLit,
                    colors: new[] { ("_BaseColor", new Color(0.9f, 0.1f, 0.1f, 1f)) });
                var matAccent = CreateSyntheticMaterial(
                    sf, 21, "Mat_Accent", urpLit,
                    colors: new[] { ("_BaseColor", new Color(0.1f, 0.2f, 0.9f, 1f)) });

                var threeSubMesh = CreateSyntheticThreeSubmeshMesh(sf, 30, "SM_Ornament3Sub");

                var rootGo = CreateSyntheticGameObject(sf, 100, "SceneRoot", isActive: true, layer: 0);
                var rootTr = CreateSyntheticTransform(sf, 101, rootGo, null, Vector3.Zero);

                // Renderer A: 3 submeshes, only 2 material slots -> submesh 2 MUST clamp to Mat_Accent!
                var objAGo = CreateSyntheticGameObject(sf, 110, "OrnamentTwoSlots", isActive: true, layer: 0);
                var objATr = CreateSyntheticTransform(sf, 111, objAGo, rootTr, new Vector3(0f, 0f, 0f));
                var objAMf = CreateSyntheticMeshFilter(sf, 112, objAGo, 0, threeSubMesh.m_PathID);
                var objAMr = CreateSyntheticMeshRenderer(
                    sf, 113, objAGo, true,
                    new[]
                    {
                        CreatePPtr<Material>(sf, 0, matPrimary.m_PathID),
                        CreatePPtr<Material>(sf, 0, matAccent.m_PathID)
                    });
                AttachComponents(objAGo, objATr, objAMf, objAMr);

                // Renderer B: 3 submeshes, only 1 material slot -> submeshes 1 and 2 MUST clamp to Mat_Primary!
                var objBGo = CreateSyntheticGameObject(sf, 120, "OrnamentOneSlot", isActive: true, layer: 0);
                var objBTr = CreateSyntheticTransform(sf, 121, objBGo, rootTr, new Vector3(3f, 0f, 0f));
                var objBMf = CreateSyntheticMeshFilter(sf, 122, objBGo, 0, threeSubMesh.m_PathID);
                var objBMr = CreateSyntheticMeshRenderer(
                    sf, 123, objBGo, true,
                    new[]
                    {
                        CreatePPtr<Material>(sf, 0, matPrimary.m_PathID)
                    });
                AttachComponents(objBGo, objBTr, objBMf, objBMr);

                rootTr.m_Children = new[]
                {
                    CreatePPtr<Transform>(sf, 0, objATr.m_PathID),
                    CreatePPtr<Transform>(sf, 0, objBTr.m_PathID)
                };
                AttachComponents(rootGo, rootTr);

                var glbPath = Path.Combine(tempRoot, "submesh_clamping.glb");
                var service = new SceneGlbExportService();
                var result = service.ExportScene(
                    new[] { rootGo },
                    new SceneGlbExportOptions { OutputPath = glbPath, SceneName = "ClampScene", WriteManifest = false });

                Assert.True(result.Success, result.ErrorMessage);
                var validation = Gltf2StructuralValidator.ValidateGlbFile(glbPath);
                Assert.True(validation.IsValid, string.Join(Environment.NewLine, validation.Errors));

                using var doc = ParseGlbJson(glbPath);
                var root = doc.RootElement;
                var materials = root.GetProperty("materials").EnumerateArray().ToList();
                var materialNames = materials.Select(m => m.GetProperty("name").GetString()).ToList();

                // ZERO untextured fallback "Material" created!
                Assert.DoesNotContain("Material", materialNames);
                Assert.Equal(2, materials.Count);

                var nodes = root.GetProperty("nodes").EnumerateArray().ToList();
                var meshes = root.GetProperty("meshes").EnumerateArray().ToList();

                string[] GetPrimitiveMaterialNames(string nodeName)
                {
                    var node = nodes.Single(n => n.GetProperty("name").GetString() == nodeName);
                    var mesh = meshes[node.GetProperty("mesh").GetInt32()];
                    return mesh.GetProperty("primitives")
                        .EnumerateArray()
                        .Select(p => materials[p.GetProperty("material").GetInt32()].GetProperty("name").GetString()!)
                        .ToArray();
                }

                Assert.Equal(new[] { "Mat_Primary", "Mat_Accent", "Mat_Accent" }, GetPrimitiveMaterialNames("OrnamentTwoSlots"));
                Assert.Equal(new[] { "Mat_Primary", "Mat_Primary", "Mat_Primary" }, GetPrimitiveMaterialNames("OrnamentOneSlot"));
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        }

        // =====================================================================
        // Helpers
        // =====================================================================

        private static void AssertZeroEmission(JsonElement mat)
        {
            if (mat.TryGetProperty("emissiveFactor", out var ef))
            {
                Assert.InRange(ef[0].GetSingle(), 0f, 1e-4f);
                Assert.InRange(ef[1].GetSingle(), 0f, 1e-4f);
                Assert.InRange(ef[2].GetSingle(), 0f, 1e-4f);
            }
            Assert.False(mat.TryGetProperty("emissiveTexture", out _));
        }

        private static void AssertEmissionNear(JsonElement mat, float r, float g, float b)
        {
            Assert.True(mat.TryGetProperty("emissiveFactor", out var ef), $"Expected emissiveFactor on material '{mat.GetProperty("name").GetString()}'.");
            Assert.Equal(r, ef[0].GetSingle(), 2);
            Assert.Equal(g, ef[1].GetSingle(), 2);
            Assert.Equal(b, ef[2].GetSingle(), 2);
        }

        private static void AssertOpaqueAlphaMode(JsonElement mat)
        {
            if (mat.TryGetProperty("alphaMode", out var modeProp))
            {
                Assert.Equal("OPAQUE", modeProp.GetString());
            }
        }

        private static List<int> GetChildIndices(JsonElement node)
        {
            if (!node.TryGetProperty("children", out var childrenProp))
            {
                return new List<int>();
            }

            return childrenProp.EnumerateArray().Select(c => c.GetInt32()).ToList();
        }

        private static ImportedMesh CreateStaticTriangleMesh(ImportedFrame targetFrame, string materialName)
        {
            return new ImportedMesh
            {
                Path = targetFrame.Path,
                TargetFrame = targetFrame,
                SourceMeshName = targetFrame.Name,
                hasNormal = true,
                hasUV = Array.Empty<bool>(),
                VertexList = new List<ImportedVertex>
                {
                    new ImportedVertex { Vertex = new Vector3(0f, 0f, 0f), Normal = new Vector3(0f, 0f, 1f) },
                    new ImportedVertex { Vertex = new Vector3(1f, 0f, 0f), Normal = new Vector3(0f, 0f, 1f) },
                    new ImportedVertex { Vertex = new Vector3(0f, 1f, 0f), Normal = new Vector3(0f, 0f, 1f) }
                },
                SubmeshList = new List<ImportedSubmesh>
                {
                    new ImportedSubmesh
                    {
                        Material = materialName,
                        FaceList = new List<ImportedFace> { new ImportedFace { VertexIndices = new[] { 0, 1, 2 } } }
                    }
                }
            };
        }

        private static ImportedMesh CreateSkinnedTriangleMesh(ImportedFrame targetFrame, ImportedFrame[] bones, string materialName)
        {
            var gMesh = ComputeFrameGlobalRowMatrix(targetFrame);
            var boneList = new List<ImportedBone>(bones.Length);
            for (int i = 0; i < bones.Length; i++)
            {
                var gBone = ComputeFrameGlobalRowMatrix(bones[i]);
                Assert.True(NumMat4.Invert(gBone, out var invGBone));
                boneList.Add(new ImportedBone
                {
                    Path = bones[i].Path,
                    Matrix = NumericsRowToAssetStudioMatrix(gMesh * invGBone)
                });
            }

            int lastBone = bones.Length - 1;
            return new ImportedMesh
            {
                Path = targetFrame.Path,
                TargetFrame = targetFrame,
                SourceMeshName = targetFrame.Name,
                hasNormal = true,
                hasUV = Array.Empty<bool>(),
                VertexList = new List<ImportedVertex>
                {
                    new ImportedVertex { Vertex = new Vector3(-0.2f, 0f, 0f), Normal = new Vector3(0f, 0f, 1f), BoneIndices = new[] { 0, 0, 0, 0 }, Weights = new[] { 1f, 0f, 0f, 0f } },
                    new ImportedVertex { Vertex = new Vector3(0.2f, 0f, 0f), Normal = new Vector3(0f, 0f, 1f), BoneIndices = new[] { 0, 0, 0, 0 }, Weights = new[] { 1f, 0f, 0f, 0f } },
                    new ImportedVertex { Vertex = new Vector3(0f, 0.5f, 0f), Normal = new Vector3(0f, 0f, 1f), BoneIndices = new[] { lastBone, 0, 0, 0 }, Weights = new[] { 1f, 0f, 0f, 0f } }
                },
                SubmeshList = new List<ImportedSubmesh>
                {
                    new ImportedSubmesh
                    {
                        Material = materialName,
                        FaceList = new List<ImportedFace> { new ImportedFace { VertexIndices = new[] { 0, 1, 2 } } }
                    }
                },
                BoneList = boneList
            };
        }

        private static NumMat4 ComputeFrameGlobalRowMatrix(ImportedFrame frame)
        {
            var chain = new Stack<ImportedFrame>();
            for (ImportedFrame? cur = frame; cur != null; cur = cur.Parent)
            {
                chain.Push(cur);
            }

            var global = NumMat4.Identity;
            while (chain.Count > 0)
            {
                var f = chain.Pop();
                float rx = (float)(f.LocalRotation.X * Math.PI / 180.0);
                float ry = (float)(f.LocalRotation.Y * Math.PI / 180.0);
                float rz = (float)(f.LocalRotation.Z * Math.PI / 180.0);
                var rotMat =
                    NumMat4.CreateRotationX(rx) *
                    NumMat4.CreateRotationY(ry) *
                    NumMat4.CreateRotationZ(rz);
                var local =
                    NumMat4.CreateScale(f.LocalScale.X, f.LocalScale.Y, f.LocalScale.Z) *
                    rotMat *
                    NumMat4.CreateTranslation(f.LocalPosition.X, f.LocalPosition.Y, f.LocalPosition.Z);
                global = local * global;
            }

            return global;
        }

        private static Matrix4x4 NumericsRowToAssetStudioMatrix(NumMat4 m)
        {
            var mat = new Matrix4x4();
            mat[0, 0] = m.M11; mat[0, 1] = m.M12; mat[0, 2] = m.M13; mat[0, 3] = m.M14;
            mat[1, 0] = m.M21; mat[1, 1] = m.M22; mat[1, 2] = m.M23; mat[1, 3] = m.M24;
            mat[2, 0] = m.M31; mat[2, 1] = m.M32; mat[2, 2] = m.M33; mat[2, 3] = m.M34;
            mat[3, 0] = m.M41; mat[3, 1] = m.M42; mat[3, 2] = m.M43; mat[3, 3] = m.M44;
            return mat;
        }

        private static NumMat4[] ComputeNodeGlobalRowMatrices(JsonElement root)
        {
            var nodes = root.GetProperty("nodes").EnumerateArray().ToList();
            var localMats = new NumMat4[nodes.Count];
            var parentOf = new int[nodes.Count];
            Array.Fill(parentOf, -1);

            for (int i = 0; i < nodes.Count; i++)
            {
                var n = nodes[i];
                var t = n.TryGetProperty("translation", out var tp)
                    ? new NumVec3(tp[0].GetSingle(), tp[1].GetSingle(), tp[2].GetSingle())
                    : NumVec3.Zero;
                var r = n.TryGetProperty("rotation", out var rp)
                    ? new NumQuat(rp[0].GetSingle(), rp[1].GetSingle(), rp[2].GetSingle(), rp[3].GetSingle())
                    : NumQuat.Identity;
                var s = n.TryGetProperty("scale", out var sp)
                    ? new NumVec3(sp[0].GetSingle(), sp[1].GetSingle(), sp[2].GetSingle())
                    : NumVec3.One;
                localMats[i] = NumMat4.CreateScale(s) * NumMat4.CreateFromQuaternion(r) * NumMat4.CreateTranslation(t);

                if (n.TryGetProperty("children", out var children))
                {
                    foreach (var c in children.EnumerateArray())
                    {
                        parentOf[c.GetInt32()] = i;
                    }
                }
            }

            var globals = new NumMat4[nodes.Count];
            var computed = new bool[nodes.Count];

            NumMat4 GetGlobal(int idx)
            {
                if (computed[idx]) return globals[idx];
                globals[idx] = parentOf[idx] >= 0 ? localMats[idx] * GetGlobal(parentOf[idx]) : localMats[idx];
                computed[idx] = true;
                return globals[idx];
            }

            for (int i = 0; i < nodes.Count; i++)
            {
                GetGlobal(i);
            }

            return globals;
        }

        private static NumMat4[] ReadMat4AccessorAsRowVector(JsonElement root, byte[] binChunk, int accessorIndex)
        {
            var acc = root.GetProperty("accessors")[accessorIndex];
            int bvIdx = acc.GetProperty("bufferView").GetInt32();
            int count = acc.GetProperty("count").GetInt32();
            int accOffset = acc.TryGetProperty("byteOffset", out var ao) ? ao.GetInt32() : 0;
            var bv = root.GetProperty("bufferViews")[bvIdx];
            int bvOffset = bv.TryGetProperty("byteOffset", out var bo) ? bo.GetInt32() : 0;
            int stride = bv.TryGetProperty("byteStride", out var bs) ? bs.GetInt32() : 64;

            var result = new NumMat4[count];
            for (int i = 0; i < count; i++)
            {
                int off = bvOffset + accOffset + i * stride;
                var f = new float[16];
                for (int k = 0; k < 16; k++)
                {
                    f[k] = BinaryPrimitives.ReadSingleLittleEndian(binChunk.AsSpan(off + k * 4, 4));
                }

                result[i] = new NumMat4(
                    f[0], f[1], f[2], f[3],
                    f[4], f[5], f[6], f[7],
                    f[8], f[9], f[10], f[11],
                    f[12], f[13], f[14], f[15]);
            }

            return result;
        }

        private static void AssertMatrixNear(NumMat4 expected, NumMat4 actual, float tol)
        {
            Assert.InRange(MathF.Abs(expected.M11 - actual.M11), 0f, tol);
            Assert.InRange(MathF.Abs(expected.M12 - actual.M12), 0f, tol);
            Assert.InRange(MathF.Abs(expected.M13 - actual.M13), 0f, tol);
            Assert.InRange(MathF.Abs(expected.M14 - actual.M14), 0f, tol);
            Assert.InRange(MathF.Abs(expected.M21 - actual.M21), 0f, tol);
            Assert.InRange(MathF.Abs(expected.M22 - actual.M22), 0f, tol);
            Assert.InRange(MathF.Abs(expected.M23 - actual.M23), 0f, tol);
            Assert.InRange(MathF.Abs(expected.M24 - actual.M24), 0f, tol);
            Assert.InRange(MathF.Abs(expected.M31 - actual.M31), 0f, tol);
            Assert.InRange(MathF.Abs(expected.M32 - actual.M32), 0f, tol);
            Assert.InRange(MathF.Abs(expected.M33 - actual.M33), 0f, tol);
            Assert.InRange(MathF.Abs(expected.M34 - actual.M34), 0f, tol);
            Assert.InRange(MathF.Abs(expected.M41 - actual.M41), 0f, tol);
            Assert.InRange(MathF.Abs(expected.M42 - actual.M42), 0f, tol);
            Assert.InRange(MathF.Abs(expected.M43 - actual.M43), 0f, tol);
            Assert.InRange(MathF.Abs(expected.M44 - actual.M44), 0f, tol);
        }

        private static GameObject BuildMaterialShowcaseScene(SerializedFile sf, (string Name, Material Mat)[] items)
        {
            var mesh = CreateSyntheticBoxMesh(sf, 90, "SM_Quad");
            var rootGo = CreateSyntheticGameObject(sf, 100, "SceneRoot", isActive: true, layer: 0);
            var rootTr = CreateSyntheticTransform(sf, 101, rootGo, null, Vector3.Zero);
            var children = new List<PPtr<Transform>>(items.Length);

            for (int i = 0; i < items.Length; i++)
            {
                long idBase = 200 + i * 10;
                var go = CreateSyntheticGameObject(sf, idBase, items[i].Name, isActive: true, layer: 0);
                var tr = CreateSyntheticTransform(sf, idBase + 1, go, rootTr, new Vector3(i * 2f, 0f, 0f));
                var mf = CreateSyntheticMeshFilter(sf, idBase + 2, go, 0, mesh.m_PathID);
                var mr = CreateSyntheticMeshRenderer(sf, idBase + 3, go, true, new[] { CreatePPtr<Material>(sf, 0, items[i].Mat.m_PathID) });
                AttachComponents(go, tr, mf, mr);
                children.Add(CreatePPtr<Transform>(sf, 0, tr.m_PathID));
            }

            rootTr.m_Children = children.ToArray();
            AttachComponents(rootGo, rootTr);
            return rootGo;
        }

        private static SerializedFile CreateSyntheticSerializedFile(AssetsManager am, string fileName, string unityVersion)
        {
            var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
            sf.assetsManager = am;
            sf.fileName = fileName;
            sf.fullName = fileName;
            sf.originalPath = fileName;
            sf.reader = new FileReader(fileName, new MemoryStream(Array.Empty<byte>()));
            sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
            sf.m_Externals = new List<FileIdentifier>();
            sf.m_Objects = new List<ObjectInfo>();
            sf.m_Types = new List<SerializedType>();
            sf.Objects = new List<AssetStudio.Object>();
            sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
            sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
            sf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
            sf.SetVersion(unityVersion);
            typeof(SerializedFile)
                .GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(sf, new object());
            lock (am.loadLock)
            {
                am.assetsFileList.Add(sf);
            }
            return sf;
        }

        private static T CreateSyntheticObject<T>(SerializedFile sf, long pathId, ClassIDType type) where T : AssetStudio.Object
        {
            var obj = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
            obj.assetsFile = sf;
            obj.m_PathID = pathId;
            obj.type = type;
            obj.version = sf.version;
            obj.platform = BuildTarget.StandaloneWindows64;
            sf.AddObject(obj);
            sf.ObjectInfoDic[pathId] = new ObjectInfo { m_PathID = pathId, classID = (int)type, typeID = (int)type };
            return obj;
        }

        private static PPtr<T> CreatePPtr<T>(SerializedFile sf, int fileId, long pathId) where T : AssetStudio.Object
            => new PPtr<T>(fileId, pathId, sf);

        private static GameObject CreateSyntheticGameObject(SerializedFile sf, long pathId, string name, bool isActive, int layer)
        {
            var go = CreateSyntheticObject<GameObject>(sf, pathId, ClassIDType.GameObject);
            go.m_Name = name;
            go.m_IsActive = isActive;
            go.m_Layer = layer;
            go.m_Components = Array.Empty<PPtr<Component>>();
            return go;
        }

        private static Transform CreateSyntheticTransform(SerializedFile sf, long pathId, GameObject go, Transform? father, Vector3 pos)
        {
            var tr = CreateSyntheticObject<Transform>(sf, pathId, ClassIDType.Transform);
            tr.m_GameObject = CreatePPtr<GameObject>(sf, 0, go.m_PathID);
            tr.m_LocalPosition = pos;
            tr.m_LocalRotation = new Quaternion(0f, 0f, 0f, 1f);
            tr.m_LocalScale = Vector3.One;
            tr.m_Father = father != null ? CreatePPtr<Transform>(sf, 0, father.m_PathID) : CreatePPtr<Transform>(sf, 0, 0);
            tr.m_Children = Array.Empty<PPtr<Transform>>();
            return tr;
        }

        private static MeshFilter CreateSyntheticMeshFilter(SerializedFile sf, long pathId, GameObject go, int fileId, long meshPathId)
        {
            var mf = CreateSyntheticObject<MeshFilter>(sf, pathId, ClassIDType.MeshFilter);
            mf.m_GameObject = CreatePPtr<GameObject>(sf, 0, go.m_PathID);
            mf.m_Mesh = CreatePPtr<Mesh>(sf, fileId, meshPathId);
            return mf;
        }

        private static MeshRenderer CreateSyntheticMeshRenderer(SerializedFile sf, long pathId, GameObject go, bool enabled, PPtr<Material>[] materials)
        {
            var mr = CreateSyntheticObject<MeshRenderer>(sf, pathId, ClassIDType.MeshRenderer);
            mr.m_GameObject = CreatePPtr<GameObject>(sf, 0, go.m_PathID);
            mr.m_Enabled = enabled;
            mr.m_CastShadows = Renderer.ShadowCastingModeOn;
            mr.m_ReceiveShadows = 1;
            mr.m_Materials = materials;
            mr.m_SubsetIndices = Array.Empty<uint>();
            return mr;
        }

        private static Shader CreateSyntheticShader(SerializedFile sf, long pathId, string shaderName)
        {
            var shader = CreateSyntheticObject<Shader>(sf, pathId, ClassIDType.Shader);
            shader.m_Name = shaderName;

            var parsed = (SerializedShader)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShader));
            parsed.m_Name = shaderName;

            var sub = (SerializedSubShader)RuntimeHelpers.GetUninitializedObject(typeof(SerializedSubShader));
            var subTags = (SerializedTagMap)RuntimeHelpers.GetUninitializedObject(typeof(SerializedTagMap));
            subTags.tags = Array.Empty<KeyValuePair<string, string>>();
            sub.m_Tags = subTags;

            var pass = (SerializedPass)RuntimeHelpers.GetUninitializedObject(typeof(SerializedPass));
            pass.m_Type = PassType.Normal;
            pass.m_Name = "ForwardLit";
            var passTags = (SerializedTagMap)RuntimeHelpers.GetUninitializedObject(typeof(SerializedTagMap));
            passTags.tags = Array.Empty<KeyValuePair<string, string>>();
            pass.m_Tags = passTags;

            var state = (SerializedShaderState)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShaderState));
            var rt = (SerializedShaderRTBlendState)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShaderRTBlendState));
            rt.srcBlend = MakeShaderFloat(1f);
            rt.destBlend = MakeShaderFloat(0f);
            rt.colMask = MakeShaderFloat(15f);
            state.rtBlend = new[] { rt };
            state.culling = MakeShaderFloat(2f);
            state.zWrite = MakeShaderFloat(1f);
            pass.m_State = state;

            sub.m_Passes = new[] { pass };
            parsed.m_SubShaders = new[] { sub };
            shader.m_ParsedForm = parsed;
            return shader;
        }

        private static SerializedShaderFloatValue MakeShaderFloat(float val)
        {
            var fv = (SerializedShaderFloatValue)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShaderFloatValue));
            fv.val = val;
            fv.name = string.Empty;
            return fv;
        }

        private static Texture2D CreateSolidRgbaTexture2D(SerializedFile sf, long pathId, string name, byte r, byte g, byte b, byte a)
        {
            var tex = CreateSyntheticObject<Texture2D>(sf, pathId, ClassIDType.Texture2D);
            tex.m_Name = name;
            tex.m_Width = 2;
            tex.m_Height = 2;
            tex.m_TextureFormat = TextureFormat.RGBA32;
            tex.m_MipCount = 1;
            tex.m_ImageCount = 1;
            tex.m_TextureDimension = 2;

            var pixels = new byte[2 * 2 * 4];
            for (int i = 0; i < 4; i++)
            {
                pixels[i * 4 + 0] = r;
                pixels[i * 4 + 1] = g;
                pixels[i * 4 + 2] = b;
                pixels[i * 4 + 3] = a;
            }

            tex.image_data = new ResourceReader(pixels);
            return tex;
        }

        private static Material CreateSyntheticMaterial(
            SerializedFile sf,
            long pathId,
            string name,
            Shader? shader = null,
            (string Key, Texture2D Texture)[]? texEnvs = null,
            (string Key, Color Color)[]? colors = null,
            (string Key, float Value)[]? floats = null,
            int renderQueue = 0,
            string[]? keywords = null,
            (string Key, string Value)[]? tags = null)
        {
            var mat = CreateSyntheticObject<Material>(sf, pathId, ClassIDType.Material);
            mat.m_Name = name;
            mat.m_Shader = shader != null ? CreatePPtr<Shader>(sf, 0, shader.m_PathID) : CreatePPtr<Shader>(sf, 0, 0);
            mat.m_Parent = CreatePPtr<Material>(sf, 0, 0);
            mat.m_CustomRenderQueue = renderQueue;
            mat.m_ValidKeywords = keywords ?? Array.Empty<string>();
            mat.stringTagMap = tags != null
                ? tags.Select(t => new KeyValuePair<string, string>(t.Key, t.Value)).ToArray()
                : Array.Empty<KeyValuePair<string, string>>();
            mat.m_SavedProperties = new UnityPropertySheet
            {
                m_TexEnvs = texEnvs != null
                    ? texEnvs.Select(t => new KeyValuePair<string, UnityTexEnv>(
                        t.Key,
                        new UnityTexEnv(CreatePPtr<Texture>(sf, 0, t.Texture.m_PathID), new Vector2(1f, 1f), Vector2.Zero))).ToArray()
                    : Array.Empty<KeyValuePair<string, UnityTexEnv>>(),
                m_Ints = Array.Empty<KeyValuePair<string, int>>(),
                m_Floats = floats != null
                    ? floats.Select(f => new KeyValuePair<string, float>(f.Key, f.Value)).ToArray()
                    : Array.Empty<KeyValuePair<string, float>>(),
                m_Colors = colors != null
                    ? colors.Select(c => new KeyValuePair<string, Color>(c.Key, c.Color)).ToArray()
                    : Array.Empty<KeyValuePair<string, Color>>()
            };
            return mat;
        }

        private static Mesh CreateSyntheticBoxMesh(SerializedFile sf, long pathId, string name)
        {
            var mesh = CreateSyntheticObject<Mesh>(sf, pathId, ClassIDType.Mesh);
            mesh.m_Name = name;
            mesh.m_VertexCount = 3;
            mesh.m_Vertices = new float[] { 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f };
            mesh.m_Normals = new float[] { 0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f };
            mesh.m_UV0 = new float[] { 0f, 0f, 1f, 0f, 0f, 1f };
            mesh.m_Indices = new List<uint> { 0, 1, 2 };
            var subMesh = (SubMesh)RuntimeHelpers.GetUninitializedObject(typeof(SubMesh));
            subMesh.firstByte = 0;
            subMesh.indexCount = 3;
            subMesh.topology = GfxPrimitiveType.Triangles;
            subMesh.firstVertex = 0;
            subMesh.vertexCount = 3;
            mesh.m_SubMeshes = new[] { subMesh };
            typeof(Mesh).GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, true);
            typeof(Mesh).GetField("m_ProcessLock", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, new object());
            return mesh;
        }

        private static Mesh CreateSyntheticThreeSubmeshMesh(SerializedFile sf, long pathId, string name)
        {
            var mesh = CreateSyntheticObject<Mesh>(sf, pathId, ClassIDType.Mesh);
            mesh.m_Name = name;
            mesh.m_VertexCount = 9;
            mesh.m_Vertices = new float[]
            {
                0f, 0f, 0f,  1f, 0f, 0f,  0f, 1f, 0f,
                2f, 0f, 0f,  3f, 0f, 0f,  2f, 1f, 0f,
                4f, 0f, 0f,  5f, 0f, 0f,  4f, 1f, 0f
            };
            mesh.m_Normals = new float[]
            {
                0f, 0f, 1f,  0f, 0f, 1f,  0f, 0f, 1f,
                0f, 0f, 1f,  0f, 0f, 1f,  0f, 0f, 1f,
                0f, 0f, 1f,  0f, 0f, 1f,  0f, 0f, 1f
            };
            mesh.m_UV0 = new float[]
            {
                0f, 0f, 1f, 0f, 0f, 1f,
                0f, 0f, 1f, 0f, 0f, 1f,
                0f, 0f, 1f, 0f, 0f, 1f
            };
            mesh.m_Indices = new List<uint> { 0, 1, 2, 3, 4, 5, 6, 7, 8 };

            SubMesh MakeSub(uint firstByte, uint firstVertex)
            {
                var sm = (SubMesh)RuntimeHelpers.GetUninitializedObject(typeof(SubMesh));
                sm.firstByte = firstByte;
                sm.indexCount = 3;
                sm.topology = GfxPrimitiveType.Triangles;
                sm.firstVertex = firstVertex;
                sm.vertexCount = 3;
                return sm;
            }

            mesh.m_SubMeshes = new[]
            {
                MakeSub(0, 0),
                MakeSub(6, 3),
                MakeSub(12, 6)
            };
            typeof(Mesh).GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, true);
            typeof(Mesh).GetField("m_ProcessLock", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, new object());
            return mesh;
        }

        private static void AttachComponents(GameObject go, params Component[] components)
        {
            go.m_Components = components.Select(c => CreatePPtr<Component>(go.assetsFile, 0, c.m_PathID)).ToArray();
        }

        private static JsonDocument ParseGlbJson(string glbPath)
        {
            var bytes = File.ReadAllBytes(glbPath);
            Assert.True(Gltf2StructuralValidator.TryExtractGlbParts(bytes, out var json, out _));
            return JsonDocument.Parse(json);
        }

        private static byte[] ExtractGlbBinChunk(string glbPath)
        {
            var bytes = File.ReadAllBytes(glbPath);
            Assert.True(Gltf2StructuralValidator.TryExtractGlbParts(bytes, out _, out var bin));
            return bin;
        }

        private static string CreateTempDirectory(string prefix)
        {
            var path = Path.Combine(Path.GetTempPath(), $"AssetStudio_{prefix}_{Guid.NewGuid():N}");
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
            }
        }

        private sealed class SyntheticImported : IImported
        {
            public SyntheticImported(ImportedFrame rootFrame)
            {
                RootFrame = rootFrame;
            }

            public ImportedFrame RootFrame { get; }
            public List<ImportedMesh> MeshList { get; } = new();
            public List<ImportedMaterial> MaterialList { get; } = new();
            public List<ImportedTexture> TextureList { get; } = new();
            public List<ImportedKeyframedAnimation> AnimationList { get; } = new();
            public List<ImportedMorph> MorphList { get; } = new();
            public List<ImportedCamera> CameraList { get; } = new();
            public List<ImportedLight> LightList { get; } = new();
        }
    }
}
