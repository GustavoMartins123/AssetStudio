#nullable enable
using System;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Vulkan;

namespace AssetStudio.Avalonia;

/// <summary>Completes the exact producer that submitted the current frame, including discarded frames.</summary>
internal readonly struct VulkanPresentationSource
{
    private readonly VulkanPreviewDevice? _device;
    private readonly VulkanZeroCopyPresentRing? _ring;
    private readonly Func<VulkanZeroCopyFramePacket, Task<(bool Success, PreviewZeroCopyExportInfo ExportInfo)>>? _export;
    private readonly Func<VulkanZeroCopyFramePacket, bool, Task>? _complete;

    internal VulkanPresentationSource(VulkanPreviewDevice device, VulkanZeroCopyPresentRing? ring = null)
    {
        _device = device;
        _ring = ring;
    }

    internal VulkanPresentationSource(
        Func<VulkanZeroCopyFramePacket, Task<(bool Success, PreviewZeroCopyExportInfo ExportInfo)>> export,
        Func<VulkanZeroCopyFramePacket, bool, Task> complete)
    {
        _export = export;
        _complete = complete;
    }

    internal ValueTask<(bool Success, PreviewZeroCopyExportInfo ExportInfo)> ExportAsync(VulkanZeroCopyFramePacket packet)
    {
        if (_device == null) return new(_export!(packet));
        using var scope = _device.EnterPresentationScope();
        PreviewZeroCopyExportInfo info;
        bool success = _ring != null
            ? _ring.TryExportSlot(packet, out info)
            : _device.TryExportTextureZeroCopy(packet.VulkanTexture, out info);
        return new((success, info));
    }

    internal Task CompleteAsync(VulkanZeroCopyFramePacket packet, bool signaled)
    {
        if (_device == null) return _complete!(packet, signaled);
        using var scope = _device.EnterPresentationScope();
        if (_ring != null)
        {
            if (signaled) _ring.NotifyConsumerCompleted(packet, true);
            else _ring.DiscardFrame(packet);
        }
        else if (signaled) _device.CompleteSharedTexturePresent(packet.VulkanTexture, true);
        else _device.DiscardSharedTexturePresentation(packet.VulkanTexture);
        return Task.CompletedTask;
    }
}
