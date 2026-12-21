#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.Vulkan;
using Xunit;
using Xunit.Abstractions;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class VulkanZeroCopyPresentationTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    // -------------------------------------------------------------------------
    // 1. ABI Struct Layout & Pure-Service Architectural Hygiene
    // -------------------------------------------------------------------------

    [Fact]
    public void VulkanZeroCopy_AbiStructSizesAndPureServiceHygiene_MatchSpec()
    {
        if (IntPtr.Size == 8)
        {
            Assert.Equal(40, Unsafe.SizeOf<VulkanApi.VkPhysicalDeviceImageFormatInfo2>());
            Assert.Equal(48, Unsafe.SizeOf<VulkanApi.VkImageFormatProperties2>());
            Assert.Equal(24, Unsafe.SizeOf<VulkanApi.VkPhysicalDeviceExternalImageFormatInfo>());
            Assert.Equal(32, Unsafe.SizeOf<VulkanApi.VkExternalImageFormatProperties>());
            Assert.Equal(64, Unsafe.SizeOf<VulkanApi.VkPhysicalDeviceIDProperties>());
            Assert.Equal(24, Unsafe.SizeOf<VulkanApi.VkExternalMemoryImageCreateInfo>());
            Assert.Equal(24, Unsafe.SizeOf<VulkanApi.VkExportMemoryAllocateInfo>());
            Assert.Equal(24, Unsafe.SizeOf<VulkanApi.VkMemoryDedicatedRequirements>());
            Assert.Equal(32, Unsafe.SizeOf<VulkanApi.VkMemoryDedicatedAllocateInfo>());
            Assert.Equal(24, Unsafe.SizeOf<VulkanApi.VkImageMemoryRequirementsInfo2>());
            Assert.Equal(40, Unsafe.SizeOf<VulkanApi.VkMemoryRequirements2>());
            Assert.Equal(32, Unsafe.SizeOf<VulkanApi.VkMemoryGetFdInfoKHR>());
            Assert.Equal(32, Unsafe.SizeOf<VulkanApi.VkMemoryGetWin32HandleInfoKHR>());
            Assert.Equal(24, Unsafe.SizeOf<VulkanApi.VkPhysicalDeviceExternalSemaphoreInfo>());
            Assert.Equal(32, Unsafe.SizeOf<VulkanApi.VkExternalSemaphoreProperties>());
            Assert.Equal(24, Unsafe.SizeOf<VulkanApi.VkExportSemaphoreCreateInfo>());
            Assert.Equal(32, Unsafe.SizeOf<VulkanApi.VkSemaphoreGetFdInfoKHR>());
            Assert.Equal(32, Unsafe.SizeOf<VulkanApi.VkSemaphoreGetWin32HandleInfoKHR>());
            Assert.Equal(40, Unsafe.SizeOf<VulkanApi.VkSubresourceLayout>());
        }

        string repoRoot = SyntheticSerializedFile.LocateRepositoryRoot();
        string[] pureServiceFiles =
        [
            Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "Vulkan", "VulkanApi.cs"),
            Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "Vulkan", "VulkanContext.cs"),
            Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "Vulkan", "VulkanPreviewDevice.cs"),
            Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "Vulkan", "VulkanZeroCopyInterop.cs"),
            Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "Vulkan", "VulkanGlZeroCopyInterop.cs"),
            Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "OpenGl", "OpenGlOffscreenContext.cs"),
            Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "Scene3DShaderViewWorker.cs"),
            Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "ShaderPreviewGpuContracts.cs")
        ];

        foreach (string path in pureServiceFiles)
        {
            Assert.True(File.Exists(path), $"Expected file missing: {path}");
            string src = File.ReadAllText(path);
            Assert.DoesNotContain("using Avalonia", src, StringComparison.Ordinal);
            Assert.DoesNotContain("using OpenTK", src, StringComparison.Ordinal);
            Assert.DoesNotContain("d3dcompiler_47", src, StringComparison.OrdinalIgnoreCase);
        }

        // Verify token matching and failure circuit-breaker behavior.
        Assert.True(VulkanGlZeroCopyInterop.HasExtension("GL_EXT_memory_object GL_EXT_memory_object_fd", "GL_EXT_memory_object"));
        Assert.False(VulkanGlZeroCopyInterop.HasExtension("GL_EXT_memory_object_fd", "GL_EXT_memory_object"));
        Assert.False(VulkanGlZeroCopyInterop.HasExtension(null, "GL_EXT_memory_object"));

        int failures = 0;
        long lastGen = 0;
        int lastW = 0, lastH = 0;
        // Stale resize frame does not count toward disabling zero-copy.
        Assert.False(MeshPreviewControl.ShouldDisableVulkanZeroCopyAfterFailure(320, 180, 1, 640, 360, ref failures, ref lastGen, ref lastW, ref lastH));
        Assert.Equal(0, failures);
        // Same generation repeated does not double-count.
        Assert.False(MeshPreviewControl.ShouldDisableVulkanZeroCopyAfterFailure(640, 360, 10, 640, 360, ref failures, ref lastGen, ref lastW, ref lastH));
        Assert.Equal(1, failures);
        Assert.False(MeshPreviewControl.ShouldDisableVulkanZeroCopyAfterFailure(640, 360, 10, 640, 360, ref failures, ref lastGen, ref lastW, ref lastH));
        Assert.Equal(1, failures);
        // 3 distinct steady-state generation failures disable zero-copy cleanly.
        Assert.False(MeshPreviewControl.ShouldDisableVulkanZeroCopyAfterFailure(640, 360, 11, 640, 360, ref failures, ref lastGen, ref lastW, ref lastH));
        Assert.True(MeshPreviewControl.ShouldDisableVulkanZeroCopyAfterFailure(640, 360, 12, 640, 360, ref failures, ref lastGen, ref lastW, ref lastH));
        Assert.Equal(3, failures);

        // Verify MeshPreviewControl.VulkanInterop safe no-GL initialization, telemetry, and idempotent disposal.
        var previewControl = new MeshPreviewControl();
        Assert.False(previewControl.SupportsZeroCopyVulkanInterop);
        Assert.False(previewControl.InitializeVulkanZeroCopyInterop(_ => 0));
        Assert.False(previewControl.SupportsZeroCopyVulkanInterop);
        Assert.False(string.IsNullOrWhiteSpace(previewControl.VulkanZeroCopyUnavailableReason));
        var vpTelemetry = previewControl.CaptureVulkanViewportTelemetry();
        Assert.False(vpTelemetry.IsZeroCopyActive);
        Assert.Equal(PreviewZeroCopyHandleType.None, vpTelemetry.HandleType);
        previewControl.ReleaseVulkanZeroCopySurfaces();
        previewControl.DisposeVulkanZeroCopyInterop();
        previewControl.DisposeVulkanZeroCopyInterop();
    }

    // -------------------------------------------------------------------------
    // 2. Honest Capability Detection & Disable Gating + Safe No-Op Interop
    // -------------------------------------------------------------------------

    [Fact]
    public void VulkanZeroCopy_HonestCapabilityProbingAndDisableOption_DegradesCleanly()
    {
        // Without an active GL context, VulkanGlZeroCopyInterop degrades safely with zero crashes.
        using (var noGl = new VulkanGlZeroCopyInterop(_ => 0))
        {
            Assert.False(noGl.IsAvailable);
            Assert.False(string.IsNullOrWhiteSpace(noGl.UnavailableReason));
            var bogus = new PreviewZeroCopyExportInfo(
                PreviewZeroCopyHandleType.None, 0, 0, 0, 0, PreviewTextureFormat.Rgba8Unorm, false, false);
            Assert.False(noGl.TryImportSurface(ref bogus, out var surf));
            Assert.Null(surf);
            noGl.Dispose();
            noGl.Dispose();
        }

        if (!VulkanPreviewDevice.IsAvailable(out string? reason))
        {
            _output.WriteLine($"Vulkan unavailable on host ({reason}); verified offline capability gating.");
            return;
        }

        // Default Vulkan device must report honest physical-device probe results.
        using var defaultDevice = new VulkanPreviewDevice();
        var caps = defaultDevice.Capabilities;
        var zc = defaultDevice.ZeroCopyCapabilities;
        Assert.Equal(zc.IsSupported, caps.SupportsZeroCopyPresentation);
        Assert.Equal(zc.PrimaryHandleType, caps.ZeroCopyHandleType);
        Assert.Equal(zc.SupportsExternalSemaphores, caps.SupportsZeroCopyExternalSemaphores);

        _output.WriteLine(
            $"Host Vulkan '{defaultDevice.AdapterName}': ZeroCopy={caps.SupportsZeroCopyPresentation}, " +
            $"HandleType={caps.ZeroCopyHandleType}, ExtSemaphores={caps.SupportsZeroCopyExternalSemaphores}, " +
            $"DmaBuf={zc.SupportsDmaBufExport}, Dedicated={zc.RequiresDedicatedAllocation}, Linear={zc.UsesLinearTiling}, " +
            $"Reason={zc.UnavailableReason ?? "none"}");

        if (OperatingSystem.IsWindows())
        {
            Assert.True(caps.SupportsZeroCopyPresentation, $"Expected Windows Vulkan external memory export on {defaultDevice.AdapterName}: {zc.UnavailableReason}");
            Assert.Equal(PreviewZeroCopyHandleType.VulkanOpaqueWin32, caps.ZeroCopyHandleType);
        }
        else if (OperatingSystem.IsLinux())
        {
            Assert.True(caps.SupportsZeroCopyPresentation, $"Expected Linux Vulkan external memory export on {defaultDevice.AdapterName}: {zc.UnavailableReason}");
            Assert.True(caps.ZeroCopyHandleType is PreviewZeroCopyHandleType.VulkanOpaqueFd or PreviewZeroCopyHandleType.VulkanDmaBufFd);

            // On Linux, also verify DMA-BUF capability reporting consistency and deterministic fd closure when supported.
            if (zc.SupportsDmaBufExport)
            {
                var beforeDma = VulkanZeroCopyHandleTracker.CaptureSnapshot();
                using (defaultDevice.EnterContextScope())
                {
                    var dmaTex = defaultDevice.CreateExportablePresentTexture(
                        64, 64, PreviewTextureFormat.Rgba8Unorm, PreviewZeroCopyHandleType.VulkanDmaBufFd);
                    Assert.True(defaultDevice.TryExportTextureZeroCopy(dmaTex, out var dmaExport));
                    Assert.Equal(PreviewZeroCopyHandleType.VulkanDmaBufFd, dmaExport.HandleType);
                    Assert.True(dmaExport.LinearTiling);
                    Assert.True(dmaExport.IsValid);
                    VulkanZeroCopyHandleTracker.CloseExportInfoHandles(ref dmaExport);
                    defaultDevice.DestroyTexture(dmaTex);
                }
                var afterDma = VulkanZeroCopyHandleTracker.CaptureSnapshot();
                Assert.Equal(beforeDma.ActiveUnclosed, afterDma.ActiveUnclosed);
            }
        }

        // Disabling via VulkanContextOptions.DisableZeroCopyPresentation must suppress zero-copy honestly.
        var handlesBefore = VulkanZeroCopyHandleTracker.CaptureSnapshot();
        using var disabledDevice = new VulkanPreviewDevice(new VulkanContextOptions(DisableZeroCopyPresentation: true));
        Assert.False(disabledDevice.Capabilities.SupportsZeroCopyPresentation);
        Assert.Equal(PreviewZeroCopyHandleType.None, disabledDevice.Capabilities.ZeroCopyHandleType);
        Assert.False(disabledDevice.Capabilities.SupportsZeroCopyExternalSemaphores);
        Assert.False(string.IsNullOrWhiteSpace(disabledDevice.ZeroCopyCapabilities.UnavailableReason));

        using (disabledDevice.EnterContextScope())
        {
            var tex = disabledDevice.CreateTexture(new PreviewTextureDesc(
                64, 64, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource,
                SharedKeyedMutex: true));
            Assert.Equal(0, disabledDevice.GetTextureSharedHandle(tex));
            Assert.False(disabledDevice.TryExportTextureZeroCopy(tex, out var exportInfo));
            Assert.False(exportInfo.IsValid);
            disabledDevice.DestroyTexture(tex);
        }

        var handlesAfter = VulkanZeroCopyHandleTracker.CaptureSnapshot();
        Assert.Equal(handlesBefore.ActiveUnclosed, handlesAfter.ActiveUnclosed);
    }

    // -------------------------------------------------------------------------
    // 3. Live GPU-to-GPU Zero-Copy Presentation + Bit-Exact Visual Parity
    // -------------------------------------------------------------------------

    [Fact]
    public void VulkanZeroCopy_LiveGpuToGpuPresentation_MatchesReadPixelsBitExactWithZeroCpuCopies()
    {
        if (!VulkanPreviewDevice.IsAvailable(out string? vkReason))
        {
            _output.WriteLine($"Skipping live GPU parity test: Vulkan unavailable ({vkReason}).");
            return;
        }
        if (!OpenGlOffscreenContext.IsAvailable(out string? glReason))
        {
            _output.WriteLine($"Skipping live GPU parity test: OpenGL offscreen context unavailable ({glReason}).");
            return;
        }

        var handlesBefore = VulkanZeroCopyHandleTracker.CaptureSnapshot();

        using var glCtx = OpenGlOffscreenContext.Create();
        long? preferredLuid = null;
        VulkanGlZeroCopyInterop? glInterop = null;

        using (glCtx.EnterScope())
        {
            glInterop = new VulkanGlZeroCopyInterop(glCtx.GetProcAddress, glCtx.NativeDisplayHandle);
            if (glInterop.HasDeviceLuid)
            {
                preferredLuid = glInterop.DeviceLuid;
            }
        }

        try
        {
            Assert.True(glInterop.IsAvailable, $"Expected GL zero-copy interop on {glCtx.Capabilities.Renderer}: {glInterop.UnavailableReason}");

            using var vkDevice = new VulkanPreviewDevice(new VulkanContextOptions(PreferredAdapterLuid: preferredLuid));
            Assert.True(vkDevice.Capabilities.SupportsZeroCopyPresentation,
                $"Expected Vulkan zero-copy support on {vkDevice.AdapterName}: {vkDevice.ZeroCopyCapabilities.UnavailableReason}");
            Assert.True(glInterop.IsCompatibleWithVulkanDevice(vkDevice.ZeroCopyCapabilities, out string? mismatch),
                $"Expected Vulkan/GL device compatibility: {mismatch}");

            const int width = 256;
            const int height = 144;
            using var ring = new VulkanZeroCopyPresentRing(vkDevice, slotCount: 2);
            using var presenter = new VulkanGlZeroCopyOffscreenPresenter(glCtx);

            using (vkDevice.EnterContextScope())
            {
                ring.EnsureSize(width, height, PreviewTextureFormat.Rgba8Unorm, forceFallbackReadback: false);
                Assert.True(ring.IsZeroCopyActive);
                Assert.False(ring.GetSlotTexture(0).IsValid);
                Assert.False(ring.GetSlotTexture(1).IsValid);

                // Render 6 distinct asymmetric pattern frames across the 2-slot ping-pong ring.
                for (int frameIdx = 0; frameIdx < 6; frameIdx++)
                {
                    GpuTextureHandle slotTex = ring.AcquireNextWriteSlot(out int slotIndex);
                    Assert.Equal(slotTex, ring.GetSlotTexture(slotIndex));
                    Assert.Equal(frameIdx > 0, ring.GetSlotTexture(1).IsValid);
                    byte[] expectedPattern = BuildAsymmetricTestPattern(width, height, frameIdx);
                    // Render/upload asymmetric pattern to GPU slot and signal ready semaphore ONCE.
                    vkDevice.UpdateTexture2D(slotTex, expectedPattern, rowPitch: width * 4);
                    VulkanZeroCopyFramePacket packet = ring.EndFrameAndBuildPacket(slotIndex);

                    Assert.True(packet.IsZeroCopy);
                    Assert.Equal(0L, packet.GpuToCpuBytesCopiedThisFrame);
                    Assert.Null(packet.FallbackRgbaPixels);
                    Assert.NotEqual(0L, packet.GenerationId);
                    Assert.Equal(ring.UsesExternalSemaphores, packet.UsesExternalSemaphores);

                    byte[] glPresentedTopDown;
                    bool signaledExtSem;
                    using (glCtx.EnterScope())
                    {
                        if (!glInterop.TryGetSurface(packet.GenerationId, out var surface) || surface == null)
                        {
                            Assert.True(ring.TryExportSlot(packet, out var exportInfo), "Expected TryExportSlot to succeed.");
                            Assert.True(glInterop.TryImportSurface(ref exportInfo, out surface) && surface != null,
                                $"TryImportSurface failed with glErr=0x{glInterop.LastGlError:X4}");
                        }

                        if (packet.UsesExternalSemaphores && !surface.HasExternalSemaphores)
                        {
                            ring.FlushSlotForNonSemaphoreConsumer(packet);
                        }

                        uint glTex = glInterop.BeginSample(surface);
                        glPresentedTopDown = presenter.BlitAndReadTopDown(glTex, width, height);
                        signaledExtSem = glInterop.EndSample(surface, waitForGlCompletion: !surface.HasExternalSemaphores);
                    }

                    ring.NotifyConsumerCompleted(packet, signaledExtSem);

                    // Ground truth directly from Vulkan image (ReadPixels) after GL consumer signaled — only for parity verification!
                    byte[] vkGroundTruth = vkDevice.ReadPixels(slotTex, width, height, PreviewTextureFormat.Rgba8Unorm);

                    ComputePixelDiff(vkGroundTruth, glPresentedTopDown, out double mae, out int maxDiff, out string shaVk, out string shaGl);
                    Assert.Equal(0.0, mae);
                    Assert.Equal(0, maxDiff);
                    Assert.Equal(shaVk, shaGl);
                    Assert.Equal(expectedPattern, glPresentedTopDown);
                }

                // After 6 frames on 2 ping-pong slots, ONLY 2 GL surfaces should exist (zero per-frame re-imports).
                Assert.Equal(2, glInterop.ImportedSurfaceCount);
                var telemetry = ring.CaptureTelemetry();
                Assert.True(telemetry.IsZeroCopyActive);
                Assert.Equal(6L, telemetry.ZeroCopyFramesPresented);
                Assert.Equal(0L, telemetry.FallbackReadbackFramesPresented);
                Assert.Equal(0L, telemetry.TotalGpuToCpuBytesCopied);

                _output.WriteLine(
                    $"Live GPU-to-GPU Zero-Copy Parity PASS on {vkDevice.AdapterName} -> {glCtx.Capabilities.Renderer}: " +
                    $"6 frames @ {width}x{height}, MAE=0.0000, maxDiff=0, GPU->CPU=0 B, ExtSem={telemetry.UsesExternalSemaphores}, ImportedSurfaces={glInterop.ImportedSurfaceCount}");
            }

            using (glCtx.EnterScope())
            {
                glInterop.ReleaseAllSurfaces();
            }
            Assert.Equal(0, glInterop.ImportedSurfaceCount);
        }
        finally
        {
            using (glCtx.EnterScope())
            {
                glInterop?.Dispose();
            }
        }

        var handlesAfter = VulkanZeroCopyHandleTracker.CaptureSnapshot();
        Assert.Equal(handlesBefore.ActiveUnclosed, handlesAfter.ActiveUnclosed);
    }

    [Fact]
    public async Task VulkanPresentationRejectsStaleFramesAfterResizeAndSlotReuse()
    {
        if (!VulkanPreviewDevice.IsAvailable(out string? reason))
        {
            _output.WriteLine($"Vulkan unavailable ({reason}).");
            return;
        }

        using var worker = Scene3DShaderViewWorker.CreateForVulkan();
        foreach (bool skipped in new[] { true, false })
        {
            var outcome = await worker.ScheduleVulkanSceneRenderAsync(128, 72, (renderer, _) =>
            {
                Assert.True(renderer.HasExternalPresentTarget);
                return new Scene3DShaderRenderOutcome(skipped, null, false, 0, 0, 0);
            });
            Assert.Equal(skipped, outcome.Skipped);
            Assert.Null(outcome.Frame);
            Assert.Equal(0L, worker.CapturePresentationStats().ZeroCopyFrames);
        }

        Task<VulkanZeroCopyFramePacket> Render(int width) =>
            worker.ScheduleVulkanPresentRenderAsync(width, 72,
                static (device, target, _, _, _) => device.ClearColor(target, NumericsVector4.One));

        var first = await Render(128);
        var second = await Render(128);
        var third = await Render(128);
        Assert.Equal(0, first.SlotIndex);
        Assert.NotEqual(first.SlotIndex, second.SlotIndex);
        Assert.NotEqual(first.SlotIndex, third.SlotIndex);
        Assert.NotEqual(second.SlotIndex, third.SlotIndex);
        Assert.Equal(worker.CapturePresentationStats().UsesExternalSemaphores, first.UsesExternalSemaphores);
        await Assert.ThrowsAsync<VulkanPresentBusyException>(() => Render(128));
        await Assert.ThrowsAsync<VulkanPresentBusyException>(() => Render(192));
        Assert.True(await worker.DiscardVulkanPresentFrameAsync(first));
        var next = await Render(128);
        Assert.Equal(first.GenerationId, next.GenerationId);
        Assert.NotEqual(first.FrameSequence, next.FrameSequence);
        Assert.False(await worker.DiscardVulkanPresentFrameAsync(first));
        Assert.False(await worker.NotifyVulkanPresentConsumerCompletedAsync(first, false));
        Assert.True(await worker.DiscardVulkanPresentFrameAsync(next));
        Assert.True(await worker.DiscardVulkanPresentFrameAsync(second));
        Assert.True(await worker.DiscardVulkanPresentFrameAsync(third));

        var resized = await Render(192);
        Assert.Equal(first.SlotIndex, resized.SlotIndex);
        Assert.NotEqual(first.GenerationId, resized.GenerationId);
        var stale = resized with { GenerationId = first.GenerationId };
        Assert.False((await worker.TryExportVulkanPresentSlotAsync(stale)).Success);
        Assert.False(await worker.FlushVulkanPresentSlotForFenceConsumerAsync(stale));
        Assert.False(await worker.NotifyVulkanPresentConsumerCompletedAsync(stale, false));
        Assert.False(await worker.DiscardVulkanPresentFrameAsync(stale));
        Assert.Equal(first.UsesExternalSemaphores, resized.UsesExternalSemaphores);
        var (ok, info) = await worker.TryExportVulkanPresentSlotAsync(resized);
        try
        {
            Assert.True(ok);
            Assert.Equal(resized.GenerationId, info.GenerationId);
            Assert.Equal(192, info.Width);
        }
        finally
        {
            VulkanZeroCopyHandleTracker.CloseExportInfoHandles(ref info);
        }
        Assert.True(await worker.DiscardVulkanPresentFrameAsync(resized));
        Assert.Equal(0L, worker.CapturePresentationStats().GpuToCpuBytesCopied);
    }

    [Fact]
    public async Task Scene3DShaderViewWorker_VulkanZeroCopyRequiresExportSupportAndExplicitReadbackReusesBuffers()
    {
        if (!VulkanPreviewDevice.IsAvailable(out string? reason))
        {
            _output.WriteLine($"Skipping worker test: Vulkan unavailable ({reason}).");
            return;
        }

        var handlesBefore = VulkanZeroCopyHandleTracker.CaptureSnapshot();

        using (var worker = Scene3DShaderViewWorker.CreateForVulkan(enableZeroCopyPresent: true))
        {
            for (int i = 0; i < 4; i++)
            {
                var packet = await worker.ScheduleVulkanPresentRenderAsync(
                    128, 72,
                    (dev, target, _, _, _) => dev.ClearColor(target, new NumericsVector4(0.2f * i, 0.5f, 0.8f, 1.0f)));
                Assert.True(packet.IsZeroCopy);
                Assert.Equal(0L, packet.GpuToCpuBytesCopiedThisFrame);
                Assert.Null(packet.FallbackRgbaPixels);
                var (ok, exportInfo) = await worker.TryExportVulkanPresentSlotAsync(packet);
                Assert.True(ok);
                Assert.Equal(packet.GenerationId, exportInfo.GenerationId);
                VulkanZeroCopyHandleTracker.CloseExportInfoHandles(ref exportInfo);
                Assert.True(await worker.DiscardVulkanPresentFrameAsync(packet));
            }

            var stats = worker.CapturePresentationStats();
            Assert.Equal(Scene3DShaderPresentationPath.VulkanZeroCopy, stats.Path);
            Assert.Equal(4L, stats.ZeroCopyFrames);
            Assert.Equal(0L, stats.FallbackFrames);
            Assert.Equal(0L, stats.GpuToCpuBytesCopied);
        }

        using (var unsupported = Scene3DShaderViewWorker.CreateForVulkan(
            new VulkanContextOptions(DisableZeroCopyPresentation: true)))
        {
            await Assert.ThrowsAsync<PlatformNotSupportedException>(() => unsupported.ScheduleVulkanPresentRenderAsync(
                96, 64, static (_, _, _, _, _) => throw new InvalidOperationException("Unexpected render.")));
        }

        using (var fallbackWorker = Scene3DShaderViewWorker.CreateForVulkan(
            new VulkanContextOptions(DisableZeroCopyPresentation: true),
            enableZeroCopyPresent: false))
        {
            var slotRefs = new byte[]?[VulkanZeroCopyPresentRing.DefaultSlotCount];
            for (int i = 0; i < 12; i++)
            {
                var packet = await fallbackWorker.ScheduleVulkanPresentRenderAsync(
                    96, 64,
                    (dev, target, _, _, _) => dev.ClearColor(target, new NumericsVector4(0.25f, 0.5f, 0.75f, 1.0f)));
                Assert.False(packet.IsZeroCopy);
                Assert.NotNull(packet.FallbackRgbaPixels);
                Assert.Equal(96 * 64 * 4, packet.FallbackRgbaPixels!.Length);
                Assert.Equal(96L * 64 * 4, packet.GpuToCpuBytesCopiedThisFrame);
                Assert.False(string.IsNullOrWhiteSpace(packet.FallbackReason));

                // Verify exact ring buffer reuse (zero per-frame array allocations after warmup!).
                if (slotRefs[packet.SlotIndex] == null) slotRefs[packet.SlotIndex] = packet.FallbackRgbaPixels;
                else Assert.Same(slotRefs[packet.SlotIndex], packet.FallbackRgbaPixels);
            }

            var fbStats = fallbackWorker.CapturePresentationStats();
            Assert.Equal(Scene3DShaderPresentationPath.CpuReadbackRingFallback, fbStats.Path);
            Assert.Equal(0L, fbStats.ZeroCopyFrames);
            Assert.Equal(12L, fbStats.FallbackFrames);
            Assert.Equal(VulkanZeroCopyPresentRing.DefaultSlotCount, fbStats.RingBufferAllocations);
            Assert.Equal(12L * 96 * 64 * 4, fbStats.GpuToCpuBytesCopied);
            Assert.False(string.IsNullOrWhiteSpace(fbStats.FallbackReason));
        }

        var handlesAfter = VulkanZeroCopyHandleTracker.CaptureSnapshot();
        Assert.Equal(handlesBefore.ActiveUnclosed, handlesAfter.ActiveUnclosed);
    }

    // -------------------------------------------------------------------------
    // 5. 500-Cycle Rapid Resize + Present + Dispose OS Handle-Leak & Memory Stress
    // -------------------------------------------------------------------------

    [Fact]
    public void VulkanZeroCopy_500RapidResizePresentDisposeCycles_ZeroLeakedHandlesAndFlatMemory()
    {
        string? glReason = null;
        if (!VulkanPreviewDevice.IsAvailable(out string? vkReason) || !OpenGlOffscreenContext.IsAvailable(out glReason))
        {
            _output.WriteLine($"Skipping 500-cycle handle-leak stress test: Vulkan={vkReason ?? "ok"}, GL={glReason ?? "ok"}.");
            return;
        }

        var result = RunHandleLeakStress(cycles: 500);
        _output.WriteLine(
            $"500-Cycle Handle-Leak Stress: cycles={result.Cycles}, trackerActiveDelta={result.TrackerActiveHandleDelta}, " +
            $"exported={result.HandlesExported}, closed={result.HandlesClosed}, transferredToGl={result.HandlesTransferredToGl}, " +
            $"osHandleDelta={result.OsHandleDelta}, postGcHeapDeltaBytes={result.PostGcHeapDeltaBytes}");

        Assert.Equal(500, result.Cycles);
        Assert.Equal(0L, result.TrackerActiveHandleDelta);
        Assert.True(result.HandlesExported >= 500, $"Expected >= 500 exported handles, got {result.HandlesExported}.");
        Assert.Equal(result.HandlesExported, result.HandlesClosed + result.HandlesTransferredToGl);
        // OS handle count should stay tightly flat (no monotonic leak across 500 resize/import/evict cycles).
        Assert.InRange(result.OsHandleDelta, -64, 64);
    }

    // -------------------------------------------------------------------------
    // 6. HEAVY BEFORE vs AFTER Multi-Resolution Benchmark (Windows + WSL2)
    // -------------------------------------------------------------------------

    [Fact]
    public void VulkanZeroCopy_BeforeVsAfterBenchmark_MeasuresLatencyFpsBandwidthMemoryAndParity()
    {
        string? glReason = null;
        if (!VulkanPreviewDevice.IsAvailable(out string? vkReason) || !OpenGlOffscreenContext.IsAvailable(out glReason))
        {
            _output.WriteLine($"Skipping benchmark test: Vulkan={vkReason ?? "ok"}, GL={glReason ?? "ok"}.");
            return;
        }

        bool fullHeavyBench = string.Equals(Environment.GetEnvironmentVariable("ASSETSTUDIO_RUN_VK_ZEROCOPY_BENCH"), "1", StringComparison.Ordinal);
        string? outputDir = Environment.GetEnvironmentVariable("ASSETSTUDIO_VK_ZEROCOPY_BENCH_OUT");

        (int W, int H)[] resolutions = fullHeavyBench
            ? [(640, 360), (1280, 720), (1920, 1080), (2560, 1440)]
            : [(640, 360)];
        int timedFrames = fullHeavyBench ? 100 : 12;
        int warmupFrames = fullHeavyBench ? 10 : 3;

        using var glCtx = OpenGlOffscreenContext.Create();
        long? preferredLuid = null;
        VulkanGlZeroCopyInterop? glInterop = null;
        using (glCtx.EnterScope())
        {
            glInterop = new VulkanGlZeroCopyInterop(glCtx.GetProcAddress, glCtx.NativeDisplayHandle);
            if (glInterop.HasDeviceLuid) preferredLuid = glInterop.DeviceLuid;
        }

        try
        {
            Assert.True(glInterop.IsAvailable, glInterop.UnavailableReason);
            using var vkDevice = new VulkanPreviewDevice(new VulkanContextOptions(PreferredAdapterLuid: preferredLuid));
            Assert.True(vkDevice.Capabilities.SupportsZeroCopyPresentation, vkDevice.ZeroCopyCapabilities.UnavailableReason);

            var baselineEntries = new List<ResolutionBenchEntry>(resolutions.Length);
            var afterEntries = new List<ResolutionBenchEntry>(resolutions.Length);

            using var presenter = new VulkanGlZeroCopyOffscreenPresenter(glCtx);
            using var ring = new VulkanZeroCopyPresentRing(vkDevice, slotCount: 2);

            foreach (var (w, h) in resolutions)
            {
                var before = MeasureBeforeReadPixelsPath(vkDevice, glCtx, presenter, w, h, warmupFrames, timedFrames);
                var after = MeasureAfterZeroCopyPath(vkDevice, ring, glCtx, glInterop, presenter, w, h, warmupFrames, timedFrames);

                Assert.Equal(0L, after.GpuToCpuBytesPerFrame);
                Assert.Equal((long)w * h * 4, before.GpuToCpuBytesPerFrame);
                Assert.Equal(0.0, after.ParityMae);
                Assert.Equal(0, after.ParityMaxDiff);
                Assert.Equal(after.ParityVkSha256, after.ParityGlSha256);

                baselineEntries.Add(before);
                afterEntries.Add(after);

                double speedup = after.MedianMs > 0 ? before.MedianMs / after.MedianMs : 0;
                _output.WriteLine(
                    $"{w}x{h} ({timedFrames}f): BEFORE median={before.MedianMs:F3}ms ({before.Fps:F1} FPS, {before.GpuToCpuBytesPerFrame:N0} B/f, GC={before.GcAllocBytesPerFrame:F0} B/f) " +
                    $"vs AFTER median={after.MedianMs:F3}ms ({after.Fps:F1} FPS, 0 B/f, GC={after.GcAllocBytesPerFrame:F0} B/f) => {speedup:F2}x | MAE={after.ParityMae:F4}, maxDiff={after.ParityMaxDiff}");
            }

            using (glCtx.EnterScope())
            {
                glInterop.ReleaseAllSurfaces();
            }

            if (fullHeavyBench && !string.IsNullOrWhiteSpace(outputDir))
            {
                Directory.CreateDirectory(outputDir);
                var stress = RunHandleLeakStress(cycles: 500);
                string osTag = OperatingSystem.IsWindows() ? "windows-x64" : "linux-wsl2";
                string suffix = OperatingSystem.IsWindows() ? "" : "-wsl";

                var baselineReport = new BenchReport(
                    Platform: osTag,
                    VulkanDevice: vkDevice.AdapterName,
                    OpenGlRenderer: glCtx.Capabilities.Renderer,
                    OpenGlApi: glCtx.Capabilities.ContextApi,
                    ZeroCopyHandleType: vkDevice.Capabilities.ZeroCopyHandleType.ToString(),
                    ExternalSemaphores: vkDevice.Capabilities.SupportsZeroCopyExternalSemaphores && (glInterop.SupportsSemaphoreWin32 || glInterop.SupportsSemaphoreFd),
                    Mode: "BEFORE_ReadPixels_Staging_And_GlTexSubImage2D",
                    TimedFramesPerResolution: timedFrames,
                    Resolutions: baselineEntries,
                    HandleLeakStress500: null);

                var afterReport = new BenchReport(
                    Platform: osTag,
                    VulkanDevice: vkDevice.AdapterName,
                    OpenGlRenderer: glCtx.Capabilities.Renderer,
                    OpenGlApi: glCtx.Capabilities.ContextApi,
                    ZeroCopyHandleType: vkDevice.Capabilities.ZeroCopyHandleType.ToString(),
                    ExternalSemaphores: vkDevice.Capabilities.SupportsZeroCopyExternalSemaphores && (glInterop.SupportsSemaphoreWin32 || glInterop.SupportsSemaphoreFd),
                    Mode: "AFTER_Vulkan_ZeroCopy_ExternalMemory",
                    TimedFramesPerResolution: timedFrames,
                    Resolutions: afterEntries,
                    HandleLeakStress500: stress);

                var jsonOpts = new JsonSerializerOptions { WriteIndented = true };
                File.WriteAllText(Path.Combine(outputDir, $"baseline{suffix}.json"), JsonSerializer.Serialize(baselineReport, jsonOpts));
                File.WriteAllText(Path.Combine(outputDir, $"after{suffix}.json"), JsonSerializer.Serialize(afterReport, jsonOpts));
            }
        }
        finally
        {
            using (glCtx.EnterScope())
            {
                glInterop?.Dispose();
            }
        }
    }

    // -------------------------------------------------------------------------
    // Benchmark & Stress Helpers
    // -------------------------------------------------------------------------

    private static HandleLeakStressResult RunHandleLeakStress(int cycles)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var trackerStart = VulkanZeroCopyHandleTracker.CaptureSnapshot();
        long heapBefore = GC.GetTotalMemory(forceFullCollection: true);

        using var glCtx = OpenGlOffscreenContext.Create();
        long? preferredLuid = null;
        VulkanGlZeroCopyInterop? glInterop = null;
        using (glCtx.EnterScope())
        {
            glInterop = new VulkanGlZeroCopyInterop(glCtx.GetProcAddress, glCtx.NativeDisplayHandle);
            if (glInterop.HasDeviceLuid) preferredLuid = glInterop.DeviceLuid;
        }

        int osHandlesBefore;
        int osHandlesAfter;
        try
        {
            using var vkDevice = new VulkanPreviewDevice(new VulkanContextOptions(PreferredAdapterLuid: preferredLuid));
            using var ring = new VulkanZeroCopyPresentRing(vkDevice, slotCount: 2);
            using var presenter = new VulkanGlZeroCopyOffscreenPresenter(glCtx);

            // Warm up 5 cycles before sampling OS handle baseline so one-time driver init handles are excluded.
            (int W, int H)[] sizes = [(128, 72), (192, 108), (256, 144), (320, 180), (400, 225)];
            using (vkDevice.EnterContextScope())
            {
                for (int w = 0; w < 5; w++)
                {
                    var (sw, sh) = sizes[w % sizes.Length];
                    ExecuteOneResizePresentCycle(vkDevice, ring, glCtx, glInterop, presenter, sw, sh, w);
                }
                using (glCtx.EnterScope()) { glInterop.ReleaseAllSurfaces(); }
            }

            osHandlesBefore = VulkanZeroCopyHandleTracker.GetCurrentProcessOsHandleCount();
            var cycleTrackerStart = VulkanZeroCopyHandleTracker.CaptureSnapshot();

            using (vkDevice.EnterContextScope())
            {
                for (int i = 0; i < cycles; i++)
                {
                    var (cw, ch) = sizes[i % sizes.Length];
                    ExecuteOneResizePresentCycle(vkDevice, ring, glCtx, glInterop, presenter, cw, ch, i);
                }
                using (glCtx.EnterScope()) { glInterop.ReleaseAllSurfaces(); }
            }

            osHandlesAfter = VulkanZeroCopyHandleTracker.GetCurrentProcessOsHandleCount();
            var cycleTrackerEnd = VulkanZeroCopyHandleTracker.CaptureSnapshot();
            long exportedInStress = cycleTrackerEnd.TotalExported - cycleTrackerStart.TotalExported;
            long closedInStress = cycleTrackerEnd.TotalClosed - cycleTrackerStart.TotalClosed;
            long transferredInStress = cycleTrackerEnd.TotalTransferredToGl - cycleTrackerStart.TotalTransferredToGl;

            using (glCtx.EnterScope()) { glInterop.Dispose(); }
            glInterop = null;

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            long heapAfter = GC.GetTotalMemory(forceFullCollection: true);
            var trackerEnd = VulkanZeroCopyHandleTracker.CaptureSnapshot();

            return new HandleLeakStressResult(
                Cycles: cycles,
                HandlesExported: exportedInStress,
                HandlesClosed: closedInStress,
                HandlesTransferredToGl: transferredInStress,
                TrackerActiveHandleDelta: trackerEnd.ActiveUnclosed - trackerStart.ActiveUnclosed,
                OsHandlesBefore: osHandlesBefore,
                OsHandlesAfter: osHandlesAfter,
                OsHandleDelta: (osHandlesBefore >= 0 && osHandlesAfter >= 0) ? (osHandlesAfter - osHandlesBefore) : 0,
                PostGcHeapBeforeBytes: heapBefore,
                PostGcHeapAfterBytes: heapAfter,
                PostGcHeapDeltaBytes: heapAfter - heapBefore);
        }
        finally
        {
            if (glInterop != null)
            {
                using (glCtx.EnterScope()) { glInterop.Dispose(); }
            }
        }
    }

    private static void ExecuteOneResizePresentCycle(
        VulkanPreviewDevice vkDevice,
        VulkanZeroCopyPresentRing ring,
        OpenGlOffscreenContext glCtx,
        VulkanGlZeroCopyInterop glInterop,
        VulkanGlZeroCopyOffscreenPresenter presenter,
        int width,
        int height,
        int frameSeed)
    {
        ring.EnsureSize(width, height, PreviewTextureFormat.Rgba8Unorm, forceFallbackReadback: false);
        GpuTextureHandle slotTex = ring.AcquireNextWriteSlot(out int slotIndex);
        vkDevice.ClearColor(slotTex, new NumericsVector4((frameSeed % 17) / 16f, 0.4f, 0.7f, 1.0f));
        var packet = ring.EndFrameAndBuildPacket(slotIndex);

        bool signaledExtSem;
        using (glCtx.EnterScope())
        {
            glInterop.EvictStaleSurfaces(width, height, keepGenerationId: packet.GenerationId);
            if (!glInterop.TryGetSurface(packet.GenerationId, out var surf) || surf == null)
            {
                if (!ring.TryExportSlot(packet, out var exportInfo))
                {
                    throw new InvalidOperationException("TryExportSlot failed during handle-leak stress cycle.");
                }
                if (!glInterop.TryImportSurface(ref exportInfo, out surf) || surf == null)
                {
                    throw new InvalidOperationException($"TryImportSurface failed during handle-leak stress cycle (glErr=0x{glInterop.LastGlError:X4}).");
                }
            }

            if (packet.UsesExternalSemaphores && !surf.HasExternalSemaphores)
            {
                ring.FlushSlotForNonSemaphoreConsumer(packet);
            }

            uint glTex = glInterop.BeginSample(surf);
            presenter.BlitOnly(glTex, width, height);
            signaledExtSem = glInterop.EndSample(surf, waitForGlCompletion: !surf.HasExternalSemaphores);
        }

        ring.NotifyConsumerCompleted(packet, signaledExtSem);
    }

    private static ResolutionBenchEntry MeasureBeforeReadPixelsPath(
        VulkanPreviewDevice vkDevice,
        OpenGlOffscreenContext glCtx,
        VulkanGlZeroCopyOffscreenPresenter presenter,
        int width,
        int height,
        int warmupFrames,
        int timedFrames)
    {
        long bytesPerFrame = (long)width * height * 4;
        byte[] cpuRing = new byte[bytesPerFrame];
        var frameTimesMs = new double[timedFrames];

        using (vkDevice.EnterContextScope())
        using (glCtx.EnterScope())
        {
            GpuTextureHandle target = vkDevice.CreateTexture(new PreviewTextureDesc(
                width, height, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource | PreviewTextureUsage.CopyDestination));
            try
            {
                presenter.EnsureUploadTexture(width, height);

                for (int i = 0; i < warmupFrames; i++)
                {
                    vkDevice.ClearColor(target, new NumericsVector4((i % 10) / 10f, 0.35f, 0.65f, 1.0f));
                    vkDevice.ReadPixelsInto(target, width, height, PreviewTextureFormat.Rgba8Unorm, cpuRing);
                    presenter.UploadCpuAndBlit(cpuRing, width, height);
                }

                GC.Collect();
                GC.WaitForPendingFinalizers();
                long allocBefore = GC.GetAllocatedBytesForCurrentThread();

                for (int i = 0; i < timedFrames; i++)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    vkDevice.ClearColor(target, new NumericsVector4((i % 10) / 10f, 0.35f, 0.65f, 1.0f));
                    vkDevice.ReadPixelsInto(target, width, height, PreviewTextureFormat.Rgba8Unorm, cpuRing);
                    presenter.UploadCpuAndBlit(cpuRing, width, height);
                    frameTimesMs[i] = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                }

                long allocAfter = GC.GetAllocatedBytesForCurrentThread();
                CaptureProcessMemory(out long wsBytes, out long privateBytes);
                ComputeStats(frameTimesMs, out double medianMs, out double p95Ms, out double p99Ms, out double meanMs);

                return new ResolutionBenchEntry(
                    Width: width,
                    Height: height,
                    TimedFrames: timedFrames,
                    MedianMs: Math.Round(medianMs, 4),
                    P95Ms: Math.Round(p95Ms, 4),
                    P99Ms: Math.Round(p99Ms, 4),
                    MeanMs: Math.Round(meanMs, 4),
                    Fps: Math.Round(medianMs > 0 ? 1000.0 / medianMs : 0.0, 2),
                    GpuToCpuBytesPerFrame: bytesPerFrame,
                    GpuToCpuBandwidthMBps: Math.Round(medianMs > 0 ? (bytesPerFrame / (1024.0 * 1024.0)) / (medianMs / 1000.0) : 0.0, 2),
                    GcAllocBytesPerFrame: Math.Round((double)(allocAfter - allocBefore) / timedFrames, 2),
                    WorkingSetBytes: wsBytes,
                    PrivateMemoryBytes: privateBytes,
                    ParityMae: 0.0,
                    ParityMaxDiff: 0,
                    ParityVkSha256: string.Empty,
                    ParityGlSha256: string.Empty);
            }
            finally
            {
                vkDevice.DestroyTexture(target);
            }
        }
    }

    private static ResolutionBenchEntry MeasureAfterZeroCopyPath(
        VulkanPreviewDevice vkDevice,
        VulkanZeroCopyPresentRing ring,
        OpenGlOffscreenContext glCtx,
        VulkanGlZeroCopyInterop glInterop,
        VulkanGlZeroCopyOffscreenPresenter presenter,
        int width,
        int height,
        int warmupFrames,
        int timedFrames)
    {
        var frameTimesMs = new double[timedFrames];

        using (vkDevice.EnterContextScope())
        using (glCtx.EnterScope())
        {
            ring.EnsureSize(width, height, PreviewTextureFormat.Rgba8Unorm, forceFallbackReadback: false);

            // Warmup & import both ping-pong slots ONCE before timing steady-state frames.
            for (int i = 0; i < warmupFrames; i++)
            {
                GpuTextureHandle slotTex = ring.AcquireNextWriteSlot(out int slotIndex);
                vkDevice.ClearColor(slotTex, new NumericsVector4((i % 10) / 10f, 0.35f, 0.65f, 1.0f));
                var packet = ring.EndFrameAndBuildPacket(slotIndex);

                glInterop.EvictStaleSurfaces(width, height, keepGenerationId: packet.GenerationId);
                if (!glInterop.TryGetSurface(packet.GenerationId, out var surf) || surf == null)
                {
                    if (!ring.TryExportSlot(packet, out var exp) || !glInterop.TryImportSurface(ref exp, out surf) || surf == null)
                    {
                        throw new InvalidOperationException($"Zero-copy import failed at {width}x{height} (glErr=0x{glInterop.LastGlError:X4}).");
                    }
                }
                if (packet.UsesExternalSemaphores && !surf.HasExternalSemaphores)
                {
                    ring.FlushSlotForNonSemaphoreConsumer(packet);
                }
                uint glTex = glInterop.BeginSample(surf);
                presenter.BlitOnly(glTex, width, height);
                bool signaledExtSem = glInterop.EndSample(surf, waitForGlCompletion: !surf.HasExternalSemaphores);
                ring.NotifyConsumerCompleted(packet, signaledExtSem);
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();

            for (int i = 0; i < timedFrames; i++)
            {
                long t0 = Stopwatch.GetTimestamp();
                GpuTextureHandle slotTex = ring.AcquireNextWriteSlot(out int slotIndex);
                vkDevice.ClearColor(slotTex, new NumericsVector4((i % 10) / 10f, 0.35f, 0.65f, 1.0f));
                var packet = ring.EndFrameAndBuildPacket(slotIndex);

                if (!glInterop.TryGetSurface(packet.GenerationId, out var surf) || surf == null)
                {
                    throw new InvalidOperationException("Steady-state zero-copy slot should already be imported.");
                }
                uint glTex = glInterop.BeginSample(surf);
                presenter.BlitOnly(glTex, width, height);
                bool signaledExtSem = glInterop.EndSample(surf, waitForGlCompletion: !surf.HasExternalSemaphores);
                ring.NotifyConsumerCompleted(packet, signaledExtSem);
                frameTimesMs[i] = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            }

            // Ensure queued GPU work completes before measuring memory & running pixel parity check.
            vkDevice.Flush();
            long allocAfter = GC.GetAllocatedBytesForCurrentThread();
            CaptureProcessMemory(out long wsBytes, out long privateBytes);
            ComputeStats(frameTimesMs, out double medianMs, out double p95Ms, out double p99Ms, out double meanMs);

            // Pixel-for-pixel visual parity verification at this exact resolution.
            GpuTextureHandle parityTex = ring.AcquireNextWriteSlot(out int paritySlot);
            byte[] pattern = BuildAsymmetricTestPattern(width, height, frameSeed: width ^ height);
            vkDevice.UpdateTexture2D(parityTex, pattern, rowPitch: width * 4);
            var parityPacket = ring.EndFrameAndBuildPacket(paritySlot);

            var paritySurf = glInterop.TryGetSurface(parityPacket.GenerationId, out var existing) && existing != null
                ? existing
                : throw new InvalidOperationException("Parity slot surface missing.");
            if (parityPacket.UsesExternalSemaphores && !paritySurf.HasExternalSemaphores)
            {
                ring.FlushSlotForNonSemaphoreConsumer(parityPacket);
            }
            uint parityGlTex = glInterop.BeginSample(paritySurf);
            byte[] glOutput = presenter.BlitAndReadTopDown(parityGlTex, width, height);
            bool paritySignaledExtSem = glInterop.EndSample(paritySurf, waitForGlCompletion: true);
            ring.NotifyConsumerCompleted(parityPacket, paritySignaledExtSem);
            byte[] vkTruth = vkDevice.ReadPixels(parityTex, width, height, PreviewTextureFormat.Rgba8Unorm);

            ComputePixelDiff(vkTruth, glOutput, out double mae, out int maxDiff, out string shaVk, out string shaGl);

            return new ResolutionBenchEntry(
                Width: width,
                Height: height,
                TimedFrames: timedFrames,
                MedianMs: Math.Round(medianMs, 4),
                P95Ms: Math.Round(p95Ms, 4),
                P99Ms: Math.Round(p99Ms, 4),
                MeanMs: Math.Round(meanMs, 4),
                Fps: Math.Round(medianMs > 0 ? 1000.0 / medianMs : 0.0, 2),
                GpuToCpuBytesPerFrame: 0L,
                GpuToCpuBandwidthMBps: 0.0,
                GcAllocBytesPerFrame: Math.Round((double)(allocAfter - allocBefore) / timedFrames, 2),
                WorkingSetBytes: wsBytes,
                PrivateMemoryBytes: privateBytes,
                ParityMae: mae,
                ParityMaxDiff: maxDiff,
                ParityVkSha256: shaVk,
                ParityGlSha256: shaGl);
        }
    }

    // -------------------------------------------------------------------------
    // 7. Regression: Vulkan External Semaphores + Non-Semaphore GL Consumer (No Deadlock / Race)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task VulkanZeroCopy_VulkanExternalSemaphoresWithNonSemaphoreGlConsumer_NoDeadlockAndBitExactParity()
    {
        string? glReason = null;
        if (!VulkanPreviewDevice.IsAvailable(out string? vkReason) || !OpenGlOffscreenContext.IsAvailable(out glReason))
        {
            _output.WriteLine($"Skipping semaphore-mismatch regression test: Vulkan={vkReason ?? "ok"}, GL={glReason ?? "ok"}.");
            return;
        }

        var handlesBefore = VulkanZeroCopyHandleTracker.CaptureSnapshot();

        long? preferredLuid = null;
        using (var glCtx = OpenGlOffscreenContext.Create())
        {
            VulkanGlZeroCopyInterop? glInterop = null;
            using (glCtx.EnterScope())
            {
                // Explicitly simulate a GL consumer without GL_EXT_semaphore_* (or DMA-BUF import / failed semaphore import).
                glInterop = new VulkanGlZeroCopyInterop(glCtx.GetProcAddress, glCtx.NativeDisplayHandle, disableExternalSemaphores: true);
                if (glInterop.HasDeviceLuid) preferredLuid = glInterop.DeviceLuid;
            }

            try
            {
                Assert.True(glInterop.IsAvailable, glInterop.UnavailableReason);
                Assert.False(glInterop.SupportsExternalSemaphores);

                using var vkDevice = new VulkanPreviewDevice(new VulkanContextOptions(PreferredAdapterLuid: preferredLuid));
                if (!vkDevice.Capabilities.SupportsZeroCopyPresentation)
                {
                    _output.WriteLine($"Skipping semaphore-mismatch test: Vulkan zero-copy unavailable ({vkDevice.ZeroCopyCapabilities.UnavailableReason}).");
                    return;
                }

                const int width = 192;
                const int height = 108;
                using var ring = new VulkanZeroCopyPresentRing(vkDevice, slotCount: 2);
                using var presenter = new VulkanGlZeroCopyOffscreenPresenter(glCtx);

                using (vkDevice.EnterContextScope())
                {
                    ring.EnsureSize(width, height, PreviewTextureFormat.Rgba8Unorm, forceFallbackReadback: false);

                    // Run 12 consecutive ping-pong frames WITHOUT informing the ring upfront that GL lacks external semaphores.
                    // Frame 0 may submit async with external semaphores before GL imports; flushing the Vulkan fence on mismatch
                    // and reporting signaledExtSem=false must cleanly downgrade all slots to fence sync with 0 deadlock and MAE=0.
                    for (int frameIdx = 0; frameIdx < 12; frameIdx++)
                    {
                        GpuTextureHandle slotTex = ring.AcquireNextWriteSlot(out int slotIndex);
                        byte[] expectedPattern = BuildAsymmetricTestPattern(width, height, frameIdx + 100);
                        vkDevice.UpdateTexture2D(slotTex, expectedPattern, rowPitch: width * 4);
                        VulkanZeroCopyFramePacket packet = ring.EndFrameAndBuildPacket(slotIndex);

                        if (frameIdx >= 2)
                        {
                            Assert.False(packet.UsesExternalSemaphores);
                            Assert.False(ring.UsesExternalSemaphores);
                        }

                        byte[] glPresentedTopDown;
                        bool signaledExtSem;
                        using (glCtx.EnterScope())
                        {
                            if (!glInterop.TryGetSurface(packet.GenerationId, out var surface) || surface == null)
                            {
                                Assert.True(ring.TryExportSlot(packet, out var exportInfo));
                                Assert.True(glInterop.TryImportSurface(ref exportInfo, out surface) && surface != null);
                            }

                            Assert.False(surface.HasExternalSemaphores);
                            if (packet.UsesExternalSemaphores && !surface.HasExternalSemaphores)
                            {
                                ring.FlushSlotForNonSemaphoreConsumer(packet);
                            }

                            uint glTex = glInterop.BeginSample(surface);
                            glPresentedTopDown = presenter.BlitAndReadTopDown(glTex, width, height);
                            signaledExtSem = glInterop.EndSample(surface, waitForGlCompletion: !surface.HasExternalSemaphores);
                        }

                        Assert.False(signaledExtSem);
                        ring.NotifyConsumerCompleted(packet, signaledExtSem);

                        byte[] vkTruth = vkDevice.ReadPixels(slotTex, width, height, PreviewTextureFormat.Rgba8Unorm);
                        ComputePixelDiff(vkTruth, glPresentedTopDown, out double mae, out int maxDiff, out string shaVk, out string shaGl);
                        Assert.Equal(0.0, mae);
                        Assert.Equal(0, maxDiff);
                        Assert.Equal(shaVk, shaGl);
                        Assert.Equal(expectedPattern, glPresentedTopDown);
                    }

                    Assert.False(ring.CaptureTelemetry().UsesExternalSemaphores);
                    Assert.Equal(12L, ring.CaptureTelemetry().ZeroCopyFramesPresented);
                }

                using (glCtx.EnterScope())
                {
                    glInterop.ReleaseAllSurfaces();
                }
            }
            finally
            {
                using (glCtx.EnterScope())
                {
                    glInterop?.Dispose();
                }
            }
        }

        // Also verify worker path with mismatched non-semaphore consumer across 6 ping-pong frames without deadlock.
        using (var worker = Scene3DShaderViewWorker.CreateForVulkan(
            new VulkanContextOptions(PreferredAdapterLuid: preferredLuid),
            enableZeroCopyPresent: true))
        {
            for (int i = 0; i < 6; i++)
            {
                var packet = await worker.ScheduleVulkanPresentRenderAsync(
                    128, 72,
                    (dev, target, _, _, _) => dev.ClearColor(target, new NumericsVector4((i + 1) / 8f, 0.25f, 0.75f, 1.0f)));
                if (packet.UsesExternalSemaphores)
                {
                    await worker.FlushVulkanPresentSlotForFenceConsumerAsync(packet);
                }
                await worker.NotifyVulkanPresentConsumerCompletedAsync(packet, consumerSignaledExternalSemaphore: false);
            }

            var stats = worker.CapturePresentationStats();
            Assert.Equal(6L, stats.ZeroCopyFrames);
            Assert.False(stats.UsesExternalSemaphores);
        }

        var handlesAfter = VulkanZeroCopyHandleTracker.CaptureSnapshot();
        Assert.Equal(handlesBefore.ActiveUnclosed, handlesAfter.ActiveUnclosed);
    }

    // -------------------------------------------------------------------------
    // 8. Regression: Async 2-Slot Command Ring + UpdateBuffer Across Consecutive Frames (Zero Race)
    // -------------------------------------------------------------------------

    [Fact]
    public void VulkanZeroCopy_AsyncCommandRing_UpdateBufferAcrossConsecutiveFrames_ZeroDataRaceAndExactPixels()
    {
        string? glReason = null;
        if (!VulkanPreviewDevice.IsAvailable(out string? vkReason) || !OpenGlOffscreenContext.IsAvailable(out glReason))
        {
            _output.WriteLine($"Skipping async UpdateBuffer race regression test: Vulkan={vkReason ?? "ok"}, GL={glReason ?? "ok"}.");
            return;
        }

        using var glCtx = OpenGlOffscreenContext.Create();
        long? preferredLuid = null;
        VulkanGlZeroCopyInterop? glInterop = null;
        using (glCtx.EnterScope())
        {
            glInterop = new VulkanGlZeroCopyInterop(glCtx.GetProcAddress, glCtx.NativeDisplayHandle);
            if (glInterop.HasDeviceLuid) preferredLuid = glInterop.DeviceLuid;
        }

        try
        {
            Assert.True(glInterop.IsAvailable, glInterop.UnavailableReason);
            using var vkDevice = new VulkanPreviewDevice(new VulkanContextOptions(PreferredAdapterLuid: preferredLuid));
            if (!vkDevice.Capabilities.SupportsZeroCopyPresentation)
            {
                _output.WriteLine($"Skipping async UpdateBuffer race test: Vulkan zero-copy unavailable ({vkDevice.ZeroCopyCapabilities.UnavailableReason}).");
                return;
            }

            const int width = 128;
            const int height = 128;
            using var ring = new VulkanZeroCopyPresentRing(vkDevice, slotCount: 2);
            using var presenter = new VulkanGlZeroCopyOffscreenPresenter(glCtx);

            using (vkDevice.EnterContextScope())
            {
                ring.EnsureSize(width, height, PreviewTextureFormat.Rgba8Unorm, forceFallbackReadback: false);

                float[] verts =
                [
                    -1f, -1f, 0f,
                     1f, -1f, 0f,
                     1f,  1f, 0f,
                    -1f,  1f, 0f
                ];
                uint[] indices = [0, 1, 2, 0, 2, 3];
                var vb = vkDevice.CreateBuffer(MemoryMarshal.AsBytes(verts.AsSpan()), PreviewBufferKind.Vertex, mutable: true);
                var ib = vkDevice.CreateBuffer(MemoryMarshal.AsBytes(indices.AsSpan()), PreviewBufferKind.Index);

                // Exercise BOTH:
                // (a) small UBO (16 B -> inline vkCmdUpdateBuffer + pipeline barrier while prior slot is in flight), and
                // (b) >64KB UBO (68 KB -> WaitForBatchSeqIfInFlight before CPU MappedPtr write).
                var smallUbo = vkDevice.CreateBuffer(new byte[16], PreviewBufferKind.Constant, mutable: true);
                var largeUboData = new byte[68 * 1024];
                var largeUbo = vkDevice.CreateBuffer(largeUboData, PreviewBufferKind.Constant, mutable: true);

                var dummyStage = new ShaderPreviewStage([], [], []);
                var pipeline = vkDevice.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: dummyStage,
                    Fragment: dummyStage,
                    State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Off },
                    VertexAttributes: [new PreviewVertexAttribute("POSITION", 0, 0, 3)],
                    VertexStride: 12,
                    NativeVertex: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, BuildPosOnlyVertexSpirV()),
                    NativeFragment: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, BuildUboColorFragmentSpirV())));

                // Pre-import both ring slots once.
                for (int w = 0; w < 2; w++)
                {
                    GpuTextureHandle warmTex = ring.AcquireNextWriteSlot(out int warmSlot);
                    vkDevice.ClearColor(warmTex, new NumericsVector4(0, 0, 0, 1));
                    var warmPacket = ring.EndFrameAndBuildPacket(warmSlot);
                    bool warmSignaled;
                    using (glCtx.EnterScope())
                    {
                        Assert.True(ring.TryExportSlot(warmPacket, out var exp));
                        Assert.True(glInterop.TryImportSurface(ref exp, out var surf) && surf != null);
                        if (warmPacket.UsesExternalSemaphores && !surf.HasExternalSemaphores)
                        {
                            ring.FlushSlotForNonSemaphoreConsumer(warmPacket);
                        }
                        uint glTex = glInterop.BeginSample(surf);
                        presenter.BlitOnly(glTex, width, height);
                        warmSignaled = glInterop.EndSample(surf, waitForGlCompletion: !surf.HasExternalSemaphores);
                    }
                    ring.NotifyConsumerCompleted(warmPacket, warmSignaled);
                }

                // Queue 2 back-to-back async frames at a time (slot 0 in flight while slot 1 overwrites the SAME UBO!),
                // across both small (inline CmdUpdateBuffer) and large (>64KB WaitForBatchSeqIfInFlight) UBOs.
                for (int pass = 0; pass < 2; pass++)
                {
                    bool useLargeUbo = pass == 1;
                    GpuBufferHandle activeUbo = useLargeUbo ? largeUbo : smallUbo;

                    for (int pair = 0; pair < 8; pair++)
                    {
                        int idxA = pair * 2;
                        int idxB = idxA + 1;
                        byte rA = (byte)(32 + (idxA * 13) % 200);
                        byte gA = (byte)(220 - (idxA * 11) % 180);
                        byte bA = (byte)(40 + (idxA * 17) % 190);
                        byte rB = (byte)(230 - (idxB * 13) % 200);
                        byte gB = (byte)(30 + (idxB * 11) % 180);
                        byte bB = (byte)(210 - (idxB * 17) % 190);

                        // Frame A -> slot 0 (submitted ASYNC with waitForFence:false when ext semaphores active!)
                        GpuTextureHandle texA = ring.AcquireNextWriteSlot(out int slotA);
                        UpdateTintUbo(vkDevice, activeUbo, useLargeUbo ? largeUboData : null, rA, gA, bA);
                        vkDevice.ClearColor(texA, new NumericsVector4(0, 0, 0, 1));
                        vkDevice.SetRenderPass(new PreviewRenderPassDesc(texA, default, pipeline, 0, 0, width, height));
                        vkDevice.SetGeometry(vb, ib, 12, PreviewPrimitiveTopology.TriangleList);
                        vkDevice.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, activeUbo);
                        vkDevice.DrawIndexed(6);
                        var packetA = ring.EndFrameAndBuildPacket(slotA);

                        // Immediately overwrite the SAME UBO for Frame B -> slot 1 while Frame A is STILL IN FLIGHT on GPU!
                        GpuTextureHandle texB = ring.AcquireNextWriteSlot(out int slotB);
                        UpdateTintUbo(vkDevice, activeUbo, useLargeUbo ? largeUboData : null, rB, gB, bB);
                        vkDevice.ClearColor(texB, new NumericsVector4(0, 0, 0, 1));
                        vkDevice.SetRenderPass(new PreviewRenderPassDesc(texB, default, pipeline, 0, 0, width, height));
                        vkDevice.SetGeometry(vb, ib, 12, PreviewPrimitiveTopology.TriangleList);
                        vkDevice.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, activeUbo);
                        vkDevice.DrawIndexed(6);
                        var packetB = ring.EndFrameAndBuildPacket(slotB);

                        // Now sample BOTH Frame A and Frame B on GL and assert ZERO cross-frame UBO corruption!
                        byte[] pixelsA;
                        byte[] pixelsB;
                        bool sigA;
                        bool sigB;
                        using (glCtx.EnterScope())
                        {
                            Assert.True(glInterop.TryGetSurface(packetA.GenerationId, out var surfA) && surfA != null);
                            uint glTexA = glInterop.BeginSample(surfA);
                            pixelsA = presenter.BlitAndReadTopDown(glTexA, width, height);
                            sigA = glInterop.EndSample(surfA, waitForGlCompletion: !surfA.HasExternalSemaphores);

                            Assert.True(glInterop.TryGetSurface(packetB.GenerationId, out var surfB) && surfB != null);
                            uint glTexB = glInterop.BeginSample(surfB);
                            pixelsB = presenter.BlitAndReadTopDown(glTexB, width, height);
                            sigB = glInterop.EndSample(surfB, waitForGlCompletion: !surfB.HasExternalSemaphores);
                        }

                        ring.NotifyConsumerCompleted(packetA, sigA);
                        ring.NotifyConsumerCompleted(packetB, sigB);

                        AssertCenterPixelNear(pixelsA, width, height, rA, gA, bA, tolerance: 2);
                        AssertCenterPixelNear(pixelsB, width, height, rB, gB, bB, tolerance: 2);
                    }
                }

                vkDevice.DestroyGraphicsPipeline(pipeline);
                vkDevice.DestroyBuffer(smallUbo);
                vkDevice.DestroyBuffer(largeUbo);
                vkDevice.DestroyBuffer(vb);
                vkDevice.DestroyBuffer(ib);
            }

            using (glCtx.EnterScope())
            {
                glInterop.ReleaseAllSurfaces();
            }
        }
        finally
        {
            using (glCtx.EnterScope())
            {
                glInterop?.Dispose();
            }
        }
    }

    // -------------------------------------------------------------------------
    // 9. Regression: Unsupported GL Import Format & Long WGL Proc Name Guards
    // -------------------------------------------------------------------------

    [Fact]
    public void VulkanZeroCopy_UnsupportedGlImportFormatAndLongWglProcName_FailClosedWithoutLeaks()
    {
        string? glReason = null;
        if (!OpenGlOffscreenContext.IsAvailable(out glReason))
        {
            _output.WriteLine($"Skipping defensive-guard test: GL unavailable ({glReason}).");
            return;
        }

        using var glCtx = OpenGlOffscreenContext.Create();
        using (glCtx.EnterScope())
        {
            // Verify ResolveWglProc / GetProcAddress safely guards empty and >= 128-char proc names without stack overflow.
            Assert.Equal((nint)0, glCtx.GetProcAddress(string.Empty));
            Assert.Equal((nint)0, glCtx.GetProcAddress(new string('A', 128)));
            Assert.Equal((nint)0, glCtx.GetProcAddress(new string('B', 512)));

            using var glInterop = new VulkanGlZeroCopyInterop(glCtx.GetProcAddress, glCtx.NativeDisplayHandle);
            if (!glInterop.IsAvailable || !VulkanPreviewDevice.IsAvailable(out _))
            {
                return;
            }

            long? preferredLuid = glInterop.HasDeviceLuid ? glInterop.DeviceLuid : null;
            using var vkDevice = new VulkanPreviewDevice(new VulkanContextOptions(PreferredAdapterLuid: preferredLuid));
            if (!vkDevice.Capabilities.SupportsZeroCopyPresentation)
            {
                return;
            }

            var handlesBefore = VulkanZeroCopyHandleTracker.CaptureSnapshot();
            using (vkDevice.EnterContextScope())
            {
                GpuTextureHandle slotTex = vkDevice.CreateExportablePresentTexture(64, 64, PreviewTextureFormat.Rgba8Unorm);
                try
                {
                    Assert.True(vkDevice.TryExportTextureZeroCopy(slotTex, out var exportInfo));
                    // Mutate format to unsupported Rgba32Float -> TryImportSurface must reject cleanly AND close all handles!
                    var unsupported = exportInfo with { Format = PreviewTextureFormat.Rgba32Float };
                    Assert.False(glInterop.TryImportSurface(ref unsupported, out var surf));
                    Assert.Null(surf);
                    Assert.False(unsupported.HasValidMemoryHandle);
                }
                finally
                {
                    vkDevice.DestroyTexture(slotTex);
                }
            }

            var handlesAfter = VulkanZeroCopyHandleTracker.CaptureSnapshot();
            Assert.Equal(handlesBefore.ActiveUnclosed, handlesAfter.ActiveUnclosed);
        }
    }

    private static void UpdateTintUbo(VulkanPreviewDevice dev, GpuBufferHandle ubo, byte[]? backingLargeBuffer, byte r, byte g, byte b)
    {
        Span<float> rgba = stackalloc float[4];
        rgba[0] = r / 255f;
        rgba[1] = g / 255f;
        rgba[2] = b / 255f;
        rgba[3] = 1f;
        if (backingLargeBuffer != null)
        {
            MemoryMarshal.AsBytes(rgba).CopyTo(backingLargeBuffer);
            dev.UpdateBuffer(ubo, backingLargeBuffer);
        }
        else
        {
            dev.UpdateBuffer(ubo, MemoryMarshal.AsBytes(rgba));
        }
    }

    private static void AssertCenterPixelNear(byte[] topDownRgba, int width, int height, byte expectedR, byte expectedG, byte expectedB, int tolerance)
    {
        int cx = width / 2;
        int cy = height / 2;
        int o = (cy * width + cx) * 4;
        Assert.InRange(Math.Abs(topDownRgba[o + 0] - expectedR), 0, tolerance);
        Assert.InRange(Math.Abs(topDownRgba[o + 1] - expectedG), 0, tolerance);
        Assert.InRange(Math.Abs(topDownRgba[o + 2] - expectedB), 0, tolerance);
        Assert.Equal(255, topDownRgba[o + 3]);
    }

    private static byte[] BuildPosOnlyVertexSpirV()
    {
        var b = new MiniSpirVBuilder();
        b.EmitCap(1);
        b.EmitMemModel(0, 1);

        uint tVoid = b.TypeVoid();
        uint tFn = b.TypeFunction(tVoid);
        uint tFloat = b.TypeFloat(32);
        uint tVec3 = b.TypeVector(tFloat, 3);
        uint tVec4 = b.TypeVector(tFloat, 4);
        uint tInt = b.TypeInt(32, 1);

        uint tPerVertex = b.TypeStruct(tVec4);
        b.Decorate(tPerVertex, 2);
        b.MemberDecorate(tPerVertex, 0, 11, 0);

        uint ptrOutStruct = b.TypePointer(3, tPerVertex);
        uint ptrOutVec4 = b.TypePointer(3, tVec4);
        uint ptrInVec3 = b.TypePointer(1, tVec3);

        uint outPerVertex = b.Variable(ptrOutStruct, 3);
        uint inPos = b.Variable(ptrInVec3, 1);
        b.Name(inPos, "in_POSITION0");
        b.Decorate(inPos, 30, 0);

        uint c0 = b.ConstantS32(tInt, 0);
        uint c1f = b.ConstantF32(tFloat, 1.0f);

        uint main = b.Function(tVoid, tFn);
        b.Label();
        uint pos = b.Load(tVec3, inPos);
        uint px = b.CompositeExtract(tFloat, pos, 0);
        uint py = b.CompositeExtract(tFloat, pos, 1);
        uint pz = b.CompositeExtract(tFloat, pos, 2);
        uint clip = b.CompositeConstruct(tVec4, px, py, pz, c1f);
        uint posPtr = b.AccessChain(ptrOutVec4, outPerVertex, c0);
        b.Store(posPtr, clip);
        b.Return();
        b.FunctionEnd();

        b.EntryPoint(0, main, "main", outPerVertex, inPos);
        return b.Build();
    }

    private static byte[] BuildUboColorFragmentSpirV()
    {
        var b = new MiniSpirVBuilder();
        b.EmitCap(1);
        b.EmitMemModel(0, 1);

        uint tVoid = b.TypeVoid();
        uint tFn = b.TypeFunction(tVoid);
        uint tFloat = b.TypeFloat(32);
        uint tVec4 = b.TypeVector(tFloat, 4);
        uint tInt = b.TypeInt(32, 1);

        uint tUbo = b.TypeStruct(tVec4);
        b.Decorate(tUbo, 2);
        b.MemberDecorate(tUbo, 0, 35, 0);

        uint ptrUbo = b.TypePointer(2, tUbo);
        uint ptrUboVec4 = b.TypePointer(2, tVec4);
        uint ptrOutVec4 = b.TypePointer(3, tVec4);

        uint uboVar = b.Variable(ptrUbo, 2);
        b.Decorate(uboVar, 34, 0);
        b.Decorate(uboVar, 33, 0);

        uint outColor = b.Variable(ptrOutVec4, 3);
        b.Decorate(outColor, 30, 0);

        uint c0 = b.ConstantS32(tInt, 0);

        uint main = b.Function(tVoid, tFn);
        b.Label();
        uint colorPtr = b.AccessChain(ptrUboVec4, uboVar, c0);
        uint color = b.Load(tVec4, colorPtr);
        b.Store(outColor, color);
        b.Return();
        b.FunctionEnd();

        b.EntryPoint(4, main, "main", outColor);
        b.ExecutionMode(main, 7);
        return b.Build();
    }

    private sealed class MiniSpirVBuilder
    {
        private uint _nextId = 1;
        private readonly List<uint> _cap = new();
        private readonly List<uint> _mem = new();
        private readonly List<uint> _ep = new();
        private readonly List<uint> _em = new();
        private readonly List<uint> _dbg = new();
        private readonly List<uint> _ann = new();
        private readonly List<uint> _typ = new();
        private readonly List<uint> _fn = new();

        private uint Next() => _nextId++;
        private static void Emit(List<uint> dst, uint op, params uint[] ops)
        {
            dst.Add(((uint)(1 + ops.Length) << 16) | op);
            foreach (uint v in ops) dst.Add(v);
        }
        private static uint[] Str(string s)
        {
            byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(s);
            uint[] res = new uint[(utf8.Length + 4) / 4];
            utf8.CopyTo(MemoryMarshal.AsBytes(res.AsSpan()));
            return res;
        }
        public void EmitCap(uint c) => Emit(_cap, 17, c);
        public void EmitMemModel(uint a, uint m) => Emit(_mem, 14, a, m);
        public void EntryPoint(uint model, uint fn, string name, params uint[] ifaces)
        {
            uint[] nw = Str(name);
            var ops = new List<uint>(2 + nw.Length + ifaces.Length) { model, fn };
            ops.AddRange(nw);
            ops.AddRange(ifaces);
            Emit(_ep, 15, ops.ToArray());
        }
        public void ExecutionMode(uint fn, uint mode) => Emit(_em, 16, fn, mode);
        public void Name(uint target, string name)
        {
            uint[] nw = Str(name);
            var ops = new List<uint>(1 + nw.Length) { target };
            ops.AddRange(nw);
            Emit(_dbg, 5, ops.ToArray());
        }
        public void Decorate(uint target, uint dec, params uint[] lits)
        {
            var ops = new uint[2 + lits.Length];
            ops[0] = target; ops[1] = dec; lits.CopyTo(ops, 2);
            Emit(_ann, 71, ops);
        }
        public void MemberDecorate(uint st, uint mem, uint dec, params uint[] lits)
        {
            var ops = new uint[3 + lits.Length];
            ops[0] = st; ops[1] = mem; ops[2] = dec; lits.CopyTo(ops, 3);
            Emit(_ann, 72, ops);
        }
        public uint TypeVoid() { uint id = Next(); Emit(_typ, 19, id); return id; }
        public uint TypeFunction(uint ret) { uint id = Next(); Emit(_typ, 33, id, ret); return id; }
        public uint TypeInt(uint w, uint s) { uint id = Next(); Emit(_typ, 21, id, w, s); return id; }
        public uint TypeFloat(uint w) { uint id = Next(); Emit(_typ, 22, id, w); return id; }
        public uint TypeVector(uint comp, uint cnt) { uint id = Next(); Emit(_typ, 23, id, comp, cnt); return id; }
        public uint TypeStruct(params uint[] mems)
        {
            uint id = Next();
            var ops = new uint[1 + mems.Length]; ops[0] = id; mems.CopyTo(ops, 1);
            Emit(_typ, 30, ops);
            return id;
        }
        public uint TypePointer(uint sc, uint pt) { uint id = Next(); Emit(_typ, 32, id, sc, pt); return id; }
        public uint ConstantS32(uint tid, int v) { uint id = Next(); Emit(_typ, 43, tid, id, unchecked((uint)v)); return id; }
        public uint ConstantF32(uint tid, float v) { uint id = Next(); Emit(_typ, 43, tid, id, BitConverter.SingleToUInt32Bits(v)); return id; }
        public uint Variable(uint pt, uint sc) { uint id = Next(); Emit(_typ, 59, pt, id, sc); return id; }
        public uint Function(uint ret, uint fnt) { uint id = Next(); Emit(_fn, 54, ret, id, 0, fnt); return id; }
        public uint Label() { uint id = Next(); Emit(_fn, 248, id); return id; }
        public uint Load(uint rt, uint ptr) { uint id = Next(); Emit(_fn, 61, rt, id, ptr); return id; }
        public void Store(uint ptr, uint obj) => Emit(_fn, 62, ptr, obj);
        public uint AccessChain(uint rt, uint bp, params uint[] idx)
        {
            uint id = Next();
            var ops = new uint[3 + idx.Length]; ops[0] = rt; ops[1] = id; ops[2] = bp; idx.CopyTo(ops, 3);
            Emit(_fn, 65, ops);
            return id;
        }
        public uint CompositeConstruct(uint rt, params uint[] comps)
        {
            uint id = Next();
            var ops = new uint[2 + comps.Length]; ops[0] = rt; ops[1] = id; comps.CopyTo(ops, 2);
            Emit(_fn, 80, ops);
            return id;
        }
        public uint CompositeExtract(uint rt, uint comp, uint idx) { uint id = Next(); Emit(_fn, 81, rt, id, comp, idx); return id; }
        public void Return() => Emit(_fn, 253);
        public void FunctionEnd() => Emit(_fn, 56);
        public byte[] Build()
        {
            var words = new List<uint>(64) { 0x07230203u, 0x00010000u, 0u, _nextId, 0u };
            words.AddRange(_cap); words.AddRange(_mem); words.AddRange(_ep); words.AddRange(_em);
            words.AddRange(_dbg); words.AddRange(_ann); words.AddRange(_typ); words.AddRange(_fn);
            var bytes = new byte[words.Count * 4];
            MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(words)).CopyTo(bytes);
            return bytes;
        }
    }

    private static byte[] BuildAsymmetricTestPattern(int width, int height, int frameSeed)
    {
        var pixels = new byte[checked(width * height * 4)];
        int shift = (frameSeed * 37) & 0xFF;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int o = (y * width + x) * 4;
                // Distinct asymmetric quadrant markers + continuous gradients to detect any flip or swizzle.
                byte r = (byte)((x * 255 / Math.Max(1, width - 1) + shift) & 0xFF);
                byte g = (byte)((y * 255 / Math.Max(1, height - 1)) & 0xFF);
                byte b = (byte)((x < width / 2 ? 40 : 210) ^ (y < height / 2 ? 0 : 95));
                pixels[o + 0] = r;
                pixels[o + 1] = g;
                pixels[o + 2] = b;
                pixels[o + 3] = 255;
            }
        }
        return pixels;
    }

    private static void ComputePixelDiff(
        byte[] a,
        byte[] b,
        out double mae,
        out int maxDiff,
        out string shaA,
        out string shaB)
    {
        Assert.Equal(a.Length, b.Length);
        long sumAbs = 0;
        int max = 0;
        for (int i = 0; i < a.Length; i++)
        {
            int d = Math.Abs(a[i] - b[i]);
            sumAbs += d;
            if (d > max) max = d;
        }
        mae = a.Length > 0 ? (double)sumAbs / a.Length : 0.0;
        maxDiff = max;
        shaA = Convert.ToHexString(SHA256.HashData(a));
        shaB = Convert.ToHexString(SHA256.HashData(b));
    }

    private static void ComputeStats(double[] samples, out double median, out double p95, out double p99, out double mean)
    {
        var sorted = (double[])samples.Clone();
        Array.Sort(sorted);
        double sum = 0;
        for (int i = 0; i < sorted.Length; i++) sum += sorted[i];
        mean = sorted.Length > 0 ? sum / sorted.Length : 0.0;
        median = Percentile(sorted, 0.50);
        p95 = Percentile(sorted, 0.95);
        p99 = Percentile(sorted, 0.99);
    }

    private static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 0) return 0.0;
        double idx = p * (sorted.Length - 1);
        int lo = (int)Math.Floor(idx);
        int hi = Math.Min(sorted.Length - 1, lo + 1);
        double frac = idx - lo;
        return sorted[lo] * (1.0 - frac) + sorted[hi] * frac;
    }

    private static void CaptureProcessMemory(out long workingSet, out long privateBytes)
    {
        using var proc = Process.GetCurrentProcess();
        proc.Refresh();
        workingSet = proc.WorkingSet64;
        privateBytes = proc.PrivateMemorySize64;
    }

    private sealed record HandleLeakStressResult(
        int Cycles,
        long HandlesExported,
        long HandlesClosed,
        long HandlesTransferredToGl,
        long TrackerActiveHandleDelta,
        int OsHandlesBefore,
        int OsHandlesAfter,
        int OsHandleDelta,
        long PostGcHeapBeforeBytes,
        long PostGcHeapAfterBytes,
        long PostGcHeapDeltaBytes);

    private sealed record ResolutionBenchEntry(
        int Width,
        int Height,
        int TimedFrames,
        double MedianMs,
        double P95Ms,
        double P99Ms,
        double MeanMs,
        double Fps,
        long GpuToCpuBytesPerFrame,
        double GpuToCpuBandwidthMBps,
        double GcAllocBytesPerFrame,
        long WorkingSetBytes,
        long PrivateMemoryBytes,
        double ParityMae,
        int ParityMaxDiff,
        string ParityVkSha256,
        string ParityGlSha256);

    private sealed record BenchReport(
        string Platform,
        string VulkanDevice,
        string OpenGlRenderer,
        string OpenGlApi,
        string ZeroCopyHandleType,
        bool ExternalSemaphores,
        string Mode,
        int TimedFramesPerResolution,
        List<ResolutionBenchEntry> Resolutions,
        HandleLeakStressResult? HandleLeakStress500);
}
