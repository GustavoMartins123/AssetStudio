using System;
using AssetStudio.Avalonia.Services.Vulkan;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class ShaderPreviewRendererFactory
{
    private static readonly Lazy<(ShaderPreviewBackendSupport Support, VulkanZeroCopyCapabilities Presentation)> VulkanSupport = new(static () =>
    {
        using var context = VulkanContext.Create();
        var caps = context.Capabilities;
        var support = caps.IsSoftwareRenderer
            ? ShaderPreviewBackendSupport.Software
            : caps.SupportsZeroCopyPresentation
                ? ShaderPreviewBackendSupport.HardwarePresentation
                : ShaderPreviewBackendSupport.OffscreenOnly;
        return (support, context.ZeroCopyCapabilities);
    });

    internal static VulkanZeroCopyCapabilities VulkanPresentationCapabilities => VulkanSupport.Value.Presentation;

    static partial void RegisterVulkanBackend()
    {
        RegisterBackend(new ShaderPreviewBackendRegistration(
            Kind: ShaderPreviewBackendKind.Vulkan,
            DisplayName: "Vulkan",
            Probe: static () => VulkanSupport.Value.Support,
            CreateDevice: static () => new VulkanPreviewDevice(forceSoftware: VulkanSupport.Value.Support == ShaderPreviewBackendSupport.Software)));
    }
}
