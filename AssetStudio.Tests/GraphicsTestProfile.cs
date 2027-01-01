using System;
using System.Collections.Generic;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.VisualComparison;
using Xunit;

namespace AssetStudio.Tests;

internal static class GraphicsTestProfile
{
    internal static bool Software => Environment.GetEnvironmentVariable("ASSETSTUDIO_TEST_SOFTWARE") switch
    {
        null or "" or "0" => false,
        "1" => true,
        _ => throw new InvalidOperationException("Unknown graphics test profile.")
    };

    internal static IEnumerable<ShaderPreviewBackendKind> RequiredBackends()
    {
        if (OperatingSystem.IsWindows())
        {
            yield return ShaderPreviewBackendKind.Direct3D11;
            yield return ShaderPreviewBackendKind.Direct3D12;
        }
        yield return ShaderPreviewBackendKind.Vulkan;
        yield return ShaderPreviewBackendKind.OpenGL;
    }

    internal static void AssertBackendAvailable(ShaderPreviewBackendKind kind)
    {
        bool software = Software;
        Assert.True(
            Scene3DVisualCaptureService.IsBackendAvailable(kind, software),
            $"Required graphics backend '{kind}' (software={software}) is unavailable on this host.");
    }

    internal static long VerifyDeviceIdentity(IShaderPreviewDevice device, ShaderPreviewBackendKind expectedKind)
    {
        Assert.Equal(expectedKind, device.BackendKind);
        Assert.Equal(Software, device.Capabilities.IsSoftwareRenderer);
        var budget = device.QueryMemoryBudget();
        long adapterLuid = budget.AdapterLuid;
        if (device is D3D12PreviewDevice d3d12)
        {
            Assert.NotEqual(0L, d3d12.AdapterLuid);
            Assert.Equal(d3d12.AdapterLuid, adapterLuid);
        }
        else if (device is D3D11PreviewDevice d3d11)
        {
            Assert.NotEqual(0L, d3d11.AdapterLuid);
            Assert.Equal(d3d11.AdapterLuid, adapterLuid);
        }
        return adapterLuid;
    }

    internal static IShaderPreviewDevice CreateDevice(ShaderPreviewBackendKind kind)
    {
        bool software = Software;
        var device = Scene3DVisualCaptureService.CreateHeadlessDevice(kind, software);
        try
        {
            _ = VerifyDeviceIdentity(device, kind);
            return device;
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }
}
