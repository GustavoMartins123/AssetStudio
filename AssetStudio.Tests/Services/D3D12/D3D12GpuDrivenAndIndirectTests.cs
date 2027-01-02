#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Models;
using Xunit;
using Xunit.Abstractions;
using Device = AssetStudio.Avalonia.Services.D3D12PreviewDevice;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector2 = System.Numerics.Vector2;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests.Services.D3D12;

[Collection("ProjectCloseMemoryRelease")]
public sealed class D3D12GpuDrivenAndIndirectTests(ITestOutputHelper output)
{
    private static readonly byte[] NonInstVsDxbc = Convert.FromBase64String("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");
    private static readonly byte[] InstVsDxbc = Convert.FromBase64String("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");
    private static readonly byte[] InstPsDxbc = Convert.FromBase64String("RFhCQ55UwuiJyiwaoYPpdh52I54BAAAACAIAAAUAAAA0AAAAoAAAAPQAAAAoAQAAbAEAAFJERUZkAAAAAAAAAAAAAAAAAAAAPAAAAAAF//8AgQAAPAAAAFJEMTE8AAAAGAAAACAAAAAoAAAAJAAAAAwAAAAAAAAATWljcm9zb2Z0IChSKSBITFNMIFNoYWRlciBDb21waWxlciAxMC4xAElTR05MAAAAAgAAAAgAAAA4AAAAAAAAAAEAAAADAAAAAAAAAA8AAABEAAAAAAAAAAAAAAADAAAAAQAAAA8PAABTVl9QT1NJVElPTgBDT0xPUgCrq09TR04sAAAAAQAAAAgAAAAgAAAAAAAAAAAAAAADAAAAAAAAAA8AAABTVl9UQVJHRVQAq6tTSEVYPAAAAFAAAAAPAAAAaggAAWIQAAPyEBAAAQAAAGUAAAPyIBAAAAAAADYAAAXyIBAAAAAAAEYeEAABAAAAPgAAAVNUQVSUAAAAAgAAAAAAAAAAAAAAAgAAAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA==");

    private static IDisposable PushEnv(params (string Name, string? Value)[] pairs) => new EnvScope(pairs);

    private sealed class EnvScope : IDisposable
    {
        private readonly (string Name, string? Previous)[] _saved;

        public EnvScope((string Name, string? Value)[] pairs)
        {
            _saved = new (string, string?)[pairs.Length];
            for (int i = 0; i < pairs.Length; i++)
            {
                _saved[i] = (pairs[i].Name, Environment.GetEnvironmentVariable(pairs[i].Name));
                Environment.SetEnvironmentVariable(pairs[i].Name, pairs[i].Value);
            }
        }

        public void Dispose()
        {
            for (int i = _saved.Length - 1; i >= 0; i--)
            {
                Environment.SetEnvironmentVariable(_saved[i].Name, _saved[i].Previous);
            }
        }
    }

    public static IEnumerable<object[]> HiZOddNpotCases()
    {
        foreach (bool software in D3D12TestExecutors.Executors)
        {
            yield return [333, 217, true, software];
            yield return [333, 217, false, software];
        }
    }

    private static void VerifyDxcUnavailableFallback(bool software)
    {
        Assert.Throws<NotSupportedException>(() =>
            D3D12ShaderCompiler.Compile(
                "[numthreads(1,1,1)] void main() {}",
                "main",
                ShaderPreviewProgramKind.Compute,
                0x60,
                CancellationToken.None));
        using var probe = new Device(forceSoftware: software);
        Assert.False(probe.CanCompileGpuDrivenShaders);
        Assert.False(probe.CanCompileBindlessShaders);
        probe.ValidateMessages();
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void SceneRenderer_D3D12FallbackBindlessMdi_ExecutesExecuteIndirectWithVisualParityAndTelemetry(bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            return;
        }
        if (!D3D12ShaderCompiler.IsAvailable)
        {
            VerifyDxcUnavailableFallback(software);
            return;
        }

        const int width = 160;
        const int height = 120;
        const int matCount = 12;
        const int submeshCount = 8;
        const int drawCount = 96;

        var scene = BuildMultiMaterialFallbackScene(width, height, matCount, submeshCount, drawCount, includeExtended: true);
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            RequireCpuReadback = true,
            ReuseReadbackBuffer = true,
            EnableGpuOcclusionCulling = false
        };

        byte[] directPixels;
        int directDrawCalls;
        using (PushEnv(("ASSETSTUDIO_D3D12_MDI", "0"), ("ASSETSTUDIO_D3D12_GPU_DRIVEN", "0")))
        using (var d3d12Direct = new Device(forceSoftware: software))
        using (var srDirect = new ShaderPreviewRenderer.SceneRenderer(d3d12Direct))
        {
            Assert.False(d3d12Direct.Capabilities.SupportsMultiDrawIndirect);
            Assert.False(srDirect.UsesMultiDrawIndirect);
            scene.Upload(srDirect);
            var frame = srDirect.Render(scene.Draws, scene.View, scene.Proj, scene.Eye, width, height, 0f, CancellationToken.None, opts, null, scene.Near, scene.Far);
            directPixels = frame.RgbaPixels.ToArray();
            directDrawCalls = srDirect.LastFrameDrawCallCount;
            Assert.Equal(0, srDirect.LastFrameMdiCallCount);
            Assert.Equal(0L, d3d12Direct.MultiDrawIndirectCalls);
            Assert.Equal(drawCount, frame.RenderedItemIndices.Count);
            d3d12Direct.ValidateMessages();
        }

        byte[] mdiPixels;
        using (PushEnv(("ASSETSTUDIO_D3D12_MDI", "1"), ("ASSETSTUDIO_D3D12_GPU_DRIVEN", "1")))
        using (var d3d12Mdi = new Device(forceSoftware: software))
        using (var srMdi = new ShaderPreviewRenderer.SceneRenderer(d3d12Mdi))
        {
            Assert.True(d3d12Mdi.Capabilities.SupportsMultiDrawIndirect);
            Assert.True(d3d12Mdi.Capabilities.SupportsBufferRangeUpdate);
            Assert.True(srMdi.UsesFallbackMdi);
            scene.Upload(srMdi);

            srMdi.Render(scene.Draws, scene.View, scene.Proj, scene.Eye, width, height, 0f, CancellationToken.None, opts, null, scene.Near, scene.Far);
            d3d12Mdi.ValidateMessages();
            var beforeSnap = d3d12Mdi.CaptureTelemetrySnapshot();
            var frame = srMdi.Render(scene.Draws, scene.View, scene.Proj, scene.Eye, width, height, 0f, CancellationToken.None, opts, null, scene.Near, scene.Far);
            var afterSnap = d3d12Mdi.CaptureTelemetrySnapshot();
            d3d12Mdi.ValidateMessages();
            mdiPixels = frame.RgbaPixels.ToArray();

            long mdiCallsDelta = afterSnap.MultiDrawIndirectCalls - beforeSnap.MultiDrawIndirectCalls;
            long indirectCmdsDelta = afterSnap.IndirectCommandsExecuted - beforeSnap.IndirectCommandsExecuted;
            output.WriteLine($"D3D12 Fallback MDI (software={software}): srDraws={srMdi.LastFrameDrawCallCount} (direct={directDrawCalls}), mdiCalls={mdiCallsDelta}, cmds={indirectCmdsDelta}, bindlessSlots={afterSnap.BindlessActiveViewSlots}, rootCbv={afterSnap.RootCbvCalls - beforeSnap.RootCbvCalls}");

            Assert.True(mdiCallsDelta > 0, $"Expected D3D12 ExecuteIndirect MDI calls > 0, got {mdiCallsDelta}.");
            Assert.True(indirectCmdsDelta >= submeshCount, $"Expected indirect commands >= {submeshCount}, got {indirectCmdsDelta}.");
            Assert.True(srMdi.LastFrameMdiCallCount > 0);
            Assert.Equal(drawCount, srMdi.LastFrameMdiDrawCount);
            Assert.True(srMdi.LastFrameDrawCallCount < directDrawCalls, $"Expected MDI draws ({srMdi.LastFrameDrawCallCount}) < direct ({directDrawCalls}).");
            Assert.Equal(drawCount, frame.RenderedItemIndices.Count);
            for (int i = 0; i < drawCount; i++)
            {
                Assert.Contains(i, frame.RenderedItemIndices);
            }

            if (d3d12Mdi.BindlessEnabled)
            {
                Assert.True(srMdi.LastFrameBindlessActive, "Expected D3D12 SM 6.6 Bindless Fallback PBR MDI active.");
                Assert.True(afterSnap.BindlessActiveViewSlots > 0, "Expected active global bindless view slots > 0.");
            }
            Assert.True(afterSnap.RootCbvCalls > 0);
            d3d12Mdi.ValidateMessages();
        }

        var (maeDirect, maxDirect) = ComparePixels(mdiPixels, directPixels);
        output.WriteLine($"D3D12 MDI vs D3D12 Direct (software={software}): MAE={maeDirect:F4}, maxDiff={maxDirect}");
        Assert.True(maeDirect <= 0.5, $"Expected D3D12 MDI vs direct MAE <= 0.5, got {maeDirect:F4}.");
        Assert.True(maxDirect <= 8, $"Expected D3D12 MDI vs direct maxDiff <= 8, got {maxDirect}.");

        using (var d3d11 = new D3D11PreviewDevice(preferredAdapterLuid: null, singleThreaded: false, forceSoftware: software))
        using (var srD3d11 = new ShaderPreviewRenderer.SceneRenderer(d3d11))
        {
            scene.Upload(srD3d11);
            var dx11Frame = srD3d11.Render(scene.Draws, scene.View, scene.Proj, scene.Eye, width, height, 0f, CancellationToken.None, opts, null, scene.Near, scene.Far);
            var (maeDx11, maxDx11) = ComparePixels(mdiPixels, dx11Frame.RgbaPixels.ToArray());
            output.WriteLine($"D3D12 MDI vs D3D11 (software={software}): MAE={maeDx11:F4}, maxDiff={maxDx11}");
            Assert.True(maeDx11 <= 1.0, $"Expected D3D12 MDI vs D3D11 MAE <= 1.0, got {maeDx11:F4}.");
            Assert.True(maxDx11 <= 16, $"Expected D3D12 MDI vs D3D11 maxDiff <= 16, got {maxDx11}.");
        }
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void SceneRenderer_D3D12SingleCommandDirectDrawBypass_AvoidsExecuteIndirectWithExactParity(bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            return;
        }
        if (!D3D12ShaderCompiler.IsAvailable)
        {
            VerifyDxcUnavailableFallback(software);
            return;
        }

        const int width = 128;
        const int height = 96;
        const int matCount = 12;
        const int drawCount = 20;

        var (s0, s1, indices, slices) = BuildSharedProceduralSubmeshes(1, baseMeshKey: 200);
        var textures = new ShaderPreviewTexture[matCount];
        for (int m = 0; m < matCount; m++)
        {
            textures[m] = CreateCheckerTexture(16, 16, m + 19);
        }

        var draws = new Scene3DShaderDraw[drawCount];
        for (int i = 0; i < drawCount; i++)
        {
            float wx = (i % 6 - 2.5f) * 1.1f;
            float wy = (i / 6 - 1.5f) * 1.1f;
            var world = NumericsMatrix4x4.CreateScale(0.35f) * NumericsMatrix4x4.CreateTranslation(wx, wy, 0f);
            draws[i] = new Scene3DShaderDraw(
                ItemIndex: i,
                MaterialKey: 1 + (i % matCount),
                MeshKey: 200,
                WorldUnity: world,
                ViewDepth: 10f,
                IsFallbackPbr: true,
                CastShadows: 0,
                ReceiveShadows: 0,
                WorldCenterUnity: new NumericsVector3(wx, wy, 0f),
                WorldBoundsExtentUnity: new NumericsVector3(0.4f, 0.4f, 0.4f));
        }

        var (view, proj, eye) = CreateSceneCamera(new NumericsVector3(0f, 0f, 10f), 0f, MathF.PI, (float)width / height, 0.2f, 100f);
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            RequireCpuReadback = true,
            EnableGpuOcclusionCulling = false
        };

        void UploadScene(ShaderPreviewRenderer.SceneRenderer renderer)
        {
            renderer.AddSharedVertexMeshSlices(s0, s1, null, indices, slices);
            for (int m = 0; m < matCount; m++)
            {
                renderer.UploadFallbackSceneTexture(m, textures[m], srgb: true);
                renderer.SetFallbackMaterial(m + 1, new FallbackPbrMaterialData(
                    BaseColorLinear: new NumericsVector4(0.3f + 0.08f * m, 0.85f - 0.07f * m, 0.4f + 0.05f * (m % 4), 1f),
                    EmissionColorLinear: NumericsVector4.Zero,
                    UvScaleOffset: new NumericsVector4(1f, 1f, 0f, 0f),
                    Metallic: 0.1f,
                    Smoothness: 0.5f,
                    BaseMapTextureIndex: m));
            }
        }

        byte[] directRefPixels;
        using (PushEnv(("ASSETSTUDIO_D3D12_MDI", "0")))
        using (var d3dDirect = new Device(forceSoftware: software))
        using (var srDirect = new ShaderPreviewRenderer.SceneRenderer(d3dDirect))
        {
            UploadScene(srDirect);
            directRefPixels = srDirect.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, null, 0.2f, 100f).RgbaPixels.ToArray();
            d3dDirect.ValidateMessages();
        }

        using (PushEnv(("ASSETSTUDIO_D3D12_MDI", "1")))
        using (var d3dBypass = new Device(forceSoftware: software))
        using (var srBypass = new ShaderPreviewRenderer.SceneRenderer(d3dBypass))
        {
            UploadScene(srBypass);
            srBypass.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, null, 0.2f, 100f);
            d3dBypass.ValidateMessages();
            long mdiBefore = d3dBypass.MultiDrawIndirectCalls;
            long directBefore = d3dBypass.DirectDrawCalls;
            var frame = srBypass.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, null, 0.2f, 100f);
            d3dBypass.ValidateMessages();
            long mdiDelta = d3dBypass.MultiDrawIndirectCalls - mdiBefore;
            long directDelta = d3dBypass.DirectDrawCalls - directBefore;

            output.WriteLine($"D3D12 Single-Command Bypass (software={software}): bypassCount={srBypass.LastFrameDirectDrawBypassCount}, mdiDelta={mdiDelta}, directDelta={directDelta}, bindlessEnabled={d3dBypass.BindlessEnabled}, bindlessActive={srBypass.LastFrameBindlessActive}");
            Assert.Equal(0L, mdiDelta);
            Assert.True(directDelta > 0);
            if (d3dBypass.BindlessEnabled)
            {
                Assert.True(srBypass.LastFrameDirectDrawBypassCount > 0, "Expected single-command batch to bypass ExecuteIndirect.");
                Assert.True(srBypass.LastFrameBindlessActive);
            }
            else
            {
                Assert.False(srBypass.LastFrameBindlessActive);
            }

            byte[] bypassPixels = frame.RgbaPixels.ToArray();
            var (mae, maxDiff) = ComparePixels(bypassPixels, directRefPixels);
            if (mae > 0.5 || maxDiff > 8)
            {
                int worstIdx = 0;
                int worstDiff = -1;
                for (int p = 0; p + 3 < bypassPixels.Length && p + 3 < directRefPixels.Length; p += 4)
                {
                    int d = Math.Max(Math.Max(Math.Abs(bypassPixels[p] - directRefPixels[p]), Math.Abs(bypassPixels[p + 1] - directRefPixels[p + 1])),
                        Math.Max(Math.Abs(bypassPixels[p + 2] - directRefPixels[p + 2]), Math.Abs(bypassPixels[p + 3] - directRefPixels[p + 3])));
                    if (d > worstDiff)
                    {
                        worstDiff = d;
                        worstIdx = p;
                    }
                }
                int px = (worstIdx / 4) % width;
                int py = (worstIdx / 4) / width;
                Assert.Fail($"Single-command bypass parity failed: MAE={mae:F4}, maxDiff={maxDiff}, worst@({px},{py}) actual=({bypassPixels[worstIdx]},{bypassPixels[worstIdx + 1]},{bypassPixels[worstIdx + 2]},{bypassPixels[worstIdx + 3]}) ref=({directRefPixels[worstIdx]},{directRefPixels[worstIdx + 1]},{directRefPixels[worstIdx + 2]},{directRefPixels[worstIdx + 3]}).");
            }
            d3dBypass.ValidateMessages();
        }
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void SceneRenderer_D3D12RealInstancedAndShadowCasterMdi_MatchesDirectAndD3D11(bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            return;
        }

        Assert.True(D3D12GpuDrivenShaders.TryPatchDxbcInstanceIdToVertexInput(InstVsDxbc, out var patchedVs));
        Assert.True(patchedVs.Length > 32);

        const int width = 160;
        const int height = 120;
        const int submeshCount = 8;
        const int instancesPerSubmesh = 6;

        var (s0, s1, indices, slices) = BuildSharedProceduralSubmeshes(submeshCount, baseMeshKey: 500);
        var instMat = BuildPrecompiledInstancedMaterialWithShadowCaster();

        var draws = new List<Scene3DShaderDraw>(submeshCount * instancesPerSubmesh);
        int idx = 0;
        for (int sm = 0; sm < submeshCount; sm++)
        {
            for (int j = 0; j < instancesPerSubmesh; j++)
            {
                int gx = idx % 8;
                int gy = idx / 8;
                float wx = (gx - 3.5f) * 1.35f;
                float wy = (gy - 2.5f) * 1.25f;
                float wz = (sm % 3) * 0.8f;
                var world = NumericsMatrix4x4.CreateScale(0.42f) * NumericsMatrix4x4.CreateTranslation(wx, wy, wz);
                draws.Add(new Scene3DShaderDraw(
                    ItemIndex: idx++,
                    MaterialKey: 1,
                    MeshKey: 500 + sm,
                    WorldUnity: world,
                    ViewDepth: wz + 14f,
                    IsFallbackPbr: false,
                    CastShadows: 1,
                    ReceiveShadows: 1,
                    WorldCenterUnity: new NumericsVector3(wx, wy, wz),
                    WorldBoundsExtentUnity: new NumericsVector3(0.5f, 0.5f, 0.5f)));
            }
        }

        var (view, proj, eye) = CreateSceneCamera(new NumericsVector3(0f, 0f, 14f), 0f, MathF.PI, (float)width / height, 0.2f, 100f);
        var sun = new Scene3DLightInfo("Sun", LightType.Directional, new NumericsVector3(0.3f, -0.8f, -0.5f), NumericsVector3.One, 1.5f, 0f, true,
            DirectionRH: NumericsVector3.Normalize(new NumericsVector3(0.3f, -0.8f, -0.5f)), ShadowType: 2, IsSun: true);
        var lighting = new Scene3DEffectiveLighting(
            KeyLightDirection: NumericsVector3.Normalize(new NumericsVector3(-0.3f, 0.8f, 0.5f)),
            KeyLightColor: new NumericsVector3(1.5f),
            FillLightDirection: NumericsVector3.UnitY,
            FillLightColor: NumericsVector3.Zero,
            AmbientColor: new NumericsVector3(0.1f),
            UsingSceneLights: true,
            SummaryText: "Directional Sun")
        {
            MainLightInfo = sun,
            UseSceneLights = true
        };

        var opts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = true,
            EnableSkybox = false,
            EnableFog = false,
            RequireCpuReadback = true,
            EnableGpuOcclusionCulling = false
        };

        byte[] directPixels;
        int directDraws;
        using (PushEnv(("ASSETSTUDIO_D3D12_MDI", "0")))
        using (var d3dDirect = new Device(forceSoftware: software))
        using (var srDirect = new ShaderPreviewRenderer.SceneRenderer(d3dDirect))
        {
            srDirect.ForceDisableShadowCache = true;
            srDirect.AddSharedVertexMeshSlices(s0, s1, null, indices, slices);
            srDirect.AddMaterial(1, instMat);
            directPixels = srDirect.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, lighting, 0.2f, 100f).RgbaPixels.ToArray();
            directDraws = srDirect.LastFrameDrawCallCount;
            Assert.Equal(0L, d3dDirect.MultiDrawIndirectCalls);
            d3dDirect.ValidateMessages();
        }

        byte[] mdiPixels;
        using (PushEnv(("ASSETSTUDIO_D3D12_MDI", "1")))
        using (var d3dMdi = new Device(forceSoftware: software))
        using (var srMdi = new ShaderPreviewRenderer.SceneRenderer(d3dMdi))
        {
            srMdi.ForceDisableShadowCache = true;
            srMdi.AddSharedVertexMeshSlices(s0, s1, null, indices, slices);
            srMdi.AddMaterial(1, instMat);
            srMdi.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, lighting, 0.2f, 100f);
            long mdiBefore = d3dMdi.MultiDrawIndirectCalls;
            long cmdsBefore = d3dMdi.IndirectCommandsExecuted;
            var frame = srMdi.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, lighting, 0.2f, 100f);
            mdiPixels = frame.RgbaPixels.ToArray();

            long mdiDelta = d3dMdi.MultiDrawIndirectCalls - mdiBefore;
            long cmdsDelta = d3dMdi.IndirectCommandsExecuted - cmdsBefore;
            output.WriteLine($"D3D12 Real+Shadow MDI (software={software}): srDraws={srMdi.LastFrameDrawCallCount} (direct={directDraws}), mdiCalls={mdiDelta}, cmds={cmdsDelta}");

            Assert.True(mdiDelta >= 2, $"Expected >= 2 real MDI calls (shadow caster + color pass), got {mdiDelta}.");
            Assert.True(cmdsDelta >= submeshCount * 2, $"Expected >= {submeshCount * 2} indirect commands across shadow+color, got {cmdsDelta}.");
            Assert.True(srMdi.LastFrameDrawCallCount < directDraws);
            Assert.Equal(draws.Count, frame.RenderedItemIndices.Count);
            d3dMdi.ValidateMessages();
        }

        var (mae, maxDiff) = ComparePixels(mdiPixels, directPixels);
        Assert.Equal(0, maxDiff);
        Assert.Equal(0.0, mae);
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void SceneRenderer_D3D12PersistentSceneBuffer_IncrementalDirtyRangeUpdateMatchesFullRebuildBitForBit(bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            return;
        }
        if (!D3D12ShaderCompiler.IsAvailable)
        {
            VerifyDxcUnavailableFallback(software);
            return;
        }

        const int width = 160;
        const int height = 120;
        const int matCount = 8;
        const int submeshCount = 6;
        const int drawCount = 120;

        var scene = BuildMultiMaterialFallbackScene(width, height, matCount, submeshCount, drawCount, includeExtended: false);
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            RequireCpuReadback = true,
            EnableGpuOcclusionCulling = false
        };

        var mutableDraws = scene.Draws.ToArray();
        using var d3d12 = new Device(forceSoftware: software);
        using var sr = new ShaderPreviewRenderer.SceneRenderer(d3d12);
        scene.Upload(sr);

        // Cold build populates persistent GPU-resident scene buffers.
        sr.Render(mutableDraws, scene.View, scene.Proj, scene.Eye, width, height, 0f, CancellationToken.None, opts, null, scene.Near, scene.Far, drawListRevision: 1);
        long fullSceneBytes = sr.LastFramePersistentSceneFullBytes;
        Assert.True(fullSceneBytes > 0, "Expected persistent GPU-resident scene buffer to commit.");

        // Orbit / ViewDepth-only update requires zero buffer uploads.
        for (int i = 0; i < mutableDraws.Length; i++)
        {
            mutableDraws[i] = mutableDraws[i] with { ViewDepth = mutableDraws[i].ViewDepth + 0.5f };
        }
        sr.Render(mutableDraws, scene.View, scene.Proj, scene.Eye, width, height, 0.016f, CancellationToken.None, opts, null, scene.Near, scene.Far, drawListRevision: 2);
        Assert.True(sr.LastFramePersistentSceneHit, "Expected persistent scene cache hit on ViewDepth-only update.");
        Assert.Equal(0L, sr.LastFramePersistentSceneUploadBytes);

        // Move only 4 of 120 objects and verify incremental dirty-range upload << full scene bytes.
        int[] movedIndices = [3, 4, 57, 102];
        for (int m = 0; m < movedIndices.Length; m++)
        {
            int idx = movedIndices[m];
            var d = mutableDraws[idx];
            var shiftedCenter = d.WorldCenterUnity + new NumericsVector3(0.35f, -0.25f, 0.4f);
            var shiftedWorld = NumericsMatrix4x4.CreateScale(0.45f)
                * NumericsMatrix4x4.CreateRotationY(0.6f + m * 0.3f)
                * NumericsMatrix4x4.CreateTranslation(shiftedCenter);
            mutableDraws[idx] = d with
            {
                WorldUnity = shiftedWorld,
                WorldCenterUnity = shiftedCenter
            };
        }

        var incrementalFrame = sr.Render(mutableDraws, scene.View, scene.Proj, scene.Eye, width, height, 0.032f, CancellationToken.None, opts, null, scene.Near, scene.Far, drawListRevision: 3);
        byte[] incrementalPixels = incrementalFrame.RgbaPixels.ToArray();

        output.WriteLine($"D3D12 Persistent Incremental (software={software}): hit={sr.LastFramePersistentSceneHit}, inc={sr.LastFramePersistentSceneIncrementalUpdate}, dirtyDraws={sr.LastFramePersistentSceneDirtyDraws}, dirtyRanges={sr.LastFramePersistentSceneDirtyRanges}, uploadBytes={sr.LastFramePersistentSceneUploadBytes}/{sr.LastFramePersistentSceneFullBytes}");
        Assert.True(sr.LastFramePersistentSceneHit);
        Assert.True(sr.LastFramePersistentSceneIncrementalUpdate);
        Assert.Equal(movedIndices.Length, sr.LastFramePersistentSceneDirtyDraws);
        Assert.True(sr.LastFramePersistentSceneDirtyRanges >= 1 && sr.LastFramePersistentSceneDirtyRanges <= movedIndices.Length);
        Assert.True(sr.LastFramePersistentSceneUploadBytes > 0);
        Assert.True(sr.LastFramePersistentSceneUploadBytes * 8 < sr.LastFramePersistentSceneFullBytes,
            $"Expected incremental upload ({sr.LastFramePersistentSceneUploadBytes} B) << full scene ({sr.LastFramePersistentSceneFullBytes} B).");
        d3d12.ValidateMessages();

        // Compare bit-for-bit against a brand-new full-rebuild renderer on the exact same moved scene.
        byte[] fullRebuildPixels;
        using (var d3dFresh = new Device(forceSoftware: software))
        using (var srFresh = new ShaderPreviewRenderer.SceneRenderer(d3dFresh))
        {
            scene.Upload(srFresh);
            fullRebuildPixels = srFresh.Render(mutableDraws, scene.View, scene.Proj, scene.Eye, width, height, 0.032f, CancellationToken.None, opts, null, scene.Near, scene.Far).RgbaPixels.ToArray();
            d3dFresh.ValidateMessages();
        }

        var (mae, maxDiff) = ComparePixels(incrementalPixels, fullRebuildPixels);
        Assert.Equal(0, maxDiff);
        Assert.Equal(0.0, mae);
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void D3D12GpuDrawCompactionShader_WaveOpsAndSharedFallback_PreserveExactCommandsAndObjectIndices(bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            return;
        }
        if (!D3D12ShaderCompiler.IsAvailable)
        {
            VerifyDxcUnavailableFallback(software);
            return;
        }

        using var device = new Device(forceSoftware: software);
        const int drawCount = 257;
        const int cmdStrideUInts = D3D12GpuDrivenShaders.FallbackMdiCommandUIntStride;

        var templateWords = new uint[drawCount * cmdStrideUInts];
        var visStates = new uint[drawCount];
        var expectedVisibleDrawBases = new List<uint>();

        for (int i = 0; i < drawCount; i++)
        {
            bool visible = (i % 3 == 0) || (i % 17 == 1);
            visStates[i] = visible ? 1u : 2u;
            uint drawBase = (uint)(1000 + i);
            int w = i * cmdStrideUInts;
            templateWords[w + 0] = drawBase;
            templateWords[w + 1] = 36u + (uint)(i % 5) * 6u;
            templateWords[w + 2] = 1u;
            templateWords[w + 3] = (uint)(i * 36);
            templateWords[w + 4] = 0u;
            templateWords[w + 5] = 0u;
            if (visible)
            {
                expectedVisibleDrawBases.Add(drawBase);
            }
        }

        var templateBuf = device.CreateBuffer(MemoryMarshal.AsBytes(templateWords.AsSpan()), PreviewBufferKind.StructuredShaderResource, structureStride: sizeof(uint));
        var visBuf = device.CreateBuffer(MemoryMarshal.AsBytes(visStates.AsSpan()), PreviewBufferKind.StructuredShaderResource, structureStride: sizeof(uint));
        var outCmdsBuf = device.CreateComputeBuffer(drawCount * cmdStrideUInts, sizeof(uint));
        var countsBuf = device.CreateComputeBuffer(4, sizeof(uint));

        bool[] modes = device.Hardware.WaveOps == true ? [true, false] : [false];
        foreach (bool useWaveOps in modes)
        {
            byte[] csDxil = D3D12GpuDrivenShaders.CompileCompactVisibleIndirectDrawsCs(device.ShaderModel, useWaveOps, CancellationToken.None);
            var stage = new ShaderPreviewStage(csDxil, [], []) { EntryPoint = "CSCompactVisibleIndirectDraws" };
            var kernel = new ShaderPreviewComputeKernel("CSCompactVisibleIndirectDraws", "CSCompactVisibleIndirectDraws", stage, 64, 1, 1, [])
            {
                IrFormat = ShaderIrFormat.Dxil
            };
            var pipe = device.CreateComputePipeline(new PreviewComputePipelineDesc(
                kernel,
                new PreviewNativeShaderStage(PreviewShaderIrFormat.Dxil, csDxil, "CSCompactVisibleIndirectDraws") { IsEngineInternal = true }));

            device.ClearComputeOutput(countsBuf);
            device.ClearComputeOutput(outCmdsBuf);

            uint[] pushParams = [0u, (uint)drawCount, 1u, 0u, 0u, 1u, 0u, 0u];
            device.ClearBindings();
            device.BindComputePipeline(pipe);
            device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 0, templateBuf);
            device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 1, visBuf);
            device.SetComputeOutput(0, outCmdsBuf);
            device.SetComputeOutput(1, countsBuf);
            device.SetPushConstants(MemoryMarshal.AsBytes(pushParams.AsSpan()));
            device.Dispatch((uint)((drawCount + 63) >> 6), 1u, 1u);

            var countResult = MemoryMarshal.Cast<byte, uint>(device.ReadComputeBuffer(countsBuf).AsSpan()).ToArray();
            var compactedWords = MemoryMarshal.Cast<byte, uint>(device.ReadComputeBuffer(outCmdsBuf).AsSpan()).ToArray();

            Assert.Equal((uint)expectedVisibleDrawBases.Count, countResult[0]);
            var actualDrawBases = new List<uint>((int)countResult[0]);
            for (int c = 0; c < (int)countResult[0]; c++)
            {
                int w = c * cmdStrideUInts;
                uint drawBase = compactedWords[w];
                int origIdx = (int)(drawBase - 1000u);
                Assert.InRange(origIdx, 0, drawCount - 1);
                Assert.Equal(1u, visStates[origIdx]);
                Assert.Equal(templateWords[origIdx * cmdStrideUInts + 1], compactedWords[w + 1]);
                Assert.Equal(templateWords[origIdx * cmdStrideUInts + 2], compactedWords[w + 2]);
                Assert.Equal(templateWords[origIdx * cmdStrideUInts + 3], compactedWords[w + 3]);
                actualDrawBases.Add(drawBase);
            }
            actualDrawBases.Sort();
            Assert.Equal(expectedVisibleDrawBases, actualDrawBases);
            device.DestroyComputePipeline(pipe);
        }

        device.DestroyComputeBuffer(countsBuf);
        device.DestroyComputeBuffer(outCmdsBuf);
        device.DestroyBuffer(visBuf);
        device.DestroyBuffer(templateBuf);
        device.ValidateMessages();
    }

    [Theory]
    [MemberData(nameof(HiZOddNpotCases))]
    public void D3D12HiZPyramid_OddNpotDimensions_ConservativelyPropagatesBorderHoleToTopMip(
        int fullWidth, int fullHeight, bool reversedZ, bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            return;
        }

        using var device = new Device(forceSoftware: software);
        var hiZPipeline = device.CreateComputePipeline(new PreviewComputePipelineDesc(
            SceneRendererBuiltinShaders.CreateComputeKernel("CSBuildHiZ", SceneRendererBuiltinShaders.HiZBuildCs, 8, 8, 1)));
        var hiZCb = device.CreateBuffer<HiZBuildCb>([default], PreviewBufferKind.Constant, mutable: true);

        float solidDepth = reversedZ ? 0.9f : 0.1f;
        float holeDepth = reversedZ ? 0.0f : 1.0f;

        var srcDepth = new float[fullWidth * fullHeight];
        Array.Fill(srcDepth, solidDepth);
        srcDepth[(fullHeight - 1) * fullWidth + (fullWidth - 1)] = holeDepth;

        byte[] srcBytes = MemoryMarshal.AsBytes(srcDepth.AsSpan()).ToArray();
        var sub = new[] { new PreviewTextureSubresource(0, srcBytes.Length, fullWidth * sizeof(float), srcBytes.Length) };
        var srcTex = device.CreateTexture(
            new PreviewTextureDesc(fullWidth, fullHeight, PreviewTextureFormat.R32Float, PreviewTextureUsage.ShaderResource),
            srcBytes, sub);

        int mip0W = Math.Max(1, fullWidth >> 1);
        int mip0H = Math.Max(1, fullHeight >> 1);
        int mipCount = PreviewTextureFormatInfo.ComputeFullMipCount(mip0W, mip0H);
        var hiZTex = device.CreateTexture(new PreviewTextureDesc(
            mip0W, mip0H, PreviewTextureFormat.R32Float,
            PreviewTextureUsage.ShaderResource | PreviewTextureUsage.UnorderedAccess,
            MipLevels: mipCount));

        device.ClearBindings();
        device.BindComputePipeline(hiZPipeline);
        for (int mip = 0; mip < mipCount; mip++)
        {
            int srcW = mip == 0 ? fullWidth : Math.Max(1, mip0W >> (mip - 1));
            int srcH = mip == 0 ? fullHeight : Math.Max(1, mip0H >> (mip - 1));
            int dstW = Math.Max(1, mip0W >> mip);
            int dstH = Math.Max(1, mip0H >> mip);

            var cb = new HiZBuildCb
            {
                SrcWidth = (uint)srcW,
                SrcHeight = (uint)srcH,
                DstWidth = (uint)dstW,
                DstHeight = (uint)dstH,
                IsReversedZ = reversedZ ? 1u : 0u
            };
            device.UpdateBuffer(hiZCb, MemoryMarshal.CreateReadOnlySpan(ref cb, 1));
            device.SetConstantBuffer(ShaderPreviewProgramKind.Compute, HiZBuildCb.Slot, hiZCb);
            device.SetComputeOutput(0, default(GpuTextureHandle));
            if (mip == 0)
            {
                device.SetTexture(ShaderPreviewProgramKind.Compute, 0, srcTex);
            }
            else
            {
                device.SetTextureMip(ShaderPreviewProgramKind.Compute, 0, hiZTex, mip - 1);
            }
            device.SetComputeOutputMip(0, hiZTex, mip);
            device.Dispatch((uint)((dstW + 7) >> 3), (uint)((dstH + 7) >> 3), 1u);
        }

        // Copy top 1x1 mip to a 1x1 texture to read back conservatively reduced value.
        var topCopy = device.CreateTexture(new PreviewTextureDesc(1, 1, PreviewTextureFormat.R32Float, PreviewTextureUsage.CopyDestination | PreviewTextureUsage.CopySource));
        device.CopySubresource(hiZTex, mipCount - 1, 0, topCopy, 0, 0);
        float topVal = MemoryMarshal.Cast<byte, float>(device.ReadPixels(topCopy, 1, 1, PreviewTextureFormat.R32Float).AsSpan())[0];

        Assert.Equal(holeDepth, topVal, precision: 4);

        device.DestroyTexture(topCopy);
        device.DestroyTexture(hiZTex);
        device.DestroyTexture(srcTex);
        device.DestroyBuffer(hiZCb);
        device.DestroyComputePipeline(hiZPipeline);
        device.ValidateMessages();
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void D3D12HiZMsaaResolveShader_OddResolution_ConservativelyReducesAllSamples(bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            return;
        }
        if (!D3D12ShaderCompiler.IsAvailable)
        {
            VerifyDxcUnavailableFallback(software);
            return;
        }

        using var device = new Device(forceSoftware: software);
        Assert.True(device.Capabilities.MaxMsaaSamples >= 4, "Expected D3D12 4x MSAA support.");

        const int fullW = 135;
        const int fullH = 97;
        const int mip0W = fullW >> 1;
        const int mip0H = fullH >> 1;

        var msaaDepth = device.CreateTexture(new PreviewTextureDesc(
            fullW, fullH, PreviewTextureFormat.Depth32Float,
            PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource,
            SampleCount: 4));
        var hiZMip0 = device.CreateTexture(new PreviewTextureDesc(
            mip0W, mip0H, PreviewTextureFormat.R32Float,
            PreviewTextureUsage.ShaderResource | PreviewTextureUsage.UnorderedAccess | PreviewTextureUsage.CopySource));

        const string depthQuadVs = """
            float4 main(float4 pos : POSITION) : SV_Position
            {
                return pos;
            }
            """;
        var depthPipe = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
            new ShaderPreviewStage(D3D11SourceCompiler.Compile(depthQuadVs, "vs_5_0"), [], []),
            null,
            new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Always, ZWrite = true },
            [new PreviewVertexAttribute("POSITION", 0, 0, 4, PreviewVertexAttributeFormat.Float, 0)],
            16,
            DepthOnly: true,
            ColorTargetCount: 0));

        static void AppendPixelQuad(List<NumericsVector4> verts, float px0, float py0, float px1, float py1, float depth)
        {
            float x0 = (px0 / fullW) * 2f - 1f;
            float x1 = (px1 / fullW) * 2f - 1f;
            float y0 = 1f - (py0 / fullH) * 2f;
            float y1 = 1f - (py1 / fullH) * 2f;
            var v00 = new NumericsVector4(x0, y0, depth, 1f);
            var v10 = new NumericsVector4(x1, y0, depth, 1f);
            var v01 = new NumericsVector4(x0, y1, depth, 1f);
            var v11 = new NumericsVector4(x1, y1, depth, 1f);
            verts.Add(v00); verts.Add(v10); verts.Add(v11);
            verts.Add(v00); verts.Add(v11); verts.Add(v01);
        }

        byte[] msaaCsDxil = D3D12GpuDrivenShaders.CompileBuildHiZMsaaCs(device.ShaderModel, CancellationToken.None);
        var csStage = new ShaderPreviewStage(msaaCsDxil, [], []) { EntryPoint = "CSBuildHiZMsaa" };
        var csKernel = new ShaderPreviewComputeKernel("CSBuildHiZMsaa", "CSBuildHiZMsaa", csStage, 8, 8, 1, [])
        {
            IrFormat = ShaderIrFormat.Dxil
        };
        var msaaPipe = device.CreateComputePipeline(new PreviewComputePipelineDesc(
            csKernel,
            new PreviewNativeShaderStage(PreviewShaderIrFormat.Dxil, msaaCsDxil, "CSBuildHiZMsaa") { IsEngineInternal = true }));
        var cbBuf = device.CreateBuffer<HiZBuildCb>([default], PreviewBufferKind.Constant, mutable: true);

        foreach (bool reversedZ in new[] { true, false })
        {
            float clearDepth = reversedZ ? 0.90f : 0.10f;
            float subpixelDepth = reversedZ ? 0.30f : 0.70f;
            float oddCornerDepth = reversedZ ? 0.10f : 0.90f;

            var verts = new List<NumericsVector4>(12);
            // Right half of pixel (4, 4): leaves D3D standard 4x MSAA sample 0 uncovered at clearDepth
            // while samples 1 & 3 receive subpixelDepth, proving all MSAA samples are reduced.
            AppendPixelQuad(verts, 4.5f, 4.0f, 5.0f, 5.0f, subpixelDepth);
            // Odd-border corner pixel (134, 96): only visible if the 3x3 odd-edge reduction runs.
            AppendPixelQuad(verts, fullW - 1f, fullH - 1f, fullW, fullH, oddCornerDepth);

            var vb = device.CreateBuffer<NumericsVector4>(CollectionsMarshal.AsSpan(verts), PreviewBufferKind.Vertex);
            device.ClearDepth(msaaDepth, clearDepth);
            device.ClearBindings();
            device.SetRenderPass(new PreviewRenderPassDesc(default, msaaDepth, depthPipe, 0, 0, fullW, fullH));
            device.SetGeometry(vb, default, 16, PreviewPrimitiveTopology.TriangleList);
            device.DrawVertices(verts.Count);

            var cb = new HiZBuildCb
            {
                SrcWidth = fullW,
                SrcHeight = fullH,
                DstWidth = mip0W,
                DstHeight = mip0H,
                IsReversedZ = reversedZ ? 1u : 0u
            };
            device.UpdateBuffer(cbBuf, MemoryMarshal.CreateReadOnlySpan(ref cb, 1));
            device.ClearBindings();
            device.BindComputePipeline(msaaPipe);
            device.SetConstantBuffer(ShaderPreviewProgramKind.Compute, HiZBuildCb.Slot, cbBuf);
            device.SetTexture(ShaderPreviewProgramKind.Compute, 0, msaaDepth);
            device.SetComputeOutputMip(0, hiZMip0, 0);
            device.Dispatch((uint)((mip0W + 7) >> 3), (uint)((mip0H + 7) >> 3), 1u);

            var values = MemoryMarshal.Cast<byte, float>(device.ReadPixels(hiZMip0, mip0W, mip0H, PreviewTextureFormat.R32Float).AsSpan()).ToArray();
            Assert.Equal(mip0W * mip0H, values.Length);
            Assert.Equal(clearDepth, values[0], precision: 3);
            Assert.Equal(subpixelDepth, values[2 * mip0W + 2], precision: 3);
            Assert.Equal(oddCornerDepth, values[(mip0H - 1) * mip0W + (mip0W - 1)], precision: 3);
            device.DestroyBuffer(vb);
        }

        device.DestroyGraphicsPipeline(depthPipe);
        device.DestroyBuffer(cbBuf);
        device.DestroyComputePipeline(msaaPipe);
        device.DestroyTexture(hiZMip0);
        device.DestroyTexture(msaaDepth);
        device.ValidateMessages();
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void SceneRenderer_D3D12GpuOcclusionCulling_CompactsIndirectCount_SupportsOrthoOddResAndImmediateTeleportRecovery(bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            return;
        }
        if (!D3D12ShaderCompiler.IsAvailable)
        {
            VerifyDxcUnavailableFallback(software);
            return;
        }

        const int width = 333;
        const int height = 217;
        var scene = BuildOccluderTeleportScene(width, height);

        var refOpts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            RequireCpuReadback = true,
            EnableGpuOcclusionCulling = false
        };
        var cullOpts = refOpts with { EnableGpuOcclusionCulling = true };

        // Perspective front (occluded behind wall), steady perspective front, teleport behind wall, and full [0,1] orthographic view.
        var (vFront, pFront, eFront) = CreateSceneCamera(new NumericsVector3(0f, 0f, 12f), 0f, MathF.PI, (float)width / height, 0.2f, 120f);
        var (vTeleport, pTeleport, eTeleport) = CreateSceneCamera(new NumericsVector3(0f, 0f, -10f), 0f, 0f, (float)width / height, 0.2f, 120f);
        var pOrthoGl = CreateOpenGlOrthographic(14f * ((float)width / height), 14f, 0.2f, 120f);
        var (vOrtho, pOrthoConverted, eOrtho) = ShaderPreviewRenderer.ConvertSceneCamera(
            new FreeFlyCameraState { Position = new NumericsVector3(0f, 0f, 12f), YawRadians = MathF.PI, NearPlane = 0.2f, FarPlane = 120f }.ComputeViewMatrix(),
            pOrthoGl,
            new NumericsVector3(0f, 0f, 12f));

        (NumericsMatrix4x4 View, NumericsMatrix4x4 Proj, NumericsVector3 Eye, string Label)[] frames =
        [
            (vFront, pFront, eFront, "FrontFrame0"),
            (vFront, pFront, eFront, "FrontFrame1Steady"),
            (vTeleport, pTeleport, eTeleport, "TeleportDisoccluded"),
            (vOrtho, pOrthoConverted, eOrtho, "OrthoView0"),
            (vOrtho, pOrthoConverted, eOrtho, "OrthoView1Steady")
        ];

        var refPixels = new byte[frames.Length][];
        using (var d3dRef = new Device(forceSoftware: software))
        using (var srRef = new ShaderPreviewRenderer.SceneRenderer(d3dRef))
        {
            scene.Upload(srRef);
            for (int f = 0; f < frames.Length; f++)
            {
                refPixels[f] = srRef.Render(scene.Draws, frames[f].View, frames[f].Proj, frames[f].Eye, width, height, 0f, CancellationToken.None, refOpts, null, 0.2f, 120f).RgbaPixels.ToArray();
            }
            d3dRef.ValidateMessages();
        }

        using (PushEnv(("ASSETSTUDIO_D3D12_MDI", "1"), ("ASSETSTUDIO_D3D12_GPU_DRIVEN", "1")))
        using (var d3dCull = new Device(forceSoftware: software))
        using (var srCull = new ShaderPreviewRenderer.SceneRenderer(d3dCull))
        {
            Assert.True(srCull.UsesIndirectCount);
            scene.Upload(srCull);

            for (int f = 0; f < frames.Length; f++)
            {
                long countCallsBefore = d3dCull.MultiDrawIndirectCountCalls;
                var frame = srCull.Render(scene.Draws, frames[f].View, frames[f].Proj, frames[f].Eye, width, height, 0f, CancellationToken.None, cullOpts, null, 0.2f, 120f);
                long countCallsDelta = d3dCull.MultiDrawIndirectCountCalls - countCallsBefore;
                uint compactedPass0 = srCull.ReadLastGpuCullMdiPass0VisibleCountForTest();

                output.WriteLine($"D3D12 GpuCull {frames[f].Label} (software={software}): hiZ={srCull.LastGpuHiZBuildActive}, countCalls={countCallsDelta}, compDispatches={srCull.LastFrameGpuCompactionDispatches}, pass0Visible={compactedPass0}/{scene.Draws.Length}, hiZMs={srCull.LastFrameHiZBuildMilliseconds:F3}, cullMs={srCull.LastFrameGpuCullMilliseconds:F3}, compMs={srCull.LastFrameGpuCompactionMilliseconds:F3}");

                Assert.True(srCull.LastGpuHiZBuildActive, $"Expected Hi-Z build active on {frames[f].Label}.");
                Assert.True(countCallsDelta > 0, $"Expected MultiDrawIndexedIndirectCount > 0 on {frames[f].Label}.");
                Assert.True(srCull.LastFrameGpuCompactionDispatches > 0, $"Expected GPU compaction dispatches > 0 on {frames[f].Label}.");
                Assert.True(srCull.LastFrameMdiCountActive, $"Expected indirect-count active on {frames[f].Label}.");
                Assert.Equal(scene.Draws.Length, frame.RenderedItemIndices.Count);

                if (frames[f].Label == "FrontFrame1Steady")
                {
                    Assert.True(compactedPass0 > 0u && compactedPass0 < (uint)scene.Draws.Length,
                        $"Expected Hi-Z occlusion culling to reject occluded draws behind wall on steady frame (pass0Visible={compactedPass0}/{scene.Draws.Length}).");
                }
                else if (frames[f].Label == "TeleportDisoccluded")
                {
                    Assert.Equal((uint)scene.Draws.Length, compactedPass0);
                }

                var (mae, maxDiff) = ComparePixels(frame.RgbaPixels.ToArray(), refPixels[f]);
                Assert.True(mae <= 0.5 && maxDiff <= 8, $"D3D12 GPU occlusion parity failed on {frames[f].Label}: MAE={mae:F4}, maxDiff={maxDiff}.");
            }
            d3dCull.ValidateMessages();
        }
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void SceneRenderer_D3D12AdaptiveOcclusionGatingAndDiagnosticSwitches_BehaveAsConfigured(bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            return;
        }

        using (PushEnv(("ASSETSTUDIO_D3D12_MDI", "1"), ("ASSETSTUDIO_D3D12_GPU_DRIVEN", "0")))
        using (var d3dNoGpuDriven = new Device(forceSoftware: software))
        using (var srNoGpuDriven = new ShaderPreviewRenderer.SceneRenderer(d3dNoGpuDriven))
        {
            Assert.True(d3dNoGpuDriven.MultiDrawIndirectEnabled);
            Assert.False(d3dNoGpuDriven.GpuDrivenEnabled);
            Assert.True(d3dNoGpuDriven.Capabilities.SupportsMultiDrawIndirect);
            Assert.False(d3dNoGpuDriven.Capabilities.SupportsIndirectCount);
            Assert.False(srNoGpuDriven.UsesIndirectCount);
            d3dNoGpuDriven.ValidateMessages();
        }

        const int width = 96;
        const int height = 96;
        var singleDrawScene = BuildMultiMaterialFallbackScene(width, height, matCount: 1, submeshCount: 1, drawCount: 1, includeExtended: false);
        var adaptiveOpts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            RequireCpuReadback = true,
            EnableGpuOcclusionCulling = true,
            EnableAdaptiveOcclusionGating = true
        };

        using var d3d12 = new Device(forceSoftware: software);
        using var sr = new ShaderPreviewRenderer.SceneRenderer(d3d12);
        singleDrawScene.Upload(sr);
        var frame = sr.Render(singleDrawScene.Draws, singleDrawScene.View, singleDrawScene.Proj, singleDrawScene.Eye, width, height, 0f, CancellationToken.None, adaptiveOpts, null, singleDrawScene.Near, singleDrawScene.Far);

        Assert.True(sr.LastFrameGpuOcclusionAdaptiveBypassed, "Expected adaptive occlusion gating to bypass Hi-Z when <= 1 opaque draw cannot occlude another.");
        Assert.False(sr.LastGpuHiZBuildActive);
        Assert.Single(frame.RenderedItemIndices);
        d3d12.ValidateMessages();

        // Multi-draw MDI scene with adaptive gating enabled must stay active across consecutive frames.
        var multiDrawScene = BuildMultiMaterialFallbackScene(width, height, matCount: 4, submeshCount: 4, drawCount: 16, includeExtended: false);
        using var d3dMulti = new Device(forceSoftware: software);
        using var srMulti = new ShaderPreviewRenderer.SceneRenderer(d3dMulti);
        multiDrawScene.Upload(srMulti);
        for (int f = 0; f < 2; f++)
        {
            var multiFrame = srMulti.Render(multiDrawScene.Draws, multiDrawScene.View, multiDrawScene.Proj, multiDrawScene.Eye, width, height, 0f, CancellationToken.None, adaptiveOpts, null, multiDrawScene.Near, multiDrawScene.Far);
            Assert.False(srMulti.LastFrameGpuOcclusionAdaptiveBypassed, $"Expected multi-draw MDI scene to keep GPU occlusion culling active on frame {f}.");
            Assert.True(srMulti.LastGpuHiZBuildActive, $"Expected Hi-Z build active on multi-draw MDI frame {f}.");
            Assert.Equal(16, multiFrame.RenderedItemIndices.Count);
        }
        d3dMulti.ValidateMessages();
    }

    private sealed record SyntheticScene(
        Action<ShaderPreviewRenderer.SceneRenderer> Upload,
        Scene3DShaderDraw[] Draws,
        NumericsMatrix4x4 View,
        NumericsMatrix4x4 Proj,
        NumericsVector3 Eye,
        float Near,
        float Far);

    private static SyntheticScene BuildMultiMaterialFallbackScene(
        int width, int height, int matCount, int submeshCount, int drawCount, bool includeExtended)
    {
        var (s0, s1, indices, slices) = BuildSharedProceduralSubmeshes(submeshCount, baseMeshKey: 100);
        var textures = new ShaderPreviewTexture[matCount];
        for (int m = 0; m < matCount; m++)
        {
            textures[m] = CreateCheckerTexture(16, 16, m + 7);
        }

        var draws = new Scene3DShaderDraw[drawCount];
        int cols = (int)MathF.Ceiling(MathF.Sqrt(drawCount * ((float)width / height)));
        int rows = (drawCount + cols - 1) / cols;
        for (int i = 0; i < drawCount; i++)
        {
            int gx = i % cols;
            int gy = i / cols;
            float wx = (gx - (cols - 1) * 0.5f) * 1.05f;
            float wy = (gy - (rows - 1) * 0.5f) * 1.05f;
            float wz = (i % 3) * 0.6f;
            var world = NumericsMatrix4x4.CreateScale(0.36f) * NumericsMatrix4x4.CreateTranslation(wx, wy, wz);
            draws[i] = new Scene3DShaderDraw(
                ItemIndex: i,
                MaterialKey: 1 + (i % matCount),
                MeshKey: 100 + (i % submeshCount),
                WorldUnity: world,
                ViewDepth: 12f - wz,
                IsFallbackPbr: true,
                CastShadows: 0,
                ReceiveShadows: 0,
                WorldCenterUnity: new NumericsVector3(wx, wy, wz),
                WorldBoundsExtentUnity: new NumericsVector3(0.45f, 0.45f, 0.45f));
        }

        var (view, proj, eye) = CreateSceneCamera(new NumericsVector3(0f, 0f, 12f), 0f, MathF.PI, (float)width / height, 0.2f, 120f);
        return new SyntheticScene(
            Upload: renderer =>
            {
                renderer.AddSharedVertexMeshSlices(s0, s1, null, indices, slices);
                for (int m = 0; m < matCount; m++)
                {
                    float hue = (m / (float)matCount) * MathF.PI * 2f;
                    var tint = new NumericsVector4(
                        0.45f + 0.45f * MathF.Cos(hue),
                        0.45f + 0.45f * MathF.Cos(hue + 2.094f),
                        0.45f + 0.45f * MathF.Cos(hue + 4.188f),
                        1f);
                    renderer.UploadFallbackSceneTexture(m, textures[m], srgb: true);
                    bool isExt = includeExtended && (m & 1) == 1;
                    renderer.SetFallbackMaterial(m + 1, new FallbackPbrMaterialData(
                        BaseColorLinear: tint,
                        EmissionColorLinear: NumericsVector4.Zero,
                        UvScaleOffset: new NumericsVector4(1f, 1f, 0f, 0f),
                        Metallic: (m % 4) * 0.25f,
                        Smoothness: 0.3f + (m % 4) * 0.15f,
                        BaseMapTextureIndex: m)
                    {
                        ClearCoat = isExt ? 0.5f : 0f,
                        ClearCoatRoughness = isExt ? 0.2f : 0.15f
                    });
                }
            },
            Draws: draws,
            View: view,
            Proj: proj,
            Eye: eye,
            Near: 0.2f,
            Far: 120f);
    }

    private static SyntheticScene BuildOccluderTeleportScene(int width, int height)
    {
        const int matCount = 8;
        const int submeshCount = 6;
        var (s0, s1, indices, slices) = BuildSharedProceduralSubmeshes(submeshCount, baseMeshKey: 300);
        var textures = new ShaderPreviewTexture[matCount];
        for (int m = 0; m < matCount; m++)
        {
            textures[m] = CreateCheckerTexture(16, 16, m + 31);
        }

        var draws = new List<Scene3DShaderDraw>(96);
        int idx = 0;
        var wallWorld = NumericsMatrix4x4.CreateScale(4.8f, 3.2f, 0.3f) * NumericsMatrix4x4.CreateTranslation(0f, 0f, 4f);
        draws.Add(new Scene3DShaderDraw(
            ItemIndex: idx++,
            MaterialKey: 1,
            MeshKey: 300,
            WorldUnity: wallWorld,
            ViewDepth: 8f,
            IsFallbackPbr: true,
            CastShadows: 0,
            ReceiveShadows: 0,
            WorldCenterUnity: new NumericsVector3(0f, 0f, 4f),
            WorldBoundsExtentUnity: new NumericsVector3(5.0f, 3.4f, 0.4f)));

        for (int i = 0; i < 12; i++)
        {
            float a = i * (MathF.PI * 2f / 12f);
            float wx = MathF.Cos(a) * 6.5f;
            float wy = MathF.Sin(a) * 4.5f;
            float wz = 3.5f;
            draws.Add(new Scene3DShaderDraw(
                ItemIndex: idx++,
                MaterialKey: 1 + (i % matCount),
                MeshKey: 300 + (i % submeshCount),
                WorldUnity: NumericsMatrix4x4.CreateScale(0.45f) * NumericsMatrix4x4.CreateTranslation(wx, wy, wz),
                ViewDepth: 8.5f,
                IsFallbackPbr: true,
                CastShadows: 0,
                ReceiveShadows: 0,
                WorldCenterUnity: new NumericsVector3(wx, wy, wz),
                WorldBoundsExtentUnity: new NumericsVector3(0.55f, 0.55f, 0.55f)));
        }

        for (int k = 0; k < 72; k++)
        {
            int gx = k % 9;
            int gy = k / 9;
            float wx = (gx - 4.0f) * 0.7f;
            float wy = (gy - 3.5f) * 0.55f;
            float wz = -2.0f - (k % 2) * 1.2f;
            draws.Add(new Scene3DShaderDraw(
                ItemIndex: idx++,
                MaterialKey: 1 + (k % matCount),
                MeshKey: 300 + (k % submeshCount),
                WorldUnity: NumericsMatrix4x4.CreateScale(0.32f) * NumericsMatrix4x4.CreateTranslation(wx, wy, wz),
                ViewDepth: 12f - wz,
                IsFallbackPbr: true,
                CastShadows: 0,
                ReceiveShadows: 0,
                WorldCenterUnity: new NumericsVector3(wx, wy, wz),
                WorldBoundsExtentUnity: new NumericsVector3(0.38f, 0.38f, 0.38f)));
        }

        var (view, proj, eye) = CreateSceneCamera(new NumericsVector3(0f, 0f, 12f), 0f, MathF.PI, (float)width / height, 0.2f, 120f);
        return new SyntheticScene(
            Upload: renderer =>
            {
                renderer.AddSharedVertexMeshSlices(s0, s1, null, indices, slices);
                for (int m = 0; m < matCount; m++)
                {
                    float hue = (m / (float)matCount) * MathF.PI * 2f;
                    renderer.UploadFallbackSceneTexture(m, textures[m], srgb: true);
                    renderer.SetFallbackMaterial(m + 1, new FallbackPbrMaterialData(
                        BaseColorLinear: new NumericsVector4(0.45f + 0.45f * MathF.Cos(hue), 0.45f + 0.45f * MathF.Cos(hue + 2.094f), 0.45f + 0.45f * MathF.Cos(hue + 4.188f), 1f),
                        EmissionColorLinear: NumericsVector4.Zero,
                        UvScaleOffset: new NumericsVector4(1f, 1f, 0f, 0f),
                        Metallic: 0.15f,
                        Smoothness: 0.55f,
                        BaseMapTextureIndex: m));
                }
            },
            Draws: draws.ToArray(),
            View: view,
            Proj: proj,
            Eye: eye,
            Near: 0.2f,
            Far: 120f);
    }

    private static (
        ShaderPreviewRenderer.PositionUv0Vertex[] S0,
        ShaderPreviewRenderer.ShadingVertex[] S1,
        uint[] Indices,
        ShaderPreviewRenderer.SceneRenderer.SharedMeshSliceDesc[] Slices)
        BuildSharedProceduralSubmeshes(int submeshCount, int baseMeshKey)
    {
        var s0 = new List<ShaderPreviewRenderer.PositionUv0Vertex>();
        var s1 = new List<ShaderPreviewRenderer.ShadingVertex>();
        var indices = new List<uint>();
        var slices = new List<ShaderPreviewRenderer.SceneRenderer.SharedMeshSliceDesc>(submeshCount);

        for (int i = 0; i < submeshCount; i++)
        {
            int vBase = s0.Count;
            int iBase = indices.Count;
            int segs = 6 + (i % 5);
            int rings = 4 + (i % 3);
            float sx = 1.0f + 0.12f * (i % 3);
            float sy = 1.0f + 0.10f * ((i + 1) % 3);
            float sz = 1.0f + 0.08f * ((i + 2) % 3);

            var minV = new NumericsVector3(float.PositiveInfinity);
            var maxV = new NumericsVector3(float.NegativeInfinity);

            for (int r = 0; r <= rings; r++)
            {
                float v = r / (float)rings;
                float phi = v * MathF.PI;
                for (int s = 0; s <= segs; s++)
                {
                    float u = s / (float)segs;
                    float theta = u * MathF.PI * 2f;
                    var n = new NumericsVector3(MathF.Sin(phi) * MathF.Cos(theta), MathF.Cos(phi), MathF.Sin(phi) * MathF.Sin(theta));
                    var p = new NumericsVector3(n.X * sx, n.Y * sy, n.Z * sz);
                    minV = NumericsVector3.Min(minV, p);
                    maxV = NumericsVector3.Max(maxV, p);
                    s0.Add(new ShaderPreviewRenderer.PositionUv0Vertex(p, new NumericsVector2(u, v)));
                    s1.Add(new ShaderPreviewRenderer.ShadingVertex(NumericsVector3.Normalize(n), new NumericsVector4(1, 0, 0, 1), 0xFFFFFFFFu, new NumericsVector2(u, v)));
                }
            }

            int stride = segs + 1;
            for (int r = 0; r < rings; r++)
            {
                for (int s = 0; s < segs; s++)
                {
                    uint a = (uint)(vBase + r * stride + s);
                    uint b = (uint)(vBase + (r + 1) * stride + s);
                    uint c = (uint)(vBase + (r + 1) * stride + s + 1);
                    uint d = (uint)(vBase + r * stride + s + 1);
                    indices.Add(a); indices.Add(c); indices.Add(b);
                    indices.Add(a); indices.Add(d); indices.Add(c);
                }
            }

            slices.Add(new ShaderPreviewRenderer.SceneRenderer.SharedMeshSliceDesc(
                baseMeshKey + i, iBase, indices.Count - iBase, minV, maxV));
        }

        return (s0.ToArray(), s1.ToArray(), indices.ToArray(), slices.ToArray());
    }

    private static ShaderPreviewTexture CreateCheckerTexture(int w, int h, int seed)
    {
        byte[] px = new byte[w * h * 4];
        byte r1 = (byte)(80 + (seed * 53) % 165);
        byte g1 = (byte)(80 + (seed * 97) % 165);
        byte b1 = (byte)(80 + (seed * 131) % 165);
        byte r2 = (byte)(255 - r1 / 2);
        byte g2 = (byte)(255 - g1 / 2);
        byte b2 = (byte)(255 - b1 / 2);
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                bool odd = ((x >> 2) + (y >> 2)) % 2 == 1;
                int off = (y * w + x) * 4;
                px[off] = odd ? r1 : r2;
                px[off + 1] = odd ? g1 : g2;
                px[off + 2] = odd ? b1 : b2;
                px[off + 3] = 255;
            }
        }
        return new ShaderPreviewTexture(w, h, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, px, Filter: 2, Wrap: 0, Anisotropy: 4, MipBias: 0f, Srgb: true);
    }

    private static NumericsMatrix4x4 CreateOpenGlOrthographic(float width, float height, float near, float far)
    {
        float invRange = 1f / (far - near);
        return new NumericsMatrix4x4(
            2f / width, 0f, 0f, 0f,
            0f, 2f / height, 0f, 0f,
            0f, 0f, -2f * invRange, 0f,
            0f, 0f, -(far + near) * invRange, 1f);
    }

    private static (NumericsMatrix4x4 View, NumericsMatrix4x4 Proj, NumericsVector3 Eye) CreateSceneCamera(
        NumericsVector3 posRh, float pitchRad, float yawRad, float aspect, float near, float far)
    {
        var cam = new FreeFlyCameraState
        {
            Position = posRh,
            PitchRadians = pitchRad,
            YawRadians = yawRad,
            NearPlane = near,
            FarPlane = far
        };
        return ShaderPreviewRenderer.ConvertSceneCamera(cam.ComputeViewMatrix(), cam.ComputeProjectionMatrix(aspect), cam.Position);
    }

    private static (double Mae, int MaxDiff) ComparePixels(byte[] a, byte[] b)
    {
        Assert.Equal(a.Length, b.Length);
        long sum = 0;
        int max = 0;
        for (int i = 0; i < a.Length; i++)
        {
            int d = Math.Abs(a[i] - b[i]);
            sum += d;
            if (d > max) max = d;
        }
        return (a.Length > 0 ? sum / (double)a.Length : 0.0, max);
    }

    [Fact]
    public void PlanDirtyMdiRanges_CoalescesStridedAndDenseSpans_WhileKeepingLowDensitySparse()
    {
        const int stdStride = 272;
        var ranges = new List<(int StartSlot, int Count)>();

        // 0% dirty.
        Assert.Equal(0, ShaderPreviewRenderer.SceneRenderer.PlanDirtyMdiRanges([], true, int.MaxValue, -1, stdStride, ranges));
        Assert.Empty(ranges);

        // 1% sparse across 10,000 slots (stride 100 -> 27.2 KB gap >> 2048 B): must stay sparse (100 separate ranges).
        var sparse1 = new List<int>(100);
        for (int i = 0; i < 10_000; i += 100) sparse1.Add(i);
        Assert.Equal(100, ShaderPreviewRenderer.SceneRenderer.PlanDirtyMdiRanges(sparse1, true, 0, 9900, stdStride, ranges));
        Assert.Equal(100, ranges.Sum(static r => r.Count));

        // 10% sparse across 10,000 slots (stride 10 -> 2448 B gap > 2048 B): stays genuinely sparse (1,000 ranges).
        var sparse10 = new List<int>(1000);
        for (int i = 0; i < 10_000; i += 10) sparse10.Add(i);
        Assert.Equal(1000, ShaderPreviewRenderer.SceneRenderer.PlanDirtyMdiRanges(sparse10, true, 0, 9990, stdStride, ranges));
        Assert.Equal(1000, ranges.Sum(static r => r.Count));

        // 20% strided (stride 5 -> 4-slot gap = 1088 B <= 2048 B): coalesces into 1 range.
        var stride5 = new List<int>(2000);
        for (int i = 0; i < 10_000; i += 5) stride5.Add(i);
        Assert.Equal(1, ShaderPreviewRenderer.SceneRenderer.PlanDirtyMdiRanges(stride5, true, 0, 9995, stdStride, ranges));
        Assert.Equal((0, 9996), ranges[0]);

        // 25% strided streaming (stride 4: indices 1, 5, 9, ..., 9997): collapses from 2,500 calls into 1 range.
        var stride4 = new List<int>(2500);
        for (int i = 1; i < 10_000; i += 4) stride4.Add(i);
        Assert.Equal(1, ShaderPreviewRenderer.SceneRenderer.PlanDirtyMdiRanges(stride4, true, 1, 9997, stdStride, ranges));
        Assert.Equal((1, 9997), ranges[0]);

        // 100% dense animation (10,000 slots): 1 contiguous range without sorting.
        var denseAll = new List<int>(10_000);
        for (int i = 0; i < 10_000; i++) denseAll.Add(i);
        Assert.Equal(1, ShaderPreviewRenderer.SceneRenderer.PlanDirtyMdiRanges(denseAll, true, 0, 9999, stdStride, ranges));
        Assert.Equal((0, 10_000), ranges[0]);

        // Localized dense cluster [500..600]: uploads only the touched span [500..600], not the full buffer.
        var cluster = new List<int>(101);
        for (int i = 500; i <= 600; i++) cluster.Add(i);
        Assert.Equal(1, ShaderPreviewRenderer.SceneRenderer.PlanDirtyMdiRanges(cluster, true, 500, 600, stdStride, ranges));
        Assert.Equal((500, 101), ranges[0]);

        // Unsorted sparse slots must be sorted cleanly before coalescing.
        var unsorted = new List<int> { 900, 10, 500 };
        Assert.Equal(3, ShaderPreviewRenderer.SceneRenderer.PlanDirtyMdiRanges(unsorted, false, 10, 900, stdStride, ranges));
        Assert.Equal((10, 1), ranges[0]);
        Assert.Equal((500, 1), ranges[1]);
        Assert.Equal((900, 1), ranges[2]);
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void SceneRenderer_D3D12PersistentMdi_StridedAndDenseAnimatedUpdates_CoalesceRangesAndMatchDirectPixels(bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            return;
        }
        if (!D3D12ShaderCompiler.IsAvailable)
        {
            VerifyDxcUnavailableFallback(software);
            return;
        }

        const int width = 128;
        const int height = 96;
        const int drawCount = 64;
        var scene = BuildMultiMaterialFallbackScene(width, height, matCount: 8, submeshCount: 4, drawCount: drawCount, includeExtended: true);
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            RequireCpuReadback = true,
            EnableGpuOcclusionCulling = false
        };

        Scene3DShaderDraw[] MutateDraws(Scene3DShaderDraw[] source, int stride, float deltaX, float nonUniformYScale)
        {
            var next = (Scene3DShaderDraw[])source.Clone();
            for (int i = 0; i < next.Length; i += stride)
            {
                var d = next[i];
                var m = NumericsMatrix4x4.CreateScale(1f, nonUniformYScale, 1f)
                    * d.WorldUnity
                    * NumericsMatrix4x4.CreateTranslation(deltaX, 0.12f * ((i % 3) - 1), 0f);
                var center = d.WorldCenterUnity + new NumericsVector3(deltaX, 0.12f * ((i % 3) - 1), 0f);
                next[i] = d with { WorldUnity = m, WorldCenterUnity = center };
            }
            return next;
        }

        byte[] RenderDirect(Scene3DShaderDraw[] draws)
        {
            using (PushEnv(("ASSETSTUDIO_D3D12_MDI", "0"), ("ASSETSTUDIO_D3D12_GPU_DRIVEN", "0")))
            using (var dev = new Device(forceSoftware: software))
            using (var sr = new ShaderPreviewRenderer.SceneRenderer(dev))
            {
                scene.Upload(sr);
                var frame = sr.Render(draws, scene.View, scene.Proj, scene.Eye, width, height, 0f, CancellationToken.None, opts, null, scene.Near, scene.Far);
                dev.ValidateMessages();
                return frame.RgbaPixels.ToArray();
            }
        }

        using (PushEnv(("ASSETSTUDIO_D3D12_MDI", "1"), ("ASSETSTUDIO_D3D12_GPU_DRIVEN", "1")))
        using (var dev = new Device(forceSoftware: software))
        using (var sr = new ShaderPreviewRenderer.SceneRenderer(dev))
        {
            scene.Upload(sr);
            var initial = sr.Render(scene.Draws, scene.View, scene.Proj, scene.Eye, width, height, 0f, CancellationToken.None, opts, null, scene.Near, scene.Far).RgbaPixels.ToArray();

            // Stride-4 streaming update (16 draws moving with non-uniform scale): must coalesce into <= 2 ranges (std + ext).
            var stride4Draws = MutateDraws(scene.Draws, stride: 4, deltaX: 0.45f, nonUniformYScale: 1.35f);
            var stride4Frame = sr.Render(stride4Draws, scene.View, scene.Proj, scene.Eye, width, height, 0.1f, CancellationToken.None, opts, null, scene.Near, scene.Far).RgbaPixels.ToArray();
            Assert.True(sr.LastFramePersistentSceneHit);
            Assert.True(sr.LastFramePersistentSceneIncrementalUpdate);
            Assert.InRange(sr.LastFramePersistentSceneDirtyRanges, 1, 2);
            var (maeStride4, maxStride4) = ComparePixels(stride4Frame, RenderDirect(stride4Draws));
            Assert.True(maeStride4 <= 0.5 && maxStride4 <= 8, $"Stride-4 MDI pixel mismatch vs direct: MAE={maeStride4:F4}, max={maxStride4}.");
            Assert.True(ComparePixels(initial, stride4Frame).MaxDiff > 20, "Animated stride-4 sentinels must visibly move on screen.");

            // Dense 100% update: must upload in <= 2 contiguous ranges (std + ext) with exact parity.
            var denseDraws = MutateDraws(stride4Draws, stride: 1, deltaX: -0.35f, nonUniformYScale: 0.8f);
            var denseFrame = sr.Render(denseDraws, scene.View, scene.Proj, scene.Eye, width, height, 0.2f, CancellationToken.None, opts, null, scene.Near, scene.Far).RgbaPixels.ToArray();
            Assert.True(sr.LastFramePersistentSceneHit);
            Assert.True(sr.LastFramePersistentSceneIncrementalUpdate);
            Assert.InRange(sr.LastFramePersistentSceneDirtyRanges, 1, 2);
            var (maeDense, maxDense) = ComparePixels(denseFrame, RenderDirect(denseDraws));
            Assert.True(maeDense <= 0.5 && maxDense <= 8, $"Dense MDI pixel mismatch vs direct: MAE={maeDense:F4}, max={maxDense}.");

            // Single-object sparse update: 1 range, <= 464 B uploaded, exact parity.
            var sparseOneDraws = (Scene3DShaderDraw[])denseDraws.Clone();
            sparseOneDraws[0] = sparseOneDraws[0] with
            {
                WorldUnity = sparseOneDraws[0].WorldUnity * NumericsMatrix4x4.CreateTranslation(0.6f, 0.2f, 0f),
                WorldCenterUnity = sparseOneDraws[0].WorldCenterUnity + new NumericsVector3(0.6f, 0.2f, 0f)
            };
            var sparseOneFrame = sr.Render(sparseOneDraws, scene.View, scene.Proj, scene.Eye, width, height, 0.3f, CancellationToken.None, opts, null, scene.Near, scene.Far).RgbaPixels.ToArray();
            Assert.True(sr.LastFramePersistentSceneHit);
            Assert.True(sr.LastFramePersistentSceneIncrementalUpdate);
            Assert.Equal(1, sr.LastFramePersistentSceneDirtyRanges);
            Assert.InRange(sr.LastFramePersistentSceneUploadBytes, 1L, 464L);
            var (maeSparse1, maxSparse1) = ComparePixels(sparseOneFrame, RenderDirect(sparseOneDraws));
            Assert.True(maeSparse1 <= 0.5 && maxSparse1 <= 8, $"Sparse-1 MDI pixel mismatch vs direct: MAE={maeSparse1:F4}, max={maxSparse1}.");
            dev.ValidateMessages();
        }
    }

    private static ShaderPreviewScene BuildPrecompiledInstancedMaterialWithShadowCaster()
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
                    new ShaderPreviewInstancedMember("unity_WorldToObject", 0, 4, 4, true, 1, 64)
                ])
            ]
        };

        var nonInstVs = new ShaderPreviewStage(NonInstVsDxbc, [nonInstPerDraw, frameCb, matCb], []);
        var instVs = new ShaderPreviewStage(InstVsDxbc, [instPerDraw, frameCb, matCb], []);
        var ps = new ShaderPreviewStage(InstPsDxbc, [], []);
        var colorPass = new SyntheticPassDef("UniversalForward", "UniversalForward",
            [([], nonInstVs), (["INSTANCING_ON"], instVs)],
            [([], ps), (["INSTANCING_ON"], ps)])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Back, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
        };
        var shadowPass = new SyntheticPassDef("ShadowCaster", "ShadowCaster",
            [([], nonInstVs), (["INSTANCING_ON"], instVs)],
            [([], ps), (["INSTANCING_ON"], ps)])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Back, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
        };
        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [colorPass, shadowPass]);
        var reader = new SyntheticShaderPreviewReader("Synthetic/D3D12InstancedShadowMdi", [sub], new Dictionary<string, NumericsVector4>
        {
            ["_BaseColor"] = new NumericsVector4(0.35f, 0.72f, 0.92f, 1f)
        });
        return ShaderPreviewService.PrepareFromReader(reader, sceneOptions: Scene3DShaderPrepareOptions.Default);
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
        public override bool HasDirect3D11 => VertexVariants.Length > 0 && PixelVariants.Length > 0;
    }

    private sealed class SyntheticShaderPreviewReader(
        string name,
        ShaderPreviewSubShader[] subShaders,
        Dictionary<string, NumericsVector4> values) : ShaderPreviewReader
    {
        public override string Name => name;
        public override IReadOnlyList<ShaderPreviewSubShader> SubShaders => subShaders;
        public override IReadOnlyDictionary<string, NumericsVector4> Values => values;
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
            IReadOnlyDictionary<string, NumericsVector4> passValues)
        {
            var def = (SyntheticPassDef)pass;
            var vMatch = MatchVariants(def.VertexVariants, static v => v.Keywords, enabledKeywords, pass, ShaderPreviewProgramKind.Vertex)[0];
            var pMatch = MatchVariants(def.PixelVariants, static p => p.Keywords, enabledKeywords, pass, ShaderPreviewProgramKind.Pixel)[0];
            var merged = vMatch.Keywords.Concat(pMatch.Keywords).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            return new LegacyShaderPreviewPass(Name, def.Name, def.Mode, merged, def.State, vMatch.Stage, pMatch.Stage);
        }
    }
}
