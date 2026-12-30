using System;
using AssetStudio.Avalonia.Services.OpenGl;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class ShaderPreviewRendererFactory
{
    internal static bool IsExplicitOpenGlRequested =>
        GraphicsRouting.Current.Backend == ShaderPreviewBackendKind.OpenGL;

    private static readonly Lazy<ShaderPreviewBackendSupport> OpenGlSupport = new(static () =>
    {
        using var context = OpenGlOffscreenContext.Create();
        var caps = context.Capabilities;
        if (!caps.SupportsGl41 || caps.Profile?.Desktop != true)
            return ShaderPreviewBackendSupport.Unavailable;
        return caps.IsSoftwareRenderer
            ? ShaderPreviewBackendSupport.Software
            : ShaderPreviewBackendSupport.HardwarePresentation;
    }, System.Threading.LazyThreadSafetyMode.PublicationOnly);

    static partial void RegisterBuiltInBackends()
    {
        RegisterBackend(new ShaderPreviewBackendRegistration(
            Kind: ShaderPreviewBackendKind.OpenGL,
            DisplayName: "OpenGL Core",
            Probe: static () => OpenGlSupport.Value,
            CreateDevice: static () => new OpenGlPreviewDevice(forceSoftware: OpenGlSupport.Value == ShaderPreviewBackendSupport.Software)));
    }
}
