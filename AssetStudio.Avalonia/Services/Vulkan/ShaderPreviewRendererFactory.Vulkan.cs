using System;
using AssetStudio.Avalonia.Services.Vulkan;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class ShaderPreviewRendererFactory
{
    private static readonly Lazy<bool> VulkanAvailable = new(static () => VulkanPreviewDevice.IsAvailable(out _));

    static partial void RegisterVulkanBackend()
    {
        RegisterBackend(new ShaderPreviewBackendRegistration(
            Kind: ShaderPreviewBackendKind.Vulkan,
            DisplayName: "Vulkan",
            IsAvailable: static () => VulkanAvailable.Value,
            CreateDevice: static () => new VulkanPreviewDevice()));
    }
}
