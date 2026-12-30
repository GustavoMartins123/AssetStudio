using System;
using AssetStudio.Avalonia.Services.Vulkan;
using Xunit;

namespace AssetStudio.Tests;

public sealed class VulkanBindingIndexTests
{
    [Fact]
    public void ReplacingMaterialsDoesNotAllocateReverseLinksPerDraw()
    {
        var index = new VulkanBindingIndex<int, (int Stage, int Slot)>();
        static void BindAndClear(VulkanBindingIndex<int, (int Stage, int Slot)> links, int resource)
        {
            links.Track(resource, (1, 0));
            links.Track(resource, (1, 0));
            links.Track(resource, (1, 7));
            links.Track(resource, (2, 7));
            links.Untrack(resource, (1, 7));
            links.Untrack(resource, (1, 0));
            links.Untrack(resource, (2, 7));
            links.Track(resource, (2, 3));
            links.Clear();
        }

        BindAndClear(index, 0);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 1; i <= 10000; i++) BindAndClear(index, i);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.False(index.TryGetValue(10000, out _));
    }

    [Fact]
    public void DestroyingTextureDetachesItsBindingsWithoutAffectingOtherResources()
    {
        var index = new VulkanBindingIndex<int, (int Stage, int Slot)>();
        index.Track(10, (0, 5));
        index.Track(10, (1, 5));
        index.Track(20, (1, 7));
        index.Untrack(10, (1, 5));
        Assert.True(index.Remove(10, out var detached));
        index.Track(30, (0, 5));
        index.Track(30, (0, 6));
        Assert.Equal((0, 5), Assert.Single(detached));
        Assert.True(index.TryGetValue(20, out var unchanged));
        Assert.Equal((1, 7), Assert.Single(unchanged));
        Assert.False(index.TryGetValue(10, out _));
        index.Clear();
        index.Track(10, (2, 1));
        Assert.True(index.TryGetValue(10, out var next));
        Assert.Equal((2, 1), Assert.Single(next));
        Assert.Equal((0, 5), Assert.Single(detached));
    }
}
