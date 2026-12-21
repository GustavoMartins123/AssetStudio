using System;
using System.Collections.Generic;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal readonly record struct BatchDescriptorKey(ulong SetLayout, ulong SignatureHash, int ElementCount);

/// <summary>One primary recording and its transient descriptor identities. Advance only after submission succeeds.</summary>
internal sealed unsafe class VulkanCommandBatch(VulkanContext context)
{
    internal nint Command { get; private set; }
    internal bool IsOpen => Command != 0;
    internal ulong Sequence { get; private set; } = 1;
    internal readonly Dictionary<BatchDescriptorKey, ulong> DescriptorCache = new();

    internal nint Begin()
    {
        if (!IsOpen) Command = context.BeginOneShot();
        return Command;
    }

    internal void Submit(bool waitForCompletion, ulong waitSemaphore = 0, ulong signalSemaphore = 0)
    {
        try
        {
            context.EndAndSubmitOneShotWithSync(waitSemaphore, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT,
                signalSemaphore, waitForCompletion, Sequence);
        }
        finally
        {
            Close();
        }
    }

    internal int SubmitReadback()
    {
        try
        {
            return context.EndAndSubmitOneShotAsync(Sequence);
        }
        finally
        {
            Close();
        }
    }

    internal void Advance() => Sequence++;

    internal void Abandon()
    {
        if (!IsOpen) return;
        _ = context.Api.EndCommandBuffer(Command);
        Close();
    }

    private void Close()
    {
        Command = 0;
        DescriptorCache.Clear();
    }
}
