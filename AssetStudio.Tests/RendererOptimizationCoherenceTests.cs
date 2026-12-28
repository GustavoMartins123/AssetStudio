using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Lighting;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.SpirV;
using AssetStudio.Avalonia.Services.Vulkan;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Quaternion = System.Numerics.Quaternion;
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

public sealed class RendererOptimizationCoherenceTests
{
    private readonly ITestOutputHelper _output;

    public RendererOptimizationCoherenceTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void HdrpShadowPass_IncludesReconstructedMaterialsAfterPipelineChange()
    {
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
        renderer.SetFallbackMaterial(-1, new FallbackPbrMaterialData(
            Vector4.One, Vector4.Zero, new Vector4(1f, 1f, 0f, 0f)));
        AddCompactBoxMesh(renderer, meshKey: 1);
        var sun = new Scene3DLightInfo("Sun", LightType.Directional, -Vector3.UnitY, Vector3.One, 3f, 0f, true,
            ShadowType: 1) { ShadowCustomResolution = 256 };
        var camera = CreateCamera(new Vector3(0f, 4f, 8.5f), pitchRad: -0.42f, yawRad: MathF.PI);
        var (view, proj, eye) = ConvertCamera(camera, 1f);
        var options = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = true, EnableSkybox = false };
        Scene3DShaderDraw[] draws = [new(0, -1, 1, Matrix4x4.Identity, 8f, IsFallbackPbr: true, StaticShadowCaster: true)];
        var urp = new Scene3DEnvironmentInfo { ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal };
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([sun], true, urp, camera.Position);
        renderer.Render(draws, view, proj, eye, 64, 64, 0f, CancellationToken.None, options, lighting, camera.NearPlane, camera.FarPlane);
        var hdrp = CreateHdrpEnvironment(decals: false, ssao: false);
        lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([sun], true, hdrp, camera.Position);
        renderer.Render(draws, view, proj, eye, 64, 64, 0f, CancellationToken.None, options, lighting, camera.NearPlane, camera.FarPlane);
        Assert.True(renderer.LastFrameHdrpShadowDrawCount > 0);
    }

    [Fact]
    public void LightCookies_GrowToSourceResolutionAndRejectAmbiguousReferences()
    {
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
        var first = new Scene3DAssetRef("shared.assets", 42, "first");
        var second = first with { AssetUniqueId = "second" };
        var small = new ShaderPreviewTexture(8, 8, 1, PreviewTextureFormat.Rgba8Unorm, 4, false,
            new byte[8 * 8 * 4], Filter: 1, Wrap: 1, Anisotropy: 1, MipBias: 0f);
        var large = small with { Width = 513, Height = 128, Pixels = new byte[513 * 128 * 4] };
        renderer.SetLightCookie(first, small);
        Assert.True(renderer.TryGetLightCookieTexture(first, out var original));
        Assert.False(renderer.TryGetLightCookieTexture(second, out _));
        renderer.SetLightCookie(second, large);
        Assert.True(renderer.TryGetLightCookieTexture(first, out var retained));
        Assert.Equal(original, retained);
        Assert.True(renderer.TryGetLightCookieTexture(second, out var resized));
        Assert.NotEqual(retained.Image, resized.Image);
        Assert.False(renderer.TryGetLightCookieTexture(first with { AssetUniqueId = string.Empty }, out _));
        int tileSize = (int)typeof(D3D11ShaderPreviewRenderer.SceneRenderer)
            .GetField("_hdrpCookieTileSize", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(renderer)!;
        Assert.True(tileSize >= large.Width);
    }

    [Fact]
    public void UrpCameraMovement_KeepsSpotShadowsAlignedWithThePackedLights()
    {
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
        renderer.SetFallbackMaterial(-1, new FallbackPbrMaterialData(
            Vector4.One, Vector4.Zero, new Vector4(1f, 1f, 0f, 0f), 0f, 0.25f));
        AddCompactBoxMesh(renderer, meshKey: 1);
        var env = new Scene3DEnvironmentInfo { ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal };
        var sun = new Scene3DLightInfo("Sun", LightType.Directional, -Vector3.UnitY, Vector3.One, 1f, 0f, true,
            ShadowBias: 0f, ShadowNormalBias: 0f);
        var lights = new List<Scene3DLightInfo>();
        for (int i = 0; i < UrpRenderPipelineProvider.MaxPerObjectAdditionalLights; i++)
        {
            lights.Add(new Scene3DLightInfo("Distant", LightType.Point, new Vector3(500f + i, 1f, 0f),
                Vector3.One, 1f, 2f, true));
        }
        lights.Add(new Scene3DLightInfo("Dim", LightType.Point, new Vector3(0f, 2f, 0f),
            Vector3.One, 1e-6f, 10f, true));
        lights.Add(new Scene3DLightInfo("Spot", LightType.Spot, new Vector3(0f, 4f, 0f),
            Vector3.One, 2f, 10f, true, DirectionRH: -Vector3.UnitY, ShadowType: 1, ShadowStrength: 0.75f));
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([sun], true, env) with { AdditionalLights = lights };
        var options = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = true, EnableSkybox = false };
        var draws = new List<Scene3DShaderDraw>
        {
            new(0, -1, 1, Matrix4x4.Identity, 8f, IsFallbackPbr: true, CastShadows: 1, ReceiveShadows: 1)
        };
        var context = typeof(D3D11ShaderPreviewRenderer.SceneRenderer)
            .GetField("_frameContext", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(renderer)!;
        T Read<T>(string name) => (T)context.GetType().GetField(name)!.GetValue(context)!;

        foreach (float x in new[] { 0f, 500f, 0f })
        {
            var camera = CreateCamera(new Vector3(x, 4f, 8f), pitchRad: -0.45f, yawRad: MathF.PI);
            var (view, proj, eye) = ConvertCamera(camera, 1f);
            renderer.Render(draws, view, proj, eye, 64, 64, 0f, CancellationToken.None, options, lighting, camera.NearPlane, camera.FarPlane);
            Assert.Equal(0f, Read<float>("MainLightShadowBias"));
            Assert.Equal(0f, Read<float>("MainLightShadowNormalBias"));
            Assert.Equal(x == 0f, Read<bool>("HasAdditionalShadows"));
            if (x == 0f)
            {
                var packed = Read<PackedUrpAdditionalLights>("PackedAdditionalLinear");
                var shadows = Read<PackedAdditionalLightShadowUniforms>("AdditionalShadows");
                Assert.Equal(2, packed.Count);
                Assert.Equal(packed.Count, shadows.ShadowParams.Length);
                Assert.Equal(1e-6f, packed.Colors[0].X);
                Assert.Equal(new Vector4(0f, 4f, 0f, 1f), packed.Positions[1]);
                Assert.Equal(-1f, shadows.ShadowParams[0].W);
                Assert.Equal(0.75f, shadows.ShadowParams[1].X);
                Assert.Equal(0f, shadows.ShadowParams[1].W);
            }
        }
    }

    // -------------------------------------------------------------------------
    // 1. BitsetReadOnlySet parity & zero-alloc Reset()
    // -------------------------------------------------------------------------

    [Fact]
    public void BitsetReadOnlySet_MatchesHashSetContract_DirectOverflowAndZeroAllocReset()
    {
        var set = new BitsetReadOnlySet();
        var reference = new HashSet<int>();

        int[] initialValues = [0, 1, 2, 63, 64, 65, 127, 128, 1023, 4096, 50000, -1, -42, int.MinValue, 2_000_000, int.MaxValue];
        foreach (int v in initialValues)
        {
            Assert.Equal(reference.Add(v), set.Add(v));
        }
        // Duplicate adds return false and do not change Count.
        foreach (int v in initialValues)
        {
            Assert.False(set.Add(v));
        }

        Assert.Equal(reference.Count, set.Count);
        foreach (int v in initialValues)
        {
            Assert.True(set.Contains(v));
        }
        Assert.False(set.Contains(3));
        Assert.False(set.Contains(62));
        Assert.False(set.Contains(-2));
        Assert.False(set.Contains(1_500_000));

        // Enumeration matches exact element set.
        var enumerated = new HashSet<int>(set);
        Assert.True(reference.SetEquals(enumerated));

        // IReadOnlySet<int> algebra.
        Assert.True(set.SetEquals(reference));
        Assert.True(set.IsSubsetOf(reference));
        Assert.False(set.IsProperSubsetOf(reference));
        Assert.True(set.IsSupersetOf(reference));
        Assert.False(set.IsProperSupersetOf(reference));
        Assert.True(set.Overlaps([999, 64]));
        Assert.False(set.Overlaps([999, 1000, -7]));

        var subset = new[] { 0, 64, -1, int.MaxValue };
        Assert.True(set.IsSupersetOf(subset));
        Assert.True(set.IsProperSupersetOf(subset));
        Assert.False(set.IsSubsetOf(subset));

        var superset = new HashSet<int>(reference) { 777 };
        Assert.True(set.IsSubsetOf(superset));
        Assert.True(set.IsProperSubsetOf(superset));

        // Steady-state direct-range Reset + Add allocates 0 bytes on current thread.
        set.Reset();
        Assert.Empty(set);
        Assert.False(set.Contains(0));
        Assert.False(set.Contains(50000));
        Assert.False(set.Contains(-1));

        // Warm up the exact Reset + Add loop before measuring so steady-state capacity and JIT are settled.
        for (int warm = 0; warm < 2; warm++)
        {
            set.Reset();
            for (int i = 0; i < 4096; i += 3)
            {
                set.Add(i);
            }
        }

        // Flush this thread's open TLAB allocation quantum from setup allocations above so a
        // concurrent GC triggered by parallel xUnit tests cannot fold the unused ~8 KiB TLAB tail
        // into GC.GetAllocatedBytesForCurrentThread() during the zero-alloc measurement window.
        GC.Collect(0, GCCollectionMode.Forced, blocking: true);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int iter = 0; iter < 16; iter++)
        {
            set.Reset();
            for (int i = 0; i < 4096; i += 3)
            {
                set.Add(i);
            }
        }
        long after = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0L, after - before);
    }

    // -------------------------------------------------------------------------
    // 2. 64-Bit Radix Sort Ordering, Stability & FloatToSortableUInt
    // -------------------------------------------------------------------------

    [Fact]
    public void RadixSortDrawKeys_AndFloatToSortableUInt_ProduceExactStableAscendingOrder()
    {
        float[] orderedFloats =
        [
            float.NegativeInfinity,
            -1e6f,
            -100.5f,
            -1f,
            -1e-6f,
            0f,
            1e-6f,
            0.5f,
            1f,
            100.5f,
            1e6f,
            float.PositiveInfinity
        ];

        for (int i = 1; i < orderedFloats.Length; i++)
        {
            uint prev = D3D11ShaderPreviewRenderer.SceneRenderer.FloatToSortableUInt(orderedFloats[i - 1]);
            uint curr = D3D11ShaderPreviewRenderer.SceneRenderer.FloatToSortableUInt(orderedFloats[i]);
            Assert.True(prev < curr, $"Expected FloatToSortableUInt({orderedFloats[i - 1]}) < FloatToSortableUInt({orderedFloats[i]}), got {prev} vs {curr}.");
        }

        // Test both insertion-sort path (n <= 32) and radix-sort path (n > 32), including duplicate keys for stability.
        int[] sizes = [0, 1, 2, 17, 32, 33, 257, 2048];
        var rng = new Random(1337);
        foreach (int n in sizes)
        {
            var keys = new D3D11ShaderPreviewRenderer.SceneRenderer.DrawSortEntry[n];
            var scratch = new D3D11ShaderPreviewRenderer.SceneRenderer.DrawSortEntry[n];
            var expected = new D3D11ShaderPreviewRenderer.SceneRenderer.DrawSortEntry[n];
            for (int i = 0; i < n; i++)
            {
                // Intentionally emit duplicate keys ~25% of the time and exercise high/low bytes.
                ulong high = (ulong)(uint)rng.Next(0, 8) << 61;
                ulong mid = (ulong)(uint)rng.Next(0, 16) << 36;
                ulong low = (ulong)(uint)rng.Next(0, 128);
                ulong k = high | mid | low;
                keys[i] = new D3D11ShaderPreviewRenderer.SceneRenderer.DrawSortEntry(k, i);
                expected[i] = keys[i];
            }

            Array.Sort(expected, static (a, b) =>
            {
                int cmp = a.Key.CompareTo(b.Key);
                return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
            });

            D3D11ShaderPreviewRenderer.SceneRenderer.RadixSortDrawKeys(keys, scratch);

            for (int i = 0; i < n; i++)
            {
                Assert.Equal(expected[i], keys[i]);
            }

            var draws = new Scene3DShaderDraw[n];
            for (int i = 0; i < n; i++)
                draws[i] = new(i, i + 1, i + 2, Matrix4x4.CreateTranslation(i, 1, 2), i);
            var original = draws.ToArray();
            D3D11ShaderPreviewRenderer.SceneRenderer.ApplyDrawOrder(draws, keys);
            for (int i = 0; i < n; i++)
                Assert.Equal(original[expected[i].Index], draws[i]);
        }
    }

    // -------------------------------------------------------------------------
    // 3. Split Multi-Stream Vertex Buffers vs Monolithic240 (0 px diff)
    // -------------------------------------------------------------------------

    [Fact]
    public void SplitMultiStreamVertexBuffers_ProduceZeroPixelDiffVsMonolithic_AcrossBuiltinUrpHdrpAndFallbackPbr()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int width = 128;
        const int height = 128;

        // 1. Built-in + URP + Fallback PBR unified scene (compact + extended meshes + shadows)
        {
            var builtinMat = PrepareBuiltinVertexAttrMaterial();
            var urpMat = PrepareUrpVertexAttrMaterial();
            var fallbackMat = new FallbackPbrMaterialData(
                BaseColorLinear: new Vector4(0.85f, 0.45f, 0.20f, 1f),
                EmissionColorLinear: Vector4.Zero,
                UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
                Metallic: 0.1f,
                Smoothness: 0.55f,
                IsDoubleSided: true);

            var env = new Scene3DEnvironmentInfo { ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal };
            var sun = new Scene3DLightInfo("Sun", LightType.Directional, Vector3.Normalize(new Vector3(0.35f, -0.82f, -0.45f)), Vector3.One, 2.2f, 0f, true)
            {
                ShadowType = 2,
                ShadowStrength = 0.85f
            };
            var camera = CreateCamera(new Vector3(0f, 2.5f, 6.5f), pitchRad: -0.32f, yawRad: MathF.PI);
            var (view, proj, eye) = ConvertCamera(camera, (float)width / height);
            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
                Scene3DSceneBuilder.FinalizeSceneLights([sun], env), true, env, camera.Position);
            var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = true, EnableSkybox = false };

            Scene3DShaderDraw[] draws =
            [
                // Ground receiver (compact mesh 1, Fallback PBR)
                new(0, MaterialKey: -1, MeshKey: 1, WorldUnity: Matrix4x4.CreateScale(6f, 1f, 6f) * Matrix4x4.CreateTranslation(0f, -1f, 0f), ViewDepth: 7f, IsFallbackPbr: true, CastShadows: 1, ReceiveShadows: 1),
                // Built-in compact mesh 2 (SplitCompact64 + SplitDepth20 shadow)
                new(1, MaterialKey: 1, MeshKey: 2, WorldUnity: Matrix4x4.CreateTranslation(-1.7f, 0.1f, 0.2f), ViewDepth: 6.2f, CastShadows: 1, ReceiveShadows: 1),
                // Built-in extended mesh 3 (UV2 + HDR color + 3D UV0 -> SplitExtended240)
                new(2, MaterialKey: 1, MeshKey: 3, WorldUnity: Matrix4x4.CreateTranslation(-0.55f, 0.1f, -0.2f), ViewDepth: 6.4f, CastShadows: 1, ReceiveShadows: 1),
                // URP compact mesh 2
                new(3, MaterialKey: 2, MeshKey: 2, WorldUnity: Matrix4x4.CreateTranslation(0.65f, 0.1f, 0.2f), ViewDepth: 6.2f, CastShadows: 1, ReceiveShadows: 1),
                // URP extended mesh 3
                new(4, MaterialKey: 2, MeshKey: 3, WorldUnity: Matrix4x4.CreateTranslation(1.75f, 0.1f, -0.2f), ViewDepth: 6.4f, CastShadows: 1, ReceiveShadows: 1),
                // Fallback PBR extended mesh 3 (mirrored scale to verify FrontCcw too)
                new(5, MaterialKey: -1, MeshKey: 3, WorldUnity: Matrix4x4.CreateScale(-0.9f, 0.9f, 0.9f) * Matrix4x4.CreateTranslation(0f, 1.1f, 0.5f), ViewDepth: 5.5f, IsFallbackPbr: true, CastShadows: 1, ReceiveShadows: 1)
            ];

            byte[] splitPixels;
            HashSet<PreviewVertexLayoutKind> seenLayouts;
            using (var dev = new TelemetryPreviewDevice(new D3D11PreviewDevice()))
            using (var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(dev))
            {
                renderer.AddMaterial(1, builtinMat);
                renderer.AddMaterial(2, urpMat);
                renderer.SetFallbackMaterial(-1, fallbackMat);
                AddHorizontalPlaneMesh(renderer, meshKey: 1);
                AddCompactBoxMesh(renderer, meshKey: 2);
                AddExtendedBoxMesh(renderer, meshKey: 3);

                var frame = renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);
                splitPixels = frame.RgbaPixels;
                seenLayouts = new HashSet<PreviewVertexLayoutKind>(dev.CreatedPipelineLayouts);
                Assert.True(dev.SetVertexStreamsCount > 0, "Expected SetVertexStreams to be used for split stream draws.");
            }

            Assert.Contains(PreviewVertexLayoutKind.SplitCompact64, seenLayouts);
            Assert.Contains(PreviewVertexLayoutKind.SplitExtended240, seenLayouts);
            Assert.Contains(PreviewVertexLayoutKind.SplitDepth20, seenLayouts);

            byte[] monoPixels;
            using (var dev = new TelemetryPreviewDevice(new D3D11PreviewDevice()))
            using (var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(dev))
            {
                renderer.ForceMonolithicVertexLayout = true;
                renderer.AddMaterial(1, builtinMat);
                renderer.AddMaterial(2, urpMat);
                renderer.SetFallbackMaterial(-1, fallbackMat);
                AddHorizontalPlaneMesh(renderer, meshKey: 1);
                AddCompactBoxMesh(renderer, meshKey: 2);
                AddExtendedBoxMesh(renderer, meshKey: 3);

                var frame = renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);
                monoPixels = frame.RgbaPixels;
            }

            Assert.True(CountLitPixels(splitPixels) > 500, "Expected substantial non-black geometry in Built-in/URP/Fallback scene.");
            int diff = CountDifferentPixels(splitPixels, monoPixels);
            _output.WriteLine($"Split vs Monolithic (Built-in+URP+FallbackPBR+Shadows): diff={diff} px");
            Assert.Equal(0, diff);
        }

        // 2. HDRP Deferred GBuffer + CSM ShadowCaster (compact + extended meshes)
        {
            var hdrpEnv = CreateHdrpEnvironment(decals: false, ssao: false);
            var hdrpPrep = Scene3DShaderPrepareOptions.ForEnvironment(null, hdrpEnv);
            var hdrpMat = PrepareHdrpGBufferMaterial(hdrpPrep, alphaClip: false, gbufZWrite: true, withShadowCaster: true);

            var sun = new Scene3DLightInfo("Sun", LightType.Directional, Vector3.Normalize(new Vector3(0.3f, -0.85f, -0.4f)), Vector3.One, 3.0f, 0f, true)
            {
                Hdrp = new Scene3DHdrpLight(0f, 10000f, false, true, true, 0, CastsShadows: true, ShadowDimmer: 1f, ShadowResolution: 512)
            };
            var camera = CreateCamera(new Vector3(0f, 2.2f, 5.5f), pitchRad: -0.30f, yawRad: MathF.PI);
            var (view, proj, eye) = ConvertCamera(camera, (float)width / height);
            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
                Scene3DSceneBuilder.FinalizeSceneLights([sun], hdrpEnv), true, hdrpEnv, camera.Position);
            var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = true, EnableSkybox = false };

            Scene3DShaderDraw[] draws =
            [
                new(0, MaterialKey: 1, MeshKey: 1, WorldUnity: Matrix4x4.CreateScale(6f, 1f, 6f) * Matrix4x4.CreateTranslation(0f, -1f, 0f), ViewDepth: 6f, CastShadows: 1, ReceiveShadows: 1),
                new(1, MaterialKey: 1, MeshKey: 2, WorldUnity: Matrix4x4.CreateTranslation(-1.1f, 0.1f, 0f), ViewDepth: 5.2f, CastShadows: 1, ReceiveShadows: 1),
                new(2, MaterialKey: 1, MeshKey: 3, WorldUnity: Matrix4x4.CreateTranslation( 1.1f, 0.1f, 0f), ViewDepth: 5.2f, CastShadows: 1, ReceiveShadows: 1)
            ];

            byte[] splitPixels;
            byte[] monoPixels;
            using (var dev = new TelemetryPreviewDevice(new D3D11PreviewDevice()))
            using (var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(dev))
            {
                renderer.AddMaterial(1, hdrpMat);
                AddHorizontalPlaneMesh(renderer, meshKey: 1);
                AddCompactBoxMesh(renderer, meshKey: 2);
                AddExtendedBoxMesh(renderer, meshKey: 3);

                var frame = renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);
                splitPixels = frame.RgbaPixels;
                Assert.Contains(PreviewVertexLayoutKind.SplitCompact64, dev.CreatedPipelineLayouts);
                Assert.Contains(PreviewVertexLayoutKind.SplitExtended240, dev.CreatedPipelineLayouts);
                Assert.Contains(PreviewVertexLayoutKind.SplitDepth20, dev.CreatedPipelineLayouts);
            }

            using (var dev = new TelemetryPreviewDevice(new D3D11PreviewDevice()))
            using (var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(dev))
            {
                renderer.ForceMonolithicVertexLayout = true;
                renderer.AddMaterial(1, hdrpMat);
                AddHorizontalPlaneMesh(renderer, meshKey: 1);
                AddCompactBoxMesh(renderer, meshKey: 2);
                AddExtendedBoxMesh(renderer, meshKey: 3);

                var frame = renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);
                monoPixels = frame.RgbaPixels;
            }

            Assert.True(CountLitPixels(splitPixels) > 500, "Expected substantial lit HDRP geometry.");
            int diff = CountDifferentPixels(splitPixels, monoPixels);
            _output.WriteLine($"Split vs Monolithic (HDRP GBuffer+CSM): diff={diff} px");
            Assert.Equal(0, diff);
        }
    }

    // -------------------------------------------------------------------------
    // 4. Single-Pass HDRP GBuffer vs Forced DepthOnly Prepass (0 px diff)
    // -------------------------------------------------------------------------

    [Fact]
    public void HdrpSinglePassGBuffer_ProducesZeroPixelDiffVsForcedDepthPrepass_AndReEnablesPrepassForConsumers()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int size = 128;
        var envPlain = CreateHdrpEnvironment(decals: false, ssao: false);
        var prepPlain = Scene3DShaderPrepareOptions.ForEnvironment(null, envPlain);
        var solidGbuf = PrepareHdrpGBufferMaterial(prepPlain, alphaClip: false, gbufZWrite: true, withShadowCaster: false);
        var cutoutGbuf = PrepareHdrpGBufferMaterial(prepPlain, alphaClip: true, gbufZWrite: true, withShadowCaster: false);
        var forwardDepthEq = PrepareHdrpForwardEqualMaterial(prepPlain);

        var sun = new Scene3DLightInfo("Sun", LightType.Directional, Vector3.Normalize(new Vector3(0.2f, -0.5f, -0.85f)), Vector3.One, 3.0f, 0f, true);
        var camera = CreateCamera(new Vector3(0f, 0f, 4.5f), pitchRad: 0f, yawRad: MathF.PI);
        var (view, proj, eye) = ConvertCamera(camera, 1f);
        var lightingPlain = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([sun], envPlain), true, envPlain, camera.Position);
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false };

        // Alpha-tested cutout quad in front of solid opaque quad + background solid quad.
        Scene3DShaderDraw[] opaqueAndCutoutDraws =
        [
            new(0, MaterialKey: 1, MeshKey: 1, WorldUnity: Matrix4x4.CreateScale(2.6f, 2.6f, 1f) * Matrix4x4.CreateTranslation(0f, 0f, -0.5f), ViewDepth: 5.0f),
            new(1, MaterialKey: 2, MeshKey: 1, WorldUnity: Matrix4x4.CreateScale(2.0f, 2.0f, 1f) * Matrix4x4.CreateTranslation(0f, 0f,  0.5f), ViewDepth: 4.0f)
        ];

        using var dev = new TelemetryPreviewDevice(new D3D11PreviewDevice());
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(dev);
        renderer.AddMaterial(1, solidGbuf);
        renderer.AddMaterial(2, cutoutGbuf);
        renderer.AddMaterial(3, forwardDepthEq);
        AddUnitQuadMesh(renderer, meshKey: 1);

        // A. Single-pass GBuffer (no decals, no projectors, no SSAO, no ForwardOnly ZTest=Equal)
        dev.ResetCounters();
        renderer.ForceHdrpDepthPrepass = false;
        var singlePassFrame = renderer.Render(opaqueAndCutoutDraws, view, proj, eye, size, size, 0f, CancellationToken.None, opts, lightingPlain, camera.NearPlane, camera.FarPlane);
        Assert.True(renderer.LastFrameSkippedHdrpDepthPrepass, "Single-pass GBuffer should skip redundant DepthOnly prepass.");
        Assert.Equal(0, dev.DepthOnlyDrawCount);

        // B. Forced DepthOnly prepass -> must match single-pass bit-for-bit (0 px diff)!
        dev.ResetCounters();
        renderer.ForceHdrpDepthPrepass = true;
        var prepassFrame = renderer.Render(opaqueAndCutoutDraws, view, proj, eye, size, size, 0f, CancellationToken.None, opts, lightingPlain, camera.NearPlane, camera.FarPlane);
        Assert.False(renderer.LastFrameSkippedHdrpDepthPrepass);
        Assert.Equal(2, dev.DepthOnlyDrawCount);

        Assert.True(CountLitPixels(singlePassFrame.RgbaPixels) > 2000, "Expected opaque + cutout foliage pixels.");
        int diff = CountDifferentPixels(singlePassFrame.RgbaPixels, prepassFrame.RgbaPixels);
        _output.WriteLine($"Single-pass HDRP GBuffer vs Forced DepthOnly Prepass (opaque + alpha-tested cutout): diff={diff} px");
        Assert.Equal(0, diff);

        // C. Auto re-enable prepass when SSAO is active.
        renderer.ForceHdrpDepthPrepass = false;
        var envSsao = CreateHdrpEnvironment(decals: false, ssao: true);
        var lightingSsao = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([sun], envSsao), true, envSsao, camera.Position);
        dev.ResetCounters();
        renderer.Render(opaqueAndCutoutDraws, view, proj, eye, size, size, 0f, CancellationToken.None, opts, lightingSsao, camera.NearPlane, camera.FarPlane);
        Assert.False(renderer.LastFrameSkippedHdrpDepthPrepass, "Active SSAO must automatically re-enable DepthOnly prepass.");
        Assert.Equal(2, dev.DepthOnlyDrawCount);

        // D. Auto re-enable prepass when a ForwardOnly ZTest=Equal material is present.
        Scene3DShaderDraw[] withForwardEqual =
        [
            opaqueAndCutoutDraws[0],
            new(2, MaterialKey: 3, MeshKey: 1, WorldUnity: Matrix4x4.CreateScale(0.8f, 0.8f, 1f) * Matrix4x4.CreateTranslation(0.9f, 0f, 0.8f), ViewDepth: 3.7f)
        ];
        dev.ResetCounters();
        renderer.Render(withForwardEqual, view, proj, eye, size, size, 0f, CancellationToken.None, opts, lightingPlain, camera.NearPlane, camera.FarPlane);
        Assert.False(renderer.LastFrameSkippedHdrpDepthPrepass, "ForwardOnly ZTest=Equal must automatically re-enable DepthOnly prepass.");
        Assert.Equal(2, dev.DepthOnlyDrawCount);

        // E. Auto re-enable prepass when a mesh decal (DBufferMesh) is present.
        var envDecals = CreateHdrpEnvironment(decals: true, ssao: false);
        var prepDecals = Scene3DShaderPrepareOptions.ForEnvironment(null, envDecals);
        var meshDecalMat = PrepareHdrpMeshDecalMaterial(prepDecals);
        renderer.AddMaterial(4, meshDecalMat);
        var lightingDecals = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([sun], envDecals), true, envDecals, camera.Position);
        Scene3DShaderDraw[] withMeshDecal =
        [
            opaqueAndCutoutDraws[0],
            new(3, MaterialKey: 4, MeshKey: 1, WorldUnity: Matrix4x4.CreateScale(1.0f, 1.0f, 1f) * Matrix4x4.CreateTranslation(0f, 0f, -0.45f), ViewDepth: 4.95f)
        ];
        dev.ResetCounters();
        renderer.Render(withMeshDecal, view, proj, eye, size, size, 0f, CancellationToken.None, opts, lightingDecals, camera.NearPlane, camera.FarPlane);
        Assert.False(renderer.LastFrameSkippedHdrpDepthPrepass, "Visible mesh decals must automatically re-enable DepthOnly prepass.");
        Assert.True(dev.DepthOnlyDrawCount > 0);

        // F. Auto re-enable prepass when a DecalProjector is present.
        var projectorMat = PrepareHdrpDecalProjectorMaterial(prepDecals);
        renderer.AddMaterial(5, projectorMat);
        HdrpVolumeSettings.ComputeDecalProjectorTransform(
            worldPosLH: new Vector3(0f, 0f, -0.5f),
            worldRotLH: Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI),
            lossyScaleLH: Vector3.One,
            scaleMode: 0,
            size: new Vector3(2f, 2f, 2f),
            offset: Vector3.Zero,
            out var decalToWorld,
            out var resolvedRot,
            out var boundsMin,
            out var boundsMax,
            out var center,
            out float radius);
        var projector = new Scene3DHdrpDecalProjectorInfo(
            Name: "TestProjector",
            GameObjectPathId: 100,
            Layer: 0,
            MaterialName: "TestProjectorMat",
            MaterialSourceFileName: "synthetic",
            MaterialOriginalPath: null,
            MaterialPathId: 200,
            DecalToWorldLH: decalToWorld,
            ResolvedRotationLH: resolvedRot,
            WorldBoundsMinLH: boundsMin,
            WorldBoundsMaxLH: boundsMax,
            BoundingCenterLH: center,
            BoundingRadius: radius,
            DrawDistance: 100f,
            FadeScale: 0.9f,
            StartAngleFade: 180f,
            EndAngleFade: 180f,
            UVScale: Vector2.One,
            UVBias: Vector2.Zero,
            FadeFactor: 1f,
            DecalLayerMask: 0xFFu,
            AffectsTransparency: false,
            ScaleMode: 0,
            Size: new Vector3(2f, 2f, 2f),
            Offset: Vector3.Zero);
        renderer.SetHdrpDecalProjectors([new Scene3DHdrpDecalProjectorDraw(5, projector)]);
        dev.ResetCounters();
        renderer.Render(opaqueAndCutoutDraws, view, proj, eye, size, size, 0f, CancellationToken.None, opts, lightingDecals, camera.NearPlane, camera.FarPlane);
        Assert.False(renderer.LastFrameSkippedHdrpDepthPrepass, "Visible DecalProjectors must automatically re-enable DepthOnly prepass.");
        Assert.True(dev.DepthOnlyDrawCount > 0);
        renderer.SetHdrpDecalProjectors(null);
    }

    // -------------------------------------------------------------------------
    // 5. Dynamic 4 MB CB Ring Buffer vs Legacy UpdateBuffer (> 512 draws)
    // -------------------------------------------------------------------------

    [Fact]
    public void DynamicConstantBufferRing_ProducesZeroPixelDiffVsLegacyUpdateBuffer_AcrossAllPipelinesAndChunkBoundaries()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int width = 160;
        const int height = 120;

        var builtinMat = PrepareBuiltinVertexAttrMaterial();
        var urpMat = PrepareUrpVertexAttrMaterial();
        Assert.NotNull(builtinMat.ShadowCasterDraw);
        Assert.NotNull(urpMat.ShadowCasterDraw);
        var hdrpEnv = CreateHdrpEnvironment(decals: false, ssao: false);
        var hdrpPrep = Scene3DShaderPrepareOptions.ForEnvironment(null, hdrpEnv);
        var hdrpMat = PrepareHdrpGBufferMaterial(hdrpPrep, alphaClip: false, gbufZWrite: true, withShadowCaster: true);
        var fallbackMat = new FallbackPbrMaterialData(
            BaseColorLinear: new Vector4(0.30f, 0.70f, 0.90f, 1f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 0.25f,
            Smoothness: 0.65f,
            IsDoubleSided: true);

        var sun = new Scene3DLightInfo("Sun", LightType.Directional, Vector3.Normalize(new Vector3(0.35f, -0.8f, -0.45f)), Vector3.One, 2.5f, 0f, true)
        {
            ShadowType = 2,
            ShadowStrength = 0.8f,
            Hdrp = new Scene3DHdrpLight(0f, 10000f, false, true, true, 0, CastsShadows: true, ShadowDimmer: 1f, ShadowResolution: 512)
        };
        var camera = CreateCamera(new Vector3(0f, 6.5f, 14.5f), pitchRad: -0.42f, yawRad: MathF.PI);
        var (view, proj, eye) = ConvertCamera(camera, (float)width / height);

        // Build 600 draws (25 x 24 grid) spanning Built-in, URP, HDRP, and Fallback PBR to cross the 512-draw chunk boundary!
        var mixedDraws = new List<Scene3DShaderDraw>(600);
        int idx = 0;
        for (int gz = 0; gz < 24; gz++)
        {
            for (int gx = 0; gx < 25; gx++)
            {
                float x = (gx - 12) * 0.55f;
                float z = (gz - 12) * 0.55f;
                float y = ((gx + gz) & 3) * 0.12f;
                var world = Matrix4x4.CreateScale(0.22f) * Matrix4x4.CreateTranslation(x, y, z);
                float depth = Vector3.Distance(camera.Position, new Vector3(x, y, z));
                int bucket = idx & 3;
                if (bucket == 0)
                {
                    mixedDraws.Add(new Scene3DShaderDraw(idx, MaterialKey: 1, MeshKey: 1, WorldUnity: world, ViewDepth: depth, CastShadows: 1, ReceiveShadows: 1));
                }
                else if (bucket == 1)
                {
                    mixedDraws.Add(new Scene3DShaderDraw(idx, MaterialKey: 2, MeshKey: 1, WorldUnity: world, ViewDepth: depth, CastShadows: 1, ReceiveShadows: 1));
                }
                else if (bucket == 2)
                {
                    mixedDraws.Add(new Scene3DShaderDraw(idx, MaterialKey: 3, MeshKey: 1, WorldUnity: world, ViewDepth: depth, CastShadows: 1, ReceiveShadows: 1));
                }
                else
                {
                    mixedDraws.Add(new Scene3DShaderDraw(idx, MaterialKey: -1, MeshKey: 1, WorldUnity: world, ViewDepth: depth, IsFallbackPbr: true, CastShadows: 1, ReceiveShadows: 1));
                }
                idx++;
            }
        }
        Assert.Equal(600, mixedDraws.Count);

        var urpEnv = new Scene3DEnvironmentInfo { ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal };
        var urpLighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([sun], urpEnv), true, urpEnv, camera.Position);
        var hdrpLighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([sun], hdrpEnv), true, hdrpEnv, camera.Position);
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = true, EnableSkybox = false };

        // Assign distinct mesh keys across the 600 draws so each draw emits its own CB ring slice (no instanced coalescing).
        var distinctMixedDraws = new List<Scene3DShaderDraw>(600);
        for (int i = 0; i < mixedDraws.Count; i++)
        {
            distinctMixedDraws.Add(mixedDraws[i] with { MeshKey = 1 + i });
        }

        using var device = new D3D11PreviewDevice();
        if (!device.Capabilities.SupportsConstantBufferRange)
        {
            return;
        }
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
        renderer.AddMaterial(1, builtinMat);
        renderer.AddMaterial(2, urpMat);
        renderer.AddMaterial(3, hdrpMat);
        renderer.SetFallbackMaterial(-1, fallbackMat);
        BuildUnitBox(out var boxVerts, out var boxIndices, extended: false);
        for (int i = 0; i < distinctMixedDraws.Count; i++)
        {
            renderer.AddMesh(1 + i, boxVerts, boxIndices);
        }

        // Pass 1: Built-in + URP + Fallback PBR + HDRP with directional shadow (URP/Built-in shadow pass)
        renderer.ForceDisableCbRingBuffer = false;
        var ringFrameUrp = renderer.Render(distinctMixedDraws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, urpLighting, camera.NearPlane, camera.FarPlane);
        int ringMapsUrp = renderer.LastFrameCbRingMapCount;
        int ringSlicesUrp = renderer.LastFrameCbRingSliceCount;

        renderer.ForceDisableCbRingBuffer = true;
        var legacyFrameUrp = renderer.Render(distinctMixedDraws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, urpLighting, camera.NearPlane, camera.FarPlane);
        Assert.Equal(0, renderer.LastFrameCbRingMapCount);
        Assert.Equal(0, renderer.LastFrameCbRingSliceCount);

        Assert.True(ringMapsUrp > 0 && ringMapsUrp <= 16, $"Expected <= 16 ring maps for 600+ draws, got {ringMapsUrp}.");
        Assert.True(ringSlicesUrp >= 600, $"Expected >= 600 ring slices across 600 draws, got {ringSlicesUrp}.");
        Assert.True(CountLitPixels(ringFrameUrp.RgbaPixels) > 1000);
        int diffUrp = CountDifferentPixels(ringFrameUrp.RgbaPixels, legacyFrameUrp.RgbaPixels);
        _output.WriteLine($"CB Ring vs Legacy (600 distinct draws + DirShadow): maps={ringMapsUrp}, slices={ringSlicesUrp}, diff={diffUrp} px");
        Assert.Equal(0, diffUrp);

        // Pass 2: 600 HDRP GBuffer + CSM ShadowCaster draws (verifies RenderHdrpShadowTileRingBuffered crossing 512-draw chunk boundary!)
        var hdrpOnlyDraws = new List<Scene3DShaderDraw>(600);
        for (int i = 0; i < distinctMixedDraws.Count; i++)
        {
            hdrpOnlyDraws.Add(distinctMixedDraws[i] with { MaterialKey = 3, IsFallbackPbr = false });
        }

        renderer.ForceDisableShadowCache = true;
        renderer.ForceDisableCbRingBuffer = false;
        var ringFrameHdrp = renderer.Render(hdrpOnlyDraws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, hdrpLighting, camera.NearPlane, camera.FarPlane);
        int ringMapsHdrp = renderer.LastFrameCbRingMapCount;
        int ringSlicesHdrp = renderer.LastFrameCbRingSliceCount;

        renderer.ForceDisableCbRingBuffer = true;
        var legacyFrameHdrp = renderer.Render(hdrpOnlyDraws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, hdrpLighting, camera.NearPlane, camera.FarPlane);

        Assert.True(ringMapsHdrp > 0 && ringMapsHdrp <= 20, $"Expected <= 20 ring maps for 600 HDRP draws + CSM, got {ringMapsHdrp}.");
        Assert.True(ringSlicesHdrp >= 600, $"Expected >= 600 ring slices for 600 HDRP draws + CSM, got {ringSlicesHdrp}.");
        int diffHdrp = CountDifferentPixels(ringFrameHdrp.RgbaPixels, legacyFrameHdrp.RgbaPixels);
        _output.WriteLine($"CB Ring vs Legacy (600 HDRP distinct GBuffer+CSM): maps={ringMapsHdrp}, slices={ringSlicesHdrp}, diff={diffHdrp} px");
        Assert.Equal(0, diffHdrp);

        // Companion verification: identical (material, mesh) draws coalesce via synthesized instancing with zero pixel diff.
        renderer.ForceDisableCbRingBuffer = false;
        var instFrameUrp = renderer.Render(mixedDraws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, urpLighting, camera.NearPlane, camera.FarPlane);
        int instDrawsUrp = renderer.LastFrameInstancedDrawCallCount;
        int instCountUrp = renderer.LastFrameInstancedInstanceCount;
        int instSlicesUrp = renderer.LastFrameCbRingSliceCount;
        int instDiffUrp = CountDifferentPixels(ringFrameUrp.RgbaPixels, instFrameUrp.RgbaPixels);
        _output.WriteLine($"Synthesized Instancing (600 shared-mesh mixed draws + DirShadow): instDraws={instDrawsUrp}, instCount={instCountUrp}, slices={instSlicesUrp}, diff={instDiffUrp} px");
        Assert.True(instDrawsUrp > 0 && instCountUrp >= 450, $"Expected synthesized instancing across Built-in/URP/HDRP draws, got instDraws={instDrawsUrp}, instCount={instCountUrp}.");
        Assert.True(instSlicesUrp < 100, $"Expected instanced batching to slash CB ring slices below 100, got {instSlicesUrp}.");
        Assert.Equal(0, instDiffUrp);

        var hdrpSharedDraws = new List<Scene3DShaderDraw>(600);
        for (int i = 0; i < mixedDraws.Count; i++)
        {
            hdrpSharedDraws.Add(mixedDraws[i] with { MaterialKey = 3, IsFallbackPbr = false });
        }
        var instFrameHdrp = renderer.Render(hdrpSharedDraws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, hdrpLighting, camera.NearPlane, camera.FarPlane);
        int instDrawsHdrp = renderer.LastFrameInstancedDrawCallCount;
        int instCountHdrp = renderer.LastFrameInstancedInstanceCount;
        int instSlicesHdrp = renderer.LastFrameCbRingSliceCount;
        int instDiffHdrp = CountDifferentPixels(ringFrameHdrp.RgbaPixels, instFrameHdrp.RgbaPixels);
        _output.WriteLine($"Synthesized Instancing (600 shared-mesh HDRP GBuffer+CSM): instDraws={instDrawsHdrp}, instCount={instCountHdrp}, slices={instSlicesHdrp}, diff={instDiffHdrp} px");
        Assert.True(instDrawsHdrp > 0 && instCountHdrp >= 600, $"Expected synthesized instancing across 600 HDRP draws, got instDraws={instDrawsHdrp}, instCount={instCountHdrp}.");
        Assert.True(instSlicesHdrp < 100, $"Expected instanced batching to slash HDRP CB ring slices below 100, got {instSlicesHdrp}.");
        Assert.Equal(0, instDiffHdrp);
    }

    // -------------------------------------------------------------------------
    // 6. LBVH Shadow-Caster Culling + Coherent Shadow Cache (0 px diff)
    // -------------------------------------------------------------------------

    [Fact]
    public void LbvhShadowCullingAndCoherentCache_ProduceZeroPixelDiffVsBruteForce_BuiltinUrpAndHdrp()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int size = 128;

        // A. Built-in / URP Directional Shadow LBVH + Cache
        {
            var urpEnv = new Scene3DEnvironmentInfo { ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal };
            var sun = new Scene3DLightInfo("Sun", LightType.Directional, Vector3.Normalize(new Vector3(0.45f, -0.82f, -0.35f)), Vector3.One, 2.5f, 0f, true)
            {
                ShadowType = 2,
                ShadowStrength = 0.9f
            };
            var camera = CreateCamera(new Vector3(0f, 4.0f, 8.0f), pitchRad: -0.45f, yawRad: MathF.PI);
            var (view, proj, eye) = ConvertCamera(camera, 1f);
            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
                Scene3DSceneBuilder.FinalizeSceneLights([sun], urpEnv), true, urpEnv, camera.Position);
            var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = true, EnableSkybox = false };

            var fallbackMat = new FallbackPbrMaterialData(
                BaseColorLinear: new Vector4(0.82f, 0.82f, 0.82f, 1f),
                EmissionColorLinear: Vector4.Zero,
                UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
                Metallic: 0f,
                Smoothness: 0.25f,
                IsDoubleSided: true);

            var draws = new List<Scene3DShaderDraw>(70)
            {
                // Large receiver ground plane
                new(0, MaterialKey: -1, MeshKey: 1, WorldUnity: Matrix4x4.CreateScale(12f, 1f, 12f) * Matrix4x4.CreateTranslation(0f, -0.5f, 0f), ViewDepth: 8f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 1)
            };
            // 16 nearby shadow casters + 48 distant out-of-frustum shadow casters
            for (int i = 0; i < 16; i++)
            {
                float x = ((i & 3) - 1.5f) * 1.4f;
                float z = ((i >> 2) - 1.5f) * 1.4f;
                draws.Add(new Scene3DShaderDraw(1 + i, MaterialKey: -1, MeshKey: 2,
                    WorldUnity: Matrix4x4.CreateScale(0.45f, 1.2f, 0.45f) * Matrix4x4.CreateTranslation(x, 0.6f, z),
                    ViewDepth: 7f, IsFallbackPbr: true, CastShadows: 1, ReceiveShadows: 1));
            }
            for (int i = 0; i < 48; i++)
            {
                float x = 500f + (i % 8) * 10f;
                float z = 500f + (i / 8) * 10f;
                draws.Add(new Scene3DShaderDraw(17 + i, MaterialKey: -1, MeshKey: 2,
                    WorldUnity: Matrix4x4.CreateTranslation(x, 1f, z),
                    ViewDepth: 700f, IsFallbackPbr: true, CastShadows: 1, ReceiveShadows: 0, ShadowPassOnly: true));
            }

            using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
            renderer.SetFallbackMaterial(-1, fallbackMat);
            AddHorizontalPlaneMesh(renderer, meshKey: 1);
            AddCompactBoxMesh(renderer, meshKey: 2);

            // Frame 1A: LBVH enabled (non-instanced) verifies distant casters are culled to [16..63] draws
            renderer.ForceDisableInstancing = true;
            renderer.ForceBruteForceShadowCulling = false;
            renderer.ForceDisableShadowCache = false;
            var lbvhFrame1 = renderer.Render(draws, view, proj, eye, size, size, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);
            Assert.False(renderer.LastFrameDirShadowCacheHit);
            int lbvhDrawCount = renderer.LastFrameDirShadowDrawCount;
            Assert.True(lbvhDrawCount >= 16 && lbvhDrawCount < 64, $"Expected LBVH to cull distant casters (got {lbvhDrawCount}/64).");

            // Frame 1B: LBVH + Instancing enabled -> collapses all 16 nearby identical casters into 1 instanced draw with 0 px diff
            renderer.ForceDisableInstancing = false;
            renderer.ForceDisableShadowCache = true;
            var lbvhInstancedFrame = renderer.Render(draws, view, proj, eye, size, size, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);
            Assert.Equal(1, renderer.LastFrameDirShadowDrawCount);
            Assert.Equal(0, CountDifferentPixels(lbvhFrame1.RgbaPixels, lbvhInstancedFrame.RgbaPixels));
            renderer.ForceDisableShadowCache = false;

            // Frame 2: Stationary camera & casters -> cache hit (0 shadow draws)
            var cachedFrame2 = renderer.Render(draws, view, proj, eye, size, size, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);
            Assert.True(renderer.LastFrameDirShadowCacheHit, "Expected directional shadow cache hit on identical frame.");
            Assert.Equal(0, renderer.LastFrameDirShadowDrawCount);

            // Brute-force uncached reference
            renderer.ForceBruteForceShadowCulling = true;
            renderer.ForceDisableShadowCache = true;
            var bruteFrame = renderer.Render(draws, view, proj, eye, size, size, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);

            Assert.Equal(0, CountDifferentPixels(lbvhFrame1.RgbaPixels, bruteFrame.RgbaPixels));
            Assert.Equal(0, CountDifferentPixels(cachedFrame2.RgbaPixels, bruteFrame.RgbaPixels));

            // Frame 3: Move a caster -> cache must invalidate and match brute-force with 0 px diff
            draws[1] = draws[1] with { WorldUnity = Matrix4x4.CreateScale(0.45f, 1.2f, 0.45f) * Matrix4x4.CreateTranslation(0f, 0.6f, 1.8f) };
            renderer.ForceBruteForceShadowCulling = false;
            renderer.ForceDisableShadowCache = false;
            var movedLbvh = renderer.Render(draws, view, proj, eye, size, size, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);
            Assert.False(renderer.LastFrameDirShadowCacheHit, "Moving a shadow caster must invalidate directional shadow cache.");

            renderer.ForceBruteForceShadowCulling = true;
            renderer.ForceDisableShadowCache = true;
            var movedBrute = renderer.Render(draws, view, proj, eye, size, size, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);

            Assert.Equal(0, CountDifferentPixels(movedLbvh.RgbaPixels, movedBrute.RgbaPixels));
            Assert.True(CountDifferentPixels(lbvhFrame1.RgbaPixels, movedLbvh.RgbaPixels) > 20, "Moved caster must visibly move its shadow.");
        }

        // B. HDRP CSM (4 cascades) + Punctual Spot Shadow LBVH + Per-Cascade Texel-Snapped Cache
        {
            var hdrpEnv = CreateHdrpEnvironment(decals: false, ssao: false);
            var hdrpPrep = Scene3DShaderPrepareOptions.ForEnvironment(null, hdrpEnv);
            var hdrpMat = PrepareHdrpGBufferMaterial(hdrpPrep, alphaClip: false, gbufZWrite: true, withShadowCaster: true);

            var sun = new Scene3DLightInfo("Sun", LightType.Directional, Vector3.Normalize(new Vector3(0.4f, -0.85f, -0.35f)), Vector3.One, 3.0f, 0f, true)
            {
                Hdrp = new Scene3DHdrpLight(0f, 10000f, false, true, true, 0, CastsShadows: true, ShadowDimmer: 1f, ShadowResolution: 512)
            };
            var spot = new Scene3DLightInfo("Spot", LightType.Spot, new Vector3(0f, 4.5f, 0f), new Vector3(1f, 0.85f, 0.6f), 12f, 15f, true)
            {
                SpotAngle = 60f,
                DirectionRH = new Vector3(0f, -1f, 0f),
                Hdrp = new Scene3DHdrpLight(0f, 100f, true, true, true, 0, CastsShadows: true, ShadowDimmer: 1f, ShadowResolution: 512)
            };

            var camera = CreateCamera(new Vector3(0f, 4.0f, 8.5f), pitchRad: -0.42f, yawRad: MathF.PI);
            var (view, proj, eye) = ConvertCamera(camera, 1f);
            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
                Scene3DSceneBuilder.FinalizeSceneLights([sun, spot], hdrpEnv), true, hdrpEnv, camera.Position);
            var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = true, EnableSkybox = false };

            var draws = new List<Scene3DShaderDraw>(70)
            {
                new(0, MaterialKey: 1, MeshKey: 1, WorldUnity: Matrix4x4.CreateScale(12f, 1f, 12f) * Matrix4x4.CreateTranslation(0f, -0.5f, 0f), ViewDepth: 8f, CastShadows: 0, ReceiveShadows: 1)
            };
            for (int i = 0; i < 16; i++)
            {
                float x = ((i & 3) - 1.5f) * 1.4f;
                float z = ((i >> 2) - 1.5f) * 1.4f;
                draws.Add(new Scene3DShaderDraw(1 + i, MaterialKey: 1, MeshKey: 2,
                    WorldUnity: Matrix4x4.CreateScale(0.45f, 1.2f, 0.45f) * Matrix4x4.CreateTranslation(x, 0.6f, z),
                    ViewDepth: 7f, CastShadows: 1, ReceiveShadows: 1));
            }
            for (int i = 0; i < 48; i++)
            {
                float x = 1200f + (i % 8) * 15f;
                float z = 1200f + (i / 8) * 15f;
                draws.Add(new Scene3DShaderDraw(17 + i, MaterialKey: 1, MeshKey: 2,
                    WorldUnity: Matrix4x4.CreateTranslation(x, 1f, z),
                    ViewDepth: 1500f, CastShadows: 1, ReceiveShadows: 0, ShadowPassOnly: true));
            }

            using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
            renderer.AddMaterial(1, hdrpMat);
            AddHorizontalPlaneMesh(renderer, meshKey: 1);
            AddCompactBoxMesh(renderer, meshKey: 2);

            // Frame 1: LBVH vs Brute-Force uncached -> 0 px diff
            renderer.ForceBruteForceShadowCulling = false;
            renderer.ForceDisableShadowCache = false;
            var hdrpLbvh1 = renderer.Render(draws, view, proj, eye, size, size, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);
            Assert.Equal(4, renderer.LastFrameHdrpShadowCascadeRedraws);
            Assert.Equal(0, renderer.LastFrameHdrpShadowCascadeCacheHits);

            // Frame 2: Identical camera -> 4/4 cascade cache hits, 0 redraws, 0 draws!
            var hdrpCached2 = renderer.Render(draws, view, proj, eye, size, size, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);
            Assert.Equal(4, renderer.LastFrameHdrpShadowCascadeCacheHits);
            Assert.Equal(0, renderer.LastFrameHdrpShadowCascadeRedraws);
            Assert.Equal(0, renderer.LastFrameHdrpShadowDrawCount);

            // Frame 3: Tiny camera nudge (0.04m) -> far cascades MUST hit cache without redrawing the whole atlas!
            var nudgedCam = CreateCamera(new Vector3(0.04f, 4.0f, 8.5f), pitchRad: -0.42f, yawRad: MathF.PI);
            var (nView, nProj, nEye) = ConvertCamera(nudgedCam, 1f);
            var nudgedLighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
                Scene3DSceneBuilder.FinalizeSceneLights([sun, spot], hdrpEnv), true, hdrpEnv, nudgedCam.Position);
            var hdrpNudgedCached = renderer.Render(draws, nView, nProj, nEye, size, size, 0f, CancellationToken.None, opts, nudgedLighting, nudgedCam.NearPlane, nudgedCam.FarPlane);
            int nudgedHits = renderer.LastFrameHdrpShadowCascadeCacheHits;
            int nudgedRedraws = renderer.LastFrameHdrpShadowCascadeRedraws;
            _output.WriteLine($"HDRP CSM tiny camera nudge: cascadeHits={nudgedHits}, cascadeRedraws={nudgedRedraws}");
            Assert.True(nudgedHits >= 2, $"Expected >= 2 far cascades to hit texel-snapped cache on tiny camera move, got {nudgedHits}.");

            // Verify Frame 1, Frame 2, and Nudged Frame match brute-force uncached renders!
            renderer.ForceBruteForceShadowCulling = true;
            renderer.ForceDisableShadowCache = true;
            var hdrpBrute1 = renderer.Render(draws, view, proj, eye, size, size, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);
            var hdrpNudgedBrute = renderer.Render(draws, nView, nProj, nEye, size, size, 0f, CancellationToken.None, opts, nudgedLighting, nudgedCam.NearPlane, nudgedCam.FarPlane);

            int diff1 = CountDifferentPixels(hdrpLbvh1.RgbaPixels, hdrpBrute1.RgbaPixels);
            int diff2 = CountDifferentPixels(hdrpCached2.RgbaPixels, hdrpBrute1.RgbaPixels);
            int diffNudged = CountDifferentPixels(hdrpNudgedCached.RgbaPixels, hdrpNudgedBrute.RgbaPixels);
            _output.WriteLine($"HDRP LBVH+Cache vs BruteForce: frame1Diff={diff1}, frame2Diff={diff2}, nudgedDiff={diffNudged}");
            Assert.Equal(0, diff1);
            Assert.Equal(0, diff2);
            Assert.Equal(0, diffNudged);
        }
    }

    // -------------------------------------------------------------------------
    // 7. Pooled RenderedItemIndices Ring Non-Aliasing Across Consecutive Frames
    // -------------------------------------------------------------------------

    [Fact]
    public void RenderedItemIndices_RingPool_DoesNotAliasConsecutiveFrames()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int size = 32;
        var fallbackMat = new FallbackPbrMaterialData(
            BaseColorLinear: new Vector4(0.6f, 0.7f, 0.8f, 1f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            IsDoubleSided: true);
        var camera = CreateCamera(new Vector3(0f, 0f, 4f), pitchRad: 0f, yawRad: MathF.PI);
        var (view, proj, eye) = ConvertCamera(camera, 1f);
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false };

        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
        renderer.SetFallbackMaterial(-1, fallbackMat);
        AddUnitQuadMesh(renderer, meshKey: 1);

        var f1 = renderer.Render([new(10, -1, 1, Matrix4x4.Identity, 4f, IsFallbackPbr: true)], view, proj, eye, size, size, 0f, CancellationToken.None, opts, null, camera.NearPlane, camera.FarPlane);
        var f2 = renderer.Render([new(20, -1, 1, Matrix4x4.Identity, 4f, IsFallbackPbr: true)], view, proj, eye, size, size, 0f, CancellationToken.None, opts, null, camera.NearPlane, camera.FarPlane);
        var f3 = renderer.Render([new(30, -1, 1, Matrix4x4.Identity, 4f, IsFallbackPbr: true)], view, proj, eye, size, size, 0f, CancellationToken.None, opts, null, camera.NearPlane, camera.FarPlane);
        var f4 = renderer.Render([new(40, -1, 1, Matrix4x4.Identity, 4f, IsFallbackPbr: true)], view, proj, eye, size, size, 0f, CancellationToken.None, opts, null, camera.NearPlane, camera.FarPlane);

        Assert.True(f1.RenderedItemIndices.SetEquals([10]));
        Assert.True(f2.RenderedItemIndices.SetEquals([20]));
        Assert.True(f3.RenderedItemIndices.SetEquals([30]));
        Assert.True(f4.RenderedItemIndices.SetEquals([40]));
    }

    // -------------------------------------------------------------------------
    // 8. Native GPU Instancing (INSTANCING_ON + DrawIndexedInstanced) Across Built-in, URP, and HDRP
    // -------------------------------------------------------------------------

    [Fact]
    public void NativeGpuInstancing_ProducesZeroPixelDiffVsNonInstanced_AcrossBuiltinUrpAndHdrp()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int width = 160;
        const int height = 128;

        // A. Built-in Pipeline: plain instanced arrays (unity_ObjectToWorldArray / unity_WorldToObjectArray),
        //    negative-scale mirrored FrontCcw batch split, ForwardBase + ShadowCaster + Depth.
        {
            var builtinMat = PrepareBuiltinInstancedMaterial();
            Assert.NotNull(((ShaderPreviewDraw)builtinMat.Operations[0]).InstancedPass);
            Assert.NotNull(builtinMat.ShadowCasterDraw?.InstancedPass);

            var fallbackGround = new FallbackPbrMaterialData(
                BaseColorLinear: new Vector4(0.75f, 0.75f, 0.75f, 1f),
                EmissionColorLinear: Vector4.Zero,
                UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
                Metallic: 0f,
                Smoothness: 0.25f,
                IsDoubleSided: true);

            var env = new Scene3DEnvironmentInfo();
            var sun = new Scene3DLightInfo("Sun", LightType.Directional, Vector3.Normalize(new Vector3(0.4f, -0.82f, -0.4f)), Vector3.One, 2.2f, 0f, true)
            {
                ShadowType = 2,
                ShadowStrength = 0.85f
            };
            var camera = CreateCamera(new Vector3(0f, 4.2f, 9.5f), pitchRad: -0.38f, yawRad: MathF.PI);
            var (view, proj, eye) = ConvertCamera(camera, (float)width / height);
            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
                Scene3DSceneBuilder.FinalizeSceneLights([sun], env), true, env, camera.Position);
            var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = true, EnableSkybox = false };

            var draws = new List<Scene3DShaderDraw>(16)
            {
                new(0, MaterialKey: -1, MeshKey: 1, WorldUnity: Matrix4x4.CreateScale(9f, 1f, 9f) * Matrix4x4.CreateTranslation(0f, -0.6f, 0f), ViewDepth: 9f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 1)
            };
            // 8 normal-scale boxes + 4 negatively-scaled mirrored boxes (must split FrontCcw cleanly!).
            for (int i = 0; i < 12; i++)
            {
                float x = ((i % 4) - 1.5f) * 1.45f;
                float z = ((i / 4) - 1.0f) * 1.55f;
                bool mirrored = i >= 8;
                var scale = mirrored ? Matrix4x4.CreateScale(-0.65f, 0.85f, 0.65f) : Matrix4x4.CreateScale(0.65f, 0.85f, 0.65f);
                var rot = Matrix4x4.CreateRotationY(i * 0.27f);
                var world = scale * rot * Matrix4x4.CreateTranslation(x, 0.1f, z);
                draws.Add(new Scene3DShaderDraw(1 + i, MaterialKey: 1, MeshKey: 2, WorldUnity: world, ViewDepth: 8f + z * 0.2f, CastShadows: 1, ReceiveShadows: 1));
            }

            using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
            renderer.AddMaterial(1, builtinMat);
            renderer.SetFallbackMaterial(-1, fallbackGround);
            AddHorizontalPlaneMesh(renderer, meshKey: 1);
            AddCompactBoxMesh(renderer, meshKey: 2);
            renderer.ForceDisableShadowCache = true;

            // Ring-buffered instanced vs non-instanced
            renderer.ForceDisableCbRingBuffer = false;
            renderer.ForceDisableInstancing = false;
            var instRing = renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);
            int instDraws = renderer.LastFrameDrawCallCount;
            int instBatches = renderer.LastFrameInstancedDrawCallCount;
            int instInstances = renderer.LastFrameInstancedInstanceCount;

            renderer.ForceDisableInstancing = true;
            var nonInstRing = renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);
            int nonInstDraws = renderer.LastFrameDrawCallCount;

            // Legacy non-ring instanced vs non-instanced
            renderer.ForceDisableCbRingBuffer = true;
            renderer.ForceDisableInstancing = false;
            var instLegacy = renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);

            int diffRing = CountDifferentPixels(instRing.RgbaPixels, nonInstRing.RgbaPixels, out int maxDeltaRing);
            int diffLegacy = CountDifferentPixels(instLegacy.RgbaPixels, nonInstRing.RgbaPixels, out int maxDeltaLegacy);
            _output.WriteLine($"Built-in INSTANCING_ON: draws {nonInstDraws} -> {instDraws} (instBatches={instBatches}, instInstances={instInstances}), diffRing={diffRing} (maxDelta={maxDeltaRing}), diffLegacy={diffLegacy} (maxDelta={maxDeltaLegacy})");
            Assert.True(CountLitPixels(instRing.RgbaPixels) > 1500);
            Assert.True(instBatches >= 4, $"Expected >= 4 instanced batches (2 color + 2 shadow for normal/mirrored), got {instBatches}.");
            Assert.True(instInstances >= 24, $"Expected >= 24 instanced draws (12 color + 12 shadow), got {instInstances}.");
            Assert.True(instDraws < nonInstDraws);
            Assert.Equal(0, diffRing);
            Assert.Equal(0, diffLegacy);
        }

        // B. URP Pipeline: UnityInstancing_PerDraw0 struct array (with per-instance unity_LightmapSTArray),
        //    custom uniform instanced CB (UnityInstancing_Props _BaseColorArray replicated across all instances),
        //    ReflectionProbe batch split + UniversalForward + ShadowCaster.
        {
            var urpMat = PrepareUrpInstancedMaterial();
            Assert.NotNull(((ShaderPreviewDraw)urpMat.Operations[0]).InstancedPass);
            Assert.NotNull(urpMat.ShadowCasterDraw?.InstancedPass);

            var env = new Scene3DEnvironmentInfo { ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal };
            var sun = new Scene3DLightInfo("Sun", LightType.Directional, Vector3.Normalize(new Vector3(0.35f, -0.82f, -0.45f)), Vector3.One, 2.0f, 0f, true)
            {
                ShadowType = 2,
                ShadowStrength = 0.85f
            };
            var camera = CreateCamera(new Vector3(0f, 3.8f, 9.0f), pitchRad: -0.35f, yawRad: MathF.PI);
            var (view, proj, eye) = ConvertCamera(camera, (float)width / height);
            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
                Scene3DSceneBuilder.FinalizeSceneLights([sun], env), true, env, camera.Position);
            var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = true, EnableSkybox = false };

            // Build a 4x4 colorful lightmap texture so distinct LightmapScaleOffset per instance produces visibly distinct shading!
            byte[] lmPixels = new byte[4 * 4 * 4];
            for (int y = 0; y < 4; y++)
            {
                for (int x = 0; x < 4; x++)
                {
                    int o = (y * 4 + x) * 4;
                    lmPixels[o + 0] = (byte)(40 + x * 65);
                    lmPixels[o + 1] = (byte)(40 + y * 65);
                    lmPixels[o + 2] = (byte)(220 - ((x + y) * 28));
                    lmPixels[o + 3] = 255;
                }
            }
            var lmTex = new ShaderPreviewTexture(4, 4, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, lmPixels, Filter: 0, Wrap: 1, Anisotropy: 1, MipBias: 0f, Srgb: false);

            var probeCubeA = CreateSolidCubemapTexture(255, 64, 64);
            var probeCubeB = CreateSolidCubemapTexture(64, 64, 255);
            var probeA = new Scene3DReflectionProbeGpuEntry(
                WorldPositionUnity: new Vector3(-2f, 0f, 0f),
                BoxMinUnity: new Vector3(-5f, -3f, -5f),
                BoxMaxUnity: new Vector3(0f, 3f, 5f),
                Intensity: 1.0f,
                BlendDistance: 0f,
                BoxProjection: false,
                Importance: 1,
                IsHdr: false,
                Cubemap: probeCubeA,
                SourceFormat: TextureFormat.RGBA32);
            var probeB = new Scene3DReflectionProbeGpuEntry(
                WorldPositionUnity: new Vector3(2f, 0f, 0f),
                BoxMinUnity: new Vector3(0.01f, -3f, -5f),
                BoxMaxUnity: new Vector3(5f, 3f, 5f),
                Intensity: 1.0f,
                BlendDistance: 0f,
                BoxProjection: false,
                Importance: 1,
                IsHdr: false,
                Cubemap: probeCubeB,
                SourceFormat: TextureFormat.RGBA32);

            var draws = new List<Scene3DShaderDraw>(10);
            for (int i = 0; i < 10; i++)
            {
                float x = (i < 5 ? -2.8f + (i % 5) * 0.55f : 0.6f + (i % 5) * 0.55f);
                float z = ((i % 2) == 0 ? -0.9f : 0.9f);
                var world = Matrix4x4.CreateScale(0.55f, 0.9f, 0.55f) * Matrix4x4.CreateTranslation(x, 0.1f, z);
                // Distinct lightmap tile per instance + mixed explicit (-1 spatial lookup!) and explicit probe indices!
                var lmSt = new Vector4(0.25f, 0.25f, (i % 4) * 0.25f, ((i / 4) % 4) * 0.25f);
                int probeIdx = i < 4 ? 0 : (i < 7 ? 1 : -1);
                draws.Add(new Scene3DShaderDraw(i, MaterialKey: 1, MeshKey: 1, WorldUnity: world, ViewDepth: 8f + z * 0.1f,
                    CastShadows: 1, ReceiveShadows: 1, LightmapIndex: 0, LightmapScaleOffset: lmSt, ReflectionProbeIndex: probeIdx));
            }

            using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
            renderer.AddMaterial(1, urpMat);
            renderer.SetLightmaps([new Scene3DLightmapGpuEntry(0, lmTex)]);
            renderer.SetReflectionProbes([probeA, probeB]);
            AddCompactBoxMesh(renderer, meshKey: 1);
            renderer.ForceDisableShadowCache = true;

            renderer.ForceDisableCbRingBuffer = false;
            renderer.ForceDisableInstancing = false;
            var instRing = renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);
            int instDraws = renderer.LastFrameDrawCallCount;
            int instBatches = renderer.LastFrameInstancedDrawCallCount;

            renderer.ForceDisableInstancing = true;
            var nonInstRing = renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);
            int nonInstDraws = renderer.LastFrameDrawCallCount;

            renderer.ForceDisableCbRingBuffer = true;
            renderer.ForceDisableInstancing = false;
            var instLegacy = renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);

            int diffRing = CountDifferentPixels(instRing.RgbaPixels, nonInstRing.RgbaPixels, out int maxDeltaRing);
            int diffLegacy = CountDifferentPixels(instLegacy.RgbaPixels, nonInstRing.RgbaPixels, out int maxDeltaLegacy);
            _output.WriteLine($"URP INSTANCING_ON (LightmapSTArray + UniformProps + ProbeSplit): draws {nonInstDraws} -> {instDraws} (instBatches={instBatches}), diffRing={diffRing} (maxDelta={maxDeltaRing}), diffLegacy={diffLegacy} (maxDelta={maxDeltaLegacy})");
            Assert.True(CountLitPixels(instRing.RgbaPixels) > 1000);
            Assert.True(instBatches >= 3, $"Expected >= 3 instanced batches (probe groups + shadow), got {instBatches}.");
            Assert.True(instDraws < nonInstDraws);
            Assert.Equal(0, diffRing);
            Assert.Equal(0, diffLegacy);
        }

        // C. HDRP Pipeline: GBuffer (single-pass AND forced DepthOnly prepass) + ShadowCaster CSM
        //    across 144B, 160B, and 192B UnityInstancing_PerDraw0 struct strides + per-instance RenderingLayer + mirrored split!
        int[] hdrpStrides = [144, 160, 192];
        foreach (int stride in hdrpStrides)
        {
            var hdrpEnv = CreateHdrpEnvironment(decals: false, ssao: false);
            var hdrpPrep = Scene3DShaderPrepareOptions.ForEnvironment(null, hdrpEnv);
            var hdrpMat = PrepareHdrpInstancedGBufferMaterial(hdrpPrep, perDrawStrideBytes: stride);
            Assert.NotNull(((ShaderPreviewDraw)hdrpMat.Operations[0]).InstancedPass);
            Assert.NotNull(hdrpMat.HdrpDepthDraw?.InstancedPass);
            Assert.NotNull(hdrpMat.ShadowCasterDraw?.InstancedPass);

            var sun = new Scene3DLightInfo("Sun", LightType.Directional, Vector3.Normalize(new Vector3(0.35f, -0.82f, -0.45f)), Vector3.One, 3.0f, 0f, true)
            {
                Hdrp = new Scene3DHdrpLight(0f, 10000f, false, true, true, 0, CastsShadows: true, ShadowDimmer: 1f, ShadowResolution: 512)
            };
            var camera = CreateCamera(new Vector3(0f, 4.5f, 10.5f), pitchRad: -0.38f, yawRad: MathF.PI);
            var (view, proj, eye) = ConvertCamera(camera, (float)width / height);
            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
                Scene3DSceneBuilder.FinalizeSceneLights([sun], hdrpEnv), true, hdrpEnv, camera.Position);
            var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = true, EnableSkybox = false };

            var draws = new List<Scene3DShaderDraw>(17)
            {
                new(0, MaterialKey: 1, MeshKey: 2, WorldUnity: Matrix4x4.CreateScale(10f, 0.2f, 10f) * Matrix4x4.CreateTranslation(0f, -0.7f, 0f), ViewDepth: 10f, CastShadows: 0, ReceiveShadows: 1, RenderingLayerMask: 1u)
            };
            for (int i = 0; i < 16; i++)
            {
                float x = ((i % 4) - 1.5f) * 1.45f;
                float z = ((i / 4) - 1.5f) * 1.45f;
                bool mirrored = i >= 12;
                var scale = mirrored ? Matrix4x4.CreateScale(-0.6f, 0.85f, 0.6f) : Matrix4x4.CreateScale(0.6f, 0.85f, 0.6f);
                var world = scale * Matrix4x4.CreateRotationY(i * 0.21f) * Matrix4x4.CreateTranslation(x, 0.1f, z);
                uint layerMask = (i & 1) == 0 ? 1u : 257u;
                draws.Add(new Scene3DShaderDraw(1 + i, MaterialKey: 1, MeshKey: 2, WorldUnity: world, ViewDepth: 9f + z * 0.15f,
                    CastShadows: 1, ReceiveShadows: 1, RenderingLayerMask: layerMask));
            }

            using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
            renderer.AddMaterial(1, hdrpMat);
            AddHorizontalPlaneMesh(renderer, meshKey: 1);
            AddCompactBoxMesh(renderer, meshKey: 2);
            renderer.ForceDisableShadowCache = true;

            // Single-pass GBuffer + CSM instanced vs non-instanced
            renderer.ForceHdrpDepthPrepass = false;
            renderer.ForceDisableCbRingBuffer = false;
            renderer.ForceDisableInstancing = false;
            var singlePassInst = renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);
            Assert.True(renderer.LastFrameSkippedHdrpDepthPrepass);
            int spInstDraws = renderer.LastFrameDrawCallCount;
            int spInstBatches = renderer.LastFrameInstancedDrawCallCount;

            renderer.ForceDisableInstancing = true;
            var singlePassNonInst = renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);
            int spNonInstDraws = renderer.LastFrameDrawCallCount;

            // Forced DepthOnly prepass + GBuffer + CSM instanced vs non-instanced (both ring & legacy!)
            renderer.ForceHdrpDepthPrepass = true;
            renderer.ForceDisableInstancing = false;
            var prepassInst = renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);
            Assert.False(renderer.LastFrameSkippedHdrpDepthPrepass);
            int ppInstDraws = renderer.LastFrameDrawCallCount;

            renderer.ForceDisableCbRingBuffer = true;
            var prepassInstLegacy = renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);

            renderer.ForceDisableCbRingBuffer = false;
            renderer.ForceDisableInstancing = true;
            var prepassNonInst = renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);
            int ppNonInstDraws = renderer.LastFrameDrawCallCount;

            int diffSp = CountDifferentPixels(singlePassInst.RgbaPixels, singlePassNonInst.RgbaPixels, out int maxDeltaSp);
            int diffPp = CountDifferentPixels(prepassInst.RgbaPixels, prepassNonInst.RgbaPixels, out int maxDeltaPp);
            int diffLegacy = CountDifferentPixels(prepassInstLegacy.RgbaPixels, prepassNonInst.RgbaPixels, out int maxDeltaLegacy);
            int litSp = CountLitPixels(singlePassInst.RgbaPixels);
            _output.WriteLine($"HDRP INSTANCING_ON (stride={stride}B): lit={litSp} px, singlePass draws {spNonInstDraws}->{spInstDraws} (batches={spInstBatches}), prepass draws {ppNonInstDraws}->{ppInstDraws}, diffSp={diffSp}(max={maxDeltaSp}), diffPp={diffPp}(max={maxDeltaPp}), diffLegacy={diffLegacy}(max={maxDeltaLegacy})");
            Assert.True(litSp > 1500, $"Expected > 1500 lit pixels in HDRP instanced scene (stride={stride}B), got {litSp}.");
            Assert.True(spInstBatches >= 4);
            Assert.True(spInstDraws * 3 < spNonInstDraws, $"Expected >3x draw reduction on HDRP single-pass ({spNonInstDraws} -> {spInstDraws}).");
            Assert.True(ppInstDraws * 3 < ppNonInstDraws, $"Expected >3x draw reduction on HDRP prepass ({ppNonInstDraws} -> {ppInstDraws}).");
            Assert.Equal(0, diffSp);
            Assert.Equal(0, diffPp);
            Assert.Equal(0, diffLegacy);
        }
    }

    // -------------------------------------------------------------------------
    // 9. Instanced Fallback PBR & Instanced Fallback ShadowCaster (0 px diff)
    // -------------------------------------------------------------------------

    [Fact]
    public void InstancedFallbackPbrAndShadowCaster_ProduceZeroPixelDiffVsNonInstanced_WithMirroredCutoutAndLightmaps()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int width = 160;
        const int height = 128;

        // Checkerboard alpha texture for cutout shadows + opaque color
        byte[] cutoutPixels = new byte[16 * 16 * 4];
        for (int y = 0; y < 16; y++)
        {
            for (int x = 0; x < 16; x++)
            {
                int o = (y * 16 + x) * 4;
                bool keep = ((x >> 2) + (y >> 2)) % 2 == 0;
                cutoutPixels[o + 0] = 60;
                cutoutPixels[o + 1] = 210;
                cutoutPixels[o + 2] = 95;
                cutoutPixels[o + 3] = keep ? (byte)255 : (byte)0;
            }
        }
        var cutoutTex = new ShaderPreviewTexture(16, 16, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, cutoutPixels, Filter: 0, Wrap: 0, Anisotropy: 1, MipBias: 0f, Srgb: true);

        byte[] lmPixels = new byte[4 * 4 * 4];
        for (int y = 0; y < 4; y++)
        {
            for (int x = 0; x < 4; x++)
            {
                int o = (y * 4 + x) * 4;
                lmPixels[o + 0] = (byte)(60 + x * 60);
                lmPixels[o + 1] = (byte)(60 + y * 60);
                lmPixels[o + 2] = (byte)(240 - x * 45);
                lmPixels[o + 3] = 255;
            }
        }
        var lmTex = new ShaderPreviewTexture(4, 4, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, lmPixels, Filter: 0, Wrap: 1, Anisotropy: 1, MipBias: 0f, Srgb: false);

        var solidMat = new FallbackPbrMaterialData(
            BaseColorLinear: new Vector4(0.85f, 0.55f, 0.30f, 1f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 0.15f,
            Smoothness: 0.55f,
            IsDoubleSided: false);
        var cutoutMat = new FallbackPbrMaterialData(
            BaseColorLinear: Vector4.One,
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.35f,
            AlphaMode: 1,
            AlphaCutoff: 0.5f,
            IsDoubleSided: true,
            BaseMap: cutoutTex);

        var env = new Scene3DEnvironmentInfo { ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal };
        var sun = new Scene3DLightInfo("Sun", LightType.Directional, Vector3.Normalize(new Vector3(0.38f, -0.82f, -0.42f)), Vector3.One, 2.4f, 0f, true)
        {
            ShadowType = 2,
            ShadowStrength = 0.88f
        };
        var camera = CreateCamera(new Vector3(0f, 4.5f, 10.2f), pitchRad: -0.38f, yawRad: MathF.PI);
        var (view, proj, eye) = ConvertCamera(camera, (float)width / height);
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([sun], env), true, env, camera.Position);
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = true, EnableSkybox = false };

        var draws = new List<Scene3DShaderDraw>(25)
        {
            new(0, MaterialKey: -1, MeshKey: 1, WorldUnity: Matrix4x4.CreateScale(11f, 1f, 11f) * Matrix4x4.CreateTranslation(0f, -0.6f, 0f), ViewDepth: 10f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 1)
        };
        // 12 solid boxes (8 normal + 4 negatively scaled mirrored, with distinct per-instance LightmapScaleOffset!)
        for (int i = 0; i < 12; i++)
        {
            float x = ((i % 4) - 1.5f) * 1.5f;
            float z = ((i / 4) - 1.5f) * 1.35f - 0.5f;
            bool mirrored = i >= 8;
            var scale = mirrored ? Matrix4x4.CreateScale(-0.6f, 0.85f, 0.6f) : Matrix4x4.CreateScale(0.6f, 0.85f, 0.6f);
            var world = scale * Matrix4x4.CreateRotationY(i * 0.23f) * Matrix4x4.CreateTranslation(x, 0.1f, z);
            var lmSt = new Vector4(0.25f, 0.25f, (i % 4) * 0.25f, ((i / 4) % 4) * 0.25f);
            draws.Add(new Scene3DShaderDraw(1 + i, MaterialKey: -1, MeshKey: 2, WorldUnity: world, ViewDepth: 9f + z * 0.1f,
                IsFallbackPbr: true, CastShadows: 1, ReceiveShadows: 1, LightmapIndex: 0, LightmapScaleOffset: lmSt));
        }
        // 8 cutout alpha-tested quads casting patterned shadows
        for (int i = 0; i < 8; i++)
        {
            float x = ((i % 4) - 1.5f) * 1.5f;
            float z = (i < 4 ? 1.5f : 2.6f);
            var world = Matrix4x4.CreateScale(0.75f, 0.75f, 1f) * Matrix4x4.CreateTranslation(x, 0.25f, z);
            draws.Add(new Scene3DShaderDraw(13 + i, MaterialKey: -2, MeshKey: 3, WorldUnity: world, ViewDepth: 7f + z * 0.1f,
                IsFallbackPbr: true, CastShadows: 2, ReceiveShadows: 1));
        }

        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
        renderer.SetFallbackMaterial(-1, solidMat);
        renderer.SetFallbackMaterial(-2, cutoutMat);
        renderer.SetLightmaps([new Scene3DLightmapGpuEntry(0, lmTex)]);
        AddHorizontalPlaneMesh(renderer, meshKey: 1);
        AddCompactBoxMesh(renderer, meshKey: 2);
        AddUnitQuadMesh(renderer, meshKey: 3);
        renderer.ForceDisableShadowCache = true;

        renderer.ForceDisableCbRingBuffer = false;
        renderer.ForceDisableInstancing = false;
        var instRing = renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);
        int instDraws = renderer.LastFrameDrawCallCount;
        int instBatches = renderer.LastFrameInstancedDrawCallCount;
        int instInstances = renderer.LastFrameInstancedInstanceCount;

        renderer.ForceDisableInstancing = true;
        var nonInstRing = renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);
        int nonInstDraws = renderer.LastFrameDrawCallCount;

        renderer.ForceDisableCbRingBuffer = true;
        renderer.ForceDisableInstancing = false;
        var instLegacy = renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);

        int diffRing = CountDifferentPixels(instRing.RgbaPixels, nonInstRing.RgbaPixels, out int maxDeltaRing);
        int diffLegacy = CountDifferentPixels(instLegacy.RgbaPixels, nonInstRing.RgbaPixels, out int maxDeltaLegacy);
        _output.WriteLine($"Fallback PBR+Shadow Instanced: draws {nonInstDraws} -> {instDraws} (batches={instBatches}, instances={instInstances}), diffRing={diffRing}(max={maxDeltaRing}), diffLegacy={diffLegacy}(max={maxDeltaLegacy})");
        Assert.True(CountLitPixels(instRing.RgbaPixels) > 1500);
        Assert.True(instBatches >= 6, $"Expected >= 6 instanced batches (normal/mirrored/cutout color + shadow), got {instBatches}.");
        Assert.True(instInstances >= 40, $"Expected >= 40 instanced objects (20 color + 20 shadow), got {instInstances}.");
        Assert.True(instDraws * 3 < nonInstDraws);
        Assert.Equal(0, diffRing);
        Assert.Equal(0, diffLegacy);
    }

    // -------------------------------------------------------------------------
    // 10. Zero-Alloc ShaderPreviewService.BindConstantsInto Steady State
    // -------------------------------------------------------------------------

    [Fact]
    public void BindConstantsInto_SteadyState_AllocatesZeroBytes()
    {
        var minimalStage = new ShaderPreviewStage([0x44, 0x58, 0x42, 0x43], [], []);
        var fwdPass = new SyntheticPassDef("ForwardBase", "ForwardBase", [([], minimalStage)], [([], minimalStage)])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
        };
        var sub = new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), "", [fwdPass]);
        var baseScene = ShaderPreviewService.PrepareFromReader(
            new SyntheticShaderPreviewReader("Synthetic/BuiltinConstantBinding", [sub]),
            sceneOptions: Scene3DShaderPrepareOptions.Default,
            isPassCompatible: static _ => true);
        var mainTex = new ShaderPreviewTexture(4, 4, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, new byte[4 * 4 * 4], Filter: 1, Wrap: 0, Anisotropy: 1, MipBias: 0f);
        var values = new Dictionary<string, Vector4>(baseScene.Values, StringComparer.Ordinal)
        {
            ["_MainTex_ST"] = new Vector4(1f, 1f, 0f, 0f),
            ["_MainTex_HDR"] = new Vector4(1f, 1f, 0f, 0f),
            ["_BaseColor"] = Vector4.One
        };
        var textures = new Dictionary<string, ShaderPreviewTexture>(baseScene.Textures, StringComparer.Ordinal)
        {
            ["_MainTex"] = mainTex
        };
        var builtinScene = baseScene with { Values = values, Textures = textures };
        var draw = (ShaderPreviewDraw)builtinScene.Operations[0];
        var buffer = new ShaderPreviewBuffer(
            "StressPerDraw",
            Slot: 0,
            Size: 512,
            [
                new ShaderPreviewParameter("unity_ObjectToWorldArray", 0, 4, 4, true, 1, 0),
                new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 64),
                new ShaderPreviewParameter("_Time", 0, 1, 4, false, 1, 128),
                new ShaderPreviewParameter("_ScreenParams", 0, 1, 4, false, 1, 144),
                new ShaderPreviewParameter("_WorldSpaceCameraPos", 0, 1, 4, false, 1, 160),
                new ShaderPreviewParameter("_MainTex_TexelSize", 0, 1, 4, false, 1, 176),
                new ShaderPreviewParameter("_MainTex_ST", 0, 1, 4, false, 1, 192),
                new ShaderPreviewParameter("_MainTex_HDR", 0, 1, 4, false, 1, 208),
                new ShaderPreviewParameter("_BaseColorArray", 0, 1, 4, false, 1, 224),
                new ShaderPreviewParameter("unity_4LightPosX0", 0, 1, 4, false, 1, 240),
                new ShaderPreviewParameter("unity_LightColor", 0, 1, 4, false, 4, 256)
            ]);

        var view = Matrix4x4.CreateLookAt(new Vector3(0f, 2f, 5f), Vector3.Zero, Vector3.UnitY);
        var proj = Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 16f / 9f, 0.1f, 100f);
        var eye = new Vector3(0f, 2f, 5f);
        var emptyCaptures = new HashSet<string>(StringComparer.Ordinal);
        byte[] dest = new byte[512];

        // Warm up caches and JIT
        for (int i = 0; i < 8; i++)
        {
            ShaderPreviewService.BindConstantsInto(
                dest, builtinScene, draw, buffer, view, proj, eye, 1280, 720, emptyCaptures,
                time: 1.5f, deltaTime: 0.016f, lighting: null, cameraTextures: null, motion: null,
                billboardTransform: null, unusedVertexParameter: null);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            ShaderPreviewService.BindConstantsInto(
                dest, builtinScene, draw, buffer, view, proj, eye, 1280, 720, emptyCaptures,
                time: 1.5f + i * 0.016f, deltaTime: 0.016f, lighting: null, cameraTextures: null, motion: null,
                billboardTransform: null, unusedVertexParameter: null);
        }
        long after = GC.GetAllocatedBytesForCurrentThread();
        long allocated = after - before;
        _output.WriteLine($"BindConstantsInto x1000 steady-state allocations: {allocated} bytes");
        Assert.Equal(0L, allocated);
    }

    // -------------------------------------------------------------------------
    // 11. Reusable Readback Buffer (Backwards-Compatible Default + 4-Slot Ring)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("dx11")]
    [InlineData("vulkan")]
    [InlineData("opengl")]
    [InlineData("opengl41")]
    public void ReusableReadbackBuffer_PreservesDefaultIsolation_ReusesFourSlotRingWithZeroPixelDiff_AndCutsPerFrameAllocs(string backend)
    {
        if (backend == "dx11" && !IsD3D11Available() ||
            backend == "vulkan" && !VulkanPreviewDevice.IsAvailable() ||
            backend is "opengl" or "opengl41" && !OpenGlOffscreenContext.IsAvailable(out _))
        {
            return;
        }

        const int width = 256;
        const int height = 256;
        int expectedBytes = width * height * 4; // 262,144 bytes

        var fallbackMat = new FallbackPbrMaterialData(
            BaseColorLinear: new Vector4(0.35f, 0.72f, 0.92f, 1f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 0.2f,
            Smoothness: 0.6f,
            IsDoubleSided: true);
        var camera = CreateCamera(new Vector3(0f, 1.5f, 4.5f), pitchRad: -0.25f, yawRad: MathF.PI);
        var (view, proj, eye) = ConvertCamera(camera, 1f);
        var draws = new Scene3DShaderDraw[]
        {
            new(0, MaterialKey: -1, MeshKey: 1, WorldUnity: Matrix4x4.Identity, ViewDepth: 4.5f, IsFallbackPbr: true)
        };

        IShaderPreviewDevice device = backend switch
        {
            "dx11" => new D3D11PreviewDevice(),
            "vulkan" => new VulkanPreviewDevice(),
            "opengl" => new OpenGlPreviewDevice(),
            "opengl41" => new OpenGlPreviewDevice(forceSoftware: null, forceGl41Profile: true),
            _ => throw new ArgumentOutOfRangeException(nameof(backend))
        };
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
        using var context = device.EnterContextScope();
        renderer.SetFallbackMaterial(-1, fallbackMat);
        AddCompactBoxMesh(renderer, meshKey: 1);

        // 1. Default ReuseReadbackBuffer = false returns a fresh byte[] on every call (backwards-compatible).
        var defaultOpts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false, ReuseReadbackBuffer = false };
        var def0 = renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, defaultOpts, null, camera.NearPlane, camera.FarPlane);
        var def1 = renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, defaultOpts, null, camera.NearPlane, camera.FarPlane);
        Assert.Equal(expectedBytes, def0.RgbaPixels.Length);
        Assert.False(ReferenceEquals(def0.RgbaPixels, def1.RgbaPixels), "Default ReuseReadbackBuffer=false must allocate distinct buffers per frame.");
        long managedBeforeReuse = renderer.CaptureMemoryMetrics().ManagedBufferBytes;

        // 2. ReuseReadbackBuffer = true uses a 4-slot ring (slots 0..3 distinct, slot 4 == slot 0, slot 5 == slot 1) with 0 px diff.
        var reuseOpts = defaultOpts with { ReuseReadbackBuffer = true };
        var ringBuffers = new byte[6][];
        for (int i = 0; i < 6; i++)
        {
            var frame = renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, reuseOpts, null, camera.NearPlane, camera.FarPlane);
            ringBuffers[i] = frame.RgbaPixels;
            Assert.Equal(0, CountDifferentPixels(frame.RgbaPixels, def0.RgbaPixels));
        }

        for (int a = 0; a < 4; a++)
        {
            for (int b = a + 1; b < 4; b++)
            {
                Assert.False(ReferenceEquals(ringBuffers[a], ringBuffers[b]), $"Ring slots {a} and {b} must not alias.");
            }
        }
        Assert.True(ReferenceEquals(ringBuffers[4], ringBuffers[0]), "Frame 4 must wrap and reuse ring slot 0.");
        Assert.True(ReferenceEquals(ringBuffers[5], ringBuffers[1]), "Frame 5 must wrap and reuse ring slot 1.");
        var memory = renderer.CaptureMemoryMetrics();
        Assert.Equal(4L * expectedBytes, memory.ManagedBufferBytes - managedBeforeReuse);
        Assert.Equal(device is OpenGlPreviewDevice ? 0 : expectedBytes, memory.StagingBytes);

        if (device is D3D11PreviewDevice)
        {
            var shared = renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None,
                reuseOpts with { UseSharedPresent = true }, null, camera.NearPlane, camera.FarPlane);
            Assert.NotEqual(0, shared.SharedPresentHandle);
            Assert.Equal(def0.RgbaPixels, shared.RgbaPixels);
            Assert.Equal(memory.StagingBytes, renderer.CaptureMemoryMetrics().StagingBytes);
        }

        // 3. Steady-state allocation check: ReuseReadbackBuffer = true eliminates the 262 KB/frame pixel array churn!
        long allocBeforeDefault = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 8; i++)
        {
            renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, defaultOpts, null, camera.NearPlane, camera.FarPlane);
        }
        long bytesPerFrameDefault = (GC.GetAllocatedBytesForCurrentThread() - allocBeforeDefault) / 8;

        long allocBeforeReuse = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 8; i++)
        {
            renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, reuseOpts, null, camera.NearPlane, camera.FarPlane);
        }
        long bytesPerFrameReuse = (GC.GetAllocatedBytesForCurrentThread() - allocBeforeReuse) / 8;

        _output.WriteLine($"Readback 256x256 allocs/frame: default={bytesPerFrameDefault:N0} B vs reuse={bytesPerFrameReuse:N0} B");
        Assert.True(bytesPerFrameDefault >= expectedBytes, $"Expected default readback to allocate >= {expectedBytes} B/frame, got {bytesPerFrameDefault}.");
        Assert.True(bytesPerFrameReuse < 16_384, $"Expected steady-state reusable readback allocs < 16 KB/frame, got {bytesPerFrameReuse} B/frame.");

        var resized = renderer.Render(draws, view, proj, eye, 127, 91, 0f, CancellationToken.None,
            reuseOpts, null, camera.NearPlane, camera.FarPlane);
        var smaller = renderer.CaptureMemoryMetrics();
        Assert.Equal(127L * 91 * 4, smaller.ManagedBufferBytes - managedBeforeReuse);
        Assert.Equal(device is OpenGlPreviewDevice ? 0 : 127L * 91 * 4, smaller.StagingBytes);
        var direct = renderer.Render(draws, view, proj, eye, 127, 91, 0f, CancellationToken.None,
            reuseOpts with { RequireCpuReadback = false, UseSharedPresent = device is D3D11PreviewDevice },
            null, camera.NearPlane, camera.FarPlane);
        Assert.Empty(direct.RgbaPixels);
        if (device is D3D11PreviewDevice)
            Assert.NotEqual(0, direct.SharedPresentHandle);
        var gpuOnly = renderer.CaptureMemoryMetrics();
        Assert.Equal(managedBeforeReuse, gpuOnly.ManagedBufferBytes);
        Assert.Equal(0, gpuOnly.StagingBytes);
        var resizedReference = renderer.Render(draws, view, proj, eye, 127, 91, 0f, CancellationToken.None,
            defaultOpts, null, camera.NearPlane, camera.FarPlane);
        Assert.Equal(127 * 91 * 4, resized.RgbaPixels.Length);
        Assert.Equal(resizedReference.RgbaPixels, resized.RgbaPixels);
        Assert.Equal(def1.RgbaPixels, def0.RgbaPixels);
    }

    [Fact]
    public void DxbcDynamicInstancedBufferExpansionAndPerFrameUniformShCoherence()
    {
        if (!IsD3D11Available())
        {
            _output.WriteLine("Skipping GPU test: D3D11 unavailable.");
            return;
        }

        // Mirrors compiled Unity D3D11 shaders where UNITY_INSTANCED_ARRAY_SIZE = 2 in DXBC metadata
        // (dcl_constantbuffer CBx[18], dynamicIndexed for PerDraw0 and CBx[14], dynamicIndexed for PerDraw2 SH).
        // Verifies that:
        // 1. TryExpandInstancedStageBytecodeCore patches DXBC CB bounds + recomputes valid MD5 checksums up to 455/511.
        // 2. 20 instances (> 2!) render in a single DrawIndexedInstanced batch on live D3D11 with 0 px diff.
        // 3. Uniform instanced PerDraw2 (unity_SHArArray..unity_SHCArray) refreshes per-frame from ambient SH with 0 px diff.
        const string nonInstVsHlsl = """
            cbuffer UnityPerDraw : register(b0) {
                float4x4 unity_ObjectToWorld;
                float4x4 unity_WorldToObject;
                uint4 unity_RenderingLayer;
            };
            cbuffer UnityPerCamera : register(b1) {
                float4x4 unity_MatrixVP;
            };
            struct VsIn { float4 pos : POSITION; float3 normal : NORMAL; };
            struct VsOut { float4 svPos : SV_POSITION; float3 worldNormal : TEXCOORD0; };
            VsOut main(VsIn v) {
                VsOut o;
                float4 wp = mul(unity_ObjectToWorld, float4(v.pos.xyz, 1.0));
                o.svPos = mul(unity_MatrixVP, wp);
                o.worldNormal = normalize(mul((float3x3)unity_ObjectToWorld, v.normal));
                return o;
            }
            """;

        const string nonInstPsHlsl = """
            cbuffer UnityPerDraw2 : register(b0) {
                float4 unity_SHAr;
                float4 unity_SHAg;
                float4 unity_SHAb;
                float4 unity_SHBr;
                float4 unity_SHBg;
                float4 unity_SHBb;
                float4 unity_SHC;
            };
            struct PsIn { float4 svPos : SV_POSITION; float3 worldNormal : TEXCOORD0; };
            float4 main(PsIn i) : SV_Target {
                float4 n = float4(normalize(i.worldNormal), 1.0);
                float3 sh = float3(dot(unity_SHAr, n), dot(unity_SHAg, n), dot(unity_SHAb, n)) + unity_SHC.rgb * 0.25;
                return float4(saturate(sh + 0.15), 1.0);
            }
            """;

        const string instVsHlsl = """
            struct PerDraw0Elem {
                float4x4 unity_ObjectToWorldArray;
                float4x4 unity_WorldToObjectArray;
                uint4 unity_RenderingLayerArray;
            };
            cbuffer UnityInstancing_PerDraw0 : register(b0) {
                PerDraw0Elem unity_Builtins0Array[2];
            };
            cbuffer UnityPerCamera : register(b1) {
                float4x4 unity_MatrixVP;
            };
            cbuffer UnityDrawCallInfo : register(b2) {
                uint unity_BaseInstanceID;
                uint unity_InstanceCount;
                uint2 _pad;
            };
            struct VsIn { float4 pos : POSITION; float3 normal : NORMAL; uint instId : SV_InstanceID; };
            struct VsOut { float4 svPos : SV_POSITION; float3 worldNormal : TEXCOORD0; nointerpolation uint instId : TEXCOORD1; };
            VsOut main(VsIn v) {
                VsOut o;
                uint id = v.instId + unity_BaseInstanceID;
                float4x4 m = unity_Builtins0Array[id].unity_ObjectToWorldArray;
                float4 wp = mul(m, float4(v.pos.xyz, 1.0));
                o.svPos = mul(unity_MatrixVP, wp);
                o.worldNormal = normalize(mul((float3x3)m, v.normal));
                o.instId = id;
                return o;
            }
            """;

        const string instPsHlsl = """
            struct PerDraw2Elem {
                float4 unity_SHArArray;
                float4 unity_SHAgArray;
                float4 unity_SHAbArray;
                float4 unity_SHBrArray;
                float4 unity_SHBgArray;
                float4 unity_SHBbArray;
                float4 unity_SHCArray;
            };
            cbuffer UnityInstancing_PerDraw2 : register(b0) {
                PerDraw2Elem unity_Builtins2Array[2];
            };
            cbuffer UnityDrawCallInfo : register(b2) {
                uint unity_BaseInstanceID;
                uint unity_InstanceCount;
                uint2 _pad;
            };
            struct PsIn { float4 svPos : SV_POSITION; float3 worldNormal : TEXCOORD0; nointerpolation uint instId : TEXCOORD1; };
            float4 main(PsIn i) : SV_Target {
                uint id = i.instId + unity_BaseInstanceID;
                float4 n = float4(normalize(i.worldNormal), 1.0);
                float3 sh = float3(
                    dot(unity_Builtins2Array[id].unity_SHArArray, n),
                    dot(unity_Builtins2Array[id].unity_SHAgArray, n),
                    dot(unity_Builtins2Array[id].unity_SHAbArray, n))
                    + unity_Builtins2Array[id].unity_SHCArray.rgb * 0.25;
                return float4(saturate(sh + 0.15), 1.0);
            }
            """;

        var camCb = new ShaderPreviewBuffer("UnityPerCamera", Slot: 1, Size: 64,
            [new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0)]);
        var drawInfoCb = new ShaderPreviewBuffer("UnityDrawCallInfo", Slot: 2, Size: 16,
            [
                new ShaderPreviewParameter("unity_BaseInstanceID", 5, 1, 1, false, 1, 0),
                new ShaderPreviewParameter("unity_InstanceCount", 5, 1, 1, false, 1, 4)
            ]);
        var nonInstPerDraw0 = new ShaderPreviewBuffer("UnityPerDraw", Slot: 0, Size: 144,
            [
                new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
                new ShaderPreviewParameter("unity_WorldToObject", 0, 4, 4, true, 1, 64),
                new ShaderPreviewParameter("unity_RenderingLayer", 5, 1, 4, false, 1, 128)
            ]);
        var nonInstPerDraw2 = new ShaderPreviewBuffer("UnityPerDraw2", Slot: 0, Size: 112,
            [
                new ShaderPreviewParameter("unity_SHAr", 0, 1, 4, false, 1, 0),
                new ShaderPreviewParameter("unity_SHAg", 0, 1, 4, false, 1, 16),
                new ShaderPreviewParameter("unity_SHAb", 0, 1, 4, false, 1, 32),
                new ShaderPreviewParameter("unity_SHBr", 0, 1, 4, false, 1, 48),
                new ShaderPreviewParameter("unity_SHBg", 0, 1, 4, false, 1, 64),
                new ShaderPreviewParameter("unity_SHBb", 0, 1, 4, false, 1, 80),
                new ShaderPreviewParameter("unity_SHC", 0, 1, 4, false, 1, 96)
            ]);

        var instPerDraw0 = new ShaderPreviewBuffer("UnityInstancing_PerDraw0", Slot: 0, Size: 288,
            [
                new ShaderPreviewParameter("unity_Builtins0Array[0].unity_ObjectToWorldArray", 0, 4, 4, true, 1, 0),
                new ShaderPreviewParameter("unity_Builtins0Array[0].unity_WorldToObjectArray", 0, 4, 4, true, 1, 64),
                new ShaderPreviewParameter("unity_Builtins0Array[0].unity_RenderingLayerArray", 5, 1, 4, false, 1, 128)
            ])
        {
            InstancedArrays =
            [
                new ShaderPreviewInstancedArray("unity_Builtins0Array", BaseOffset: 0, ElementStride: 144, MaxInstances: 2,
                [
                    new ShaderPreviewInstancedMember("unity_ObjectToWorldArray", 0, 4, 4, true, 1, 0),
                    new ShaderPreviewInstancedMember("unity_WorldToObjectArray", 0, 4, 4, true, 1, 64),
                    new ShaderPreviewInstancedMember("unity_RenderingLayerArray", 5, 1, 4, false, 1, 128)
                ])
            ]
        };

        var instPerDraw2 = new ShaderPreviewBuffer("UnityInstancing_PerDraw2", Slot: 0, Size: 224,
            [
                new ShaderPreviewParameter("unity_Builtins2Array[0].unity_SHArArray", 0, 1, 4, false, 1, 0),
                new ShaderPreviewParameter("unity_Builtins2Array[0].unity_SHAgArray", 0, 1, 4, false, 1, 16),
                new ShaderPreviewParameter("unity_Builtins2Array[0].unity_SHAbArray", 0, 1, 4, false, 1, 32),
                new ShaderPreviewParameter("unity_Builtins2Array[0].unity_SHBrArray", 0, 1, 4, false, 1, 48),
                new ShaderPreviewParameter("unity_Builtins2Array[0].unity_SHBgArray", 0, 1, 4, false, 1, 64),
                new ShaderPreviewParameter("unity_Builtins2Array[0].unity_SHBbArray", 0, 1, 4, false, 1, 80),
                new ShaderPreviewParameter("unity_Builtins2Array[0].unity_SHCArray", 0, 1, 4, false, 1, 96)
            ])
        {
            InstancedArrays =
            [
                new ShaderPreviewInstancedArray("unity_Builtins2Array", BaseOffset: 0, ElementStride: 112, MaxInstances: 2,
                [
                    new ShaderPreviewInstancedMember("unity_SHArArray", 0, 1, 4, false, 1, 0),
                    new ShaderPreviewInstancedMember("unity_SHAgArray", 0, 1, 4, false, 1, 16),
                    new ShaderPreviewInstancedMember("unity_SHAbArray", 0, 1, 4, false, 1, 32),
                    new ShaderPreviewInstancedMember("unity_SHBrArray", 0, 1, 4, false, 1, 48),
                    new ShaderPreviewInstancedMember("unity_SHBgArray", 0, 1, 4, false, 1, 64),
                    new ShaderPreviewInstancedMember("unity_SHBbArray", 0, 1, 4, false, 1, 80),
                    new ShaderPreviewInstancedMember("unity_SHCArray", 0, 1, 4, false, 1, 96)
                ])
            ]
        };

        var nonInstVs = new ShaderPreviewStage(CompileHlsl(nonInstVsHlsl, "main", "vs_5_0"), [nonInstPerDraw0, camCb], []);
        var nonInstPs = new ShaderPreviewStage(CompileHlsl(nonInstPsHlsl, "main", "ps_5_0"), [nonInstPerDraw2], []);
        var instVs = new ShaderPreviewStage(CompileHlsl(instVsHlsl, "main", "vs_5_0"), [instPerDraw0, camCb, drawInfoCb], []);
        var instPs = new ShaderPreviewStage(CompileHlsl(instPsHlsl, "main", "ps_5_0"), [instPerDraw2, drawInfoCb], []);

        // Directly verify DXBC expansion upgrades MaxInstances from 2 -> 455 (VS) and 2 -> 585 (PS) with valid checksum.
        var expandedVs = D3D11ShaderPreviewRenderer.SceneRenderer.TryExpandInstancedStageBytecodeCore(instVs);
        var expandedPs = D3D11ShaderPreviewRenderer.SceneRenderer.TryExpandInstancedStageBytecodeCore(instPs);
        Assert.Equal(455, expandedVs.Buffers[0].InstancedArrays[0].MaxInstances);
        Assert.Equal(455 * 144, expandedVs.Buffers[0].Size);
        Assert.Equal(585, expandedPs.Buffers[0].InstancedArrays[0].MaxInstances);
        Assert.Equal(585 * 112, expandedPs.Buffers[0].Size);
        Span<byte> expectedDigest = stackalloc byte[16];
        UrpRenderPipelineProvider.ComputeDxbcChecksum(expandedVs.Bytecode, expectedDigest);
        Assert.True(expectedDigest.SequenceEqual(expandedVs.Bytecode.AsSpan(4, 16)));
        UrpRenderPipelineProvider.ComputeDxbcChecksum(expandedPs.Bytecode, expectedDigest);
        Assert.True(expectedDigest.SequenceEqual(expandedPs.Bytecode.AsSpan(4, 16)));

        // 2. Live D3D11 GPU rendering of 20 instances (> original MaxInstances=2!) with custom ambient SH lighting.
        var passDef = new SyntheticPassDef("UniversalForward", "UniversalForward",
            [([], nonInstVs), (["INSTANCING_ON"], instVs)],
            [([], nonInstPs), (["INSTANCING_ON"], instPs)])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Back, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
        };
        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [passDef]);
        var reader = new SyntheticShaderPreviewReader("Synthetic/DxbcExpandInstancedSh", [sub]);
        var env = new Scene3DEnvironmentInfo
        {
            AmbientMode = 1,
            AmbientSkyColor = new Vector3(0.25f, 0.55f, 0.85f),
            AmbientEquatorColor = new Vector3(0.55f, 0.45f, 0.30f),
            AmbientGroundColor = new Vector3(0.20f, 0.35f, 0.15f)
        };
        var prepOpts = (Scene3DShaderPrepareOptions.ForEnvironment(null, env) ?? new Scene3DShaderPrepareOptions()) with { ScenePipeline = RenderPipelineKind.Urp };
        var scene = ShaderPreviewService.PrepareFromReader(reader, sceneOptions: prepOpts, isPassCompatible: _ => true);
        Assert.NotNull(((ShaderPreviewDraw)scene.Operations[0]).InstancedPass);

        using var rawDevice = new D3D11PreviewDevice();
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(rawDevice);
        renderer.AddMaterial(1, scene);
        AddCompactBoxMesh(renderer, meshKey: 1);

        const int instanceCount = 20;
        var draws = new List<Scene3DShaderDraw>(instanceCount);
        for (int i = 0; i < instanceCount; i++)
        {
            float x = ((i % 5) - 2f) * 1.4f;
            float y = ((i / 5) - 1.5f) * 1.4f;
            float z = -5.5f - (i % 3) * 0.4f;
            var world = Matrix4x4.CreateScale(0.45f) * Matrix4x4.CreateRotationY(i * 0.25f) * Matrix4x4.CreateTranslation(x, y, z);
            draws.Add(new Scene3DShaderDraw(
                ItemIndex: i, MaterialKey: 1, MeshKey: 1, WorldUnity: world, ViewDepth: -z,
                IsFallbackPbr: false, CastShadows: 0, ReceiveShadows: 0,
                WorldCenterUnity: new Vector3(x, y, z), WorldBoundsExtentUnity: new Vector3(0.45f),
                RenderingLayerMask: (uint)(1 + (i & 3))));
        }

        const int width = 256, height = 256;
        var camera = CreateCamera(new Vector3(0f, 0.5f, 4.5f), pitchRad: -0.05f, yawRad: MathF.PI);
        var (view, proj, eye) = ConvertCamera(camera, (float)width / height);
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with { UseSharedPresent = false, RequireCpuReadback = true, EnableSkybox = false };
        var sun = new Scene3DLightInfo("Sun", LightType.Directional, Vector3.Normalize(new Vector3(0.4f, -0.8f, -0.3f)), new Vector3(1.2f, 1.0f, 0.8f), 1.0f, 0f, true);
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([sun], env), true, env, camera.Position);

        renderer.ForceDisableInstancing = true;
        var nonInstFrame = renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);
        int nonInstDraws = renderer.LastFrameDrawCallCount;

        renderer.ForceDisableInstancing = false;
        var instFrame = renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);
        int instDraws = renderer.LastFrameDrawCallCount;
        int instBatches = renderer.LastFrameInstancedDrawCallCount;
        int instInstances = renderer.LastFrameInstancedInstanceCount;

        int diff = CountDifferentPixels(nonInstFrame.RgbaPixels, instFrame.RgbaPixels, out int maxDelta);
        int litPixels = CountLitPixels(instFrame.RgbaPixels);

        _output.WriteLine($"DXBC Expand+SH ({instanceCount} inst): draws {nonInstDraws} -> {instDraws} (batches={instBatches}, inst={instInstances}), lit={litPixels}, diff={diff}, maxDelta={maxDelta}");
        Assert.True(litPixels > 1000, $"Expected visible shaded instances, got {litPixels} lit pixels.");
        Assert.Equal(1, instBatches);
        Assert.Equal(instanceCount, instInstances);
        Assert.True(instDraws <= nonInstDraws / 10, $"Expected >= 10x draw reduction, got {nonInstDraws} -> {instDraws}.");
        Assert.Equal(0, diff);
    }

    [Fact]
    public void SynthesizedInstancing_DynamicIndexedNonPromotedLightIndices_ValidatesAcrossBackendsAndMatchesNonInstanced()
    {
        const string vsHlsl = """
            cbuffer UnityPerFrame : register(b1) {
                float4x4 unity_MatrixVP;
            };
            cbuffer UnityPerDraw : register(b2) {
                float4x4 unity_ObjectToWorld : packoffset(c0);
                float4x4 unity_WorldToObject : packoffset(c4);
                float4 unity_WorldTransformParams : packoffset(c9);
                float4 unity_LightData : packoffset(c11);
                float4 unity_LightIndices[2] : packoffset(c12);
            };
            struct VsIn { float4 pos : POSITION; float3 normal : NORMAL; };
            struct VsOut { float4 svPos : SV_POSITION; float3 worldNormal : TEXCOORD0; float flipSign : TEXCOORD1; float idxSel : TEXCOORD2; };
            VsOut main(VsIn v) {
                VsOut o;
                float4 wp = mul(unity_ObjectToWorld, float4(v.pos.xyz, 1.0));
                o.svPos = mul(unity_MatrixVP, wp);
                o.worldNormal = normalize(mul((float3x3)unity_ObjectToWorld, v.normal));
                o.flipSign = unity_WorldTransformParams.w;
                o.idxSel = abs(v.normal.x);
                return o;
            }
            """;

        const string psHlsl = """
            cbuffer UnityPerDraw : register(b2) {
                float4x4 unity_ObjectToWorld : packoffset(c0);
                float4x4 unity_WorldToObject : packoffset(c4);
                float4 unity_WorldTransformParams : packoffset(c9);
                float4 unity_LightData : packoffset(c11);
                float4 unity_LightIndices[2] : packoffset(c12);
            };
            struct PsIn { float4 svPos : SV_POSITION; float3 worldNormal : TEXCOORD0; float flipSign : TEXCOORD1; float idxSel : TEXCOORD2; };
            float4 main(PsIn i) : SV_Target {
                uint li = min((uint)(i.idxSel * 1.9), 1u);
                float4 idxVec = unity_LightIndices[li];
                float signTint = (unity_WorldTransformParams.w < 0.0) ? 0.35 : 0.85;
                float ndl = saturate(dot(normalize(i.worldNormal), normalize(float3(0.4, 0.8, 0.3))));
                float3 col = float3(signTint * (0.25 + 0.75 * ndl), 0.25 + 0.25 * saturate(idxVec.x + 0.5), 0.25 + 0.25 * saturate(unity_LightData.y));
                return float4(col, 1.0);
            }
            """;

        var frameCb = new ShaderPreviewBuffer("UnityPerFrame", Slot: 1, Size: 64,
            [new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0)]);
        var perDrawParams = new ShaderPreviewParameter[]
        {
            new("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
            new("unity_WorldToObject", 0, 4, 4, true, 1, 64),
            new("unity_WorldTransformParams", 0, 1, 4, false, 1, 144),
            new("unity_LightData", 0, 1, 4, false, 1, 176),
            new("unity_LightIndices", 0, 1, 4, false, 2, 192)
        };
        var perDrawCb = new ShaderPreviewBuffer("UnityPerDraw", Slot: 2, Size: 224, perDrawParams);

        var vsStage = new ShaderPreviewStage(CompileHlsl(vsHlsl, "main", "vs_5_0"), [frameCb, perDrawCb], []);
        var psStage = new ShaderPreviewStage(CompileHlsl(psHlsl, "main", "ps_5_0"), [perDrawCb], []);
        var passDef = new SyntheticPassDef("UniversalForward", "UniversalForward", [([], vsStage)], [([], psStage)])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Back, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
        };
        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [passDef]);
        var reader = new SyntheticShaderPreviewReader("Synthetic/UrpDynLightIndices", [sub]);
        var env = new Scene3DEnvironmentInfo
        {
            AmbientMode = 1,
            AmbientSkyColor = new Vector3(0.3f, 0.35f, 0.4f),
            AmbientEquatorColor = new Vector3(0.2f, 0.2f, 0.2f),
            AmbientGroundColor = new Vector3(0.1f, 0.1f, 0.1f)
        };
        var prepOpts = (Scene3DShaderPrepareOptions.ForEnvironment(null, env) ?? new Scene3DShaderPrepareOptions()) with { ScenePipeline = RenderPipelineKind.Urp };
        var scene = ShaderPreviewService.PrepareFromReader(reader, sceneOptions: prepOpts, isPassCompatible: _ => true);
        var basePass = ((ShaderPreviewDraw)scene.Operations[0]).Pass;

        Assert.True(D3D11ShaderPreviewRenderer.SceneRenderer.TrySynthesizeInstancedPass(
            basePass, isSrp: true, isForwardBase: false, isForwardAdd: false, allowSoft: true, out var synthPass));

        var synthVsCb = synthPass.Vertex.Buffers.Single(static b => b.Name == "AssetStudio_InstancedPerDraw");
        Assert.Contains(synthVsCb.InstancedArrays[0].Members, static m => m.Name == "unity_WorldTransformParamsArray");
        var synthPsOrigCb = synthPass.Fragment.Buffers.Single(static b => b.Slot == 2);
        Assert.Contains(synthPsOrigCb.Parameters, static p => p.Name == "unity_LightIndices");
        Assert.DoesNotContain(synthPsOrigCb.Parameters, static p => p.Name == "unity_WorldTransformParams");

        var glslProfile = new GlslTargetProfile(430, true, true, true, true, true, true);
        var glsl = DxbcToGlslTranslator.TranslateGraphics(
            new DxbcGraphicsTranslationRequest(synthPass.Vertex.Bytecode, synthPass.Fragment.Bytecode, glslProfile));
        Assert.NotNull(glsl.Vertex);
        Assert.NotNull(glsl.Fragment);

        byte[] vsSpv = VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(synthPass.Vertex.Bytecode), VulkanShaderTargetProfile.DefaultVulkan11);
        byte[] psSpv = VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(synthPass.Fragment.Bytecode), VulkanShaderTargetProfile.DefaultVulkan11);
        Assert.True(SpirVExternalValidator.TryValidateWithSpirVVal(vsSpv, "vulkan1.1", out string? vsDiag, out bool vsToolAvail) && vsToolAvail, $"VS spirv-val failed: {vsDiag}");
        Assert.True(SpirVExternalValidator.TryValidateWithSpirVVal(psSpv, "vulkan1.1", out string? psDiag, out bool psToolAvail) && psToolAvail, $"PS spirv-val failed: {psDiag}");

        var scalarLightIndicesCb = new ShaderPreviewBuffer("UnityPerDraw", Slot: 2, Size: 224,
        [
            new("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
            new("unity_WorldToObject", 0, 4, 4, true, 1, 64),
            new("unity_WorldTransformParams", 0, 1, 4, false, 1, 144),
            new("unity_LightData", 0, 1, 4, false, 1, 176),
            new("unity_LightIndices", 0, 1, 4, false, 1, 192)
        ]);
        var rejectedScalarPass = basePass with { Fragment = basePass.Fragment with { Buffers = [scalarLightIndicesCb] } };
        Assert.False(D3D11ShaderPreviewRenderer.SceneRenderer.TrySynthesizeInstancedPass(
            rejectedScalarPass, isSrp: true, isForwardBase: false, isForwardAdd: false, allowSoft: true, out _));

        var overlappingPromotedCb = new ShaderPreviewBuffer("UnityPerDraw", Slot: 2, Size: 224,
        [
            new("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
            new("unity_WorldToObject", 0, 4, 4, true, 1, 64),
            new("unity_WorldTransformParams", 0, 1, 4, false, 1, 192)
        ]);
        var rejectedOverlapPass = basePass with { Fragment = basePass.Fragment with { Buffers = [overlappingPromotedCb] } };
        Assert.False(D3D11ShaderPreviewRenderer.SceneRenderer.TrySynthesizeInstancedPass(
            rejectedOverlapPass, isSrp: true, isForwardBase: false, isForwardAdd: false, allowSoft: true, out _));

        using var device = new D3D11PreviewDevice();
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
        renderer.AddMaterial(1, scene);
        AddCompactBoxMesh(renderer, meshKey: 1);

        const int drawCount = 12;
        var draws = new List<Scene3DShaderDraw>(drawCount);
        for (int i = 0; i < drawCount; i++)
        {
            float x = ((i % 4) - 1.5f) * 1.4f;
            float y = ((i / 4) - 1f) * 1.4f;
            float z = -5.5f;
            float sx = (i & 1) == 0 ? 0.45f : -0.45f;
            var world = Matrix4x4.CreateScale(sx, 0.45f, 0.45f) * Matrix4x4.CreateTranslation(x, y, z);
            draws.Add(new Scene3DShaderDraw(
                ItemIndex: i, MaterialKey: 1, MeshKey: 1, WorldUnity: world, ViewDepth: -z,
                IsFallbackPbr: false, CastShadows: 0, ReceiveShadows: 0,
                WorldCenterUnity: new Vector3(x, y, z), WorldBoundsExtentUnity: new Vector3(0.45f)));
        }

        const int width = 256, height = 256;
        var camera = CreateCamera(new Vector3(0f, 0f, 4f), pitchRad: 0f, yawRad: MathF.PI);
        var (view, proj, eye) = ConvertCamera(camera, (float)width / height);
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with { UseSharedPresent = false, RequireCpuReadback = true, EnableSkybox = false };
        var sun = new Scene3DLightInfo("Sun", LightType.Directional, Vector3.Normalize(new Vector3(0.3f, -0.7f, -0.5f)), new Vector3(1f, 1f, 1f), 1.0f, 0f, true,
            DirectionRH: Vector3.Normalize(new Vector3(0.3f, -0.7f, -0.5f)), IsSun: true);
        var pt = new Scene3DLightInfo("Pt", LightType.Point, new Vector3(0f, 1f, -4f), new Vector3(1f, 0.8f, 0.6f), 2.0f, 20f, true);
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([sun, pt], env), true, env, camera.Position);

        renderer.ForceDisableInstancing = true;
        var nonInstFrame = renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);

        renderer.ForceDisableInstancing = false;
        var instFrame = renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);

        int diff = CountDifferentPixels(nonInstFrame.RgbaPixels, instFrame.RgbaPixels, out int maxDelta);
        Assert.True(CountLitPixels(instFrame.RgbaPixels) > 1000);
        Assert.True(renderer.LastFrameInstancedDrawCallCount >= 1);
        Assert.True(renderer.LastFrameInstancedInstanceCount >= drawCount);
        Assert.Equal(0, diff);
        Assert.Equal(0, maxDelta);
    }

    [Fact]
    public void SynthesizedInstancing_PromotesLightProbeShAndOcclusion_BatchesDifferingProbesWithZeroPixelDiff()
    {
        const string vsHlsl = """
            cbuffer UnityPerFrame : register(b1) {
                float4x4 unity_MatrixVP;
            };
            cbuffer UnityPerDraw : register(b2) {
                float4x4 unity_ObjectToWorld : packoffset(c0);
                float4x4 unity_WorldToObject : packoffset(c4);
                float4 unity_WorldTransformParams : packoffset(c9);
                float4 unity_SHAr : packoffset(c14);
                float4 unity_SHAg : packoffset(c15);
                float4 unity_SHAb : packoffset(c16);
                float4 unity_SHBr : packoffset(c17);
                float4 unity_SHBg : packoffset(c18);
                float4 unity_SHBb : packoffset(c19);
                float4 unity_SHC : packoffset(c20);
                float4 unity_ProbesOcclusion : packoffset(c21);
                float4 unity_OcclusionMaskSelector : packoffset(c22);
            };
            struct VsIn { float4 pos : POSITION; float3 normal : NORMAL; };
            struct VsOut { float4 svPos : SV_POSITION; float3 shColor : TEXCOORD0; };
            VsOut main(VsIn v) {
                VsOut o;
                float4 wp = mul(unity_ObjectToWorld, float4(v.pos.xyz, 1.0));
                o.svPos = mul(unity_MatrixVP, wp);
                float3 wn = normalize(mul((float3x3)unity_ObjectToWorld, v.normal));
                float4 n = float4(wn, 1.0);
                float3 x1;
                x1.r = dot(unity_SHAr, n);
                x1.g = dot(unity_SHAg, n);
                x1.b = dot(unity_SHAb, n);
                float4 vB = n.xyzz * n.yzzx;
                float3 x2;
                x2.r = dot(unity_SHBr, vB);
                x2.g = dot(unity_SHBg, vB);
                x2.b = dot(unity_SHBb, vB);
                float vC = n.x * n.x - n.y * n.y;
                o.shColor = saturate(x1 + x2 + unity_SHC.rgb * vC + 0.05);
                return o;
            }
            """;

        const string psHlsl = """
            cbuffer UnityPerDraw : register(b2) {
                float4x4 unity_ObjectToWorld : packoffset(c0);
                float4x4 unity_WorldToObject : packoffset(c4);
                float4 unity_WorldTransformParams : packoffset(c9);
                float4 unity_SHAr : packoffset(c14);
                float4 unity_SHAg : packoffset(c15);
                float4 unity_SHAb : packoffset(c16);
                float4 unity_SHBr : packoffset(c17);
                float4 unity_SHBg : packoffset(c18);
                float4 unity_SHBb : packoffset(c19);
                float4 unity_SHC : packoffset(c20);
                float4 unity_ProbesOcclusion : packoffset(c21);
                float4 unity_OcclusionMaskSelector : packoffset(c22);
            };
            struct PsIn { float4 svPos : SV_POSITION; float3 shColor : TEXCOORD0; };
            float4 main(PsIn i) : SV_Target {
                float occ = saturate(dot(unity_ProbesOcclusion, unity_OcclusionMaskSelector));
                return float4(saturate(i.shColor * (0.25 + 0.75 * occ)), 1.0);
            }
            """;

        var frameCb = new ShaderPreviewBuffer("UnityPerFrame", Slot: 1, Size: 64,
            [new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0)]);
        var perDrawParams = new ShaderPreviewParameter[]
        {
            new("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
            new("unity_WorldToObject", 0, 4, 4, true, 1, 64),
            new("unity_WorldTransformParams", 0, 1, 4, false, 1, 144),
            new("unity_SHAr", 0, 1, 4, false, 1, 224),
            new("unity_SHAg", 0, 1, 4, false, 1, 240),
            new("unity_SHAb", 0, 1, 4, false, 1, 256),
            new("unity_SHBr", 0, 1, 4, false, 1, 272),
            new("unity_SHBg", 0, 1, 4, false, 1, 288),
            new("unity_SHBb", 0, 1, 4, false, 1, 304),
            new("unity_SHC", 0, 1, 4, false, 1, 320),
            new("unity_ProbesOcclusion", 0, 1, 4, false, 1, 336),
            new("unity_OcclusionMaskSelector", 0, 1, 4, false, 1, 352)
        };
        var perDrawCb = new ShaderPreviewBuffer("UnityPerDraw", Slot: 2, Size: 368, perDrawParams);

        var vsStage = new ShaderPreviewStage(CompileHlsl(vsHlsl, "main", "vs_5_0"), [frameCb, perDrawCb], []);
        var psStage = new ShaderPreviewStage(CompileHlsl(psHlsl, "main", "ps_5_0"), [perDrawCb], []);
        var passDef = new SyntheticPassDef("UniversalForward", "UniversalForward", [([], vsStage)], [([], psStage)])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Back, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
        };
        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [passDef]);
        var reader = new SyntheticShaderPreviewReader("Synthetic/UrpSynthesizedProbes", [sub]);
        var env = new Scene3DEnvironmentInfo
        {
            AmbientMode = 1,
            AmbientSkyColor = new Vector3(0.1f, 0.1f, 0.1f),
            AmbientEquatorColor = new Vector3(0.1f, 0.1f, 0.1f),
            AmbientGroundColor = new Vector3(0.1f, 0.1f, 0.1f)
        };
        var prepOpts = (Scene3DShaderPrepareOptions.ForEnvironment(null, env) ?? new Scene3DShaderPrepareOptions()) with { ScenePipeline = RenderPipelineKind.Urp };
        var scene = ShaderPreviewService.PrepareFromReader(reader, sceneOptions: prepOpts, isPassCompatible: _ => true);
        var basePass = ((ShaderPreviewDraw)scene.Operations[0]).Pass;

        Assert.True(D3D11ShaderPreviewRenderer.SceneRenderer.TrySynthesizeInstancedPass(
            basePass, isSrp: true, isForwardBase: false, isForwardAdd: false, allowSoft: true, out var synthPass));

        var vsInstCb = synthPass.Vertex.Buffers.Single(static b => b.Name == "AssetStudio_InstancedPerDraw");
        Assert.Contains(vsInstCb.InstancedArrays[0].Members, static m => m.Name == "unity_SHArArray");
        Assert.Contains(vsInstCb.InstancedArrays[0].Members, static m => m.Name == "unity_SHCArray");
        var psInstCb = synthPass.Fragment.Buffers.Single(static b => b.Name == "AssetStudio_InstancedPerDraw");
        Assert.Contains(psInstCb.InstancedArrays[0].Members, static m => m.Name == "unity_ProbesOcclusionArray");

        var glslProfile = new GlslTargetProfile(430, true, true, true, true, true, true);
        var glsl = DxbcToGlslTranslator.TranslateGraphics(
            new DxbcGraphicsTranslationRequest(synthPass.Vertex.Bytecode, synthPass.Fragment.Bytecode, glslProfile));
        Assert.NotNull(glsl.Vertex);
        Assert.NotNull(glsl.Fragment);

        byte[] vsSpv = VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(synthPass.Vertex.Bytecode), VulkanShaderTargetProfile.DefaultVulkan11);
        byte[] psSpv = VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(synthPass.Fragment.Bytecode), VulkanShaderTargetProfile.DefaultVulkan11);
        Assert.True(SpirVExternalValidator.TryValidateWithSpirVVal(vsSpv, "vulkan1.1", out string? vsDiag, out bool vsToolAvail) && vsToolAvail, $"VS spirv-val failed: {vsDiag}");
        Assert.True(SpirVExternalValidator.TryValidateWithSpirVVal(psSpv, "vulkan1.1", out string? psDiag, out bool psToolAvail) && psToolAvail, $"PS spirv-val failed: {psDiag}");

        var probePositions = new Vector3[8];
        var probeCoeffs = new float[8 * 27];
        var probeOcc = new Vector4[8];
        var drawPositions = new Vector3[8];
        for (int i = 0; i < 8; i++)
        {
            float x = ((i % 4) - 1.5f) * 1.6f;
            float y = ((i / 4) - 0.5f) * 1.8f;
            var pos = new Vector3(x, y, -5.5f);
            probePositions[i] = pos;
            drawPositions[i] = pos;
            float r = (i & 1) != 0 ? 0.9f : 0.15f;
            float g = (i & 2) != 0 ? 0.85f : 0.15f;
            float b = (i & 4) != 0 ? 0.9f : 0.2f;
            probeCoeffs[i * 27 + 0] = r;
            probeCoeffs[i * 27 + 9] = g;
            probeCoeffs[i * 27 + 18] = b;
            probeOcc[i] = new Vector4(0.2f + 0.1f * i, 1f, 1f, 1f);
        }

        var probeField = LightProbeField.FromFlatCoefficients(probePositions, probeCoeffs, probeOcc);
        Assert.NotEqual(probeField.Evaluate(drawPositions[0]).Sh, probeField.Evaluate(drawPositions[1]).Sh);

        using var device = new D3D11PreviewDevice();
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
        renderer.AddMaterial(1, scene);
        renderer.SetLightProbeField(probeField);
        AddCompactBoxMesh(renderer, meshKey: 1);

        var draws = new List<Scene3DShaderDraw>(8);
        for (int i = 0; i < 8; i++)
        {
            var p = drawPositions[i];
            var world = Matrix4x4.CreateScale(0.55f) * Matrix4x4.CreateTranslation(p);
            draws.Add(new Scene3DShaderDraw(
                ItemIndex: i, MaterialKey: 1, MeshKey: 1, WorldUnity: world, ViewDepth: -p.Z,
                IsFallbackPbr: false, CastShadows: 0, ReceiveShadows: 0,
                LightmapIndex: -1,
                WorldCenterUnity: p, WorldBoundsExtentUnity: new Vector3(0.55f),
                LightProbeUsage: 1));
        }

        const int width = 256, height = 256;
        var camera = CreateCamera(new Vector3(0f, 0f, 4f), pitchRad: 0f, yawRad: MathF.PI);
        var (view, proj, eye) = ConvertCamera(camera, (float)width / height);
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with { UseSharedPresent = false, RequireCpuReadback = true, EnableSkybox = false };
        var sun = new Scene3DLightInfo("Sun", LightType.Directional, Vector3.Normalize(new Vector3(0.3f, -0.7f, -0.5f)), new Vector3(1f, 1f, 1f), 1.0f, 0f, true,
            DirectionRH: Vector3.Normalize(new Vector3(0.3f, -0.7f, -0.5f)), IsSun: true, OcclusionMaskChannel: 0);
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([sun], env), true, env, camera.Position);

        renderer.ForceDisableInstancing = true;
        var nonInstFrame = renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);

        renderer.ForceDisableInstancing = false;
        var instFrame = renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);

        int diff = CountDifferentPixels(nonInstFrame.RgbaPixels, instFrame.RgbaPixels, out int maxDelta);
        Assert.True(CountLitPixels(instFrame.RgbaPixels) > 1000);
        Assert.Equal(1, renderer.LastFrameInstancedDrawCallCount);
        Assert.Equal(8, renderer.LastFrameInstancedInstanceCount);
        Assert.Equal(0, diff);
        Assert.Equal(0, maxDelta);
    }

    [Fact]
    public void OpaqueSortKey128_DoesNotSaturateLargeLightmapAndMeshSlots_AndSortsStably()
    {
        int[] lightmaps = [-1, 0, 31, 249, 250, 251, 50_000];
        int[] meshSlots = [0, 1, 4095, 15_000, 15_001, 100_000];

        foreach (int lm in lightmaps)
        {
            foreach (int ms in meshSlots)
            {
                D3D11ShaderPreviewRenderer.SceneRenderer.PackOpaqueSortKey128(
                    isFallback: false,
                    frontCcw: false,
                    twoSided: false,
                    rawPipelineId: 7,
                    rawMaterialSlot: 123,
                    useLightmap: true,
                    lightmapIndex: lm,
                    useProbe: true,
                    reflectionProbeIndex: 500,
                    meshSlotPlusOne: ms + 1,
                    viewDepth: 12.5f,
                    out _,
                    out _,
                    out bool sat);
                Assert.False(sat);
            }
        }

        D3D11ShaderPreviewRenderer.SceneRenderer.PackOpaqueSortKey128(
            false, false, false, 7, 123, true, 249, true, 0, 15_000, 10f, out ulong hA, out ulong lA, out bool sA);
        D3D11ShaderPreviewRenderer.SceneRenderer.PackOpaqueSortKey128(
            false, false, false, 7, 123, true, 250, true, 0, 15_000, 10f, out ulong hB, out ulong lB, out bool sB);
        D3D11ShaderPreviewRenderer.SceneRenderer.PackOpaqueSortKey128(
            false, false, false, 7, 123, true, 250, true, 0, 15_001, 10f, out ulong hC, out ulong lC, out bool sC);
        Assert.False(sA || sB || sC);
        Assert.True(hA == hB && lA < lB);
        Assert.True(hB == hC && lB < lC);

        D3D11ShaderPreviewRenderer.SceneRenderer.PackOpaqueSortKey128(
            false, false, false, 0, 0, true, 0x3FFFF, false, -1, 1, 1f, out _, out _, out bool satOverflow);
        Assert.True(satOverflow);

        int[] sizes = [16, 32, 33, 513];
        var rng = new Random(2026);
        foreach (int n in sizes)
        {
            var entries = new D3D11ShaderPreviewRenderer.SceneRenderer.OpaqueDrawSortEntry[n];
            var scratch = new D3D11ShaderPreviewRenderer.SceneRenderer.OpaqueDrawSortEntry[n];
            var expected = new D3D11ShaderPreviewRenderer.SceneRenderer.OpaqueDrawSortEntry[n];
            var draws = new Scene3DShaderDraw[n];
            for (int i = 0; i < n; i++)
            {
                D3D11ShaderPreviewRenderer.SceneRenderer.PackOpaqueSortKey128(
                    isFallback: (i & 7) == 0,
                    frontCcw: false,
                    twoSided: false,
                    rawPipelineId: rng.Next(0, 4),
                    rawMaterialSlot: rng.Next(0, 8),
                    useLightmap: true,
                    lightmapIndex: rng.Next(245, 255),
                    useProbe: true,
                    reflectionProbeIndex: rng.Next(0, 4),
                    meshSlotPlusOne: 15_000 + rng.Next(0, 6),
                    viewDepth: (float)(rng.NextDouble() * 50.0),
                    out ulong kh,
                    out ulong kl,
                    out bool s);
                Assert.False(s);
                entries[i] = new D3D11ShaderPreviewRenderer.SceneRenderer.OpaqueDrawSortEntry(kh, kl, i);
                expected[i] = entries[i];
                draws[i] = new Scene3DShaderDraw(i, i + 1, i + 2, Matrix4x4.CreateTranslation(i, 0, 0), i);
            }

            Array.Sort(expected, static (a, b) =>
            {
                int cmp = a.High.CompareTo(b.High);
                if (cmp != 0) return cmp;
                cmp = a.Low.CompareTo(b.Low);
                return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
            });

            var original = draws.ToArray();
            D3D11ShaderPreviewRenderer.SceneRenderer.RadixSortOpaqueDrawKeys(entries, scratch);
            Assert.Equal(expected, entries);
            D3D11ShaderPreviewRenderer.SceneRenderer.ApplyOpaqueDrawOrder(draws, entries);
            for (int i = 0; i < n; i++)
            {
                Assert.Equal(original[expected[i].Index], draws[i]);
            }
        }
    }

    private static bool IsD3D11Available()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var dev = new D3D11PreviewDevice();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static FreeFlyCameraState CreateCamera(Vector3 pos, float pitchRad, float yawRad) => new()
    {
        Position = pos,
        PitchRadians = pitchRad,
        YawRadians = yawRad,
        NearPlane = 0.2f,
        FarPlane = 200f
    };

    private static (Matrix4x4 View, Matrix4x4 Projection, Vector3 Eye) ConvertCamera(FreeFlyCameraState cam, float aspect) =>
        D3D11ShaderPreviewRenderer.ConvertSceneCamera(cam.ComputeViewMatrix(), cam.ComputeProjectionMatrix(aspect), cam.Position);

    [Fact]
    public void ShadowCascades_PreserveAuthoredSplitsAndRejectDegenerateIntervals()
    {
        const float near = 0.0002f;
        const float far = 100000f;
        var splits = new float[5];
        var ratios = new Vector3(0.001f, 0.0011f, 0.999f);
        Assert.Equal(4, ShadowCascadeMath.ComputeCascadeSplits(near, far, 4, 0f, ratios, splits));
        Assert.Equal(near, splits[0]);
        Assert.Equal(far, splits[4]);
        for (int i = 1; i < 4; i++)
        {
            Assert.Equal((float)(near + ((double)far - near) * ratios[i - 1]), splits[i]);
        }

        const float closeFar = 0.0007f;
        ShadowCascadeMath.ComputeCascadeSplits(near, closeFar, 2, 0.999f, default, splits);
        Assert.Equal((float)(near + ((double)closeFar - near) * 0.999f), splits[1]);
        Assert.Equal(closeFar, splits[2]);
        var fields = new System.Collections.Hashtable
        {
            ["m_ShadowCascadeCount"] = 3,
            ["m_Cascade3Split"] = new System.Collections.Hashtable { ["x"] = ratios.X, ["y"] = ratios.Z },
            ["m_Cascade4Split"] = new System.Collections.Hashtable { ["x"] = 0.1f, ["y"] = 0.2f, ["z"] = 0.3f }
        };
        Assert.True(LegacySrpStrippedDecoders.TryDecodeLegacyUrpPipelineAsset(fields, out var pipeline));
        ShadowCascadeMath.ComputeCascadeSplits(near, far, pipeline.CascadeCount, pipeline.Cascade2Split, pipeline.Cascade4Split, splits);
        Assert.Equal((float)(near + ((double)far - near) * ratios.X), splits[1]);
        Assert.Equal((float)(near + ((double)far - near) * ratios.Z), splits[2]);
        Assert.Equal(far, splits[3]);
        Assert.Throws<ArgumentOutOfRangeException>(() => ShadowCascadeMath.ComputeCascadeSplits(near, near, 1, 0f, default, splits));
        Assert.Throws<ArgumentOutOfRangeException>(() => ShadowCascadeMath.ComputeCascadeSplits(near, far, 2, float.NaN, default, splits));
        Assert.Throws<ArgumentOutOfRangeException>(() => ShadowCascadeMath.ComputeCascadeSplits(near, far, 3, 0f, new Vector3(0.8f, 0.2f, 0f), splits));
        Assert.Throws<ArgumentOutOfRangeException>(() => ShadowCascadeMath.ComputeCascadeSplits(near, far, 4, 0f, new Vector3(0.1f, 0.2f, 1f), splits));
    }

    [Fact]
    public void ShadowAtlas_ReservesCompleteLightsAtRequestedResolutionOrPreservesPriorReservations()
    {
        const int dimension = 16384;
        int size = 0;
        int count = 0;
        Assert.True(D3D11ShaderPreviewRenderer.SceneRenderer.TryReserveShadowTiles(dimension, 4096, 6, ref size, ref count));
        Assert.True(D3D11ShaderPreviewRenderer.SceneRenderer.TryReserveShadowTiles(dimension, 4096, 6, ref size, ref count));
        Assert.False(D3D11ShaderPreviewRenderer.SceneRenderer.TryReserveShadowTiles(dimension, 4096, 6, ref size, ref count));
        Assert.Equal(12, count);
        Assert.Equal(4096, size);
        Assert.False(D3D11ShaderPreviewRenderer.SceneRenderer.TryReserveShadowTiles(dimension, int.MaxValue, 1, ref size, ref count));
        Assert.True(D3D11ShaderPreviewRenderer.SceneRenderer.TryReserveShadowTiles(dimension, 4096, 1, ref size, ref count));
        Assert.Equal(13, count);
        Assert.Equal(4096, size);
    }

    [Fact]
    public void HdrpShadowAtlas_PointFacesAndSpotOwnDistinctTiles_AcrossCacheHitsAndSceneReset()
    {
        var env = CreateHdrpEnvironment(decals: false, ssao: false);
        var prep = Scene3DShaderPrepareOptions.ForEnvironment(null, env);
        var camera = CreateCamera(new Vector3(0f, 4f, 8.5f), pitchRad: -0.42f, yawRad: MathF.PI);
        var (view, proj, eye) = ConvertCamera(camera, 1f);
        var lightSettings = new Scene3DHdrpLight(0f, 100f, true, true, true, 0,
            CastsShadows: true, ShadowDimmer: 1f, ShadowResolution: 256);
        var sun = new Scene3DLightInfo("Sun", LightType.Directional, -Vector3.UnitY, Vector3.One, 3f, 0f, true)
        {
            Hdrp = lightSettings
        };
        var point = new Scene3DLightInfo("Point", LightType.Point, new Vector3(2f, 3f, 0f), Vector3.One, 12f, 15f, true)
        {
            Hdrp = lightSettings
        };
        var spot = new Scene3DLightInfo("Spot", LightType.Spot, new Vector3(0f, 4f, 0f), Vector3.One, 12f, 15f, true)
        {
            SpotAngle = 60f,
            DirectionRH = -Vector3.UnitY,
            Hdrp = lightSettings
        };
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([sun, point, spot], env), true, env, camera.Position);
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = true, EnableSkybox = false };
        Scene3DShaderDraw[] draws = [new(0, 1, 1, Matrix4x4.Identity, 8f, StaticShadowCaster: true)];
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var tileField = renderer.GetType().GetField("_hdrpPunctualAssignedTile", flags)!;
        var gridField = renderer.GetType().GetField("_hdrpPunctualGridDim", flags)!;

        void AddScene()
        {
            renderer.AddMaterial(1, PrepareHdrpGBufferMaterial(prep, alphaClip: false, gbufZWrite: true, withShadowCaster: true));
            AddCompactBoxMesh(renderer, meshKey: 1);
        }

        int[] RenderAndCheckTiles()
        {
            renderer.Render(draws, view, proj, eye, 128, 128, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);
            const int faceCount = 6 + 1;
            int grid = (int)gridField.GetValue(renderer)!;
            var tiles = ((int[])tileField.GetValue(renderer)!).AsSpan(0, faceCount).ToArray();
            Assert.All(tiles, tile => Assert.InRange(tile, 0, grid * grid - 1));
            Assert.Equal(faceCount, tiles.Distinct().Count());
            return tiles;
        }

        AddScene();
        var first = RenderAndCheckTiles();
        Assert.Equal(first, RenderAndCheckTiles());
        Assert.Equal(0, renderer.LastFrameHdrpShadowDrawCount);
        renderer.ResetScene();
        AddScene();
        Assert.Equal(first, RenderAndCheckTiles());
    }

    private static Scene3DEnvironmentInfo CreateHdrpEnvironment(bool decals, bool ssao) => new()
    {
        ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
        HdrpSettings = new Scene3DHdrpFrameSettings(
            LightLayers: false,
            Decals: decals,
            DecalBufferCount: decals ? 4 : 0,
            DecalLayers: decals,
            DecalDrawDistance: 100f),
        HdrpVolumes = new Scene3DHdrpVolumeStack(
            DefaultProfile: null,
            Volumes:
            [
                new Scene3DHdrpVolume(
                    IsGlobal: true,
                    Priority: 0f,
                    Weight: 1f,
                    BlendDistance: 0f,
                    Layer: 0,
                    VisualEnvironment: new(Scene3DHdrpSkyType.None),
                    Exposure: new(Mode: Scene3DHdrpExposureMode.Fixed, FixedExposure: 0f),
                    Tonemapping: new(Scene3DHdrpTonemappingMode.None),
                    ShadowSettings: new(
                        MaxShadowDistance: 60f,
                        CascadeShadowSplitCount: 4,
                        CascadeShadowSplit0: 0.08f,
                        CascadeShadowSplit1: 0.20f,
                        CascadeShadowSplit2: 0.45f),
                    AmbientOcclusion: ssao ? new Scene3DHdrpAoOverride(Intensity: 1.0f, DirectLightingStrength: 0.5f, Radius: 1.5f) : null)
            ])
    };

    private static void AddUnitQuadMesh(D3D11ShaderPreviewRenderer.SceneRenderer renderer, int meshKey)
    {
        var verts = new ShaderPreviewRenderer.Vertex[]
        {
            new(new(-1f, -1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), Vector4.One, new(0f, 0f, 0f, 0f), BlendWeights: Vector4.UnitX),
            new(new( 1f, -1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), Vector4.One, new(1f, 0f, 0f, 0f), BlendWeights: Vector4.UnitX),
            new(new( 1f,  1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), Vector4.One, new(1f, 1f, 0f, 0f), BlendWeights: Vector4.UnitX),
            new(new(-1f,  1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), Vector4.One, new(0f, 1f, 0f, 0f), BlendWeights: Vector4.UnitX)
        };
        uint[] indices = [0, 1, 2, 0, 2, 3];
        renderer.AddMesh(meshKey, verts, indices);
    }

    private static void AddHorizontalPlaneMesh(D3D11ShaderPreviewRenderer.SceneRenderer renderer, int meshKey)
    {
        var verts = new ShaderPreviewRenderer.Vertex[]
        {
            new(new(-1f, 0f, -1f, 1f), new(0f, 1f, 0f, 0f), new(1f, 0f, 0f, 1f), Vector4.One, new(0f, 0f, 0f, 0f), BlendWeights: Vector4.UnitX),
            new(new( 1f, 0f, -1f, 1f), new(0f, 1f, 0f, 0f), new(1f, 0f, 0f, 1f), Vector4.One, new(1f, 0f, 0f, 0f), BlendWeights: Vector4.UnitX),
            new(new( 1f, 0f,  1f, 1f), new(0f, 1f, 0f, 0f), new(1f, 0f, 0f, 1f), Vector4.One, new(1f, 1f, 0f, 0f), BlendWeights: Vector4.UnitX),
            new(new(-1f, 0f,  1f, 1f), new(0f, 1f, 0f, 0f), new(1f, 0f, 0f, 1f), Vector4.One, new(0f, 1f, 0f, 0f), BlendWeights: Vector4.UnitX)
        };
        uint[] indices = [0, 2, 1, 0, 3, 2];
        renderer.AddMesh(meshKey, verts, indices);
    }

    private static void AddCompactBoxMesh(D3D11ShaderPreviewRenderer.SceneRenderer renderer, int meshKey)
    {
        BuildUnitBox(out var verts, out var indices, extended: false);
        renderer.AddMesh(meshKey, verts, indices);
    }

    private static void AddExtendedBoxMesh(D3D11ShaderPreviewRenderer.SceneRenderer renderer, int meshKey)
    {
        BuildUnitBox(out var verts, out var indices, extended: true);
        renderer.AddMesh(meshKey, verts, indices);
    }

    private static void BuildUnitBox(out ShaderPreviewRenderer.Vertex[] vertices, out uint[] indices, bool extended)
    {
        const float h = 0.5f;
        var vList = new List<ShaderPreviewRenderer.Vertex>(24);
        var iList = new List<uint>(36);

        void AddFace(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, Vector3 n, Vector4 color)
        {
            uint b = (uint)vList.Count;
            Vector4 uv0Base = extended ? new(0f, 0f, 0.35f, 0f) : new(0f, 0f, 0f, 0f);
            Vector4 uv2 = extended ? new(0.25f, 0.65f, 0f, 0f) : Vector4.Zero;
            vList.Add(new(new(p0, 1f), new(n, 0f), new(1f, 0f, 0f, 1f), color, uv0Base + new Vector4(0f, 0f, 0f, 0f), Uv1: new(0f, 0f, 0f, 0f), Uv2: uv2, BlendWeights: Vector4.UnitX));
            vList.Add(new(new(p1, 1f), new(n, 0f), new(1f, 0f, 0f, 1f), color, uv0Base + new Vector4(1f, 0f, 0f, 0f), Uv1: new(1f, 0f, 0f, 0f), Uv2: uv2, BlendWeights: Vector4.UnitX));
            vList.Add(new(new(p2, 1f), new(n, 0f), new(1f, 0f, 0f, 1f), color, uv0Base + new Vector4(1f, 1f, 0f, 0f), Uv1: new(1f, 1f, 0f, 0f), Uv2: uv2, BlendWeights: Vector4.UnitX));
            vList.Add(new(new(p3, 1f), new(n, 0f), new(1f, 0f, 0f, 1f), color, uv0Base + new Vector4(0f, 1f, 0f, 0f), Uv1: new(0f, 1f, 0f, 0f), Uv2: uv2, BlendWeights: Vector4.UnitX));
            iList.AddRange([b, b + 1, b + 2, b, b + 2, b + 3]);
        }

        Vector4 cA = extended ? new(1.25f, 0.45f, 0.20f, 1f) : new(64f / 255f, 192f / 255f, 128f / 255f, 1f);
        Vector4 cB = extended ? new(0.35f, 1.15f, 0.80f, 1f) : new(192f / 255f, 128f / 255f, 64f / 255f, 1f);
        AddFace(new(-h, -h,  h), new( h, -h,  h), new( h,  h,  h), new(-h,  h,  h), new(0, 0, 1), cA);
        AddFace(new( h, -h, -h), new(-h, -h, -h), new(-h,  h, -h), new( h,  h, -h), new(0, 0, -1), cB);
        AddFace(new(-h,  h,  h), new( h,  h,  h), new( h,  h, -h), new(-h,  h, -h), new(0, 1, 0), cA);
        AddFace(new(-h, -h, -h), new( h, -h, -h), new( h, -h,  h), new(-h, -h,  h), new(0, -1, 0), cB);
        AddFace(new( h, -h,  h), new( h, -h, -h), new( h,  h, -h), new( h,  h,  h), new(1, 0, 0), cA);
        AddFace(new(-h, -h, -h), new(-h, -h,  h), new(-h,  h,  h), new(-h,  h, -h), new(-1, 0, 0), cB);

        vertices = vList.ToArray();
        indices = iList.ToArray();
    }

    private static ShaderPreviewStage BuildVertexAttrVsStage(bool includeExtendedSemantics, bool hdrpCameraRelative = false)
    {
        string vpName = hdrpCameraRelative ? "_ViewProjMatrix" : "unity_MatrixVP";
        string frameCbName = hdrpCameraRelative ? "ShaderVariablesGlobal" : "UnityPerFrame";
        string frameCbDecl = hdrpCameraRelative
            ? "cbuffer ShaderVariablesGlobal : register(b1) { float4x4 _ViewProjMatrix; float4 _WorldSpaceCameraPos_Internal; };"
            : "cbuffer UnityPerFrame : register(b1) { float4x4 unity_MatrixVP; };";
        string relAdjust = hdrpCameraRelative
            ? "wp.xyz -= _WorldSpaceCameraPos_Internal.xyz;"
            : "";
        string hlsl = includeExtendedSemantics
            ? $$"""
              cbuffer UnityPerDraw : register(b0) { float4x4 unity_ObjectToWorld; };
              {{frameCbDecl}}
              struct VsIn {
                  float4 pos : POSITION;
                  float3 norm : NORMAL;
                  float4 col : COLOR;
                  float4 uv0 : TEXCOORD0;
                  float2 uv2 : TEXCOORD2;
              };
              struct VsOut {
                  float4 svPos : SV_POSITION;
                  float4 color : COLOR0;
              };
              VsOut main(VsIn v) {
                  VsOut o;
                  float4 wp = mul(unity_ObjectToWorld, float4(v.pos.xyz, 1.0));
                  {{relAdjust}}
                  o.svPos = mul({{vpName}}, wp);
                  float3 wn = normalize(mul((float3x3)unity_ObjectToWorld, v.norm));
                  float ndl = saturate(dot(wn, normalize(float3(0.3, 0.85, 0.45)))) * 0.65 + 0.35;
                  float3 c = saturate(v.col.rgb * 0.55 + float3(v.uv0.x * 0.25, v.uv0.y * 0.25, v.uv0.z * 0.5 + v.uv2.x * 0.5));
                  o.color = float4(c * ndl, 1.0);
                  return o;
              }
              """
            : $$"""
              cbuffer UnityPerDraw : register(b0) { float4x4 unity_ObjectToWorld; };
              {{frameCbDecl}}
              struct VsIn {
                  float4 pos : POSITION;
                  float2 uv0 : TEXCOORD0;
              };
              struct VsOut {
                  float4 svPos : SV_POSITION;
                  float2 uv0 : TEXCOORD0;
              };
              VsOut main(VsIn v) {
                  VsOut o;
                  float4 wp = mul(unity_ObjectToWorld, float4(v.pos.xyz, 1.0));
                  {{relAdjust}}
                  o.svPos = mul({{vpName}}, wp);
                  o.uv0 = v.uv0;
                  return o;
              }
              """;
        var perDraw = new ShaderPreviewBuffer("UnityPerDraw", Slot: 0, Size: 64,
            [new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0)]);
        var perFrame = hdrpCameraRelative
            ? new ShaderPreviewBuffer(frameCbName, Slot: 1, Size: 80,
                [
                    new ShaderPreviewParameter("_ViewProjMatrix", 0, 4, 4, true, 1, 0),
                    new ShaderPreviewParameter("_WorldSpaceCameraPos_Internal", 0, 1, 4, false, 1, 64)
                ])
            : new ShaderPreviewBuffer(frameCbName, Slot: 1, Size: 64,
                [new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0)]);
        return new ShaderPreviewStage(CompileHlsl(hlsl, "main", "vs_5_0"), [perDraw, perFrame], []);
    }

    private static ShaderPreviewStage BuildVertexColorPsStage()
    {
        const string hlsl = """
            struct PsIn { float4 svPos : SV_POSITION; float4 color : COLOR0; };
            float4 main(PsIn i) : SV_Target0 { return i.color; }
            """;
        return new ShaderPreviewStage(CompileHlsl(hlsl, "main", "ps_5_0"), [], []);
    }

    private static ShaderPreviewStage BuildDepthOnlyPsStage(bool alphaClip)
    {
        string hlsl = alphaClip
            ? """
              struct PsIn { float4 svPos : SV_POSITION; float2 uv0 : TEXCOORD0; };
              void main(PsIn i) {
                  float2 f = frac(i.uv0 * 4.0);
                  clip((f.x + f.y) - 0.9);
              }
              """
            : """
              struct PsIn { float4 svPos : SV_POSITION; float2 uv0 : TEXCOORD0; };
              void main(PsIn i) { }
              """;
        return new ShaderPreviewStage(CompileHlsl(hlsl, "main", "ps_5_0"), [], []);
    }

    private static ShaderPreviewStage BuildHdrpGBufferPsStage(bool alphaClip)
    {
        string hlsl = alphaClip
            ? """
              struct PsIn { float4 svPos : SV_POSITION; float2 uv0 : TEXCOORD0; };
              struct GBufferOut {
                  float4 rt0 : SV_Target0;
                  float4 rt1 : SV_Target1;
                  float4 rt2 : SV_Target2;
                  float4 rt3 : SV_Target3;
              };
              GBufferOut main(PsIn i) {
                  float2 f = frac(i.uv0 * 4.0);
                  clip((f.x + f.y) - 0.9);
                  GBufferOut o;
                  o.rt0 = float4(0.20, 0.78, 0.25, 1.0);
                  o.rt1 = float4(0.0, 0.0, 136.0 / 255.0, 0.55);
                  o.rt2 = float4(0.0, 0.0, 0.0, 0.0);
                  o.rt3 = float4(2048.0, 1.0, 1024.0, 0.0);
                  return o;
              }
              """
            : """
              struct PsIn { float4 svPos : SV_POSITION; float4 color : COLOR0; };
              struct GBufferOut {
                  float4 rt0 : SV_Target0;
                  float4 rt1 : SV_Target1;
                  float4 rt2 : SV_Target2;
                  float4 rt3 : SV_Target3;
              };
              GBufferOut main(PsIn i) {
                  GBufferOut o;
                  o.rt0 = float4(i.color.rgb, 1.0);
                  o.rt1 = float4(0.0, 0.0, 136.0 / 255.0, 0.55);
                  o.rt2 = float4(0.0, 0.0, 0.0, 0.0);
                  o.rt3 = float4(2048.0, 1.0, 1024.0, 0.0);
                  return o;
              }
              """;
        return new ShaderPreviewStage(CompileHlsl(hlsl, "main", "ps_5_0"), [], []);
    }

    private static ShaderPreviewScene PrepareBuiltinVertexAttrMaterial()
    {
        var colorVs = BuildVertexAttrVsStage(includeExtendedSemantics: true);
        var colorPs = BuildVertexColorPsStage();
        var depthVs = BuildVertexAttrVsStage(includeExtendedSemantics: false);
        var depthPs = BuildDepthOnlyPsStage(alphaClip: false);
        var fwdPass = new SyntheticPassDef("ForwardBase", "ForwardBase", [([], colorVs)], [([], colorPs)])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
        };
        var shadowPass = new SyntheticPassDef("ShadowCaster", "ShadowCaster", [([], depthVs)], [([], depthPs)])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
        };
        var sub = new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), "", [fwdPass, shadowPass]);
        var prepOpts = Scene3DShaderPrepareOptions.Default;
        return ShaderPreviewService.PrepareFromReader(new SyntheticShaderPreviewReader("Synthetic/BuiltinVertexAttr", [sub]), sceneOptions: prepOpts);
    }

    private static ShaderPreviewScene PrepareUrpVertexAttrMaterial()
    {
        var colorVs = BuildVertexAttrVsStage(includeExtendedSemantics: true);
        var colorPs = BuildVertexColorPsStage();
        var depthVs = BuildVertexAttrVsStage(includeExtendedSemantics: false);
        var depthPs = BuildDepthOnlyPsStage(alphaClip: false);
        var fwdPass = new SyntheticPassDef("UniversalForward", "UniversalForward", [([], colorVs)], [([], colorPs)])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
        };
        var shadowPass = new SyntheticPassDef("ShadowCaster", "ShadowCaster", [([], depthVs)], [([], depthPs)])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
        };
        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [fwdPass, shadowPass]);
        var prepOpts = Scene3DShaderPrepareOptions.Default with { ScenePipeline = RenderPipelineKind.Urp };
        return ShaderPreviewService.PrepareFromReader(new SyntheticShaderPreviewReader("Synthetic/UrpVertexAttr", [sub]), sceneOptions: prepOpts);
    }

    private static ShaderPreviewScene PrepareHdrpGBufferMaterial(
        Scene3DShaderPrepareOptions? options,
        bool alphaClip,
        bool gbufZWrite,
        bool withShadowCaster)
    {
        var gbufVs = BuildVertexAttrVsStage(includeExtendedSemantics: !alphaClip, hdrpCameraRelative: true);
        var gbufPs = BuildHdrpGBufferPsStage(alphaClip);
        var depthVs = BuildVertexAttrVsStage(includeExtendedSemantics: false, hdrpCameraRelative: true);
        var depthPs = BuildDepthOnlyPsStage(alphaClip);

        var passes = new List<ShaderPreviewPassDefinition>
        {
            new SyntheticPassDef("GBuffer", "GBuffer", [([], gbufVs)], [([], gbufPs)])
            {
                State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Equal, ZWrite = gbufZWrite }
            },
            new SyntheticPassDef("DepthOnly", "DepthOnly", [([], depthVs)], [([], depthPs)])
            {
                State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
            }
        };
        if (withShadowCaster)
        {
            passes.Add(new SyntheticPassDef("ShadowCaster", "ShadowCaster", [([], depthVs)], [([], depthPs)])
            {
                State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
            });
        }
        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
            "",
            passes);
        return ShaderPreviewService.PrepareFromReader(
            new SyntheticShaderPreviewReader(alphaClip ? "Synthetic/HdrpCutoutGBuffer" : "Synthetic/HdrpSolidGBuffer", [sub]),
            sceneOptions: options);
    }

    private static ShaderPreviewScene PrepareHdrpForwardEqualMaterial(Scene3DShaderPrepareOptions? options)
    {
        var vs = BuildVertexAttrVsStage(includeExtendedSemantics: true, hdrpCameraRelative: true);
        var ps = BuildVertexColorPsStage();
        var depthVs = BuildVertexAttrVsStage(includeExtendedSemantics: false, hdrpCameraRelative: true);
        var depthPs = BuildDepthOnlyPsStage(alphaClip: false);
        var fwdPass = new SyntheticPassDef("ForwardOnly", "ForwardOnly", [([], vs)], [([], ps)])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Equal, ZWrite = false }
        };
        var depthPass = new SyntheticPassDef("DepthForwardOnly", "DepthForwardOnly", [([], depthVs)], [([], depthPs)])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
        };
        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
            "",
            [fwdPass, depthPass]);
        return ShaderPreviewService.PrepareFromReader(new SyntheticShaderPreviewReader("Synthetic/HdrpForwardEqual", [sub]), sceneOptions: options);
    }

    private static ShaderPreviewScene PrepareHdrpMeshDecalMaterial(Scene3DShaderPrepareOptions? options)
    {
        var vs = BuildVertexAttrVsStage(includeExtendedSemantics: false, hdrpCameraRelative: true);
        const string psHlsl = """
            struct PsIn { float4 svPos : SV_POSITION; float2 uv0 : TEXCOORD0; };
            struct DBufferOut {
                float4 rt0 : SV_Target0;
                float4 rt1 : SV_Target1;
                float4 rt2 : SV_Target2;
                float4 rt3 : SV_Target3;
            };
            DBufferOut main(PsIn i) {
                DBufferOut o;
                o.rt0 = float4(0.85, 0.15, 0.15, 1.0);
                o.rt1 = float4(0.5, 0.5, 0.5, 1.0);
                o.rt2 = float4(0.0, 0.0, 0.0, 1.0);
                o.rt3 = float4(1.0, 1.0, 1.0, 1.0);
                return o;
            }
            """;
        var ps = new ShaderPreviewStage(CompileHlsl(psHlsl, "main", "ps_5_0"), [], []);
        var pass = new SyntheticPassDef("DBufferMesh", "DBufferMesh", [([], vs)], [([], ps)])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = false }
        };
        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
            "",
            [pass]);
        return ShaderPreviewService.PrepareFromReader(
            new SyntheticShaderPreviewReader("HDRP/Decal", [sub], values: new Dictionary<string, Vector4>(StringComparer.Ordinal)
            {
                ["_DecalMeshDepthBias"] = Vector4.Zero,
                ["_DecalMeshViewBias"] = Vector4.Zero
            }),
            sceneOptions: options);
    }

    private static ShaderPreviewScene PrepareHdrpDecalProjectorMaterial(Scene3DShaderPrepareOptions? options)
    {
        var vs = BuildVertexAttrVsStage(includeExtendedSemantics: false, hdrpCameraRelative: true);
        const string psHlsl = """
            struct PsIn { float4 svPos : SV_POSITION; float2 uv0 : TEXCOORD0; };
            struct DBufferOut {
                float4 rt0 : SV_Target0;
                float4 rt1 : SV_Target1;
                float4 rt2 : SV_Target2;
                float4 rt3 : SV_Target3;
            };
            DBufferOut main(PsIn i) {
                DBufferOut o;
                o.rt0 = float4(0.2, 0.2, 0.9, 1.0);
                o.rt1 = float4(0.5, 0.5, 0.5, 1.0);
                o.rt2 = float4(0.0, 0.0, 0.0, 1.0);
                o.rt3 = float4(1.0, 1.0, 1.0, 1.0);
                return o;
            }
            """;
        var ps = new ShaderPreviewStage(CompileHlsl(psHlsl, "main", "ps_5_0"), [], []);
        var pass = new SyntheticPassDef("DBufferProjector", "DBufferProjector", [([], vs)], [([], ps)])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Front, ZTest = ShaderPreviewDepth.Greater, ZWrite = false }
        };
        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
            "",
            [pass]);
        return ShaderPreviewService.PrepareHdrpDecalProjectorFromReader(
            new SyntheticShaderPreviewReader("Synthetic/HdrpDecalProjector", [sub]),
            sceneOptions: options);
    }

    private static int CountDifferentPixels(byte[] a, byte[] b) => CountDifferentPixels(a, b, out _);

    private static int CountDifferentPixels(byte[] a, byte[] b, out int maxChannelDelta)
    {
        Assert.Equal(a.Length, b.Length);
        int diff = 0;
        int maxDelta = 0;
        for (int i = 0; i < a.Length; i += 4)
        {
            int d0 = Math.Abs(a[i] - b[i]);
            int d1 = Math.Abs(a[i + 1] - b[i + 1]);
            int d2 = Math.Abs(a[i + 2] - b[i + 2]);
            int d3 = Math.Abs(a[i + 3] - b[i + 3]);
            int localMax = Math.Max(Math.Max(d0, d1), Math.Max(d2, d3));
            if (localMax > 0)
            {
                diff++;
                if (localMax > maxDelta) maxDelta = localMax;
            }
        }
        maxChannelDelta = maxDelta;
        return diff;
    }

    private static ShaderPreviewTexture CreateSolidCubemapTexture(byte r, byte g, byte b)
    {
        byte[] pixels = new byte[6 * 4];
        for (int face = 0; face < 6; face++)
        {
            pixels[face * 4 + 0] = r;
            pixels[face * 4 + 1] = g;
            pixels[face * 4 + 2] = b;
            pixels[face * 4 + 3] = 255;
        }
        return new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, pixels, Filter: 1, Wrap: 1, Anisotropy: 1, MipBias: 0f, ArraySize: 6, Dimension: ShaderPreviewTextureDimension.Cube, Srgb: false);
    }

    private static ShaderPreviewScene PrepareBuiltinInstancedMaterial()
    {
        const int maxInst = 64;
        const string nonInstVsHlsl = """
            cbuffer UnityPerDraw : register(b0) { float4x4 unity_ObjectToWorld; float4x4 unity_WorldToObject; };
            cbuffer UnityPerFrame : register(b1) { float4x4 unity_MatrixVP; };
            struct VsIn { float4 pos : POSITION; float3 norm : NORMAL; float2 uv0 : TEXCOORD0; };
            struct VsOut { float4 svPos : SV_POSITION; float4 color : COLOR0; };
            VsOut main(VsIn v) {
                VsOut o;
                float4 wp = mul(unity_ObjectToWorld, float4(v.pos.xyz, 1.0));
                o.svPos = mul(unity_MatrixVP, wp);
                float3 wn = normalize(mul(v.norm, (float3x3)unity_WorldToObject));
                float ndl = saturate(dot(wn, normalize(float3(0.4, 0.82, 0.4)))) * 0.7 + 0.3;
                o.color = float4((wn * 0.35 + 0.55) * ndl, 1.0);
                return o;
            }
            """;
        const string instVsHlsl = """
            cbuffer UnityInstancing_PerDraw0 : register(b0) {
                float4x4 unity_ObjectToWorldArray[64];
                float4x4 unity_WorldToObjectArray[64];
            };
            cbuffer UnityPerFrame : register(b1) { float4x4 unity_MatrixVP; };
            cbuffer UnityDrawCallInfo : register(b2) { uint unity_BaseInstanceID; uint unity_InstanceCount; uint2 _pad; };
            struct VsIn { float4 pos : POSITION; float3 norm : NORMAL; float2 uv0 : TEXCOORD0; uint instId : SV_InstanceID; };
            struct VsOut { float4 svPos : SV_POSITION; float4 color : COLOR0; };
            VsOut main(VsIn v) {
                VsOut o;
                uint id = v.instId + unity_BaseInstanceID;
                float4 wp = mul(unity_ObjectToWorldArray[id], float4(v.pos.xyz, 1.0));
                o.svPos = mul(unity_MatrixVP, wp);
                float3 wn = normalize(mul(v.norm, (float3x3)unity_WorldToObjectArray[id]));
                float ndl = saturate(dot(wn, normalize(float3(0.4, 0.82, 0.4)))) * 0.7 + 0.3;
                o.color = float4((wn * 0.35 + 0.55) * ndl, 1.0);
                return o;
            }
            """;
        const string instShadowVsHlsl = """
            cbuffer UnityInstancing_PerDraw0 : register(b0) {
                float4x4 unity_ObjectToWorldArray[64];
            };
            cbuffer UnityPerFrame : register(b1) { float4x4 unity_MatrixVP; };
            cbuffer UnityDrawCallInfo : register(b2) { uint unity_BaseInstanceID; uint unity_InstanceCount; uint2 _pad; };
            struct VsIn { float4 pos : POSITION; float2 uv0 : TEXCOORD0; uint instId : SV_InstanceID; };
            struct VsOut { float4 svPos : SV_POSITION; float2 uv0 : TEXCOORD0; };
            VsOut main(VsIn v) {
                VsOut o;
                uint id = v.instId + unity_BaseInstanceID;
                float4 wp = mul(unity_ObjectToWorldArray[id], float4(v.pos.xyz, 1.0));
                o.svPos = mul(unity_MatrixVP, wp);
                o.uv0 = v.uv0;
                return o;
            }
            """;

        var frameCb = new ShaderPreviewBuffer("UnityPerFrame", Slot: 1, Size: 64,
            [new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0)]);
        var drawInfoCb = new ShaderPreviewBuffer("UnityDrawCallInfo", Slot: 2, Size: 16,
            [
                new ShaderPreviewParameter("unity_BaseInstanceID", 5, 1, 1, false, 1, 0),
                new ShaderPreviewParameter("unity_InstanceCount", 5, 1, 1, false, 1, 4)
            ]);

        var nonInstPerDraw = new ShaderPreviewBuffer("UnityPerDraw", Slot: 0, Size: 128,
            [
                new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
                new ShaderPreviewParameter("unity_WorldToObject", 0, 4, 4, true, 1, 64)
            ]);
        var instColorPerDraw = new ShaderPreviewBuffer("UnityInstancing_PerDraw0", Slot: 0, Size: maxInst * 128,
            [
                new ShaderPreviewParameter("unity_ObjectToWorldArray", 0, 4, 4, true, maxInst, 0),
                new ShaderPreviewParameter("unity_WorldToObjectArray", 0, 4, 4, true, maxInst, maxInst * 64)
            ])
        {
            InstancedArrays =
            [
                new ShaderPreviewInstancedArray("unity_ObjectToWorldArray", BaseOffset: 0, ElementStride: 64, MaxInstances: maxInst,
                    [new ShaderPreviewInstancedMember("unity_ObjectToWorldArray", 0, 4, 4, true, 1, 0)]),
                new ShaderPreviewInstancedArray("unity_WorldToObjectArray", BaseOffset: maxInst * 64, ElementStride: 64, MaxInstances: maxInst,
                    [new ShaderPreviewInstancedMember("unity_WorldToObjectArray", 0, 4, 4, true, 1, 0)])
            ]
        };
        var instShadowPerDraw = new ShaderPreviewBuffer("UnityInstancing_PerDraw0", Slot: 0, Size: maxInst * 64,
            [new ShaderPreviewParameter("unity_ObjectToWorldArray", 0, 4, 4, true, maxInst, 0)])
        {
            InstancedArrays =
            [
                new ShaderPreviewInstancedArray("unity_ObjectToWorldArray", BaseOffset: 0, ElementStride: 64, MaxInstances: maxInst,
                    [new ShaderPreviewInstancedMember("unity_ObjectToWorldArray", 0, 4, 4, true, 1, 0)])
            ]
        };

        var nonInstColorVs = new ShaderPreviewStage(CompileHlsl(nonInstVsHlsl, "main", "vs_5_0"), [nonInstPerDraw, frameCb], []);
        var instColorVs = new ShaderPreviewStage(CompileHlsl(instVsHlsl, "main", "vs_5_0"), [instColorPerDraw, frameCb, drawInfoCb], []);
        var colorPs = BuildVertexColorPsStage();

        var nonInstShadowVs = BuildVertexAttrVsStage(includeExtendedSemantics: false);
        var instShadowVs = new ShaderPreviewStage(CompileHlsl(instShadowVsHlsl, "main", "vs_5_0"), [instShadowPerDraw, frameCb, drawInfoCb], []);
        var shadowPs = BuildDepthOnlyPsStage(alphaClip: false);

        var fwdPass = new SyntheticPassDef("ForwardBase", "ForwardBase",
            [([], nonInstColorVs), (["INSTANCING_ON"], instColorVs)],
            [([], colorPs), (["INSTANCING_ON"], colorPs)])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Back, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
        };
        var shadowPass = new SyntheticPassDef("ShadowCaster", "ShadowCaster",
            [([], nonInstShadowVs), (["INSTANCING_ON"], instShadowVs)],
            [([], shadowPs), (["INSTANCING_ON"], shadowPs)])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Back, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
        };
        var sub = new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), "", [fwdPass, shadowPass]);
        return ShaderPreviewService.PrepareFromReader(new SyntheticShaderPreviewReader("Synthetic/BuiltinInstanced", [sub]), sceneOptions: Scene3DShaderPrepareOptions.Default);
    }

    private static ShaderPreviewScene PrepareUrpInstancedMaterial()
    {
        const int maxInst = 64;
        const string nonInstVsHlsl = """
            cbuffer UnityPerDraw : register(b0) {
                float4x4 unity_ObjectToWorld;
                float4x4 unity_WorldToObject;
                float4 unity_LightmapST;
            };
            cbuffer UnityPerFrame : register(b1) { float4x4 unity_MatrixVP; };
            cbuffer UnityPerMaterial : register(b2) { float4 _BaseColor; };
            struct VsIn { float4 pos : POSITION; float3 norm : NORMAL; float2 uv0 : TEXCOORD0; float2 uv1 : TEXCOORD1; };
            struct VsOut { float4 svPos : SV_POSITION; float3 wn : TEXCOORD0; float2 lmUv : TEXCOORD1; float4 baseCol : COLOR0; };
            VsOut main(VsIn v) {
                VsOut o;
                float4 wp = mul(unity_ObjectToWorld, float4(v.pos.xyz, 1.0));
                o.svPos = mul(unity_MatrixVP, wp);
                o.wn = normalize(mul(v.norm, (float3x3)unity_WorldToObject));
                o.lmUv = v.uv1 * unity_LightmapST.xy + unity_LightmapST.zw;
                o.baseCol = _BaseColor;
                return o;
            }
            """;
        const string instVsHlsl = """
            struct PerDrawInst {
                float4x4 unity_ObjectToWorld;
                float4x4 unity_WorldToObject;
                float4 unity_LightmapST;
            };
            cbuffer UnityInstancing_PerDraw0 : register(b0) { PerDrawInst unity_Builtins0Array[64]; };
            cbuffer UnityPerFrame : register(b1) { float4x4 unity_MatrixVP; };
            cbuffer UnityInstancing_Props : register(b2) { float4 _BaseColorArray[64]; };
            cbuffer UnityDrawCallInfo : register(b3) { uint unity_BaseInstanceID; uint unity_InstanceCount; uint2 _pad; };
            struct VsIn { float4 pos : POSITION; float3 norm : NORMAL; float2 uv0 : TEXCOORD0; float2 uv1 : TEXCOORD1; uint instId : SV_InstanceID; };
            struct VsOut { float4 svPos : SV_POSITION; float3 wn : TEXCOORD0; float2 lmUv : TEXCOORD1; float4 baseCol : COLOR0; };
            VsOut main(VsIn v) {
                VsOut o;
                uint id = v.instId + unity_BaseInstanceID;
                float4 wp = mul(unity_Builtins0Array[id].unity_ObjectToWorld, float4(v.pos.xyz, 1.0));
                o.svPos = mul(unity_MatrixVP, wp);
                o.wn = normalize(mul(v.norm, (float3x3)unity_Builtins0Array[id].unity_WorldToObject));
                float4 lmSt = unity_Builtins0Array[id].unity_LightmapST;
                o.lmUv = v.uv1 * lmSt.xy + lmSt.zw;
                o.baseCol = _BaseColorArray[id];
                return o;
            }
            """;
        const string colorPsHlsl = """
            Texture2D unity_Lightmap : register(t0);
            SamplerState sampler_unity_Lightmap : register(s0);
            TextureCube unity_SpecCube0 : register(t1);
            SamplerState sampler_unity_SpecCube0 : register(s1);
            struct PsIn { float4 svPos : SV_POSITION; float3 wn : TEXCOORD0; float2 lmUv : TEXCOORD1; float4 baseCol : COLOR0; };
            float4 main(PsIn i) : SV_Target0 {
                float3 lm = unity_Lightmap.Sample(sampler_unity_Lightmap, i.lmUv).rgb;
                float3 env = unity_SpecCube0.SampleLevel(sampler_unity_SpecCube0, normalize(i.wn), 0).rgb;
                return float4(saturate(i.baseCol.rgb * (lm * 0.6 + env * 0.4)), 1.0);
            }
            """;
        const string instShadowVsHlsl = """
            struct PerDrawShadow { float4x4 unity_ObjectToWorld; };
            cbuffer UnityInstancing_PerDraw0 : register(b0) { PerDrawShadow unity_Builtins0Array[64]; };
            cbuffer UnityPerFrame : register(b1) { float4x4 unity_MatrixVP; };
            cbuffer UnityDrawCallInfo : register(b2) { uint unity_BaseInstanceID; uint unity_InstanceCount; uint2 _pad; };
            struct VsIn { float4 pos : POSITION; float2 uv0 : TEXCOORD0; uint instId : SV_InstanceID; };
            struct VsOut { float4 svPos : SV_POSITION; float2 uv0 : TEXCOORD0; };
            VsOut main(VsIn v) {
                VsOut o;
                uint id = v.instId + unity_BaseInstanceID;
                float4 wp = mul(unity_Builtins0Array[id].unity_ObjectToWorld, float4(v.pos.xyz, 1.0));
                o.svPos = mul(unity_MatrixVP, wp);
                o.uv0 = v.uv0;
                return o;
            }
            """;

        var frameCb = new ShaderPreviewBuffer("UnityPerFrame", Slot: 1, Size: 64,
            [new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0)]);
        var drawInfoCb3 = new ShaderPreviewBuffer("UnityDrawCallInfo", Slot: 3, Size: 16,
            [
                new ShaderPreviewParameter("unity_BaseInstanceID", 5, 1, 1, false, 1, 0),
                new ShaderPreviewParameter("unity_InstanceCount", 5, 1, 1, false, 1, 4)
            ]);
        var drawInfoCb2 = new ShaderPreviewBuffer("UnityDrawCallInfo", Slot: 2, Size: 16,
            [
                new ShaderPreviewParameter("unity_BaseInstanceID", 5, 1, 1, false, 1, 0),
                new ShaderPreviewParameter("unity_InstanceCount", 5, 1, 1, false, 1, 4)
            ]);

        var nonInstPerDraw = new ShaderPreviewBuffer("UnityPerDraw", Slot: 0, Size: 144,
            [
                new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
                new ShaderPreviewParameter("unity_WorldToObject", 0, 4, 4, true, 1, 64),
                new ShaderPreviewParameter("unity_LightmapST", 0, 1, 4, false, 1, 128)
            ]);
        var nonInstMatCb = new ShaderPreviewBuffer("UnityPerMaterial", Slot: 2, Size: 16,
            [new ShaderPreviewParameter("_BaseColor", 0, 1, 4, false, 1, 0)]);

        var instPerDraw = new ShaderPreviewBuffer("UnityInstancing_PerDraw0", Slot: 0, Size: maxInst * 144,
            [
                new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
                new ShaderPreviewParameter("unity_WorldToObject", 0, 4, 4, true, 1, 64),
                new ShaderPreviewParameter("unity_LightmapST", 0, 1, 4, false, 1, 128)
            ])
        {
            InstancedArrays =
            [
                new ShaderPreviewInstancedArray("unity_Builtins0Array", BaseOffset: 0, ElementStride: 144, MaxInstances: maxInst,
                [
                    new ShaderPreviewInstancedMember("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
                    new ShaderPreviewInstancedMember("unity_WorldToObject", 0, 4, 4, true, 1, 64),
                    new ShaderPreviewInstancedMember("unity_LightmapST", 0, 1, 4, false, 1, 128)
                ])
            ]
        };
        var instPropsCb = new ShaderPreviewBuffer("UnityInstancing_Props", Slot: 2, Size: maxInst * 16,
            [new ShaderPreviewParameter("_BaseColorArray", 0, 1, 4, false, maxInst, 0)])
        {
            InstancedArrays =
            [
                new ShaderPreviewInstancedArray("_BaseColorArray", BaseOffset: 0, ElementStride: 16, MaxInstances: maxInst,
                    [new ShaderPreviewInstancedMember("_BaseColorArray", 0, 1, 4, false, 1, 0)])
            ]
        };
        var instShadowPerDraw = new ShaderPreviewBuffer("UnityInstancing_PerDraw0", Slot: 0, Size: maxInst * 64,
            [new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0)])
        {
            InstancedArrays =
            [
                new ShaderPreviewInstancedArray("unity_Builtins0Array", BaseOffset: 0, ElementStride: 64, MaxInstances: maxInst,
                    [new ShaderPreviewInstancedMember("unity_ObjectToWorld", 0, 4, 4, true, 1, 0)])
            ]
        };

        var nonInstColorVs = new ShaderPreviewStage(CompileHlsl(nonInstVsHlsl, "main", "vs_5_0"), [nonInstPerDraw, frameCb, nonInstMatCb], []);
        var instColorVs = new ShaderPreviewStage(CompileHlsl(instVsHlsl, "main", "vs_5_0"), [instPerDraw, frameCb, instPropsCb, drawInfoCb3], []);
        var colorPs = new ShaderPreviewStage(CompileHlsl(colorPsHlsl, "main", "ps_5_0"), [],
            [
                new ShaderPreviewTextureBinding("unity_Lightmap", Slot: 0, SamplerSlot: 0, ShaderPreviewTextureDimension.Texture2D),
                new ShaderPreviewTextureBinding("unity_SpecCube0", Slot: 1, SamplerSlot: 1, ShaderPreviewTextureDimension.Cube)
            ]);

        var nonInstShadowVs = BuildVertexAttrVsStage(includeExtendedSemantics: false);
        var instShadowVs = new ShaderPreviewStage(CompileHlsl(instShadowVsHlsl, "main", "vs_5_0"), [instShadowPerDraw, frameCb, drawInfoCb2], []);
        var shadowPs = BuildDepthOnlyPsStage(alphaClip: false);

        var fwdPass = new SyntheticPassDef("UniversalForward", "UniversalForward",
            [([], nonInstColorVs), (["INSTANCING_ON"], instColorVs)],
            [([], colorPs), (["INSTANCING_ON"], colorPs)])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Back, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
        };
        var shadowPass = new SyntheticPassDef("ShadowCaster", "ShadowCaster",
            [([], nonInstShadowVs), (["INSTANCING_ON"], instShadowVs)],
            [([], shadowPs), (["INSTANCING_ON"], shadowPs)])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Back, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
        };
        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [fwdPass, shadowPass]);
        var values = new Dictionary<string, Vector4>(StringComparer.Ordinal)
        {
            ["_BaseColor"] = new Vector4(0.95f, 0.85f, 0.72f, 1f)
        };
        var prepOpts = Scene3DShaderPrepareOptions.Default with { ScenePipeline = RenderPipelineKind.Urp };
        return ShaderPreviewService.PrepareFromReader(new SyntheticShaderPreviewReader("Synthetic/UrpInstanced", [sub], values: values), sceneOptions: prepOpts);
    }

    private static ShaderPreviewScene PrepareHdrpInstancedGBufferMaterial(Scene3DShaderPrepareOptions? options, int perDrawStrideBytes)
    {
        const int maxInst = 64;
        string extraStructFields = perDrawStrideBytes switch
        {
            144 => "uint4 unity_RenderingLayer;",
            160 => "float4 unity_LODFade; uint4 unity_RenderingLayer;",
            192 => "float4 unity_LODFade; uint4 unity_RenderingLayer; float4 _pad0; float4 _pad1;",
            _ => throw new ArgumentOutOfRangeException(nameof(perDrawStrideBytes))
        };
        int layerOffset = perDrawStrideBytes == 144 ? 128 : 144;

        const string nonInstGbufVsHlsl = """
            cbuffer UnityPerDraw : register(b0) {
                float4x4 unity_ObjectToWorld;
                float4x4 unity_WorldToObject;
                uint4 unity_RenderingLayer;
            };
            cbuffer ShaderVariablesGlobal : register(b1) {
                float4x4 _ViewProjMatrix;
                float4 _WorldSpaceCameraPos_Internal;
            };
            struct VsIn { float4 pos : POSITION; float3 norm : NORMAL; float2 uv0 : TEXCOORD0; };
            struct VsOut { float4 svPos : SV_POSITION; float4 color : COLOR0; };
            VsOut main(VsIn v) {
                VsOut o;
                float4 wp = mul(unity_ObjectToWorld, float4(v.pos.xyz, 1.0));
                wp.xyz -= _WorldSpaceCameraPos_Internal.xyz;
                o.svPos = mul(_ViewProjMatrix, wp);
                float3 wn = normalize(mul(v.norm, (float3x3)unity_WorldToObject));
                float layerTint = (unity_RenderingLayer.x > 1u) ? 0.9 : 0.35;
                o.color = float4(saturate(wn * 0.35 + 0.5) * float3(1.0, layerTint, 0.85), 1.0);
                return o;
            }
            """;
        string instGbufVsHlsl = $$"""
            struct PerDrawInst {
                float4x4 unity_ObjectToWorld;
                float4x4 unity_WorldToObject;
                {{extraStructFields}}
            };
            cbuffer UnityInstancing_PerDraw0 : register(b0) { PerDrawInst unity_Builtins0Array[64]; };
            cbuffer ShaderVariablesGlobal : register(b1) {
                float4x4 _ViewProjMatrix;
                float4 _WorldSpaceCameraPos_Internal;
            };
            cbuffer UnityDrawCallInfo : register(b2) { uint unity_BaseInstanceID; uint unity_InstanceCount; uint2 _pad; };
            struct VsIn { float4 pos : POSITION; float3 norm : NORMAL; float2 uv0 : TEXCOORD0; uint instId : SV_InstanceID; };
            struct VsOut { float4 svPos : SV_POSITION; float4 color : COLOR0; };
            VsOut main(VsIn v) {
                VsOut o;
                uint id = v.instId + unity_BaseInstanceID;
                float4 wp = mul(unity_Builtins0Array[id].unity_ObjectToWorld, float4(v.pos.xyz, 1.0));
                wp.xyz -= _WorldSpaceCameraPos_Internal.xyz;
                o.svPos = mul(_ViewProjMatrix, wp);
                float3 wn = normalize(mul(v.norm, (float3x3)unity_Builtins0Array[id].unity_WorldToObject));
                float layerTint = (unity_Builtins0Array[id].unity_RenderingLayer.x > 1u) ? 0.9 : 0.35;
                o.color = float4(saturate(wn * 0.35 + 0.5) * float3(1.0, layerTint, 0.85), 1.0);
                return o;
            }
            """;
        string instDepthVsHlsl = $$"""
            struct PerDrawInst {
                float4x4 unity_ObjectToWorld;
                float4x4 unity_WorldToObject;
                {{extraStructFields}}
            };
            cbuffer UnityInstancing_PerDraw0 : register(b0) { PerDrawInst unity_Builtins0Array[64]; };
            cbuffer ShaderVariablesGlobal : register(b1) {
                float4x4 _ViewProjMatrix;
                float4 _WorldSpaceCameraPos_Internal;
            };
            cbuffer UnityDrawCallInfo : register(b2) { uint unity_BaseInstanceID; uint unity_InstanceCount; uint2 _pad; };
            struct VsIn { float4 pos : POSITION; float2 uv0 : TEXCOORD0; uint instId : SV_InstanceID; };
            struct VsOut { float4 svPos : SV_POSITION; float2 uv0 : TEXCOORD0; };
            VsOut main(VsIn v) {
                VsOut o;
                uint id = v.instId + unity_BaseInstanceID;
                float4 wp = mul(unity_Builtins0Array[id].unity_ObjectToWorld, float4(v.pos.xyz, 1.0));
                wp.xyz -= _WorldSpaceCameraPos_Internal.xyz;
                o.svPos = mul(_ViewProjMatrix, wp);
                o.uv0 = v.uv0;
                return o;
            }
            """;

        var globalCb = new ShaderPreviewBuffer("ShaderVariablesGlobal", Slot: 1, Size: 80,
            [
                new ShaderPreviewParameter("_ViewProjMatrix", 0, 4, 4, true, 1, 0),
                new ShaderPreviewParameter("_WorldSpaceCameraPos_Internal", 0, 1, 4, false, 1, 64)
            ]);
        var drawInfoCb = new ShaderPreviewBuffer("UnityDrawCallInfo", Slot: 2, Size: 16,
            [
                new ShaderPreviewParameter("unity_BaseInstanceID", 5, 1, 1, false, 1, 0),
                new ShaderPreviewParameter("unity_InstanceCount", 5, 1, 1, false, 1, 4)
            ]);
        var nonInstPerDraw = new ShaderPreviewBuffer("UnityPerDraw", Slot: 0, Size: 144,
            [
                new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
                new ShaderPreviewParameter("unity_WorldToObject", 0, 4, 4, true, 1, 64),
                new ShaderPreviewParameter("unity_RenderingLayer", 5, 1, 4, false, 1, 128)
            ]);

        var instMembers = new List<ShaderPreviewInstancedMember>
        {
            new("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
            new("unity_WorldToObject", 0, 4, 4, true, 1, 64)
        };
        var instParams = new List<ShaderPreviewParameter>
        {
            new("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
            new("unity_WorldToObject", 0, 4, 4, true, 1, 64)
        };
        if (perDrawStrideBytes >= 160)
        {
            instMembers.Add(new("unity_LODFade", 0, 1, 4, false, 1, 128));
            instParams.Add(new("unity_LODFade", 0, 1, 4, false, 1, 128));
        }
        instMembers.Add(new("unity_RenderingLayer", 5, 1, 4, false, 1, layerOffset));
        instParams.Add(new("unity_RenderingLayer", 5, 1, 4, false, 1, layerOffset));

        var instPerDraw = new ShaderPreviewBuffer("UnityInstancing_PerDraw0", Slot: 0, Size: maxInst * perDrawStrideBytes, instParams.ToArray())
        {
            InstancedArrays =
            [
                new ShaderPreviewInstancedArray("unity_Builtins0Array", BaseOffset: 0, ElementStride: perDrawStrideBytes, MaxInstances: maxInst, instMembers.ToArray())
            ]
        };

        var nonInstGbufVs = new ShaderPreviewStage(CompileHlsl(nonInstGbufVsHlsl, "main", "vs_5_0"), [nonInstPerDraw, globalCb], []);
        var instGbufVs = new ShaderPreviewStage(CompileHlsl(instGbufVsHlsl, "main", "vs_5_0"), [instPerDraw, globalCb, drawInfoCb], []);
        var gbufPs = BuildHdrpGBufferPsStage(alphaClip: false);

        var nonInstDepthVs = BuildVertexAttrVsStage(includeExtendedSemantics: false, hdrpCameraRelative: true);
        var instDepthVs = new ShaderPreviewStage(CompileHlsl(instDepthVsHlsl, "main", "vs_5_0"), [instPerDraw, globalCb, drawInfoCb], []);
        var depthPs = BuildDepthOnlyPsStage(alphaClip: false);

        var passes = new List<ShaderPreviewPassDefinition>
        {
            new SyntheticPassDef("GBuffer", "GBuffer",
                [([], nonInstGbufVs), (["INSTANCING_ON"], instGbufVs)],
                [([], gbufPs), (["INSTANCING_ON"], gbufPs)])
            {
                State = new ShaderPreviewState { Cull = ShaderPreviewCull.Back, ZTest = ShaderPreviewDepth.Equal, ZWrite = true }
            },
            new SyntheticPassDef("DepthOnly", "DepthOnly",
                [([], nonInstDepthVs), (["INSTANCING_ON"], instDepthVs)],
                [([], depthPs), (["INSTANCING_ON"], depthPs)])
            {
                State = new ShaderPreviewState { Cull = ShaderPreviewCull.Back, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
            },
            new SyntheticPassDef("ShadowCaster", "ShadowCaster",
                [([], nonInstDepthVs), (["INSTANCING_ON"], instDepthVs)],
                [([], depthPs), (["INSTANCING_ON"], depthPs)])
            {
                State = new ShaderPreviewState { Cull = ShaderPreviewCull.Back, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
            }
        };
        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
            "",
            passes);
        return ShaderPreviewService.PrepareFromReader(
            new SyntheticShaderPreviewReader($"Synthetic/HdrpInstancedGBuffer_{perDrawStrideBytes}", [sub]),
            sceneOptions: options);
    }

    private static int CountLitPixels(byte[] pixels)
    {
        int lit = 0;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            if (pixels[i] > 5 || pixels[i + 1] > 5 || pixels[i + 2] > 5)
            {
                lit++;
            }
        }
        return lit;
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

    private sealed class SyntheticShaderPreviewReader : ShaderPreviewReader
    {
        private readonly Dictionary<string, Vector4> _values;
        private readonly Dictionary<string, string> _texDefaults;

        internal SyntheticShaderPreviewReader(
            string name,
            IReadOnlyList<ShaderPreviewSubShader> subShaders,
            Dictionary<string, Vector4>? values = null,
            Dictionary<string, string>? texDefaults = null)
        {
            Name = name;
            SubShaders = subShaders;
            _values = values ?? new Dictionary<string, Vector4>(StringComparer.Ordinal);
            _texDefaults = texDefaults ?? new Dictionary<string, string>(StringComparer.Ordinal);
        }

        public override string Name { get; }
        public override IReadOnlyDictionary<string, Vector4> Values => _values;
        public override IReadOnlyDictionary<string, string> TextureDefaults => _texDefaults;
        public override IReadOnlyDictionary<string, string> Dependencies { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlySet<string> PropertyKeywords { get; } = new HashSet<string>(StringComparer.Ordinal);
        public override IReadOnlyList<ShaderPreviewSubShader> SubShaders { get; }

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
            IReadOnlyDictionary<string, Vector4> values)
        {
            var def = (SyntheticPassDef)pass;
            var vMatch = MatchVariants(def.VertexVariants, static v => v.Keywords, enabledKeywords, pass, ShaderPreviewProgramKind.Vertex)[0];
            var pMatch = MatchVariants(def.PixelVariants, static p => p.Keywords, enabledKeywords, pass, ShaderPreviewProgramKind.Pixel)[0];
            var merged = vMatch.Keywords.Concat(pMatch.Keywords).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            return new LegacyShaderPreviewPass(Name, def.Name, def.Mode, merged, def.State, vMatch.Stage, pMatch.Stage);
        }
    }

    // Full-interface forwarding device that preserves multi-stream & CB ring capabilities while tracking telemetry.
    private sealed class TelemetryPreviewDevice(IShaderPreviewDevice inner) : IShaderPreviewDevice
    {
        private readonly IShaderPreviewDevice _inner = inner;
        private readonly HashSet<GpuGraphicsPipelineHandle> _depthOnlyPipelines = [];
        private bool _currentPassIsDepthOnly;

        public HashSet<PreviewVertexLayoutKind> CreatedPipelineLayouts { get; } = [];
        public int DepthOnlyDrawCount { get; private set; }
        public int SetVertexStreamsCount { get; private set; }

        public void ResetCounters()
        {
            DepthOnlyDrawCount = 0;
            SetVertexStreamsCount = 0;
        }

        public string BackendName => _inner.BackendName;
        public ShaderPreviewBackendKind BackendKind => _inner.BackendKind;
        public PreviewDeviceCapabilities Capabilities => _inner.Capabilities;
        public IDisposable EnterContextScope() => _inner.EnterContextScope();
        public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind kind, bool mutable = false, int structureStride = 0) =>
            _inner.CreateBuffer(initialData, kind, mutable, structureStride);
        public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data) => _inner.UpdateBuffer(buffer, data);
        public void DestroyBuffer(GpuBufferHandle buffer) => _inner.DestroyBuffer(buffer);
        public nint MapDynamicBuffer(GpuBufferHandle buffer, bool noOverwrite = false) => _inner.MapDynamicBuffer(buffer, noOverwrite);
        public void UnmapDynamicBuffer(GpuBufferHandle buffer) => _inner.UnmapDynamicBuffer(buffer);
        public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride) => _inner.CreateComputeBuffer(elementCount, elementStride);
        public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride) => _inner.CreateAppendBuffer(capacity, elementStride);
        public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default, ReadOnlySpan<PreviewTextureSubresource> subresources = default) =>
            _inner.CreateTexture(desc, initialData, subresources);
        public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0) =>
            _inner.UpdateTexture2D(texture, pixels, rowPitch, arraySlice, mipLevel);
        public void DestroyTexture(GpuTextureHandle texture) => _inner.DestroyTexture(texture);
        public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc) => _inner.CreateSampler(desc);
        public void DestroySampler(GpuSamplerHandle sampler) => _inner.DestroySampler(sampler);
        public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc)
        {
            var handle = _inner.CreateGraphicsPipeline(desc);
            CreatedPipelineLayouts.Add(desc.VertexLayout);
            if (desc.DepthOnly) _depthOnlyPipelines.Add(handle);
            return handle;
        }
        public void DestroyGraphicsPipeline(GpuGraphicsPipelineHandle pipeline)
        {
            _depthOnlyPipelines.Remove(pipeline);
            _inner.DestroyGraphicsPipeline(pipeline);
        }
        public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc) => _inner.CreateComputePipeline(desc);
        public void ClearBindings()
        {
            _currentPassIsDepthOnly = false;
            _inner.ClearBindings();
        }
        public void ClearFrame(GpuTextureHandle colorTarget, GpuTextureHandle depthTarget, int size, bool showBackgroundPattern, float background = 0.18f, float depthValue = 1f) =>
            _inner.ClearFrame(colorTarget, depthTarget, size, showBackgroundPattern, background, depthValue);
        public void ClearColor(GpuTextureHandle colorTarget, Vector4 color) => _inner.ClearColor(colorTarget, color);
        public void ClearColor(GpuTextureHandle colorTarget, Vector4 color, int arraySlice, int mipLevel = 0) => _inner.ClearColor(colorTarget, color, arraySlice, mipLevel);
        public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false) => _inner.ClearDepth(depthTarget, value, clearStencil);
        public void ClearComputeOutput(GpuComputeBufferHandle buffer) => _inner.ClearComputeOutput(buffer);
        public void ClearComputeOutput(GpuTextureHandle texture) => _inner.ClearComputeOutput(texture);
        public nint GetTextureSharedHandle(GpuTextureHandle handle) => _inner.GetTextureSharedHandle(handle);
        public bool AcquireSharedTexture(GpuTextureHandle handle, uint timeoutMs = 100) => _inner.AcquireSharedTexture(handle, timeoutMs);
        public void ReleaseSharedTexture(GpuTextureHandle handle) => _inner.ReleaseSharedTexture(handle);
        public void Flush() => _inner.Flush();
        public void SetRenderPass(PreviewRenderPassDesc pass)
        {
            _currentPassIsDepthOnly = _depthOnlyPipelines.Contains(pass.Pipeline);
            _inner.SetRenderPass(pass);
        }
        public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology) =>
            _inner.SetGeometry(vertexBuffer, indexBuffer, vertexStride, topology);
        public void SetVertexStreams(ReadOnlySpan<GpuVertexStreamBinding> streams, GpuBufferHandle indexBuffer)
        {
            SetVertexStreamsCount++;
            _inner.SetVertexStreams(streams, indexBuffer);
        }
        public void SetTopology(PreviewPrimitiveTopology topology) => _inner.SetTopology(topology);
        public void BindComputePipeline(GpuComputePipelineHandle pipeline) => _inner.BindComputePipeline(pipeline);
        public void SetConstantBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) => _inner.SetConstantBuffer(stage, slot, buffer);
        public void SetConstantBufferRange(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer, int byteOffset, int byteSize) =>
            _inner.SetConstantBufferRange(stage, slot, buffer, byteOffset, byteSize);
        public void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture) => _inner.SetTexture(stage, slot, texture);
        public void SetTextures(ShaderPreviewProgramKind stage, int startSlot, ReadOnlySpan<GpuTextureHandle> textures) =>
            _inner.SetTextures(stage, startSlot, textures);
        public void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler) => _inner.SetSampler(stage, slot, sampler);
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) => _inner.SetStructuredBuffer(stage, slot, buffer);
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer) => _inner.SetStructuredBuffer(stage, slot, buffer);
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer) => _inner.SetStructuredBuffer(stage, slot, buffer);
        public void SetComputeOutput(int slot, GpuComputeBufferHandle buffer) => _inner.SetComputeOutput(slot, buffer);
        public void SetComputeOutput(int slot, GpuTextureHandle texture) => _inner.SetComputeOutput(slot, texture);
        public void DrawIndexed(int indexCount, int startIndex = 0)
        {
            if (_currentPassIsDepthOnly) DepthOnlyDrawCount++;
            _inner.DrawIndexed(indexCount, startIndex);
        }
        public void DrawIndexedInstanced(int indexCount, int instanceCount, int startIndex = 0, int baseVertex = 0, int startInstance = 0)
        {
            if (_currentPassIsDepthOnly) DepthOnlyDrawCount++;
            _inner.DrawIndexedInstanced(indexCount, instanceCount, startIndex, baseVertex, startInstance);
        }
        public void DrawVertices(int vertexCount) => _inner.DrawVertices(vertexCount);
        public void DrawAppendPoints(GpuAppendBufferHandle appendBuffer) => _inner.DrawAppendPoints(appendBuffer);
        public void Dispatch(uint groupsX, uint groupsY, uint groupsZ) => _inner.Dispatch(groupsX, groupsY, groupsZ);
        public void CopyColor(GpuTextureHandle source, GpuTextureHandle destination, bool resolveMultisample) => _inner.CopyColor(source, destination, resolveMultisample);
        public void CopySubresource(GpuTextureHandle source, int sourceMip, int sourceSlice, GpuTextureHandle destination, int destinationMip, int destinationSlice) =>
            _inner.CopySubresource(source, sourceMip, sourceSlice, destination, destinationMip, destinationSlice);
        public void RequireMultisampling(PreviewTextureFormat format, int sampleCount) => _inner.RequireMultisampling(format, sampleCount);
        public void RequireVertexRenderTargetArrayIndex() => _inner.RequireVertexRenderTargetArrayIndex();
        public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format) => _inner.ReadPixels(source, width, height, format);
        public void Dispose() => _inner.Dispose();
    }

    [Fact]
    public void SynthesizedInstancing_DynamicIndexedCb_EnforcesBoundsProofAndExactMatrixFootprint()
    {
        const string vsHlsl = """
            cbuffer UnityPerFrame : register(b1) {
                float4x4 unity_MatrixVP;
            };
            cbuffer UnityPerDraw : register(b2) {
                float4x4 unity_ObjectToWorld : packoffset(c0);
                float4x4 unity_WorldToObject : packoffset(c4);
                float4 unity_WorldTransformParams : packoffset(c14);
            };
            struct VsIn { float4 pos : POSITION; float3 normal : NORMAL; };
            struct VsOut { float4 svPos : SV_POSITION; float idxVal : TEXCOORD0; };
            VsOut main(VsIn v) {
                VsOut o;
                float4 wp = mul(unity_ObjectToWorld, float4(v.pos.xyz, 1.0));
                o.svPos = mul(unity_MatrixVP, wp);
                o.idxVal = v.normal.x;
                return o;
            }
            """;

        const string psMaskedHlsl = """
            cbuffer UnityPerDraw : register(b2) {
                float4x4 unity_ObjectToWorld : packoffset(c0);
                float4x4 unity_WorldToObject : packoffset(c4);
                float4 unity_LightIndices[2] : packoffset(c12);
                float4 unity_WorldTransformParams : packoffset(c14);
            };
            struct PsIn { float4 svPos : SV_POSITION; float idxVal : TEXCOORD0; };
            float4 main(PsIn i) : SV_Target {
                uint li = ((uint)i.idxVal) & 1u;
                return unity_LightIndices[li] + unity_WorldTransformParams;
            }
            """;

        const string psUnboundedHlsl = """
            cbuffer UnityPerDraw : register(b2) {
                float4x4 unity_ObjectToWorld : packoffset(c0);
                float4x4 unity_WorldToObject : packoffset(c4);
                float4 unity_LightIndices[2] : packoffset(c12);
                float4 unity_WorldTransformParams : packoffset(c14);
            };
            struct PsIn { float4 svPos : SV_POSITION; float idxVal : TEXCOORD0; };
            float4 main(PsIn i) : SV_Target {
                uint li = (uint)i.idxVal;
                return unity_LightIndices[li] + unity_WorldTransformParams;
            }
            """;

        const string psOverWideHlsl = """
            cbuffer UnityPerDraw : register(b2) {
                float4x4 unity_ObjectToWorld : packoffset(c0);
                float4x4 unity_WorldToObject : packoffset(c4);
                float4 unity_LightIndices[2] : packoffset(c12);
                float4 unity_WorldTransformParams : packoffset(c14);
            };
            struct PsIn { float4 svPos : SV_POSITION; float idxVal : TEXCOORD0; };
            float4 main(PsIn i) : SV_Target {
                uint li = min((uint)i.idxVal, 2u);
                return unity_LightIndices[li] + unity_WorldTransformParams;
            }
            """;

        const string psReadSetHlsl = """
            cbuffer UnityPerDraw : register(b2) {
                float4x4 unity_ObjectToWorld : packoffset(c0);
                float4x4 unity_WorldToObject : packoffset(c4);
                float4 unity_LightIndices[2] : packoffset(c12);
                float4 unity_WorldTransformParams : packoffset(c14);
            };
            struct PsIn { float4 svPos : SV_POSITION; float idxVal : TEXCOORD0; };
            float4 main(PsIn i) : SV_Target {
                uint li = min((uint)i.idxVal, 1u);
                return unity_LightIndices[li];
            }
            """;

        var frameCb = new ShaderPreviewBuffer("UnityPerFrame", Slot: 1, Size: 64,
            [new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0)]);
        var perDrawVsCb = new ShaderPreviewBuffer("UnityPerDraw", Slot: 2, Size: 240,
        [
            new("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
            new("unity_WorldToObject", 0, 4, 4, true, 1, 64),
            new("unity_WorldTransformParams", 0, 1, 4, false, 1, 224)
        ]);
        var perDrawPsCb = new ShaderPreviewBuffer("UnityPerDraw", Slot: 2, Size: 240,
        [
            new("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
            new("unity_WorldToObject", 0, 4, 4, true, 1, 64),
            new("unity_LightIndices", 0, 1, 4, false, 2, 192),
            new("unity_WorldTransformParams", 0, 1, 4, false, 1, 224)
        ]);

        var vsStage = new ShaderPreviewStage(CompileHlsl(vsHlsl, "main", "vs_5_0"), [frameCb, perDrawVsCb], []);
        LegacyShaderPreviewPass MakePass(string name, byte[] psBytes, ShaderPreviewBuffer psCb) =>
            new(name, "UniversalForward", "UniversalForward", [],
                new ShaderPreviewState { Cull = ShaderPreviewCull.Back, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true },
                vsStage,
                new ShaderPreviewStage(psBytes, [psCb], []));

        var maskedPass = MakePass("Masked", CompileHlsl(psMaskedHlsl, "main", "ps_5_0"), perDrawPsCb);
        Assert.True(D3D11ShaderPreviewRenderer.SceneRenderer.TrySynthesizeInstancedPass(
            maskedPass, isSrp: true, isForwardBase: false, isForwardAdd: false, allowSoft: true, out _));

        var unboundedPass = MakePass("Unbounded", CompileHlsl(psUnboundedHlsl, "main", "ps_5_0"), perDrawPsCb);
        Assert.False(D3D11ShaderPreviewRenderer.SceneRenderer.TrySynthesizeInstancedPass(
            unboundedPass, isSrp: true, isForwardBase: false, isForwardAdd: false, allowSoft: true, out _));

        var overWidePass = MakePass("OverWide", CompileHlsl(psOverWideHlsl, "main", "ps_5_0"), perDrawPsCb);
        Assert.False(D3D11ShaderPreviewRenderer.SceneRenderer.TrySynthesizeInstancedPass(
            overWidePass, isSrp: true, isForwardBase: false, isForwardAdd: false, allowSoft: true, out _));

        // Non-square matrix footprint: column-major float3x4 occupies 4 vec4 registers (c12..c15)
        // and overlaps promoted unity_WorldTransformParams at c15; same for row-major float4x3.
        byte[] psMaskedBytes = CompileHlsl(psMaskedHlsl, "main", "ps_5_0");
        byte[] psStripped = StripDxbcChunk(psMaskedBytes, 0x46454452u); // "RDEF"
        var colMajor3x4OverlapCb = new ShaderPreviewBuffer("UnityPerDraw", Slot: 2, Size: 256,
        [
            new("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
            new("unity_WorldToObject", 0, 4, 4, true, 1, 64),
            new("NonSquareColMajor", 0, 3, 4, true, 1, 192) { IsRowMajor = false },
            new("unity_WorldTransformParams", 0, 1, 4, false, 1, 240)
        ]);
        Assert.False(D3D11ShaderPreviewRenderer.SceneRenderer.TrySynthesizeInstancedPass(
            MakePass("ColMajor3x4Overlap", psStripped, colMajor3x4OverlapCb),
            isSrp: true, isForwardBase: false, isForwardAdd: false, allowSoft: true, out _));

        var rowMajor4x3OverlapCb = new ShaderPreviewBuffer("UnityPerDraw", Slot: 2, Size: 256,
        [
            new("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
            new("unity_WorldToObject", 0, 4, 4, true, 1, 64),
            new("NonSquareRowMajor", 0, 4, 3, true, 1, 192) { IsRowMajor = true },
            new("unity_WorldTransformParams", 0, 1, 4, false, 1, 240)
        ]);
        Assert.False(D3D11ShaderPreviewRenderer.SceneRenderer.TrySynthesizeInstancedPass(
            MakePass("RowMajor4x3Overlap", psStripped, rowMajor4x3OverlapCb),
            isSrp: true, isForwardBase: false, isForwardAdd: false, allowSoft: true, out _));

        byte[] readSetBytes = CompileHlsl(psReadSetHlsl, "main", "ps_5_0");
        Assert.True(D3D11ShaderPreviewRenderer.SceneRenderer.TryCollectStageCbReadInfo(readSetBytes, out var readInfo));
        Assert.False(readInfo.IsSlotPotentiallyUnbounded(2));
        Assert.False(readInfo.IsRangeRead(2, 0, 3));
        Assert.False(readInfo.IsRangeRead(2, 4, 7));
        Assert.False(readInfo.IsRangeRead(2, 14, 14));
        Assert.True(readInfo.IsRangeRead(2, 12, 13));
    }

    [Fact]
    public void SynthesizedInstancing_UnityLightDataBoundedLoop_EmitsUminClampAndValidatesAcrossBackends()
    {
        const string vsHlsl = """
            cbuffer UnityPerFrame : register(b1) {
                float4x4 unity_MatrixVP;
            };
            cbuffer UnityPerDraw : register(b2) {
                float4x4 unity_ObjectToWorld : packoffset(c0);
                float4x4 unity_WorldToObject : packoffset(c4);
                float4 unity_WorldTransformParams : packoffset(c9);
            };
            struct VsIn { float4 pos : POSITION; float3 normal : NORMAL; };
            struct VsOut { float4 svPos : SV_POSITION; float3 wn : TEXCOORD0; };
            VsOut main(VsIn v) {
                VsOut o;
                float4 wp = mul(unity_ObjectToWorld, float4(v.pos.xyz, 1.0));
                o.svPos = mul(unity_MatrixVP, wp);
                o.wn = mul((float3x3)unity_ObjectToWorld, v.normal);
                return o;
            }
            """;

        const string psHlsl = """
            cbuffer UnityPerFrame : register(b0) {
                float4 _AdditionalLightsCount;
            };
            cbuffer UnityPerDraw : register(b2) {
                float4x4 unity_ObjectToWorld : packoffset(c0);
                float4x4 unity_WorldToObject : packoffset(c4);
                float4 unity_WorldTransformParams : packoffset(c9);
                float4 unity_LightData : packoffset(c11);
                float4 unity_LightIndices[2] : packoffset(c12);
            };
            struct PsIn { float4 svPos : SV_POSITION; float3 wn : TEXCOORD0; };
            float4 main(PsIn i) : SV_Target {
                int count = (int)min(_AdditionalLightsCount.x, unity_LightData.y);
                float acc = 0.0;
                [loop]
                for (int li = 0; li < count; li++) {
                    float idx = unity_LightIndices[(uint)li >> 2][(uint)li & 3u];
                    acc += idx * 0.1;
                }
                return float4(saturate(acc), 0.3, (unity_WorldTransformParams.w < 0.0) ? 0.4 : 0.8, 1.0);
            }
            """;

        var globalCb = new ShaderPreviewBuffer("$Globals", Slot: 0, Size: 16,
            [new ShaderPreviewParameter("_AdditionalLightsCount", 0, 1, 4, false, 1, 0)]);
        var frameCb = new ShaderPreviewBuffer("UnityPerFrame", Slot: 1, Size: 64,
            [new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0)]);
        var perDrawVsCb = new ShaderPreviewBuffer("UnityPerDraw", Slot: 2, Size: 160,
        [
            new("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
            new("unity_WorldToObject", 0, 4, 4, true, 1, 64),
            new("unity_WorldTransformParams", 0, 1, 4, false, 1, 144)
        ]);
        var perDrawPsCb = new ShaderPreviewBuffer("UnityPerDraw", Slot: 2, Size: 224,
        [
            new("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
            new("unity_WorldToObject", 0, 4, 4, true, 1, 64),
            new("unity_WorldTransformParams", 0, 1, 4, false, 1, 144),
            new("unity_LightData", 0, 1, 4, false, 1, 176),
            new("unity_LightIndices", 0, 1, 4, false, 2, 192)
        ]);

        var pass = new LegacyShaderPreviewPass("UrpLoop", "UniversalForward", "UniversalForward", [],
            new ShaderPreviewState { Cull = ShaderPreviewCull.Back, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true },
            new ShaderPreviewStage(CompileHlsl(vsHlsl, "main", "vs_5_0"), [frameCb, perDrawVsCb], []),
            new ShaderPreviewStage(CompileHlsl(psHlsl, "main", "ps_5_0"), [globalCb, perDrawPsCb], []));

        Assert.True(D3D11ShaderPreviewRenderer.SceneRenderer.TrySynthesizeInstancedPass(
            pass, isSrp: true, isForwardBase: false, isForwardAdd: false, allowSoft: true, out var synth));

        var parsedPs = DxbcParser.Parse(synth.Fragment.Bytecode);
        Assert.Contains(parsedPs.Instructions, static ins =>
            ins.Opcode == DxbcOpcode.UMin
            && ins.Operands.Length == 3
            && ins.Operands[2].Type == DxbcOperandType.Immediate32
            && ins.Operands[2].ImmediateValues.Length == 1
            && ins.Operands[2].ImmediateValues[0] == 1u);

        var glslProfile = new GlslTargetProfile(430, true, true, true, true, true, true);
        var glsl = DxbcToGlslTranslator.TranslateGraphics(
            new DxbcGraphicsTranslationRequest(synth.Vertex.Bytecode, synth.Fragment.Bytecode, glslProfile));
        Assert.NotNull(glsl.Vertex);
        Assert.NotNull(glsl.Fragment);

        byte[] vsSpv = VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(synth.Vertex.Bytecode), VulkanShaderTargetProfile.DefaultVulkan11);
        byte[] psSpv = VulkanDxbcToSpirVTranslator.Translate(parsedPs, VulkanShaderTargetProfile.DefaultVulkan11);
        Assert.True(SpirVExternalValidator.TryValidateWithSpirVVal(vsSpv, "vulkan1.1", out string? vsDiag, out bool vsAvail) && vsAvail, $"VS spirv-val failed: {vsDiag}");
        Assert.True(SpirVExternalValidator.TryValidateWithSpirVVal(psSpv, "vulkan1.1", out string? psDiag, out bool psAvail) && psAvail, $"PS spirv-val failed: {psDiag}");
    }

    [Fact]
    public void SynthesizedInstancing_ControlFlowSm51RelativeCbAndArrayStride_AreHandledConservatively()
    {
        const string vsHlsl = """
            cbuffer UnityPerFrame : register(b1) {
                float4x4 unity_MatrixVP;
            };
            cbuffer UnityPerDraw : register(b2) {
                float4x4 unity_ObjectToWorld : packoffset(c0);
                float4x4 unity_WorldToObject : packoffset(c4);
                float4 unity_WorldTransformParams : packoffset(c14);
            };
            struct VsIn { float4 pos : POSITION; float3 normal : NORMAL; };
            struct VsOut { float4 svPos : SV_POSITION; float idxVal : TEXCOORD0; };
            VsOut main(VsIn v) {
                VsOut o;
                float4 wp = mul(unity_ObjectToWorld, float4(v.pos.xyz, 1.0));
                o.svPos = mul(unity_MatrixVP, wp);
                o.idxVal = v.normal.x;
                return o;
            }
            """;

        const string psBaseHlsl = """
            cbuffer UnityPerDraw : register(b2) {
                float4x4 unity_ObjectToWorld : packoffset(c0);
                float4x4 unity_WorldToObject : packoffset(c4);
                float4 unity_LightIndices[2] : packoffset(c12);
                float4 unity_WorldTransformParams : packoffset(c14);
            };
            struct PsIn { float4 svPos : SV_POSITION; float idxVal : TEXCOORD0; };
            float4 main(PsIn i) : SV_Target {
                uint li = ((uint)i.idxVal) & 1u;
                return unity_LightIndices[li] + unity_WorldTransformParams;
            }
            """;

        var frameCb = new ShaderPreviewBuffer("UnityPerFrame", Slot: 1, Size: 64,
            [new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0)]);
        var perDrawVsCb = new ShaderPreviewBuffer("UnityPerDraw", Slot: 2, Size: 240,
        [
            new("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
            new("unity_WorldToObject", 0, 4, 4, true, 1, 64),
            new("unity_WorldTransformParams", 0, 1, 4, false, 1, 224)
        ]);
        var perDrawPsCb = new ShaderPreviewBuffer("UnityPerDraw", Slot: 2, Size: 240,
        [
            new("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
            new("unity_WorldToObject", 0, 4, 4, true, 1, 64),
            new("unity_LightIndices", 0, 1, 4, false, 2, 192),
            new("unity_WorldTransformParams", 0, 1, 4, false, 1, 224)
        ]);
        var vsStage = new ShaderPreviewStage(CompileHlsl(vsHlsl, "main", "vs_5_0"), [frameCb, perDrawVsCb], []);
        byte[] psBaseBytes = CompileHlsl(psBaseHlsl, "main", "ps_5_0");

        LegacyShaderPreviewPass MakePass(string name, byte[] psBytes) =>
            new(name, "UniversalForward", "UniversalForward", [],
                new ShaderPreviewState { Cull = ShaderPreviewCull.Back, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true },
                vsStage,
                new ShaderPreviewStage(psBytes, [perDrawPsCb], []));

        byte[] loopPs = RewritePsShexBody(psBaseBytes, tempCount: 4, versionToken: 0x00000050u,
        [
            DxbcOpcode.Mov | (8u << 24), 0x001000F2u, 0u, 0x00004002u, 0u, 0u, 0u, 0u,
            DxbcOpcode.Mov | (5u << 24), 0x00100012u, 2u, 0x0010100Au, 1u,
            DxbcOpcode.Loop | (1u << 24),
            DxbcOpcode.ULt | (7u << 24), 0x00100012u, 3u, 0x0010000Au, 2u, 0x00004001u, 2u,
            DxbcOpcode.BreakC | (3u << 24), 0x0010000Au, 3u,
            DxbcOpcode.Break | (1u << 24),
            DxbcOpcode.EndLoop | (1u << 24),
            DxbcOpcode.Mov | (8u << 24), 0x001000F2u, 0u, 0x06208E46u, 2u, 12u, 0x0010000Au, 2u,
            DxbcOpcode.Mov | (5u << 24), 0x001020F2u, 0u, 0x00100E46u, 0u,
            DxbcOpcode.Ret | (1u << 24)
        ]);
        var parsedLoop = DxbcParser.Parse(loopPs);
        Assert.Contains(parsedLoop.Instructions, static ins => ins.Opcode == DxbcOpcode.Loop);
        Assert.Contains(parsedLoop.Instructions, static ins => ins.Opcode == DxbcOpcode.BreakC);
        Assert.Contains(parsedLoop.Instructions, static ins => ins.Opcode == DxbcOpcode.Break);
        Assert.Contains(parsedLoop.Instructions, static ins => ins.Opcode == DxbcOpcode.EndLoop);
        Assert.True(D3D11ShaderPreviewRenderer.SceneRenderer.TryCollectStageCbReadInfo(loopPs, out var loopReadInfo));
        Assert.True(loopReadInfo.IsSlotPotentiallyUnbounded(2));
        Assert.False(D3D11ShaderPreviewRenderer.SceneRenderer.TrySynthesizeInstancedPass(
            MakePass("LoopBreakCPostRead", loopPs), isSrp: true, isForwardBase: false, isForwardAdd: false, allowSoft: true, out _));

        byte[] switchPs = RewritePsShexBody(psBaseBytes, tempCount: 4, versionToken: 0x00000050u,
        [
            DxbcOpcode.Mov | (8u << 24), 0x001000F2u, 0u, 0x00004002u, 0u, 0u, 0u, 0u,
            DxbcOpcode.Mov | (5u << 24), 0x00100012u, 1u, 0x0010100Au, 1u,
            DxbcOpcode.Mov | (5u << 24), 0x00100012u, 2u, 0x0010100Au, 1u,
            DxbcOpcode.Switch | (3u << 24), 0x0010000Au, 1u,
            DxbcOpcode.Case | (3u << 24), 0x00004001u, 0u,
            DxbcOpcode.ULt | (7u << 24), 0x00100012u, 3u, 0x0010000Au, 2u, 0x00004001u, 0u,
            DxbcOpcode.BreakC | (3u << 24), 0x0010000Au, 3u,
            DxbcOpcode.Break | (1u << 24),
            DxbcOpcode.Case | (3u << 24), 0x00004001u, 1u,
            DxbcOpcode.Mov | (8u << 24), 0x001000F2u, 0u, 0x06208E46u, 2u, 12u, 0x0010000Au, 2u,
            DxbcOpcode.Break | (1u << 24),
            DxbcOpcode.EndSwitch | (1u << 24),
            DxbcOpcode.Mov | (5u << 24), 0x001020F2u, 0u, 0x00100E46u, 0u,
            DxbcOpcode.Ret | (1u << 24)
        ]);
        var parsedSwitch = DxbcParser.Parse(switchPs);
        Assert.Contains(parsedSwitch.Instructions, static ins => ins.Opcode == DxbcOpcode.Switch);
        Assert.Contains(parsedSwitch.Instructions, static ins => ins.Opcode == DxbcOpcode.Case);
        Assert.Contains(parsedSwitch.Instructions, static ins => ins.Opcode == DxbcOpcode.EndSwitch);
        Assert.True(D3D11ShaderPreviewRenderer.SceneRenderer.TryCollectStageCbReadInfo(switchPs, out var switchReadInfo));
        Assert.True(switchReadInfo.IsSlotPotentiallyUnbounded(2));
        Assert.False(D3D11ShaderPreviewRenderer.SceneRenderer.TrySynthesizeInstancedPass(
            MakePass("SwitchDeadCaseThenDynamicRead", switchPs), isSrp: true, isForwardBase: false, isForwardAdd: false, allowSoft: true, out _));

        byte[] sm51Ps = RewritePsShexBody(psBaseBytes, tempCount: 4, versionToken: 0x00000051u,
        [
            DxbcOpcode.Mov | (8u << 24), 0x001020F2u, 0u, 0x00004002u, 0u, 0u, 0u, 0u,
            DxbcOpcode.Ret | (1u << 24)
        ]);
        Assert.False(D3D11ShaderPreviewRenderer.SceneRenderer.TryCollectStageCbReadInfo(sm51Ps, out _));
        Assert.False(D3D11ShaderPreviewRenderer.SceneRenderer.TrySynthesizeInstancedPass(
            MakePass("Sm51Rejected", sm51Ps), isSrp: true, isForwardBase: false, isForwardAdd: false, allowSoft: true, out _));

        byte[] relSlotPs = RewritePsShexBody(psBaseBytes, tempCount: 4, versionToken: 0x00000050u,
        [
            DxbcOpcode.Mov | (5u << 24), 0x00100012u, 2u, 0x0010100Au, 1u,
            DxbcOpcode.Mov | (7u << 24), 0x001000F2u, 0u, 0x00A08E46u, 0x0010000Au, 2u, 0u,
            DxbcOpcode.Mov | (5u << 24), 0x001020F2u, 0u, 0x00100E46u, 0u,
            DxbcOpcode.Ret | (1u << 24)
        ]);
        Assert.False(D3D11ShaderPreviewRenderer.SceneRenderer.TryCollectStageCbReadInfo(relSlotPs, out _));
        Assert.False(D3D11ShaderPreviewRenderer.SceneRenderer.TrySynthesizeInstancedPass(
            MakePass("RelativeCbSlotRejected", relSlotPs), isSrp: true, isForwardBase: false, isForwardAdd: false, allowSoft: true, out _));

        var byteRangeMethod = typeof(D3D11ShaderPreviewRenderer.SceneRenderer).GetMethod(
            "TryComputeParameterByteRange",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(byteRangeMethod);

        var stridedArray = new ShaderPreviewParameter("StridedVecs", 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 3, Offset: 0)
        {
            ElementStrideBytes = 32
        };
        object?[] okArgs = [stridedArray, 80, 0, 0L];
        Assert.True((bool)byteRangeMethod!.Invoke(null, okArgs)!);
        Assert.Equal(2, (int)okArgs[2]!);
        Assert.Equal(80L, (long)okArgs[3]!);

        object?[] tooSmallArgs = [stridedArray, 48, 0, 0L];
        Assert.False((bool)byteRangeMethod.Invoke(null, tooSmallArgs)!);

        var badStrideArray = stridedArray with { ElementStrideBytes = 8 };
        object?[] badStrideArgs = [badStrideArray, 80, 0, 0L];
        Assert.False((bool)byteRangeMethod.Invoke(null, badStrideArgs)!);
    }

    [Fact]
    public void ComputeInstancedBufferSliceBytes_RejectsNegativeOverflowAndOutOfBounds()
    {
        using var dev = new D3D11PreviewDevice();
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(dev);
        var srType = typeof(D3D11ShaderPreviewRenderer.SceneRenderer);
        var cbType = srType.GetNestedType("CompiledConstantBuffer", System.Reflection.BindingFlags.NonPublic)!;
        var arrayPlanType = srType.GetNestedType("CompiledInstancedArrayPlan", System.Reflection.BindingFlags.NonPublic)!;
        var countSlotType = srType.GetNestedType("DrawCallInstanceCountSlot", System.Reflection.BindingFlags.NonPublic)!;
        var fieldSlotType = srType.GetNestedType("InstancedFieldSlot", System.Reflection.BindingFlags.NonPublic)!;
        var freqType = srType.GetNestedType("BufferUpdateFrequency", System.Reflection.BindingFlags.NonPublic)!;
        var sliceMethod = srType.GetMethod("ComputeInstancedBufferSliceBytes", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

        object MakeArrayPlan(int baseOffset, int stride, int maxInstances)
        {
            var emptyFields = Array.CreateInstance(fieldSlotType, 0);
            return Activator.CreateInstance(arrayPlanType, baseOffset, stride, maxInstances, Array.Empty<byte>(), false, emptyFields)!;
        }

        object MakeCb(object[]? dynPlans, object? countSlot, int alignedSize)
        {
            var buffer = new ShaderPreviewBuffer("InstTest", Slot: 0, Size: 64, []);
            Array? dynArr = null;
            if (dynPlans != null)
            {
                dynArr = Array.CreateInstance(arrayPlanType, dynPlans.Length);
                for (int i = 0; i < dynPlans.Length; i++) dynArr.SetValue(dynPlans[i], i);
            }
            var freq = Enum.ToObject(freqType, 0);
            return Activator.CreateInstance(
                cbType,
                buffer,
                0,
                freq,
                false,
                default(GpuBufferHandle),
                null,
                null,
                null,
                null,
                null,
                false,
                false,
                false,
                null,
                null,
                null,
                null,
                dynArr,
                null,
                countSlot,
                alignedSize,
                0,
                4)!;
        }

        int InvokeExpectSuccess(object cb, int count) => (int)sliceMethod.Invoke(renderer, [cb, count])!;
        T InvokeExpectThrows<T>(object cb, int count) where T : Exception
        {
            var tie = Assert.Throws<System.Reflection.TargetInvocationException>(() => sliceMethod.Invoke(renderer, [cb, count]));
            return Assert.IsType<T>(tie.InnerException);
        }

        var validCb = MakeCb([MakeArrayPlan(baseOffset: 16, stride: 64, maxInstances: 4)], countSlot: null, alignedSize: 512);
        Assert.True(InvokeExpectSuccess(validCb, 4) >= 272);
        InvokeExpectThrows<ArgumentOutOfRangeException>(validCb, -1);
        InvokeExpectThrows<ArgumentOutOfRangeException>(validCb, 5);

        var negBaseCb = MakeCb([MakeArrayPlan(baseOffset: -16, stride: 64, maxInstances: 4)], countSlot: null, alignedSize: 512);
        InvokeExpectThrows<InvalidOperationException>(negBaseCb, 1);

        var zeroStrideCb = MakeCb([MakeArrayPlan(baseOffset: 0, stride: 0, maxInstances: 4)], countSlot: null, alignedSize: 512);
        InvokeExpectThrows<InvalidOperationException>(zeroStrideCb, 1);

        var mulOverflowCb = MakeCb([MakeArrayPlan(baseOffset: 16, stride: int.MaxValue / 2 + 10, maxInstances: 4)], countSlot: null, alignedSize: int.MaxValue);
        InvokeExpectThrows<OverflowException>(mulOverflowCb, 2);

        var addOverflowCb = MakeCb([MakeArrayPlan(baseOffset: int.MaxValue - 16, stride: 32, maxInstances: 4)], countSlot: null, alignedSize: int.MaxValue);
        InvokeExpectThrows<OverflowException>(addOverflowCb, 1);

        var negCountSlot = Activator.CreateInstance(countSlotType, -4, (byte)0)!;
        InvokeExpectThrows<InvalidOperationException>(MakeCb(null, negCountSlot, 512), 1);

        var overflowCountSlot = Activator.CreateInstance(countSlotType, int.MaxValue, (byte)0)!;
        InvokeExpectThrows<OverflowException>(MakeCb(null, overflowCountSlot, int.MaxValue), 1);
    }

    private static byte[] RewritePsShexBody(byte[] templateDxbc, uint tempCount, uint versionToken, uint[] bodyWords)
    {
        uint chunkCount = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(templateDxbc.AsSpan(28, 4));
        var chunks = new List<(uint FourCc, byte[] Payload)>();
        for (uint i = 0; i < chunkCount; i++)
        {
            int off = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(templateDxbc.AsSpan((int)(32 + i * 4), 4));
            uint fourCc = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(templateDxbc.AsSpan(off, 4));
            int size = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(templateDxbc.AsSpan(off + 4, 4));
            var payload = new byte[size];
            Buffer.BlockCopy(templateDxbc, off + 8, payload, 0, size);
            if (fourCc == 0x58454853u)
            {
                var shexWords = new List<uint> { versionToken, 0u };
                int wordCount = size / 4;
                int cursor = 2;
                while (cursor < wordCount)
                {
                    uint tok = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(cursor * 4, 4));
                    uint opcode = tok & 0x7FFu;
                    int len = opcode == DxbcOpcode.CustomData
                        ? (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan((cursor + 1) * 4, 4))
                        : (int)((tok >> 24) & 0x7Fu);
                    if (len <= 0 || cursor + len > wordCount) break;
                    if (!DxbcOpcode.IsDeclaration(opcode) && opcode != DxbcOpcode.CustomData) break;
                    if (opcode == DxbcOpcode.DclTemps)
                    {
                        shexWords.Add(DxbcOpcode.DclTemps | (2u << 24));
                        shexWords.Add(tempCount);
                    }
                    else
                    {
                        for (int w = 0; w < len; w++)
                        {
                            shexWords.Add(System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan((cursor + w) * 4, 4)));
                        }
                    }
                    cursor += len;
                }
                shexWords.AddRange(bodyWords);
                shexWords[1] = (uint)shexWords.Count;
                payload = new byte[shexWords.Count * 4];
                for (int w = 0; w < shexWords.Count; w++)
                {
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(w * 4, 4), shexWords[w]);
                }
            }
            chunks.Add((fourCc, payload));
        }

        int headerBytes = 32 + chunks.Count * 4;
        int totalBytes = headerBytes;
        for (int i = 0; i < chunks.Count; i++) totalBytes += 8 + chunks[i].Payload.Length;
        var outBytes = new byte[totalBytes];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(outBytes.AsSpan(0, 4), 0x43425844u);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(outBytes.AsSpan(20, 4), 1u);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(outBytes.AsSpan(24, 4), (uint)totalBytes);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(outBytes.AsSpan(28, 4), (uint)chunks.Count);
        int dst = headerBytes;
        for (int i = 0; i < chunks.Count; i++)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(outBytes.AsSpan(32 + i * 4, 4), (uint)dst);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(outBytes.AsSpan(dst, 4), chunks[i].FourCc);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(outBytes.AsSpan(dst + 4, 4), (uint)chunks[i].Payload.Length);
            Buffer.BlockCopy(chunks[i].Payload, 0, outBytes, dst + 8, chunks[i].Payload.Length);
            dst += 8 + chunks[i].Payload.Length;
        }
        UrpRenderPipelineProvider.ComputeDxbcChecksum(outBytes, outBytes.AsSpan(4, 16));
        return outBytes;
    }

    private static byte[] StripDxbcChunk(byte[] dxbc, uint dropFourCc)
    {
        uint chunkCount = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(dxbc.AsSpan(28, 4));
        var kept = new List<(uint FourCc, byte[] Payload)>();
        for (uint i = 0; i < chunkCount; i++)
        {
            int off = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(dxbc.AsSpan((int)(32 + i * 4), 4));
            uint fourCc = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(dxbc.AsSpan(off, 4));
            int size = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(dxbc.AsSpan(off + 4, 4));
            if (fourCc == dropFourCc) continue;
            var payload = new byte[size];
            Buffer.BlockCopy(dxbc, off + 8, payload, 0, size);
            kept.Add((fourCc, payload));
        }
        int headerBytes = 32 + kept.Count * 4;
        int totalBytes = headerBytes;
        for (int i = 0; i < kept.Count; i++) totalBytes += 8 + kept[i].Payload.Length;
        var outBytes = new byte[totalBytes];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(outBytes.AsSpan(0, 4), 0x43425844u);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(outBytes.AsSpan(20, 4), 1u);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(outBytes.AsSpan(24, 4), (uint)totalBytes);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(outBytes.AsSpan(28, 4), (uint)kept.Count);
        int cursor = headerBytes;
        for (int i = 0; i < kept.Count; i++)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(outBytes.AsSpan(32 + i * 4, 4), (uint)cursor);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(outBytes.AsSpan(cursor, 4), kept[i].FourCc);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(outBytes.AsSpan(cursor + 4, 4), (uint)kept[i].Payload.Length);
            Buffer.BlockCopy(kept[i].Payload, 0, outBytes, cursor + 8, kept[i].Payload.Length);
            cursor += 8 + kept[i].Payload.Length;
        }
        UrpRenderPipelineProvider.ComputeDxbcChecksum(outBytes, outBytes.AsSpan(4, 16));
        return outBytes;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint BlobGetBufferPointerDelegate(nint blob);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nuint BlobGetBufferSizeDelegate(nint blob);

    [DllImport("d3dcompiler_47.dll", CallingConvention = CallingConvention.Winapi)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int D3DCompile(
        byte[] pSrcData,
        nuint srcDataSize,
        [MarshalAs(UnmanagedType.LPStr)] string? pSourceName,
        nint pDefines,
        nint pInclude,
        [MarshalAs(UnmanagedType.LPStr)] string pEntrypoint,
        [MarshalAs(UnmanagedType.LPStr)] string pTarget,
        uint flags1,
        uint flags2,
        out nint ppCode,
        out nint ppErrorMsgs);

    private static byte[] CompileHlsl(string source, string entryPoint, string target)
    {
        byte[] srcBytes = Encoding.UTF8.GetBytes(source);
        nint codeBlob = 0;
        nint errBlob = 0;
        try
        {
            int hr = D3DCompile(srcBytes, (nuint)srcBytes.Length, "renderer_opt_coherence.hlsl", 0, 0, entryPoint, target, 1u << 15, 0, out codeBlob, out errBlob);
            if (hr < 0 || codeBlob == 0)
            {
                string err = errBlob != 0 ? Encoding.UTF8.GetString(ReadBlobBytes(errBlob)) : $"HRESULT 0x{hr:X8}";
                throw new InvalidOperationException($"HLSL compile failed ({target}/{entryPoint}): {err}");
            }
            return ReadBlobBytes(codeBlob);
        }
        finally
        {
            if (errBlob != 0) Marshal.Release(errBlob);
            if (codeBlob != 0) Marshal.Release(codeBlob);
        }
    }

    private static byte[] ReadBlobBytes(nint blob)
    {
        nint vtbl = Marshal.ReadIntPtr(blob);
        var getPtr = Marshal.GetDelegateForFunctionPointer<BlobGetBufferPointerDelegate>(Marshal.ReadIntPtr(vtbl, 3 * nint.Size));
        var getSize = Marshal.GetDelegateForFunctionPointer<BlobGetBufferSizeDelegate>(Marshal.ReadIntPtr(vtbl, 4 * nint.Size));
        nint data = getPtr(blob);
        int len = checked((int)getSize(blob));
        var result = new byte[len];
        Marshal.Copy(data, result, 0, len);
        return result;
    }
}
