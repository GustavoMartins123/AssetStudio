using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal readonly struct BatchDescriptorKey(ulong setLayout, ulong signatureHash, int elementCount, int arenaOffset)
{
    internal readonly ulong SetLayout = setLayout;
    internal readonly ulong SignatureHash = signatureHash;
    internal readonly int ElementCount = elementCount;
    internal readonly int ArenaOffset = arenaOffset;
}

/// <summary>One primary recording and its transient descriptor identities. Advance only after submission succeeds.</summary>
internal sealed unsafe class VulkanCommandBatch(VulkanContext context)
{
    private readonly BatchDescriptorKeyComparer _descriptorCache = new();

    internal nint Command { get; private set; }
    internal bool IsOpen => Command != 0;
    internal ulong Sequence { get; private set; } = 1;

    internal bool TryGetCachedDescriptorSet(ulong setLayout, ulong signatureHash, List<ulong> elements, out ulong set)
    {
        var probe = new BatchDescriptorKey(setLayout, signatureHash, elements.Count, arenaOffset: -1);
        _descriptorCache.ProbeScratch = elements;
        try
        {
            return _descriptorCache.Map.TryGetValue(probe, out set);
        }
        finally
        {
            _descriptorCache.ProbeScratch = null;
        }
    }

    internal void CacheDescriptorSet(ulong setLayout, ulong signatureHash, List<ulong> elements, ulong set)
    {
        int offset = _descriptorCache.Arena.Count;
        if (elements.Count > 0)
        {
            _descriptorCache.Arena.AddRange(CollectionsMarshal.AsSpan(elements));
        }
        var key = new BatchDescriptorKey(setLayout, signatureHash, elements.Count, offset);
        _descriptorCache.Map[key] = set;
    }

    internal nint Begin()
    {
        if (!IsOpen)
        {
            context.EnableTimelineSync();
            Command = context.BeginOneShot();
        }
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

    internal (int Slot, ulong Signal) SubmitReadback()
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
        context.AbandonPrePassTransferCommandBuffer();
        if (!IsOpen) return;
        // Disposal releases the pool after the device is idle. An abandoned
        // recording can still be inside a render pass and must not be ended.
        Close();
    }

    private void Close()
    {
        Command = 0;
        _descriptorCache.Map.Clear();
        _descriptorCache.Arena.Clear();
    }

    private sealed class BatchDescriptorKeyComparer : IEqualityComparer<BatchDescriptorKey>
    {
        internal readonly List<ulong> Arena = new(256);
        internal readonly Dictionary<BatchDescriptorKey, ulong> Map;
        internal List<ulong>? ProbeScratch;

        internal BatchDescriptorKeyComparer()
        {
            Map = new Dictionary<BatchDescriptorKey, ulong>(this);
        }

        public bool Equals(BatchDescriptorKey x, BatchDescriptorKey y)
        {
            if (x.SetLayout != y.SetLayout ||
                x.SignatureHash != y.SignatureHash ||
                x.ElementCount != y.ElementCount)
            {
                return false;
            }
            if (x.ElementCount == 0)
            {
                return true;
            }
            ReadOnlySpan<ulong> spanX = ResolveSpan(x);
            ReadOnlySpan<ulong> spanY = ResolveSpan(y);
            return spanX.SequenceEqual(spanY);
        }

        public int GetHashCode(BatchDescriptorKey key) =>
            HashCode.Combine(key.SetLayout, key.SignatureHash, key.ElementCount);

        private ReadOnlySpan<ulong> ResolveSpan(BatchDescriptorKey key) =>
            key.ArenaOffset < 0
                ? CollectionsMarshal.AsSpan(ProbeScratch!).Slice(0, key.ElementCount)
                : CollectionsMarshal.AsSpan(Arena).Slice(key.ArenaOffset, key.ElementCount);
    }
}
