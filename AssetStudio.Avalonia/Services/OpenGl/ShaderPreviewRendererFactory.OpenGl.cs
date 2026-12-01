using System;
using AssetStudio.Avalonia.Services.OpenGl;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class ShaderPreviewRendererFactory
{
    private static readonly Lazy<bool> OpenGlAvailable = new(() =>
        (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && OpenGlOffscreenContext.IsAvailable(out _));

    static partial void RegisterBuiltInBackends()
    {
        RegisterBackend(new ShaderPreviewBackendRegistration(
            Kind: ShaderPreviewBackendKind.OpenGL,
            DisplayName: "OpenGL Core",
            IsAvailable: static () => OpenGlAvailable.Value,
            CreateDevice: static () => new OpenGlPreviewDevice()));
    }
}
