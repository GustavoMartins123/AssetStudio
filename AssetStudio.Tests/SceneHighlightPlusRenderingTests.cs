using System;
using System.Collections.Generic;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Vulkan;
using Xunit;
using Mat4 = System.Numerics.Matrix4x4;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class SceneHighlightPlusRenderingTests
{
    public static TheoryData<string> Backends => OperatingSystem.IsWindows()
        ? new() { "dx11", "opengl", "vulkan" }
        : new() { "opengl", "vulkan" };

    [Theory]
    [MemberData(nameof(Backends))]
    public void HighlightPlus_RespectsTargetsSilhouetteVisibilityAndCameraDepth(string backend)
    {
        IShaderPreviewDevice device = backend switch
        {
            "dx11" => new D3D11PreviewDevice(),
            "opengl" => new OpenGlPreviewDevice(),
            "vulkan" => new VulkanPreviewDevice(),
            _ => throw new ArgumentOutOfRangeException(nameof(backend))
        };
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);
        using var context = device.EnterContextScope();
        renderer.SetFallbackMaterial(-1, new FallbackPbrMaterialData(
            new Vec4(0.1f, 0.1f, 0.1f, 1f), Vec4.Zero, new Vec4(1f, 1f, 0f, 0f),
            IsDoubleSided: true, IsUnlit: true));
        ShaderPreviewRenderer.Vertex[] vertices =
        [
            new(new(-0.6f, -0.6f, 0f, 1f), Vec4.UnitZ, Vec4.UnitX, Vec4.One, Vec4.Zero),
            new(new(0.6f, -0.6f, 0f, 1f), Vec4.UnitZ, Vec4.UnitX, Vec4.One, Vec4.UnitX),
            new(new(0f, 0.6f, 0f, 1f), Vec4.UnitZ, Vec4.UnitX, Vec4.One, Vec4.UnitY)
        ];
        renderer.AddMesh(1, vertices, [0, 1, 2]);
        const int width = 192, height = 128, target = 17;
        var camera = new FreeFlyCameraState
        {
            Position = new Vec3(0f, 0f, 4f), NearPlane = 0.1f, FarPlane = 30f, PitchRadians = 0f
        };
        var (view, projection, eye) = ShaderPreviewRenderer.ConvertSceneCamera(
            Mat4.CreateLookAt(camera.Position, Vec3.Zero, Vec3.UnitY),
            camera.ComputeProjectionMatrix((float)width / height), camera.Position);
        Scene3DShaderDraw[] draws =
        [
            new(target, -1, 1, Mat4.CreateTranslation(1f, 0f, 0f), 4f, IsFallbackPbr: true),
            new(42, -1, 1, Mat4.CreateTranslation(-1f, 0f, 0f), 4f, IsFallbackPbr: true)
        ];
        var effect = new Scene3DHighlightEffectInfo
        {
            ConstantWidth = true, Outline = 0.707f, OutlineWidth = 0.2f, OutlineQuality = 3,
            OutlineColor = new Vec4(1, 0, 0, 1)
        };
        var original = Render(null);
        Assert.Equal(width * height, original.Depth.Length);
        var disabled = Render(effect, active: false);
        Assert.Equal(original.HdrRgbaPixels, disabled.HdrRgbaPixels);
        var visible = Render(effect);
        var forced = Render(effect, active: false, preview: true);
        Assert.Equal(visible.HdrRgbaPixels, forced.HdrRgbaPixels);
        Assert.Equal(original.Depth, forced.Depth);
        AssertHighlight(original, visible, color: 0, exteriorOnly: true);

        var glow = effect with
        {
            Outline = 0f, Glow = 0.57f, GlowWidth = 1f, GlowQuality = 3,
            GlowColor = new Vec4(1f, 0f, 0f, 1f),
            GlowPasses = [new(0.1f, 1f, new(0, 1, 0, 1)), new(0.4f, 0.3f, new(0, 1, 0, 1))]
        };
        var glowing = Render(glow);
        AssertHighlight(original, glowing, color: 1, exteriorOnly: true);
        Assert.Equal(original.HdrRgbaPixels, Render(glow with { GlowPasses = [] }).HdrRgbaPixels);
        var overlay = Render(effect with { Outline = 0f, Overlay = 1f, OverlayColor = new Vec4(0, 0, 1, 1) });
        AssertHighlight(original, overlay, color: 2, exteriorOnly: false);
        Assert.Equal(original.HdrRgbaPixels, Render(effect with { OutlineVisibility = 2 }).HdrRgbaPixels);

        // A nearer triangle fully covers the target. Keep the same item and mesh keys
        // to exercise reuse of the previous frame's mask and draw lists.
        draws[1] = draws[1] with
        {
            WorldUnity = Mat4.CreateScale(3f) * Mat4.CreateTranslation(0.75f, 0f, 1f), ViewDepth = 3f
        };
        var occluder = Render(null);
        Assert.Equal(occluder.HdrRgbaPixels, Render(effect).HdrRgbaPixels);
        var through = Render(effect with { OutlineVisibility = 1 });
        var hiddenOnly = Render(effect with { OutlineVisibility = 2 });
        Assert.Equal(through.HdrRgbaPixels, hiddenOnly.HdrRgbaPixels);
        Assert.Equal(occluder.Depth, hiddenOnly.Depth);
        AssertHighlight(occluder, through, color: 0, exteriorOnly: false);
        Assert.Equal(occluder.HdrRgbaPixels, Render(null).HdrRgbaPixels);

        Scene3DShaderFrame Render(Scene3DHighlightEffectInfo? selected, bool active = true, bool preview = false)
        {
            var env = new Scene3DEnvironmentInfo
            {
                ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
                RendererFeatures =
                [
                    new("Highlight", "HighlightPlusRenderPassFeature", "HighlightPlus",
                        Scene3DUrpFeatureKind.HighlightPlus, active, (int)UrpRenderPassEvent.AfterRenderingTransparents,
                        0, active ? Scene3DRendererFeatureSupportKind.PartiallySupported : Scene3DRendererFeatureSupportKind.Disabled,
                        string.Empty)
                ]
            };
            var options = Scene3DShaderRenderOptions.UnifiedDefault with
            {
                EnableShadows = false, EnableSkybox = false, EnableFog = false,
                CaptureHdrPixels = true, CaptureDepthBuffer = true, PreviewAllEffects = preview,
                Highlights = selected == null ? null : new Dictionary<int, Scene3DHighlightEffectInfo> { [target] = selected }
            };
            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([], true, env, camera.Position);
            var result = renderer.Render(draws, view, projection, eye, width, height, 0f,
                CancellationToken.None, options, lighting, camera.NearPlane, camera.FarPlane);
            Assert.NotNull(result.HdrRgbaPixels);
            return result;
        }

        static void AssertHighlight(Scene3DShaderFrame prior, Scene3DShaderFrame next, int color, bool exteriorOnly)
        {
            var a = prior.HdrRgbaPixels!;
            var b = next.HdrRgbaPixels!;
            int changed = 0;
            for (int i = 0; i < prior.Depth.Length; i++)
            {
                if (a.AsSpan(i * 4, 4).SequenceEqual(b.AsSpan(i * 4, 4)))
                    continue;
                Assert.True(i % width < width / 2, "The unselected triangle was highlighted.");
                Assert.Equal(a[i * 4 + 3], b[i * 4 + 3]);
                Assert.True(b[i * 4 + color] > a[i * 4 + color]);
                Assert.Equal(exteriorOnly, prior.Depth[i] == prior.Depth[0]);
                changed++;
            }
            Assert.True(changed > 0, "No pixels of the selected triangle were highlighted.");
        }
    }
}
