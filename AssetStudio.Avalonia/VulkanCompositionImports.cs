#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Vulkan;
using Avalonia.Platform;

namespace AssetStudio.Avalonia;

/// <summary>Owns imported Vulkan image/semaphore triples until eviction, reset or a failed presentation.</summary>
internal sealed class VulkanCompositionImports
{
    private const int InitialSlotCapacity = 3;

    internal struct SlotImportCache
    {
        public long GenerationId;
        public int Width;
        public int Height;
        public IImportedGpuResource? Image;
        public IImportedGpuResource? Ready;
        public IImportedGpuResource? Complete;

        public readonly bool Matches(long generationId, int width, int height) =>
            Image != null
            && Ready != null
            && Complete != null
            && GenerationId == generationId
            && Width == width
            && Height == height;

        public readonly bool HasAny => Image != null || Ready != null || Complete != null;
    }

    private SlotImportCache[] _slots = new SlotImportCache[InitialSlotCapacity];
    private SlotImportCache _singleTextureSlot;
    private readonly CompositionResourceRetirement _retirement = new();

    internal int CachedSlotCount
    {
        get
        {
            int count = _singleTextureSlot.HasAny ? 1 : 0;
            for (int i = 0; i < _slots.Length; i++)
            {
                if (_slots[i].HasAny)
                    count++;
            }
            return count;
        }
    }

    internal SlotImportCache Lookup(in VulkanZeroCopyFramePacket packet)
    {
        if (packet.SlotIndex < 0) return _singleTextureSlot;
        if (packet.SlotIndex >= _slots.Length) Array.Resize(ref _slots, checked(packet.SlotIndex + 1));
        return _slots[packet.SlotIndex];
    }

    internal List<SlotImportCache>? DetachStale(in VulkanZeroCopyFramePacket packet)
    {
        if (packet.SlotIndex >= 0)
            return DetachMismatchedOrTargetSlots(packet.SlotIndex, packet.Width, packet.Height);
        if (!_singleTextureSlot.HasAny) return null;
        var detached = _singleTextureSlot;
        _singleTextureSlot = default;
        return [detached];
    }

    internal async ValueTask<SlotImportCache> ImportAsync(
        IVulkanCompositionBackend backend, VulkanZeroCopyFramePacket packet, VulkanPresentationSource source)
    {
        var result = await source.ExportAsync(packet).ConfigureAwait(true);
        var info = result.ExportInfo;
        bool memoryTransferred = false;
        bool readyTransferred = false;
        bool completeTransferred = false;
        IImportedGpuResource? importedImage = null;
        IImportedGpuResource? importedReady = null;
        IImportedGpuResource? importedComplete = null;
        try
        {
            if (!result.Success || !info.IsValid || info.GenerationId != packet.GenerationId ||
                info.Width != packet.Width || info.Height != packet.Height)
                throw new InvalidOperationException("Vulkan did not export the requested presentation image.");
            if (!info.HasReadySemaphore || !info.HasCompleteSemaphore ||
                !VulkanZeroCopyHandleTracker.IsValidHandle(info.HandleType, info.ReadySemaphoreHandle) ||
                !VulkanZeroCopyHandleTracker.IsValidHandle(info.HandleType, info.CompleteSemaphoreHandle))
                throw new InvalidOperationException("Vulkan did not export the presentation semaphores.");

            string imageType = GetImageHandleType(info.HandleType);
            string semaphoreType = GetSemaphoreHandleType(info.HandleType);
            var properties = new PlatformGraphicsExternalImageProperties
            {
                Width = info.Width,
                Height = info.Height,
                Format = info.Format == PreviewTextureFormat.Bgra8Unorm
                    ? PlatformGraphicsExternalImageFormat.B8G8R8A8UNorm
                    : PlatformGraphicsExternalImageFormat.R8G8B8A8UNorm,
                MemorySize = info.AllocationSize,
                MemoryOffset = info.MemoryOffset,
                TopLeftOrigin = true
            };
            importedImage = backend.ImportImage(new PlatformHandle(info.MemoryHandle, imageType), properties);
            await importedImage.ImportCompleted.ConfigureAwait(true);
            memoryTransferred = true;

            importedReady = backend.ImportSemaphore(new PlatformHandle(info.ReadySemaphoreHandle, semaphoreType));
            await importedReady.ImportCompleted.ConfigureAwait(true);
            readyTransferred = true;

            importedComplete = backend.ImportSemaphore(new PlatformHandle(info.CompleteSemaphoreHandle, semaphoreType));
            await importedComplete.ImportCompleted.ConfigureAwait(true);
            completeTransferred = true;

            var entry = new SlotImportCache
            {
                GenerationId = packet.GenerationId,
                Width = info.Width,
                Height = info.Height,
                Image = importedImage,
                Ready = importedReady,
                Complete = importedComplete
            };
            if (packet.SlotIndex >= 0) _slots[packet.SlotIndex] = entry;
            else _singleTextureSlot = entry;
            return entry;
        }
        catch
        {
            await DisposeImportedTupleAsync(importedImage, importedReady, importedComplete).ConfigureAwait(true);
            throw;
        }
        finally
        {
            VulkanZeroCopyHandleTracker.CloseExportInfoHandles(
                ref info, memoryTransferred, readyTransferred, completeTransferred);
        }
    }

    private List<SlotImportCache>? DetachMismatchedOrTargetSlots(int targetSlotIndex, int width, int height)
    {
        List<SlotImportCache>? detached = null;
        for (int i = 0; i < _slots.Length; i++)
        {
            if (!_slots[i].HasAny)
                continue;
            if (i == targetSlotIndex || _slots[i].Width != width || _slots[i].Height != height)
            {
                detached ??= new List<SlotImportCache>(4);
                detached.Add(_slots[i]);
                _slots[i] = default;
            }
        }
        return detached;
    }

    internal void ScheduleStaleDisposals(List<SlotImportCache> detachedSlots)
    {
        foreach (var slot in detachedSlots) Retire(slot);
    }

    private void Retire(in SlotImportCache slot)
    {
        _retirement.Retire(slot.Image);
        _retirement.Retire(slot.Ready);
        _retirement.Retire(slot.Complete);
    }

    private async Task ReleaseSingleTextureSlotAsync()
    {
        if (!_singleTextureSlot.HasAny)
            return;
        var old = _singleTextureSlot;
        _singleTextureSlot = default;
        await DisposeImportedTupleAsync(old.Image, old.Ready, old.Complete).ConfigureAwait(true);
    }

    internal async Task ReleaseSlotAsync(int slotIndex)
    {
        if (slotIndex < 0)
        {
            await ReleaseSingleTextureSlotAsync().ConfigureAwait(true);
            return;
        }

        if ((uint)slotIndex < (uint)_slots.Length && _slots[slotIndex].HasAny)
        {
            var old = _slots[slotIndex];
            _slots[slotIndex] = default;
            await DisposeImportedTupleAsync(old.Image, old.Ready, old.Complete).ConfigureAwait(true);
        }
    }

    internal Task ReleaseAllImportedSlotsAsync()
    {
        Retire(_singleTextureSlot);
        _singleTextureSlot = default;
        for (int i = 0; i < _slots.Length; i++)
        {
            Retire(_slots[i]);
            _slots[i] = default;
        }
        return _retirement.DrainAsync();
    }

    private static async Task DisposeImportedTupleAsync(
        IImportedGpuResource? image,
        IImportedGpuResource? ready,
        IImportedGpuResource? complete)
    {
        try
        {
            if (image != null) await image.DisposeAsync().ConfigureAwait(true);
        }
        finally
        {
            try
            {
                if (ready != null) await ready.DisposeAsync().ConfigureAwait(true);
            }
            finally
            {
                if (complete != null) await complete.DisposeAsync().ConfigureAwait(true);
            }
        }
    }

    private static string GetImageHandleType(PreviewZeroCopyHandleType type) => type switch
    {
        PreviewZeroCopyHandleType.VulkanOpaqueWin32 => KnownPlatformGraphicsExternalImageHandleTypes.VulkanOpaqueNtHandle,
        PreviewZeroCopyHandleType.VulkanOpaqueFd => KnownPlatformGraphicsExternalImageHandleTypes.VulkanOpaquePosixFileDescriptor,
        _ => throw new NotSupportedException($"Unsupported Vulkan handle type {type}.")
    };

    private static string GetSemaphoreHandleType(PreviewZeroCopyHandleType type) => type switch
    {
        PreviewZeroCopyHandleType.VulkanOpaqueWin32 => KnownPlatformGraphicsExternalSemaphoreHandleTypes.VulkanOpaqueNtHandle,
        PreviewZeroCopyHandleType.VulkanOpaqueFd => KnownPlatformGraphicsExternalSemaphoreHandleTypes.VulkanOpaquePosixFileDescriptor,
        _ => throw new NotSupportedException($"Unsupported Vulkan semaphore handle type {type}.")
    };
}
