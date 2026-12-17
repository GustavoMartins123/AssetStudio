#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.ViewModels;
using Xunit;
using Xunit.Abstractions;
using NMatrix = System.Numerics.Matrix4x4;
using NVector3 = System.Numerics.Vector3;
using NVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class ViewportUnified60FpsTests(ITestOutputHelper output)
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly ITestOutputHelper _output = output;

    [Fact]
    public void PureMvvmShaderOptionToggles_DefaultOn_RaiseEvents_BumpDirtyVersion_AndMatchAxaml()
    {
        var vm = new Scene3DPreviewViewModel(isShaderViewAvailable: static () => true);
        Assert.True(vm.EnableShadows);
        Assert.True(vm.EnableSkybox);
        Assert.True(vm.EnableSceneFog);

        int optionEvents = 0;
        var changedProps = new List<string?>();
        vm.ShaderOptionsChanged += () => optionEvents++;
        vm.PropertyChanged += (_, e) => changedProps.Add(e.PropertyName);

        vm.EnableShadows = false;
        vm.EnableSkybox = false;
        vm.EnableSceneFog = false;

        Assert.Equal(3, optionEvents);
        Assert.Contains(nameof(Scene3DPreviewViewModel.EnableShadows), changedProps);
        Assert.Contains(nameof(Scene3DPreviewViewModel.EnableSkybox), changedProps);
        Assert.Contains(nameof(Scene3DPreviewViewModel.EnableSceneFog), changedProps);

        // Setting identical value does not re-fire.
        vm.EnableShadows = false;
        Assert.Equal(3, optionEvents);

        // Toggles persist across scene resets (just like IsShaderViewEnabled).
        vm.ResetShaderViewForNewScene();
        Assert.False(vm.EnableShadows);
        Assert.False(vm.EnableSkybox);
        Assert.False(vm.EnableSceneFog);

        // MeshPreviewControl.NotifySceneShaderOptionsChanged and ViewModel changes bump SceneShaderDirtyVersion.
        var control = CreateScene3DControl(out _, out var controlVm);
        long v0 = control.SceneShaderDirtyVersion;
        control.NotifySceneShaderOptionsChanged();
        long v1 = control.SceneShaderDirtyVersion;
        Assert.True(v1 > v0);

        controlVm.EnableShadows = false;
        long v2 = control.SceneShaderDirtyVersion;
        Assert.True(v2 > v1);

        controlVm.EnableSkybox = false;
        long v3 = control.SceneShaderDirtyVersion;
        Assert.True(v3 > v2);

        controlVm.EnableSceneFog = false;
        long v4 = control.SceneShaderDirtyVersion;
        Assert.True(v4 > v3);

        // Check the bindings on the scene toolbar, including the user's shader choice.
        string repoRoot = SyntheticSerializedFile.LocateRepositoryRoot();
        string axaml = File.ReadAllText(Path.Combine(repoRoot, "AssetStudio.Avalonia", "MainWindow.axaml"));
        Assert.Contains("Scene3DPreview.UseOriginalShaders, Mode=TwoWay", axaml, StringComparison.Ordinal);
        Assert.Contains("Scene3DPreview.CanToggleShaderView", axaml, StringComparison.Ordinal);
        Assert.Contains("Scene3DPreview.EnableShadows, Mode=TwoWay", axaml, StringComparison.Ordinal);
        Assert.Contains("Scene3DPreview.EnableSkybox, Mode=TwoWay", axaml, StringComparison.Ordinal);
        Assert.Contains("Scene3DPreview.EnableSceneFog, Mode=TwoWay", axaml, StringComparison.Ordinal);
        Assert.Equal(16, MainWindow.Scene3DShaderViewIntervalMs);
    }

    [Fact]
    public void UnifiedFrames_NeverSuppressDuringCameraMotionOrPoseChange_WhilePreservingDiagnosticAndLegacyBehavior()
    {
        var control = CreateScene3DControl(out _, out var vm);
        var proj = new FreeFlyCameraState().ComputeProjectionMatrix(16f / 9f);
        var eye1 = new NVector3(0f, 3f, 10f);
        var view1 = NMatrix.CreateLookAt(eye1, NVector3.Zero, NVector3.UnitY);
        var vp1 = view1 * proj;

        var eye2 = new NVector3(6f, 4f, 12f);
        var view2 = NMatrix.CreateLookAt(eye2, NVector3.Zero, NVector3.UnitY);
        var vp2 = view2 * proj;

        // 1. Unified zero-copy shared-handle frame (empty RgbaPixels, empty Depth, even empty RenderedItemIndices for skybox-only).
        var unifiedShared = new Scene3DShaderFrame(
            Width: 64,
            Height: 36,
            RgbaPixels: Array.Empty<byte>(),
            Depth: Array.Empty<float>(),
            RenderedItemIndices: new HashSet<int>(),
            SharedPresentHandle: (nint)0x12345678,
            PresentSlotIndex: 0,
            IsUnifiedSceneFrame: true);

        Assert.True(MeshPreviewControl.IsValidSceneShaderFrame(unifiedShared));
        Assert.True(MeshPreviewControl.CanCompositeScene3DShaderFrame(unifiedShared, isCameraMoving: true, vp1, vp2));

        // 2. Unified PBO fallback frame (RgbaPixels populated, empty Depth, handle == 0).
        var unifiedPbo = new Scene3DShaderFrame(
            Width: 16,
            Height: 16,
            RgbaPixels: new byte[16 * 16 * 4],
            Depth: Array.Empty<float>(),
            RenderedItemIndices: new HashSet<int> { 0 },
            SharedPresentHandle: 0,
            PresentSlotIndex: -1,
            IsUnifiedSceneFrame: true);

        Assert.True(MeshPreviewControl.IsValidSceneShaderFrame(unifiedPbo));
        Assert.True(MeshPreviewControl.CanCompositeScene3DShaderFrame(unifiedPbo, isCameraMoving: true, vp1, vp2));

        // 3. Invalid unified frame (neither shared handle nor full RGBA buffer) is rejected.
        var invalidUnified = new Scene3DShaderFrame(
            Width: 16,
            Height: 16,
            RgbaPixels: new byte[8],
            Depth: Array.Empty<float>(),
            RenderedItemIndices: new HashSet<int> { 0 },
            SharedPresentHandle: 0,
            PresentSlotIndex: -1,
            IsUnifiedSceneFrame: true);
        Assert.False(MeshPreviewControl.IsValidSceneShaderFrame(invalidUnified));
        Assert.False(MeshPreviewControl.CanCompositeScene3DShaderFrame(invalidUnified, isCameraMoving: false, vp1, vp1));

        // 4. Live camera drag + pose movement NEVER suppresses unified presentation or 60 FPS capture.
        control.SetScene3DShaderFrame(unifiedShared, vp1);
        SetPrivateField(control, "isSceneCameraPointerDragging", true);
        SetPrivateField(control, "lastSceneCameraMoveTimestamp", Stopwatch.GetTimestamp());
        Assert.True(control.IsSceneCameraMoving);

        Assert.Same(unifiedShared, control.TrySelectScene3DShaderFrameForComposite(view1, proj, eye1));
        Assert.Same(unifiedShared, control.TrySelectScene3DShaderFrameForComposite(view2, proj, eye2));
        var movingRequest = control.CaptureScene3DShaderViewRequest();
        Assert.NotNull(movingRequest);
        Assert.False(movingRequest!.IsInteractiveQuality);

        // 5. Diagnostic display modes still cleanly drop unified presentation & capture back to OpenGL.
        vm.SelectedDisplayModeIndex = (int)Scene3DDisplayMode.Wireframe;
        Assert.Null(control.TrySelectScene3DShaderFrameForComposite(view2, proj, eye2));
        Assert.Null(control.CaptureScene3DShaderViewRequest());

        vm.SelectedDisplayModeIndex = (int)Scene3DDisplayMode.LitPbr;
        Assert.Same(unifiedShared, control.TrySelectScene3DShaderFrameForComposite(view2, proj, eye2));
        Assert.NotNull(control.CaptureScene3DShaderViewRequest());

        // 6. Clearing frame (Shaders toggled OFF) cleanly yields null.
        control.SetScene3DShaderFrame(null);
        Assert.Null(control.TrySelectScene3DShaderFrameForComposite(view2, proj, eye2));

        // 7. Unified present shader flips V and outputs opaque RGBA without extra gamma pow().
        string unifiedFs = MeshPreviewControl.SceneShaderUnifiedPresentFragmentShaderSource;
        Assert.Contains("1.0 - vUv.y", unifiedFs, StringComparison.Ordinal);
        Assert.DoesNotContain("pow(", unifiedFs, StringComparison.Ordinal);
        Assert.DoesNotContain("gl_FragDepth", unifiedFs, StringComparison.Ordinal);
    }

    [Fact]
    public void CaptureRequest_IncludesEnvironmentShadowsOnlyCastersAndLiveOverrides_AndFallbackPbrConvertsCorrectly()
    {
        var env = new Scene3DEnvironmentInfo
        {
            HasRenderSettings = true,
            FogEnabled = true,
            FogMode = 1,
            FogColor = new NVector3(0.4f, 0.5f, 0.6f),
            LinearFogStart = 10f,
            LinearFogEnd = 120f,
            ReflectionIntensity = 0.85f
        };

        var normalItem = new Scene3DRenderItem
        {
            Index = 0,
            MeshIndex = 0,
            TextureIndex = 0,
            Name = "Crate",
            MaterialName = "CrateMat",
            ShaderName = "Universal Render Pipeline/Lit",
            MaterialSourceFileName = "scene0.assets",
            MaterialPathId = 500,
            SourceFileName = "scene0.assets",
            GameObjectPathId = 1000,
            IsActive = true,
            WorldMatrix = NMatrix.Identity,
            WorldMin = new NVector3(-1f, -1f, -1f),
            WorldMax = new NVector3(1f, 1f, 1f),
            Tint = new NVector4(0.5f, 0.5f, 0.5f, 1f),
            Metallic = 0.25f,
            Roughness = 0.3f,
            EmissionColor = new NVector3(0.2f, 0.4f, 0.8f),
            CastShadows = Renderer.ShadowCastingModeOn,
            ReceiveShadows = 1
        };

        var shadowsOnlyItem = new Scene3DRenderItem
        {
            Index = 1,
            MeshIndex = 0,
            Name = "HiddenRoofCaster",
            SourceFileName = "scene0.assets",
            GameObjectPathId = 1001,
            IsActive = true,
            WorldMatrix = NMatrix.CreateTranslation(0f, 5f, 0f),
            WorldMin = new NVector3(-2f, 4.5f, -2f),
            WorldMax = new NVector3(2f, 5.5f, 2f),
            CastShadows = Renderer.ShadowCastingModeShadowsOnly,
            ReceiveShadows = 0
        };

        var control = CreateScene3DControl(out _, out _, customItems: [normalItem, shadowsOnlyItem], environment: env);
        var proj = new FreeFlyCameraState().ComputeProjectionMatrix(16f / 9f);
        var eye = new NVector3(0f, 2f, 10f);
        var view = NMatrix.CreateLookAt(eye, NVector3.Zero, NVector3.UnitY);
        _ = control.TrySelectScene3DShaderFrameForComposite(view, proj, eye);

        // Apply live material override + session texture override (2x2 top-down RGBA: top row red, bottom row blue).
        var topDownRgba = new byte[]
        {
            255, 0, 0, 255,   255, 0, 0, 255,
            0, 0, 255, 255,   0, 0, 255, 255
        };
        var livePayload = new MaterialLiveTexturePayload(2, 2, topDownRgba, HasAlpha: false);
        var liveOverride = new MaterialLivePreviewOverride
        {
            MaterialSourceFileName = "scene0.assets",
            MaterialPathId = 500,
            MaterialName = "CrateMat",
            Tint = new NVector4(1f, 0.25f, 0.5f, 1f),
            Metallic = 0.8f,
            Roughness = 0.2f,
            EmissionColor = new NVector3(1.5f, 0.5f, 0.1f),
            IsDoubleSided = true,
            BaseColorTextureMode = LiveTextureOverrideMode.Replace,
            BaseColorTexture = livePayload
        };
        control.ApplyScene3DLiveMaterialOverride(liveOverride);

        var req = control.CaptureScene3DShaderViewRequest();
        Assert.NotNull(req);
        Assert.Same(env, req!.EffectiveLighting?.Environment);
        Assert.Equal(2, req.Items.Count);
        Assert.Contains(req.Items, static x => x.Item.Index == 0);
        Assert.Contains(req.Items, static x => x.Item.Index == 1 && x.Item.IsShadowsOnly);
        Assert.Same(liveOverride, req.LiveMaterialOverride);
        Assert.NotNull(req.LiveEditedItemIndices);
        Assert.Contains(0, req.LiveEditedItemIndices!);

        // Verify FallbackPbrMaterialData conversion (linear tint, smoothness=1-roughness, emission w=1, bottom-up texture row flip).
        var fbData = MainWindow.BuildFallbackPbrMaterialDataForTest(normalItem, liveOverride);
        Assert.Equal(0.8f, fbData.Metallic, 4);
        Assert.Equal(0.8f, fbData.Smoothness, 4);
        Assert.True(fbData.IsDoubleSided);
        Assert.Equal(1f, fbData.EmissionColorLinear.W);
        Assert.Equal(1.5f, fbData.EmissionColorLinear.X, 4);
        Assert.True(fbData.BaseColorLinear.Y < 0.1f, "sRGB 0.25 must convert to linear (~0.051).");
        Assert.NotNull(fbData.BaseMap);
        Assert.True(fbData.BaseMap!.Srgb);
        // Row 0 of bottom-up Unity texture should now be the original bottom row (blue: 0, 0, 255, 255).
        Assert.Equal(0, fbData.BaseMap.Pixels[0]);
        Assert.Equal(0, fbData.BaseMap.Pixels[1]);
        Assert.Equal(255, fbData.BaseMap.Pixels[2]);
        // Row 1 should be the original top row (red: 255, 0, 0, 255).
        Assert.Equal(255, fbData.BaseMap.Pixels[8]);
        Assert.Equal(0, fbData.BaseMap.Pixels[9]);
        Assert.Equal(0, fbData.BaseMap.Pixels[10]);
    }

    [Fact]
    public void ReflectionProbeConversionAndSelection_AndStatusTextAndSignature_WorkCleanly()
    {
        var dummyCube = SoftUniformDefaults.CreateReflectionProbe(new NVector3(0.2f, 0.3f, 0.4f), srgb: true);

        var probeLow = new Scene3DReflectionProbeInfo(
            Name: "OuterProbe",
            WorldPositionRH: new NVector3(4f, 2f, 1f), // LH X = -4
            BoxSize: new NVector3(20f, 10f, 20f),
            BoxOffsetRH: new NVector3(1f, 0f, 0f),     // LH offset X = -1 -> center = (-5, 2, 1)
            Intensity: 1.2f,
            BlendDistance: 1f,
            BoxProjection: true,
            Importance: 1,
            IsHdr: true,
            Mode: 0,
            IsEnabled: true,
            BakedTexture: Scene3DAssetRef.Empty,
            CustomBakedTexture: Scene3DAssetRef.Empty);

        var probeHigh = new Scene3DReflectionProbeInfo(
            Name: "InnerProbe",
            WorldPositionRH: new NVector3(5f, 2f, 1f), // LH X = -5
            BoxSize: new NVector3(6f, 6f, 6f),
            BoxOffsetRH: NVector3.Zero,
            Intensity: 1.5f,
            BlendDistance: 0.5f,
            BoxProjection: true,
            Importance: 5,
            IsHdr: true,
            Mode: 0,
            IsEnabled: true,
            BakedTexture: Scene3DAssetRef.Empty,
            CustomBakedTexture: Scene3DAssetRef.Empty);

        var gpuLow = MainWindow.ConvertReflectionProbeToGpuEntry(probeLow, dummyCube, TextureFormat.BC6H, out var boundsLow);
        var gpuHigh = MainWindow.ConvertReflectionProbeToGpuEntry(probeHigh, dummyCube, TextureFormat.BC6H, out var boundsHigh);

        Assert.Equal(new NVector3(-4f, 2f, 1f), gpuLow.WorldPositionUnity);
        Assert.Equal(new NVector3(-15f, -3f, -9f), gpuLow.BoxMinUnity);
        Assert.Equal(new NVector3(5f, 7f, 11f), gpuLow.BoxMaxUnity);
        Assert.Equal(new NVector3(-8f, -1f, -2f), gpuHigh.BoxMinUnity);
        Assert.Equal(new NVector3(-2f, 5f, 4f), gpuHigh.BoxMaxUnity);

        var bounds = new[] { boundsLow, boundsHigh };
        // Inside both probes -> higher Importance wins (index 1).
        Assert.Equal(1, MainWindow.SelectReflectionProbeIndex(new NVector3(-5f, 2f, 1f), bounds));
        // Inside only outer probe -> index 0.
        Assert.Equal(0, MainWindow.SelectReflectionProbeIndex(new NVector3(3f, 2f, 1f), bounds));
        // Outside all probes -> -1.
        Assert.Equal(-1, MainWindow.SelectReflectionProbeIndex(new NVector3(50f, 2f, 1f), bounds));

        // Status text formatting
        string status = MainWindow.FormatScene3DShaderStatusText(
            realReadyMaterialCount: 12,
            fallbackMaterialCount: 3,
            loadingMore: false,
            shadowsEnabled: true,
            hasSkybox: true,
            skyboxEnabled: true);
        Assert.Equal("12 real shaders · 3 fallback PBR · Shadows · Skybox", status);

        string statusLoading = MainWindow.FormatScene3DShaderStatusText(
            realReadyMaterialCount: 1,
            fallbackMaterialCount: 0,
            loadingMore: true,
            shadowsEnabled: false,
            hasSkybox: true,
            skyboxEnabled: false);
        Assert.Equal("1 real shader · loading...", statusLoading);

        // Render signature responds to Shadows / Skybox / Fog options and FallbackPbr flag.
        var snap = new Scene3DPreviewSnapshot { SceneTitle = "Sig" };
        var view = NMatrix.CreateLookAt(new NVector3(0f, 2f, 6f), NVector3.Zero, NVector3.UnitY);
        var proj = new FreeFlyCameraState().ComputeProjectionMatrix(16f / 9f);
        var req = new Scene3DShaderViewRequest(view, proj, new NVector3(0f, 2f, 6f), 640, 360, snap, Array.Empty<Scene3DShaderViewItem>());
        var draw = new[] { new Scene3DShaderDraw(0, 1, 0, NMatrix.Identity, 6f, IsFallbackPbr: true) };

        int sigAllOn = MainWindow.ComputeScene3DShaderRenderSignature(req, Scene3DDisplayMode.LitPbr, draw, Scene3DShaderRenderOptions.UnifiedDefault);
        int sigNoShadows = MainWindow.ComputeScene3DShaderRenderSignature(req, Scene3DDisplayMode.LitPbr, draw, Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false });
        int sigNoSkybox = MainWindow.ComputeScene3DShaderRenderSignature(req, Scene3DDisplayMode.LitPbr, draw, Scene3DShaderRenderOptions.UnifiedDefault with { EnableSkybox = false });
        int sigNoFog = MainWindow.ComputeScene3DShaderRenderSignature(req, Scene3DDisplayMode.LitPbr, draw, Scene3DShaderRenderOptions.UnifiedDefault with { EnableFog = false });
        int sigReal = MainWindow.ComputeScene3DShaderRenderSignature(req, Scene3DDisplayMode.LitPbr, [draw[0] with { IsFallbackPbr = false }], Scene3DShaderRenderOptions.UnifiedDefault);

        Assert.NotEqual(sigAllOn, sigNoShadows);
        Assert.NotEqual(sigAllOn, sigNoSkybox);
        Assert.NotEqual(sigAllOn, sigNoFog);
        Assert.NotEqual(sigAllOn, sigReal);
    }

    [Fact]
    public async Task Scene3DShaderViewWorker_AdapterLuidSharedPresentAndLiveShadowToggle_WorksEndToEnd_LiveD3D11()
    {
        if (!OperatingSystem.IsWindows() || !D3D11PreviewDevice.IsSupportedOnCurrentHost())
        {
            return;
        }

        long expectedLuid;
        using (var probeDevice = new D3D11PreviewDevice())
        {
            expectedLuid = probeDevice.AdapterLuid;
        }
        Assert.NotEqual(0L, expectedLuid);

        using var worker = new Scene3DShaderViewWorker(preferredAdapterLuid: expectedLuid, enableSharedPresent: true);

        var (deviceLuid, supportsShared) = await worker.EnqueueUploadAsync(renderer =>
        {
            var (verts, indices) = CreateQuadMesh();
            renderer.AddMesh(0, verts, indices);
            renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(
                BaseColorLinear: new NVector4(0.85f, 0.85f, 0.85f, 1f),
                EmissionColorLinear: NVector4.Zero,
                UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
                Smoothness: 0.2f,
                IsDoubleSided: true));
            return (renderer.DeviceAdapterLuid, renderer.SupportsSharedPresent);
        });

        Assert.Equal(expectedLuid, deviceLuid);
        Assert.True(supportsShared);

        var sun = new Scene3DLightInfo(
            Name: "Sun",
            Kind: LightType.Directional,
            DirectionOrPositionRH: new NVector3(0f, -1f, 0f),
            ColorRgb: NVector3.One,
            Intensity: 2.0f,
            Range: 0f,
            IsEnabled: true,
            DirectionRH: new NVector3(0f, -1f, 0f),
            ShadowType: 2,
            ShadowStrength: 1f);
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([sun], useSceneLights: true);

        var eyeRh = new NVector3(0f, 8f, 0.01f);
        var viewRh = NMatrix.CreateLookAt(eyeRh, NVector3.Zero, NVector3.UnitY);
        var projGl = new FreeFlyCameraState().ComputeProjectionMatrix(1f);
        var (viewLh, projD3d, eyeLh) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(viewRh, projGl, eyeRh);

        var draws = new[]
        {
            // Ground receiver at y=0
            new Scene3DShaderDraw(0, 1, 0, NMatrix.CreateScale(4f), 8f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 1,
                WorldCenterUnity: NVector3.Zero, WorldBoundsExtentUnity: new NVector3(4f, 0.1f, 4f)),
            // ShadowsOnly blocker above center at y=2 (CastShadows == 3)
            new Scene3DShaderDraw(1, 1, 0, NMatrix.CreateScale(1.2f) * NMatrix.CreateTranslation(0f, 2f, 0f), 6f, IsFallbackPbr: true,
                CastShadows: Renderer.ShadowCastingModeShadowsOnly, ReceiveShadows: 0,
                WorldCenterUnity: new NVector3(0f, 2f, 0f), WorldBoundsExtentUnity: new NVector3(1.2f, 0.1f, 1.2f))
        };

        // 1. Render zero-copy shared present frame (Shadows ON)
        var sharedFrame = await worker.ScheduleRender((renderer, token) => renderer.Render(
            draws, viewLh, projD3d, eyeLh, 64, 64, 0f, token,
            new Scene3DShaderRenderOptions(EnableShadows: true, EnableSkybox: true, EnableFog: true, UseSharedPresent: true, RequireCpuReadback: false, UnifiedMode: true),
            sceneLighting: lighting, cameraNear: 0.1f, cameraFar: 100f));

        Assert.True(sharedFrame.IsUnifiedSceneFrame);
        Assert.NotEqual(0, sharedFrame.SharedPresentHandle);
        Assert.Empty(sharedFrame.RgbaPixels);
        Assert.Empty(sharedFrame.Depth);
        Assert.True(MeshPreviewControl.IsValidSceneShaderFrame(sharedFrame));
        Assert.True(MeshPreviewControl.CanCompositeScene3DShaderFrame(sharedFrame, isCameraMoving: true, viewRh * projGl, NMatrix.Identity));

        // 2. Compare CPU-readback PBO fallback pixels with Shadows ON vs OFF (instant toggle, zero shader recompile!)
        var shadowsOn = await worker.ScheduleRender((renderer, token) => renderer.Render(
            draws, viewLh, projD3d, eyeLh, 64, 64, 0f, token,
            new Scene3DShaderRenderOptions(EnableShadows: true, EnableSkybox: true, EnableFog: true, UseSharedPresent: false, RequireCpuReadback: true, UnifiedMode: true),
            sceneLighting: lighting, cameraNear: 0.1f, cameraFar: 100f));
        var shadowsOff = await worker.ScheduleRender((renderer, token) => renderer.Render(
            draws, viewLh, projD3d, eyeLh, 64, 64, 0f, token,
            new Scene3DShaderRenderOptions(EnableShadows: false, EnableSkybox: true, EnableFog: true, UseSharedPresent: false, RequireCpuReadback: true, UnifiedMode: true),
            sceneLighting: lighting, cameraNear: 0.1f, cameraFar: 100f));

        int centerOffset = (32 * 64 + 32) * 4;
        int lumaShadowed = shadowsOn.RgbaPixels[centerOffset] + shadowsOn.RgbaPixels[centerOffset + 1] + shadowsOn.RgbaPixels[centerOffset + 2];
        int lumaUnshadowed = shadowsOff.RgbaPixels[centerOffset] + shadowsOff.RgbaPixels[centerOffset + 1] + shadowsOff.RgbaPixels[centerOffset + 2];
        _output.WriteLine($"Center luma: shadowsOn={lumaShadowed}, shadowsOff={lumaUnshadowed}");
        Assert.True(lumaUnshadowed > lumaShadowed + 40, $"Expected ShadowsOnly caster to darken center when Shadows=ON (on={lumaShadowed}, off={lumaUnshadowed}).");
    }

    [Fact]
    public async Task AngleZeroCopyFailureResilience_IgnoresResizeMismatchesAndDuplicateHandles_AndSurvivesLiveResizes()
    {
        int failures = 0;
        nint lastHandle = 0;
        int lastW = 0, lastH = 0;

        // 1. Stale-size resize frame MUST NOT increment steady-state failure counter or disable zero-copy.
        Assert.False(MeshPreviewControl.ShouldDisableAngleZeroCopyAfterFailure(
            frameWidth: 800, frameHeight: 600, shareHandle: (nint)0x1001,
            expectedWidth: 1024, expectedHeight: 768,
            ref failures, ref lastHandle, ref lastW, ref lastH));
        Assert.Equal(0, failures);

        // 2. First steady-state failure increments to 1 but does NOT permanently disable zero-copy.
        Assert.False(MeshPreviewControl.ShouldDisableAngleZeroCopyAfterFailure(
            frameWidth: 1024, frameHeight: 768, shareHandle: (nint)0x2001,
            expectedWidth: 1024, expectedHeight: 768,
            ref failures, ref lastHandle, ref lastW, ref lastH));
        Assert.Equal(1, failures);

        // 3. Duplicate retry of the SAME stale handle MUST NOT double-count.
        Assert.False(MeshPreviewControl.ShouldDisableAngleZeroCopyAfterFailure(
            frameWidth: 1024, frameHeight: 768, shareHandle: (nint)0x2001,
            expectedWidth: 1024, expectedHeight: 768,
            ref failures, ref lastHandle, ref lastW, ref lastH));
        Assert.Equal(1, failures);

        // 4. Second distinct steady-state failure increments to 2 (still resilient).
        Assert.False(MeshPreviewControl.ShouldDisableAngleZeroCopyAfterFailure(
            frameWidth: 1024, frameHeight: 768, shareHandle: (nint)0x2002,
            expectedWidth: 1024, expectedHeight: 768,
            ref failures, ref lastHandle, ref lastW, ref lastH));
        Assert.Equal(2, failures);

        // 5. Third distinct steady-state failure triggers permanent PBO fallback cleanly.
        Assert.True(MeshPreviewControl.ShouldDisableAngleZeroCopyAfterFailure(
            frameWidth: 1024, frameHeight: 768, shareHandle: (nint)0x2003,
            expectedWidth: 1024, expectedHeight: 768,
            ref failures, ref lastHandle, ref lastW, ref lastH));
        Assert.Equal(3, failures);

        // 5b. Non-blocking ANGLE busy result MUST NEVER increment failures or permanently disable zero-copy.
        int busyFailures = 0;
        nint busyLastHandle = 0;
        int busyLastW = 0, busyLastH = 0;
        for (int i = 0; i < 20; i++)
        {
            Assert.False(MeshPreviewControl.ShouldDisableAngleZeroCopyAfterFailure(
                frameWidth: 1024, frameHeight: 768, shareHandle: (nint)(0x3000 + i),
                expectedWidth: 1024, expectedHeight: 768,
                ref busyFailures, ref busyLastHandle, ref busyLastW, ref busyLastH,
                isBusy: true));
            Assert.Equal(0, busyFailures);
        }

        // 6. Live D3D11 shared-present rapid resize test: deferred slot retirement keeps handles clean across resizes.
        if (!OperatingSystem.IsWindows() || !D3D11PreviewDevice.IsSupportedOnCurrentHost())
        {
            return;
        }

        using var worker = new Scene3DShaderViewWorker(preferredAdapterLuid: null, enableSharedPresent: true);
        var (verts, indices) = CreateQuadMesh();
        await worker.EnqueueUploadAsync(r =>
        {
            r.AddMesh(1, verts, indices);
            r.SetFallbackMaterial(1, new FallbackPbrMaterialData(
                BaseColorLinear: new NVector4(0.8f, 0.8f, 0.8f, 1f),
                EmissionColorLinear: NVector4.Zero,
                UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
                IsDoubleSided: true));
        });

        var viewRh = NMatrix.CreateLookAt(new NVector3(0f, 3f, 4f), NVector3.Zero, NVector3.UnitY);
        var projGl = NMatrix.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, 0.1f, 100f);
        var (viewLh, projD3d, eyeLh) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(viewRh, projGl, new NVector3(0f, 3f, 4f));
        var draws = new[] { new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NMatrix.Identity, ViewDepth: 5f, IsFallbackPbr: true) };
        var sharedOpts = new Scene3DShaderRenderOptions(EnableShadows: false, EnableSkybox: false, EnableFog: false, UseSharedPresent: true, RequireCpuReadback: false, UnifiedMode: true);

        var frameA = await worker.ScheduleRender((r, t) => r.Render(draws, viewLh, projD3d, eyeLh, 64, 64, 0f, t, sharedOpts));
        var frameB = await worker.ScheduleRender((r, t) => r.Render(draws, viewLh, projD3d, eyeLh, 96, 72, 0.016f, t, sharedOpts));
        var frameC = await worker.ScheduleRender((r, t) => r.Render(draws, viewLh, projD3d, eyeLh, 128, 96, 0.032f, t, sharedOpts));

        Assert.NotEqual(0, frameA.SharedPresentHandle);
        Assert.NotEqual(0, frameB.SharedPresentHandle);
        Assert.NotEqual(0, frameC.SharedPresentHandle);
        Assert.NotEqual(frameA.SharedPresentHandle, frameB.SharedPresentHandle);
        Assert.NotEqual(frameB.SharedPresentHandle, frameC.SharedPresentHandle);
    }

    [Fact]
    public void OffScreenShadowCasters_RetainedAsShadowPassOnly_AndReflectionIntensityAppliedOnce()
    {
        var visibleGround = new Scene3DRenderItem
        {
            Index = 0,
            MeshIndex = 0,
            TextureIndex = -1,
            Name = "Ground",
            SourceFileName = "scene",
            GameObjectPathId = 100,
            MaterialName = "Ground",
            ShaderName = "URP/Lit",
            WorldMatrix = NMatrix.Identity,
            WorldMin = new NVector3(-2f, -0.1f, -2f),
            WorldMax = new NVector3(2f, 0.1f, 2f),
            Tint = NVector4.One,
            IsActive = true,
            CastShadows = Renderer.ShadowCastingModeOn,
            ReceiveShadows = 1
        };

        // Regular opaque wall positioned BEHIND the camera (z = +12 in RH while camera at (0,3,6) looks toward (0,0,0) = -Z)
        var behindCameraCaster = new Scene3DRenderItem
        {
            Index = 1,
            MeshIndex = 0,
            TextureIndex = -1,
            Name = "BehindWall",
            SourceFileName = "scene",
            GameObjectPathId = 102,
            MaterialName = "Wall",
            ShaderName = "URP/Lit",
            WorldMatrix = NMatrix.CreateTranslation(0f, 3f, 12f),
            WorldMin = new NVector3(-2f, 1f, 11f),
            WorldMax = new NVector3(2f, 5f, 13f),
            Tint = NVector4.One,
            IsActive = true,
            CastShadows = Renderer.ShadowCastingModeOn,
            ReceiveShadows = 1
        };

        // Behind camera but CastShadows == Off -> MUST NOT be captured
        var behindCameraNoShadow = new Scene3DRenderItem
        {
            Index = 2,
            MeshIndex = 0,
            TextureIndex = -1,
            Name = "BehindNoShadow",
            SourceFileName = "scene",
            GameObjectPathId = 104,
            MaterialName = "Wall",
            ShaderName = "URP/Lit",
            WorldMatrix = NMatrix.CreateTranslation(0f, 3f, 12f),
            WorldMin = new NVector3(-2f, 1f, 11f),
            WorldMax = new NVector3(2f, 5f, 13f),
            Tint = NVector4.One,
            IsActive = true,
            CastShadows = Renderer.ShadowCastingModeOff,
            ReceiveShadows = 1
        };

        var control = CreateScene3DControl(out _, out var vm, customItems: [visibleGround, behindCameraCaster, behindCameraNoShadow]);
        vm.EnableFrustumCulling = true;
        vm.EnableShadows = true;

        var proj = new FreeFlyCameraState().ComputeProjectionMatrix(16f / 9f);
        var eye = new NVector3(0f, 3f, 6f);
        var view = NMatrix.CreateLookAt(eye, NVector3.Zero, NVector3.UnitY);
        _ = control.TrySelectScene3DShaderFrameForComposite(view, proj, eye);

        var reqOn = control.CaptureScene3DShaderViewRequest();
        Assert.NotNull(reqOn);
        var groundCap = Assert.Single(reqOn!.Items, x => x.Item.Index == 0);
        Assert.False(groundCap.IsShadowOnlyCapture);
        var behindCap = Assert.Single(reqOn.Items, x => x.Item.Index == 1);
        Assert.True(behindCap.IsShadowOnlyCapture);
        Assert.DoesNotContain(reqOn.Items, x => x.Item.Index == 2);

        // When shadows are disabled, off-screen casters are not captured.
        vm.EnableShadows = false;
        var reqOff = control.CaptureScene3DShaderViewRequest();
        Assert.NotNull(reqOff);
        Assert.DoesNotContain(reqOff!.Items, x => x.Item.Index == 1);

        if (!OperatingSystem.IsWindows() || !D3D11PreviewDevice.IsSupportedOnCurrentHost())
        {
            return;
        }

        // Live D3D11 check: ShadowPassOnly=true casts shadow WITHOUT entering color pass,
        // and SetEnvironmentReflection(..., intensity: 1f) + env.ReflectionIntensity = 0.5f is applied once (not squared).
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
        var (verts, indices) = CreateQuadMesh();
        renderer.AddMesh(1, verts, indices);
        renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(0.85f, 0.85f, 0.85f, 1f),
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            Smoothness: 0.1f,
            IsDoubleSided: true));
        // Chrome mirror to inspect reflection intensity linearity (0.5 vs 1.0)
        renderer.SetFallbackMaterial(2, new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(1f, 1f, 1f, 1f),
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            Metallic: 1f,
            Smoothness: 0.95f,
            IsDoubleSided: true));

        // 6-face solid white cubemap with intensity=1f (MainWindow passes 1f so env.ReflectionIntensity is applied once)
        var whiteCubePixels = new byte[6 * 4];
        for (int i = 0; i < whiteCubePixels.Length; i++) whiteCubePixels[i] = 255;
        var whiteCube = new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, whiteCubePixels, 1, 1, 1, 0,
            ArraySize: 6, Dimension: ShaderPreviewTextureDimension.Cube);
        renderer.SetEnvironmentReflection(whiteCube, TextureFormat.RGBA32, intensity: 1f);

        var viewRh = NMatrix.CreateLookAt(new NVector3(0f, 6f, 0.01f), NVector3.Zero, NVector3.UnitY);
        var projGl = NMatrix.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, 0.1f, 100f);
        var (viewLh, projD3d, eyeLh) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(viewRh, projGl, new NVector3(0f, 6f, 0.01f));

        var sun = new Scene3DLightInfo("Sun", LightType.Directional, new NVector3(0f, -1f, 0f), NVector3.One, 1.8f, 0f, true,
            DirectionRH: new NVector3(0f, -1f, 0f), ShadowType: 2, ShadowStrength: 1f, IsSun: true);
        var lighting = new Scene3DEffectiveLighting(NVector3.UnitY, new NVector3(1.8f), NVector3.UnitY, NVector3.Zero, new NVector3(0.05f), true, "Test")
        {
            MainLightInfo = sun,
            UseSceneLights = true
        };

        var shadowPassOnlyFrame = renderer.Render(
            [
                new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NMatrix.CreateScale(3f, 1f, 3f), ViewDepth: 6f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 1),
                // Hovering caster with CastShadows=On(1) and ShadowPassOnly=true -> casts shadow but NOT drawn in color pass!
                new Scene3DShaderDraw(1, MaterialKey: 1, MeshKey: 1, WorldUnity: NMatrix.CreateScale(1.2f, 1f, 1.2f) * NMatrix.CreateTranslation(0f, 2f, 0f), ViewDepth: 4f, IsFallbackPbr: true, CastShadows: Renderer.ShadowCastingModeOn, ReceiveShadows: 0, ShadowPassOnly: true)
            ],
            viewLh, projD3d, eyeLh, 64, 64, 0f, CancellationToken.None,
            options: new Scene3DShaderRenderOptions(EnableShadows: true, EnableSkybox: false, EnableFog: false, UseSharedPresent: false, RequireCpuReadback: true, UnifiedMode: true),
            sceneLighting: lighting, cameraNear: 0.1f, cameraFar: 100f);

        int centerPx = (32 * 64 + 32) * 4;
        int edgePx = (32 * 64 + 4) * 4;
        Assert.True(shadowPassOnlyFrame.RgbaPixels[edgePx] > shadowPassOnlyFrame.RgbaPixels[centerPx] + 60,
            $"Expected ShadowPassOnly=true caster to darken center ({shadowPassOnlyFrame.RgbaPixels[centerPx]}) relative to lit edge ({shadowPassOnlyFrame.RgbaPixels[edgePx]}).");

        // Reflection intensity check: env.ReflectionIntensity = 0.5f vs 0.25f on chrome mirror with zero direct light.
        var noSun = new Scene3DLightInfo("Off", LightType.Directional, new NVector3(0f, -1f, 0f), NVector3.Zero, 0f, 0f, true, ShadowType: 0);
        var mirrorDraw = new[]
        {
            new Scene3DShaderDraw(0, MaterialKey: 2, MeshKey: 1, WorldUnity: NMatrix.CreateScale(3f, 1f, 3f), ViewDepth: 6f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 0)
        };
        var envHalf = new Scene3DEnvironmentInfo { HasRenderSettings = true, AmbientMode = 3, AmbientSkyColor = NVector3.Zero, AmbientIntensity = 0f, ReflectionIntensity = 0.5f };
        var lightingHalf = new Scene3DEffectiveLighting(NVector3.UnitY, NVector3.Zero, NVector3.UnitY, NVector3.Zero, NVector3.Zero, true, "ReflHalf")
        {
            MainLightInfo = noSun,
            Environment = envHalf,
            UseSceneLights = true
        };
        var frameHalf = renderer.Render(mirrorDraw, viewLh, projD3d, eyeLh, 32, 32, 0f, CancellationToken.None,
            options: new Scene3DShaderRenderOptions(EnableShadows: false, EnableSkybox: false, EnableFog: false, UnifiedMode: true),
            sceneLighting: lightingHalf);
        byte halfRefl = frameHalf.RgbaPixels[(16 * 32 + 16) * 4];
        // Linear ~0.50 -> ACES(~0.50) ~= 0.42 -> sRGB ~= 175 (if squared to 0.25 -> ACES ~= 0.21 -> sRGB ~= 126).
        _output.WriteLine($"Chrome mirror ReflectionIntensity=0.5 (single-applied): sRGB={halfRefl}");
        Assert.True(halfRefl > 155, $"Expected single-applied env.ReflectionIntensity=0.5 to render bright (>155), not squared (~126); got {halfRefl}.");
    }

    [Fact]
    public void AngleZeroCopyUnifiedPresentShader_PreservesTopBottomVerticalOrientationInGles3Fbo()
    {
        if (!OperatingSystem.IsWindows() || !D3D11PreviewDevice.IsSupportedOnCurrentHost())
        {
            return;
        }

        string? anglePath = LocateAngleLibrary();
        if (anglePath == null || !NativeLibrary.TryLoad(anglePath, out nint angleLib))
        {
            _output.WriteLine("Skipping live ANGLE orientation test: av_libglesv2.dll not found.");
            return;
        }

        var getPlatformDisplay = GetProc<EglGetPlatformDisplayExtProc>(angleLib, "EGL_GetPlatformDisplayEXT");
        var initialize = GetProc<EglInitializeProc>(angleLib, "EGL_Initialize");
        var terminate = GetProc<EglTerminateProc>(angleLib, "EGL_Terminate");
        var chooseConfig = GetProc<EglChooseConfigProc>(angleLib, "EGL_ChooseConfig");
        var createContext = GetProc<EglCreateContextProc>(angleLib, "EGL_CreateContext");
        var destroyContext = GetProc<EglDestroyContextProc>(angleLib, "EGL_DestroyContext");
        var createPbuffer = GetProc<EglCreatePbufferSurfaceProc>(angleLib, "EGL_CreatePbufferSurface");
        var destroySurface = GetProc<EglDestroySurfaceProc>(angleLib, "EGL_DestroySurface");
        var makeCurrent = GetProc<EglMakeCurrentProc>(angleLib, "EGL_MakeCurrent");

        var glGenTextures = GetProc<GlGenTexturesProc>(angleLib, "glGenTextures");
        var glDeleteTextures = GetProc<GlDeleteTexturesProc>(angleLib, "glDeleteTextures");
        var glBindTexture = GetProc<GlBindTextureProc>(angleLib, "glBindTexture");
        var glTexParameteri = GetProc<GlTexParameteriProc>(angleLib, "glTexParameteri");
        var glTexImage2D = GetProc<GlTexImage2DProc>(angleLib, "glTexImage2D");
        var glGenFramebuffers = GetProc<GlGenFramebuffersProc>(angleLib, "glGenFramebuffers");
        var glDeleteFramebuffers = GetProc<GlDeleteFramebuffersProc>(angleLib, "glDeleteFramebuffers");
        var glBindFramebuffer = GetProc<GlBindFramebufferProc>(angleLib, "glBindFramebuffer");
        var glFramebufferTexture2D = GetProc<GlFramebufferTexture2DProc>(angleLib, "glFramebufferTexture2D");
        var glCreateShader = GetProc<GlCreateShaderProc>(angleLib, "glCreateShader");
        var glShaderSource = GetProc<GlShaderSourceProc>(angleLib, "glShaderSource");
        var glCompileShader = GetProc<GlCompileShaderProc>(angleLib, "glCompileShader");
        var glGetShaderiv = GetProc<GlGetShaderivProc>(angleLib, "glGetShaderiv");
        var glDeleteShader = GetProc<GlDeleteShaderProc>(angleLib, "glDeleteShader");
        var glCreateProgram = GetProc<GlCreateProgramProc>(angleLib, "glCreateProgram");
        var glAttachShader = GetProc<GlAttachShaderProc>(angleLib, "glAttachShader");
        var glLinkProgram = GetProc<GlLinkProgramProc>(angleLib, "glLinkProgram");
        var glGetProgramiv = GetProc<GlGetProgramivProc>(angleLib, "glGetProgramiv");
        var glDeleteProgram = GetProc<GlDeleteProgramProc>(angleLib, "glDeleteProgram");
        var glUseProgram = GetProc<GlUseProgramProc>(angleLib, "glUseProgram");
        var glViewport = GetProc<GlViewportProc>(angleLib, "glViewport");
        var glDrawArrays = GetProc<GlDrawArraysProc>(angleLib, "glDrawArrays");
        var glReadPixels = GetProc<GlReadPixelsProc>(angleLib, "glReadPixels");
        var glGetError = GetProc<GlGetErrorProc>(angleLib, "glGetError");

        const int EglNone = 0x3038;
        const int EglSurfaceType = 0x3033;
        const int EglPbufferBit = 0x0001;
        const int EglRenderableType = 0x3040;
        const int EglOpenGlEs3Bit = 0x0040;
        const int EglRedSize = 0x3024;
        const int EglGreenSize = 0x3023;
        const int EglBlueSize = 0x3022;
        const int EglAlphaSize = 0x3021;
        const int EglWidth = 0x3057;
        const int EglHeight = 0x3056;
        const int EglContextClientVersion = 0x3098;
        const uint EglPlatformAngle = 0x3202;
        const int EglPlatformAngleType = 0x3203;
        const int EglPlatformAngleTypeD3D11 = 0x3208;

        const uint GlTexture2D = 0x0DE1;
        const uint GlTextureMinFilter = 0x2801;
        const uint GlTextureMagFilter = 0x2800;
        const int GlLinear = 0x2601;
        const uint GlFramebuffer = 0x8D40;
        const uint GlColorAttachment0 = 0x8CE0;
        const uint GlRgba = 0x1908;
        const uint GlUnsignedByte = 0x1401;
        const uint GlTriangles = 0x0004;
        const uint GlVertexShader = 0x8B31;
        const uint GlFragmentShader = 0x8B30;
        const uint GlCompileStatus = 0x8B81;
        const uint GlLinkStatus = 0x8B82;

        nint display = getPlatformDisplay(EglPlatformAngle, 0, [EglPlatformAngleType, EglPlatformAngleTypeD3D11, EglNone]);
        if (display == 0 || initialize(display, out _, out _) == 0)
        {
            _output.WriteLine("Skipping live ANGLE orientation test: display initialization failed.");
            return;
        }

        nint context = 0;
        nint pbuffer = 0;
        uint fbo = 0;
        uint fboTex = 0;
        uint sharedGlTex = 0;
        uint program = 0;

        try
        {
            nint[] cfgs = new nint[1];
            Assert.NotEqual(0, chooseConfig(display, [EglSurfaceType, EglPbufferBit, EglRenderableType, EglOpenGlEs3Bit, EglRedSize, 8, EglGreenSize, 8, EglBlueSize, 8, EglAlphaSize, 8, EglNone], cfgs, 1, out int numCfg));
            Assert.True(numCfg > 0);
            pbuffer = createPbuffer(display, cfgs[0], [EglWidth, 32, EglHeight, 32, EglNone]);
            context = createContext(display, cfgs[0], 0, [EglContextClientVersion, 3, EglNone]);
            Assert.NotEqual(0, makeCurrent(display, pbuffer, pbuffer, context));

            using var interop = new D3D11AngleInterop();
            Assert.True(interop.IsAvailable, interop.UnavailableReason);
            Assert.True(interop.TryQueryAdapterLuid(out long angleLuid));

            // Render a real SceneRenderer frame where sky is top (bright blue/cyan) and ground quad is bottom (bright red)
            // using a shared BGRA8 present texture!
            using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(angleLuid, enableSharedPresent: true);
            var (quadVerts, quadIndices) = CreateQuadMesh();
            renderer.AddMesh(0, quadVerts, quadIndices);
            renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(
                BaseColorLinear: new NVector4(1f, 0.02f, 0.02f, 1f),
                EmissionColorLinear: new NVector4(1f, 0f, 0f, 1f),
                UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
                IsUnlit: true,
                IsDoubleSided: true));

            // Camera at (0, 1, 5) looking level at (0, 1, 0): top of viewport sees sky backdrop (blueish), bottom sees unlit red ground at y=0!
            var eyeRh = new NVector3(0f, 1f, 5f);
            var viewRh = NMatrix.CreateLookAt(eyeRh, new NVector3(0f, 1f, 0f), NVector3.UnitY);
            var projGl = new FreeFlyCameraState().ComputeProjectionMatrix(1f);
            var (viewLh, projD3d, eyeLh) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(viewRh, projGl, eyeRh);

            var groundDraw = new[]
            {
                new Scene3DShaderDraw(0, 1, 0, NMatrix.CreateScale(20f), 5f, IsFallbackPbr: true)
            };

            var frame = renderer.Render(
                groundDraw, viewLh, projD3d, eyeLh, 32, 32, 0f, CancellationToken.None,
                new Scene3DShaderRenderOptions(EnableShadows: false, EnableSkybox: false, EnableFog: false, UseSharedPresent: true, RequireCpuReadback: true, UnifiedMode: true),
                cameraNear: 0.1f, cameraFar: 100f);
            Assert.NotEqual(0, frame.SharedPresentHandle);

            // Verify CPU readback has sky (blue > red) at row 2 (top) and red ground (red > blue) at row 29 (bottom).
            int cpuTopOff = (2 * 32 + 16) * 4;
            int cpuBotOff = (29 * 32 + 16) * 4;
            Assert.True(frame.RgbaPixels[cpuTopOff + 2] > frame.RgbaPixels[cpuTopOff], "Expected sky at top of D3D11 readback.");
            Assert.True(frame.RgbaPixels[cpuBotOff] > frame.RgbaPixels[cpuBotOff + 2] + 80, "Expected red ground at bottom of D3D11 readback.");

            // Create offscreen GLES3 FBO (matching Avalonia OpenGlControlBase framebuffer orientation: y=0 bottom, y=H-1 top).
            uint[] fbos = new uint[1];
            glGenFramebuffers(1, fbos);
            fbo = fbos[0];
            uint[] texs = new uint[2];
            glGenTextures(2, texs);
            fboTex = texs[0];
            sharedGlTex = texs[1];

            glBindTexture(GlTexture2D, fboTex);
            glTexImage2D(GlTexture2D, 0, (int)GlRgba, 32, 32, 0, GlRgba, GlUnsignedByte, 0);
            glBindFramebuffer(GlFramebuffer, fbo);
            glFramebufferTexture2D(GlFramebuffer, GlColorAttachment0, GlTexture2D, fboTex, 0);

            // Compile exact MeshPreviewControl unified present shader!
            string vsSrc = "#version 300 es\nout vec2 vUv;\nvoid main(){ vec2 p=vec2(float((gl_VertexID<<1)&2),float(gl_VertexID&2)); vUv=p; gl_Position=vec4(p*2.0-1.0,0.0,1.0); }\n";
            string fsSrc = "#version 300 es\n" + MeshPreviewControl.BuildSceneShaderFragmentPrecisionHeader(isGlesContext: true)
                + "\n" + MeshPreviewControl.SceneShaderUnifiedPresentFragmentShaderSource;
            uint vs = glCreateShader(GlVertexShader);
            uint fs = glCreateShader(GlFragmentShader);
            glShaderSource(vs, 1, [vsSrc], null);
            glCompileShader(vs);
            glGetShaderiv(vs, GlCompileStatus, out int vsOk);
            glShaderSource(fs, 1, [fsSrc], null);
            glCompileShader(fs);
            glGetShaderiv(fs, GlCompileStatus, out int fsOk);
            program = glCreateProgram();
            glAttachShader(program, vs);
            glAttachShader(program, fs);
            glLinkProgram(program);
            glGetProgramiv(program, GlLinkStatus, out int linkOk);
            glDeleteShader(vs);
            glDeleteShader(fs);
            Assert.Equal(1, vsOk);
            Assert.Equal(1, fsOk);
            Assert.Equal(1, linkOk);

            Assert.True(interop.TryWrapSharedTexture(frame.SharedPresentHandle, 32, 32, out nint eglSurface));
            glBindTexture(GlTexture2D, sharedGlTex);
            glTexParameteri(GlTexture2D, GlTextureMinFilter, GlLinear);
            glTexParameteri(GlTexture2D, GlTextureMagFilter, GlLinear);

            glUseProgram(program);
            glViewport(0, 0, 32, 32);
            Assert.True(interop.BindTexImage(eglSurface));
            glDrawArrays(GlTriangles, 0, 3);
            Assert.True(interop.ReleaseTexImage(eglSurface));
            Assert.Equal(0u, glGetError());

            // In GLES FBO, glReadPixels(y=2) is BOTTOM of image (red ground), glReadPixels(y=29) is TOP of image (sky)!
            byte[] botPx = new byte[4];
            byte[] topPx = new byte[4];
            glReadPixels(16, 2, 1, 1, GlRgba, GlUnsignedByte, botPx);
            glReadPixels(16, 29, 1, 1, GlRgba, GlUnsignedByte, topPx);
            _output.WriteLine($"ANGLE FBO top(y=29)=({topPx[0]},{topPx[1]},{topPx[2]}), bottom(y=2)=({botPx[0]},{botPx[1]},{botPx[2]})");

            Assert.True(topPx[2] > topPx[0], $"Expected sky at top of GLES FBO (y=29), got ({topPx[0]},{topPx[1]},{topPx[2]}).");
            Assert.True(botPx[0] > botPx[2] + 80, $"Expected red ground at bottom of GLES FBO (y=2), got ({botPx[0]},{botPx[1]},{botPx[2]}).");

            interop.DestroySurface(eglSurface);
        }
        finally
        {
            if (program != 0) glDeleteProgram(program);
            if (fbo != 0) glDeleteFramebuffers(1, [fbo]);
            if (fboTex != 0) glDeleteTextures(1, [fboTex]);
            if (sharedGlTex != 0) glDeleteTextures(1, [sharedGlTex]);
            _ = makeCurrent(display, 0, 0, 0);
            if (context != 0) _ = destroyContext(display, context);
            if (pbuffer != 0) _ = destroySurface(display, pbuffer);
            _ = terminate(display);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShaderToggleControlsFramesAndInspectionAssetsAcrossPipelines(bool universal)
    {
        var control = CreateScene3DControl(out _, out var vm);
        var snapshot = new Scene3DPreviewSnapshot
        {
            UniqueMeshes = [new Scene3DUniqueMesh { MeshIndex = 0 }],
            UniqueTextures = [new(0, "baseMap", false)],
            Environment = new Scene3DEnvironmentInfo { CameraVolumes = universal ? new(false, null, []) : null }
        };
        vm.LoadSnapshot(snapshot);
        SetPrivateField(control, "activeSceneSnapshot", snapshot);
        var requests = new List<(bool Meshes, bool Textures)>();
        control.Scene3DGlFallbackSyncRequested += (_, meshes, textures) => requests.Add((meshes, textures));
        var toggles = new List<bool>();
        vm.ShaderViewToggled += toggles.Add;

        Assert.True(vm.IsShaderViewEnabled);
        Assert.True(vm.CanToggleShaderView);
        Assert.Equal((true, true), control.DeferScene3DInspectionAssets(snapshot, streamMeshes: true));
        Assert.Empty(requests);
        var eye = new NVector3(0, 0, 5);
        var view = NMatrix.CreateLookAt(eye, NVector3.Zero, NVector3.UnitY);
        var projection = new FreeFlyCameraState().ComputeProjectionMatrix(1f);
        var frame = new Scene3DShaderFrame(1, 1, new byte[4], [], new HashSet<int>(), IsUnifiedSceneFrame: true);
        control.SetScene3DShaderFrame(frame, view * projection);
        Assert.Same(frame, control.TrySelectScene3DShaderFrameForComposite(view, projection, eye));
        Assert.NotNull(control.CaptureScene3DShaderViewRequest());

        vm.UseOriginalShaders = false;
        Assert.False(vm.IsShaderViewEnabled);
        Assert.Equal("Original shaders off", vm.ShaderViewStatusText);
        Assert.Null(control.TrySelectScene3DShaderFrameForComposite(view, projection, eye));
        Assert.Null(control.CaptureScene3DShaderViewRequest());
        Assert.Equal((false, false), control.DeferScene3DInspectionAssets(snapshot, streamMeshes: true));
        control.RequestDeferredGlFallbackSyncIfNeeded();
        Assert.Equal((true, true), Assert.Single(requests));
        control.NotifyDeferredGlFallbackSyncCompleted(snapshot, syncedMeshes: true, syncedTextures: true, completedSuccessfully: true);
        control.SetScene3DShaderFrame(null);

        vm.LoadSnapshot(snapshot);
        Assert.False(vm.IsShaderViewEnabled);
        Assert.True(vm.CanToggleShaderView);
        vm.UseOriginalShaders = true;
        Assert.Equal(new[] { false, true }, toggles);
        Assert.Null(control.TrySelectScene3DShaderFrameForComposite(view, projection, eye));
        Assert.NotNull(control.CaptureScene3DShaderViewRequest());
        var nextFrame = frame with { RgbaPixels = [24, 48, 96, 255] };
        control.SetScene3DShaderFrame(nextFrame, view * projection);
        Assert.Same(nextFrame, control.TrySelectScene3DShaderFrameForComposite(view, projection, eye));
        Assert.Equal((true, true), control.DeferScene3DInspectionAssets(snapshot, streamMeshes: true));
        requests.Clear();
        control.SetScene3DDisplayMode(Scene3DDisplayMode.AlbedoOnly);
        Assert.Equal((true, true), Assert.Single(requests));
        Assert.Equal((false, false), control.DeferScene3DInspectionAssets(snapshot, streamMeshes: true));
    }

    [Fact]
    public void UrpScene_UnavailableOriginalShadersRequireExplicitInspectionChoice()
    {
        var snapshot = new Scene3DPreviewSnapshot
        {
            Environment = new Scene3DEnvironmentInfo { CameraVolumes = new(false, null, []) }
        };
        var unavailable = new Scene3DPreviewViewModel(static () => false);
        unavailable.ShaderViewSceneResetRequested += () => unavailable.ShaderViewStatusText = string.Empty;
        unavailable.LoadSnapshot(snapshot);
        Assert.False(unavailable.IsShaderViewEnabled);
        Assert.True(unavailable.UseOriginalShaders);
        Assert.True(unavailable.CanToggleShaderView);
        Assert.Contains("no compatible GPU backend", unavailable.ShaderViewStatusText);
        unavailable.UseOriginalShaders = false;
        Assert.False(unavailable.UseOriginalShaders);
        Assert.False(unavailable.CanToggleShaderView);
        Assert.Equal("Original shaders off", unavailable.ShaderViewStatusText);
        unavailable.LoadSnapshot(snapshot);
        Assert.False(unavailable.UseOriginalShaders);
    }

    [Fact]
    public void BehindCameraShadowCasters_SortStrictlyAfterVisibleOnScreenItems()
    {
        var visibleFront = new Scene3DRenderItem
        {
            Index = 0,
            MeshIndex = 0,
            Name = "FrontHero",
            SourceFileName = "scene0.assets",
            GameObjectPathId = 2000,
            IsActive = true,
            WorldMatrix = NMatrix.CreateTranslation(0f, 0f, -5f),
            WorldMin = new NVector3(-1f, -1f, -6f),
            WorldMax = new NVector3(1f, 1f, -4f),
            CastShadows = Renderer.ShadowCastingModeOn
        };

        var behindCameraCaster = new Scene3DRenderItem
        {
            Index = 1,
            MeshIndex = 0,
            Name = "BehindPillar",
            SourceFileName = "scene0.assets",
            GameObjectPathId = 2001,
            IsActive = true,
            WorldMatrix = NMatrix.CreateTranslation(0f, 0f, 12f),
            WorldMin = new NVector3(-1f, -1f, 11f),
            WorldMax = new NVector3(1f, 1f, 13f),
            CastShadows = Renderer.ShadowCastingModeOn
        };

        var behindShadowsOnly = new Scene3DRenderItem
        {
            Index = 2,
            MeshIndex = 0,
            Name = "BehindShadowsOnly",
            SourceFileName = "scene0.assets",
            GameObjectPathId = 2002,
            IsActive = true,
            WorldMatrix = NMatrix.CreateTranslation(0f, 0f, 10f),
            WorldMin = new NVector3(-1f, -1f, 9f),
            WorldMax = new NVector3(1f, 1f, 11f),
            CastShadows = Renderer.ShadowCastingModeShadowsOnly
        };

        var control = CreateScene3DControl(out _, out _, customItems: [behindCameraCaster, behindShadowsOnly, visibleFront]);
        var proj = new FreeFlyCameraState().ComputeProjectionMatrix(16f / 9f);
        var eye = new NVector3(0f, 0f, 5f);
        var view = NMatrix.CreateLookAt(eye, new NVector3(0f, 0f, -5f), NVector3.UnitY);
        _ = control.TrySelectScene3DShaderFrameForComposite(view, proj, eye);

        var req = control.CaptureScene3DShaderViewRequest();
        Assert.NotNull(req);
        Assert.Equal(3, req!.Items.Count);

        var sorted = new List<Scene3DShaderViewItem>(req.Items);
        sorted.Sort(static (a, b) => a.ViewDepth.CompareTo(b.ViewDepth));

        // On-screen visible item MUST sort strictly first with positive small ViewDepth.
        Assert.Equal(0, sorted[0].Item.Index);
        Assert.False(sorted[0].IsShadowOnlyCapture);
        Assert.True(sorted[0].ViewDepth > 0f && sorted[0].ViewDepth < 100f);

        // Both behind-camera shadow casters MUST have far positive depth >= 1_000_000 and sort AFTER visible items.
        Assert.True(sorted[1].ViewDepth >= 1_000_000f);
        Assert.True(sorted[2].ViewDepth >= 1_000_000f);
        Assert.Contains(sorted, static x => x.Item.Index == 1 && x.IsShadowOnlyCapture && x.ViewDepth >= 1_000_000f);
        Assert.Contains(sorted, static x => x.Item.Index == 2 && x.ViewDepth >= 1_000_000f);
    }

    [Fact]
    public void PrepWavePriority_FastMeshSkip_StreamingThrottle_AndStatusBarFormat_WorkCleanly()
    {
        // Missing meshes load; FastUploaded meshes are NOT re-read from disk unless a ready real shader needs extra attributes.
        Assert.True(MainWindow.ShouldUpgradeMeshInPrepWave(MainWindow.Scene3DShaderMeshTier.None, itemHasReadyMaterialRequiringFullMesh: false));
        Assert.False(MainWindow.ShouldUpgradeMeshInPrepWave(MainWindow.Scene3DShaderMeshTier.FastUploaded, itemHasReadyMaterialRequiringFullMesh: false));
        Assert.True(MainWindow.ShouldUpgradeMeshInPrepWave(MainWindow.Scene3DShaderMeshTier.FastUploaded, itemHasReadyMaterialRequiringFullMesh: true));
        Assert.False(MainWindow.ShouldUpgradeMeshInPrepWave(MainWindow.Scene3DShaderMeshTier.FullReady, itemHasReadyMaterialRequiringFullMesh: true));
        Assert.False(MainWindow.ShouldUpgradeMeshInPrepWave(MainWindow.Scene3DShaderMeshTier.Unsupported, itemHasReadyMaterialRequiringFullMesh: true));

        // Background shader prep scales to half-cores [2..8] while streaming and up to 8 once streaming finishes.
        Assert.Equal(8, MainWindow.ResolveScene3DShaderPrepConcurrency(isAssetStreamingActive: true, processorCount: 16));
        Assert.Equal(4, MainWindow.ResolveScene3DShaderPrepConcurrency(isAssetStreamingActive: true, processorCount: 8));
        Assert.Equal(2, MainWindow.ResolveScene3DShaderPrepConcurrency(isAssetStreamingActive: true, processorCount: 2));
        Assert.Equal(8, MainWindow.ResolveScene3DShaderPrepConcurrency(isAssetStreamingActive: false, processorCount: 16));
        Assert.Equal(2, MainWindow.ResolveScene3DShaderPrepConcurrency(isAssetStreamingActive: false, processorCount: 2));

        // Status bar reports visible real draw count alongside unique ready materials and fallback count consistently.
        string status = MainWindow.FormatScene3DShaderStatusText(
            realReadyMaterialCount: 180,
            fallbackMaterialCount: 40,
            loadingMore: false,
            shadowsEnabled: true,
            hasSkybox: true,
            skyboxEnabled: true,
            realReadyUniqueMaterialCount: 12);
        Assert.Equal("180 real shaders (12 mats) · 40 fallback PBR · Shadows · Skybox", status);

        string singular = MainWindow.FormatScene3DShaderStatusText(
            realReadyMaterialCount: 1,
            fallbackMaterialCount: 0,
            loadingMore: true,
            shadowsEnabled: false,
            hasSkybox: false,
            skyboxEnabled: false,
            realReadyUniqueMaterialCount: 1);
        Assert.Equal("1 real shader (1 mat) · loading...", singular);
    }

    [Theory]
    [InlineData("Standard", true, 0.03310477f)]
    [InlineData("", false, 0.2f)]
    [InlineData("Custom/Standard", false, 0.2f)]
    [InlineData("Universal Render Pipeline/Lit", false, 0.2f)]
    [InlineData("HDRP/Lit", false, 0.2f)]
    public void FallbackPbrMaterialData_ConvertsMetallicOnlyForBuiltInStandard(string shaderName, bool standard, float expected)
    {
        var item = new Scene3DRenderItem { ShaderName = shaderName, Metallic = 0.2f };
        var data = MainWindow.BuildFallbackPbrMaterialDataForTest(item);

        Assert.Equal(standard, data.IsUnityStandard);
        Assert.Equal(expected, data.ResolveMetallic(builtIn: true), 6);
        Assert.Equal(0.2f, data.ResolveMetallic(builtIn: false));
    }

    [Fact]
    public void FallbackPbrMaterialData_DisablesVertexColorForStandardPbr_AndEnablesAutoAlphaClipOnlyForCutoutOrFoliage()
    {
        var texMeta = new Dictionary<int, MainWindow.Scene3DFallbackTextureMetadata>
        {
            [3] = new(Width: 128, Height: 128, PreserveAlpha: false, HasTransparentPixels: true, HasSrgbGpu: true, HasLinearGpu: false, Version: 1),
            [4] = new(Width: 128, Height: 128, PreserveAlpha: true, HasTransparentPixels: true, HasSrgbGpu: true, HasLinearGpu: false, Version: 1)
        };

        // 1. Standard opaque URP wall with smoothness stored in diffuse alpha: UseVertexColor=false, AutoAlphaClip=false.
        var opaqueWall = new Scene3DRenderItem
        {
            Index = 0,
            TextureIndex = 3,
            Name = "CastleWall",
            MaterialName = "StoneWall_Mat",
            ShaderName = "Universal Render Pipeline/Lit",
            AlphaMode = 0,
            PreserveAlpha = false,
            IsDoubleSided = false,
            IsVertexColorMaterial = false
        };
        var wallData = MainWindow.BuildFallbackPbrMaterialDataForTest(opaqueWall, textureMeta: texMeta);
        Assert.False(wallData.UseVertexColor);
        Assert.False(wallData.AutoAlphaClip);
        Assert.Equal(2000, wallData.RenderQueue);
        Assert.Equal(3, wallData.BaseMapTextureIndex);
        Assert.Null(wallData.BaseMap);

        // 2. Foliage leaves with transparent alpha pixels: UseVertexColor=false, AutoAlphaClip=true, RenderQueue=2450.
        var foliage = new Scene3DRenderItem
        {
            Index = 1,
            TextureIndex = 3,
            Name = "Oak_Tree_Leaves",
            MaterialName = "Leaves_Mat",
            ShaderName = "Universal Render Pipeline/Lit",
            AlphaMode = 0,
            PreserveAlpha = false,
            IsDoubleSided = false,
            IsVertexColorMaterial = false
        };
        var foliageData = MainWindow.BuildFallbackPbrMaterialDataForTest(foliage, textureMeta: texMeta);
        Assert.False(foliageData.UseVertexColor);
        Assert.True(foliageData.AutoAlphaClip);
        Assert.Equal(2450, foliageData.RenderQueue);

        // 3. Explicit vertex-color / cutout material enables both flags cleanly.
        var vertexColorCutout = new Scene3DRenderItem
        {
            Index = 2,
            TextureIndex = 4,
            Name = "TerrainBlend",
            MaterialName = "VertexBlend_Mat",
            ShaderName = "Custom/VertexColorBlend",
            AlphaMode = 1,
            IsVertexColorMaterial = true
        };
        var vcData = MainWindow.BuildFallbackPbrMaterialDataForTest(vertexColorCutout, textureMeta: texMeta);
        Assert.True(vcData.UseVertexColor);
        Assert.True(vcData.AutoAlphaClip);
        Assert.Equal(2450, vcData.RenderQueue);
    }

    [Fact]
    public void ReflectionProbeConversion_ForwardsRotationAndSelectsRotatedProbeBounds()
    {
        var dummyCube = SoftUniformDefaults.CreateReflectionProbe(new NVector3(0.3f, 0.4f, 0.5f), srgb: true);
        var rotY90 = System.Numerics.Quaternion.CreateFromAxisAngle(NVector3.UnitY, MathF.PI * 0.5f);

        var rotatedProbe = new Scene3DReflectionProbeInfo(
            Name: "CorridorProbe",
            WorldPositionRH: NVector3.Zero,
            BoxSize: new NVector3(20f, 4f, 4f), // Long along local X, narrow along local Z
            BoxOffsetRH: NVector3.Zero,
            Intensity: 1f,
            BlendDistance: 0.5f,
            BoxProjection: true,
            Importance: 2,
            IsHdr: true,
            Mode: 0,
            IsEnabled: true,
            BakedTexture: Scene3DAssetRef.Empty,
            CustomBakedTexture: Scene3DAssetRef.Empty)
        {
            WorldToProbeRotationUnity = rotY90
        };

        var gpuEntry = MainWindow.ConvertReflectionProbeToGpuEntry(rotatedProbe, dummyCube, TextureFormat.BC6H, out var bounds);
        Assert.Equal(rotY90.X, gpuEntry.WorldToProbeRotationUnity.X, 4);
        Assert.Equal(rotY90.Y, gpuEntry.WorldToProbeRotationUnity.Y, 4);
        Assert.Equal(rotY90.Z, gpuEntry.WorldToProbeRotationUnity.Z, 4);
        Assert.Equal(rotY90.W, gpuEntry.WorldToProbeRotationUnity.W, 4);

        // Point at (0, 0, 8) is outside unrotated X=[-10,10], Z=[-2,2], but INSIDE after 90-degree Y rotation into probe space!
        var probeList = new[] { bounds };
        Assert.Equal(-1, MainWindow.SelectReflectionProbeIndex(new NVector3(0f, 0f, 8f), probeList, useProbeRotation: false));
        Assert.Equal(0, MainWindow.SelectReflectionProbeIndex(new NVector3(0f, 0f, 8f), probeList, useProbeRotation: true));
    }

    [Fact]
    public void UnifiedStreaming_DefersRedundantOpenGlUploadsAndTriggersFallbackSyncWhenSwitchingMode()
    {
        var control = CreateScene3DControl(out var snapshot, out var vm);
        Assert.True(control.ShouldDeferOpenGlStreamingUploads());

        int syncCalls = 0;
        bool requestedMeshes = false;
        bool requestedTextures = false;
        control.Scene3DGlFallbackSyncRequested += (_, needMeshes, needTextures) =>
        {
            syncCalls++;
            requestedMeshes |= needMeshes;
            requestedTextures |= needTextures;
        };

        var payload = new Scene3DMeshGeometryPayload
        {
            InterleavedPosNormUv =
            [
                0f, 0f, 0f,  0f, 1f, 0f,  0f, 0f,
                1f, 0f, 0f,  0f, 1f, 0f,  1f, 0f,
                0f, 0f, 1f,  0f, 1f, 0f,  0f, 1f
            ],
            Indices = [0, 1, 2],
            OccluderMesh = new Scene3DOccluderMesh([0f, 0f, 0f, 1f, 0f, 0f, 0f, 0f, 1f], [0, 1, 2])
        };

        control.ApplyScene3DMeshBatch(snapshot, [(0, payload)]);
        control.ApplyScene3DTextureBatch(snapshot, [(0, new byte[4 * 4 * 4], 4, 4, false)]);

        // OpenGL upload queues stayed empty while unified shader view is active, and occluder mesh was still populated.
        var pendingMeshes = (System.Collections.ICollection)typeof(MeshPreviewControl)
            .GetField("pendingScene3DMeshUploads", PrivateInstance)!.GetValue(control)!;
        var pendingTextures = (System.Collections.ICollection)typeof(MeshPreviewControl)
            .GetField("pendingScene3DTextureUploads", PrivateInstance)!.GetValue(control)!;
        var occluders = (Scene3DOccluderMesh?[]?)typeof(MeshPreviewControl)
            .GetField("sceneOccluderMeshes", PrivateInstance)!.GetValue(control);

        Assert.Empty(pendingMeshes);
        Assert.Empty(pendingTextures);
        Assert.NotNull(occluders);
        Assert.NotNull(occluders![0]);
        Assert.Equal(0, syncCalls);

        // Switching to Wireframe disables unified deferral and requests on-demand GL sync for meshes & textures.
        control.SetScene3DDisplayMode(Scene3DDisplayMode.Wireframe);
        Assert.False(control.ShouldDeferOpenGlStreamingUploads());
        Assert.Equal(1, syncCalls);
        Assert.True(requestedMeshes);
        Assert.True(requestedTextures);
    }

    [Fact]
    public void FoliageAndCutoutTokenMatching_NeverFalseMatchesUrbanStreetOrSubstrings()
    {
        var texMeta = new Dictionary<int, MainWindow.Scene3DFallbackTextureMetadata>
        {
            [5] = new(Width: 128, Height: 128, PreserveAlpha: false, HasTransparentPixels: true, HasSrgbGpu: true, HasLinearGpu: false, Version: 1)
        };

        // Opaque urban/non-foliage materials whose names contain substrings like "tree" ("Street"), "vine" ("divine"),
        // "fern" ("inferno"), "grate" ("integrate"), or "wire" ("wireless") MUST remain Opaque with AutoAlphaClip=false.
        string[] opaqueNames =
        [
            "StreetRoad", "StreetBuilding", "MainStreet", "StreetSign",
            "divine_light", "inferno_fx", "integrate_mat", "wireless_tower"
        ];
        foreach (string name in opaqueNames)
        {
            Assert.Equal(MaterialPbrAlphaMode.Opaque, Scene3DSceneBuilder.InferSceneAlphaMode(new MaterialPbrSurface(), name, "Universal Render Pipeline/Lit"));
            var item = new Scene3DRenderItem
            {
                Index = 0,
                TextureIndex = 5,
                Name = name,
                MaterialName = name,
                ShaderName = "Universal Render Pipeline/Lit",
                AlphaMode = 0,
                PreserveAlpha = false,
                IsDoubleSided = false
            };
            var fb = MainWindow.BuildFallbackPbrMaterialDataForTest(item, textureMeta: texMeta);
            Assert.False(fb.AutoAlphaClip, $"Opaque material '{name}' must not false-trigger AutoAlphaClip.");
            Assert.Equal(2000, fb.RenderQueue);
        }

        // Real foliage and cutout tokens MUST match cleanly.
        string[] cutoutNames =
        [
            "TreeLeaf", "oak_tree", "pineTree", "Foliage", "Bush",
            "Universal Render Pipeline/Nature/SpeedTree8", "Custom/AlphaTest_Card", "Alpha_Clip_Mat", "ChainLink_Fence"
        ];
        foreach (string name in cutoutNames)
        {
            Assert.Equal(MaterialPbrAlphaMode.Mask, Scene3DSceneBuilder.InferSceneAlphaMode(new MaterialPbrSurface(), name, "Universal Render Pipeline/Lit"));
            var item = new Scene3DRenderItem
            {
                Index = 1,
                TextureIndex = 5,
                Name = name,
                MaterialName = name,
                ShaderName = "Universal Render Pipeline/Lit",
                AlphaMode = 0,
                PreserveAlpha = false,
                IsDoubleSided = false
            };
            var fb = MainWindow.BuildFallbackPbrMaterialDataForTest(item, textureMeta: texMeta);
            Assert.True(fb.AutoAlphaClip, $"Foliage/cutout material '{name}' must enable AutoAlphaClip when base texture has alpha.");
            Assert.Equal(2450, fb.RenderQueue);
        }
    }

    [Fact]
    public void DeferredGlFallbackSync_ResetsCleanlyAcrossMidStreamModeTogglesAndCancellations()
    {
        var control = CreateScene3DControl(out var snapshot, out _);
        var dispatches = new List<(bool NeedMeshes, bool NeedTextures)>();
        control.Scene3DGlFallbackSyncRequested += (_, needMeshes, needTextures) =>
            dispatches.Add((needMeshes, needTextures));

        var payload = new Scene3DMeshGeometryPayload
        {
            InterleavedPosNormUv =
            [
                0f, 0f, 0f,  0f, 1f, 0f,  0f, 0f,
                1f, 0f, 0f,  0f, 1f, 0f,  1f, 0f,
                0f, 0f, 1f,  0f, 1f, 0f,  0f, 1f
            ],
            Indices = [0, 1, 2],
            OccluderMesh = new Scene3DOccluderMesh([0f, 0f, 0f, 1f, 0f, 0f, 0f, 0f, 1f], [0, 1, 2])
        };

        // 1. Stage 1 mesh batch deferred while in LitPbr -> switch to Wireframe dispatches mesh-only sync.
        control.ApplyScene3DMeshBatch(snapshot, [(0, payload)]);
        control.SetScene3DDisplayMode(Scene3DDisplayMode.Wireframe);
        Assert.Single(dispatches);
        Assert.Equal((true, false), dispatches[0]);

        // 2. Switch back to LitPbr while mesh sync is still in-flight; another mesh batch + Stage 2 texture batch arrive.
        control.SetScene3DDisplayMode(Scene3DDisplayMode.LitPbr);
        control.ApplyScene3DMeshBatch(snapshot, [(0, payload)]);
        control.ApplyScene3DTextureBatch(snapshot, [(0, new byte[4 * 4 * 4], 4, 4, false)]);

        // Completing the first mesh sync while back in LitPbr re-arms meshes because a batch arrived mid-sync.
        control.NotifyDeferredGlFallbackSyncCompleted(snapshot, syncedMeshes: true, syncedTextures: false, completedSuccessfully: true);

        // 3. Switching to AlbedoOnly dispatches BOTH newly deferred meshes and textures (zero lockout!).
        control.SetScene3DDisplayMode(Scene3DDisplayMode.AlbedoOnly);
        Assert.Equal(2, dispatches.Count);
        Assert.Equal((true, true), dispatches[1]);

        // 4. If texture sync cancels (completedSuccessfully: false), textures stay re-armed for retry!
        control.NotifyDeferredGlFallbackSyncCompleted(snapshot, syncedMeshes: true, syncedTextures: true, completedSuccessfully: false);
        control.RequestDeferredGlFallbackSyncIfNeeded();
        Assert.Equal(3, dispatches.Count);
        Assert.Equal((true, true), dispatches[2]);
    }

    [Fact]
    public async Task EnsureStreamCacheBoundToSnapshot_IsThreadSafeAndPublishesCompleteTextureClassification()
    {
        var items = new List<Scene3DRenderItem>(200);
        for (int i = 0; i < 200; i++)
        {
            items.Add(new Scene3DRenderItem
            {
                Index = i,
                MeshIndex = 0,
                TextureIndex = i,
                NormalTextureIndex = 1000 + i,
                MaskTextureIndex = 2000 + i,
                EmissionTextureIndex = 3000 + i
            });
        }
        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "ConcurrentStreamBindTest",
            Items = items
        };

        var window = (MainWindow)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MainWindow));
        typeof(MainWindow).GetField("_scene3DStreamCacheLock", PrivateInstance)!.SetValue(window, new object());
        typeof(MainWindow).GetField("_scene3DShaderPendingFastMeshes", PrivateInstance)!.SetValue(
            window,
            new Dictionary<int, Scene3DMeshGeometryPayload>());

        using var startGate = new ManualResetEventSlim(false);
        var observed = new MainWindow.Scene3DStreamTextureUsageMap[16];
        var tasks = new Task[16];
        for (int t = 0; t < tasks.Length; t++)
        {
            int idx = t;
            tasks[t] = Task.Run(() =>
            {
                startGate.Wait();
                observed[idx] = window.EnsureStreamCacheBoundToSnapshot(snapshot);
            });
        }
        startGate.Set();
        await Task.WhenAll(tasks);

        // Every concurrent thread MUST receive the exact same completely populated usage map.
        var canonical = observed[0];
        Assert.NotNull(canonical);
        Assert.Equal(200, canonical.BaseMapIndices.Count);
        Assert.Equal(400, canonical.SrgbIndices.Count);
        Assert.Equal(400, canonical.LinearIndices.Count);
        for (int t = 0; t < observed.Length; t++)
        {
            Assert.Same(canonical, observed[t]);
            Assert.Contains(1199, observed[t].LinearIndices);
            Assert.Contains(2199, observed[t].LinearIndices);
            Assert.Contains(199, observed[t].BaseMapIndices);
            Assert.Contains(3199, observed[t].SrgbIndices);
        }
    }

    [Fact]
    public void StreamingSceneWithZeroInlineMeshes_EntersUnifiedRenderPassAndInitializesCameraImmediately()
    {
        var uniqueMeshes = new List<Scene3DUniqueMesh>
        {
            new()
            {
                MeshIndex = 0,
                MeshSourceFileName = "bundle_a.assets",
                MeshPathId = 101,
                LocalMin = new NVector3(-1f, -1f, -1f),
                LocalMax = new NVector3(1f, 1f, 1f)
            }
        };
        var items = new List<Scene3DRenderItem>
        {
            new()
            {
                Index = 0,
                MeshIndex = 0,
                Name = "HospitalWall",
                SourceFileName = "scene_hospital.assets",
                GameObjectPathId = 500,
                IsActive = true,
                WorldMatrix = NMatrix.Identity,
                WorldMin = new NVector3(-1f, -1f, -1f),
                WorldMax = new NVector3(1f, 1f, 1f)
            }
        };
        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "map_001_hospital",
            BoundsMin = new NVector3(-20f, -5f, -20f),
            BoundsMax = new NVector3(20f, 15f, 20f),
            UniqueMeshes = uniqueMeshes,
            Items = items
        };

        var vm = new Scene3DPreviewViewModel(isShaderViewAvailable: static () => true);
        vm.LoadSnapshot(snapshot);

        var control = new MeshPreviewControl();
        control.Arrange(new Rect(0, 0, 1280, 720));

        int liveWakeups = 0;
        control.SceneShaderLiveUpdateRequested += () => liveWakeups++;

        control.LoadFullScene3DStreaming(snapshot, vm);

        Assert.True(control.IsScene3DStreamingLoadActive);
        Assert.True(control.ShouldDeferOpenGlStreamingUploads());
        Assert.Null(typeof(MeshPreviewControl).GetField("sceneUniqueGpuMeshes", PrivateInstance)!.GetValue(control));
        Assert.False((bool)typeof(MeshPreviewControl).GetField("hasPendingScene3DUpload", PrivateInstance)!.GetValue(control)!);
        Assert.False((bool)typeof(MeshPreviewControl).GetField("hasPendingScene3DMeshBatches", PrivateInstance)!.GetValue(control)!);

        // Even with 0 inline/collider meshes and deferred GL uploads, OnOpenGlRender MUST enter the Scene 3D pass
        // so unified D3D11 frames present progressively instead of clearing to a solid blue-gray background.
        Assert.True(control.ShouldRenderUnifiedScene3DPass());
        Assert.True(liveWakeups >= 1);

        // Camera snapshot MUST be initialized immediately on LoadFullScene3DStreaming so the D3D11 worker starts
        // before the first streamed mesh batch arrives.
        var initialRequest = control.CaptureScene3DShaderViewRequest();
        Assert.NotNull(initialRequest);
        Assert.Single(initialRequest!.Items);

        // Streaming a mesh batch while GL uploads are deferred keeps ShouldRenderUnifiedScene3DPass() true.
        var payload = new Scene3DMeshGeometryPayload
        {
            InterleavedPosNormUv =
            [
                0f, 0f, 0f,  0f, 1f, 0f,  0f, 0f,
                1f, 0f, 0f,  0f, 1f, 0f,  1f, 0f,
                0f, 0f, 1f,  0f, 1f, 0f,  0f, 1f
            ],
            Indices = [0, 1, 2],
            OccluderMesh = new Scene3DOccluderMesh([0f, 0f, 0f, 1f, 0f, 0f, 0f, 0f, 1f], [0, 1, 2])
        };
        control.ApplyScene3DMeshBatch(snapshot, [(0, payload)]);
        Assert.True(control.ShouldRenderUnifiedScene3DPass());

        // Presenting a unified frame marks HasPendingScene3DShaderFrame and clears cleanly on ClearScene3DMode.
        var frame = new Scene3DShaderFrame(
            Width: 64,
            Height: 64,
            RgbaPixels: new byte[64 * 64 * 4],
            Depth: Array.Empty<float>(),
            RenderedItemIndices: new HashSet<int> { 0 },
            IsUnifiedSceneFrame: true);
        control.SetScene3DShaderFrame(frame);
        Assert.True(control.HasPendingScene3DShaderFrame);
        Assert.True(control.ShouldRenderUnifiedScene3DPass());

        control.ClearScene3DMode();
        Assert.False(control.IsScene3DStreamingLoadActive);
        Assert.False(control.HasPendingScene3DShaderFrame);
        Assert.False(control.ShouldRenderUnifiedScene3DPass());
    }

    [Fact]
    public void StreamingMeshPrep_DefersDuplicateDiskReadsWhileStreamingAndRampsBatchSizes()
    {
        // While Stage 1 mesh streaming is actively feeding fast meshes, prep waves must not re-open bundles for None meshes.
        Assert.False(MainWindow.ShouldUpgradeMeshInPrepWave(
            MainWindow.Scene3DShaderMeshTier.None,
            itemHasReadyMaterialRequiringFullMesh: false,
            isMeshStreamingActive: true));
        Assert.True(MainWindow.ShouldUpgradeMeshInPrepWave(
            MainWindow.Scene3DShaderMeshTier.FastUploaded,
            itemHasReadyMaterialRequiringFullMesh: true,
            isMeshStreamingActive: true));
        Assert.True(MainWindow.ShouldUpgradeMeshInPrepWave(
            MainWindow.Scene3DShaderMeshTier.None,
            itemHasReadyMaterialRequiringFullMesh: false,
            isMeshStreamingActive: false));

        // Adaptive batch sizes flush early meshes rapidly (4 -> 8 -> 24) so progressive loading is immediately visible.
        Assert.Equal(Scene3DStreamingSceneAssembler.InitialMeshStreamBatchSize, Scene3DStreamingSceneAssembler.ResolveAdaptiveMeshStreamBatchSize(0));
        Assert.Equal(Scene3DStreamingSceneAssembler.InitialMeshStreamBatchSize, Scene3DStreamingSceneAssembler.ResolveAdaptiveMeshStreamBatchSize(12));
        Assert.Equal(Scene3DStreamingSceneAssembler.RampMeshStreamBatchSize, Scene3DStreamingSceneAssembler.ResolveAdaptiveMeshStreamBatchSize(16));
        Assert.Equal(Scene3DStreamingSceneAssembler.RampMeshStreamBatchSize, Scene3DStreamingSceneAssembler.ResolveAdaptiveMeshStreamBatchSize(40));
        Assert.Equal(Scene3DStreamingSceneAssembler.DefaultMeshStreamBatchSize, Scene3DStreamingSceneAssembler.ResolveAdaptiveMeshStreamBatchSize(48));
    }

    [Fact]
    public void StreamedMeshBatches_WhenShaderViewDisabled_DoNotStageBytesOrLeakBackpressure()
    {
        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "map_000_kyoten",
            UniqueMeshes =
            [
                new Scene3DUniqueMesh { MeshIndex = 0, MeshPathId = 1, MeshSourceFileName = "a.assets" }
            ],
            Items =
            [
                new Scene3DRenderItem { Index = 0, MeshIndex = 0, TextureIndex = 0, Name = "Floor", IsActive = true }
            ]
        };

        var window = (MainWindow)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MainWindow));
        typeof(MainWindow).GetField("_scene3DStreamCacheLock", PrivateInstance)!.SetValue(window, new object());
        var pendingFastMeshes = new Dictionary<int, Scene3DMeshGeometryPayload>();
        typeof(MainWindow).GetField("_scene3DShaderPendingFastMeshes", PrivateInstance)!.SetValue(window, pendingFastMeshes);
        typeof(MainWindow).GetField("_scene3DShaderEnabledFlag", PrivateInstance)!.SetValue(window, false);

        var largePayload = new Scene3DMeshGeometryPayload
        {
            InterleavedPosNormUv = new float[8 * 1024 * 8],
            Indices = [0, 1, 2],
            OccluderMesh = new Scene3DOccluderMesh([0f, 0f, 0f, 1f, 0f, 0f, 0f, 0f, 1f], [0, 1, 2])
        };

        for (int i = 0; i < 120; i++)
        {
            window.OnScene3DShaderStreamedMeshBatch(snapshot, [(i, largePayload)]);
        }

        Assert.Empty(pendingFastMeshes);
        Assert.Equal(0L, (long)typeof(MainWindow).GetField("_scene3DShaderPendingFastMeshBytes", PrivateInstance)!.GetValue(window)!);
        Assert.Equal(snapshot.Items, MainWindow.BuildSceneShaderPreparationOrder(snapshot, []));
    }

    private static (ShaderPreviewRenderer.Vertex[] Vertices, uint[] Indices) CreateQuadMesh()
    {
        var verts = new[]
        {
            new ShaderPreviewRenderer.Vertex(new NVector4(-1f, 0f, -1f, 1f), new NVector4(0f, 1f, 0f, 0f), new NVector4(1f, 0f, 0f, 1f), NVector4.One, new NVector4(0f, 0f, 0f, 0f)),
            new ShaderPreviewRenderer.Vertex(new NVector4(1f, 0f, -1f, 1f), new NVector4(0f, 1f, 0f, 0f), new NVector4(1f, 0f, 0f, 1f), NVector4.One, new NVector4(1f, 0f, 0f, 0f)),
            new ShaderPreviewRenderer.Vertex(new NVector4(1f, 0f, 1f, 1f), new NVector4(0f, 1f, 0f, 0f), new NVector4(1f, 0f, 0f, 1f), NVector4.One, new NVector4(1f, 1f, 0f, 0f)),
            new ShaderPreviewRenderer.Vertex(new NVector4(-1f, 0f, 1f, 1f), new NVector4(0f, 1f, 0f, 0f), new NVector4(1f, 0f, 0f, 1f), NVector4.One, new NVector4(0f, 1f, 0f, 0f))
        };
        uint[] indices = [0, 1, 2, 0, 2, 3];
        return (verts, indices);
    }

    private static MeshPreviewControl CreateScene3DControl(
        out Scene3DPreviewSnapshot snapshot,
        out Scene3DPreviewViewModel vm,
        IReadOnlyList<Scene3DRenderItem>? customItems = null,
        Scene3DEnvironmentInfo? environment = null)
    {
        var uniqueMeshes = new List<Scene3DUniqueMesh>
        {
            new()
            {
                MeshIndex = 0,
                LocalMin = new NVector3(-0.5f, -0.5f, -0.5f),
                LocalMax = new NVector3(0.5f, 0.5f, 0.5f)
            }
        };

        var items = customItems != null
            ? new List<Scene3DRenderItem>(customItems)
            : new List<Scene3DRenderItem>
            {
                new()
                {
                    Index = 0,
                    MeshIndex = 0,
                    Name = "Item0",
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
            SceneTitle = "Unified60FpsTestScene",
            BoundsMin = new NVector3(-10f, -10f, -10f),
            BoundsMax = new NVector3(10f, 10f, 10f),
            UniqueMeshes = uniqueMeshes,
            Items = items,
            Environment = environment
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

    private static void SetPrivateField(object target, string name, object? value)
    {
        var field = target.GetType().GetField(name, PrivateInstance);
        Assert.NotNull(field);
        field!.SetValue(target, value);
    }

    private static string? LocateAngleLibrary()
    {
        string candidate = Path.Combine(AppContext.BaseDirectory, "av_libglesv2.dll");
        if (File.Exists(candidate)) return candidate;
        string archCandidate = Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native", "av_libglesv2.dll");
        return File.Exists(archCandidate) ? archCandidate : null;
    }

    private static T GetProc<T>(nint lib, string export) where T : Delegate
    {
        Assert.True(NativeLibrary.TryGetExport(lib, export, out nint addr) && addr != 0, $"Missing ANGLE export '{export}'.");
        return Marshal.GetDelegateForFunctionPointer<T>(addr);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint EglGetPlatformDisplayExtProc(uint platform, nint nativeDisplay, int[] attribList);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EglInitializeProc(nint display, out int major, out int minor);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EglTerminateProc(nint display);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EglChooseConfigProc(nint display, int[] attribList, [Out] nint[] configs, int configSize, out int numConfig);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint EglCreateContextProc(nint display, nint config, nint shareContext, int[] attribList);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EglDestroyContextProc(nint display, nint context);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint EglCreatePbufferSurfaceProc(nint display, nint config, int[] attribList);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EglDestroySurfaceProc(nint display, nint surface);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EglMakeCurrentProc(nint display, nint draw, nint read, nint context);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlGenTexturesProc(int n, [Out] uint[] textures);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlDeleteTexturesProc(int n, uint[] textures);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlBindTextureProc(uint target, uint texture);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlTexParameteriProc(uint target, uint pname, int param);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlTexImage2DProc(uint target, int level, int internalformat, int width, int height, int border, uint format, uint type, nint pixels);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlGenFramebuffersProc(int n, [Out] uint[] framebuffers);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlDeleteFramebuffersProc(int n, uint[] framebuffers);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlBindFramebufferProc(uint target, uint framebuffer);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlFramebufferTexture2DProc(uint target, uint attachment, uint textarget, uint texture, int level);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint GlCreateShaderProc(uint type);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlShaderSourceProc(uint shader, int count, string[] strings, int[]? length);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlCompileShaderProc(uint shader);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlGetShaderivProc(uint shader, uint pname, out int param);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlDeleteShaderProc(uint shader);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint GlCreateProgramProc();
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlAttachShaderProc(uint program, uint shader);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlLinkProgramProc(uint program);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlGetProgramivProc(uint program, uint pname, out int param);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlDeleteProgramProc(uint program);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlUseProgramProc(uint program);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlViewportProc(int x, int y, int width, int height);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlDrawArraysProc(uint mode, int first, int count);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlReadPixelsProc(int x, int y, int width, int height, uint format, uint type, [Out] byte[] pixels);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint GlGetErrorProc();
}
