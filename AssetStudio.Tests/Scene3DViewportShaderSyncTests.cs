#nullable enable
using System;
using AssetStudio.Avalonia.Services.Viewport;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Avalonia;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Xunit;
using NMatrix = System.Numerics.Matrix4x4;
using NVector3 = System.Numerics.Vector3;
using NVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class Scene3DViewportShaderSyncTests
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public void MergeMaterialVariantChain_UnionsKeywordsAcrossEntireParentChainAndInheritsTags()
    {
        var childSf = CreateDummySerializedFile("CAB-child");
        var parentSf = CreateDummySerializedFile("CAB-parent");
        var rootSf = CreateDummySerializedFile("CAB-root");

        var child = CreateMaterial("leaf_variant", childSf, pathId: 1001);
        child.m_ValidKeywords = new[] { "_NORMALMAP" };
        child.m_CustomRenderQueue = -1;
        child.stringTagMap = new[] { new KeyValuePair<string, string>("CustomTag", "ChildValue") };

        var parent = CreateMaterial("leaf_parent", parentSf, pathId: 1002);
        parent.m_ValidKeywords = new[] { "_ALPHATEST_ON", "_NORMALMAP" };
        parent.m_CustomRenderQueue = 2450;
        parent.stringTagMap = new[]
        {
            new KeyValuePair<string, string>("RenderType", "TransparentCutout"),
            new KeyValuePair<string, string>("CustomTag", "ParentValue")
        };

        var root = CreateMaterial("leaf_root", rootSf, pathId: 1003);
        root.m_Shader = new PPtr<Shader>(0, 9999, rootSf);
        root.m_ValidKeywords = new[] { "_SURFACE_TYPE_TRANSPARENT", "_ALPHATEST_ON" };
        root.m_CustomRenderQueue = 3000;

        SerializedFile shaderOwner = childSf;
        _ = Scene3DShaderAssetSession.MergeMaterialVariantChain(new[] { child, parent, root }, ref shaderOwner);

        // Child keyword preserved AND parent/root keywords unioned without duplicates.
        Assert.Equal(new[] { "_NORMALMAP", "_ALPHATEST_ON", "_SURFACE_TYPE_TRANSPARENT" }, child.m_ValidKeywords);
        Assert.Same(rootSf, shaderOwner);
        Assert.Equal(9999L, child.m_Shader.m_PathID);
        Assert.Equal(2450, child.m_CustomRenderQueue);

        var tagMap = child.stringTagMap.ToDictionary(static kv => kv.Key, static kv => kv.Value, StringComparer.Ordinal);
        Assert.Equal("TransparentCutout", tagMap["RenderType"]);
        Assert.Equal("ChildValue", tagMap["CustomTag"]);
    }

    [Fact]
    public void MergeMaterialVariantChain_PreservesParentTexEnvScaleAndOffsetUnlessChildExplicitlyOverridesOrOwnsTexture()
    {
        var childSf = CreateDummySerializedFile("CAB-child");
        var parentSf = CreateDummySerializedFile("CAB-parent");

        var childOwnedTex = new PPtr<Texture>(0, 501, childSf);
        var parentTexA = new PPtr<Texture>(1, 601, parentSf);
        var parentTexB = new PPtr<Texture>(1, 602, parentSf);
        var parentTexC = new PPtr<Texture>(1, 603, parentSf);
        var parentTexD = new PPtr<Texture>(1, 604, parentSf);
        var parentTexE = new PPtr<Texture>(1, 605, parentSf);
        var parentTexF = new PPtr<Texture>(1, 606, parentSf);
        var nullTex = new PPtr<Texture>(0, 0, childSf);

        var child = CreateMaterial("variant_texenv", childSf, pathId: 2001);
        child.m_SavedProperties = new UnityPropertySheet
        {
            m_TexEnvs = new[]
            {
                // A: default scale (1,1) + default offset (0,0), null texture -> inherit parent scale & offset.
                new KeyValuePair<string, UnityTexEnv>("_BaseMap", new UnityTexEnv(nullTex, new Vector2(1f, 1f), new Vector2(0f, 0f))),
                // B: zero scale (0,0) + zero offset (0,0), null texture -> inherit parent scale & offset.
                new KeyValuePair<string, UnityTexEnv>("_BumpMap", new UnityTexEnv(nullTex, new Vector2(0f, 0f), new Vector2(0f, 0f))),
                // C: explicit child scale (3,3), default offset (0,0), null texture -> keep child scale, inherit parent offset.
                new KeyValuePair<string, UnityTexEnv>("_DetailMap", new UnityTexEnv(nullTex, new Vector2(3f, 3f), new Vector2(0f, 0f))),
                // D: default scale (1,1), explicit child offset (0.75, 0.125), null texture -> inherit parent scale, keep child offset.
                new KeyValuePair<string, UnityTexEnv>("_NoiseMap", new UnityTexEnv(nullTex, new Vector2(1f, 1f), new Vector2(0.75f, 0.125f))),
                // E: child owns its own non-null texture with default scale/offset -> keep child texture AND child (1,1)/(0,0).
                new KeyValuePair<string, UnityTexEnv>("_OwnMap", new UnityTexEnv(childOwnedTex, new Vector2(1f, 1f), new Vector2(0f, 0f))),
                // F: child default (1,1), parent has degenerate (0,0) scale -> never regress to (0,0).
                new KeyValuePair<string, UnityTexEnv>("_ZeroParentScale", new UnityTexEnv(nullTex, new Vector2(1f, 1f), new Vector2(0f, 0f)))
            }
        };

        var parent = CreateMaterial("parent_texenv", parentSf, pathId: 2002);
        parent.m_SavedProperties = new UnityPropertySheet
        {
            m_TexEnvs = new[]
            {
                new KeyValuePair<string, UnityTexEnv>("_BaseMap", new UnityTexEnv(parentTexA, new Vector2(4f, 6f), new Vector2(0.25f, 0.5f))),
                new KeyValuePair<string, UnityTexEnv>("_BumpMap", new UnityTexEnv(parentTexB, new Vector2(2f, 3f), new Vector2(0.1f, 0.2f))),
                new KeyValuePair<string, UnityTexEnv>("_DetailMap", new UnityTexEnv(parentTexC, new Vector2(4f, 4f), new Vector2(0.5f, 0.25f))),
                new KeyValuePair<string, UnityTexEnv>("_NoiseMap", new UnityTexEnv(parentTexD, new Vector2(5f, 5f), new Vector2(0.2f, 0.3f))),
                new KeyValuePair<string, UnityTexEnv>("_OwnMap", new UnityTexEnv(parentTexE, new Vector2(8f, 8f), new Vector2(0.4f, 0.4f))),
                new KeyValuePair<string, UnityTexEnv>("_ZeroParentScale", new UnityTexEnv(parentTexF, new Vector2(0f, 0f), new Vector2(0.15f, 0.35f)))
            }
        };

        SerializedFile shaderOwner = childSf;
        var owners = Scene3DShaderAssetSession.MergeMaterialVariantChain(new[] { child, parent }, ref shaderOwner);
        var merged = child.m_SavedProperties.m_TexEnvs.ToDictionary(static kv => kv.Key, static kv => kv.Value, StringComparer.Ordinal);

        Assert.Equal(601L, merged["_BaseMap"].m_Texture.m_PathID);
        Assert.Equal(new Vector2(4f, 6f), merged["_BaseMap"].m_Scale);
        Assert.Equal(new Vector2(0.25f, 0.5f), merged["_BaseMap"].m_Offset);
        Assert.Same(parentSf, owners[merged["_BaseMap"]]);

        Assert.Equal(602L, merged["_BumpMap"].m_Texture.m_PathID);
        Assert.Equal(new Vector2(2f, 3f), merged["_BumpMap"].m_Scale);
        Assert.Equal(new Vector2(0.1f, 0.2f), merged["_BumpMap"].m_Offset);
        Assert.Same(parentSf, owners[merged["_BumpMap"]]);

        Assert.Equal(603L, merged["_DetailMap"].m_Texture.m_PathID);
        Assert.Equal(new Vector2(3f, 3f), merged["_DetailMap"].m_Scale);
        Assert.Equal(new Vector2(0.5f, 0.25f), merged["_DetailMap"].m_Offset);
        Assert.Same(parentSf, owners[merged["_DetailMap"]]);

        Assert.Equal(604L, merged["_NoiseMap"].m_Texture.m_PathID);
        Assert.Equal(new Vector2(5f, 5f), merged["_NoiseMap"].m_Scale);
        Assert.Equal(new Vector2(0.75f, 0.125f), merged["_NoiseMap"].m_Offset);
        Assert.Same(parentSf, owners[merged["_NoiseMap"]]);

        Assert.Equal(501L, merged["_OwnMap"].m_Texture.m_PathID);
        Assert.Equal(new Vector2(1f, 1f), merged["_OwnMap"].m_Scale);
        Assert.Equal(new Vector2(0f, 0f), merged["_OwnMap"].m_Offset);
        Assert.Same(childSf, owners[merged["_OwnMap"]]);

        Assert.Equal(606L, merged["_ZeroParentScale"].m_Texture.m_PathID);
        Assert.Equal(new Vector2(1f, 1f), merged["_ZeroParentScale"].m_Scale);
        Assert.Equal(new Vector2(0.15f, 0.35f), merged["_ZeroParentScale"].m_Offset);
        Assert.Same(parentSf, owners[merged["_ZeroParentScale"]]);
    }

    [Fact]
    public void TrySelectRendererMaterialSlot_FallsBackToFirstNonNullSlotWhenTargetSlotIsEmpty()
    {
        var sf = CreateDummySerializedFile("CAB-renderer");
        var emptyMat = new PPtr<Material>(0, 0, sf);
        var validMatA = new PPtr<Material>(0, 303L, sf);
        var validMatB = new PPtr<Material>(0, 404L, sf);

        var renderer = (MeshRenderer)RuntimeHelpers.GetUninitializedObject(typeof(MeshRenderer));
        renderer.assetsFile = sf;
        renderer.m_Materials = new[] { emptyMat, validMatA, validMatB };

        // Slot 0 is empty -> falls back to slot 1 (first non-null).
        Assert.True(Scene3DShaderAssetSession.TrySelectRendererMaterialSlot(renderer, materialSlot: 0, out var rf, out var selected));
        Assert.Same(sf, rf);
        Assert.Equal(303L, selected.m_PathID);

        // Static-batched renderer whose FirstSubMesh maps to an empty slot still falls back to first non-null.
        renderer.m_Materials = new[] { validMatA, emptyMat };
        renderer.m_StaticBatchInfo = (StaticBatchInfo)RuntimeHelpers.GetUninitializedObject(typeof(StaticBatchInfo));
        renderer.m_StaticBatchInfo.firstSubMesh = 5;
        renderer.m_StaticBatchInfo.subMeshCount = 2;

        Assert.True(Scene3DShaderAssetSession.TrySelectRendererMaterialSlot(renderer, materialSlot: 6, out _, out var fallbackSelected));
        Assert.Equal(303L, fallbackSelected.m_PathID);

        // Renderer with all-empty slots still returns false.
        renderer.m_Materials = new[] { emptyMat, null! };
        Assert.False(Scene3DShaderAssetSession.TrySelectRendererMaterialSlot(renderer, materialSlot: 0, out _, out _));
    }

    [Fact]
    public void TryPrepareMesh_PrefersRealUnityMeshOverInterleavedFallbackAndPreservesFullAttributes()
    {
        var sourceMesh = CreateRichTestMesh();
        var fallbackPayload = Scene3DMeshGeometryBuilder.BuildFromMesh(sourceMesh);
        Assert.True(fallbackPayload.IsValid);

        // 1) PrepareMeshVertices prefers SourceMesh even when a valid fallback payload is provided.
        var fromDirect = Scene3DShaderAssetSession.PrepareMeshVertices(sourceMesh, firstSubMesh: 0, subMeshCount: 0, fallbackPayload);
        Assert.NotNull(fromDirect);
        Assert.Equal(new NVector4(0f, 0f, 1f, -1f), fromDirect!.Vertices[0].Tangent);
        Assert.Equal(new NVector4(0.25f, 0.5f, 0.75f, 0.9f), fromDirect.Vertices[0].Color);
        Assert.Equal(0.7f, fromDirect.Vertices[0].Uv1.X, 4);
        Assert.Equal(0.8f, fromDirect.Vertices[0].Uv1.Y, 4);

        // 2) TryPrepareMesh resolves retained SourceMesh via snapshot.UniqueMeshes AND snapshot.Items.
        using var mainManager = new AssetsManager { LazyLoading = true };
        using var session = new Scene3DShaderAssetSession(mainManager, static _ => null);

        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "MeshAttrScene",
            UniqueMeshes = new List<Scene3DUniqueMesh>
            {
                new Scene3DUniqueMesh
                {
                    MeshIndex = 0,
                    Name = "RichMesh",
                    SourceMesh = null,
                    PreparedGeometry = fallbackPayload
                }
            },
            Items = new List<Scene3DRenderItem>
            {
                new Scene3DRenderItem
                {
                    Index = 0,
                    MeshIndex = 0,
                    Name = "RichMeshItem",
                    SourceMesh = sourceMesh
                }
            }
        };

        var fromItemMesh = session.TryPrepareMesh(snapshot, meshIndex: 0, fallbackPayload, CancellationToken.None);
        Assert.NotNull(fromItemMesh);
        Assert.Equal(new NVector4(0f, 0f, 1f, -1f), fromItemMesh!.Vertices[0].Tangent);
        Assert.Equal(new NVector4(0.25f, 0.5f, 0.75f, 0.9f), fromItemMesh.Vertices[0].Color);
        Assert.Equal(0.7f, fromItemMesh.Vertices[0].Uv1.X, 4);
        Assert.Equal(0.8f, fromItemMesh.Vertices[0].Uv1.Y, 4);
    }

    [Fact]
    public void TryPrepareMesh_ResolvesIndexedDiskMeshViaLowercaseArchiveNameInsteadOfDroppingAttributesToInterleavedFallback()
    {
        string fixturePath = UnityFixtureCorpus.File("6000.3/fixture/StandaloneWindows64/lz4/fixture");
        string meshFileName;
        long meshPathId;
        ShaderPreviewRenderer.Vertex[] expectedVertices;
        using (var probe = new AssetsManager { LazyLoading = true })
        {
            probe.LoadFiles(fixturePath);
            var meshHandle = probe.ProjectIndex.GetHandles().First(static h => h.Type == ClassIDType.Mesh);
            var realMesh = Assert.IsType<Mesh>(probe.ResolveHandle(meshHandle));
            meshFileName = meshHandle.SerializedFileName;
            meshPathId = meshHandle.PathID;
            (expectedVertices, _) = D3D11ShaderPreviewRenderer.BuildSceneMeshVertices(realMesh);
        }

        // Register canonical file in ProjectIndex ONLY, then request mesh via lowercase archive:/ path
        // while also passing a deliberately different 8-float fallback payload.
        using var mainManager = new AssetsManager { LazyLoading = true };
        mainManager.ProjectIndex.AddRecord(
            serializedFileName: meshFileName,
            originalPath: fixturePath,
            pathId: meshPathId,
            name: "FixtureMesh",
            type: ClassIDType.Mesh);

        var dummyFallbackPayload = new Scene3DMeshGeometryPayload
        {
            InterleavedPosNormUv = new float[]
            {
                0f, 0f, 0f,  0f, 1f, 0f,  0f, 0f,
                1f, 0f, 0f,  0f, 1f, 0f,  1f, 0f,
                0f, 0f, 1f,  0f, 1f, 0f,  0f, 1f
            },
            Indices = new[] { 0, 1, 2 }
        };

        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "DiskMeshScene",
            UniqueMeshes = new List<Scene3DUniqueMesh>
            {
                new Scene3DUniqueMesh
                {
                    MeshIndex = 0,
                    Name = "FixtureMesh",
                    SourceMesh = null,
                    MeshSourceFileName = $"archive:/{meshFileName.ToLowerInvariant()}/{meshFileName.ToLowerInvariant()}",
                    MeshPathId = meshPathId,
                    PreparedGeometry = dummyFallbackPayload
                }
            }
        };

        using var session = new Scene3DShaderAssetSession(mainManager, static _ => null);
        var prepared = session.TryPrepareMesh(snapshot, meshIndex: 0, dummyFallbackPayload, CancellationToken.None);

        Assert.NotNull(prepared);
        Assert.Equal(expectedVertices.Length, prepared!.Vertices.Length);
        Assert.Equal(expectedVertices[0].Position, prepared.Vertices[0].Position);
        Assert.Equal(expectedVertices[0].Tangent, prepared.Vertices[0].Tangent);
        Assert.Equal(expectedVertices[0].Color, prepared.Vertices[0].Color);
        Assert.Equal(expectedVertices[0].Uv1, prepared.Vertices[0].Uv1);
    }

    [Fact]
    public void ConvertInterleavedToVertices_SynthesizesOrthogonalTangentsEvenForXAxisNormals()
    {
        float[] interleaved =
        {
            0f, 0f, 0f,  1f, 0f, 0f,  0f, 0f,
            0f, 1f, 0f,  1f, 0f, 0f,  0f, 1f,
            0f, 0f, 1f,  1f, 0f, 0f,  1f, 0f
        };

        var converted = Scene3DShaderAssetSession.ConvertInterleavedToVertices(interleaved, new[] { 0, 1, 2 });
        Assert.Equal(3, converted.Vertices.Length);
        foreach (var v in converted.Vertices)
        {
            var n = new NVector3(v.Normal.X, v.Normal.Y, v.Normal.Z);
            var t = new NVector3(v.Tangent.X, v.Tangent.Y, v.Tangent.Z);
            Assert.InRange(t.Length(), 0.999f, 1.001f);
            Assert.True(MathF.Abs(NVector3.Dot(n, t)) < 1e-4f, $"Tangent {t} was not orthogonal to normal {n}.");
        }
    }

    [Fact]
    public void NonLitDisplayModes_DisableRealShaderCompositeAndCaptureAndBumpDirtyVersion()
    {
        var control = CreateScene3DControl(out _, out var vm);
        var proj = new FreeFlyCameraState().ComputeProjectionMatrix(16f / 9f);
        var eye = new NVector3(0f, 2f, 10f);
        var view = NMatrix.CreateLookAt(eye, NVector3.Zero, NVector3.UnitY);
        var vp = view * proj;
        var frame = CreateValidFrame(width: 8, height: 8, itemIndices: new[] { 0 });

        control.SetScene3DShaderFrame(frame, vp);

        // LitPbr allows compositing and request capture.
        Assert.True(MeshPreviewControl.IsSceneShaderCompositeAllowed(Scene3DDisplayMode.LitPbr));
        Assert.Same(frame, control.TrySelectScene3DShaderFrameForComposite(view, proj, eye));
        Assert.NotNull(control.CaptureScene3DShaderViewRequest());

        var diagnosticModes = new[]
        {
            Scene3DDisplayMode.AlbedoOnly,
            Scene3DDisplayMode.Wireframe,
            Scene3DDisplayMode.Normals,
            Scene3DDisplayMode.ShadingHeatmap
        };

        foreach (var mode in diagnosticModes)
        {
            Assert.False(MeshPreviewControl.IsSceneShaderCompositeAllowed(mode));

            long beforeDirty = control.SceneShaderDirtyVersion;
            control.SetScene3DDisplayMode(mode);
            Assert.True(control.SceneShaderDirtyVersion > beforeDirty);
            Assert.Null(control.TrySelectScene3DShaderFrameForComposite(view, proj, eye));
            Assert.Null(control.CaptureScene3DShaderViewRequest());
        }

        // Switching back to LitPbr immediately restores compositing and request capture.
        control.SetScene3DDisplayMode(Scene3DDisplayMode.LitPbr);
        Assert.Same(frame, control.TrySelectScene3DShaderFrameForComposite(view, proj, eye));
        Assert.NotNull(control.CaptureScene3DShaderViewRequest());

        // Switching mode via ViewModel.SelectedDisplayModeIndex also suppresses composite/capture and bumps dirty version.
        long dirtyBeforeVmSwitch = control.SceneShaderDirtyVersion;
        vm.SelectedDisplayModeIndex = (int)Scene3DDisplayMode.Wireframe;
        Assert.True(control.SceneShaderDirtyVersion > dirtyBeforeVmSwitch);
        Assert.Null(control.TrySelectScene3DShaderFrameForComposite(view, proj, eye));
        Assert.Null(control.CaptureScene3DShaderViewRequest());

        vm.SelectedDisplayModeIndex = (int)Scene3DDisplayMode.LitPbr;
        Assert.Same(frame, control.TrySelectScene3DShaderFrameForComposite(view, proj, eye));
        Assert.NotNull(control.CaptureScene3DShaderViewRequest());
    }

    [Fact]
    public void ComputeSceneShaderTargetSize_RestoresNativeHiDpiScalingWithoutArtificialCap()
    {
        Assert.Equal((1600, 900), MeshPreviewControl.ComputeSceneShaderTargetSize(1280, 720, 1.25));
        Assert.Equal((1920, 1080), MeshPreviewControl.ComputeSceneShaderTargetSize(1280, 720, 1.5));
        Assert.Equal((2240, 1260), MeshPreviewControl.ComputeSceneShaderTargetSize(1280, 720, 1.75));
        Assert.Equal((2560, 1440), MeshPreviewControl.ComputeSceneShaderTargetSize(1280, 720, 2.0));
        Assert.Equal((3840, 2160), MeshPreviewControl.ComputeSceneShaderTargetSize(1920, 1080, 2.0));
        Assert.Equal((1800, 3200), MeshPreviewControl.ComputeSceneShaderTargetSize(900, 1600, 2.0));
        Assert.Equal((2560, 1440), MeshPreviewControl.ComputeSceneShaderTargetSize(1920, 1080, 2.0, maxTextureDimension: 2560));
        Assert.Equal((1440, 2560), MeshPreviewControl.ComputeSceneShaderTargetSize(900, 1600, 2.0, maxTextureDimension: 2560));
    }

    [Fact]
    public void SwitchingSceneViewModesUpdatesTheCapturedCameraAndRestoresTheAuthoredView()
    {
        var control = CreateScene3DControl(out _, out var vm);
        vm.CameraChanged += control.ApplySelectedSceneCamera;
        var tilted = NVector3.Normalize(new NVector3(0, -0.5f, 1));
        var source = new Scene3DCameraInfo(new("scene", 5, "scene#5"), "Camera", new(0, 3, -6), tilted,
            NVector3.UnitY, 0.1f, 100, 60, 4, uint.MaxValue, true, true, false, null, null);
        vm.SelectedCamera = new("Camera", source, true);
        var native = Assert.IsType<Scene3DShaderViewRequest>(control.CaptureScene3DShaderViewRequest());
        Assert.Equal(source.View, native.ViewRightHanded);
        Assert.Equal(1f, native.ProjectionOpenGl.M44);
        vm.SelectedViewModeIndex = 1;
        var planar = Assert.IsType<Scene3DShaderViewRequest>(control.CaptureScene3DShaderViewRequest());
        Assert.NotEqual(native.ViewRightHanded, planar.ViewRightHanded);
        Assert.Equal(1f, planar.ProjectionOpenGl.M44);
        vm.SelectedViewModeIndex = 2;
        Assert.True(control.IsFreeCameraActive);
        var perspective = Assert.IsType<Scene3DShaderViewRequest>(control.CaptureScene3DShaderViewRequest());
        Assert.Equal(0f, perspective.ProjectionOpenGl.M44);
        Assert.Equal(source.PositionRH, perspective.EyeRightHanded);
        vm.SelectedViewModeIndex = 0;
        var restored = Assert.IsType<Scene3DShaderViewRequest>(control.CaptureScene3DShaderViewRequest());
        Assert.Equal(native.ViewRightHanded, restored.ViewRightHanded);
        Assert.Equal(native.ProjectionOpenGl, restored.ProjectionOpenGl);
    }

    [Fact]
    public void CaptureScene3DShaderViewRequest_PopulatesExactClipPlanesAndEffectiveLighting()
    {
        var sunLight = new Scene3DLightInfo(
            Name: "Sun",
            Kind: LightType.Directional,
            DirectionOrPositionRH: NVector3.Normalize(new NVector3(0.3f, -0.8f, -0.5f)),
            ColorRgb: new NVector3(1.0f, 0.92f, 0.80f),
            Intensity: 1.6f,
            Range: 0f,
            IsEnabled: true);

        var control = CreateScene3DControl(out var snapshot, out var vm, sceneLights: new[] { sunLight });
        var freeCam = Assert.IsType<SceneViewportCamera>(GetPrivateField(control, "_camera")).Studio;
        freeCam.NearPlane = 0.05f;
        freeCam.FarPlane = 100000f; // Extreme far/near ratio where matrix M33+1 inversion loses precision.

        var proj = freeCam.ComputeProjectionMatrix(16f / 9f);
        var eye = new NVector3(0f, 3f, 12f);
        var view = NMatrix.CreateLookAt(eye, NVector3.Zero, NVector3.UnitY);

        // Seed exact clip planes (as RenderFullScene3DInstancedPass does).
        _ = control.TrySelectScene3DShaderFrameForComposite(view, proj, eye, nearPlane: 0.05f, farPlane: 100000f);

        var reqWithSceneLights = control.CaptureScene3DShaderViewRequest();
        Assert.NotNull(reqWithSceneLights);
        Assert.Equal(0.05f, reqWithSceneLights!.NearPlane);
        Assert.Equal(100000f, reqWithSceneLights.FarPlane);

        var expectedSceneLighting = Scene3DSceneBuilder.ComputeEffectiveLighting(snapshot.SceneLights, useSceneLights: true);
        Assert.Equal(expectedSceneLighting, reqWithSceneLights.EffectiveLighting);
        Assert.True(reqWithSceneLights.EffectiveLighting!.UsingSceneLights);

        // Toggling Scene Lights OFF via ViewModel updates EffectiveLighting and bumps SceneShaderDirtyVersion.
        long dirtyBeforeToggle = control.SceneShaderDirtyVersion;
        vm.UseSceneLights = false;
        Assert.True(control.SceneShaderDirtyVersion > dirtyBeforeToggle);

        var reqWithStudioLights = control.CaptureScene3DShaderViewRequest();
        Assert.NotNull(reqWithStudioLights);
        var expectedStudioLighting = Scene3DSceneBuilder.ComputeEffectiveLighting(snapshot.SceneLights, useSceneLights: false);
        Assert.Equal(expectedStudioLighting, reqWithStudioLights!.EffectiveLighting);
        Assert.False(reqWithStudioLights.EffectiveLighting!.UsingSceneLights);
        Assert.NotEqual(reqWithSceneLights.EffectiveLighting, reqWithStudioLights.EffectiveLighting);

        // Toggling Scene Lights back ON via control method restores scene lighting.
        control.SetScene3DUseSceneLights(true);
        var reqRestored = control.CaptureScene3DShaderViewRequest();
        Assert.NotNull(reqRestored);
        Assert.Equal(expectedSceneLighting, reqRestored!.EffectiveLighting);
    }

    [Fact]
    public void ComputeScene3DShaderRenderSignature_ChangesOnLightingDisplayModeAndClipPlanes()
    {
        var sunLight = new Scene3DLightInfo(
            Name: "Sun",
            Kind: LightType.Directional,
            DirectionOrPositionRH: NVector3.Normalize(new NVector3(0.4f, -0.7f, -0.5f)),
            ColorRgb: new NVector3(1.0f, 0.9f, 0.75f),
            Intensity: 1.5f,
            Range: 0f,
            IsEnabled: true);

        var snapshot = new Scene3DPreviewSnapshot { SceneTitle = "SigScene" };
        var view = NMatrix.CreateLookAt(new NVector3(0f, 2f, 8f), NVector3.Zero, NVector3.UnitY);
        var proj = new FreeFlyCameraState().ComputeProjectionMatrix(16f / 9f);
        var draws = new[]
        {
            new Scene3DShaderDraw(ItemIndex: 0, MaterialKey: 1, MeshKey: 0, WorldUnity: NMatrix.Identity, ViewDepth: 8f)
        };

        var sceneLighting = Scene3DSceneBuilder.ComputeEffectiveLighting(new[] { sunLight }, useSceneLights: true);
        var studioLighting = Scene3DSceneBuilder.ComputeEffectiveLighting(new[] { sunLight }, useSceneLights: false);

        var baseRequest = new Scene3DShaderViewRequest(
            view,
            proj,
            new NVector3(0f, 2f, 8f),
            1280,
            720,
            snapshot,
            Array.Empty<Scene3DShaderViewItem>(),
            NearPlane: 0.1f,
            FarPlane: 5000f,
            EffectiveLighting: sceneLighting);

        int sigBase = MainWindow.ComputeScene3DShaderRenderSignature(baseRequest, Scene3DDisplayMode.LitPbr, draws);
        int sigSame = MainWindow.ComputeScene3DShaderRenderSignature(baseRequest, Scene3DDisplayMode.LitPbr, draws);
        Assert.Equal(sigBase, sigSame);

        int sigStudioLights = MainWindow.ComputeScene3DShaderRenderSignature(
            baseRequest with { EffectiveLighting = studioLighting },
            Scene3DDisplayMode.LitPbr,
            draws);
        Assert.NotEqual(sigBase, sigStudioLights);

        int sigWireframe = MainWindow.ComputeScene3DShaderRenderSignature(
            baseRequest,
            Scene3DDisplayMode.Wireframe,
            draws);
        Assert.NotEqual(sigBase, sigWireframe);

        int sigDifferentClip = MainWindow.ComputeScene3DShaderRenderSignature(
            baseRequest with { FarPlane = 20000f },
            Scene3DDisplayMode.LitPbr,
            draws);
        Assert.NotEqual(sigBase, sigDifferentClip);
    }

    private static SerializedFile CreateDummySerializedFile(string fileName)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.fileName = fileName;
        return sf;
    }

    private static Material CreateMaterial(string name, SerializedFile sf, long pathId)
    {
        var mat = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        mat.m_Name = name;
        mat.assetsFile = sf;
        mat.m_PathID = pathId;
        mat.m_Shader = new PPtr<Shader>(0, 0, sf);
        mat.m_Parent = new PPtr<Material>(0, 0, sf);
        mat.m_ValidKeywords = Array.Empty<string>();
        mat.m_InvalidKeywords = Array.Empty<string>();
        mat.stringTagMap = Array.Empty<KeyValuePair<string, string>>();
        mat.m_CustomRenderQueue = -1;
        mat.m_SavedProperties = new UnityPropertySheet();
        return mat;
    }

    private static Mesh CreateRichTestMesh()
    {
        var mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
        mesh.m_Name = "RichTestMesh";
        mesh.m_VertexCount = 3;
        mesh.m_Vertices = new[] { 1f, 2f, 3f, 4f, 5f, 6f, 7f, 8f, 9f };
        mesh.m_Normals = new[] { 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f, 0f };
        mesh.m_Tangents = new[] { 0f, 0f, 1f, -1f, 0f, 1f, 0f, 1f, 1f, 0f, 0f, -1f };
        mesh.m_Colors = new[] { 0.25f, 0.5f, 0.75f, 0.9f, 1f, 0f, 0f, 1f, 0f, 1f, 0f, 0.5f };
        mesh.m_UV0 = new[] { 0.1f, 0.2f, 0.3f, 0.4f, 0.5f, 0.6f };
        mesh.m_UV1 = new[] { 0.7f, 0.8f, 0.9f, 1.0f, 0.2f, 0.3f };
        mesh.m_Indices = new List<uint> { 0, 1, 2 };
        var subMesh = (SubMesh)RuntimeHelpers.GetUninitializedObject(typeof(SubMesh));
        subMesh.indexCount = 3;
        subMesh.vertexCount = 3;
        mesh.m_SubMeshes = new[] { subMesh };
        typeof(Mesh).GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, true);
        typeof(Mesh).GetField("m_ProcessLock", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, new object());
        return mesh;
    }

    private static Scene3DShaderFrame CreateValidFrame(int width, int height, IEnumerable<int> itemIndices)
    {
        int pixels = width * height;
        var rgba = new byte[pixels * 4];
        var depth = new float[pixels];
        Array.Fill(depth, 0.5f);
        return new Scene3DShaderFrame(width, height, rgba, depth, new HashSet<int>(itemIndices));
    }

    private static MeshPreviewControl CreateScene3DControl(
        out Scene3DPreviewSnapshot snapshot,
        out Scene3DPreviewViewModel vm,
        IReadOnlyList<Scene3DLightInfo>? sceneLights = null)
    {
        var uniqueMeshes = new List<Scene3DUniqueMesh>
        {
            new Scene3DUniqueMesh
            {
                MeshIndex = 0,
                LocalMin = new NVector3(-0.5f, -0.5f, -0.5f),
                LocalMax = new NVector3(0.5f, 0.5f, 0.5f)
            }
        };

        var items = new List<Scene3DRenderItem>
        {
            new Scene3DRenderItem
            {
                Index = 0,
                MeshIndex = 0,
                Name = "TestItem",
                SourceFileName = "scene0.assets",
                GameObjectPathId = 1000,
                IsActive = true,
                WorldMatrix = NMatrix.Identity,
                WorldMin = new NVector3(-0.5f, -0.5f, -0.5f),
                WorldMax = new NVector3(0.5f, 0.5f, 0.5f)
            }
        };

        snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "ViewportSyncTestScene",
            BoundsMin = new NVector3(-10f, -10f, -10f),
            BoundsMax = new NVector3(10f, 10f, 10f),
            UniqueMeshes = uniqueMeshes,
            Items = items,
            SceneLights = sceneLights != null ? new List<Scene3DLightInfo>(sceneLights) : new List<Scene3DLightInfo>()
        };

        vm = new Scene3DPreviewViewModel(isShaderViewAvailable: static () => true);
        vm.LoadSnapshot(snapshot);

        var control = new MeshPreviewControl();
        control.Arrange(new Rect(0, 0, 1280, 720));
        SetPrivateField(control, "isScene3DMode", true);
        SetPrivateField(control, "activeSceneSnapshot", snapshot);
        SetPrivateField(control, "activeSceneViewModel", vm);
        return control;
    }

    [Fact]
    public void WalkModeEntry_PreservesActiveCameraImmediatelyInShaderView_AndShowCollidersActivatesOverlay()
    {
        var control = CreateScene3DControl(out _, out var vm);
        var freeCam = Assert.IsType<SceneViewportCamera>(GetPrivateField(control, "_camera")).Studio;
        freeCam.Position = new NVector3(18.5f, 4.2f, -11.3f);
        freeCam.YawRadians = 0.72f;
        freeCam.PitchRadians = -0.18f;
        vm.IsFreeCameraEnabled = true;
        vm.IsThirdPersonWalkCamera = true;
        vm.UseOriginalShaders = true;

        vm.FiltersChanged += () => control.SyncScene3DSettingsFromViewModel();

        vm.IsWalkModeEnabled = true;
        var req = control.CaptureScene3DShaderViewRequest();
        Assert.NotNull(req);
        Assert.True(
            NVector3.Distance(freeCam.Position, req!.EyeRightHanded) < 0.05f,
            $"Walk entry camera mismatch: expected={freeCam.Position}, actual={req.EyeRightHanded}");

        Assert.False(vm.ShowColliders);
        vm.ShowColliders = true;
        Assert.True((vm.ActiveSpatialOverlayFlags & Scene3DSpatialOverlayFlags.Colliders) != 0);
        Assert.NotNull(control.ActiveSceneColliderIndex);

        vm.IsWalkModeEnabled = false;
        vm.ShowColliders = false;
        Assert.False((vm.ActiveSpatialOverlayFlags & Scene3DSpatialOverlayFlags.Colliders) != 0);
        Assert.Null(control.ActiveSceneColliderIndex);
    }

    private static object? GetPrivateField(object target, string name)
    {
        var field = target.GetType().GetField(name, PrivateInstance);
        Assert.NotNull(field);
        return field!.GetValue(target);
    }

    private static void SetPrivateField(object target, string name, object? value)
    {
        var field = target.GetType().GetField(name, PrivateInstance);
        Assert.NotNull(field);
        field!.SetValue(target, value);
    }
}
