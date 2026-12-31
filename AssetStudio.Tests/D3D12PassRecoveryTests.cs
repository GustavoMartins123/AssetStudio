using System;
using System.Runtime.CompilerServices;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Models;
using Xunit;
using Matrix = System.Numerics.Matrix4x4;
using Vec3 = System.Numerics.Vector3;
using Device = AssetStudio.Avalonia.Services.D3D12PreviewDevice;
using Scene = AssetStudio.Avalonia.Services.ShaderPreviewRenderer.SceneRenderer;

namespace AssetStudio.Tests;

[Collection("ProjectCloseMemoryRelease")]
public sealed class D3D12PassRecoveryTests
{
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_urpDepthTargets")]
    private static extern ref UrpDepthTargets DepthTargets(Scene renderer);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_urpAo")]
    private static extern ref SceneOcclusionTargets OcclusionTargets(Scene renderer);

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void OnlyMeasuredLocalHeadroomCanAdmitAnInterruptedTargetPair(bool software)
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
        }
        else if (software)
        {
            using var warp = new Device(forceSoftware: true);
            Assert.Equal(ShaderPreviewBackendKind.Direct3D12, warp.BackendKind);
            Assert.True(warp.IsSoftware);
            Assert.NotEqual(0L, warp.AdapterLuid);
            Assert.Equal(warp.AdapterLuid, warp.QueryMemoryBudget().AdapterLuid);
            var rejection = Assert.Throws<InvalidOperationException>(() =>
            {
                using var hardware = new Device(warp.AdapterLuid, forceSoftware: false);
            });
            Assert.Equal($"No D3D12 adapter for LUID {warp.AdapterLuid}, software=False.", rejection.Message);
            warp.ValidateMessages();
        }
        else
        {
            using var device = new Device();
            using var scope = device.EnterContextScope();
            Assert.False(device.IsSoftware);
            var targets = new SceneOcclusionTargets();
            var live = device.CreateTexture(new(257, 129, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
            device.ClearColor(live, new(0, 1, 0, 1));
            Assert.Equal(255, device.ReadPixels(live, 257, 129, PreviewTextureFormat.Rgba8Unorm)[^3]);
            Assert.True(device.QueryMemoryBudget().LocalUsageBytes > 0);
            int attempts = 0;
            device.RegisterOomEvictionCallback(bytes =>
            {
                Assert.True(bytes > 0);
                if (++attempts == 2) device.SetLocalBudgetLimit(null);
                return bytes;
            });
            device.SetLocalBudgetLimit(0);
            var impossible = Assert.Throws<GpuMemoryAllocationException>(() => targets.Ensure(device, 71, 37, false));
            Assert.False(impossible.RecoveryAttempted);
            Assert.Equal(0, attempts);
            device.SetLocalBudgetLimit(impossible.RequestedBytes);
            var unchanged = Assert.Throws<GpuMemoryAllocationException>(() => targets.Ensure(device, 71, 37, false));
            Assert.Equal(impossible.RequestedBytes, unchanged.RequestedBytes);
            Assert.True(unchanged.RecoveryAttempted);
            Assert.Equal(1, attempts);
            Assert.False(targets.Scratch.IsValid || targets.Output.IsValid);
            targets.Ensure(device, 71, 37, false);
            Assert.Equal(2, attempts);
            Assert.True(targets.Scratch.IsValid && targets.Output.IsValid);
            device.ClearColor(targets.Output, new(.5f, .25f, 0, 1));
            Assert.Equal((Half).5f, BitConverter.ToHalf(device.ReadPixels(targets.Output, 71, 37, PreviewTextureFormat.Rg16Float)));
            Assert.Equal(255, device.ReadPixels(live, 257, 129, PreviewTextureFormat.Rgba8Unorm)[^3]);
            targets.Release(device);
            device.DestroyTexture(live);
            device.ValidateMessages();
        }
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void BudgetDropDuringUrpPassCannotPublishAnIncompleteScene(bool software)
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(null, software));
        }
        else
        {
            int remaining = 0;
            Device? active = null;
            void ChangeBudget(Device.Operation operation)
            {
                if (operation == Device.Operation.CheckTargetBudget && remaining > 0 && --remaining == 0)
                    active!.SetLocalBudgetLimit(0);
            }

            var settings = new Scene3DUrpRendererSettings(DecalLayers: true, SsaoEnabled: true,
                SsaoIntensity: 2.5f, SsaoRadius: 1.2f) { SsaoSource = 1 };
            var environment = new Scene3DEnvironmentInfo
            {
                ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
                UrpSettings = settings
            };
            var eye = new Vec3(1.6f, 0, 4);
            var (view, projection, position) = ShaderPreviewRenderer.ConvertSceneCamera(
                Matrix.CreateLookAt(eye, new(.4f, 0, 0), Vec3.UnitY),
                Matrix.CreatePerspectiveFieldOfView(.87f, 1, .2f, 50), eye);
            var lighting = UrpParityGpuTests.CreateBasicLighting(environment, position);
            var options = Scene3DShaderRenderOptions.UnifiedDefault with
            {
                EnableShadows = false, EnableSkybox = false, CaptureIdBuffers = true, CaptureDepthBuffer = true
            };
            void Populate(Scene scene)
            {
                scene.AddMaterial(1, UrpParityGpuTests.BuildUrpSsaoDisplayMaterial(settings));
                scene.AddMaterial(2, UrpParityGpuTests.BuildUrpDepthNormalsOpaqueMaterial(
                    new(.1f, .78f, .14f, 1f), Vec3.UnitX, settings, writeRenderingLayers: true));
                UrpParityGpuTests.AddUnitQuadMesh(scene, 1);
            }
            Scene3DShaderDraw[] draws =
            [
                new(3, 1, 1, Matrix.CreateScale(3, 3, 1), 4),
                new(8, 2, 1, Matrix.CreateScale(1.5f, 3, 1) * Matrix.CreateRotationY(MathF.PI / 2) *
                    Matrix.CreateTranslation(0, 0, 1.5f), 3, RenderingLayerMask: 2)
            ];
            Scene3DShaderFrame Render(Scene scene, int size) =>
                scene.Render(draws, view, projection, position, size, size, 0, default, options, lighting, .2f, 50);

            const int extent = 129;
            string[] passes = ["URP DepthNormals", "URP DepthNormals", "URP SSAO scratch", "URP SSAO output"];
            Scene3DShaderFrame control;
            Half[] referenceAo;
            long luid;
            using (var reference = new Device(null, software))
            using (var scene = new Scene(reference))
            {
                Assert.Equal(software, reference.IsSoftware);
                Assert.Throws<ArgumentOutOfRangeException>(() => reference.SetLocalBudgetLimit(-1));
                luid = reference.AdapterLuid;
                Populate(scene);
                control = Render(scene, extent);
                referenceAo = Assert.IsType<Half[]>(scene.CaptureDiagnosticAoPixels(out _, out _, out bool inverted));
                Assert.False(inverted);
                Assert.True(scene.LastUrpDepthPrepassRan);
                Assert.True(DepthTargets(scene).Normals.IsValid && DepthTargets(scene).Layers.IsValid);
            }
            var ids = Assert.IsType<int[]>(control.ObjectIdBuffer);
            Assert.Contains(4, ids);
            Assert.Contains(9, ids);
            Assert.NotEmpty(Assert.IsType<int[]>(control.MaterialIdBuffer));
            Assert.NotEmpty(control.Depth);
            Assert.NotEmpty(control.RgbaPixels);
            for (int i = 0; i < passes.Length; ++i)
            {
                using var device = new Device(luid, software, 2, ChangeBudget);
                active = device;
                Assert.Equal(software, device.IsSoftware);
                var generation = device.Generation;
                using var scene = new Scene(device);
                Populate(scene);
                Render(scene, extent - 2);
                remaining = i + 1;
                ulong submission = device.LastSubmission;
                GpuMemoryAllocationException failure;
                try
                {
                    failure = Assert.Throws<GpuMemoryAllocationException>(() => Render(scene, extent));
                }
                finally { device.SetLocalBudgetLimit(null); }
                Assert.Equal(0, remaining);
                Assert.Equal(submission, device.LastSubmission);
                Assert.Equal(passes[i], failure.Data["RenderPass"]);
                Assert.Equal(generation, failure.Data["D3D12.Generation"]);
                Assert.Equal(0L, failure.Data["D3D12.LocalLimit"]);
                Assert.True((long)failure.Data["D3D12.LocalBudget"]! > 0);
                Assert.True(failure.RequestedBytes > 0);
                Assert.False(failure.RecoveryAttempted);
                Assert.False(scene.GetDiagnosticPostFxBufferTexture(Scene.Scene3DPostFxDiagnosticBuffer.Ssao).IsValid);
                if (i < 2)
                {
                    Assert.Equal(i == 0 ? PreviewTextureFormat.Rgba16Float : PreviewTextureFormat.R8Unorm,
                        failure.Data["DepthNormals.Target"]);
                    Assert.False(DepthTargets(scene).Normals.IsValid || DepthTargets(scene).Layers.IsValid);
                }
                else
                {
                    Assert.False(OcclusionTargets(scene).Scratch.IsValid || OcclusionTargets(scene).Output.IsValid);
                }
                Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => device.Flush()).InnerException);
                Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => device.EnterContextScope()).InnerException);
                Assert.Equal(submission, device.LastSubmission);
                device.ValidateMessages();
                scene.Dispose();
                Assert.Equal(submission, device.LastSubmission);
                using var reopened = new Device(luid, software);
                Assert.NotEqual(generation, reopened.Generation);
                Assert.Equal(luid, reopened.AdapterLuid);
                Assert.Equal(software, reopened.IsSoftware);
                using var recoveredScene = new Scene(reopened);
                Populate(recoveredScene);
                var restored = Render(recoveredScene, extent);
                Assert.True(reopened.LastSubmission > 0);
                Assert.Equal(ids, restored.ObjectIdBuffer);
                Assert.Equal(control.MaterialIdBuffer, restored.MaterialIdBuffer);
                Assert.Equal(control.Depth, restored.Depth);
                Assert.Equal(control.RgbaPixels, restored.RgbaPixels);
                Assert.Equal(referenceAo, recoveredScene.CaptureDiagnosticAoPixels(out _, out _, out _));
                reopened.ValidateMessages();
            }
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "EnsureShadowResources")]
    private static extern void Directional(Scene renderer, int width, int height);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "EnsureStaticShadowMap")]
    private static extern void StaticDirectional(Scene renderer, int width, int height);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "EnsureAdditionalShadowAtlas")]
    private static extern void Additional(Scene renderer, int size, int tile, int grid);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "EnsureStaticAdditionalShadowAtlas")]
    private static extern void StaticAdditional(Scene renderer, int size);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "EnsureScreenSpaceShadowResources")]
    private static extern void Screen(Scene renderer, int width, int height);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_staticShadowMapValid")]
    private static extern ref bool StaticValid(Scene renderer);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_additionalShadowStaticMapValid")]
    private static extern ref bool AdditionalValid(Scene renderer);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_staticShadowMap")]
    private static extern ref GpuTextureHandle StaticMap(Scene renderer);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_screenSpaceShadowTarget")]
    private static extern ref GpuTextureHandle ScreenMap(Scene renderer);

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void InterruptedSceneTargetsCanBeRecreatedOnTheSameDevice(bool software)
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(null, software, 2, _ => Assert.Fail()));
        }
        else
        {
            int remaining = 0;
            void Inject(Device.Operation operation)
            {
                if (operation == Device.Operation.CreateTexture && remaining > 0 && --remaining == 0)
                    throw new GpuMemoryAllocationException("injected", GpuAllocationFailureKind.OutOfDeviceMemory,
                        "Direct3D12", 65536, unchecked((int)0x8007000E));
            }
            using var device = new Device(null, software, 2, Inject);
            Assert.Equal(software, device.IsSoftware);
            using var scene = new Scene(device);
            using var scope = device.EnterContextScope();
            var depth = new UrpDepthTargets();
            var ao = new SceneOcclusionTargets();
            foreach (var i in new[] { 1, 2 })
            {
                depth.Ensure(device, 17, 13, true);
                remaining = i;
                var failure = Assert.Throws<GpuMemoryAllocationException>(() => depth.Ensure(device, 31, 19, true));
                Assert.Equal(i == 1 ? PreviewTextureFormat.Rgba16Float : PreviewTextureFormat.R8Unorm,
                    failure.Data["DepthNormals.Target"]);
                Assert.False(depth.Normals.IsValid || depth.Layers.IsValid);
                depth.Ensure(device, 31, 19, true);
                device.ClearColor(depth.Layers, new(1, 0, 0, 1));
                Assert.Equal(255, device.ReadPixels(depth.Layers, 31, 19, PreviewTextureFormat.R8Unorm)[^1]);
                depth.Release(device);
                foreach (bool hdrp in new[] { false, true })
                {
                    long baseline = device.CaptureDetailedMemoryMetrics().ComputeResourcesBytes;
                    ao.Ensure(device, 17, 13, hdrp);
                    var old = ao.Output;
                    remaining = i;
                    failure = Assert.Throws<GpuMemoryAllocationException>(() => ao.Ensure(device, 31, 19, hdrp));
                    string pass = (hdrp ? "HDRP" : "URP") + (i == 1 ? " SSAO scratch" : " SSAO output");
                    Assert.Equal(pass, failure.Data["RenderPass"]);
                    Assert.Contains("31x19", SceneRenderFailure.Describe(failure));
                    Assert.False(ao.Output.IsValid || ao.Scratch.IsValid);
                    Assert.Equal(0, ao.LogicalBytes);
                    Assert.Equal(baseline, device.CaptureDetailedMemoryMetrics().ComputeResourcesBytes);
                    ao.Ensure(device, 31, 19, hdrp);
                    Assert.Equal(31 * 19 * 8, ao.LogicalBytes);
                    Assert.Equal(baseline + ao.LogicalBytes, device.CaptureDetailedMemoryMetrics().ComputeResourcesBytes);
                    Assert.NotEqual(old, ao.Output);
                    device.ClearColor(ao.Output, new(.25f, .75f, 0, 1));
                    var pixels = device.ReadPixels(ao.Output, 31, 19, PreviewTextureFormat.Rg16Float);
                    Assert.Equal((Half).25f, BitConverter.ToHalf(pixels, pixels.Length - 4));
                    Assert.Equal((Half).75f, BitConverter.ToHalf(pixels, pixels.Length - 2));
                    ao.Release(device);
                }
            }

            void Interrupt(Action action, string pass)
            {
                remaining = 1;
                var error = Assert.Throws<GpuMemoryAllocationException>(action);
                Assert.Equal(pass, error.Data["RenderPass"]);
                Assert.Same(error, SceneRenderFailure.FindDeviceError(error));
            }
            remaining = 1;
            Assert.Throws<GpuMemoryAllocationException>(() => Directional(scene, 32, 32));
            Directional(scene, 32, 32);
            Interrupt(() => Directional(scene, 64, 64), "Directional shadow atlas");
            Directional(scene, 64, 64);
            StaticDirectional(scene, 32, 32);
            StaticValid(scene) = true;
            Interrupt(() => StaticDirectional(scene, 64, 64), "Static directional shadow atlas");
            Assert.False(StaticValid(scene) || StaticMap(scene).IsValid);
            StaticDirectional(scene, 32, 32);
            device.ClearDepth(StaticMap(scene), .625f);
            var z = device.ReadPixels(StaticMap(scene), 32, 32, PreviewTextureFormat.Depth32Float);
            Assert.Equal(.625f, BitConverter.ToSingle(z, z.Length - sizeof(float)));
            Additional(scene, 32, 16, 2);
            StaticAdditional(scene, 32);
            Interrupt(() => Additional(scene, 64, 32, 2), "Additional shadow atlas");
            Assert.False(AdditionalValid(scene));
            Additional(scene, 64, 32, 2);
            Interrupt(() => StaticAdditional(scene, 64), "Static additional shadow atlas");
            Assert.False(AdditionalValid(scene));
            StaticAdditional(scene, 64);
            Assert.True(AdditionalValid(scene));
            Screen(scene, 32, 32);
            Interrupt(() => Screen(scene, 64, 64), "Screen space shadow");
            Assert.False(ScreenMap(scene).IsValid);
            Screen(scene, 32, 32);
            device.ClearColor(ScreenMap(scene), new(1, 0, 0, 1));
            Assert.Equal(255, device.ReadPixels(ScreenMap(scene), 32, 32, PreviewTextureFormat.R8Unorm)[^1]);
            device.ValidateMessages();
        }
    }
}
