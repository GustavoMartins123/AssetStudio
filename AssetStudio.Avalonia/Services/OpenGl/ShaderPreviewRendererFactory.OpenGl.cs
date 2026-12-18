using System;
using AssetStudio.Avalonia.Services.OpenGl;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class ShaderPreviewRendererFactory
{
    internal static bool IsExplicitOpenGlRequested =>
        ParseBackendOverride(Environment.GetEnvironmentVariable(BackendOverrideEnvVar)?.Trim() ?? string.Empty)
        == ShaderPreviewBackendKind.OpenGL;

    private static readonly Lazy<bool> OpenGlAvailable = new(() =>
        (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || (OperatingSystem.IsWindows() && IsExplicitOpenGlRequested))
        && OpenGlOffscreenContext.IsAvailable(out _));

    static partial void RegisterBuiltInBackends()
    {
        RegisterBackend(new ShaderPreviewBackendRegistration(
            Kind: ShaderPreviewBackendKind.OpenGL,
            DisplayName: "OpenGL Core",
            IsAvailable: static () => OpenGlAvailable.Value,
            CreateDevice: static () => new OpenGlPreviewDevice()));
    }
}
