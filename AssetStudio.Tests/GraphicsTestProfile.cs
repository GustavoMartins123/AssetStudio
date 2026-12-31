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
            yield return ShaderPreviewBackendKind.Direct3D11;
        yield return ShaderPreviewBackendKind.Vulkan;
        yield return ShaderPreviewBackendKind.OpenGL;
    }

    internal static IShaderPreviewDevice CreateDevice(ShaderPreviewBackendKind kind)
    {
        bool software = Software;
        var device = Scene3DVisualCaptureService.CreateHeadlessDevice(kind, software);
        try
        {
            Assert.Equal(kind, device.BackendKind);
            Assert.Equal(software, device.Capabilities.IsSoftwareRenderer);
            return device;
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }
}
