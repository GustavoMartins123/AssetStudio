using System;
using System.IO;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Vulkan;
using Xunit;

namespace AssetStudio.Tests;

public sealed class UrpDepthNormalsRecoveryTests
{
    [Theory]
    [InlineData(1, 0, -2)]
    [InlineData(7, 1, -2)]
    [InlineData(2, 0, -4)]
    public void FailureKeepsTheOriginalDrawAndNativeError(int instances, int alreadyWritten, int result)
    {
        var draw = new Scene3DShaderDraw(14, 22, 37, System.Numerics.Matrix4x4.Identity, 0);
        UrpDepthCoverage coverage = default;
        coverage.Clear();
        coverage.Include(alreadyWritten + instances);
        coverage.Record(alreadyWritten, true);
        var error = new GpuMemoryAllocationException("injected",
            result == -2 ? GpuAllocationFailureKind.OutOfDeviceMemory : GpuAllocationFailureKind.DeviceRemoved,
            "Vulkan", 4194304, result);
        ShaderPreviewRenderer.SceneRenderer.AnnotateDepthFailure(error, draw, instances, 42);
        coverage.Fail(error);

        Assert.False(coverage.Valid);
        Assert.False(coverage.LayersValid);
        Assert.Equal(alreadyWritten > 0 ? UrpDepthStatus.Partial : UrpDepthStatus.Failed, coverage.Status);
        Assert.Equal(22, error.Data["DepthNormals.Material"]);
        Assert.Equal(instances, error.Data["DepthNormals.Instances"]);
        Assert.Equal(result, error.NativeErrorCode);
        Assert.False(SceneRenderFailure.IsPassError(error));
        var wrapped = new AggregateException(new InvalidOperationException("generic", error));
        Assert.Same(error, SceneRenderFailure.FindDeviceError(wrapped));
        Assert.Contains("material 22", SceneRenderFailure.Describe(error));
        Assert.Contains("4194304", SceneRenderFailure.Describe(error));
        Assert.False(UrpDepthCoverage.IsContentFailure(error));
        Assert.False(UrpDepthCoverage.IsContentFailure(new InvalidDataException("wrapped", error)));
        Assert.Throws<InvalidOperationException>(() => coverage.Complete());

        coverage.Clear();
        coverage.Include(instances);
        coverage.Record(instances, false);
        coverage.Complete();
        Assert.True(coverage.Valid);
        Assert.False(coverage.LayersValid);
    }

    [Fact]
    public void OnlyCompletedCoverageCanBeUsedByConsumers()
    {
        UrpDepthCoverage coverage = default;
        Assert.False(coverage.Valid);
        coverage.Clear();
        Assert.False(coverage.Valid);
        coverage.Complete();
        Assert.Equal(UrpDepthStatus.Empty, coverage.Status);
        Assert.True(coverage.Valid);
        Assert.False(coverage.LayersValid);
        coverage.Clear();
        coverage.Include(2);
        coverage.Record(1, true);
        Assert.Throws<InvalidOperationException>(() => coverage.Complete());
        Assert.False(coverage.Valid);
        Assert.False(coverage.LayersValid);
        coverage.Record(1, false);
        coverage.Complete();
        Assert.True(coverage.LayersValid);
        Assert.Equal(UrpDepthStatus.Complete, coverage.Status);
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(-2, true)]
    [InlineData(-4, false)]
    [InlineData(-5, false)]
    [InlineData(-12, false)]
    public void VulkanUploadOnlyShrinksSpeculativeCapacityForHeapPressure(int nativeCode, bool retry)
    {
        var error = new GpuMemoryAllocationException("injected", GpuAllocationFailureKind.None, "Vulkan", 4194304, nativeCode);
        Assert.False(VulkanUploadRing.CanReduceReservation(error, 4194304, 256));
        error.Data["Vulkan.Reducible"] = true;
        Assert.Equal(retry, VulkanUploadRing.CanReduceReservation(error, 4194304, 256));
        Assert.False(VulkanUploadRing.CanReduceReservation(error, 256, 256));
    }
}
