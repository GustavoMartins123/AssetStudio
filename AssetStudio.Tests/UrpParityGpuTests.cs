#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.VisualComparison;
using AssetStudio.Models;
using Xunit;
using Xunit.Abstractions;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsQuaternion = System.Numerics.Quaternion;
using NumericsVector2 = System.Numerics.Vector2;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class UrpParityGpuTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    private static readonly Scene3DCameraGrading AllLayersGrading = new(uint.MaxValue, null);

    public static TheoryData<ShaderPreviewBackendKind> LiveGpuBackends()
    {
        var data = new TheoryData<ShaderPreviewBackendKind>();
        if (OperatingSystem.IsWindows())
        {
            data.Add(ShaderPreviewBackendKind.Direct3D11);
            data.Add(ShaderPreviewBackendKind.Direct3D12);
        }
        else
        {
            data.Add(ShaderPreviewBackendKind.Vulkan);
        }
        return data;
    }

    public static TheoryData<ShaderPreviewBackendKind, bool> TonemappingBackendAndHdrModes()
    {
        var data = new TheoryData<ShaderPreviewBackendKind, bool>();
        foreach (var backend in LiveGpuBackends())
        {
            data.Add(backend, true);
            data.Add(backend, false);
        }
        return data;
    }

    private ShaderPreviewRenderer.SceneRenderer CreateUrpSceneRenderer(ShaderPreviewBackendKind backend, out long adapterLuid)
    {
        GraphicsTestProfile.AssertBackendAvailable(backend);
        var device = GraphicsTestProfile.CreateDevice(backend);
        try
        {
            adapterLuid = GraphicsTestProfile.VerifyDeviceIdentity(device, backend);
            _output.WriteLine($"[{backend}] device='{device.BackendName}', software={device.Capabilities.IsSoftwareRenderer}, adapterLuid={adapterLuid}");
            return new ShaderPreviewRenderer.SceneRenderer(device);
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }

    private static void AssertValidReadback(Scene3DShaderFrame frame, int expectedWidth, int expectedHeight, int minDraws = 1)
    {
        Assert.Equal(expectedWidth, frame.Width);
        Assert.Equal(expectedHeight, frame.Height);
        Assert.Equal(expectedWidth * expectedHeight * 4, frame.RgbaPixels.Length);
        Assert.True(frame.RenderedItemIndices.Count >= minDraws,
            $"Expected at least {minDraws} rendered draw(s), got {frame.RenderedItemIndices.Count}.");
    }

    // Shared GPU PostFX for URP: Additive Bloom + Clamp, Vignette, ColorFilter, HueShift, Exposure,
    // WhiteBalance, LiftGammaGain, SMH, and Tonemapping (None / Neutral / ACES).

    [Theory]
    [MemberData(nameof(LiveGpuBackends))]
    public void UrpVolumePostFx_AdditiveBloomAndClamp_ProducesBrighterGlowAndClampsFirefly(ShaderPreviewBackendKind backend)
    {
        const int size = 128;
        var (view, projection, eye, near, far) = CreateFrontCamera(distance: 4f);
        var renderOptions = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false };

        var darkBgMat = BuildUrpUnlitColorMaterial("Synthetic/UrpDarkBg", new NumericsVector4(0.02f, 0.02f, 0.02f, 1f));
        var brightQuadMat = BuildUrpUnlitColorMaterial("Synthetic/UrpBrightEmitter", new NumericsVector4(14f, 14f, 14f, 1f));

        using var renderer = CreateUrpSceneRenderer(backend, out _);
        renderer.AddMaterial(1, darkBgMat);
        renderer.AddMaterial(2, brightQuadMat);
        AddUnitQuadMesh(renderer, meshKey: 1);

        Scene3DShaderDraw[] draws =
        [
            new(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NumericsMatrix4x4.CreateScale(6f, 6f, 1f), ViewDepth: 4.0f),
            new(1, MaterialKey: 2, MeshKey: 1, WorldUnity: NumericsMatrix4x4.CreateScale(0.45f, 0.45f, 1f) * NumericsMatrix4x4.CreateTranslation(0f, 0f, 0.1f), ViewDepth: 3.9f)
        ];

        Scene3DShaderFrame RenderUrp(Scene3DUrpBloomState? bloom)
        {
            var volume = new Scene3DColorVolume(
                Weight: 1f,
                BlendDistance: 0f,
                Colliders: null,
                PostExposure: 0f,
                Contrast: 0f,
                Saturation: 0f,
                Tonemapping: Scene3DTonemapping.Aces)
            {
                Bloom = bloom.HasValue
                    ? new Scene3DUrpBloomOverride(bloom.Value.Enabled, bloom.Value.Threshold, bloom.Value.Intensity, bloom.Value.Scatter, bloom.Value.Clamp, bloom.Value.TintLinear)
                    : null
            };
            var env = new Scene3DEnvironmentInfo
            {
                ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
                CameraVolumes = new Scene3DCameraVolumeStack(HdrGrading: true, AllLayersGrading, [volume])
            };
            var lighting = CreateBasicLighting(env, eye);
            return renderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, renderOptions, lighting, near, far);
        }

        // Render HDRP energy-conserving bloom on identical geometry to verify URP additive bloom differs clearly.
        Scene3DShaderFrame RenderHdrpBloom(float intensity, float threshold, float scatter)
        {
            var hdrpVol = new Scene3DHdrpVolume(
                IsGlobal: true,
                Priority: 0f,
                Weight: 1f,
                BlendDistance: 0f,
                Layer: 0,
                Bloom: new Scene3DHdrpBloomOverride(threshold, intensity, scatter, NumericsVector3.One),
                Tonemapping: new Scene3DHdrpTonemappingOverride(Scene3DHdrpTonemappingMode.Aces));
            var env = new Scene3DEnvironmentInfo
            {
                ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
                HdrpVolumes = new Scene3DHdrpVolumeStack(null, [hdrpVol])
            };
            var lighting = CreateBasicLighting(env, eye);
            return renderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, renderOptions, lighting, near, far);
        }

        var noBloom = RenderUrp(null);
        var urpBloomUnclamped = RenderUrp(new Scene3DUrpBloomState(true, Threshold: 0.9f, Intensity: 0.65f, Scatter: 0.72f, Clamp: 65472f, TintLinear: NumericsVector3.One));
        var urpBloomClamped = RenderUrp(new Scene3DUrpBloomState(true, Threshold: 0.9f, Intensity: 0.65f, Scatter: 0.72f, Clamp: 1.5f, TintLinear: NumericsVector3.One));
        // HDRP uses a 9-tap binomial filter pyramid and clamps energy-conserving bloom intensity to [0, 1],
        // whereas URP additive bloom scales unboundedly above 1.0; compare at intensity=1.5 to verify additive scaling.
        var urpBloomAdditiveHigh = RenderUrp(new Scene3DUrpBloomState(true, Threshold: 0.9f, Intensity: 1.5f, Scatter: 0.72f, Clamp: 65472f, TintLinear: NumericsVector3.One));
        var hdrpBloomHigh = RenderHdrpBloom(intensity: 1.5f, threshold: 0.9f, scatter: 0.72f);

        // Sample halo pixel outside the bright center quad (center is 64,64; quad covers ~14px radius; sample at offset +22px).
        var haloNone = ReadPixel(noBloom.RgbaPixels, size, 86, 64);
        var haloUrpUnclamped = ReadPixel(urpBloomUnclamped.RgbaPixels, size, 86, 64);
        var haloUrpClamped = ReadPixel(urpBloomClamped.RgbaPixels, size, 86, 64);
        var haloUrpHigh = ReadPixel(urpBloomAdditiveHigh.RgbaPixels, size, 86, 64);
        var haloHdrpHigh = ReadPixel(hdrpBloomHigh.RgbaPixels, size, 86, 64);

        _output.WriteLine($"Bloom halo @ (86,64): none={haloNone}, urpUnclamped={haloUrpUnclamped}, urpClamped={haloUrpClamped}, urpHigh={haloUrpHigh}, hdrpHigh={haloHdrpHigh}");

        Assert.True(haloUrpUnclamped.R > haloNone.R + 20,
            $"Expected URP additive bloom halo to brighten dark background near bright quad: none={haloNone}, bloom={haloUrpUnclamped}.");
        Assert.True(haloUrpUnclamped.R > haloUrpClamped.R + 10,
            $"Expected Bloom.Clamp=1.5 to reduce firefly halo energy vs unclamped: unclamped={haloUrpUnclamped}, clamped={haloUrpClamped}.");
        Assert.True(haloUrpClamped.R > haloNone.R + 3,
            $"Expected clamped URP bloom to still produce visible glow above background: none={haloNone}, clamped={haloUrpClamped}.");
        Assert.True(haloUrpHigh.R > haloHdrpHigh.R + 8,
            $"Expected URP additive bloom at intensity=1.5 to exceed HDRP energy-conserving bloom clamped at 1.0: urp={haloUrpHigh}, hdrp={haloHdrpHigh}.");
    }

    [Theory]
    [MemberData(nameof(LiveGpuBackends))]
    public void UrpVolumePostFx_VignetteColorFilterHueShiftAndExposure_ProduceExpectedPixelChanges(ShaderPreviewBackendKind backend)
    {
        const int size = 96;
        var (view, projection, eye, near, far) = CreateFrontCamera(distance: 4f);
        var renderOptions = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false };

        var redMat = BuildUrpUnlitColorMaterial("Synthetic/UrpRedSurface", new NumericsVector4(0.65f, 0.14f, 0.12f, 1f));
        using var renderer = CreateUrpSceneRenderer(backend, out _);
        renderer.AddMaterial(1, redMat);
        AddUnitQuadMesh(renderer, meshKey: 1);

        Scene3DShaderDraw[] draws = [new(0, 1, 1, NumericsMatrix4x4.CreateScale(6f, 6f, 1f), 4.0f)];

        Scene3DShaderFrame RenderVolume(Scene3DColorVolume volume)
        {
            var env = new Scene3DEnvironmentInfo
            {
                ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
                CameraVolumes = new Scene3DCameraVolumeStack(HdrGrading: true, AllLayersGrading, [volume])
            };
            var lighting = CreateBasicLighting(env, eye);
            return renderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, renderOptions, lighting, near, far);
        }

        var baseline = RenderVolume(new Scene3DColorVolume(1f, 0f, null, 0f, 0f, 0f, Scene3DTonemapping.Neutral));
        var vignetteFrame = RenderVolume(new Scene3DColorVolume(1f, 0f, null, 0f, 0f, 0f, Scene3DTonemapping.Neutral)
        {
            Vignette = new Scene3DUrpVignetteOverride(true, NumericsVector3.Zero, new NumericsVector2(0.5f, 0.5f), Intensity: 0.85f, Smoothness: 0.45f, Rounded: true)
        });
        var colorFilterFrame = RenderVolume(new Scene3DColorVolume(1f, 0f, null, 0f, 0f, 0f, Scene3DTonemapping.Neutral)
        {
            ColorFilter = new NumericsVector3(0.15f, 0.25f, 3.0f)
        });
        var hueShiftFrame = RenderVolume(new Scene3DColorVolume(1f, 0f, null, 0f, 0f, 0f, Scene3DTonemapping.Neutral)
        {
            HueShift = 120f
        });
        var exposedUp = RenderVolume(new Scene3DColorVolume(1f, 0f, null, PostExposure: 1.5f, 0f, 0f, Scene3DTonemapping.Neutral)
        {
            ColorFilter = NumericsVector3.One
        });
        var exposedDown = RenderVolume(new Scene3DColorVolume(1f, 0f, null, PostExposure: -1.5f, 0f, 0f, Scene3DTonemapping.Neutral)
        {
            ColorFilter = NumericsVector3.One
        });

        var baseCenter = ReadPixel(baseline.RgbaPixels, size, size / 2, size / 2);
        var baseCorner = ReadPixel(baseline.RgbaPixels, size, 3, 3);
        var vigCenter = ReadPixel(vignetteFrame.RgbaPixels, size, size / 2, size / 2);
        var vigCorner = ReadPixel(vignetteFrame.RgbaPixels, size, 3, 3);
        var filterCenter = ReadPixel(colorFilterFrame.RgbaPixels, size, size / 2, size / 2);
        var hueCenter = ReadPixel(hueShiftFrame.RgbaPixels, size, size / 2, size / 2);
        var expUpCenter = ReadPixel(exposedUp.RgbaPixels, size, size / 2, size / 2);
        var expDownCenter = ReadPixel(exposedDown.RgbaPixels, size, size / 2, size / 2);

        _output.WriteLine($"Base={baseCenter}, Vig(center={vigCenter}, corner={vigCorner}), Filter={filterCenter}, Hue={hueCenter}, ExpUp={expUpCenter}, ExpDown={expDownCenter}");

        // Vignette darkens corners sharply while leaving center virtually untouched.
        Assert.True(Math.Abs(vigCenter.R - baseCenter.R) <= 2, $"Expected vignette center to match baseline: base={baseCenter}, vig={vigCenter}.");
        Assert.True(vigCorner.R < baseCorner.R - 50, $"Expected vignette to darken corner significantly: base={baseCorner}, vig={vigCorner}.");

        // ColorFilter suppresses red and amplifies blue.
        Assert.True(filterCenter.B > baseCenter.B + 40 && filterCenter.R < baseCenter.R - 40,
            $"Expected ColorFilter to shift red surface toward blue: base={baseCenter}, filter={filterCenter}.");

        // +120 degree HueShift rotates reddish surface into green dominance.
        Assert.True(hueCenter.G > hueCenter.R + 40 && hueCenter.G > baseCenter.G + 40,
            $"Expected +120 HueShift to rotate red surface to green: base={baseCenter}, hue={hueCenter}.");

        // PostExposure scales luminance up and down.
        Assert.True(expUpCenter.R > baseCenter.R + 20 && expDownCenter.R < baseCenter.R - 30,
            $"Expected PostExposure +/-1.5 to brighten/darken: down={expDownCenter}, base={baseCenter}, up={expUpCenter}.");
    }

    [Theory]
    [MemberData(nameof(LiveGpuBackends))]
    public void UrpVolumePostFx_WhiteBalanceLiftGammaGainAndSmh_IdentityIsNoOpAndOverridesShiftPixels(ShaderPreviewBackendKind backend)
    {
        const int size = 96;
        var (view, projection, eye, near, far) = CreateFrontCamera(distance: 4f);
        var renderOptions = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false };

        var shadowMat = BuildUrpUnlitColorMaterial("Synthetic/BandShadow", new NumericsVector4(0.06f, 0.06f, 0.06f, 1f));
        var midMat = BuildUrpUnlitColorMaterial("Synthetic/BandMid", new NumericsVector4(0.32f, 0.32f, 0.32f, 1f));
        var highMat = BuildUrpUnlitColorMaterial("Synthetic/BandHigh", new NumericsVector4(0.85f, 0.85f, 0.85f, 1f));

        using var renderer = CreateUrpSceneRenderer(backend, out _);
        renderer.AddMaterial(1, shadowMat);
        renderer.AddMaterial(2, midMat);
        renderer.AddMaterial(3, highMat);
        AddUnitQuadMesh(renderer, meshKey: 1);

        Scene3DShaderDraw[] draws =
        [
            new(0, 1, 1, NumericsMatrix4x4.CreateScale(1.0f, 4.0f, 1f) * NumericsMatrix4x4.CreateTranslation(-1.5f, 0f, 0f), 4.0f),
            new(1, 2, 1, NumericsMatrix4x4.CreateScale(1.0f, 4.0f, 1f) * NumericsMatrix4x4.CreateTranslation(0.0f, 0f, 0f), 4.0f),
            new(2, 3, 1, NumericsMatrix4x4.CreateScale(1.0f, 4.0f, 1f) * NumericsMatrix4x4.CreateTranslation(1.5f, 0f, 0f), 4.0f)
        ];

        Scene3DShaderFrame RenderWithVolume(Scene3DColorVolume volume)
        {
            var env = new Scene3DEnvironmentInfo
            {
                ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
                CameraVolumes = new Scene3DCameraVolumeStack(HdrGrading: true, AllLayersGrading, [volume])
            };
            var lighting = CreateBasicLighting(env, eye);
            return renderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, renderOptions, lighting, near, far);
        }

        // Baseline via extended path with identity ColorFilter only vs all-identity WhiteBalance/LGG/SMH.
        var baseExt = RenderWithVolume(new Scene3DColorVolume(1f, 0f, null, 0f, 0f, 0f, Scene3DTonemapping.Neutral)
        {
            ColorFilter = NumericsVector3.One
        });
        var allIdentity = RenderWithVolume(new Scene3DColorVolume(1f, 0f, null, 0f, 0f, 0f, Scene3DTonemapping.Neutral)
        {
            ColorFilter = NumericsVector3.One,
            WhiteBalance = new Scene3DUrpWhiteBalanceOverride(0f, 0f),
            LiftGammaGain = new Scene3DUrpLiftGammaGainOverride(
                new NumericsVector4(1f, 1f, 1f, 0f),
                new NumericsVector4(1f, 1f, 1f, 0f),
                new NumericsVector4(1f, 1f, 1f, 0f)),
            ShadowsMidtonesHighlights = new Scene3DUrpShadowsMidtonesHighlightsOverride(
                Scene3DUrpLiftGammaGainState.NeutralTrackball,
                Scene3DUrpLiftGammaGainState.NeutralTrackball,
                Scene3DUrpLiftGammaGainState.NeutralTrackball,
                0f, 0.3f, 0.55f, 1f)
        });
        Assert.Equal(0, CountDifferingPixels(baseExt.RgbaPixels, allIdentity.RgbaPixels));

        var wbWarm = RenderWithVolume(new Scene3DColorVolume(1f, 0f, null, 0f, 0f, 0f, Scene3DTonemapping.Neutral)
        {
            WhiteBalance = new Scene3DUrpWhiteBalanceOverride(Temperature: 65f, Tint: 0f)
        });
        var wbCool = RenderWithVolume(new Scene3DColorVolume(1f, 0f, null, 0f, 0f, 0f, Scene3DTonemapping.Neutral)
        {
            WhiteBalance = new Scene3DUrpWhiteBalanceOverride(Temperature: -65f, Tint: 0f)
        });

        var lggFrame = RenderWithVolume(new Scene3DColorVolume(1f, 0f, null, 0f, 0f, 0f, Scene3DTonemapping.Neutral)
        {
            LiftGammaGain = new Scene3DUrpLiftGammaGainOverride(
                Lift: new NumericsVector4(1.4f, 1f, 1f, 0.25f),
                Gamma: new NumericsVector4(1f, 1f, 1f, 0f),
                Gain: new NumericsVector4(1f, 1.4f, 1f, 0.25f))
        });

        var smhShadowsRed = RenderWithVolume(new Scene3DColorVolume(1f, 0f, null, 0f, 0f, 0f, Scene3DTonemapping.Neutral)
        {
            ShadowsMidtonesHighlights = new Scene3DUrpShadowsMidtonesHighlightsOverride(
                Shadows: new NumericsVector4(2.2f, 0.4f, 0.4f, 0f),
                Midtones: null,
                Highlights: null,
                ShadowsStart: 0f, ShadowsEnd: 0.3f, HighlightsStart: 0.55f, HighlightsEnd: 1f)
        });
        var smhHighlightsBlue = RenderWithVolume(new Scene3DColorVolume(1f, 0f, null, 0f, 0f, 0f, Scene3DTonemapping.Neutral)
        {
            ShadowsMidtonesHighlights = new Scene3DUrpShadowsMidtonesHighlightsOverride(
                Shadows: null,
                Midtones: null,
                Highlights: new NumericsVector4(0.4f, 0.4f, 2.2f, 0f),
                ShadowsStart: 0f, ShadowsEnd: 0.3f, HighlightsStart: 0.55f, HighlightsEnd: 1f)
        });

        var (sx, sy) = ProjectWorldToPixel(new NumericsVector3(-1.5f, 0f, 0f), view, projection, size, size);
        var (mx, my) = ProjectWorldToPixel(new NumericsVector3(0.0f, 0f, 0f), view, projection, size, size);
        var (hx, hy) = ProjectWorldToPixel(new NumericsVector3(1.5f, 0f, 0f), view, projection, size, size);

        var baseShadow = ReadPixel(baseExt.RgbaPixels, size, sx, sy);
        var baseHigh = ReadPixel(baseExt.RgbaPixels, size, hx, hy);

        var warmMid = ReadPixel(wbWarm.RgbaPixels, size, mx, my);
        var coolMid = ReadPixel(wbCool.RgbaPixels, size, mx, my);
        var lggShadow = ReadPixel(lggFrame.RgbaPixels, size, sx, sy);
        var lggHigh = ReadPixel(lggFrame.RgbaPixels, size, hx, hy);
        var smhShLow = ReadPixel(smhShadowsRed.RgbaPixels, size, sx, sy);
        var smhShHigh = ReadPixel(smhShadowsRed.RgbaPixels, size, hx, hy);
        var smhHiLow = ReadPixel(smhHighlightsBlue.RgbaPixels, size, sx, sy);
        var smhHiHigh = ReadPixel(smhHighlightsBlue.RgbaPixels, size, hx, hy);

        _output.WriteLine($"WB warm={warmMid}, cool={coolMid}; LGG sh={lggShadow}, hi={lggHigh}; SMH-sh(low={smhShLow}, hi={smhShHigh}), SMH-hi(low={smhHiLow}, hi={smhHiHigh})");

        Assert.True(warmMid.R > warmMid.B + 15 && coolMid.B > coolMid.R + 15,
            $"Expected WhiteBalance +/-65 to warm/cool midtones: warm={warmMid}, cool={coolMid}.");
        Assert.True(lggShadow.R > baseShadow.R + 25,
            $"Expected LiftGammaGain lift to raise shadow red channel: base={baseShadow}, lgg={lggShadow}.");
        Assert.True(lggHigh.G > baseHigh.G + 10,
            $"Expected LiftGammaGain gain to boost highlight green channel: base={baseHigh}, lgg={lggHigh}.");
        Assert.True(smhShLow.R > smhShLow.B + 25 && Math.Abs(smhShHigh.R - baseHigh.R) <= 4,
            $"Expected SMH Shadows tint to shift shadows red without affecting highlights: low={smhShLow}, hi={smhShHigh}, baseHi={baseHigh}.");
        Assert.True(smhHiHigh.B > smhHiHigh.R + 25 && Math.Abs(smhHiLow.B - baseShadow.B) <= 4,
            $"Expected SMH Highlights tint to shift highlights blue without affecting shadows: low={smhHiLow}, hi={smhHiHigh}, baseSh={baseShadow}.");
    }

    [Theory]
    [MemberData(nameof(TonemappingBackendAndHdrModes))]
    public void UrpVolumePostFx_TonemappingModes_NoneNeutralAcesDifferOnHdrHighlights(ShaderPreviewBackendKind backend, bool hdrGrading)
    {
        const int size = 64;
        var (view, projection, eye, near, far) = CreateFrontCamera(distance: 4f);
        var renderOptions = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false };

        var hdrMat = BuildUrpUnlitColorMaterial("Synthetic/HdrHighlight", new NumericsVector4(5.0f, 1.1f, 0.15f, 1f));
        using var renderer = CreateUrpSceneRenderer(backend, out _);
        renderer.AddMaterial(1, hdrMat);
        AddUnitQuadMesh(renderer, meshKey: 1);
        Scene3DShaderDraw[] draws = [new(0, 1, 1, NumericsMatrix4x4.CreateScale(4f, 4f, 1f), 4.0f)];

        Rgba8 RenderMode(Scene3DTonemapping mode)
        {
            var vol = new Scene3DColorVolume(1f, 0f, null, 0f, 0f, 0f, mode)
            {
                ColorFilter = NumericsVector3.One
            };
            var env = new Scene3DEnvironmentInfo
            {
                ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
                CameraVolumes = new Scene3DCameraVolumeStack(hdrGrading, AllLayersGrading, [vol])
            };
            var frame = renderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, renderOptions, CreateBasicLighting(env, eye), near, far);
            return ReadPixel(frame.RgbaPixels, size, size / 2, size / 2);
        }

        var pxNone = RenderMode(Scene3DTonemapping.None);
        var pxNeutral = RenderMode(Scene3DTonemapping.Neutral);
        var pxAces = RenderMode(Scene3DTonemapping.Aces);

        _output.WriteLine($"Tonemapping (hdrGrading={hdrGrading}): None={pxNone}, Neutral={pxNeutral}, ACES={pxAces}");

        Assert.Equal(255, pxNone.R);
        Assert.NotEqual(pxNone, pxNeutral);
        Assert.NotEqual(pxNone, pxAces);
        Assert.NotEqual(pxNeutral, pxAces);
    }

    // URP DBuffer MRT3 + ForwardEmissive Decals (with Hi-Z Occlusion check).

    [Theory]
    [MemberData(nameof(LiveGpuBackends))]
    public void UrpDBufferDecal_Mrt3AndForwardEmissive_ModifyReceiverAndSurviveHiZOcclusion(ShaderPreviewBackendKind backend)
    {
        const int size = 128;
        var (view, projection, eye, near, far) = CreateFrontCamera(distance: 4f);
        var urpSettings = new Scene3DUrpRendererSettings(
            RenderingMode: 0,
            DecalTechnique: 1, // DBuffer
            DBufferSurfaceData: 2, // MRT3 (Albedo + Normal + MAOS)
            DecalLayers: false,
            DecalNormalBlend: 2,
            DecalMaxDrawDistance: 100f,
            SsaoEnabled: false,
            SsaoIntensity: 0f,
            SsaoRadius: 0.35f,
            SsaoDirectLightingStrength: 0f,
            ReflectionProbeBlending: true,
            ReflectionProbeBoxProjection: true,
            ReflectionProbeAtlas: false);

        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
            UrpSettings = urpSettings
        };

        var receiverMat = BuildUrpDBufferReceiverMaterial(
            baseColor: new NumericsVector4(0.10f, 0.25f, 0.85f, 1f),
            worldNormal: new NumericsVector3(0f, 0f, 1f),
            urpSettings);

        var projectorMat = BuildUrpDBufferAndEmissiveProjectorMaterial(
            dbuffer0Albedo: new NumericsVector4(0.90f, 0.05f, 0.05f, 0.0f), // replace albedo with red
            dbuffer1Normal: new NumericsVector4(0.95f, 0.50f, 0.50f, 0.0f), // strong normal X signal
            dbuffer2Maos: new NumericsVector4(0.0f, 0.0f, 0.90f, 0.0f),     // smoothness signal
            emissiveAdd: new NumericsVector4(0.0f, 0.70f, 0.0f, 1.0f),      // additive green emissive
            urpSettings);

        using var renderer = CreateUrpSceneRenderer(backend, out _);
        renderer.AddMaterial(1, receiverMat);
        renderer.AddMaterial(2, projectorMat);
        AddUnitQuadMesh(renderer, meshKey: 1);

        Scene3DShaderDraw[] draws =
        [
            new(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NumericsMatrix4x4.CreateScale(3.5f, 3.5f, 1f), ViewDepth: 4.0f)
        ];

        var lighting = CreateBasicLighting(env, eye);
        var optsNoHiZ = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false, EnableGpuOcclusionCulling = false };
        var optsHiZ = optsNoHiZ with { EnableGpuOcclusionCulling = true };

        // Baseline without projector.
        var withoutDecal = renderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, optsNoHiZ, lighting, near, far);

        // Register URP DBuffer + ForwardEmissive projector centered on the receiver quad.
        var projectorInfo = CreateUrpDecalProjectorInfo(
            centerLH: new NumericsVector3(0f, 0f, 0f),
            size: new NumericsVector3(1.1f, 1.1f, 1.0f),
            rotationLH: NumericsQuaternion.Identity,
            startAngleFade: 180f,
            endAngleFade: 180f,
            decalLayerMask: 1u);
        renderer.SetUrpDecalProjectors([new Scene3DHdrpDecalProjectorDraw(MaterialKey: 2, projectorInfo)]);

        var withDecal = renderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, optsNoHiZ, lighting, near, far);

        // Render two consecutive frames with Hi-Z enabled so phase 2 occlusion history is live.
        _ = renderer.Render(draws, view, projection, eye, size, size, 0.016f, CancellationToken.None, optsHiZ, lighting, near, far);
        var withDecalHiZ = renderer.Render(draws, view, projection, eye, size, size, 0.032f, CancellationToken.None, optsHiZ, lighting, near, far);

        var noDecalCenter = ReadPixel(withoutDecal.RgbaPixels, size, size / 2, size / 2);
        var decalCenter = ReadPixel(withDecal.RgbaPixels, size, size / 2, size / 2);
        var decalCenterHiZ = ReadPixel(withDecalHiZ.RgbaPixels, size, size / 2, size / 2);
        var noDecalCorner = ReadPixel(withoutDecal.RgbaPixels, size, 12, 12);
        var decalCorner = ReadPixel(withDecal.RgbaPixels, size, 12, 12);

        _output.WriteLine($"URP DBuffer+Emissive: noDecal={noDecalCenter}, decal={decalCenter}, decalHiZ={decalCenterHiZ}, outside={decalCorner} (base={noDecalCorner})");

        // Receiver without decal is predominantly blue.
        Assert.True(noDecalCenter.B > noDecalCenter.R + 60, $"Expected blue receiver without decal, got {noDecalCenter}.");
        // Projected center gets red from DBuffer MRT0..2 AND bright green from ForwardEmissive!
        Assert.True(decalCenter.R > noDecalCenter.R + 100, $"Expected DBuffer MRT0 red albedo modification: base={noDecalCenter}, decal={decalCenter}.");
        Assert.True(decalCenter.G > noDecalCenter.G + 70, $"Expected ForwardEmissive green addition: base={noDecalCenter}, decal={decalCenter}.");
        // Outside projector box remains bit-identical to no-decal render.
        Assert.Equal(noDecalCorner, decalCorner);
        // Hi-Z 2-phase occlusion culling must never occlude the URP decal projector.
        Assert.Equal(decalCenter, decalCenterHiZ);
    }

    // URP Screen-Space Decals: _CameraDepthTexture + _CameraNormalsTexture +
    // Squared Angle Fade + _RenderingLayersTexture / _DecalLayerMaskFromDecal.

    [Theory]
    [MemberData(nameof(LiveGpuBackends))]
    public void UrpScreenSpaceDecal_DepthNormalsAngleFadeAndLayerMask_ProjectAndGateCorrectly(ShaderPreviewBackendKind backend)
    {
        const int size = 128;
        var (view, projection, eye, near, far) = CreateFrontCamera(distance: 4.5f);
        var urpSettings = new Scene3DUrpRendererSettings(
            RenderingMode: 0,
            DecalTechnique: 2, // ScreenSpace
            DBufferSurfaceData: 0,
            DecalLayers: true,
            DecalNormalBlend: 2,
            DecalMaxDrawDistance: 100f,
            SsaoEnabled: false,
            SsaoIntensity: 0f,
            SsaoRadius: 0.35f,
            SsaoDirectLightingStrength: 0f,
            ReflectionProbeBlending: true,
            ReflectionProbeBoxProjection: true,
            ReflectionProbeAtlas: false);

        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
            UrpSettings = urpSettings
        };

        // Opaque receivers writing custom world normals to _CameraNormalsTexture AND rendering layer to _RenderingLayersTexture.
        var frontReceiverMat = BuildUrpDepthNormalsOpaqueMaterial(
            baseColor: new NumericsVector4(0.10f, 0.78f, 0.14f, 1f),
            worldNormal: new NumericsVector3(0f, 0f, 1f), // 0 deg from projector Z axis -> full fade = 1
            urpSettings,
            writeRenderingLayers: true);

        var tiltedReceiverMat = BuildUrpDepthNormalsOpaqueMaterial(
            baseColor: new NumericsVector4(0.10f, 0.78f, 0.14f, 1f),
            worldNormal: NumericsVector3.Normalize(new NumericsVector3(0.97f, 0f, 0.24f)), // ~76 deg from projector Z axis -> beyond EndAngleFade=60 deg
            urpSettings,
            writeRenderingLayers: true);

        var screenSpaceDecalMat = BuildUrpScreenSpaceProjectorMaterial(
            decalColor: new NumericsVector4(0.95f, 0.05f, 0.90f, 1.0f),
            urpSettings);

        using var renderer = CreateUrpSceneRenderer(backend, out _);
        renderer.AddMaterial(1, frontReceiverMat);
        renderer.AddMaterial(2, tiltedReceiverMat);
        renderer.AddMaterial(3, screenSpaceDecalMat);
        AddUnitQuadMesh(renderer, meshKey: 1);

        // 3 quads inside the single projector volume:
        // - Top-left (-0.9, +0.7): front-facing, RenderingLayerMask = 1 -> RECEIVES DECAL
        // - Top-right (+0.9, +0.7): tilted 76 deg, RenderingLayerMask = 1 -> ANGLE-FADED OUT
        // - Bottom (0, -0.8): front-facing, RenderingLayerMask = 2 -> LAYER-MASK REJECTED
        Scene3DShaderDraw[] draws =
        [
            new(0, 1, 1, NumericsMatrix4x4.CreateScale(0.75f, 0.55f, 1f) * NumericsMatrix4x4.CreateTranslation(-0.9f, 0.7f, 0f), 4.5f, RenderingLayerMask: 1u),
            new(1, 2, 1, NumericsMatrix4x4.CreateScale(0.75f, 0.55f, 1f) * NumericsMatrix4x4.CreateTranslation(0.9f, 0.7f, 0f), 4.5f, RenderingLayerMask: 1u),
            new(2, 1, 1, NumericsMatrix4x4.CreateScale(1.20f, 0.55f, 1f) * NumericsMatrix4x4.CreateTranslation(0.0f, -0.8f, 0f), 4.5f, RenderingLayerMask: 2u)
        ];

        // Projector faces +Z with StartAngleFade=30 deg, EndAngleFade=60 deg, DecalLayerMask=1u.
        var projector = CreateUrpDecalProjectorInfo(
            centerLH: new NumericsVector3(0f, 0f, 0f),
            size: new NumericsVector3(3.4f, 2.8f, 1.5f),
            rotationLH: NumericsQuaternion.Identity,
            startAngleFade: 30f,
            endAngleFade: 60f,
            decalLayerMask: 1u);
        renderer.SetUrpDecalProjectors([new Scene3DHdrpDecalProjectorDraw(MaterialKey: 3, projector)]);

        var lighting = CreateBasicLighting(env, eye);
        var renderOptions = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false };
        var frame = renderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, renderOptions, lighting, near, far);

        var (lx, ly) = ProjectWorldToPixel(new NumericsVector3(-0.9f, 0.7f, 0f), view, projection, size, size);
        var (rx, ry) = ProjectWorldToPixel(new NumericsVector3(0.9f, 0.7f, 0f), view, projection, size, size);
        var (bx, by) = ProjectWorldToPixel(new NumericsVector3(0.0f, -0.8f, 0f), view, projection, size, size);

        var pxFrontLayer1 = ReadPixel(frame.RgbaPixels, size, lx, ly);
        var pxTiltedLayer1 = ReadPixel(frame.RgbaPixels, size, rx, ry);
        var pxFrontLayer2 = ReadPixel(frame.RgbaPixels, size, bx, by);

        _output.WriteLine($"URP Screen-Space Decal: frontLayer1={pxFrontLayer1}, tiltedLayer1={pxTiltedLayer1}, frontLayer2={pxFrontLayer2}");

        // Front-facing matching layer receives bright magenta decal.
        Assert.True(pxFrontLayer1.R > 140 && pxFrontLayer1.B > 140 && pxFrontLayer1.R > pxFrontLayer1.G + 60,
            $"Expected magenta Screen-Space decal on front-facing layer-1 quad, got {pxFrontLayer1}.");
        // Tilted quad beyond EndAngleFade stays green (squared angle fade = 0).
        Assert.True(pxTiltedLayer1.G > 140 && pxTiltedLayer1.G > pxTiltedLayer1.R + 60,
            $"Expected squared angle fade to reject tilted quad, got {pxTiltedLayer1}.");
        // Mismatched rendering layer stays green (_DecalLayerMaskFromDecal & layerMask == 0).
        Assert.True(pxFrontLayer2.G > 140 && pxFrontLayer2.G > pxFrontLayer2.R + 60,
            $"Expected DecalLayers mask to reject layer-2 quad, got {pxFrontLayer2}.");
    }

    // URP SSAO: _ScreenSpaceOcclusionTexture concave corner darkening vs white 1.0.

    [Theory]
    [MemberData(nameof(LiveGpuBackends))]
    public void UrpSsao_ConcaveCorner_DarkensCreaseWhenEnabledAndReturnsWhiteWhenDisabled(ShaderPreviewBackendKind backend)
    {
        const int size = 128;
        var camPosRh = new NumericsVector3(1.6f, 0f, 4.0f);
        var viewRh = NumericsMatrix4x4.CreateLookAt(camPosRh, new NumericsVector3(0.4f, 0f, 0f), NumericsVector3.UnitY);
        var projRh = NumericsMatrix4x4.CreatePerspectiveFieldOfView(50f * MathF.PI / 180f, 1f, 0.2f, 50f);
        var (view, projection, eye) = ShaderPreviewRenderer.ConvertSceneCamera(viewRh, projRh, camPosRh);
        const float near = 0.2f;
        const float far = 50f;
        var renderOptions = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false };

        var settingsOn = new Scene3DUrpRendererSettings(
            RenderingMode: 0, DecalTechnique: 0, DBufferSurfaceData: 0,
            DecalLayers: false, DecalNormalBlend: 0, DecalMaxDrawDistance: 100f,
            SsaoEnabled: true, SsaoIntensity: 2.5f, SsaoRadius: 1.2f, SsaoDirectLightingStrength: 0.5f,
            ReflectionProbeBlending: true, ReflectionProbeBoxProjection: true, ReflectionProbeAtlas: false);
        var settingsOff = settingsOn with { SsaoEnabled = false, SsaoIntensity = 0f };

        var ssaoDisplayMat = BuildUrpSsaoDisplayMaterial(settingsOn);
        using var renderer = CreateUrpSceneRenderer(backend, out _);
        renderer.AddMaterial(1, ssaoDisplayMat);
        AddUnitQuadMesh(renderer, meshKey: 1);

        // Concave 90-degree corner:
        // - Back wall at z = 0 spanning x in [-3, 3], y in [-3, 3]
        // - Perpendicular side wall at x = 0 extending forward z in [0, 3]
        var backWallWorld = NumericsMatrix4x4.CreateScale(3.0f, 3.0f, 1f);
        var sideWallWorld = NumericsMatrix4x4.CreateScale(1.5f, 3.0f, 1f)
            * NumericsMatrix4x4.CreateRotationY(MathF.PI * 0.5f)
            * NumericsMatrix4x4.CreateTranslation(0f, 0f, 1.5f);

        Scene3DShaderDraw[] draws =
        [
            new(0, 1, 1, backWallWorld, 4.0f),
            new(1, 1, 1, sideWallWorld, 3.0f)
        ];

        // Use Tonemapping=None so raw linear AO [0..1] maps directly to sRGB [0..255].
        var noToneVol = new Scene3DColorVolume(1f, 0f, null, 0f, 0f, 0f, Scene3DTonemapping.None)
        {
            ColorFilter = NumericsVector3.One
        };
        var envOff = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
            UrpSettings = settingsOff,
            CameraVolumes = new Scene3DCameraVolumeStack(true, AllLayersGrading, [noToneVol])
        };
        var envOn = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
            UrpSettings = settingsOn,
            CameraVolumes = new Scene3DCameraVolumeStack(true, AllLayersGrading, [noToneVol])
        };

        var frameOff = renderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, renderOptions, CreateBasicLighting(envOff, eye), near, far);
        var frameOn = renderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, renderOptions, CreateBasicLighting(envOn, eye), near, far);

        // Concave corner point (x = -0.15, y = 0, z = 0) vs flat open wall far from crease (x = -2.1, y = 0, z = 0).
        var (cx, cy) = ProjectWorldToPixel(new NumericsVector3(-0.15f, 0f, 0f), view, projection, size, size);
        var (ox, oy) = ProjectWorldToPixel(new NumericsVector3(-2.1f, 0f, 0f), view, projection, size, size);

        var offCrease = ReadPixel(frameOff.RgbaPixels, size, cx, cy);
        var offOpen = ReadPixel(frameOff.RgbaPixels, size, ox, oy);
        var onCrease = ReadPixel(frameOn.RgbaPixels, size, cx, cy);
        var onOpen = ReadPixel(frameOn.RgbaPixels, size, ox, oy);

        _output.WriteLine($"URP SSAO: off(crease={offCrease}, open={offOpen}), on(crease={onCrease}, open={onOpen})");

        // When SSAO is disabled, _ScreenSpaceOcclusionTexture must bind solid white (1.0).
        Assert.True(offCrease.R >= 245 && offOpen.R >= 245,
            $"Expected white 1.0 AO when SSAO disabled: crease={offCrease}, open={offOpen}.");
        // When SSAO is enabled, the concave corner must darken significantly relative to both open surface and disabled state.
        Assert.True(onCrease.R < offCrease.R - 35 && onCrease.R < onOpen.R - 25,
            $"Expected SSAO to darken concave corner crease: onCrease={onCrease}, onOpen={onOpen}, offCrease={offCrease}.");
    }

    // URP Forward+ Clustering & ProbeAtlas Zero-BlendDistance NaN guard.

    [Theory]
    [MemberData(nameof(LiveGpuBackends))]
    public void UrpForwardPlus_ZeroBlendDistanceProbeAtlas_ProducesZeroNaNAndClustersLightsAndProbes(ShaderPreviewBackendKind backend)
    {
        const int size = 96;
        var (view, projection, eye, near, far) = CreateFrontCamera(distance: 4f);
        var urpSettings = new Scene3DUrpRendererSettings(
            RenderingMode: 2, // Forward+
            DecalTechnique: 0, DBufferSurfaceData: 0,
            DecalLayers: false, DecalNormalBlend: 0, DecalMaxDrawDistance: 100f,
            SsaoEnabled: false, SsaoIntensity: 0f, SsaoRadius: 0.35f, SsaoDirectLightingStrength: 0f,
            ReflectionProbeBlending: true, ReflectionProbeBoxProjection: true, ReflectionProbeAtlas: true);

        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
            UrpSettings = urpSettings
        };

        var fpMat = BuildUrpForwardPlusProbeAndLightTestMaterial(urpSettings);

        using var renderer = CreateUrpSceneRenderer(backend, out _);
        renderer.AddMaterial(1, fpMat);
        AddUnitQuadMesh(renderer, meshKey: 1);

        // 3 probes (>2 -> Forward+):
        // - Probe 0: LARGE outer blue probe with BlendDistance = 0f, Importance = 1
        // - Probe 1: SMALL inner red probe with BlendDistance = 0f, Importance = 1 (MUST win tie-break over Probe 0!)
        // - Probe 2: Distant yellow probe with BlendDistance = 0f, Importance = 0
        var blueCube = CreateSolidCubemapRgba8(25, 45, 240, 255);
        var redCube = CreateSolidCubemapRgba8(240, 30, 30, 255);
        var yellowCube = CreateSolidCubemapRgba8(230, 220, 20, 255);

        renderer.SetReflectionProbes(
        [
            new Scene3DReflectionProbeGpuEntry(
                WorldPositionUnity: NumericsVector3.Zero,
                BoxMinUnity: new NumericsVector3(-10f, -10f, -10f),
                BoxMaxUnity: new NumericsVector3(10f, 10f, 10f),
                Intensity: 1f, BlendDistance: 0f, BoxProjection: true, Importance: 1, IsHdr: false,
                Cubemap: blueCube, SourceFormat: TextureFormat.RGBA32),
            new Scene3DReflectionProbeGpuEntry(
                WorldPositionUnity: NumericsVector3.Zero,
                BoxMinUnity: new NumericsVector3(-2f, -2f, -2f),
                BoxMaxUnity: new NumericsVector3(2f, 2f, 2f),
                Intensity: 1f, BlendDistance: 0f, BoxProjection: true, Importance: 1, IsHdr: false,
                Cubemap: redCube, SourceFormat: TextureFormat.RGBA32),
            new Scene3DReflectionProbeGpuEntry(
                WorldPositionUnity: new NumericsVector3(25f, 0f, 0f),
                BoxMinUnity: new NumericsVector3(20f, -5f, -5f),
                BoxMaxUnity: new NumericsVector3(30f, 5f, 5f),
                Intensity: 1f, BlendDistance: 0f, BoxProjection: true, Importance: 0, IsHdr: false,
                Cubemap: yellowCube, SourceFormat: TextureFormat.RGBA32)
        ]);

        // 10 additional lights (>8 -> Forward+): 1 green point light right in front of the center quad + 9 far lights.
        var lights = new List<Scene3DLightInfo>
        {
            new("Sun", LightType.Directional, new NumericsVector3(0f, 0f, -1f), NumericsVector3.One, 0.5f, 0f, true),
            new("CenterGreenPoint", LightType.Point, new NumericsVector3(0f, 0f, 0.5f), new NumericsVector3(0f, 1f, 0f), 2.5f, 4f, true)
        };
        for (int i = 0; i < 9; i++)
        {
            lights.Add(new Scene3DLightInfo(
                $"FarPoint{i}", LightType.Point,
                new NumericsVector3(30f + i * 3f, 0f, 0f),
                new NumericsVector3(0.1f, 0.1f, 1.0f), 1.0f, 2.0f, true));
        }

        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights(lights, env), true, env, eye);
        var renderOptions = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false };

        Scene3DShaderDraw[] draws = [new(0, 1, 1, NumericsMatrix4x4.CreateScale(1.8f, 1.8f, 1f), 4.0f)];
        var frame = renderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, renderOptions, lighting, near, far);

        var centerPx = ReadPixel(frame.RgbaPixels, size, size / 2, size / 2);
        _output.WriteLine($"URP Forward+ zero-BlendDistance center={centerPx}");

        // The shader multiplies red probe atlas sample by finite CalculateProbeWeight(blendDistance=urp_ReflProbes_BoxMax[0].w)
        // AND adds the first clustered additional light (green). If BoxMax[0].w were 0, division by zero would yield NaN -> 0!
        // Also, because Probe 1 (small inner red box) must beat Probe 0 (large outer blue box) on equal importance,
        // slot 0 in ProbeAtlas MUST be red (R >> B)!
        Assert.True(centerPx.R > 120 && centerPx.R > centerPx.B + 80,
            $"Expected finite non-NaN red inner probe at ProbeAtlas slot 0 (smaller box wins tie-break & BlendDistance>=1e-4f): got {centerPx}.");
        Assert.True(centerPx.G > 100,
            $"Expected Forward+ clustered green additional light contribution: got {centerPx}.");
    }

    // URP Forward Dual-Probe Blending (unity_SpecCube0 + unity_SpecCube1).

    [Theory]
    [MemberData(nameof(LiveGpuBackends))]
    public void UrpForwardDualProbeBlending_SpecCube0AndSpecCube1_SmoothlyBlendsOverlap(ShaderPreviewBackendKind backend)
    {
        const int size = 128;
        var (view, projection, eye, near, far) = CreateFrontCamera(distance: 6.5f);
        var urpSettings = new Scene3DUrpRendererSettings(
            RenderingMode: 0, // Forward
            DecalTechnique: 0, DBufferSurfaceData: 0,
            DecalLayers: false, DecalNormalBlend: 0, DecalMaxDrawDistance: 100f,
            SsaoEnabled: false, SsaoIntensity: 0f, SsaoRadius: 0.35f, SsaoDirectLightingStrength: 0f,
            ReflectionProbeBlending: true, ReflectionProbeBoxProjection: true, ReflectionProbeAtlas: false);

        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
            UrpSettings = urpSettings
        };

        var dualProbeMat = BuildUrpDualSpecCubeMaterial(urpSettings);

        using var renderer = CreateUrpSceneRenderer(backend, out _);
        renderer.AddMaterial(1, dualProbeMat);
        AddUnitQuadMesh(renderer, meshKey: 1);

        var redCube = CreateSolidCubemapRgba8(240, 0, 0, 255);
        var blueCube = CreateSolidCubemapRgba8(0, 0, 240, 255);

        renderer.SetReflectionProbes(
        [
            new Scene3DReflectionProbeGpuEntry(
                WorldPositionUnity: new NumericsVector3(-2f, 0f, 0f),
                BoxMinUnity: new NumericsVector3(-5f, -3f, -3f),
                BoxMaxUnity: new NumericsVector3(1f, 3f, 3f),
                Intensity: 1f, BlendDistance: 1.0f, BoxProjection: true, Importance: 1, IsHdr: false,
                Cubemap: redCube, SourceFormat: TextureFormat.RGBA32),
            new Scene3DReflectionProbeGpuEntry(
                WorldPositionUnity: new NumericsVector3(2f, 0f, 0f),
                BoxMinUnity: new NumericsVector3(-1f, -3f, -3f),
                BoxMaxUnity: new NumericsVector3(5f, 3f, 3f),
                Intensity: 1f, BlendDistance: 1.0f, BoxProjection: true, Importance: 1, IsHdr: false,
                Cubemap: blueCube, SourceFormat: TextureFormat.RGBA32)
        ]);

        // Verify CPU dual-probe selection helper mirrors GPU spatial selection cleanly.
        Scene3DReflectionProbeBounds[] cpuBounds =
        [
            new(new NumericsVector3(-5f, -3f, -3f), new NumericsVector3(1f, 3f, 3f), new NumericsVector3(-2f, 0f, 0f), Importance: 1, BlendDistance: 1.0f),
            new(new NumericsVector3(-1f, -3f, -3f), new NumericsVector3(5f, 3f, 3f), new NumericsVector3(2f, 0f, 0f), Importance: 1, BlendDistance: 1.0f)
        ];
        var selLeft = MainWindow.SelectDualReflectionProbes(new NumericsVector3(-2.5f, 0f, 0f), cpuBounds);
        var selMid = MainWindow.SelectDualReflectionProbes(new NumericsVector3(0f, 0f, 0f), cpuBounds);
        var selRight = MainWindow.SelectDualReflectionProbes(new NumericsVector3(2.5f, 0f, 0f), cpuBounds);
        Assert.Equal(0, selLeft.PrimaryIndex);
        Assert.Equal(-1, selLeft.SecondaryIndex);
        Assert.Equal(1, selRight.PrimaryIndex);
        Assert.Equal(-1, selRight.SecondaryIndex);
        Assert.True(selMid.PrimaryIndex >= 0 && selMid.SecondaryIndex >= 0 && selMid.PrimaryIndex != selMid.SecondaryIndex);
        Assert.InRange(selMid.BlendWeight, 0.35f, 0.65f);

        Scene3DShaderDraw[] draws =
        [
            new(0, 1, 1, NumericsMatrix4x4.CreateScale(0.7f, 1.2f, 1f) * NumericsMatrix4x4.CreateTranslation(-2.5f, 0f, 0f), 6.5f,
                ReflectionProbeIndex: selLeft.PrimaryIndex, SecondaryReflectionProbeIndex: selLeft.SecondaryIndex, ReflectionProbeBlendWeight: selLeft.BlendWeight,
                WorldCenterUnity: new NumericsVector3(-2.5f, 0f, 0f)),
            new(1, 1, 1, NumericsMatrix4x4.CreateScale(0.7f, 1.2f, 1f) * NumericsMatrix4x4.CreateTranslation(0.0f, 0f, 0f), 6.5f,
                ReflectionProbeIndex: selMid.PrimaryIndex, SecondaryReflectionProbeIndex: selMid.SecondaryIndex, ReflectionProbeBlendWeight: selMid.BlendWeight,
                WorldCenterUnity: new NumericsVector3(0.0f, 0f, 0f)),
            new(2, 1, 1, NumericsMatrix4x4.CreateScale(0.7f, 1.2f, 1f) * NumericsMatrix4x4.CreateTranslation(2.5f, 0f, 0f), 6.5f,
                ReflectionProbeIndex: selRight.PrimaryIndex, SecondaryReflectionProbeIndex: selRight.SecondaryIndex, ReflectionProbeBlendWeight: selRight.BlendWeight,
                WorldCenterUnity: new NumericsVector3(2.5f, 0f, 0f))
        ];

        var lighting = CreateBasicLighting(env, eye);
        var renderOptions = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false };
        var frame = renderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, renderOptions, lighting, near, far);

        var (lx, ly) = ProjectWorldToPixel(new NumericsVector3(-2.5f, 0f, 0f), view, projection, size, size);
        var (mx, my) = ProjectWorldToPixel(new NumericsVector3(0.0f, 0f, 0f), view, projection, size, size);
        var (rx, ry) = ProjectWorldToPixel(new NumericsVector3(2.5f, 0f, 0f), view, projection, size, size);

        var pxLeft = ReadPixel(frame.RgbaPixels, size, lx, ly);
        var pxMid = ReadPixel(frame.RgbaPixels, size, mx, my);
        var pxRight = ReadPixel(frame.RgbaPixels, size, rx, ry);

        _output.WriteLine($"Dual-probe blend: left={pxLeft}, mid={pxMid}, right={pxRight}");

        Assert.True(pxLeft.R > 160 && pxLeft.B < 40, $"Expected left quad to sample pure red probe 0: {pxLeft}.");
        Assert.True(pxRight.B > 160 && pxRight.R < 40, $"Expected right quad to sample pure blue probe 1: {pxRight}.");
        Assert.True(pxMid.R > 80 && pxMid.B > 80 && Math.Abs(pxMid.R - pxMid.B) < 40,
            $"Expected overlap center quad to smoothly blend SpecCube0 + SpecCube1 into purple: {pxMid}.");
    }

    // Zero regression checks for HDRP, Built-in, and Fallback PBR paths.

    [Theory]
    [MemberData(nameof(LiveGpuBackends))]
    public void HdrpBuiltinAndFallbackPbr_ZeroRegression_RenderCleanly(ShaderPreviewBackendKind backend)
    {
        const int size = 64;
        var (view, projection, eye, near, far) = CreateFrontCamera(distance: 4f);
        var renderOptions = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false };

        using var renderer = CreateUrpSceneRenderer(backend, out _);
        AddUnitQuadMesh(renderer, meshKey: 1);

        // Built-in unlit material (no Volumes -> ExecuteGpuAcesTonemapAndPresent untouched)
        var builtInMat = BuildSimpleUnlitMaterial("Synthetic/BuiltInUnlit", RenderPipelineKind.BuiltIn, new NumericsVector4(0.15f, 0.75f, 0.25f, 1f));
        renderer.AddMaterial(1, builtInMat);

        // Fallback PBR material (matte crimson)
        renderer.SetFallbackMaterial(2, new FallbackPbrMaterialData(
            BaseColorLinear: new NumericsVector4(0.85f, 0.04f, 0.04f, 1f),
            EmissionColorLinear: NumericsVector4.Zero,
            UvScaleOffset: new NumericsVector4(1f, 1f, 0f, 0f),
            Metallic: 0f, Smoothness: 0.10f,
            IsDoubleSided: true));

        // HDRP forward unlit material
        var hdrpMat = BuildSimpleUnlitMaterial("Synthetic/HdrpUnlit", RenderPipelineKind.Hdrp, new NumericsVector4(0.20f, 0.35f, 0.85f, 1f));
        renderer.AddMaterial(3, hdrpMat);

        var builtInEnv = new Scene3DEnvironmentInfo { ActiveRenderPipeline = null };
        var hdrpEnv = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpVolumes = new Scene3DHdrpVolumeStack(
                null,
                [new Scene3DHdrpVolume(true, 0f, 1f, 0f, 0, Tonemapping: new Scene3DHdrpTonemappingOverride(Scene3DHdrpTonemappingMode.Aces))])
        };

        var frontSun = new Scene3DLightInfo("Sun", LightType.Directional, NumericsVector3.Normalize(new NumericsVector3(0.55f, 0.55f, 0.62f)), NumericsVector3.One, 1.5f, 0f, true);
        var frontLitBuiltIn = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([frontSun], builtInEnv), true, builtInEnv, eye);
        var builtInFrame = renderer.Render([new(0, 1, 1, NumericsMatrix4x4.CreateScale(3f, 3f, 1f), 4f)],
            view, projection, eye, size, size, 0f, CancellationToken.None, renderOptions, frontLitBuiltIn, near, far);
        var fallbackFrame = renderer.Render([new(0, 2, 1, NumericsMatrix4x4.CreateScale(3f, 3f, 1f), 4f, IsFallbackPbr: true)],
            view, projection, eye, size, size, 0f, CancellationToken.None, renderOptions, frontLitBuiltIn, near, far);
        var hdrpFrame = renderer.Render([new(0, 3, 1, NumericsMatrix4x4.CreateScale(3f, 3f, 1f), 4f)],
            view, projection, eye, size, size, 0f, CancellationToken.None, renderOptions, CreateBasicLighting(hdrpEnv, eye), near, far);

        var pxBuiltIn = ReadPixel(builtInFrame.RgbaPixels, size, size / 2, size / 2);
        var pxFallback = ReadPixel(fallbackFrame.RgbaPixels, size, size / 2, size / 2);
        var pxHdrp = ReadPixel(hdrpFrame.RgbaPixels, size, size / 2, size / 2);

        _output.WriteLine($"Zero-regression centers: BuiltIn={pxBuiltIn}, FallbackPBR={pxFallback}, HDRP={pxHdrp}");

        Assert.True(pxBuiltIn.G > pxBuiltIn.R + 40 && pxBuiltIn.G > 100, $"Built-in regression: {pxBuiltIn}");
        Assert.True(pxFallback.R > pxFallback.B + 30 && pxFallback.R > 60, $"Fallback PBR regression: {pxFallback}");
        Assert.True(pxHdrp.B > pxHdrp.R + 40 && pxHdrp.B > 100, $"HDRP regression: {pxHdrp}");
    }

    [Fact]
    public void ShouldSkipHeightFogItem_SkipsUnpopulatedHeightFogGlobalAndPreservesPopulatedOrNormalItems()
    {
        var unpopulatedFogSphere = new Scene3DRenderItem
        {
            Name = "Height Fog Global",
            SourceFileName = "scene",
            GameObjectPathId = 100,
            ShaderName = "Hidden/BOXOPHOBIC/Atmospherics/Height Fog Global"
        };
        var normalMesh = new Scene3DRenderItem
        {
            Name = "Building",
            SourceFileName = "scene",
            GameObjectPathId = 101,
            ShaderName = "Universal Render Pipeline/Lit"
        };

        var urpEnvNoHeightFog = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal
        };
        Assert.True(MainWindow.ShouldSkipHeightFogItem(urpEnvNoHeightFog, unpopulatedFogSphere, enableFog: true, out var hf1));
        Assert.Null(hf1);
        Assert.False(MainWindow.ShouldSkipHeightFogItem(urpEnvNoHeightFog, normalMesh, enableFog: true, out var hf2));
        Assert.Null(hf2);

        // When AHF globals or Scene3DHeightFog ARE populated, respect enableFog toggle.
        var populatedHeightFog = new Scene3DHeightFog(new("scene", 100), 2999, NumericsMatrix4x4.Identity, []);
        var populatedEnv = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HeightFog = populatedHeightFog,
            ShaderVectors = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)
            {
                ["AHF_FogIntensity"] = NumericsVector4.UnitX
            }
        };
        Assert.False(MainWindow.ShouldSkipHeightFogItem(populatedEnv, unpopulatedFogSphere, enableFog: true, out var hf3));
        Assert.Same(populatedHeightFog, hf3);
        Assert.True(MainWindow.ShouldSkipHeightFogItem(populatedEnv, unpopulatedFogSphere, enableFog: false, out var hf4));
        Assert.Same(populatedHeightFog, hf4);
    }

    [Theory]
    [MemberData(nameof(LiveGpuBackends))]
    public void UrpAdditionalLights_StaticLightsSkipReUpload_AndDepthNormalsUsesCbRingSlices(ShaderPreviewBackendKind backend)
    {
        const int size = 96;
        var (view, projection, eye, near, far) = CreateFrontCamera(distance: 4f);
        var urpSettings = new Scene3DUrpRendererSettings(
            RenderingMode: 2, // Forward+
            DecalTechnique: 0, DBufferSurfaceData: 0,
            DecalLayers: false, DecalNormalBlend: 0, DecalMaxDrawDistance: 100f,
            SsaoEnabled: true, SsaoIntensity: 1.5f, SsaoRadius: 0.5f, SsaoDirectLightingStrength: 0f,
            ReflectionProbeBlending: true, ReflectionProbeBoxProjection: true, ReflectionProbeAtlas: true);

        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
            UrpSettings = urpSettings
        };

        var ssaoMat = BuildUrpSsaoDisplayMaterial(urpSettings);
        var fpMat = BuildUrpForwardPlusProbeAndLightTestMaterial(urpSettings);

        using var renderer = CreateUrpSceneRenderer(backend, out _);
        renderer.AddMaterial(1, ssaoMat);
        renderer.AddMaterial(2, fpMat);
        AddUnitQuadMesh(renderer, meshKey: 1);

        var redCube = CreateSolidCubemapRgba8(180, 40, 40, 255);
        renderer.SetReflectionProbes(
        [
            new Scene3DReflectionProbeGpuEntry(
                WorldPositionUnity: NumericsVector3.Zero,
                BoxMinUnity: new NumericsVector3(-5f, -5f, -5f),
                BoxMaxUnity: new NumericsVector3(5f, 5f, 5f),
                Intensity: 1f, BlendDistance: 0.5f, BoxProjection: true, Importance: 1, IsHdr: false,
                Cubemap: redCube, SourceFormat: TextureFormat.RGBA32)
        ]);

        List<Scene3DLightInfo> MakeLights(NumericsVector3 pointColor)
        {
            var list = new List<Scene3DLightInfo>
            {
                new("Sun", LightType.Directional, new NumericsVector3(0f, 0f, -1f), NumericsVector3.One, 0.5f, 0f, true),
                new("Point0", LightType.Point, new NumericsVector3(0.5f, 0f, 0.5f), pointColor, 2.5f, 4f, true)
            };
            for (int i = 0; i < 8; i++)
            {
                list.Add(new Scene3DLightInfo(
                    $"InFrustumPoint{i}", LightType.Point,
                    new NumericsVector3(-1.4f + i * 0.4f, 0.4f, 0.5f),
                    new NumericsVector3(0.1f, 0.2f, 0.8f), 1.0f, 4.0f, true));
            }
            return list;
        }

        var greenLights = MakeLights(new NumericsVector3(0f, 1f, 0f));
        var lightingGreen = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights(greenLights, env), true, env, eye);
        var renderOptions = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false };

        Scene3DShaderDraw[] draws =
        [
            new(0, 1, 1, NumericsMatrix4x4.CreateScale(1.4f, 1.4f, 1f) * NumericsMatrix4x4.CreateTranslation(-0.9f, 0f, 0f), 4.0f),
            new(1, 2, 1, NumericsMatrix4x4.CreateScale(1.4f, 1.4f, 1f) * NumericsMatrix4x4.CreateTranslation(0.9f, 0f, 0f), 4.0f)
        ];

        // Frame 1: initial upload populates additional lights & Forward+ buffers, and DepthNormals uses CB ring slices.
        var frame1 = renderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, renderOptions, lightingGreen, near, far);
        Assert.True(renderer.LastFrameDynamicAdditionalLightsUploadCount > 0);
        Assert.True(renderer.LastFrameForwardPlusUploadCount > 0);
        Assert.True(renderer.LastFrameUrpDepthNormalsUsedCbRing);

        // Frame 2: identical static lights on subsequent frame -> ZERO re-uploads for additional lights & Forward+, identical pixels.
        var frame2 = renderer.Render(draws, view, projection, eye, size, size, 1.25f, CancellationToken.None, renderOptions, lightingGreen, near, far);
        Assert.Equal(0, renderer.LastFrameDynamicAdditionalLightsUploadCount);
        Assert.Equal(0, renderer.LastFrameForwardPlusUploadCount);
        Assert.True(renderer.LastFrameUrpDepthNormalsUsedCbRing);
        Assert.Equal(frame1.RgbaPixels, frame2.RgbaPixels);

        // Frame 3: mutating an additional light color triggers a fresh upload and changes the rendered pixels.
        var blueLights = MakeLights(new NumericsVector3(0f, 0f, 1f));
        var lightingBlue = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights(blueLights, env), true, env, eye);
        var frame3 = renderer.Render(draws, view, projection, eye, size, size, 2.0f, CancellationToken.None, renderOptions, lightingBlue, near, far);
        Assert.True(renderer.LastFrameDynamicAdditionalLightsUploadCount > 0);
        Assert.NotEqual(frame2.RgbaPixels, frame3.RgbaPixels);

        // DepthNormals CB ring path must match non-ring fallback bit-for-bit.
        renderer.ForceDisableCbRingBuffer = true;
        var frameNoRing = renderer.Render(draws, view, projection, eye, size, size, 2.0f, CancellationToken.None, renderOptions, lightingBlue, near, far);
        Assert.False(renderer.LastFrameUrpDepthNormalsUsedCbRing);
        Assert.Equal(frame3.RgbaPixels, frameNoRing.RgbaPixels);
    }

    [Fact]
    public void UrpLiveGpu_Direct3D12ReadbackParity_MatchesDirect3D11AcrossActiveUrpPasses()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.False(Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Direct3D12, GraphicsTestProfile.Software));
            return;
        }

        (byte[] PostFx, byte[] DBuffer, byte[] ScreenSpaceDecal, byte[] Ssao, byte[] ForwardPlus) CaptureAll(ShaderPreviewBackendKind backend, out long adapterLuid)
        {
            const int size = 96;
            var renderOptions = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false };
            using var renderer = CreateUrpSceneRenderer(backend, out adapterLuid);
            AddUnitQuadMesh(renderer, meshKey: 1);

            // PostFX bloom + vignette + color grading + ACES
            var (view, projection, eye, near, far) = CreateFrontCamera(distance: 4f);
            renderer.AddMaterial(1, BuildUrpUnlitColorMaterial("Synthetic/ParityDarkBg", new NumericsVector4(0.05f, 0.08f, 0.12f, 1f)));
            renderer.AddMaterial(2, BuildUrpUnlitColorMaterial("Synthetic/ParityBright", new NumericsVector4(8f, 4f, 1.5f, 1f)));
            Scene3DShaderDraw[] postDraws =
            [
                new(0, 1, 1, NumericsMatrix4x4.CreateScale(6f, 6f, 1f), 4.0f),
                new(1, 2, 1, NumericsMatrix4x4.CreateScale(0.5f, 0.5f, 1f) * NumericsMatrix4x4.CreateTranslation(0f, 0f, 0.1f), 3.9f)
            ];
            var postVol = new Scene3DColorVolume(1f, 0f, null, PostExposure: 0.25f, Contrast: 10f, Saturation: 5f, Tonemapping: Scene3DTonemapping.Aces)
            {
                Bloom = new Scene3DUrpBloomOverride(true, 0.9f, 0.6f, 0.7f, 65472f, NumericsVector3.One),
                Vignette = new Scene3DUrpVignetteOverride(true, NumericsVector3.Zero, new NumericsVector2(0.5f, 0.5f), 0.5f, 0.4f, true),
                ColorFilter = new NumericsVector3(1.05f, 0.95f, 0.9f)
            };
            var postEnv = new Scene3DEnvironmentInfo
            {
                ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
                CameraVolumes = new Scene3DCameraVolumeStack(HdrGrading: true, AllLayersGrading, [postVol])
            };
            var postFrame = renderer.Render(postDraws, view, projection, eye, size, size, 0f, CancellationToken.None, renderOptions, CreateBasicLighting(postEnv, eye), near, far);
            AssertValidReadback(postFrame, size, size, minDraws: 2);
            byte[] postPx = (byte[])postFrame.RgbaPixels.Clone();

            // DBuffer MRT3 + ForwardEmissive decals
            var dbSettings = new Scene3DUrpRendererSettings(0, DecalTechnique: 1, DBufferSurfaceData: 2, false, 2, 100f, false, 0f, 0.35f, 0f, true, true, false);
            var dbEnv = new Scene3DEnvironmentInfo { ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal, UrpSettings = dbSettings };
            renderer.AddMaterial(3, BuildUrpDBufferReceiverMaterial(new NumericsVector4(0.10f, 0.25f, 0.85f, 1f), new NumericsVector3(0f, 0f, 1f), dbSettings));
            renderer.AddMaterial(4, BuildUrpDBufferAndEmissiveProjectorMaterial(
                new NumericsVector4(0.90f, 0.05f, 0.05f, 0.0f),
                new NumericsVector4(0.95f, 0.50f, 0.50f, 0.0f),
                new NumericsVector4(0.0f, 0.0f, 0.90f, 0.0f),
                new NumericsVector4(0.0f, 0.70f, 0.0f, 1.0f),
                dbSettings));
            renderer.SetUrpDecalProjectors([new Scene3DHdrpDecalProjectorDraw(4, CreateUrpDecalProjectorInfo(NumericsVector3.Zero, new NumericsVector3(1.2f, 1.2f, 1f), NumericsQuaternion.Identity, 180f, 180f, 1u))]);
            var dbFrame = renderer.Render([new(0, 3, 1, NumericsMatrix4x4.CreateScale(3.5f, 3.5f, 1f), 4.0f)], view, projection, eye, size, size, 0f, CancellationToken.None, renderOptions, CreateBasicLighting(dbEnv, eye), near, far);
            AssertValidReadback(dbFrame, size, size);
            Assert.True(renderer.LastUrpDepthPrepassRan, $"[{backend}] Expected URP depth prepass to run for DBuffer decals.");
            Assert.True(renderer.LastFrameUrpDepthNormalsUsedCbRing, $"[{backend}] Expected URP DepthNormals prepass to use CB ring slices for DBuffer decals.");
            byte[] dbPx = (byte[])dbFrame.RgbaPixels.Clone();

            // Screen-Space Decals + DepthNormals + RenderingLayers
            var ssSettings = new Scene3DUrpRendererSettings(0, DecalTechnique: 2, DBufferSurfaceData: 0, DecalLayers: true, 2, 100f, false, 0f, 0.35f, 0f, true, true, false);
            var ssEnv = new Scene3DEnvironmentInfo { ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal, UrpSettings = ssSettings };
            renderer.AddMaterial(5, BuildUrpDepthNormalsOpaqueMaterial(new NumericsVector4(0.10f, 0.78f, 0.14f, 1f), new NumericsVector3(0f, 0f, 1f), ssSettings, writeRenderingLayers: true));
            renderer.AddMaterial(6, BuildUrpScreenSpaceProjectorMaterial(new NumericsVector4(0.95f, 0.05f, 0.90f, 1.0f), ssSettings));
            renderer.SetUrpDecalProjectors([new Scene3DHdrpDecalProjectorDraw(6, CreateUrpDecalProjectorInfo(NumericsVector3.Zero, new NumericsVector3(2.8f, 2.4f, 1.5f), NumericsQuaternion.Identity, 30f, 60f, 1u))]);
            Scene3DShaderDraw[] ssDraws =
            [
                new(0, 5, 1, NumericsMatrix4x4.CreateScale(0.9f, 0.6f, 1f) * NumericsMatrix4x4.CreateTranslation(-0.9f, 0.5f, 0f), 4.0f, RenderingLayerMask: 1u),
                new(1, 5, 1, NumericsMatrix4x4.CreateScale(0.9f, 0.6f, 1f) * NumericsMatrix4x4.CreateTranslation(0.9f, -0.5f, 0f), 4.0f, RenderingLayerMask: 2u)
            ];
            var ssFrame = renderer.Render(ssDraws, view, projection, eye, size, size, 0f, CancellationToken.None, renderOptions, CreateBasicLighting(ssEnv, eye), near, far);
            AssertValidReadback(ssFrame, size, size, minDraws: 2);
            Assert.True(renderer.LastFrameUrpDepthNormalsUsedCbRing, $"[{backend}] Expected URP DepthNormals prepass to use CB ring slices for ScreenSpace decals.");
            byte[] ssPx = (byte[])ssFrame.RgbaPixels.Clone();

            // SSAO concave corner
            renderer.SetUrpDecalProjectors([]);
            var camPosRh = new NumericsVector3(1.6f, 0f, 4.0f);
            var ssaoViewRh = NumericsMatrix4x4.CreateLookAt(camPosRh, new NumericsVector3(0.4f, 0f, 0f), NumericsVector3.UnitY);
            var ssaoProjRh = NumericsMatrix4x4.CreatePerspectiveFieldOfView(50f * MathF.PI / 180f, 1f, 0.2f, 50f);
            var (ssaoView, ssaoProj, ssaoEye) = ShaderPreviewRenderer.ConvertSceneCamera(ssaoViewRh, ssaoProjRh, camPosRh);
            var ssaoSettings = new Scene3DUrpRendererSettings(0, 0, 0, false, 0, 100f, SsaoEnabled: true, SsaoIntensity: 2.2f, SsaoRadius: 1.1f, SsaoDirectLightingStrength: 0.5f, true, true, false);
            var ssaoVol = new Scene3DColorVolume(1f, 0f, null, 0f, 0f, 0f, Scene3DTonemapping.None) { ColorFilter = NumericsVector3.One };
            var ssaoEnv = new Scene3DEnvironmentInfo
            {
                ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
                UrpSettings = ssaoSettings,
                CameraVolumes = new Scene3DCameraVolumeStack(true, AllLayersGrading, [ssaoVol])
            };
            renderer.AddMaterial(7, BuildUrpSsaoDisplayMaterial(ssaoSettings));
            Scene3DShaderDraw[] ssaoDraws =
            [
                new(0, 7, 1, NumericsMatrix4x4.CreateScale(3.0f, 3.0f, 1f), 4.0f),
                new(1, 7, 1, NumericsMatrix4x4.CreateScale(1.5f, 3.0f, 1f) * NumericsMatrix4x4.CreateRotationY(MathF.PI * 0.5f) * NumericsMatrix4x4.CreateTranslation(0f, 0f, 1.5f), 3.0f)
            ];
            var ssaoFrame = renderer.Render(ssaoDraws, ssaoView, ssaoProj, ssaoEye, size, size, 0f, CancellationToken.None, renderOptions, CreateBasicLighting(ssaoEnv, ssaoEye), 0.2f, 50f);
            AssertValidReadback(ssaoFrame, size, size, minDraws: 2);
            Assert.True(renderer.LastUrpDepthPrepassRan, $"[{backend}] Expected URP DepthNormals prepass to run for SSAO.");
            byte[] ssaoPx = (byte[])ssaoFrame.RgbaPixels.Clone();

            // Forward+ clustering & ProbeAtlas
            var fpSettings = new Scene3DUrpRendererSettings(2, 0, 0, false, 0, 100f, false, 0f, 0.35f, 0f, true, true, ReflectionProbeAtlas: true);
            var fpEnv = new Scene3DEnvironmentInfo { ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal, UrpSettings = fpSettings };
            renderer.AddMaterial(8, BuildUrpForwardPlusProbeAndLightTestMaterial(fpSettings));
            renderer.SetReflectionProbes(
            [
                new Scene3DReflectionProbeGpuEntry(NumericsVector3.Zero, new NumericsVector3(-10f, -10f, -10f), new NumericsVector3(10f, 10f, 10f), 1f, 0f, true, 1, false, CreateSolidCubemapRgba8(25, 45, 240, 255), TextureFormat.RGBA32),
                new Scene3DReflectionProbeGpuEntry(NumericsVector3.Zero, new NumericsVector3(-2f, -2f, -2f), new NumericsVector3(2f, 2f, 2f), 1f, 0f, true, 1, false, CreateSolidCubemapRgba8(240, 30, 30, 255), TextureFormat.RGBA32),
                new Scene3DReflectionProbeGpuEntry(new NumericsVector3(25f, 0f, 0f), new NumericsVector3(20f, -5f, -5f), new NumericsVector3(30f, 5f, 5f), 1f, 0f, true, 0, false, CreateSolidCubemapRgba8(230, 220, 20, 255), TextureFormat.RGBA32)
            ]);
            var fpLights = new List<Scene3DLightInfo>
            {
                new("Sun", LightType.Directional, new NumericsVector3(0f, 0f, -1f), NumericsVector3.One, 0.5f, 0f, true),
                new("CenterGreenPoint", LightType.Point, new NumericsVector3(0f, 0f, 0.5f), new NumericsVector3(0f, 1f, 0f), 2.5f, 4f, true)
            };
            for (int i = 0; i < 9; i++)
            {
                fpLights.Add(new Scene3DLightInfo($"FarPoint{i}", LightType.Point, new NumericsVector3(30f + i * 3f, 0f, 0f), new NumericsVector3(0.1f, 0.1f, 1.0f), 1f, 2f, true));
            }
            var fpLighting = Scene3DSceneBuilder.ComputeEffectiveLighting(Scene3DSceneBuilder.FinalizeSceneLights(fpLights, fpEnv), true, fpEnv, eye);
            var fpFrame = renderer.Render([new(0, 8, 1, NumericsMatrix4x4.CreateScale(1.8f, 1.8f, 1f), 4.0f)], view, projection, eye, size, size, 0f, CancellationToken.None, renderOptions, fpLighting, near, far);
            AssertValidReadback(fpFrame, size, size);
            Assert.True(renderer.LastFrameDynamicAdditionalLightsUploadCount > 0, $"[{backend}] Expected Forward+ additional lights buffer upload.");
            Assert.True(renderer.LastFrameForwardPlusUploadCount > 0, $"[{backend}] Expected Forward+ cluster buffer upload.");
            byte[] fpPx = (byte[])fpFrame.RgbaPixels.Clone();

            return (postPx, dbPx, ssPx, ssaoPx, fpPx);
        }

        var d11 = CaptureAll(ShaderPreviewBackendKind.Direct3D11, out long d11Luid);
        var d12 = CaptureAll(ShaderPreviewBackendKind.Direct3D12, out long d12Luid);
        Assert.NotEqual(0L, d11Luid);
        Assert.NotEqual(0L, d12Luid);

        void AssertParity(string label, byte[] refPx, byte[] actPx)
        {
            var refImg = new VisualImageBuffer(96, 96, refPx);
            var actImg = new VisualImageBuffer(96, 96, actPx);
            var (metrics, _, _, _) = VisualImageMetrics.Compare(refImg, actImg);
            _output.WriteLine($"[URP DX11 vs DX12 {label}] SSIM={metrics.Ssim:F5}, MAE={metrics.MaeRgb:F3}, RMSE={metrics.RmseRgb:F3}");
            Assert.True(metrics.Ssim >= 0.98, $"URP {label}: Direct3D12 vs Direct3D11 SSIM dropped to {metrics.Ssim:F5} (MAE={metrics.MaeRgb:F3}).");
            Assert.True(metrics.MaeRgb <= 2.5, $"URP {label}: Direct3D12 vs Direct3D11 MAE exceeded threshold ({metrics.MaeRgb:F3}).");
        }

        AssertParity("PostFX", d11.PostFx, d12.PostFx);
        AssertParity("DBufferAndEmissive", d11.DBuffer, d12.DBuffer);
        AssertParity("ScreenSpaceDecal", d11.ScreenSpaceDecal, d12.ScreenSpaceDecal);
        AssertParity("SSAO", d11.Ssao, d12.Ssao);
        AssertParity("ForwardPlus", d11.ForwardPlus, d12.ForwardPlus);
    }

    // Synthetic URP materials and scene builders.

    private static ShaderPreviewScene BuildUrpUnlitColorMaterial(string name, NumericsVector4 color) =>
        BuildSimpleUnlitMaterial(name, RenderPipelineKind.Urp, color);

    private static ShaderPreviewScene BuildSimpleUnlitMaterial(string name, RenderPipelineKind pipeline, NumericsVector4 color)
    {
        var vsStage = UrpDxbc.BuildWorldTransformVsStage();
        var psStage = new ShaderPreviewStage(UrpDxbc.BuildSolidColorPs(color), [], []);
        var state = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true, Blend = false };
        string lightMode = pipeline == RenderPipelineKind.Urp ? "UniversalForward" : pipeline == RenderPipelineKind.Hdrp ? "ForwardOnly" : "ForwardBase";
        var pass = new LegacyShaderPreviewPass(name, "Main", lightMode, [], state, vsStage, psStage);
        var draw = new ShaderPreviewDraw(pass, new ShaderPreviewLight(new NumericsVector3(0f, 0f, -1f), NumericsVector3.One));
        return new ShaderPreviewScene(
            name, ShaderPreviewGeometry.Plane, IsAnimated: false, [draw],
            AmbientLinear: new NumericsVector3(0.2f, 0.2f, 0.2f),
            Lights: [], Values: new Dictionary<string, NumericsVector4>(),
            Textures: new Dictionary<string, ShaderPreviewTexture>(),
            UnusedMaterialKeywords: [], BuiltInLightingPass.None, ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal))
        {
            UniversalPipeline = pipeline == RenderPipelineKind.Urp,
            PipelineKind = pipeline,
            PipelineProvider = pipeline == RenderPipelineKind.Urp ? UrpRenderPipelineProvider.Instance
                : pipeline == RenderPipelineKind.Hdrp ? HdrpRenderPipelineProvider.Instance : null
        };
    }

    private static ShaderPreviewScene BuildUrpDBufferReceiverMaterial(
        NumericsVector4 baseColor,
        NumericsVector3 worldNormal,
        Scene3DUrpRendererSettings urpSettings)
    {
        var vsStage = UrpDxbc.BuildWorldTransformVsStage();
        var state = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true, Blend = false };

        var dnPs = new ShaderPreviewStage(UrpDxbc.BuildUrpDepthNormalsPs(worldNormal, writeRenderingLayers: false), [], []);
        var dnPass = new LegacyShaderPreviewPass("Synthetic/UrpDBufferReceiver", "DepthNormals", "DepthNormals", [], state, vsStage, dnPs);
        var dnDraw = new ShaderPreviewDraw(dnPass, new ShaderPreviewLight(new NumericsVector3(0f, 0f, -1f), NumericsVector3.One));

        var fwdPs = UrpDxbc.BuildUrpDBufferMrt3SamplePsStage(baseColor);
        var fwdPass = new LegacyShaderPreviewPass("Synthetic/UrpDBufferReceiver", "ForwardLit", "UniversalForward", ["_DBUFFER_MRT3"], state, vsStage, fwdPs);
        var fwdDraw = new ShaderPreviewDraw(fwdPass, new ShaderPreviewLight(new NumericsVector3(0f, 0f, -1f), NumericsVector3.One));

        return new ShaderPreviewScene(
            "Synthetic/UrpDBufferReceiver", ShaderPreviewGeometry.Plane, IsAnimated: false, [fwdDraw],
            AmbientLinear: new NumericsVector3(0.2f, 0.2f, 0.2f),
            Lights: [], Values: new Dictionary<string, NumericsVector4>(),
            Textures: new Dictionary<string, ShaderPreviewTexture>(),
            UnusedMaterialKeywords: [], BuiltInLightingPass.None, ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal))
        {
            UniversalPipeline = true,
            PipelineKind = RenderPipelineKind.Urp,
            PipelineProvider = UrpRenderPipelineProvider.Instance,
            UrpSettings = urpSettings,
            UrpDepthNormalsDraw = dnDraw
        };
    }

    private static ShaderPreviewScene BuildUrpDBufferAndEmissiveProjectorMaterial(
        NumericsVector4 dbuffer0Albedo,
        NumericsVector4 dbuffer1Normal,
        NumericsVector4 dbuffer2Maos,
        NumericsVector4 emissiveAdd,
        Scene3DUrpRendererSettings urpSettings)
    {
        var vsStage = UrpDxbc.BuildWorldTransformVsStage();
        var dbState = new ShaderPreviewState
        {
            Cull = ShaderPreviewCull.Off,
            ZTest = ShaderPreviewDepth.Always,
            ZWrite = false,
            Blend = false
        };
        var dbPs = new ShaderPreviewStage(UrpDxbc.BuildUrpDBufferMrt3WriterPs(dbuffer0Albedo, dbuffer1Normal, dbuffer2Maos), [], []);
        var dbPass = new LegacyShaderPreviewPass("Shader Graphs/UrpDecalDBuffer", "DBufferProjector", "DBufferProjector", ["_DBUFFER_MRT3"], dbState, vsStage, dbPs);
        var dbDraw = new ShaderPreviewDraw(dbPass, new ShaderPreviewLight(new NumericsVector3(0f, 0f, -1f), NumericsVector3.One));

        var emState = new ShaderPreviewState
        {
            Cull = ShaderPreviewCull.Off,
            ZTest = ShaderPreviewDepth.Always,
            ZWrite = false,
            Blend = true,
            Source = ShaderPreviewBlend.One,
            Destination = ShaderPreviewBlend.One,
            SourceAlpha = ShaderPreviewBlend.Zero,
            DestinationAlpha = ShaderPreviewBlend.One,
            Operation = ShaderPreviewBlendOp.Add,
            AlphaOperation = ShaderPreviewBlendOp.Add
        };
        var emPs = new ShaderPreviewStage(UrpDxbc.BuildSolidColorPs(emissiveAdd), [], []);
        var emPass = new LegacyShaderPreviewPass("Shader Graphs/UrpDecalDBuffer", "DecalProjectorForwardEmissive", "DecalProjectorForwardEmissive", [], emState, vsStage, emPs);
        var emDraw = new ShaderPreviewDraw(emPass, new ShaderPreviewLight(new NumericsVector3(0f, 0f, -1f), NumericsVector3.One));

        return new ShaderPreviewScene(
            "Shader Graphs/UrpDecalDBuffer", ShaderPreviewGeometry.Plane, IsAnimated: false, [dbDraw],
            AmbientLinear: NumericsVector3.Zero, Lights: [],
            Values: new Dictionary<string, NumericsVector4>(),
            Textures: new Dictionary<string, ShaderPreviewTexture>(),
            UnusedMaterialKeywords: [], BuiltInLightingPass.None, ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal))
        {
            UniversalPipeline = true,
            PipelineKind = RenderPipelineKind.Urp,
            PipelineProvider = UrpRenderPipelineProvider.Instance,
            UrpSettings = urpSettings,
            UrpDecalEmissiveDraw = emDraw
        };
    }

    internal static ShaderPreviewScene BuildUrpDepthNormalsOpaqueMaterial(
        NumericsVector4 baseColor,
        NumericsVector3 worldNormal,
        Scene3DUrpRendererSettings urpSettings,
        bool writeRenderingLayers)
    {
        var vsStage = UrpDxbc.BuildWorldTransformVsStage();
        var state = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true, Blend = false };

        var dnPs = writeRenderingLayers
            ? UrpDxbc.BuildUrpDepthNormalsWithLayersPsStage(worldNormal)
            : new ShaderPreviewStage(UrpDxbc.BuildUrpDepthNormalsPs(worldNormal, writeRenderingLayers: false), [], []);
        string[] dnKeywords = writeRenderingLayers ? ["_WRITE_RENDERING_LAYERS"] : [];
        var dnPass = new LegacyShaderPreviewPass("Synthetic/UrpScreenSpaceReceiver", "DepthNormals", "DepthNormals", dnKeywords, state, vsStage, dnPs);
        var dnDraw = new ShaderPreviewDraw(dnPass, new ShaderPreviewLight(new NumericsVector3(0f, 0f, -1f), NumericsVector3.One));

        var fwdPs = new ShaderPreviewStage(UrpDxbc.BuildSolidColorPs(baseColor), [], []);
        var fwdPass = new LegacyShaderPreviewPass("Synthetic/UrpScreenSpaceReceiver", "ForwardLit", "UniversalForward", [], state, vsStage, fwdPs);
        var fwdDraw = new ShaderPreviewDraw(fwdPass, new ShaderPreviewLight(new NumericsVector3(0f, 0f, -1f), NumericsVector3.One));

        return new ShaderPreviewScene(
            "Synthetic/UrpScreenSpaceReceiver", ShaderPreviewGeometry.Plane, IsAnimated: false, [fwdDraw],
            AmbientLinear: new NumericsVector3(0.2f, 0.2f, 0.2f), Lights: [],
            Values: new Dictionary<string, NumericsVector4>(),
            Textures: new Dictionary<string, ShaderPreviewTexture>(),
            UnusedMaterialKeywords: [], BuiltInLightingPass.None, ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal))
        {
            UniversalPipeline = true,
            PipelineKind = RenderPipelineKind.Urp,
            PipelineProvider = UrpRenderPipelineProvider.Instance,
            UrpSettings = urpSettings,
            UrpDepthNormalsDraw = dnDraw
        };
    }

    private static ShaderPreviewScene BuildUrpScreenSpaceProjectorMaterial(
        NumericsVector4 decalColor,
        Scene3DUrpRendererSettings urpSettings)
    {
        var vsStage = UrpDxbc.BuildWorldTransformVsStage();
        var state = new ShaderPreviewState
        {
            Cull = ShaderPreviewCull.Off,
            ZTest = ShaderPreviewDepth.Always,
            ZWrite = false,
            Blend = true,
            Source = ShaderPreviewBlend.SrcAlpha,
            Destination = ShaderPreviewBlend.OneMinusSrcAlpha,
            SourceAlpha = ShaderPreviewBlend.Zero,
            DestinationAlpha = ShaderPreviewBlend.One,
            Operation = ShaderPreviewBlendOp.Add,
            AlphaOperation = ShaderPreviewBlendOp.Add
        };
        var psStage = UrpDxbc.BuildUrpScreenSpaceDecalPsStage(decalColor);
        var pass = new LegacyShaderPreviewPass("Shader Graphs/UrpDecalScreenSpace", "DecalScreenSpaceProjector", "DecalScreenSpaceProjector", ["_DECAL_LAYERS", "_DECAL_NORMAL_BLEND_HIGH"], state, vsStage, psStage);
        var draw = new ShaderPreviewDraw(pass, new ShaderPreviewLight(new NumericsVector3(0f, 0f, -1f), NumericsVector3.One));

        return new ShaderPreviewScene(
            "Shader Graphs/UrpDecalScreenSpace", ShaderPreviewGeometry.Plane, IsAnimated: false, [draw],
            AmbientLinear: NumericsVector3.Zero, Lights: [],
            Values: new Dictionary<string, NumericsVector4>(),
            Textures: new Dictionary<string, ShaderPreviewTexture>(),
            UnusedMaterialKeywords: [], BuiltInLightingPass.None, ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal) { "_CameraDepthTexture" })
        {
            UniversalPipeline = true,
            PipelineKind = RenderPipelineKind.Urp,
            PipelineProvider = UrpRenderPipelineProvider.Instance,
            UrpSettings = urpSettings
        };
    }

    internal static ShaderPreviewScene BuildUrpSsaoDisplayMaterial(Scene3DUrpRendererSettings urpSettings)
    {
        var vsStage = UrpDxbc.BuildWorldTransformVsStage();
        var state = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true, Blend = false };

        var dnPs = new ShaderPreviewStage(UrpDxbc.BuildUrpDepthNormalsPs(new NumericsVector3(0f, 0f, 1f), false), [], []);
        var dnPass = new LegacyShaderPreviewPass("Synthetic/UrpSsaoDisplay", "DepthNormals", "DepthNormals", [], state, vsStage, dnPs);
        var dnDraw = new ShaderPreviewDraw(dnPass, new ShaderPreviewLight(new NumericsVector3(0f, 0f, -1f), NumericsVector3.One));

        var fwdPs = UrpDxbc.BuildUrpSsaoDisplayPsStage();
        var fwdPass = new LegacyShaderPreviewPass("Synthetic/UrpSsaoDisplay", "ForwardLit", "UniversalForward", ["_SCREEN_SPACE_OCCLUSION"], state, vsStage, fwdPs);
        var fwdDraw = new ShaderPreviewDraw(fwdPass, new ShaderPreviewLight(new NumericsVector3(0f, 0f, -1f), NumericsVector3.One));

        return new ShaderPreviewScene(
            "Synthetic/UrpSsaoDisplay", ShaderPreviewGeometry.Plane, IsAnimated: false, [fwdDraw],
            AmbientLinear: NumericsVector3.Zero, Lights: [],
            Values: new Dictionary<string, NumericsVector4>(),
            Textures: new Dictionary<string, ShaderPreviewTexture>(),
            UnusedMaterialKeywords: [], BuiltInLightingPass.None, ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal))
        {
            UniversalPipeline = true,
            PipelineKind = RenderPipelineKind.Urp,
            PipelineProvider = UrpRenderPipelineProvider.Instance,
            UrpSettings = urpSettings,
            UrpDepthNormalsDraw = dnDraw
        };
    }

    private static ShaderPreviewScene BuildUrpForwardPlusProbeAndLightTestMaterial(Scene3DUrpRendererSettings urpSettings)
    {
        var vsStage = UrpDxbc.BuildWorldTransformVsStage();
        var state = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true, Blend = false };
        var psStage = UrpDxbc.BuildUrpForwardPlusProbeAndLightPsStage();
        var pass = new LegacyShaderPreviewPass("Synthetic/UrpForwardPlusTest", "ForwardLit", "UniversalForward", ["_FORWARD_PLUS", "_ADDITIONAL_LIGHTS"], state, vsStage, psStage);
        var draw = new ShaderPreviewDraw(pass, new ShaderPreviewLight(new NumericsVector3(0f, 0f, -1f), NumericsVector3.One));

        var fallbackAtlas = SoftUniformDefaults.CreateSolid2D([0, 0, 0, 255]);
        return new ShaderPreviewScene(
            "Synthetic/UrpForwardPlusTest", ShaderPreviewGeometry.Plane, IsAnimated: false, [draw],
            AmbientLinear: NumericsVector3.Zero, Lights: [],
            Values: new Dictionary<string, NumericsVector4>(),
            Textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal) { ["urp_ReflProbes_Atlas"] = fallbackAtlas },
            UnusedMaterialKeywords: [], BuiltInLightingPass.None, ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal))
        {
            UniversalPipeline = true,
            PipelineKind = RenderPipelineKind.Urp,
            PipelineProvider = UrpRenderPipelineProvider.Instance,
            UrpSettings = urpSettings
        };
    }

    private static ShaderPreviewScene BuildUrpDualSpecCubeMaterial(Scene3DUrpRendererSettings urpSettings)
    {
        var vsStage = UrpDxbc.BuildWorldTransformVsStage();
        var state = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true, Blend = false };
        var psStage = UrpDxbc.BuildUrpDualSpecCubePsStage();
        var pass = new LegacyShaderPreviewPass("Synthetic/UrpDualSpecCube", "ForwardLit", "UniversalForward", ["_REFLECTION_PROBE_BLENDING", "_REFLECTION_PROBE_BOX_PROJECTION"], state, vsStage, psStage);
        var draw = new ShaderPreviewDraw(pass, new ShaderPreviewLight(new NumericsVector3(0f, 0f, -1f), NumericsVector3.One));

        var fallbackCube = CreateSolidCubemapRgba8(0, 0, 0, 255);
        return new ShaderPreviewScene(
            "Synthetic/UrpDualSpecCube", ShaderPreviewGeometry.Plane, IsAnimated: false, [draw],
            AmbientLinear: NumericsVector3.Zero, Lights: [],
            Values: new Dictionary<string, NumericsVector4>(),
            Textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal)
            {
                ["unity_SpecCube0"] = fallbackCube,
                ["unity_SpecCube1"] = fallbackCube
            },
            UnusedMaterialKeywords: [], BuiltInLightingPass.None, ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal))
        {
            UniversalPipeline = true,
            PipelineKind = RenderPipelineKind.Urp,
            PipelineProvider = UrpRenderPipelineProvider.Instance,
            UrpSettings = urpSettings
        };
    }

    // Geometry, camera, and pixel helpers.

    private readonly record struct Rgba8(byte R, byte G, byte B, byte A);

    private static (NumericsMatrix4x4 View, NumericsMatrix4x4 Projection, NumericsVector3 Eye, float Near, float Far) CreateFrontCamera(float distance)
    {
        var camera = new FreeFlyCameraState
        {
            Position = new NumericsVector3(0f, 0f, distance),
            PitchRadians = 0f,
            YawRadians = MathF.PI,
            NearPlane = 0.2f,
            FarPlane = 50f
        };
        var (view, projection, eye) = ShaderPreviewRenderer.ConvertSceneCamera(
            camera.ComputeViewMatrix(),
            camera.ComputeProjectionMatrix(1f),
            camera.Position);
        return (view, projection, eye, camera.NearPlane, camera.FarPlane);
    }

    internal static Scene3DEffectiveLighting CreateBasicLighting(Scene3DEnvironmentInfo env, NumericsVector3 eye)
    {
        var sun = new Scene3DLightInfo("Sun", LightType.Directional, new NumericsVector3(0f, 0f, -1f), NumericsVector3.One, 1.5f, 0f, true);
        return Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([sun], env), true, env, eye);
    }

    private static Scene3DHdrpDecalProjectorInfo CreateUrpDecalProjectorInfo(
        NumericsVector3 centerLH,
        NumericsVector3 size,
        NumericsQuaternion rotationLH,
        float startAngleFade,
        float endAngleFade,
        uint decalLayerMask)
    {
        var scale = NumericsMatrix4x4.CreateScale(size);
        var rot = NumericsMatrix4x4.CreateFromQuaternion(rotationLH);
        var trans = NumericsMatrix4x4.CreateTranslation(centerLH);
        var decalToWorldLH = scale * rot * trans;
        var halfSize = size * 0.5f;
        float radius = halfSize.Length();
        return new Scene3DHdrpDecalProjectorInfo(
            Name: "TestUrpDecalProjector",
            GameObjectPathId: 1000,
            Layer: 0,
            MaterialName: "SyntheticUrpDecal",
            MaterialSourceFileName: "synthetic",
            MaterialOriginalPath: null,
            MaterialPathId: 1001,
            DecalToWorldLH: decalToWorldLH,
            ResolvedRotationLH: rotationLH,
            WorldBoundsMinLH: centerLH - halfSize,
            WorldBoundsMaxLH: centerLH + halfSize,
            BoundingCenterLH: centerLH,
            BoundingRadius: radius,
            DrawDistance: 100f,
            FadeScale: 0.9f,
            StartAngleFade: startAngleFade,
            EndAngleFade: endAngleFade,
            UVScale: NumericsVector2.One,
            UVBias: NumericsVector2.Zero,
            FadeFactor: 1f,
            DecalLayerMask: decalLayerMask,
            AffectsTransparency: false,
            ScaleMode: 0,
            Size: size,
            Offset: NumericsVector3.Zero,
            SourceFileName: "synthetic");
    }

    internal static void AddUnitQuadMesh(ShaderPreviewRenderer.SceneRenderer renderer, int meshKey)
    {
        ShaderPreviewRenderer.Vertex[] vertices =
        [
            new(new(-1f, -1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(0f, 0f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new( 1f, -1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(1f, 0f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new( 1f,  1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(1f, 1f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new(-1f,  1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(0f, 1f, 0f, 0f), BlendWeights: NumericsVector4.UnitX)
        ];
        uint[] indices = [0, 1, 2, 0, 2, 3];
        renderer.AddMesh(meshKey, vertices, indices);
    }

    private static ShaderPreviewTexture CreateSolidCubemapRgba8(byte r, byte g, byte b, byte a, int faceSize = 4)
    {
        int faceBytes = faceSize * faceSize * 4;
        var pixels = new byte[faceBytes * 6];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i + 0] = r;
            pixels[i + 1] = g;
            pixels[i + 2] = b;
            pixels[i + 3] = a;
        }
        return new ShaderPreviewTexture(
            Width: faceSize, Height: faceSize, MipCount: 1,
            Format: PreviewTextureFormat.Rgba8Unorm, BytesPerBlock: 4, BlockCompressed: false,
            Pixels: pixels, Filter: 1, Wrap: 1, Anisotropy: 1, MipBias: 0f, ArraySize: 6,
            Dimension: ShaderPreviewTextureDimension.Cube, Srgb: false);
    }

    private static (int X, int Y) ProjectWorldToPixel(NumericsVector3 worldLH, NumericsMatrix4x4 view, NumericsMatrix4x4 projection, int width, int height)
    {
        var clip = NumericsVector4.Transform(new NumericsVector4(worldLH, 1f), view * projection);
        float ndcX = clip.X / clip.W;
        float ndcY = clip.Y / clip.W;
        int x = Math.Clamp((int)MathF.Round((ndcX * 0.5f + 0.5f) * (width - 1)), 0, width - 1);
        int y = Math.Clamp((int)MathF.Round((0.5f - ndcY * 0.5f) * (height - 1)), 0, height - 1);
        return (x, y);
    }

    private static Rgba8 ReadPixel(byte[] rgba, int width, int x, int y)
    {
        int o = (y * width + x) * 4;
        return new Rgba8(rgba[o], rgba[o + 1], rgba[o + 2], rgba[o + 3]);
    }

    private static int CountDifferingPixels(byte[] a, byte[] b)
    {
        int diff = 0;
        for (int i = 0; i < a.Length; i += 4)
        {
            if (a[i] != b[i] || a[i + 1] != b[i + 1] || a[i + 2] != b[i + 2] || a[i + 3] != b[i + 3])
            {
                diff++;
            }
        }
        return diff;
    }

    // Minimal SM 5.0 DXBC assembler for URP synthetic GPU tests.

    private static class UrpDxbc
    {
        private readonly record struct SigSpec(string Name, uint Index, DxbcSystemValue Sv, DxbcComponentType CompType, uint Register, byte Mask);

        private static uint FloatBits(float f) => BitConverter.SingleToUInt32Bits(f);

        public static ShaderPreviewStage BuildWorldTransformVsStage()
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 8)]);
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclOutputSiv, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position]);
            EmitInst(body, DxbcOpcode.DclTemps, 0, [2u]);

            // r0 = mul(v0, unity_ObjectToWorld)
            EmitMatrixTransformFromInput(body, 0, 0, 0, 0);
            // r1 = mul(r0, unity_MatrixVP); o0 = r1 (DXBC output registers are write-only; reading o0 crashes WARP)
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrcSelect(DxbcOperandType.Temp, 0, 0), OpCbSrc(0, 4)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrcSelect(DxbcOperandType.Temp, 0, 1), OpCbSrc(0, 5), OpSrc(DxbcOperandType.Temp, 1)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrcSelect(DxbcOperandType.Temp, 0, 2), OpCbSrc(0, 6), OpSrc(DxbcOperandType.Temp, 1)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrcSelect(DxbcOperandType.Temp, 0, 3), OpCbSrc(0, 7), OpSrc(DxbcOperandType.Temp, 1)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Temp, 1)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);

            var bytecode = Assemble(DxbcShaderStage.Vertex, 5, 0,
                [new("POSITION", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 0, 0xF)],
                [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                body);
            return new ShaderPreviewStage(
                bytecode,
                [
                    new ShaderPreviewBuffer("UnityPerDraw", Slot: 0, Size: 128,
                    [
                        new("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
                        new("unity_MatrixVP", 0, 4, 4, true, 1, 64)
                    ])
                ],
                []);
        }

        public static byte[] BuildSolidColorPs(NumericsVector4 color)
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF),
                OpImm4(FloatBits(color.X), FloatBits(color.Y), FloatBits(color.Z), FloatBits(color.W))]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0,
                [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                [new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)],
                body);
        }

        public static byte[] BuildUrpDepthNormalsPs(NumericsVector3 worldNormal, bool writeRenderingLayers)
        {
            var outputs = new List<SigSpec> { new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF) };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            if (writeRenderingLayers)
            {
                outputs.Add(new("SV_Target", 1, DxbcSystemValue.Target, DxbcComponentType.Float32, 1, 0xF));
                EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 1, 0xF)]);
            }
            var n = NumericsVector3.Normalize(worldNormal);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF),
                OpImm4(FloatBits(n.X), FloatBits(n.Y), FloatBits(n.Z), FloatBits(0f))]);
            if (writeRenderingLayers)
            {
                EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0xF),
                    OpImm4(FloatBits(1f / 255f), 0u, 0u, FloatBits(1f))]);
            }
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0,
                [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                outputs, body);
        }

        /// <summary>
        /// DepthNormals PS writing worldNormal to SV_Target0 and (unity_RenderingLayer.x / 255.0) to SV_Target1.
        /// </summary>
        public static ShaderPreviewStage BuildUrpDepthNormalsWithLayersPsStage(NumericsVector3 worldNormal)
        {
            var n = NumericsVector3.Normalize(worldNormal);
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 1)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 1, 0xF)]);
            EmitInst(body, DxbcOpcode.DclTemps, 0, [1u]);

            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF),
                OpImm4(FloatBits(n.X), FloatBits(n.Y), FloatBits(n.Z), 0u)]);
            // r0.x = (float)(asuint(unity_RenderingLayer.x) & 0xFF) / 255.0
            EmitInst(body, DxbcOpcode.And, 0, [OpReg(DxbcOperandType.Temp, 0, 0x1), OpCbSrcSelect(0, 0, 0), OpImm1(0xFFu)]);
            EmitInst(body, DxbcOpcode.UtoF, 0, [OpReg(DxbcOperandType.Temp, 0, 0x1), OpSrcSelect(DxbcOperandType.Temp, 0, 0)]);
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Output, 1, 0x1), OpSrcSelect(DxbcOperandType.Temp, 0, 0), OpImm1(FloatBits(1f / 255f))]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0xE), OpImm4(0u, 0u, 0u, FloatBits(1f))]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);

            var bytecode = Assemble(DxbcShaderStage.Pixel, 5, 0,
                [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                [
                    new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF),
                    new("SV_Target", 1, DxbcSystemValue.Target, DxbcComponentType.Float32, 1, 0xF)
                ],
                body);
            return new ShaderPreviewStage(
                bytecode,
                [new ShaderPreviewBuffer("UnityPerDraw", Slot: 0, Size: 16, [new("unity_RenderingLayer", Type: 5, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 0)])],
                []);
        }

        /// <summary>
        /// Writes 3 DBuffer render targets (MRT0 albedo, MRT1 normal, MRT2 MAOS).
        /// </summary>
        public static byte[] BuildUrpDBufferMrt3WriterPs(NumericsVector4 rt0, NumericsVector4 rt1, NumericsVector4 rt2)
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 1, 0xF)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 2, 0xF)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpImm4(FloatBits(rt0.X), FloatBits(rt0.Y), FloatBits(rt0.Z), FloatBits(rt0.W))]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0xF), OpImm4(FloatBits(rt1.X), FloatBits(rt1.Y), FloatBits(rt1.Z), FloatBits(rt1.W))]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 2, 0xF), OpImm4(FloatBits(rt2.X), FloatBits(rt2.Y), FloatBits(rt2.Z), FloatBits(rt2.W))]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0,
                [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                [
                    new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF),
                    new("SV_Target", 1, DxbcSystemValue.Target, DxbcComponentType.Float32, 1, 0xF),
                    new("SV_Target", 2, DxbcSystemValue.Target, DxbcComponentType.Float32, 2, 0xF)
                ],
                body);
        }

        /// <summary>
        /// Loads _DBufferTexture0/1/2 at SV_Position.xy and applies baseColor * d0.a + d0.rgb + normal/smoothness modulation from d1 & d2.
        /// </summary>
        public static ShaderPreviewStage BuildUrpDBufferMrt3SamplePsStage(NumericsVector4 baseColor)
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, [OpSimple(DxbcOperandType.Resource, 0), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, [OpSimple(DxbcOperandType.Resource, 1), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, [OpSimple(DxbcOperandType.Resource, 2), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclInputPsSiv, (uint)DxbcInterpolationMode.LinearNoPerspective, [OpReg(DxbcOperandType.Input, 0, 0xF), (uint)DxbcSystemValue.Position]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclTemps, 0, [5u]);

            EmitInst(body, DxbcOpcode.FtoI, 0, [OpReg(DxbcOperandType.Temp, 0, 0x3), OpSrc(DxbcOperandType.Input, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Temp, 0, 0xC), OpImm4(0u, 0u, 0u, 0u)]);

            EmitInst(body, DxbcOpcode.Ld, 0, [OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrc(DxbcOperandType.Temp, 0), OpSrc(DxbcOperandType.Resource, 0)]);
            EmitInst(body, DxbcOpcode.Ld, 0, [OpReg(DxbcOperandType.Temp, 2, 0xF), OpSrc(DxbcOperandType.Temp, 0), OpSrc(DxbcOperandType.Resource, 1)]);
            EmitInst(body, DxbcOpcode.Ld, 0, [OpReg(DxbcOperandType.Temp, 3, 0xF), OpSrc(DxbcOperandType.Temp, 0), OpSrc(DxbcOperandType.Resource, 2)]);

            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, 4, 0x7),
                OpImm4(FloatBits(baseColor.X), FloatBits(baseColor.Y), FloatBits(baseColor.Z), 0u),
                OpSrcSelect(DxbcOperandType.Temp, 1, 3), OpSrc(DxbcOperandType.Temp, 1)]);
            EmitInst(body, DxbcOpcode.Add, 0, [OpReg(DxbcOperandType.Temp, 2, 0x1), OpImm1(FloatBits(1f)), OpSrcSelectNeg(DxbcOperandType.Temp, 2, 3)]);
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 2, 0x1), OpSrcSelect(DxbcOperandType.Temp, 2, 0), OpSrcSelect(DxbcOperandType.Temp, 3, 2)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, 4, 0x1), OpSrcSelect(DxbcOperandType.Temp, 2, 0), OpImm1(FloatBits(0.1f)), OpSrcSelect(DxbcOperandType.Temp, 4, 0)]);

            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0x7), OpSrc(DxbcOperandType.Temp, 4)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0x8), OpImm1(FloatBits(1f))]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);

            return new ShaderPreviewStage(
                Assemble(DxbcShaderStage.Pixel, 5, 0,
                    [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                    [new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)],
                    body),
                [],
                [
                    new("_DBufferTexture0", Slot: 0, SamplerSlot: -1, ShaderPreviewTextureDimension.Texture2D),
                    new("_DBufferTexture1", Slot: 1, SamplerSlot: -1, ShaderPreviewTextureDimension.Texture2D),
                    new("_DBufferTexture2", Slot: 2, SamplerSlot: -1, ShaderPreviewTextureDimension.Texture2D)
                ]);
        }

        /// <summary>
        /// URP Screen-Space Decal PS reading _CameraDepthTexture (t0), _CameraNormalsTexture (t1), _RenderingLayersTexture (t2),
        /// _NormalToWorld (cb0[0..3]), and _DecalLayerMaskFromDecal (cb0[4].x).
        /// Evaluates depth check, rendering layer mask check, and URP squared angle fade:
        /// saturate(angleFadeX + angleFadeY * (1.0 - 2.0 * dot(surfaceNormal, decalZ))).
        /// </summary>
        public static ShaderPreviewStage BuildUrpScreenSpaceDecalPsStage(NumericsVector4 decalColor)
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 5)]);
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, [OpSimple(DxbcOperandType.Resource, 0), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, [OpSimple(DxbcOperandType.Resource, 1), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, [OpSimple(DxbcOperandType.Resource, 2), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclInputPsSiv, (uint)DxbcInterpolationMode.LinearNoPerspective, [OpReg(DxbcOperandType.Input, 0, 0xF), (uint)DxbcSystemValue.Position]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclTemps, 0, [5u]);

            EmitInst(body, DxbcOpcode.FtoI, 0, [OpReg(DxbcOperandType.Temp, 0, 0x3), OpSrc(DxbcOperandType.Input, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Temp, 0, 0xC), OpImm4(0u, 0u, 0u, 0u)]);

            EmitInst(body, DxbcOpcode.Ld, 0, [OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrc(DxbcOperandType.Temp, 0), OpSrc(DxbcOperandType.Resource, 0)]);
            EmitInst(body, DxbcOpcode.Lt, 0, [OpReg(DxbcOperandType.Temp, 1, 0x2), OpImm1(FloatBits(1e-6f)), OpSrcSelect(DxbcOperandType.Temp, 1, 0)]);
            EmitInst(body, DxbcOpcode.And, 0, [OpReg(DxbcOperandType.Temp, 1, 0x2), OpSrcSelect(DxbcOperandType.Temp, 1, 1), OpImm1(FloatBits(1f))]);

            EmitInst(body, DxbcOpcode.Ld, 0, [OpReg(DxbcOperandType.Temp, 2, 0xF), OpSrc(DxbcOperandType.Temp, 0), OpSrc(DxbcOperandType.Resource, 1)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, 3, 0x1), OpSrcSelect(DxbcOperandType.Temp, 2, 2), OpImm1(FloatBits(-2f)), OpImm1(FloatBits(1f))]);
            EmitInst(body, DxbcOpcode.Mad, 1u << 2, [OpReg(DxbcOperandType.Temp, 3, 0x1), OpCbSrcSelect(0, 3, 2), OpSrcSelect(DxbcOperandType.Temp, 3, 0), OpCbSrcSelect(0, 3, 1)]);
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 3, 0x1), OpSrcSelect(DxbcOperandType.Temp, 3, 0), OpCbSrcSelect(0, 3, 0)]);
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 3, 0x1), OpSrcSelect(DxbcOperandType.Temp, 3, 0), OpSrcSelect(DxbcOperandType.Temp, 1, 1)]);

            EmitInst(body, DxbcOpcode.Ld, 0, [OpReg(DxbcOperandType.Temp, 4, 0xF), OpSrc(DxbcOperandType.Temp, 0), OpSrc(DxbcOperandType.Resource, 2)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, 4, 0x1), OpSrcSelect(DxbcOperandType.Temp, 4, 0), OpImm1(FloatBits(255f)), OpImm1(FloatBits(0.5f))]);
            EmitInst(body, DxbcOpcode.FtoU, 0, [OpReg(DxbcOperandType.Temp, 4, 0x1), OpSrcSelect(DxbcOperandType.Temp, 4, 0)]);
            EmitInst(body, DxbcOpcode.And, 0, [OpReg(DxbcOperandType.Temp, 4, 0x1), OpSrcSelect(DxbcOperandType.Temp, 4, 0), OpCbSrcSelect(0, 4, 0)]);
            EmitInst(body, DxbcOpcode.INe, 0, [OpReg(DxbcOperandType.Temp, 4, 0x1), OpSrcSelect(DxbcOperandType.Temp, 4, 0), OpImm1(0u)]);
            EmitInst(body, DxbcOpcode.And, 0, [OpReg(DxbcOperandType.Temp, 4, 0x1), OpSrcSelect(DxbcOperandType.Temp, 4, 0), OpImm1(FloatBits(1f))]);

            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 3, 0x1), OpSrcSelect(DxbcOperandType.Temp, 3, 0), OpSrcSelect(DxbcOperandType.Temp, 4, 0)]);

            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0x7),
                OpImm4(FloatBits(decalColor.X), FloatBits(decalColor.Y), FloatBits(decalColor.Z), 0u)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0x8), OpSrcSelect(DxbcOperandType.Temp, 3, 0)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);

            return new ShaderPreviewStage(
                Assemble(DxbcShaderStage.Pixel, 5, 0,
                    [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                    [new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)],
                    body),
                [
                    new ShaderPreviewBuffer("DecalGlobals", Slot: 0, Size: 80,
                    [
                        new(HdrpRenderPipelineProvider.NormalToWorldUniform, 0, 4, 4, true, 1, 0),
                        new(HdrpRenderPipelineProvider.DecalLayerMaskFromDecalUniform, 5, 1, 1, false, 1, 64)
                    ])
                ],
                [
                    new("_CameraDepthTexture", Slot: 0, SamplerSlot: -1, ShaderPreviewTextureDimension.Texture2D),
                    new("_CameraNormalsTexture", Slot: 1, SamplerSlot: -1, ShaderPreviewTextureDimension.Texture2D),
                    new("_RenderingLayersTexture", Slot: 2, SamplerSlot: -1, ShaderPreviewTextureDimension.Texture2D)
                ]);
        }

        public static ShaderPreviewStage BuildUrpSsaoDisplayPsStage()
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 1)]);
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, [OpSimple(DxbcOperandType.Resource, 0), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclSampler, 0, [OpSimple(DxbcOperandType.Sampler, 0)]);
            EmitInst(body, DxbcOpcode.DclInputPsSiv, (uint)DxbcInterpolationMode.LinearNoPerspective, [OpReg(DxbcOperandType.Input, 0, 0xF), (uint)DxbcSystemValue.Position]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclTemps, 0, [2u]);

            EmitInst(body, DxbcOpcode.Div, 0, [OpReg(DxbcOperandType.Temp, 0, 0x3), OpSrc(DxbcOperandType.Input, 0), OpCbSrc(0, 0)]);
            EmitInst(body, DxbcOpcode.SampleL, 0, [OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrc(DxbcOperandType.Temp, 0), OpSrc(DxbcOperandType.Resource, 0), OpSimple(DxbcOperandType.Sampler, 0), OpImm1(FloatBits(0f))]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0x7), OpSrcSelect(DxbcOperandType.Temp, 1, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0x8), OpImm1(FloatBits(1f))]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);

            return new ShaderPreviewStage(
                Assemble(DxbcShaderStage.Pixel, 5, 0,
                    [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                    [new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)],
                    body),
                [
                    new ShaderPreviewBuffer("UnityPerCamera", Slot: 0, Size: 16,
                    [
                        new("_ScreenParams", 0, 1, 4, false, 1, 0)
                    ])
                ],
                [
                    new("_ScreenSpaceOcclusionTexture", Slot: 0, SamplerSlot: 0, ShaderPreviewTextureDimension.Texture2D)
                ]);
        }

        public static ShaderPreviewStage BuildUrpForwardPlusProbeAndLightPsStage()
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 17)]);
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, [OpSimple(DxbcOperandType.Resource, 0), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclResourceStructured, 0, [OpSimple(DxbcOperandType.Resource, 1), (uint)UrpRenderPipelineProvider.AdditionalLightBufferStride]);
            EmitInst(body, DxbcOpcode.DclResourceStructured, 0, [OpSimple(DxbcOperandType.Resource, 2), 16u]);
            EmitInst(body, DxbcOpcode.DclResourceStructured, 0, [OpSimple(DxbcOperandType.Resource, 3), 16u]);
            EmitInst(body, DxbcOpcode.DclSampler, 0, [OpSimple(DxbcOperandType.Sampler, 0)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclTemps, 0, [5u]);

            // r0.x = saturate(0.5 / urp_ReflProbes_BoxMax[0].w) — NaN if BlendDistance == 0 wasn't clamped!
            EmitInst(body, DxbcOpcode.Div, 1u << 2, [OpReg(DxbcOperandType.Temp, 0, 0x1), OpImm1(FloatBits(0.5f)), OpCbSrcSelect(0, 0, 3)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, 1, 0x3),
                OpCbSrc(0, 8), OpImm4(FloatBits(0.5f), FloatBits(0.5f), 0u, 0u), OpCbSrcSwizzle(0, 8, 0xEEu)]);
            EmitInst(body, DxbcOpcode.SampleL, 0, [OpReg(DxbcOperandType.Temp, 2, 0xF), OpSrc(DxbcOperandType.Temp, 1), OpSrc(DxbcOperandType.Resource, 0), OpSimple(DxbcOperandType.Sampler, 0), OpImm1(FloatBits(0f))]);
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 2, 0x7), OpSrc(DxbcOperandType.Temp, 2), OpSrcSelect(DxbcOperandType.Temp, 0, 0)]);

            EmitInst(body, DxbcOpcode.LdStructured, 0, [OpReg(DxbcOperandType.Temp, 3, 0xF), OpImm1(0u), OpImm1(16u), OpSrc(DxbcOperandType.Resource, 1)]);
            EmitInst(body, DxbcOpcode.LdStructured, 0, [OpReg(DxbcOperandType.Temp, 4, 0xF), OpImm1(0u), OpImm1(0u), OpSrc(DxbcOperandType.Resource, 2)]);
            EmitInst(body, DxbcOpcode.LdStructured, 0, [OpReg(DxbcOperandType.Temp, 4, 0xF), OpImm1(0u), OpImm1(0u), OpSrc(DxbcOperandType.Resource, 3)]);
            EmitInst(body, DxbcOpcode.Mul, 1u << 2, [OpReg(DxbcOperandType.Temp, 4, 0x1), OpCbSrcSelect(0, 16, 0), OpImm1(FloatBits(1000f))]);
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 3, 0x7), OpSrc(DxbcOperandType.Temp, 3), OpSrcSelect(DxbcOperandType.Temp, 4, 0)]);

            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Output, 0, 0x7), OpSrc(DxbcOperandType.Temp, 3), OpImm4(FloatBits(0.4f), FloatBits(0.4f), FloatBits(0.4f), 0u), OpSrc(DxbcOperandType.Temp, 2)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0x8), OpImm1(FloatBits(1f))]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);

            return new ShaderPreviewStage(
                Assemble(DxbcShaderStage.Pixel, 5, 0,
                    [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                    [new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)],
                    body),
                [
                    new ShaderPreviewBuffer("ForwardPlusGlobals", Slot: 0, Size: 272,
                    [
                        new("urp_ReflProbes_BoxMax", 0, 1, 4, false, 8, 0),
                        new("urp_ReflProbes_MipScaleOffset", 0, 1, 4, false, 8, 128),
                        new("_FPParams0", 0, 1, 4, false, 1, 256)
                    ])
                ],
                [
                    new("urp_ReflProbes_Atlas", Slot: 0, SamplerSlot: 0, ShaderPreviewTextureDimension.Texture2D)
                ])
            {
                StructuredBuffers =
                [
                    new ShaderPreviewStructuredBufferBinding("_AdditionalLightsBuffer", Slot: 1),
                    new ShaderPreviewStructuredBufferBinding("urp_ZBinBuffer", Slot: 2),
                    new ShaderPreviewStructuredBufferBinding("urp_TileBuffer", Slot: 3)
                ]
            };
        }

        public static ShaderPreviewStage BuildUrpDualSpecCubePsStage()
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 2)]);
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.TextureCube, [OpSimple(DxbcOperandType.Resource, 0), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.TextureCube, [OpSimple(DxbcOperandType.Resource, 1), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclSampler, 0, [OpSimple(DxbcOperandType.Sampler, 0)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclTemps, 0, [4u]);

            var dir = OpImm4(0u, 0u, FloatBits(1f), 0u);
            EmitInst(body, DxbcOpcode.SampleL, 0, [OpReg(DxbcOperandType.Temp, 0, 0xF), dir, OpSrc(DxbcOperandType.Resource, 0), OpSimple(DxbcOperandType.Sampler, 0), OpImm1(FloatBits(0f))]);
            EmitInst(body, DxbcOpcode.SampleL, 0, [OpReg(DxbcOperandType.Temp, 1, 0xF), dir, OpSrc(DxbcOperandType.Resource, 1), OpSimple(DxbcOperandType.Sampler, 0), OpImm1(FloatBits(0f))]);

            EmitInst(body, DxbcOpcode.Add, 0, [OpReg(DxbcOperandType.Temp, 2, 0x7), OpSrc(DxbcOperandType.Temp, 0), OpSrcNeg(DxbcOperandType.Temp, 1)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, 2, 0x7), OpSrc(DxbcOperandType.Temp, 2), OpCbSrcSelect(0, 0, 3), OpSrc(DxbcOperandType.Temp, 1)]);

            EmitInst(body, DxbcOpcode.Mul, 1u << 2, [OpReg(DxbcOperandType.Temp, 3, 0x1), OpCbSrcSelect(0, 1, 3), OpImm1(FloatBits(20000f))]);
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Output, 0, 0x7), OpSrc(DxbcOperandType.Temp, 2), OpSrcSelect(DxbcOperandType.Temp, 3, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0x8), OpImm1(FloatBits(1f))]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);

            return new ShaderPreviewStage(
                Assemble(DxbcShaderStage.Pixel, 5, 0,
                    [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                    [new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)],
                    body),
                [
                    new ShaderPreviewBuffer("UnityPerDraw", Slot: 0, Size: 32,
                    [
                        new("unity_SpecCube0_BoxMin", 0, 1, 4, false, 1, 0),
                        new("unity_SpecCube0_BoxMax", 0, 1, 4, false, 1, 16)
                    ])
                ],
                [
                    new("unity_SpecCube0", Slot: 0, SamplerSlot: 0, ShaderPreviewTextureDimension.Cube),
                    new("unity_SpecCube1", Slot: 1, SamplerSlot: 0, ShaderPreviewTextureDimension.Cube)
                ]);
        }

        private static void EmitMatrixTransformFromInput(List<uint> body, uint srcInputReg, uint cbSlot, uint cbBaseVec, uint dstTempReg)
        {
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, dstTempReg, 0xF), OpSrcSelect(DxbcOperandType.Input, srcInputReg, 0), OpCbSrc(cbSlot, cbBaseVec + 0)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, dstTempReg, 0xF), OpSrcSelect(DxbcOperandType.Input, srcInputReg, 1), OpCbSrc(cbSlot, cbBaseVec + 1), OpSrc(DxbcOperandType.Temp, dstTempReg)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, dstTempReg, 0xF), OpSrcSelect(DxbcOperandType.Input, srcInputReg, 2), OpCbSrc(cbSlot, cbBaseVec + 2), OpSrc(DxbcOperandType.Temp, dstTempReg)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, dstTempReg, 0xF), OpSrcSelect(DxbcOperandType.Input, srcInputReg, 3), OpCbSrc(cbSlot, cbBaseVec + 3), OpSrc(DxbcOperandType.Temp, dstTempReg)]);
        }

        private static uint[] OpReg(DxbcOperandType type, uint reg, byte mask) =>
            [2u | ((uint)mask << 4) | ((uint)type << 12) | (1u << 20), reg];

        private static uint[] OpSrc(DxbcOperandType type, uint reg) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)type << 12) | (1u << 20), reg];

        private static uint[] OpSrcNeg(DxbcOperandType type, uint reg) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)type << 12) | (1u << 20) | (1u << 31), 0x41u, reg];

        private static uint[] OpSrcSelect(DxbcOperandType type, uint reg, uint lane) =>
            [2u | (2u << 2) | (lane << 4) | ((uint)type << 12) | (1u << 20), reg];

        private static uint[] OpSrcSelectNeg(DxbcOperandType type, uint reg, uint lane) =>
            [2u | (2u << 2) | (lane << 4) | ((uint)type << 12) | (1u << 20) | (1u << 31), 0x41u, reg];

        private static uint[] OpSimple(DxbcOperandType type, uint slot) =>
            [0u | ((uint)type << 12) | (1u << 20), slot];

        private static uint[] OpCb(uint slot, uint vecCount) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)DxbcOperandType.ConstantBuffer << 12) | (2u << 20), slot, vecCount];

        private static uint[] OpCbSrc(uint slot, uint index) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)DxbcOperandType.ConstantBuffer << 12) | (2u << 20), slot, index];

        private static uint[] OpCbSrcSwizzle(uint slot, uint index, uint swizzle) =>
            [2u | (1u << 2) | (swizzle << 4) | ((uint)DxbcOperandType.ConstantBuffer << 12) | (2u << 20), slot, index];

        private static uint[] OpCbSrcSelect(uint slot, uint index, uint lane) =>
            [2u | (2u << 2) | (lane << 4) | ((uint)DxbcOperandType.ConstantBuffer << 12) | (2u << 20), slot, index];

        private static uint[] OpImm1(uint value) =>
            [1u | ((uint)DxbcOperandType.Immediate32 << 12), value];

        private static uint[] OpImm4(uint x, uint y, uint z, uint w) =>
            [2u | ((uint)DxbcOperandType.Immediate32 << 12), x, y, z, w];

        private static void EmitInst(List<uint> body, uint opcode, uint controls, params object[] parts)
        {
            var words = new List<uint> { 0u };
            foreach (var p in parts)
            {
                if (p is uint u) words.Add(u);
                else if (p is uint[] arr) words.AddRange(arr);
            }
            words[0] = (opcode & 0x7FFu) | ((controls & 0x1FFFu) << 11) | ((uint)words.Count << 24);
            body.AddRange(words);
        }

        private static byte[] Assemble(DxbcShaderStage stage, int major, int minor, List<SigSpec> inputs, List<SigSpec> outputs, List<uint> body)
        {
            var chunks = new List<(string FourCc, byte[] Payload)>();
            if (inputs.Count > 0) chunks.Add(("ISGN", BuildSigChunk(inputs, output: false)));
            if (outputs.Count > 0) chunks.Add(("OSGN", BuildSigChunk(outputs, output: true)));

            var shex = new byte[(2 + body.Count) * 4];
            BinaryPrimitives.WriteUInt32LittleEndian(shex.AsSpan(0), ((uint)stage << 16) | ((uint)major << 4) | (uint)minor);
            BinaryPrimitives.WriteUInt32LittleEndian(shex.AsSpan(4), (uint)(2 + body.Count));
            for (int i = 0; i < body.Count; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(shex.AsSpan((2 + i) * 4), body[i]);
            }
            chunks.Add((major >= 5 ? "SHEX" : "SHDR", shex));

            int headerSize = 32 + chunks.Count * 4;
            int totalSize = headerSize + chunks.Sum(c => 8 + c.Payload.Length);
            var result = new byte[totalSize];
            Encoding.ASCII.GetBytes("DXBC", result.AsSpan(0, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(20), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(24), (uint)totalSize);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(28), (uint)chunks.Count);

            int cursor = headerSize;
            for (int i = 0; i < chunks.Count; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(32 + i * 4), (uint)cursor);
                Encoding.ASCII.GetBytes(chunks[i].FourCc, result.AsSpan(cursor, 4));
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(cursor + 4), (uint)chunks[i].Payload.Length);
                chunks[i].Payload.CopyTo(result.AsSpan(cursor + 8));
                cursor += 8 + chunks[i].Payload.Length;
            }
            UrpRenderPipelineProvider.ComputeDxbcChecksum(result, result.AsSpan(4, 16));
            return result;
        }

        private static byte[] BuildSigChunk(List<SigSpec> specs, bool output)
        {
            var stringTable = new List<byte>();
            var offsets = new int[specs.Count];
            int entriesEnd = 8 + specs.Count * 24;
            for (int i = 0; i < specs.Count; i++)
            {
                offsets[i] = entriesEnd + stringTable.Count;
                stringTable.AddRange(Encoding.ASCII.GetBytes(specs[i].Name));
                stringTable.Add(0);
            }
            while ((entriesEnd + stringTable.Count) % 4 != 0) stringTable.Add(0);

            var data = new byte[entriesEnd + stringTable.Count];
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0), (uint)specs.Count);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), 8u);
            for (int i = 0; i < specs.Count; i++)
            {
                int pos = 8 + i * 24;
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 0), (uint)offsets[i]);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 4), specs[i].Index);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 8), (uint)specs[i].Sv);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 12), (uint)specs[i].CompType);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 16), specs[i].Register);
                data[pos + 20] = specs[i].Mask;
                // OSGN marks components never written. ISGN marks components read.
                data[pos + 21] = output ? (byte)(~specs[i].Mask & 0xF) : specs[i].Mask;
            }
            stringTable.CopyTo(data, entriesEnd);
            return data;
        }
    }
}
