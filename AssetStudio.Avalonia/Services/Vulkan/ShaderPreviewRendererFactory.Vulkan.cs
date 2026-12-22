using System;
using AssetStudio.Avalonia.Services.Vulkan;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class ShaderPreviewRendererFactory
{
    private static readonly object VulkanSupportLock = new();
    private static (ShaderPreviewBackendSupport Support, VulkanZeroCopyCapabilities Presentation)? s_vulkanSupport;

    private static (ShaderPreviewBackendSupport Support, VulkanZeroCopyCapabilities Presentation) GetVulkanSupport()
    {
        lock (VulkanSupportLock)
        {
            if (s_vulkanSupport.HasValue)
            {
                return s_vulkanSupport.Value;
            }
            using var context = VulkanContext.Create();
            var caps = context.Capabilities;
            var support = caps.IsSoftwareRenderer
                ? ShaderPreviewBackendSupport.Software
                : caps.SupportsZeroCopyPresentation
                    ? ShaderPreviewBackendSupport.HardwarePresentation
                    : ShaderPreviewBackendSupport.OffscreenOnly;
            var resolved = (support, context.ZeroCopyCapabilities);
            s_vulkanSupport = resolved;
            return resolved;
        }
    }

    internal static VulkanZeroCopyCapabilities VulkanPresentationCapabilities => GetVulkanSupport().Presentation;

    static partial void RegisterVulkanBackend()
    {
        RegisterBackend(new ShaderPreviewBackendRegistration(
            Kind: ShaderPreviewBackendKind.Vulkan,
            DisplayName: "Vulkan",
            Probe: static () => GetVulkanSupport().Support,
            CreateDevice: static () => new VulkanPreviewDevice(forceSoftware: GetVulkanSupport().Support == ShaderPreviewBackendSupport.Software)));
    }
}
