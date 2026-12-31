using System;
using System.Reflection;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Lighting;
using AssetStudio.Models;
using Xunit;
using Xunit.Abstractions;
using Device = AssetStudio.Avalonia.Services.D3D12PreviewDevice;
using Matrix = System.Numerics.Matrix4x4;
using PreviewSceneRenderer = AssetStudio.Avalonia.Services.ShaderPreviewRenderer.SceneRenderer;
using Vec3 = System.Numerics.Vector3;

namespace AssetStudio.Tests;

[Collection("ProjectCloseMemoryRelease")]
public sealed class D3D12ProbeRecoveryTests(ITestOutputHelper output)
{
    private sealed class AllocationFault
    {
        private int _remaining;
        private Exception? _error;
        internal int Attempts { get; private set; }

        internal void BeforeOperation(Device.Operation operation)
        {
            if (operation != Device.Operation.CreateTexture) return;
            Attempts++;
            if (_remaining > 0 && --_remaining == 0) throw _error!;
        }

        internal void ExpectAbort(Action create, int ordinal = 1, bool wrap = false)
        {
            var failure = new GpuMemoryAllocationException("Probe allocation interrupted.",
                GpuAllocationFailureKind.OutOfDeviceMemory, "Direct3D 12");
            _error = wrap ? new InvalidOperationException("Texture upload interrupted.", failure) : failure;
            _remaining = ordinal;
            int previous = Attempts;
            var error = Assert.Throws<TargetInvocationException>(create);
            Assert.Same(_error, error.InnerException);
            Assert.Same(failure, SceneRenderFailure.FindDeviceError(error));
            Assert.Equal(previous + ordinal, Attempts);
        }
    }

    private static object? Invoke(PreviewSceneRenderer renderer, string name, params object[] arguments)
    {
        var method = typeof(PreviewSceneRenderer).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        return method.Invoke(renderer, arguments);
    }

    private void Exercise(bool software, Action<PreviewSceneRenderer, Device, AllocationFault> test)
    {
        var fault = new AllocationFault();
        if (!OperatingSystem.IsWindows())
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(null, software, 2, fault.BeforeOperation));
            output.WriteLine("Verified platform rejection. Probe recovery requires Direct3D 12 on Windows.");
        }
        else
        {
            using var device = new Device(null, software, 2, fault.BeforeOperation);
            Assert.Equal(software, device.IsSoftware);
            using var renderer = new PreviewSceneRenderer(device);
            using var scope = device.EnterContextScope();
            var color = device.CreateTexture(new(3, 5, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
            device.ClearColor(color, new(1, 0, 0, 1));
            test(renderer, device, fault);
            device.ClearColor(color, new(0, 0, 1, 1));
            Assert.Equal(new byte[] { 0, 0, 255, 255 }, device.ReadPixels(color, 3, 5, PreviewTextureFormat.Rgba8Unorm)[^4..]);
            device.DestroyTexture(color);
            device.ValidateMessages();
        }
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void HdrpArrayGrowthCannotReduceTheRequestedProbeCountAfterAllocationFailure(bool software) =>
        Exercise(software, (renderer, _, fault) =>
        {
            int Ensure(int count) => Assert.IsType<int>(Invoke(renderer, "EnsureHdrpActiveProbeArrayCapacity", count));
            Assert.Equal(1, Ensure(1));
            fault.ExpectAbort(() => Ensure(3));
            int previous = fault.Attempts;
            Assert.Equal(1, Ensure(1));
            Assert.Equal(previous, fault.Attempts);
            Assert.Equal(3, Ensure(3));
            Assert.Equal(previous + 1, fault.Attempts);
        });

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void FailedAtlasIsNotPublishedAndTheRetrySamplesTheOriginalCube(bool software) =>
        Exercise(software, (renderer, device, fault) =>
        {
            byte[] pixels = new byte[6 * 4];
            for (int offset = 0; offset < pixels.Length; offset += 4)
                pixels[offset + 1] = pixels[offset + 3] = 255;
            var cube = new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, pixels,
                1, 1, 1, 0, ArraySize: 6, Dimension: ShaderPreviewTextureDimension.Cube);
            renderer.SetReflectionProbes([new(Vec3.Zero, -Vec3.One, Vec3.One, 1, 0, false, 1, false, cube, TextureFormat.RGBA32)]);
            object? Build() => Invoke(renderer, "GetProbeAtlas", CancellationToken.None);
            fault.ExpectAbort(() => Build());
            Assert.False(renderer.HasBakedProbeAtlas);
            Assert.Equal(0, renderer.BakedProbeAtlasCount);
            var atlas = Build();
            Assert.NotNull(atlas);
            Assert.True(renderer.HasBakedProbeAtlas);
            Assert.Equal(1, renderer.BakedProbeAtlasCount);
            var texture = Assert.IsType<ShaderPreviewRenderer.GpuTexture>(atlas.GetType().GetField("Texture")?.GetValue(atlas));
            var image = device.ReadPixels(texture.Image, 2, 2, PreviewTextureFormat.Rgba16Float);
            for (int offset = 0; offset < image.Length; offset += 8)
                Assert.Equal(new byte[] { 0, 0, 0, 60, 0, 0, 0, 60 }, image[offset..(offset + 8)]);
        });

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void InterruptedProxyVolumeBatchIsRebuiltBeforeItsGenerationIsReused(bool software) =>
        Exercise(software, (renderer, _, fault) =>
        {
            var coefficients = new float[27];
            coefficients[0] = 1;
            renderer.SetLightProbeField(LightProbeField.FromFlatCoefficients([Vec3.Zero], coefficients));
            var volume = new Scene3DLightProbeProxyVolumeInfo(17, "probes.assets", 0, Vec3.Zero, Vec3.One,
                Matrix.Identity, 0, 2, 2, 2, 0, 0);
            renderer.SetLightProbeProxyVolumes([volume, volume with { GameObjectPathId = 23 }]);
            void Build() => Invoke(renderer, "EnsureLppvGpuVolumesBuilt");
            fault.ExpectAbort(Build, ordinal: 2, wrap: true);
            int previous = fault.Attempts;
            Build();
            Assert.Equal(previous + 2, fault.Attempts);
            Build();
            Assert.Equal(previous + 2, fault.Attempts);
            foreach (long id in new long[] { 17, 23 })
            {
                var draw = new Scene3DShaderDraw(0, 1, 1, Matrix.Identity, 1, LightProbeUsage: 2,
                    LightProbeVolumeOverridePathId: id);
                Assert.NotNull(Invoke(renderer, "ResolveLppvVolumeForDraw", draw, Vec3.Zero));
            }
        });
}
