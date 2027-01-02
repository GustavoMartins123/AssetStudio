#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Models;
using AssetStudio.ProjectStorage;
using Xunit;
using Xunit.Abstractions;
using NMatrix = System.Numerics.Matrix4x4;
using NVector3 = System.Numerics.Vector3;
using NVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class SceneSwitchAndVulkanResizeTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    // Precompiled SM5.0 DXBC shaders for testing real scene pipeline upload/reset across DX11 & Vulkan.
    private static readonly byte[] NonInstVsDxbc = Convert.FromBase64String(
        "RFhCQ8KE2jaZQALuzw596O6UDvcBAAAAzAYAAAUAAAA0AAAAtAIAAAQDAABYAwAAMAYAAFJERUZ4AgAAAwAAAMgAAAADAAAAPAAAAAAF/v8AgQAAUAIAAFJEMTE8AAAAGAAAACAAAAAoAAAAJAAAAAwAAAAAAAAAnAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAQAAAAEAAACpAAAAAAAAAAAAAAAAAAAAAAAAAAEAAAABAAAAAQAAALcAAAAAAAAAAAAAAAAAAAAAAAAAAgAAAAEAAAABAAAAVW5pdHlQZXJEcmF3AFVuaXR5UGVyRnJhbWUAVW5pdHlQZXJNYXRlcmlhbACcAAAAAgAAABABAACAAAAAAAAAAAAAAACpAAAAAQAAALgBAABAAAAAAAAAAAAAAAC3AAAAAQAAAPABAAAQAAAAAAAAAAAAAABgAQAAAAAAAEAAAAACAAAAgAEAAAAAAAD/////AAAAAP////8AAAAApAEAAEAAAABAAAAAAgAAAIABAAAAAAAA/////wAAAAD/////AAAAAHVuaXR5X09iamVjdFRvV29ybGQAZmxvYXQ0eDQAq6urAwADAAQABAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAB0AQAAdW5pdHlfV29ybGRUb09iamVjdADgAQAAAAAAAEAAAAACAAAAgAEAAAAAAAD/////AAAAAP////8AAAAAdW5pdHlfTWF0cml4VlAAqxgCAAAAAAAAEAAAAAIAAAAsAgAAAAAAAP////8AAAAA/////wAAAABfQmFzZUNvbG9yAGZsb2F0NACrqwEAAwABAAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAIwIAAE1pY3Jvc29mdCAoUikgSExTTCBTaGFkZXIgQ29tcGlsZXIgMTAuMQBJU0dOSAAAAAIAAAAIAAAAOAAAAAAAAAAAAAAAAwAAAAAAAAAPBwAAQQAAAAAAAAAAAAAAAwAAAAEAAAAHBwAAUE9TSVRJT04ATk9STUFMAE9TR05MAAAAAgAAAAgAAAA4AAAAAAAAAAEAAAADAAAAAAAAAA8AAABEAAAAAAAAAAAAAAADAAAAAQAAAA8AAABTVl9QT1NJVElPTgBDT0xPUgCrq1NIRVjQAgAAUAABALQAAABqCAABWQAABEaOIAAAAAAABwAAAFkAAARGjiAAAQAAAAQAAABZAAAERo4gAAIAAAABAAAAXwAAA3IQEAAAAAAAXwAAA3IQEAABAAAAZwAABPIgEAAAAAAAAQAAAGUAAAPyIBAAAQAAAGgAAAICAAAAOAAACPIAEAAAAAAAVhUQAAAAAABGjiAAAAAAAAEAAAAyAAAK8gAQAAAAAABGjiAAAAAAAAAAAAAGEBAAAAAAAEYOEAAAAAAAMgAACvIAEAAAAAAARo4gAAAAAAACAAAAphoQAAAAAABGDhAAAAAAAAAAAAjyABAAAAAAAEYOEAAAAAAARo4gAAAAAAADAAAAOAAACPIAEAABAAAAVgUQAAAAAABGjiAAAQAAAAEAAAAyAAAK8gAQAAEAAABGjiAAAQAAAAAAAAAGABAAAAAAAEYOEAABAAAAMgAACvIAEAABAAAARo4gAAEAAAACAAAApgoQAAAAAABGDhAAAQAAADIAAAryIBAAAAAAAEaOIAABAAAAAwAAAPYPEAAAAAAARg4QAAEAAAAQAAAIEgAQAAAAAABGEhAAAQAAAEaCIAAAAAAABAAAABAAAAgiABAAAAAAAEYSEAABAAAARoIgAAAAAAAFAAAAEAAACEIAEAAAAAAARhIQAAEAAABGgiAAAAAAAAYAAAAQAAAHggAQAAAAAABGAhAAAAAAAEYCEAAAAAAARAAABYIAEAAAAAAAOgAQAAAAAAA4AAAHcgAQAAAAAAD2DxAAAAAAAEYCEAAAAAAAECAAChIAEAAAAAAAhgEQAAAAAAACQAAALJXNPiyVzT7nuFI/AAAAADIAAAkSABAAAAAAAAoAEAAAAAAAAUAAAGZmJj8BQAAAMzOzPjgAAAhyIBAAAQAAAAYAEAAAAAAARoIgAAIAAAAAAAAANgAABYIgEAABAAAAAUAAAAAAgD8+AAABU1RBVJQAAAATAAAAAgAAAAAAAAAEAAAAEQAAAAAAAAAAAAAAAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");

    private static readonly byte[] SimpleColorPsDxbc = Convert.FromBase64String(
        "RFhCQ55UwuiJyiwaoYPpdh52I54BAAAACAIAAAUAAAA0AAAAoAAAAPQAAAAoAQAAbAEAAFJERUZkAAAAAAAAAAAAAAAAAAAAPAAAAAAF//8AgQAAPAAAAFJEMTE8AAAAGAAAACAAAAAoAAAAJAAAAAwAAAAAAAAATWljcm9zb2Z0IChSKSBITFNMIFNoYWRlciBDb21waWxlciAxMC4xAElTR05MAAAAAgAAAAgAAAA4AAAAAAAAAAEAAAADAAAAAAAAAA8AAABEAAAAAAAAAAAAAAADAAAAAQAAAA8PAABTVl9QT1NJVElPTgBDT0xPUgCrq09TR04sAAAAAQAAAAgAAAAgAAAAAAAAAAAAAAADAAAAAAAAAA8AAABTVl9UQVJHRVQAq6tTSEVYPAAAAFAAAAAPAAAAaggAAWIQAAPyEBAAAQAAAGUAAAPyIBAAAAAAADYAAAXyIBAAAAAAAEYeEAABAAAAPgAAAVNUQVSUAAAAAgAAAAAAAAAAAAAAAgAAAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA==");

    private static bool IsD3D11Available()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }
        GraphicsTestProfile.AssertBackendAvailable(ShaderPreviewBackendKind.Direct3D11);
        return true;
    }

    private static bool IsVulkanAvailable()
    {
        GraphicsTestProfile.AssertBackendAvailable(ShaderPreviewBackendKind.Vulkan);
        return true;
    }

    private static (ShaderPreviewRenderer.Vertex[] Verts, uint[] Indices) BuildUnitCube()
    {
        var verts = new List<ShaderPreviewRenderer.Vertex>(24);
        var indices = new List<uint>(36);

        void AddFace(NVector3 n, NVector3 u, NVector3 v)
        {
            uint baseIdx = (uint)verts.Count;
            NVector3[] corners =
            [
                (n - u - v) * 0.5f,
                (n + u - v) * 0.5f,
                (n + u + v) * 0.5f,
                (n - u + v) * 0.5f
            ];
            for (int i = 0; i < 4; i++)
            {
                verts.Add(new ShaderPreviewRenderer.Vertex
                {
                    Position = new NVector4(corners[i], 1f),
                    Normal = new NVector4(n, 0f),
                    Tangent = new NVector4(u, 1f),
                    Color = NVector4.One
                });
            }
            indices.Add(baseIdx); indices.Add(baseIdx + 1); indices.Add(baseIdx + 2);
            indices.Add(baseIdx); indices.Add(baseIdx + 2); indices.Add(baseIdx + 3);
        }

        AddFace(NVector3.UnitZ, NVector3.UnitX, NVector3.UnitY);
        AddFace(-NVector3.UnitZ, -NVector3.UnitX, NVector3.UnitY);
        AddFace(NVector3.UnitX, -NVector3.UnitZ, NVector3.UnitY);
        AddFace(-NVector3.UnitX, NVector3.UnitZ, NVector3.UnitY);
        AddFace(NVector3.UnitY, NVector3.UnitX, -NVector3.UnitZ);
        AddFace(-NVector3.UnitY, NVector3.UnitX, NVector3.UnitZ);
        return (verts.ToArray(), indices.ToArray());
    }

    private static ShaderPreviewScene BuildPrecompiledColorMaterial(string name, NVector4 baseColor)
    {
        var frameCb = new ShaderPreviewBuffer("UnityPerFrame", 1, 64, [new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0)]);
        var matCb = new ShaderPreviewBuffer("UnityPerMaterial", 2, 16, [new ShaderPreviewParameter("_BaseColor", 0, 1, 4, false, 1, 0)]);
        var perDraw = new ShaderPreviewBuffer("UnityPerDraw", 0, 128,
        [
            new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
            new ShaderPreviewParameter("unity_WorldToObject", 0, 4, 4, true, 1, 64)
        ]);

        var vs = new ShaderPreviewStage(NonInstVsDxbc, [perDraw, frameCb, matCb], []);
        var ps = new ShaderPreviewStage(SimpleColorPsDxbc, [], []);
        var pass = new SyntheticPassDef("UniversalForward", "UniversalForward",
            [([], vs)],
            [([], ps)])
        {
            State = new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Back,
                ZTest = ShaderPreviewDepth.LEqual,
                ZWrite = true
            }
        };
        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [pass]);
        var reader = new SyntheticShaderPreviewReader(name, [sub], new Dictionary<string, NVector4>(StringComparer.Ordinal)
        {
            ["_BaseColor"] = baseColor
        });
        return ShaderPreviewService.PrepareFromReader(reader, sceneOptions: Scene3DShaderPrepareOptions.Default);
    }

    private static ShaderPreviewTexture BuildSolidRgbaTexture(string name, int width, int height, byte r, byte g, byte b, byte a)
    {
        byte[] rgba = new byte[width * height * 4];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            rgba[i] = r;
            rgba[i + 1] = g;
            rgba[i + 2] = b;
            rgba[i + 3] = a;
        }
        return new ShaderPreviewTexture(
            Width: width,
            Height: height,
            MipCount: 1,
            Format: PreviewTextureFormat.Rgba8Unorm,
            BytesPerBlock: 4,
            BlockCompressed: false,
            Pixels: rgba,
            Filter: 1,
            Wrap: 0,
            Anisotropy: 1,
            MipBias: 0f,
            Srgb: true)
        {
            AssetCacheKey = name
        };
    }

    private static (NMatrix View, NMatrix Proj, NVector3 Eye) CreateCamera(NVector3 eye, NVector3 target)
    {
        var viewRh = NMatrix.CreateLookAt(eye, target, NVector3.UnitY);
        var projGl = NMatrix.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, 0.1f, 100f);
        return ShaderPreviewRenderer.ConvertSceneCamera(viewRh, projGl, eye);
    }

    private static (byte R, byte G, byte B, byte A) SampleCenter(byte[] rgba, int width, int height)
    {
        int offset = ((height / 2) * width + (width / 2)) * 4;
        return (rgba[offset], rgba[offset + 1], rgba[offset + 2], rgba[offset + 3]);
    }

    // -------------------------------------------------------------------------
    // 1. SceneRenderer.ResetScene() Zero GPU Memory Leak & Seamless Reuse
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("DX11")]
    [InlineData("Vulkan")]
    public void SceneRenderer_ResetScene_ReclaimsAllSceneResourcesWithZeroGpuLeakAndRendersNextScene(string backend)
    {
        if (backend == "DX11" && !IsD3D11Available()) return;
        if (backend == "Vulkan" && !IsVulkanAvailable()) return;

        using IShaderPreviewDevice device = backend == "Vulkan"
            ? GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Vulkan)
            : GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Direct3D11);
        using var scope = device.EnterContextScope();
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);

        var (verts, indices) = BuildUnitCube();
        var (view, proj, eye) = CreateCamera(new NVector3(0f, 0f, 3.0f), NVector3.Zero);
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            RequireCpuReadback = true
        };

        // Warmup render so viewport targets, CB ring, and builtin FallbackPBR/tonemap pipelines allocate once.
        renderer.AddMesh(1, verts, indices);
        renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(0.5f, 0.5f, 0.5f, 1f),
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            Metallic: 0.1f,
            Smoothness: 0.5f));
        _ = renderer.Render(
            [new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NMatrix.Identity, ViewDepth: 3f, IsFallbackPbr: true)],
            view, proj, eye, 64, 64, 0f, CancellationToken.None, opts);

        renderer.ResetScene();
        device.Flush();
        var baseline = PreviewMemoryMetrics.Capture(device);
        _output.WriteLine($"{backend} post-warmup ResetScene baseline: {baseline}");

        // Repeated scene upload -> render -> ResetScene cycles must leak 0 bytes of GPU resources.
        for (int cycle = 0; cycle < 4; cycle++)
        {
            int meshKeyA = 100 + cycle * 2;
            int meshKeyB = 101 + cycle * 2;
            int fbMatKey = 200 + cycle;
            int customMatKey = 300 + cycle;

            renderer.AddMesh(meshKeyA, verts, indices);
            renderer.AddMesh(meshKeyB, verts, indices);

            var albedoTex = BuildSolidRgbaTexture($"CycleAlbedo_{cycle}", 32, 32, 230, 40, 40, 255);
            renderer.SetFallbackMaterial(fbMatKey, new FallbackPbrMaterialData(
                BaseColorLinear: new NVector4(1f, 1f, 1f, 1f),
                EmissionColorLinear: new NVector4(0.6f, 0.05f, 0.05f, 1f),
                UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
                Metallic: 0.0f,
                Smoothness: 0.5f,
                BaseMap: albedoTex));

            var customMat = BuildPrecompiledColorMaterial($"Test/CycleCustom_{cycle}", new NVector4(0.1f, 0.9f, 0.2f, 1f));
            renderer.AddMaterial(customMatKey, customMat);

            Scene3DShaderDraw[] draws =
            [
                new(0, MaterialKey: fbMatKey, MeshKey: meshKeyA, WorldUnity: NMatrix.CreateTranslation(-0.6f, 0f, 0f), ViewDepth: 3f, IsFallbackPbr: true),
                new(1, MaterialKey: customMatKey, MeshKey: meshKeyB, WorldUnity: NMatrix.CreateTranslation(0.6f, 0f, 0f), ViewDepth: 3f, IsFallbackPbr: false)
            ];

            var frame = renderer.Render(draws, view, proj, eye, 64, 64, cycle * 0.016f, CancellationToken.None, opts);
            Assert.NotNull(frame.RgbaPixels);
            Assert.Equal(64 * 64 * 4, frame.RgbaPixels.Length);

            var duringScene = PreviewMemoryMetrics.Capture(device);
            Assert.True(duringScene.DeviceResourceBytes > baseline.DeviceResourceBytes,
                $"Expected scene cycle {cycle} to allocate GPU resources above baseline.");

            renderer.ResetScene();
            device.Flush();

            var afterReset = PreviewMemoryMetrics.Capture(device);
            _output.WriteLine($"{backend} cycle {cycle} after ResetScene: {afterReset}");
            Assert.Equal(baseline.BufferBytes, afterReset.BufferBytes);
            Assert.Equal(baseline.TextureBytes, afterReset.TextureBytes);
            Assert.Equal(baseline.DeviceResourceBytes, afterReset.DeviceResourceBytes);
        }

        // Render a fresh blue scene on the recycled renderer without recreating device or targets.
        renderer.AddMesh(999, verts, indices);
        renderer.SetFallbackMaterial(999, new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(0.05f, 0.1f, 1.0f, 1f),
            EmissionColorLinear: new NVector4(0.0f, 0.05f, 0.9f, 1f),
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            Metallic: 0.0f,
            Smoothness: 0.2f));
        var nextFrame = renderer.Render(
            [new Scene3DShaderDraw(0, MaterialKey: 999, MeshKey: 999, WorldUnity: NMatrix.Identity, ViewDepth: 3f, IsFallbackPbr: true)],
            view, proj, eye, 64, 64, 1f, CancellationToken.None, opts);
        var (r, g, b, a) = SampleCenter(nextFrame.RgbaPixels, 64, 64);
        Assert.Equal(255, a);
        Assert.True(b > r + 40 && b > g + 40, $"Expected recycled renderer to render blue cube, got RGBA=({r},{g},{b},{a}).");
    }

    // -------------------------------------------------------------------------
    // 2. Scene3DShaderViewWorker.ResetSceneAsync() Recycles Worker Across Scenes
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("DX11")]
    [InlineData("Vulkan")]
    public async Task Scene3DShaderViewWorker_ResetSceneAsync_ClearsPendingWorkAndRendersNextScene(string backend)
    {
        if (backend == "DX11" && !IsD3D11Available()) return;
        if (backend == "Vulkan" && !IsVulkanAvailable()) return;

        using var worker = backend == "Vulkan"
            ? Scene3DShaderViewWorker.CreateForVulkan(
                new VulkanContextOptions(ForceSoftware: GraphicsTestProfile.Software),
                enableZeroCopyPresent: false)
            : new Scene3DShaderViewWorker(static () => new ShaderPreviewRenderer.SceneRenderer(
                GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Direct3D11)));

        var (verts, indices) = BuildUnitCube();
        var (view, proj, eye) = CreateCamera(new NVector3(0f, 0f, 3.0f), NVector3.Zero);
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            RequireCpuReadback = true
        };

        // Load & render Scene A (red).
        await worker.ScheduleInteractiveAsync(renderer =>
        {
            renderer.AddMesh(1, verts, indices);
            renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(
                BaseColorLinear: new NVector4(0.95f, 0.05f, 0.05f, 1f),
                EmissionColorLinear: new NVector4(0.9f, 0.02f, 0.02f, 1f),
                UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
                Metallic: 0.0f,
                Smoothness: 0.2f));
            return true;
        });

        var sceneAPixels = await worker.ScheduleRender((renderer, token) =>
            renderer.Render(
                [new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NMatrix.Identity, ViewDepth: 3f, IsFallbackPbr: true)],
                view, proj, eye, 64, 64, 0f, token, opts).RgbaPixels);
        var centerA = SampleCenter(sceneAPixels, 64, 64);
        Assert.True(centerA.R > centerA.G + 40 && centerA.R > centerA.B + 40,
            $"Expected Scene A red pixel, got RGBA={centerA}.");

        // Switch scenes via ResetSceneAsync without tearing down the worker or GPU device.
        await worker.ResetSceneAsync();
        Assert.Equal(0, worker.PendingUploadCount);

        // Load & render Scene B (green) on the same recycled worker.
        await worker.ScheduleInteractiveAsync(renderer =>
        {
            renderer.AddMesh(2, verts, indices);
            renderer.SetFallbackMaterial(2, new FallbackPbrMaterialData(
                BaseColorLinear: new NVector4(0.05f, 0.95f, 0.05f, 1f),
                EmissionColorLinear: new NVector4(0.02f, 0.9f, 0.02f, 1f),
                UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
                Metallic: 0.0f,
                Smoothness: 0.2f));
            return true;
        });

        var sceneBPixels = await worker.ScheduleRender((renderer, token) =>
            renderer.Render(
                [new Scene3DShaderDraw(0, MaterialKey: 2, MeshKey: 2, WorldUnity: NMatrix.Identity, ViewDepth: 3f, IsFallbackPbr: true)],
                view, proj, eye, 64, 64, 0.016f, token, opts).RgbaPixels);
        var centerB = SampleCenter(sceneBPixels, 64, 64);
        Assert.True(centerB.G > centerB.R + 40 && centerB.G > centerB.B + 40,
            $"Expected Scene B green pixel after ResetSceneAsync, got RGBA={centerB}.");
    }

    [Fact]
    public async Task Direct3D11_SameTabSceneSwitch_WithSharedPresentAndWalkAvatar_PresentsSceneBWithoutStaleAvatarOrBusy()
    {
        if (!IsD3D11Available()) return;

        using var worker = new Scene3DShaderViewWorker(static () => new ShaderPreviewRenderer.SceneRenderer(
            GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Direct3D11),
            enableSharedPresent: true));
        var (verts, indices) = BuildUnitCube();
        var (view, proj, eye) = CreateCamera(new NVector3(0f, 0f, 3.0f), NVector3.Zero);

        var liveZeroCopyOpts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = true,
            EnableSkybox = true,
            EnableFog = true,
            UseSharedPresent = true,
            RequireCpuReadback = false,
            EnableGpuOcclusionCulling = true
        };
        var sharedVerifyOpts = liveZeroCopyOpts with { RequireCpuReadback = true };

        var avatarPayload = BuildFrontWalkAvatarPayload(new NVector4(0.02f, 0.08f, 1.0f, 1f), geometryVersion: 42);

        // Scene A: red cube + bright blue Walk Avatar directly in front of camera, with shared present active.
        await worker.ScheduleInteractiveAsync(renderer =>
        {
            renderer.AddMesh(1, verts, indices);
            renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(
                BaseColorLinear: new NVector4(0.95f, 0.05f, 0.05f, 1f),
                EmissionColorLinear: new NVector4(0.9f, 0.02f, 0.02f, 1f),
                UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
                Metallic: 0f,
                Smoothness: 0.2f));
            renderer.SetWalkAvatar(avatarPayload);
            return true;
        });

        var sceneAFrame = await worker.ScheduleRender((renderer, token) =>
            renderer.Render(
                [new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NMatrix.Identity, ViewDepth: 3f, IsFallbackPbr: true)],
                view, proj, eye, 128, 128, 0f, token, sharedVerifyOpts));
        Assert.NotEqual(0, sceneAFrame.SharedPresentHandle);
        Assert.True(sceneAFrame.PresentSlotIndex >= 0);
        var centerA = SampleCenter(sceneAFrame.RgbaPixels, 128, 128);
        Assert.True(centerA.B > centerA.G + 35,
            $"Expected Scene A center pixel dominated by blue Walk Avatar, got RGBA={centerA}.");

        // Render pure zero-copy frames (RequireCpuReadback=false) just like the live GUI, then simulate
        // rapid same-tab scene-switch ClearPendingWork storms + ResetSceneAsync.
        var sceneAZeroCopy = await worker.ScheduleRender((renderer, token) =>
            renderer.Render(
                [new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NMatrix.Identity, ViewDepth: 3f, IsFallbackPbr: true)],
                view, proj, eye, 128, 128, 0.016f, token, liveZeroCopyOpts));
        Assert.NotEqual(0, sceneAZeroCopy.SharedPresentHandle);
        Assert.True(sceneAZeroCopy.PresentSlotIndex >= 0);

        worker.ClearPendingWork();
        worker.ClearPendingWork();
        await worker.ResetSceneAsync().WaitAsync(TimeSpan.FromSeconds(5));

        bool hasAvatarAfterReset = await worker.ScheduleInteractiveAsync(renderer => renderer.HasActiveWalkAvatar);
        Assert.False(hasAvatarAfterReset);

        // Scene B: green cube with Walk Avatar OFF (null), rendered on the recycled DX11 shared-present worker.
        await worker.ScheduleInteractiveAsync(renderer =>
        {
            renderer.SetWalkAvatar(null);
            renderer.AddMesh(2, verts, indices);
            renderer.SetFallbackMaterial(2, new FallbackPbrMaterialData(
                BaseColorLinear: new NVector4(0.05f, 0.95f, 0.05f, 1f),
                EmissionColorLinear: new NVector4(0.02f, 0.9f, 0.02f, 1f),
                UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
                Metallic: 0f,
                Smoothness: 0.2f));
            return true;
        });

        for (int f = 0; f < 4; f++)
        {
            var zcFrame = await worker.ScheduleRender((renderer, token) =>
                renderer.Render(
                    [new Scene3DShaderDraw(0, MaterialKey: 2, MeshKey: 2, WorldUnity: NMatrix.Identity, ViewDepth: 3f, IsFallbackPbr: true)],
                    view, proj, eye, 128, 128, 0.032f + f * 0.016f, token, liveZeroCopyOpts))
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotEqual(0, zcFrame.SharedPresentHandle);
            Assert.True(zcFrame.PresentSlotIndex >= 0);
        }

        var sceneBFrame = await worker.ScheduleRender((renderer, token) =>
            renderer.Render(
                [new Scene3DShaderDraw(0, MaterialKey: 2, MeshKey: 2, WorldUnity: NMatrix.Identity, ViewDepth: 3f, IsFallbackPbr: true)],
                view, proj, eye, 128, 128, 0.1f, token, sharedVerifyOpts))
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotEqual(0, sceneBFrame.SharedPresentHandle);
        var centerB = SampleCenter(sceneBFrame.RgbaPixels, 128, 128);
        Assert.True(centerB.G > centerB.R + 40 && centerB.G > centerB.B + 40,
            $"Expected Scene B green pixel with Walk Avatar completely gone, got RGBA={centerB}.");
    }

    [Fact]
    public async Task Vulkan_SameTabSceneSwitch_WithZeroCopyPresentRingAndClearPendingWorkStorms_NeverLeaksSlotsOrFreezes()
    {
        if (!IsVulkanAvailable()) return;

        bool supportsZeroCopy;
        using (var probe = Assert.IsType<VulkanPreviewDevice>(GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Vulkan)))
        {
            supportsZeroCopy = probe.Capabilities.SupportsZeroCopyPresentation;
            if (!supportsZeroCopy)
            {
                Assert.False(string.IsNullOrWhiteSpace(probe.ZeroCopyCapabilities.UnavailableReason));
            }
        }

        var (verts, indices) = BuildUnitCube();
        var (view, proj, eye) = CreateCamera(new NVector3(0f, 0f, 3.0f), NVector3.Zero);
        var zeroCopyOpts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = true,
            EnableSkybox = true,
            EnableFog = true,
            UseSharedPresent = true,
            RequireCpuReadback = false,
            EnableGpuOcclusionCulling = true
        };
        var readbackVerifyOpts = zeroCopyOpts with
        {
            UseSharedPresent = false,
            RequireCpuReadback = true
        };

        var avatarPayload = BuildFrontWalkAvatarPayload(new NVector4(0.05f, 0.25f, 1.0f, 1f), geometryVersion: 77);

        if (!supportsZeroCopy)
        {
            using (var rejectedWorker = Scene3DShaderViewWorker.CreateForVulkan(
                new VulkanContextOptions(ForceSoftware: GraphicsTestProfile.Software),
                enableZeroCopyPresent: true))
            {
                await Assert.ThrowsAsync<PlatformNotSupportedException>(() =>
                    rejectedWorker.ScheduleInteractiveAsync(static _ => true).WaitAsync(TimeSpan.FromSeconds(5)));
            }

            using var fallbackWorker = Scene3DShaderViewWorker.CreateForVulkan(
                new VulkanContextOptions(ForceSoftware: GraphicsTestProfile.Software),
                enableZeroCopyPresent: false);

            await fallbackWorker.ScheduleInteractiveAsync(renderer =>
            {
                renderer.AddMesh(1, verts, indices);
                renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(
                    BaseColorLinear: new NVector4(0.95f, 0.05f, 0.05f, 1f),
                    EmissionColorLinear: new NVector4(0.9f, 0.02f, 0.02f, 1f),
                    UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
                    Metallic: 0f,
                    Smoothness: 0.2f));
                renderer.SetWalkAvatar(avatarPayload);
                return true;
            });

            var sceneAPixels = await fallbackWorker.ScheduleRender((renderer, token) =>
                renderer.Render(
                    [new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NMatrix.Identity, ViewDepth: 3f, IsFallbackPbr: true)],
                    view, proj, eye, 128, 128, 0f, token, readbackVerifyOpts).RgbaPixels)
                .WaitAsync(TimeSpan.FromSeconds(5));
            var centerAFallback = SampleCenter(sceneAPixels, 128, 128);
            Assert.True(centerAFallback.B > centerAFallback.R + 40 && centerAFallback.B > centerAFallback.G + 20,
                $"Expected Scene A center pixel dominated by blue Walk Avatar on software Vulkan fallback, got RGBA={centerAFallback}.");

            fallbackWorker.ClearPendingWork();
            fallbackWorker.ClearPendingWork();
            await fallbackWorker.ResetSceneAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(await fallbackWorker.ScheduleInteractiveAsync(renderer => renderer.HasActiveWalkAvatar));

            await fallbackWorker.ScheduleInteractiveAsync(renderer =>
            {
                renderer.SetWalkAvatar(null);
                renderer.AddMesh(2, verts, indices);
                renderer.SetFallbackMaterial(2, new FallbackPbrMaterialData(
                    BaseColorLinear: new NVector4(0.05f, 0.95f, 0.05f, 1f),
                    EmissionColorLinear: new NVector4(0.02f, 0.9f, 0.02f, 1f),
                    UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
                    Metallic: 0f,
                    Smoothness: 0.2f));
                return true;
            });

            var sceneBPixels = await fallbackWorker.ScheduleRender((renderer, token) =>
                renderer.Render(
                    [new Scene3DShaderDraw(0, MaterialKey: 2, MeshKey: 2, WorldUnity: NMatrix.Identity, ViewDepth: 3f, IsFallbackPbr: true)],
                    view, proj, eye, 128, 128, 0.25f, token, readbackVerifyOpts).RgbaPixels)
                .WaitAsync(TimeSpan.FromSeconds(5));
            var centerBFallback = SampleCenter(sceneBPixels, 128, 128);
            Assert.True(centerBFallback.G > centerBFallback.R + 40 && centerBFallback.G > centerBFallback.B + 40,
                $"Expected Scene B green pixel on recycled software Vulkan worker with Walk Avatar gone, got RGBA={centerBFallback}.");
            return;
        }

        using var worker = Scene3DShaderViewWorker.CreateForVulkan(
            new VulkanContextOptions(ForceSoftware: GraphicsTestProfile.Software),
            enableZeroCopyPresent: true);

        // Scene A: red cube + bright blue Walk Avatar active.
        await worker.ScheduleInteractiveAsync(renderer =>
        {
            renderer.AddMesh(1, verts, indices);
            renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(
                BaseColorLinear: new NVector4(0.95f, 0.05f, 0.05f, 1f),
                EmissionColorLinear: new NVector4(0.9f, 0.02f, 0.02f, 1f),
                UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
                Metallic: 0f,
                Smoothness: 0.2f));
            renderer.SetWalkAvatar(avatarPayload);
            return true;
        });

        // Fill all 3 zero-copy ring slots, then interleave lifecycle discards/completions WITH
        // ClearPendingWork() storms (the exact race that previously dropped completions and wedged Vulkan forever!).
        var pendingPackets = new List<VulkanZeroCopyFramePacket>(3);
        for (int i = 0; i < 3; i++)
        {
            var outcome = await worker.ScheduleVulkanSceneRenderAsync(128, 128, (renderer, token) =>
            {
                var frame = renderer.Render(
                    [new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NMatrix.Identity, ViewDepth: 3f, IsFallbackPbr: true)],
                    view, proj, eye, 128, 128, i * 0.016f, token, zeroCopyOpts);
                return new Scene3DShaderRenderOutcome(false, frame, false, i + 1, 0, 1);
            }).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(outcome.Frame?.VulkanPresentPacket);
            pendingPackets.Add(outcome.Frame!.VulkanPresentPacket!.Value);
        }
        Assert.Equal(3, worker.VulkanPendingPresentFrameCount);

        // Queue discards for all 3 slots AND immediately fire ClearPendingWork() storms (as Pause + Begin + Reset do):
        // lifecycle discards MUST NOT be canceled by ClearPendingWork()!
        var discardTasks = new Task<bool>[pendingPackets.Count];
        for (int i = 0; i < pendingPackets.Count; i++)
        {
            discardTasks[i] = worker.DiscardVulkanPresentFrameAsync(pendingPackets[i]);
            worker.ClearPendingWork();
        }
        worker.ClearPendingWork();

        bool[] discardResults = await Task.WhenAll(discardTasks).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.All(discardResults, ok => Assert.True(ok));
        Assert.Equal(0, worker.VulkanPendingPresentFrameCount);

        await worker.ResetSceneAsync().WaitAsync(TimeSpan.FromSeconds(5));

        bool hasAvatarAfterReset = await worker.ScheduleInteractiveAsync(renderer => renderer.HasActiveWalkAvatar);
        Assert.False(hasAvatarAfterReset);

        // Scene B: green cube with Walk Avatar OFF (null) on the recycled Vulkan zero-copy worker.
        await worker.ScheduleInteractiveAsync(renderer =>
        {
            renderer.SetWalkAvatar(null);
            renderer.AddMesh(2, verts, indices);
            renderer.SetFallbackMaterial(2, new FallbackPbrMaterialData(
                BaseColorLinear: new NVector4(0.05f, 0.95f, 0.05f, 1f),
                EmissionColorLinear: new NVector4(0.02f, 0.9f, 0.02f, 1f),
                UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
                Metallic: 0f,
                Smoothness: 0.2f));
            return true;
        });

        // Present 6 consecutive zero-copy frames across all ring slots with zero VulkanPresentBusyException.
        for (int f = 0; f < 6; f++)
        {
            var outcome = await worker.ScheduleVulkanSceneRenderAsync(128, 128, (renderer, token) =>
            {
                var frame = renderer.Render(
                    [new Scene3DShaderDraw(0, MaterialKey: 2, MeshKey: 2, WorldUnity: NMatrix.Identity, ViewDepth: 3f, IsFallbackPbr: true)],
                    view, proj, eye, 128, 128, 0.1f + f * 0.016f, token, zeroCopyOpts);
                return new Scene3DShaderRenderOutcome(false, frame, false, 100 + f, 0, 1);
            }).WaitAsync(TimeSpan.FromSeconds(5));
            var packet = outcome.Frame!.VulkanPresentPacket!.Value;
            Assert.True(packet.IsZeroCopy);
            Assert.True(await worker.DiscardVulkanPresentFrameAsync(packet).WaitAsync(TimeSpan.FromSeconds(5)));
        }
        Assert.Equal(0, worker.VulkanPendingPresentFrameCount);

        // Verify actual rendered Scene B pixels match green cube and NOT Scene A's blue Walk Avatar.
        var verifyPixels = await worker.ScheduleRender((renderer, token) =>
            renderer.Render(
                [new Scene3DShaderDraw(0, MaterialKey: 2, MeshKey: 2, WorldUnity: NMatrix.Identity, ViewDepth: 3f, IsFallbackPbr: true)],
                view, proj, eye, 128, 128, 0.25f, token, readbackVerifyOpts).RgbaPixels)
            .WaitAsync(TimeSpan.FromSeconds(5));
        var centerB = SampleCenter(verifyPixels, 128, 128);
        Assert.True(centerB.G > centerB.R + 40 && centerB.G > centerB.B + 40,
            $"Expected Scene B green pixel on recycled Vulkan worker with Walk Avatar gone, got RGBA={centerB}.");
    }

    [Fact]
    public void SessionRecoveryService_ScheduleCheckpoint_UpdatesImmediatelyAndFlushesCleanly()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"as-recovery-sched-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string checkpointPath = Path.Combine(tempDir, "session-recovery.json");
            var service = new SessionRecoveryService(checkpointPath);
            service.BeginSession(projectKey: "proj-sched", projectName: "SchedTest");

            service.ScheduleCheckpoint(state =>
            {
                state.ActiveSearchQuery = "scene-b-switch";
            }, debounceMilliseconds: 250);

            // In-memory state reflects update synchronously without waiting for disk flush.
            Assert.Equal("scene-b-switch", service.CurrentSessionSnapshot?.ActiveSearchQuery);

            // Explicit flush writes atomically to disk immediately.
            service.FlushPendingCheckpoint();
            var reloaded = new SessionRecoveryService(checkpointPath).DetectPendingRecovery();
            Assert.NotNull(reloaded);
            Assert.Equal("scene-b-switch", reloaded!.ActiveSearchQuery);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static Scene3DWalkAvatarGpuPayload BuildFrontWalkAvatarPayload(NVector4 baseColor, int geometryVersion)
    {
        var n = new NVector4(0f, 0f, 1f, 0f);
        var sn = new NVector4(0f, 0f, 1f, 1f);
        var bw = new NVector4(1f, 0f, 0f, 0f);
        WalkAvatarVertex[] quadVerts =
        [
            new(new(0.8f, -0.8f, 1.2f, 1f), n, sn, new(0f, 1f, 0f, 0f), bw, 0u, 0u, 0u, 0u),
            new(new(-0.8f, -0.8f, 1.2f, 1f), n, sn, new(1f, 1f, 0f, 0f), bw, 0u, 0u, 0u, 0u),
            new(new(-0.8f, 0.8f, 1.2f, 1f), n, sn, new(1f, 0f, 0f, 0f), bw, 0u, 0u, 0u, 0u),
            new(new(0.8f, 0.8f, 1.2f, 1f), n, sn, new(0f, 0f, 0f, 0f), bw, 0u, 0u, 0u, 0u)
        ];
        uint[] quadIndices = [0, 1, 2, 0, 2, 3];
        var mat = new Scene3DWalkAvatarMaterialData(
            BaseColorFactor: baseColor,
            MetallicFactor: 0f,
            RoughnessFactor: 0.45f,
            Region: WalkCharacterMaterialRegion.Default,
            AlphaMode: 0,
            AlphaCutoff: 0.5f,
            DoubleSided: true,
            BaseColorMap: null,
            MetallicRoughnessMap: null,
            NormalMap: null);
        return new Scene3DWalkAvatarGpuPayload(
            GeometryVersion: geometryVersion,
            Vertices: quadVerts,
            Batches: [new Scene3DWalkAvatarGpuBatch(0, quadIndices)],
            Materials: [mat],
            WorldUnity: NMatrix.Identity,
            WorldCenterUnity: new NVector3(0f, 0f, 1.2f),
            WorldBoundsExtentUnity: new NVector3(0.8f, 0.8f, 0.1f),
            ViewDepth: 1.8f,
            SkinMatrices: null,
            ShadingMode: WalkCharacterShadingMode.Toon,
            OutlineWidthMeters: 0f,
            HasExplicitLighting: true,
            LightDirUnity: NVector3.Normalize(new NVector3(0.1f, 0.2f, 0.95f)),
            LightColor: new NVector3(1.6f, 1.6f, 1.6f),
            AmbientSky: new NVector3(0.6f, 0.6f, 0.6f),
            AmbientGround: new NVector3(0.3f, 0.3f, 0.3f));
    }

    // -------------------------------------------------------------------------
    // 3. Vulkan Slab Trimming & Non-Blocking Dirty-Checked Pipeline Cache Save
    // -------------------------------------------------------------------------

    [Fact]
    public void VulkanMemoryAllocator_TrimUnusedMemory_FreesEmptySlabsAndKeepsDeviceFunctional()
    {
        if (!IsVulkanAvailable()) return;

        // 1. Direct slab-trimming verification: Free() retains the last empty 64 MiB slab warm,
        // and TrimEmptyMemorySlabs() returns that empty slab to the OS immediately.
        using (var ctx = VulkanContext.Create(forceSoftware: GraphicsTestProfile.Software))
        {
            Assert.Equal(0, ctx.MemoryAllocator.SlabCount);
            uint memType = ctx.FindMemoryType(uint.MaxValue, VulkanApi.VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
            var alloc = ctx.MemoryAllocator.Allocate(4UL * 1024 * 1024, 256UL, memType, hostVisible: false);
            Assert.Equal(1, ctx.MemoryAllocator.SlabCount);
            ctx.MemoryAllocator.Free(alloc);
            Assert.Equal(1, ctx.MemoryAllocator.SlabCount); // Last slab stays warm until trimmed.

            int trimmed = ctx.TrimEmptyMemorySlabs();
            Assert.Equal(1, trimmed);
            Assert.Equal(0, ctx.MemoryAllocator.SlabCount);

            // Re-allocating after trimming works seamlessly.
            var alloc2 = ctx.MemoryAllocator.Allocate(1024UL * 1024, 256UL, memType, hostVisible: false);
            Assert.Equal(1, ctx.MemoryAllocator.SlabCount);
            ctx.MemoryAllocator.Free(alloc2);
            Assert.Equal(1, ctx.TrimEmptyMemorySlabs());
            Assert.Equal(0, ctx.MemoryAllocator.SlabCount);
        }

        // 2. Device-level TrimUnusedMemory() reclaims overflow slabs and keeps rendering healthy.
        using var device = Assert.IsType<VulkanPreviewDevice>(GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Vulkan));
        using var scope = device.EnterContextScope();

        int slabsBefore = device.MemoryAllocator.SlabCount;
        // Allocate 80 MiB in 4 MiB suballocated buffers (below the 16 MiB dedicated threshold)
        // so the suballocator opens at least one fresh 64 MiB slab beyond initial device allocations.
        var buffers = new List<GpuBufferHandle>(20);
        byte[] payload = new byte[4 * 1024 * 1024];
        for (int i = 0; i < 20; i++)
        {
            buffers.Add(device.CreateBuffer(payload, PreviewBufferKind.Vertex, mutable: false));
        }

        int slabsAllocated = device.MemoryAllocator.SlabCount;
        Assert.True(slabsAllocated > slabsBefore, $"Expected suballocator to create at least one slab (before={slabsBefore}, after={slabsAllocated}).");

        foreach (var h in buffers)
        {
            device.DestroyBuffer(h);
        }
        device.Flush();

        _ = device.TrimUnusedMemory();
        int slabsAfterTrim = device.MemoryAllocator.SlabCount;
        _output.WriteLine($"Vulkan slabs: before={slabsBefore}, allocated={slabsAllocated}, afterTrim={slabsAfterTrim}");
        Assert.True(slabsAfterTrim <= slabsBefore, $"Expected slab count to return to baseline ({slabsBefore}), got {slabsAfterTrim}.");

        // Confirm allocator and device continue rendering normally after trimming.
        var rt = device.CreateTexture(new PreviewTextureDesc(
            16, 16, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        device.ClearColor(rt, new NVector4(0.25f, 0.5f, 0.75f, 1f));
        byte[] px = device.ReadPixels(rt, 16, 16, PreviewTextureFormat.Rgba8Unorm);
        Assert.InRange(px[0], (byte)62, (byte)66);
        Assert.InRange(px[1], (byte)126, (byte)130);
        Assert.InRange(px[2], (byte)190, (byte)194);
    }

    [Fact]
    public void VulkanContext_PipelineCacheDirtyTracking_SkipsCleanSaveAndWritesWhenDirty()
    {
        if (!IsVulkanAvailable()) return;

        string tempDir = Path.Combine(Path.GetTempPath(), $"AssetStudio_VkCacheDirty_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string cachePath = Path.Combine(tempDir, "pipeline-cache.bin");
        try
        {
            using (var device = Assert.IsType<VulkanPreviewDevice>(GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Vulkan)))
            {
                using var scope = device.EnterContextScope();
                Assert.False(device.IsPipelineCacheDirty);
                Assert.False(device.TrySavePipelineCacheIfDirty(cachePath));
                Assert.False(File.Exists(cachePath));

                // Creating a graphics pipeline marks the pipeline cache dirty.
                var vsStage = new ShaderPreviewStage(NonInstVsDxbc, [], []);
                var psStage = new ShaderPreviewStage(SimpleColorPsDxbc, [], []);
                var pipe = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: vsStage,
                    Fragment: psStage,
                    State: new ShaderPreviewState(),
                    VertexAttributes: SceneRendererBuiltinShaders.FallbackPbrVertexAttributes,
                    VertexStride: ShaderPreviewRenderer.VertexStride,
                    ColorTargetCount: 1,
                    ColorTargetFormats: [PreviewTextureFormat.Rgba8Unorm],
                    FrontCounterClockwise: true,
                    VertexLayout: PreviewVertexLayoutKind.Monolithic240));
                Assert.True(pipe.IsValid);
                Assert.True(device.IsPipelineCacheDirty);

                bool saved = device.TrySavePipelineCacheIfDirty(cachePath);
                if (saved)
                {
                    Assert.True(File.Exists(cachePath));
                    Assert.False(device.IsPipelineCacheDirty);
                    Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));
                }

                device.DestroyGraphicsPipeline(pipe);
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // -------------------------------------------------------------------------
    // 4. Zero-Stall Vulkan Present-Ring Resize While Frames Are In Flight
    // -------------------------------------------------------------------------

    [Fact]
    public void VulkanZeroCopyPresentRing_ResizeWhileFramesInFlight_ZeroStallAndCleanDeferredRetirement()
    {
        if (!IsVulkanAvailable()) return;

        var handlesBefore = VulkanZeroCopyHandleTracker.CaptureSnapshot();
        using (var device = Assert.IsType<VulkanPreviewDevice>(GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Vulkan)))
        {
            if (!device.Capabilities.SupportsZeroCopyPresentation)
            {
                using var unsupported = new VulkanZeroCopyPresentRing(device);
                Assert.False(string.IsNullOrWhiteSpace(device.ZeroCopyCapabilities.UnavailableReason));
                Assert.Throws<PlatformNotSupportedException>(() =>
                    unsupported.EnsureSize(128, 72, PreviewTextureFormat.Rgba8Unorm, forceFallbackReadback: false));
                Assert.Equal(0, unsupported.PendingFrameCount);
                Assert.Equal(0, unsupported.RetiredSlotCount);
                return;
            }

            using var scope = device.EnterContextScope();
            using var ring = new VulkanZeroCopyPresentRing(device);

            VulkanZeroCopyFramePacket RenderIntoRing(int w, int h, NVector4 clear)
            {
                ring.EnsureSize(w, h, PreviewTextureFormat.Rgba8Unorm, forceFallbackReadback: false);
                var slot = ring.AcquireNextWriteSlot(out int idx);
                device.ClearColor(slot, clear);
                return ring.EndFrameAndBuildPacket(idx);
            }

            // Render 2 frames at 128x72 and leave BOTH pending (not yet completed by compositor).
            var f1 = RenderIntoRing(128, 72, new NVector4(1f, 0f, 0f, 1f));
            var f2 = RenderIntoRing(128, 72, new NVector4(0f, 1f, 0f, 1f));
            Assert.Equal(2, ring.PendingFrameCount);
            Assert.Equal(0, ring.RetiredSlotCount);

            // Measure resize separately from the producer fence required by consumers without semaphores.
            device.ResetStats();
            ring.EnsureSize(192, 108, PreviewTextureFormat.Rgba8Unorm, forceFallbackReadback: false);
            var resized = ring.AcquireNextWriteSlot(out int resizedIndex);
            device.ClearColor(resized, new NVector4(0f, 0f, 1f, 1f));
            Assert.Equal(0, device.Stats.GpuWaits);
            var f3 = ring.EndFrameAndBuildPacket(resizedIndex);
            Assert.Equal(device.Capabilities.SupportsZeroCopyExternalSemaphores, f3.UsesExternalSemaphores);
            Assert.Equal(f3.UsesExternalSemaphores ? 0L : 1L, device.Stats.GpuWaits);
            Assert.Equal(192, f3.Width);
            Assert.Equal(108, f3.Height);
            Assert.NotEqual(f1.GenerationId, f3.GenerationId);
            Assert.Equal(2, ring.RetiredSlotCount);
            Assert.Equal(3, ring.PendingFrameCount);

            // All 3 slots are now occupied (2 retired + 1 active): backpressure must STILL throw VulkanPresentBusyException!
            Assert.Throws<VulkanPresentBusyException>(() => RenderIntoRing(256, 144, NVector4.One));

            // Retired in-flight packet f1 must STILL export cleanly and be discardable without error!
            Assert.True(ring.TryExportSlot(f1, out var f1Export));
            try
            {
                Assert.Equal(128, f1Export.Width);
                Assert.Equal(72, f1Export.Height);
                Assert.Equal(f1.GenerationId, f1Export.GenerationId);
            }
            finally
            {
                VulkanZeroCopyHandleTracker.CloseExportInfoHandles(ref f1Export);
            }
            Assert.True(ring.DiscardFrame(f1));
            Assert.Equal(1, ring.RetiredSlotCount);
            Assert.Equal(2, ring.PendingFrameCount);
            Assert.False(ring.DiscardFrame(f1));

            // Retired in-flight packet f2 can also be discarded cleanly.
            Assert.True(ring.DiscardFrame(f2));
            Assert.Equal(0, ring.RetiredSlotCount);
            Assert.Equal(1, ring.PendingFrameCount);
            Assert.False(ring.DiscardFrame(f2));

            // Simulate continuous live window-drag resize (10 rapid size steps, always keeping 1 frame in flight)
            // with ZERO VulkanPresentBusyException and ZERO synchronous GPU waits inside EnsureSize!
            var previousPacket = f3;
            for (int step = 0; step < 10; step++)
            {
                int nextW = 200 + step * 17;
                int nextH = 120 + step * 11;
                device.ResetStats();
                ring.EnsureSize(nextW, nextH, PreviewTextureFormat.Rgba8Unorm, forceFallbackReadback: false);
                Assert.Equal(0, device.Stats.GpuWaits);
                var slot = ring.AcquireNextWriteSlot(out int idx);
                device.ClearColor(slot, new NVector4(0.2f, 0.4f, 0.8f, 1f));
                var nextPacket = ring.EndFrameAndBuildPacket(idx);
                Assert.True(ring.DiscardFrame(previousPacket));
                previousPacket = nextPacket;
            }
            Assert.True(ring.DiscardFrame(previousPacket));
            Assert.Equal(0, ring.PendingFrameCount);
            Assert.Equal(0, ring.RetiredSlotCount);

            // Also verify fence-mode consumer completion (FlushSlotForNonSemaphoreConsumer + NotifyConsumerCompleted)
            // on a retired slot.
            var fFence = RenderIntoRing(160, 90, new NVector4(0.5f, 0.5f, 0.1f, 1f));
            var fResized = RenderIntoRing(224, 126, new NVector4(0.1f, 0.5f, 0.5f, 1f));
            Assert.Equal(1, ring.RetiredSlotCount);
            Assert.True(ring.FlushSlotForNonSemaphoreConsumer(fFence));
            Assert.True(ring.NotifyConsumerCompleted(fFence, false));
            Assert.Equal(0, ring.RetiredSlotCount);
            Assert.False(ring.NotifyConsumerCompleted(fFence, false));
            Assert.True(ring.DiscardFrame(fResized));
            Assert.Equal(0, ring.PendingFrameCount);
            Assert.Equal(0, ring.RetiredSlotCount);
        }

        var handlesAfter = VulkanZeroCopyHandleTracker.CaptureSnapshot();
        Assert.Equal(handlesBefore.ActiveUnclosed, handlesAfter.ActiveUnclosed);
    }

    // -------------------------------------------------------------------------
    // 5. FallbackPBR Mid-Pass CB-Ring Wrap Rebind Regression Test
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("DX11")]
    [InlineData("Vulkan")]
    public void FallbackPbr_MidPassCbRingWrap_RebindsSceneFrameCbWithExactPixelParity(string backend)
    {
        if (backend == "DX11" && !IsD3D11Available()) return;
        if (backend == "Vulkan" && !IsVulkanAvailable()) return;

        using IShaderPreviewDevice device = backend == "Vulkan"
            ? GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Vulkan)
            : GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Direct3D11);
        using var scope = device.EnterContextScope();
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);

        // Two simple single-triangle meshes so alternating meshes stay on the non-instanced FallbackPBR pipeline
        // without collapsing into instanced batches, forcing 17,000+ draws (> 4 MiB CB ring) to wrap mid-pass!
        var (cubeVerts, cubeIndices) = BuildUnitCube();
        ShaderPreviewRenderer.Vertex[] tinyVerts =
        [
            new() { Position = new NVector4(0f, 0f, 0f, 1f), Normal = new NVector4(0f, 0f, 1f, 0f), Tangent = new NVector4(1f, 0f, 0f, 1f), Color = NVector4.One },
            new() { Position = new NVector4(0.01f, 0f, 0f, 1f), Normal = new NVector4(0f, 0f, 1f, 0f), Tangent = new NVector4(1f, 0f, 0f, 1f), Color = NVector4.One },
            new() { Position = new NVector4(0f, 0.01f, 0f, 1f), Normal = new NVector4(0f, 0f, 1f, 0f), Tangent = new NVector4(1f, 0f, 0f, 1f), Color = NVector4.One }
        ];
        uint[] tinyIndices = [0, 1, 2];

        renderer.AddMesh(1, tinyVerts, tinyIndices);
        renderer.AddMesh(2, tinyVerts, tinyIndices);
        renderer.AddMesh(3, cubeVerts, cubeIndices);

        // Use one shared FallbackPBR material so pipeline AND material sampler never change across the wrap!
        renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(0.05f, 0.95f, 0.1f, 1f),
            EmissionColorLinear: new NVector4(0.02f, 0.9f, 0.05f, 1f),
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            Metallic: 0.0f,
            Smoothness: 0.2f));

        var (view, proj, eye) = CreateCamera(new NVector3(0f, 0f, 3.0f), NVector3.Zero);
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            RequireCpuReadback = true
        };

        // 1. Reference frame: single foreground green cube (no ring wrap).
        var refFrame = renderer.Render(
            [new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 3, WorldUnity: NMatrix.Identity, ViewDepth: 3f, IsFallbackPbr: true)],
            view, proj, eye, 64, 64, 0f, CancellationToken.None, opts);
        var refCenter = SampleCenter(refFrame.RgbaPixels, 64, 64);
        Assert.True(refCenter.G > refCenter.R + 40 && refCenter.G > refCenter.B + 40,
            $"Expected green reference center pixel, got RGBA={refCenter}.");

        // 2. Wrap frame: 17,000 tiny background draws (off-center, alternating mesh keys 1 & 2) exceeding 4 MiB CB ring,
        // followed by the foreground cube drawn AFTER the mid-pass CB-ring wrap on the exact same pipeline & sampler!
        const int fillerCount = 17_000;
        var wrapDraws = new Scene3DShaderDraw[fillerCount + 1];
        var offCenterWorld = NMatrix.CreateTranslation(20f, 20f, -20f);
        for (int i = 0; i < fillerCount; i++)
        {
            wrapDraws[i] = new Scene3DShaderDraw(
                i,
                MaterialKey: 1,
                MeshKey: (i & 1) == 0 ? 1 : 2,
                WorldUnity: offCenterWorld,
                ViewDepth: 25f,
                IsFallbackPbr: true);
        }
        wrapDraws[fillerCount] = new Scene3DShaderDraw(
            fillerCount,
            MaterialKey: 1,
            MeshKey: 3,
            WorldUnity: NMatrix.Identity,
            ViewDepth: 3f,
            IsFallbackPbr: true);

        var wrapFrame = renderer.Render(wrapDraws, view, proj, eye, 64, 64, 0.016f, CancellationToken.None, opts);
        var wrapCenter = SampleCenter(wrapFrame.RgbaPixels, 64, 64);
        _output.WriteLine($"{backend} CB-ring wrap test: refCenter={refCenter}, wrapCenter={wrapCenter}");

        // Without SceneFrameCb rebind after wrap, the foreground cube vanishes completely (ViewProj=0).
        Assert.InRange(Math.Abs(wrapCenter.R - refCenter.R), 0, 2);
        Assert.InRange(Math.Abs(wrapCenter.G - refCenter.G), 0, 2);
        Assert.InRange(Math.Abs(wrapCenter.B - refCenter.B), 0, 2);
        Assert.Equal(255, wrapCenter.A);
    }

    // -------------------------------------------------------------------------
    // 6. Scene3DPreviewViewModel.LoadSnapshot Stale-Event Suppression
    // -------------------------------------------------------------------------

    [Fact]
    public void Scene3DPreviewViewModel_LoadSnapshot_SuppressesStaleEventsWhenRaiseFiltersChangedIsFalse()
    {
        var vm = new Scene3DPreviewViewModel();
        var camA = new Scene3DCameraInfo(
            Source: new Scene3DAssetRef("sceneA.assets", 1001, "sceneA.assets#1001"),
            Name: "MainCamera",
            PositionRH: NVector3.Zero,
            ForwardRH: -NVector3.UnitZ,
            UpRH: NVector3.UnitY,
            NearClip: 0.1f,
            FarClip: 100f,
            FieldOfView: 60f,
            OrthographicSize: null,
            CullingMask: uint.MaxValue,
            IsActive: true,
            IsMain: true,
            IsOverlay: false,
            Lens: null,
            Grading: null);

        var snapA = new Scene3DPreviewSnapshot
        {
            SceneTitle = "SceneA",
            Environment = new Scene3DEnvironmentInfo { Cameras = [camA] }
        };
        var snapB = new Scene3DPreviewSnapshot
        {
            SceneTitle = "SceneB"
        };

        vm.LoadSnapshot(snapA);
        Assert.Equal(2, vm.CameraChoices.Count);
        vm.SelectedCamera = vm.CameraChoices[1];
        Assert.False(vm.IsStudioCamera);

        int filtersChanged = 0;
        int cameraChanged = 0;
        vm.FiltersChanged += () => filtersChanged++;
        vm.CameraChanged += () => cameraChanged++;

        // Scene-to-scene switch suppresses stale FiltersChanged/CameraChanged while updating all bound properties.
        vm.LoadSnapshot(snapB, raiseFiltersChanged: false);
        Assert.Equal(0, filtersChanged);
        Assert.Equal(0, cameraChanged);
        Assert.Equal("SceneB", vm.SceneTitle);
        Assert.True(vm.IsStudioCamera);
        Assert.Equal(Scene3DCameraChoice.Studio, vm.SelectedCamera);
        Assert.True(vm.IsSceneModeActive);

        // Default raiseFiltersChanged: true preserves existing behavior.
        vm.LoadSnapshot(snapA);
        Assert.Equal(1, filtersChanged);
    }

    // -------------------------------------------------------------------------
    // 7. WorkspaceTabsViewModel Debounced Background Persistence & Clean Flush
    // -------------------------------------------------------------------------

    [Fact]
    public async Task WorkspaceTabsViewModel_DebouncedBackgroundSave_CoalescesAndFlushesCleanly()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"AssetStudio_TabDebounce_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string storePath = Path.Combine(tempDir, "workspace-productivity.json");
            var store = new WorkspaceProductivityStore(storePath);

            string expectedActiveTabId;
            using (var vm = new WorkspaceTabsViewModel(store, initialProjectKey: "proj-debounce"))
            {
                vm.SaveDebounceDelay = TimeSpan.FromMilliseconds(100);

                // Burst of 15 rapid tab mutations should coalesce rather than perform 15 synchronous disk writes.
                for (int i = 0; i < 15; i++)
                {
                    var tab = vm.OpenNewTab(new WorkspaceTabContext
                    {
                        Title = $"SceneTab_{i}",
                        AssetUniqueId = $"level{i}.assets#{100 + i}",
                        PathId = 100 + i,
                        AssetType = "Mesh",
                        SerializedFileName = $"level{i}.assets",
                        ActiveLeftTab = WorkspaceLeftTab.SceneHierarchy,
                        ActiveRightTab = WorkspaceRightTab.Preview
                    });
                    vm.ActivateTab(tab);
                }

                Assert.True(vm.CompletedBackgroundSaveCount < 15,
                    $"Expected coalesced background saves, observed {vm.CompletedBackgroundSaveCount} writes.");
                expectedActiveTabId = vm.ActiveTabId;

                // Explicit FlushPendingSave guarantees immediate disk visibility with zero .tmp leftovers.
                vm.FlushPendingSave();
                Assert.False(vm.HasPendingBackgroundSave);
                Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));

                var checkStore = new WorkspaceProductivityStore(storePath);
                var persisted = checkStore.GetProjectWorkspaceTabsState("proj-debounce");
                Assert.Equal(16, persisted.Tabs.Count);
                Assert.Equal(expectedActiveTabId, persisted.ActiveTabId);

                // Switching projects must flush pending changes for the previous project first.
                vm.TogglePinTab(vm.ActiveTab!);
                vm.LoadForProject("proj-second");
                Assert.False(vm.HasPendingBackgroundSave);

                var checkAfterSwitch = new WorkspaceProductivityStore(storePath);
                var alphaState = checkAfterSwitch.GetProjectWorkspaceTabsState("proj-debounce");
                Assert.Contains(alphaState.Tabs, t => t.TabId == expectedActiveTabId && t.IsPinned);

                // Schedule a save on proj-second and verify debounced background write completes asynchronously.
                vm.OpenNewTab(new WorkspaceTabContext
                {
                    Title = "SecondProjTab",
                    AssetUniqueId = "second.assets#42",
                    PathId = 42,
                    AssetType = "Texture2D",
                    SerializedFileName = "second.assets"
                });
                await Task.Delay(250);
            }

            // Dispose flushes cleanly and leaves zero stray temp files.
            Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));
            var finalStore = new WorkspaceProductivityStore(storePath);
            var secondState = finalStore.GetProjectWorkspaceTabsState("proj-second");
            Assert.Equal(2, secondState.Tabs.Count);
            Assert.Contains(secondState.Tabs, t => t.Title == "SecondProjTab");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ResizeDebouncer_DiscreteResizeRendersImmediately_ContinuousDragCoalescesUntilSettle()
    {
        var debouncer = new Scene3DShaderResizeDebouncer(debounceMs: 65.0);

        // Initial scene open renders immediately with zero artificial delay.
        Assert.False(debouncer.ShouldDeferResize(1280, 720, nowMs: 0.0));
        debouncer.MarkRenderScheduled(1280, 720, nowMs: 0.0);
        Assert.False(debouncer.IsResizePending);

        // Single discrete Maximize after quiet period renders immediately on the very first tick.
        Assert.False(debouncer.ShouldDeferResize(1920, 1080, nowMs: 1000.0));
        debouncer.MarkRenderScheduled(1920, 1080, nowMs: 1000.0);
        Assert.False(debouncer.IsResizePending);

        // Single discrete Restore after quiet period also renders immediately.
        Assert.False(debouncer.ShouldDeferResize(1280, 720, nowMs: 2000.0));
        debouncer.MarkRenderScheduled(1280, 720, nowMs: 2000.0);

        // Continuous window/splitter drag: 1st pixel step renders immediately, subsequent 16 ms drag steps coalesce.
        double t = 3000.0;
        Assert.False(debouncer.ShouldDeferResize(1284, 720, nowMs: t));
        debouncer.MarkRenderScheduled(1284, 720, nowMs: t);

        int deferredDuringDrag = 0;
        int renderedDuringDrag = 0;
        for (int step = 1; step <= 20; step++)
        {
            t += 16.0;
            int w = 1284 + step * 16;
            int h = 720 + step * 9;
            if (debouncer.ShouldDeferResize(w, h, nowMs: t))
            {
                deferredDuringDrag++;
            }
            else
            {
                renderedDuringDrag++;
                debouncer.MarkRenderScheduled(w, h, nowMs: t);
            }
        }

        Assert.Equal(20, deferredDuringDrag);
        Assert.Equal(0, renderedDuringDrag);
        Assert.True(debouncer.IsResizePending);

        int finalW = 1284 + 20 * 16;
        int finalH = 720 + 20 * 9;

        // While drag has paused for < 65 ms, ticks stay deferred so RAF remains armed with zero GPU churn.
        Assert.True(debouncer.ShouldDeferResize(finalW, finalH, nowMs: t + 16.0));
        Assert.True(debouncer.ShouldDeferResize(finalW, finalH, nowMs: t + 48.0));
        Assert.True(debouncer.ShouldDeferResize(finalW, finalH, nowMs: t + 64.0));

        // Exactly at 65 ms after the last size change, the debouncer settles and releases ONE native-res render.
        Assert.False(debouncer.ShouldDeferResize(finalW, finalH, nowMs: t + 65.0));
        debouncer.MarkRenderScheduled(finalW, finalH, nowMs: t + 65.0);
        Assert.False(debouncer.IsResizePending);

        // Dragging back to the already-rendered target size clears pending resize immediately without reallocation.
        double drag2 = t + 500.0;
        Assert.False(debouncer.ShouldDeferResize(finalW + 10, finalH, nowMs: drag2));
        debouncer.MarkRenderScheduled(finalW + 10, finalH, nowMs: drag2);
        Assert.True(debouncer.ShouldDeferResize(finalW + 40, finalH, nowMs: drag2 + 16.0));
        Assert.False(debouncer.ShouldDeferResize(finalW + 10, finalH, nowMs: drag2 + 32.0));
        Assert.False(debouncer.IsResizePending);

        // Reset restores immediate first-frame rendering for a new scene.
        debouncer.Reset();
        Assert.False(debouncer.ShouldDeferResize(800, 600, nowMs: drag2 + 40.0));
        Assert.False(debouncer.IsResizePending);
    }

    [Fact]
    public void CanRecycleScene3DShaderWorker_RecyclesHealthyMatchingBackend_RejectsMismatchesAndFailures()
    {
        // Healthy Direct3D11 worker with matching shared-present mode and adapter LUID -> recycle.
        Assert.True(MainWindow.CanRecycleScene3DShaderWorker(
            hasWorker: true,
            workerExited: false,
            deviceFailed: false,
            workerBackendKind: ShaderPreviewBackendKind.Direct3D11,
            preferredBackend: ShaderPreviewBackendKind.Direct3D11,
            workerOpenGlViewportMatches: true,
            workerUsesVulkanZeroCopy: false,
            workerCreatedWithSharedPresent: true,
            desiredEnableSharedPresent: true,
            workerAdapterLuid: 0x1234L,
            desiredAdapterLuid: 0x1234L));

        // Healthy Vulkan zero-copy worker with matching LUID -> recycle.
        Assert.True(MainWindow.CanRecycleScene3DShaderWorker(
            hasWorker: true,
            workerExited: false,
            deviceFailed: false,
            workerBackendKind: ShaderPreviewBackendKind.Vulkan,
            preferredBackend: ShaderPreviewBackendKind.Vulkan,
            workerOpenGlViewportMatches: true,
            workerUsesVulkanZeroCopy: true,
            workerCreatedWithSharedPresent: false,
            desiredEnableSharedPresent: false,
            workerAdapterLuid: 0x5678L,
            desiredAdapterLuid: 0x5678L));

        // Healthy OpenGL worker with matching active viewport -> recycle.
        Assert.True(MainWindow.CanRecycleScene3DShaderWorker(
            hasWorker: true,
            workerExited: false,
            deviceFailed: false,
            workerBackendKind: ShaderPreviewBackendKind.OpenGL,
            preferredBackend: ShaderPreviewBackendKind.OpenGL,
            workerOpenGlViewportMatches: true,
            workerUsesVulkanZeroCopy: false,
            workerCreatedWithSharedPresent: false,
            desiredEnableSharedPresent: false,
            workerAdapterLuid: null,
            desiredAdapterLuid: null));

        // Backend switch (D3D11 -> Vulkan) -> must recreate.
        Assert.False(MainWindow.CanRecycleScene3DShaderWorker(
            hasWorker: true,
            workerExited: false,
            deviceFailed: false,
            workerBackendKind: ShaderPreviewBackendKind.Direct3D11,
            preferredBackend: ShaderPreviewBackendKind.Vulkan,
            workerOpenGlViewportMatches: true,
            workerUsesVulkanZeroCopy: false,
            workerCreatedWithSharedPresent: true,
            desiredEnableSharedPresent: false,
            workerAdapterLuid: 0x1234L,
            desiredAdapterLuid: 0x1234L));

        // Adapter LUID mismatch -> must recreate.
        Assert.False(MainWindow.CanRecycleScene3DShaderWorker(
            hasWorker: true,
            workerExited: false,
            deviceFailed: false,
            workerBackendKind: ShaderPreviewBackendKind.Direct3D11,
            preferredBackend: ShaderPreviewBackendKind.Direct3D11,
            workerOpenGlViewportMatches: true,
            workerUsesVulkanZeroCopy: false,
            workerCreatedWithSharedPresent: true,
            desiredEnableSharedPresent: true,
            workerAdapterLuid: 0x1234L,
            desiredAdapterLuid: 0x9999L));

        // Shared present upgrade -> must recreate.
        Assert.False(MainWindow.CanRecycleScene3DShaderWorker(
            hasWorker: true,
            workerExited: false,
            deviceFailed: false,
            workerBackendKind: ShaderPreviewBackendKind.Direct3D11,
            preferredBackend: ShaderPreviewBackendKind.Direct3D11,
            workerOpenGlViewportMatches: true,
            workerUsesVulkanZeroCopy: false,
            workerCreatedWithSharedPresent: false,
            desiredEnableSharedPresent: true,
            workerAdapterLuid: 0x1234L,
            desiredAdapterLuid: 0x1234L));

        // OpenGL viewport changed -> must recreate.
        Assert.False(MainWindow.CanRecycleScene3DShaderWorker(
            hasWorker: true,
            workerExited: false,
            deviceFailed: false,
            workerBackendKind: ShaderPreviewBackendKind.OpenGL,
            preferredBackend: ShaderPreviewBackendKind.OpenGL,
            workerOpenGlViewportMatches: false,
            workerUsesVulkanZeroCopy: false,
            workerCreatedWithSharedPresent: false,
            desiredEnableSharedPresent: false,
            workerAdapterLuid: null,
            desiredAdapterLuid: null));

        // Fatal device failure or exited worker -> must recreate.
        Assert.False(MainWindow.CanRecycleScene3DShaderWorker(
            hasWorker: true,
            workerExited: false,
            deviceFailed: true,
            workerBackendKind: ShaderPreviewBackendKind.Vulkan,
            preferredBackend: ShaderPreviewBackendKind.Vulkan,
            workerOpenGlViewportMatches: true,
            workerUsesVulkanZeroCopy: true,
            workerCreatedWithSharedPresent: false,
            desiredEnableSharedPresent: false,
            workerAdapterLuid: 0x5678L,
            desiredAdapterLuid: 0x5678L));

        Assert.False(MainWindow.CanRecycleScene3DShaderWorker(
            hasWorker: true,
            workerExited: true,
            deviceFailed: false,
            workerBackendKind: ShaderPreviewBackendKind.Vulkan,
            preferredBackend: ShaderPreviewBackendKind.Vulkan,
            workerOpenGlViewportMatches: true,
            workerUsesVulkanZeroCopy: true,
            workerCreatedWithSharedPresent: false,
            desiredEnableSharedPresent: false,
            workerAdapterLuid: 0x5678L,
            desiredAdapterLuid: 0x5678L));
    }

    private sealed record SyntheticPassDef(
        string passName,
        string mode,
        (string[] Keywords, ShaderPreviewStage Stage)[] vertexVariants,
        (string[] Keywords, ShaderPreviewStage Stage)[] pixelVariants)
        : ShaderPreviewPassDefinition(PassType.Normal, passName, mode, "", [0], [0])
    {
        public string Mode { get; } = mode;
        public (string[] Keywords, ShaderPreviewStage Stage)[] VertexVariants { get; } = vertexVariants;
        public (string[] Keywords, ShaderPreviewStage Stage)[] PixelVariants { get; } = pixelVariants;
        public ShaderPreviewState State { get; init; } = new();
    }

    private sealed class SyntheticShaderPreviewReader(
        string name,
        ShaderPreviewSubShader[] subShaders,
        Dictionary<string, NVector4> values) : ShaderPreviewReader
    {
        public override string Name => name;
        public override IReadOnlyList<ShaderPreviewSubShader> SubShaders => subShaders;
        public override IReadOnlyDictionary<string, NVector4> Values => values;
        public override IReadOnlyDictionary<string, string> TextureDefaults { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlyDictionary<string, string> Dependencies { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlySet<string> PropertyKeywords { get; } = new HashSet<string>(StringComparer.Ordinal);

        protected override IEnumerable<IReadOnlyList<string>> GetVariantKeywords(ShaderPreviewPassDefinition pass, ShaderPreviewProgramKind kind)
        {
            if (pass is not SyntheticPassDef def) return [];
            return kind switch
            {
                ShaderPreviewProgramKind.Vertex => def.VertexVariants.Select(static v => (IReadOnlyList<string>)v.Keywords),
                ShaderPreviewProgramKind.Pixel => def.PixelVariants.Select(static p => (IReadOnlyList<string>)p.Keywords),
                _ => []
            };
        }

        public override LegacyShaderPreviewPass PreparePass(
            ShaderPreviewSubShader subShader,
            ShaderPreviewPassDefinition pass,
            IReadOnlySet<string> enabledKeywords,
            IReadOnlyDictionary<string, NVector4> passValues)
        {
            var def = (SyntheticPassDef)pass;
            var vMatch = MatchVariants(def.VertexVariants, static v => v.Keywords, enabledKeywords, pass, ShaderPreviewProgramKind.Vertex)[0];
            var pMatch = MatchVariants(def.PixelVariants, static p => p.Keywords, enabledKeywords, pass, ShaderPreviewProgramKind.Pixel)[0];
            var merged = vMatch.Keywords.Concat(pMatch.Keywords).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            return new LegacyShaderPreviewPass(Name, def.Name, def.Mode, merged, def.State, vMatch.Stage, pMatch.Stage);
        }
    }
}
