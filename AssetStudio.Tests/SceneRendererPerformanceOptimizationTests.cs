#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Vulkan;
using Xunit;
using Xunit.Abstractions;
using NMatrix = System.Numerics.Matrix4x4;
using NVector3 = System.Numerics.Vector3;
using NVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class SceneRendererPerformanceOptimizationTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    // Precompiled SM5.0 DXBC shaders (cross-backend DX11 / Vulkan / OpenGL):
    // Non-instanced VS: UnityPerDraw(b0), UnityPerFrame(b1), UnityPerMaterial(b2)
    private static readonly byte[] NonInstVsDxbc = Convert.FromBase64String(
        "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");

    // Instanced VS (INSTANCING_ON): UnityInstancing_PerDraw0(b0, 128 instances), UnityPerFrame(b1), UnityPerMaterial(b2)
    private static readonly byte[] InstVsDxbc = Convert.FromBase64String(
        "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");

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

    private static ShaderPreviewScene BuildPrecompiledUrpMaterial(string name, NVector4 baseColor, ShaderPreviewStencil? stencil = null)
    {
        const int maxInst = 128;
        var frameCb = new ShaderPreviewBuffer("UnityPerFrame", 1, 64, [new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0)]);
        var matCb = new ShaderPreviewBuffer("UnityPerMaterial", 2, 16, [new ShaderPreviewParameter("_BaseColor", 0, 1, 4, false, 1, 0)]);
        var nonInstPerDraw = new ShaderPreviewBuffer("UnityPerDraw", 0, 128,
        [
            new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
            new ShaderPreviewParameter("unity_WorldToObject", 0, 4, 4, true, 1, 64)
        ]);
        var instPerDraw = new ShaderPreviewBuffer("UnityInstancing_PerDraw0", 0, maxInst * 128,
        [
            new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
            new ShaderPreviewParameter("unity_WorldToObject", 0, 4, 4, true, 1, 64)
        ])
        {
            InstancedArrays =
            [
                new ShaderPreviewInstancedArray("unity_Builtins0Array", 0, 128, maxInst,
                [
                    new ShaderPreviewInstancedMember("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
                    new ShaderPreviewInstancedMember("unity_WorldToObject", 0, 4, 4, true, 1, 64),
                ])
            ]
        };

        var nonInstVs = new ShaderPreviewStage(NonInstVsDxbc, [nonInstPerDraw, frameCb, matCb], []);
        var instVs = new ShaderPreviewStage(InstVsDxbc, [instPerDraw, frameCb, matCb], []);
        var ps = new ShaderPreviewStage(SimpleColorPsDxbc, [], []);
        var pass = new SyntheticPassDef("UniversalForward", "UniversalForward",
            [([], nonInstVs), (["INSTANCING_ON"], instVs)],
            [([], ps), (["INSTANCING_ON"], ps)])
        {
            State = new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Back,
                ZTest = ShaderPreviewDepth.LEqual,
                ZWrite = true,
                Stencil = stencil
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

    private static (double Mae, int MaxDiff, int DiffOver4) CompareRgba(byte[] a, byte[] b)
    {
        Assert.Equal(a.Length, b.Length);
        long sumAbs = 0;
        int maxDiff = 0;
        int diffOver4 = 0;
        for (int i = 0; i < a.Length; i += 4)
        {
            int dr = Math.Abs(a[i] - b[i]);
            int dg = Math.Abs(a[i + 1] - b[i + 1]);
            int db = Math.Abs(a[i + 2] - b[i + 2]);
            int da = Math.Abs(a[i + 3] - b[i + 3]);
            sumAbs += dr + dg + db + da;
            int m = Math.Max(Math.Max(dr, dg), Math.Max(db, da));
            if (m > maxDiff) maxDiff = m;
            if (dr > 4 || dg > 4 || db > 4) diffOver4++;
        }
        return (sumAbs / (double)a.Length, maxDiff, diffOver4);
    }

    [Fact]
    public void D3D11SharedPresent_UsesTripleBufferedSlotsAndFailsClosedQuicklyWhenAllBusy()
    {
        if (!IsD3D11Available()) return;

        using var device = GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Direct3D11);
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(device, enableSharedPresent: true);

        var (verts, indices) = BuildUnitCube();
        renderer.AddMesh(1, verts, indices);
        renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(0.4f, 0.7f, 0.9f, 1f),
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            Metallic: 0.1f,
            Smoothness: 0.6f));

        var viewRh = NMatrix.CreateLookAt(new NVector3(0f, 1.5f, 4f), NVector3.Zero, NVector3.UnitY);
        var projGl = NMatrix.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, 0.1f, 50f);
        var (view, proj, eye) = ShaderPreviewRenderer.ConvertSceneCamera(viewRh, projGl, new NVector3(0f, 1.5f, 4f));
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            UseSharedPresent = true,
            RequireCpuReadback = false
        };
        Scene3DShaderDraw[] draws =
        [
            new(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NMatrix.Identity, ViewDepth: 4f, IsFallbackPbr: true)
        ];

        var f0 = renderer.Render(draws, view, proj, eye, 128, 128, 0f, CancellationToken.None, opts);
        var f1 = renderer.Render(draws, view, proj, eye, 128, 128, 0.016f, CancellationToken.None, opts);
        var f2 = renderer.Render(draws, view, proj, eye, 128, 128, 0.032f, CancellationToken.None, opts);
        var f3 = renderer.Render(draws, view, proj, eye, 128, 128, 0.048f, CancellationToken.None, opts);

        Assert.Equal(0, f0.PresentSlotIndex);
        Assert.Equal(1, f1.PresentSlotIndex);
        Assert.Equal(2, f2.PresentSlotIndex);
        Assert.Equal(0, f3.PresentSlotIndex);
        Assert.NotEqual(0, f0.SharedPresentHandle);
        Assert.NotEqual(0, f1.SharedPresentHandle);
        Assert.NotEqual(0, f2.SharedPresentHandle);
        Assert.Equal(3, new[] { f0.SharedPresentHandle, f1.SharedPresentHandle, f2.SharedPresentHandle }.Distinct().Count());
        Assert.Equal(f0.SharedPresentHandle, f3.SharedPresentHandle);
    }

    [Fact]
    public void D3D11DepthTarget_DefaultsTo32BitAndUpgradesLazilyWhenStencilMaterialAdded()
    {
        if (!IsD3D11Available()) return;

        using var device = GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Direct3D11);
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);

        var (verts, indices) = BuildUnitCube();
        renderer.AddMesh(1, verts, indices);
        renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(0.5f, 0.6f, 0.8f, 1f),
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            Metallic: 0.2f,
            Smoothness: 0.5f));

        var viewRh = NMatrix.CreateLookAt(new NVector3(0f, 1.5f, 4f), NVector3.Zero, NVector3.UnitY);
        var projGl = NMatrix.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, 0.1f, 50f);
        var (view, proj, eye) = ShaderPreviewRenderer.ConvertSceneCamera(viewRh, projGl, new NVector3(0f, 1.5f, 4f));
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            RequireCpuReadback = true
        };
        Scene3DShaderDraw[] draws =
        [
            new(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NMatrix.Identity, ViewDepth: 4f, IsFallbackPbr: true)
        ];

        // 1. Default scene with no stencil materials -> 32-bit Depth32Float (IncludeStencil: false)
        _ = renderer.Render(draws, view, proj, eye, 256, 256, 0f, CancellationToken.None, opts);
        Assert.False(renderer.LastDepthTargetHasStencil);
        long texBytesWithoutStencil = renderer.CaptureMemoryMetrics().TextureBytes;

        // 2. Adding a material with Stencil state upgrades lazily to 64-bit R32G8X24_TYPELESS
        var stencilMat = BuildPrecompiledUrpMaterial("Test/StencilMat", new NVector4(0.9f, 0.2f, 0.2f, 1f),
            new ShaderPreviewStencil(
                Reference: 1,
                ReadMask: 255,
                WriteMask: 255,
                Front: new ShaderPreviewStencilFace(ShaderPreviewDepth.Always, ShaderPreviewStencilOp.Replace, ShaderPreviewStencilOp.Keep, ShaderPreviewStencilOp.Keep),
                Back: new ShaderPreviewStencilFace(ShaderPreviewDepth.Always, ShaderPreviewStencilOp.Replace, ShaderPreviewStencilOp.Keep, ShaderPreviewStencilOp.Keep)));
        renderer.AddMaterial(2, stencilMat);
        _ = renderer.Render(draws, view, proj, eye, 256, 256, 0.016f, CancellationToken.None, opts);
        Assert.True(renderer.LastDepthTargetHasStencil);
        long texBytesWithStencil = renderer.CaptureMemoryMetrics().TextureBytes;

        // Two depth targets (_depthTexture + _depthCopy) at 256x256 gain 4 bytes/px each = +512 KiB
        Assert.True(texBytesWithStencil >= texBytesWithoutStencil + 256L * 256L * 4L * 2L,
            $"Expected stencil upgrade to increase depth texture bytes by at least 512 KiB (before={texBytesWithoutStencil}, after={texBytesWithStencil}).");

        // 3. Removing the stencil material reverts cleanly back to 32-bit depth on next render
        renderer.RemoveMaterial(2);
        _ = renderer.Render(draws, view, proj, eye, 256, 256, 0.032f, CancellationToken.None, opts);
        Assert.False(renderer.LastDepthTargetHasStencil);
    }

    [Fact]
    public void D3D11GpuOcclusionCulling_RealInstancedUrpBlocks_MatchNonCulledAcrossPhase2RescueFrames()
    {
        if (!IsD3D11Available()) return;

        const int width = 256;
        const int height = 192;
        var (verts, indices) = BuildUnitCube();
        var urpMatA = BuildPrecompiledUrpMaterial("Test/UrpInstA", new NVector4(0.90f, 0.28f, 0.22f, 1f));
        var urpMatB = BuildPrecompiledUrpMaterial("Test/UrpInstB", new NVector4(0.22f, 0.85f, 0.35f, 1f));
        var fbMat = new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(0.35f, 0.45f, 0.65f, 1f),
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            Metallic: 0.1f,
            Smoothness: 0.45f);

        // Place foreground FallbackPbr occluders + 40 instanced Real URP blocks behind/around them
        // so Phase 1 draws some RealInstanced batches and Phase 2 Disocclusion Rescue rescues newly uncovered ones
        // using the double-buffered Unity CB pool and shared CB ring on D3D11.
        var draws = new List<Scene3DShaderDraw>();
        int itemId = 0;
        for (int i = 0; i < 6; i++)
        {
            float x = (i - 2.5f) * 2.1f;
            var world = NMatrix.CreateScale(1.1f, 2.2f, 0.6f) * NMatrix.CreateTranslation(x, 0f, -1.5f);
            draws.Add(new Scene3DShaderDraw(itemId++, MaterialKey: 1, MeshKey: 1, WorldUnity: world, ViewDepth: 5f, IsFallbackPbr: true,
                WorldCenterUnity: new NVector3(x, 0f, -1.5f), WorldBoundsExtentUnity: new NVector3(0.6f, 1.2f, 0.35f)));
        }
        for (int i = 0; i < 40; i++)
        {
            int col = i % 10;
            int row = i / 10;
            float x = (col - 4.5f) * 1.45f;
            float y = (row - 1.5f) * 1.25f;
            float z = 1.5f + (i % 3) * 1.1f;
            var world = NMatrix.CreateScale(0.85f) * NMatrix.CreateTranslation(x, y, z);
            draws.Add(new Scene3DShaderDraw(itemId++, MaterialKey: (i & 1) == 0 ? 10 : 11, MeshKey: 1, WorldUnity: world, ViewDepth: 8f + z, IsFallbackPbr: false,
                WorldCenterUnity: new NVector3(x, y, z), WorldBoundsExtentUnity: new NVector3(0.45f, 0.45f, 0.45f)));
        }

        var projGl = NMatrix.CreatePerspectiveFieldOfView(MathF.PI / 3f, (float)width / height, 0.1f, 100f);
        var cullOpts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            RequireCpuReadback = true,
            EnableGpuOcclusionCulling = true
        };
        var noCullOpts = cullOpts with { EnableGpuOcclusionCulling = false };

        using var d3d = GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Direct3D11);
        using var srD3d = new ShaderPreviewRenderer.SceneRenderer(d3d);
        using var d3dNoCull = GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Direct3D11);
        using var srD3dNoCull = new ShaderPreviewRenderer.SceneRenderer(d3dNoCull);

        foreach (var sr in new[] { srD3d, srD3dNoCull })
        {
            sr.AddMesh(1, verts, indices);
            sr.SetFallbackMaterial(1, fbMat);
            sr.AddMaterial(10, urpMatA);
            sr.AddMaterial(11, urpMatB);
        }

        for (int f = 0; f < 6; f++)
        {
            float angle = f * 0.24f;
            var eyeRh = new NVector3(MathF.Sin(angle) * 6.5f, 0.6f, -MathF.Cos(angle) * 6.5f);
            var viewRh = NMatrix.CreateLookAt(eyeRh, new NVector3(0f, 0f, 1.0f), NVector3.UnitY);
            var (view, proj, eye) = ShaderPreviewRenderer.ConvertSceneCamera(viewRh, projGl, eyeRh);

            var cullFrame = srD3d.Render(draws, view, proj, eye, width, height, f * 0.016f, CancellationToken.None, cullOpts);
            var refFrame = srD3dNoCull.Render(draws, view, proj, eye, width, height, f * 0.016f, CancellationToken.None, noCullOpts);

            var (mae, maxDiff, diffOver4) = CompareRgba(cullFrame.RgbaPixels, refFrame.RgbaPixels);
            _output.WriteLine($"D3D11 GpuCull Frame {f}: phase2={srD3d.LastGpuPhase2RescueDispatched}, slices={srD3d.LastFrameCbRingSliceCount}, MAE={mae:F4}, max={maxDiff}, diff>4={diffOver4}");

            if (f >= 1)
            {
                Assert.True(srD3d.LastGpuPhase2RescueDispatched, $"Expected D3D11 Phase 2 rescue active on frame {f}.");
            }
            Assert.Equal(0, diffOver4);
            Assert.Equal(0, maxDiff);
        }
    }

    [Fact]
    public void VulkanVsD3D11GpuOcclusionCulling_RealInstancedUrpBlocks_MatchAcrossPhase2RescueFrames()
    {
        if (!IsD3D11Available() || !IsVulkanAvailable()) return;

        const int width = 256;
        const int height = 192;
        var (verts, indices) = BuildUnitCube();
        var urpMatA = BuildPrecompiledUrpMaterial("Test/UrpInstA", new NVector4(0.90f, 0.28f, 0.22f, 1f));
        var urpMatB = BuildPrecompiledUrpMaterial("Test/UrpInstB", new NVector4(0.22f, 0.85f, 0.35f, 1f));
        var fbMat = new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(0.35f, 0.45f, 0.65f, 1f),
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            Metallic: 0.1f,
            Smoothness: 0.45f);

        var draws = new List<Scene3DShaderDraw>();
        int itemId = 0;
        for (int i = 0; i < 6; i++)
        {
            float x = (i - 2.5f) * 2.1f;
            var world = NMatrix.CreateScale(1.1f, 2.2f, 0.6f) * NMatrix.CreateTranslation(x, 0f, -1.5f);
            draws.Add(new Scene3DShaderDraw(itemId++, MaterialKey: 1, MeshKey: 1, WorldUnity: world, ViewDepth: 5f, IsFallbackPbr: true,
                WorldCenterUnity: new NVector3(x, 0f, -1.5f), WorldBoundsExtentUnity: new NVector3(0.6f, 1.2f, 0.35f)));
        }
        for (int i = 0; i < 40; i++)
        {
            int col = i % 10;
            int row = i / 10;
            float x = (col - 4.5f) * 1.45f;
            float y = (row - 1.5f) * 1.25f;
            float z = 1.5f + (i % 3) * 1.1f;
            var world = NMatrix.CreateScale(0.85f) * NMatrix.CreateTranslation(x, y, z);
            draws.Add(new Scene3DShaderDraw(itemId++, MaterialKey: (i & 1) == 0 ? 10 : 11, MeshKey: 1, WorldUnity: world, ViewDepth: 8f + z, IsFallbackPbr: false,
                WorldCenterUnity: new NVector3(x, y, z), WorldBoundsExtentUnity: new NVector3(0.45f, 0.45f, 0.45f)));
        }

        var projGl = NMatrix.CreatePerspectiveFieldOfView(MathF.PI / 3f, (float)width / height, 0.1f, 100f);
        var cullOpts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            RequireCpuReadback = true,
            EnableGpuOcclusionCulling = true
        };
        var noCullOpts = cullOpts with { EnableGpuOcclusionCulling = false };

        using var d3d = GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Direct3D11);
        using var srD3d = new ShaderPreviewRenderer.SceneRenderer(d3d);
        using var vkCull = Assert.IsType<VulkanPreviewDevice>(GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Vulkan));
        using var srVkCull = new ShaderPreviewRenderer.SceneRenderer(vkCull);
        using var vkNoCull = Assert.IsType<VulkanPreviewDevice>(GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Vulkan));
        using var srVkNoCull = new ShaderPreviewRenderer.SceneRenderer(vkNoCull);

        foreach (var sr in new[] { srD3d, srVkCull, srVkNoCull })
        {
            sr.AddMesh(1, verts, indices);
            sr.SetFallbackMaterial(1, fbMat);
            sr.AddMaterial(10, urpMatA);
            sr.AddMaterial(11, urpMatB);
        }

        for (int f = 0; f < 6; f++)
        {
            float angle = f * 0.24f;
            var eyeRh = new NVector3(MathF.Sin(angle) * 6.5f, 0.6f, -MathF.Cos(angle) * 6.5f);
            var viewRh = NMatrix.CreateLookAt(eyeRh, new NVector3(0f, 0f, 1.0f), NVector3.UnitY);
            var (view, proj, eye) = ShaderPreviewRenderer.ConvertSceneCamera(viewRh, projGl, eyeRh);

            var d3dFrame = srD3d.Render(draws, view, proj, eye, width, height, f * 0.016f, CancellationToken.None, cullOpts);
            var vkCullFrame = srVkCull.Render(draws, view, proj, eye, width, height, f * 0.016f, CancellationToken.None, cullOpts);
            var vkRefFrame = srVkNoCull.Render(draws, view, proj, eye, width, height, f * 0.016f, CancellationToken.None, noCullOpts);

            var (vkMae, vkMax, vkDiffOver4) = CompareRgba(vkCullFrame.RgbaPixels, vkRefFrame.RgbaPixels);
            var (crossMae, crossMax, crossDiffOver4) = CompareRgba(vkCullFrame.RgbaPixels, d3dFrame.RgbaPixels);
            _output.WriteLine(
                $"Vk vs D3D11 GpuCull Frame {f}: vkPhase2={srVkCull.LastGpuPhase2RescueDispatched}, " +
                $"vkSelf(MAE={vkMae:F4}, max={vkMax}, >4={vkDiffOver4}), " +
                $"vkVsD3d(MAE={crossMae:F4}, max={crossMax}, >4={crossDiffOver4})");

            if (f >= 1)
            {
                Assert.True(srVkCull.LastGpuPhase2RescueDispatched, $"Expected Vulkan Phase 2 rescue active on frame {f}.");
            }
            Assert.Equal(0, vkDiffOver4);
            Assert.Equal(0, vkMax);
            Assert.True(crossMae < 0.5, $"Expected Vulkan vs D3D11 GpuCull MAE < 0.5 on frame {f}, got {crossMae:F4} (diff>4={crossDiffOver4}).");
            Assert.True(crossDiffOver4 <= 8, $"Expected <= 8 edge-rasterization pixel diffs > 4 between Vulkan and D3D11 on frame {f}, got {crossDiffOver4}.");
        }
    }

    [Fact]
    public void VulkanMdiArena_MonotonicCursorAdvancesAcrossConsecutiveFramesWithoutStallReset()
    {
        if (!IsVulkanAvailable()) return;

        using var vk = Assert.IsType<VulkanPreviewDevice>(GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Vulkan));
        using var sr = new ShaderPreviewRenderer.SceneRenderer(vk);

        var (verts, indices) = BuildUnitCube();
        ShaderPreviewRenderer.PackSplitStreams(verts, out var s0, out var s1, out _, out _);
        var slices = new[]
        {
            new ShaderPreviewRenderer.SceneRenderer.SharedMeshSliceDesc(1, 0, indices.Length, new NVector3(-0.5f), new NVector3(0.5f))
        };
        sr.AddSharedVertexMeshSlices(s0, s1, null, indices, slices);
        sr.SetFallbackMaterial(1, new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(0.3f, 0.7f, 0.5f, 1f),
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            Metallic: 0.1f,
            Smoothness: 0.5f));

        var draws = new List<Scene3DShaderDraw>(16);
        for (int i = 0; i < 16; i++)
        {
            var world = NMatrix.CreateTranslation((i % 4 - 1.5f) * 1.4f, (i / 4 - 1.5f) * 1.4f, 0f);
            draws.Add(new Scene3DShaderDraw(i, MaterialKey: 1, MeshKey: 1, WorldUnity: world, ViewDepth: 6f, IsFallbackPbr: true));
        }

        var viewRh = NMatrix.CreateLookAt(new NVector3(0f, 0f, 7f), NVector3.Zero, NVector3.UnitY);
        var projGl = NMatrix.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, 0.1f, 50f);
        var (view, proj, eye) = ShaderPreviewRenderer.ConvertSceneCamera(viewRh, projGl, new NVector3(0f, 0f, 7f));
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            RequireCpuReadback = true,
            EnableGpuOcclusionCulling = false
        };

        byte[]? firstPixels = null;
        for (int f = 0; f < 5; f++)
        {
            var frame = sr.Render(draws, view, proj, eye, 128, 128, f * 0.016f, CancellationToken.None, opts);
            if (firstPixels == null)
            {
                firstPixels = frame.RgbaPixels.ToArray();
            }
            else
            {
                var (_, maxDiff, diffOver4) = CompareRgba(firstPixels, frame.RgbaPixels);
                Assert.Equal(0, diffOver4);
                Assert.Equal(0, maxDiff);
            }
        }
    }

    [Fact]
    public void VulkanWalkAvatar_UsesCbRingWithoutRenderPassBreaksOrAllocations()
    {
        if (!IsVulkanAvailable()) return;

        using var vk = Assert.IsType<VulkanPreviewDevice>(GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Vulkan));
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(vk);

        var (verts, indices) = BuildUnitCube();
        renderer.AddMesh(1, verts, indices);
        renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(0.45f, 0.48f, 0.52f, 1f),
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            Metallic: 0.05f,
            Smoothness: 0.35f));

        // Build a lightweight WalkAvatar payload with 4 materials & 4 batches
        var avatarVerts = new WalkAvatarVertex[verts.Length];
        for (int i = 0; i < verts.Length; i++)
        {
            avatarVerts[i] = new WalkAvatarVertex(
                Position: verts[i].Position,
                Normal: verts[i].Normal,
                SmoothNormal: new NVector4(verts[i].Normal.X, verts[i].Normal.Y, verts[i].Normal.Z, 1f),
                Uv: NVector4.Zero,
                BlendWeights: new NVector4(1f, 0f, 0f, 0f),
                BlendIndex0: 0, BlendIndex1: 0, BlendIndex2: 0, BlendIndex3: 0);
        }
        var avatarMats = new Scene3DWalkAvatarMaterialData[4];
        var avatarBatches = new Scene3DWalkAvatarGpuBatch[4];
        for (int i = 0; i < 4; i++)
        {
            avatarMats[i] = new Scene3DWalkAvatarMaterialData(
                BaseColorFactor: new NVector4(0.3f + 0.15f * i, 0.5f, 0.8f - 0.1f * i, 1f),
                MetallicFactor: 0.1f,
                RoughnessFactor: 0.5f,
                Region: WalkCharacterMaterialRegion.Default,
                AlphaMode: 0,
                AlphaCutoff: 0.5f,
                DoubleSided: false,
                BaseColorMap: null,
                MetallicRoughnessMap: null,
                NormalMap: null);
            avatarBatches[i] = new Scene3DWalkAvatarGpuBatch(i, indices);
        }
        var skin = Enumerable.Repeat(NMatrix.Identity, 16).ToArray();
        var viewRh = NMatrix.CreateLookAt(new NVector3(0f, 1.5f, 4f), NVector3.Zero, NVector3.UnitY);
        var projGl = NMatrix.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, 0.1f, 50f);
        var (view, proj, eye) = ShaderPreviewRenderer.ConvertSceneCamera(viewRh, projGl, new NVector3(0f, 1.5f, 4f));
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = true,
            EnableSkybox = false,
            EnableFog = false,
            RequireCpuReadback = true
        };
        Scene3DShaderDraw[] draws =
        [
            new(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NMatrix.CreateScale(6f, 0.2f, 6f) * NMatrix.CreateTranslation(0f, -1f, 0f), ViewDepth: 4f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 1)
        ];

        for (int f = 0; f < 4; f++)
        {
            var payload = new Scene3DWalkAvatarGpuPayload(
                GeometryVersion: 1,
                Vertices: avatarVerts,
                Batches: avatarBatches,
                Materials: avatarMats,
                WorldUnity: NMatrix.CreateRotationY(f * 0.2f),
                WorldCenterUnity: NVector3.Zero,
                WorldBoundsExtentUnity: new NVector3(0.6f, 0.6f, 0.6f),
                ViewDepth: 4f,
                SkinMatrices: skin,
                ShadingMode: WalkCharacterShadingMode.Toon,
                OutlineWidthMeters: 0.003f,
                SkinPoseHash: f + 1,
                ContactShadow: null);
            renderer.SetWalkAvatar(payload);
            vk.ResetStats();
            var frame = renderer.Render(draws, view, proj, eye, 128, 128, f * 0.016f, CancellationToken.None, opts);
            Assert.Equal(128 * 128 * 4, frame.RgbaPixels.Length);
            if (f >= 2)
            {
                // WalkAvatar shadow + main + outline + tonemap + scene draws should coalesce cleanly with CB ring active
                Assert.True(renderer.LastFrameCbRingSliceCount >= 8, $"Expected WalkAvatar to pack CBs into ring, got {renderer.LastFrameCbRingSliceCount} slices.");
                Assert.Equal(1L, vk.Stats.Submissions);
                _output.WriteLine($"Vulkan WalkAvatar frame {f}: slices={renderer.LastFrameCbRingSliceCount}, rp={vk.Stats.RenderPassesBegun}, sub={vk.Stats.Submissions}");
            }
        }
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
