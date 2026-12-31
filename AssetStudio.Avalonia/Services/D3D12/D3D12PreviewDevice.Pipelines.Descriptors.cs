using System;
using System.Collections.Generic;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice
{
    private sealed class VisibleHeap
    {
        public nint Pointer;
        public nuint Cpu;
        public ulong Gpu;
        public uint Increment;
        public int Used, Capacity, Limit;
    }

    private readonly struct SamplerKey(ReadOnlyMemory<PreviewSamplerDesc> states) : IEquatable<SamplerKey>
    {
        private readonly ReadOnlyMemory<PreviewSamplerDesc> _states = states;
        public bool Equals(SamplerKey other) => _states.Span.SequenceEqual(other._states.Span);
        public override bool Equals(object? obj) => obj is SamplerKey other && Equals(other);
        public override int GetHashCode()
        {
            HashCode hash = new();
            foreach (ref readonly var entry in _states.Span) hash.Add(entry);
            return hash.ToHashCode();
        }
    }

    private sealed class DescriptorPages
    {
        public readonly VisibleHeap Views = new(), Samplers = new();
        public readonly Dictionary<SamplerKey, ulong> SamplerTables = [];
        public PreviewSamplerDesc[] SamplerEntries = [];
        public nint BoundViews, BoundSamplers, GraphicsRoot, ComputeRoot, Pipeline;
    }

    private PreviewSamplerDesc[] _samplerScratch = [];
    private ulong[] _samplerTables = [];
    internal long DescriptorWrites { get; private set; }
    internal long SamplerWrites { get; private set; }
    internal long DescriptorHeapSwitches { get; private set; }
    internal long RootChanges { get; private set; }
    internal long DescriptorReuses { get; private set; }

    private sealed class TableSnapshot(int count)
    {
        internal readonly (Binding Binding, nint Pointer)[] Entries = new (Binding, nint)[count];
        internal nint Heap;
        internal ulong Submission, Handle;
    }

    private bool MatchReadTable(PipelineLayout layout, int index, VisibleHeap heap, out ulong handle)
    {
        handle = 0;
        var ranges = layout.Tables[index].Ranges;
        layout.LastViews ??= new TableSnapshot?[layout.Tables.Length];
        ref var snapshot = ref layout.LastViews[index];
        if (snapshot == null)
        {
            int length = 0;
            foreach (var range in ranges)
            {
                if (range.Kind == RangeKind.Uav) return false;
                length = checked(length + range.Count);
            }
            snapshot = new(length);
        }
        bool matches = snapshot.Heap == heap.Pointer && snapshot.Submission == _submitted;
        int cursor = 0;
        foreach (var range in ranges)
        {
            for (int i = 0; i < range.Count; ++i)
            {
                _bindings.TryGetValue(new(range.Stage, range.Kind, range.Slot + i), out var binding);
                nint pointer = binding.Id == 0 ? 0 : Get(binding.Id).Ptr;
                ref var prior = ref snapshot.Entries[cursor++];
                if (prior.Binding == binding && prior.Pointer == pointer) continue;
                // A later binding can fail validation before the replacement table is written.
                snapshot.Heap = 0;
                matches = false;
                prior = (binding, pointer);
            }
        }
        if (matches) handle = snapshot.Handle;
        return matches;
    }

    private static void DestroyPages(DescriptorPages? pages)
    {
        if (pages == null) return;
        Release(pages.Views.Pointer);
        Release(pages.Samplers.Pointer);
    }

    private void OnSubmittedDescriptors()
    {
        // Rewinding bookkeeping does not modify heap contents. The frame's fence
        // gates the next recording that can allocate from either of these pages.
        if (_recording?.Pages is not { } pages) return;
        pages.Views.Used = pages.Samplers.Used = 0;
        pages.GraphicsRoot = pages.ComputeRoot = pages.Pipeline = 0;
        pages.BoundViews = pages.BoundSamplers = 0;
        pages.SamplerTables.Clear();
    }

    private bool ReserveTable(VisibleHeap heap, int type, int count)
    {
        if (heap.Capacity - heap.Used >= count) return false;
        if (heap.Increment == 0)
        {
            heap.Increment = Increment(type);
            // OPTIONS19 can expose larger heaps than the core D3D12 binding tiers.
            int? reported = Optional(48, 10, type == 0 ? 8 : 6);
            heap.Limit = reported is > 0 ? reported.Value : type == 0 ? 1_000_000 : 2048;
        }
        if (count > heap.Limit)
            throw new NotSupportedException($"A descriptor table needs {count} entries, above the device limit {heap.Limit}.");
        int page = checked((int)(65536 / heap.Increment));
        int capacity = (int)Math.Min(heap.Limit, Math.Max(count, (long)heap.Capacity + page));
        nint next = CreateHeap(type, capacity, visible: true);
        try
        {
            Name(next, type == 0 ? "AssetStudio CBV/SRV/UAV" : "AssetStudio samplers");
            Retire(heap.Pointer);
        }
        catch { Release(next); throw; }
        heap.Pointer = next;
        heap.Cpu = CpuStart(next);
        heap.Gpu = GpuStart(next);
        heap.Capacity = capacity;
        heap.Used = 0;
        return true;
    }

    private void PrepareSamplerTables(DescriptorPages pages, PipelineLayout layout)
    {
        if (layout.Samplers == 0) return;
        var heap = pages.Samplers;
        if (heap.Capacity == 0 || layout.Samplers > heap.Limit)
            ReserveTable(heap, 1, layout.Samplers);
        if (_samplerScratch.Length < layout.Samplers) _samplerScratch = new PreviewSamplerDesc[layout.Samplers];
        if (_samplerTables.Length < layout.Tables.Length) _samplerTables = new ulong[layout.Tables.Length];
        if (pages.SamplerEntries.Length < heap.Capacity) pages.SamplerEntries = new PreviewSamplerDesc[heap.Capacity];

        for (int i = 0; i < layout.Tables.Length; i++)
        {
            var table = layout.Tables[i];
            if (!table.Samplers) continue;
            int count = 0;
            foreach (var range in table.Ranges)
                for (int element = 0; element < range.Count; element++)
                {
                    var key = new RegisterKey(range.Stage, RangeKind.Sampler, range.Slot + element);
                    // Samplers have no null descriptor. Initialize gaps according to the preview contract.
                    _samplerScratch[count++] = _bindings.TryGetValue(key, out var binding)
                        ? _samplerHandles[binding.Id].Description
                        : new(2, 1, Comparison: range.Comparison);
                }
            if (pages.SamplerTables.TryGetValue(new(_samplerScratch.AsMemory(0, count)), out _samplerTables[i]))
                continue;

            if (heap.Capacity - heap.Used < count)
            {
                // All tables for one draw must point into the same visible heap. Resolve them again
                // on the fresh page before binding any handles, including those that were cache hits.
                ReserveTable(heap, 1, layout.Samplers);
                pages.SamplerTables.Clear();
                if (pages.SamplerEntries.Length < heap.Capacity) pages.SamplerEntries = new PreviewSamplerDesc[heap.Capacity];
                i = -1;
                continue;
            }
            int start = heap.Used;
            for (int j = 0; j < count; j++)
            {
                var desc = _samplerScratch[j];
                var sampler = _samplerStates.TryGetValue(desc, out var entry) ? entry.State : MakeSampler(desc);
                nuint cpu = heap.Cpu + (nuint)(start + j) * heap.Increment;
                ((delegate* unmanaged[Stdcall]<nint, SamplerState*, nuint, void>)V(_device)[22])(_device, &sampler, cpu);
                pages.SamplerEntries[start + j] = desc;
            }
            _samplerTables[i] = heap.Gpu + (ulong)start * heap.Increment;
            pages.SamplerTables.Add(new(pages.SamplerEntries.AsMemory(start, count)), _samplerTables[i]);
            heap.Used += count;
            DescriptorWrites += count;
            SamplerWrites += count;
        }
    }

    private void BindTables(PipelineLayout layout, nint pipeline, bool compute)
    {
        var frame = Current;
        var pages = frame.Pages ??= new();
        var list = frame.Commands;
        if (pages.Pipeline != pipeline)
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, void>)V(list)[25])(list, pipeline);
            pages.Pipeline = pipeline;
        }
        ref nint bound = ref (compute ? ref pages.ComputeRoot : ref pages.GraphicsRoot);
        if (bound != layout.Signature)
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, void>)V(list)[compute ? 29 : 30])(list, layout.Signature);
            bound = layout.Signature;
            RootChanges++;
        }
        if (layout.Tables.Length == 0) return;
        ReserveTable(pages.Views, 0, layout.Views);
        PrepareSamplerTables(pages, layout);
        if (pages.BoundViews != pages.Views.Pointer || pages.BoundSamplers != pages.Samplers.Pointer)
        {
            nint* heaps = stackalloc nint[2];
            int count = 0;
            if (pages.Views.Pointer != 0) heaps[count++] = pages.Views.Pointer;
            if (pages.Samplers.Pointer != 0) heaps[count++] = pages.Samplers.Pointer;
            ((delegate* unmanaged[Stdcall]<nint, int, nint*, void>)V(list)[28])(list, count, heaps);
            pages.BoundViews = pages.Views.Pointer;
            pages.BoundSamplers = pages.Samplers.Pointer;
            DescriptorHeapSwitches++;
        }
        for (int i = 0; i < layout.Tables.Length; i++)
        {
            var table = layout.Tables[i];
            ulong handle;
            if (table.Samplers)
                handle = _samplerTables[i];
            else
            {
                var heap = pages.Views;
                handle = 0;
                bool reuse = _cachePassState && MatchReadTable(layout, i, heap, out handle);
                ulong offset = (ulong)heap.Used * heap.Increment;
                if (!reuse) handle = heap.Gpu + offset;
                nuint cpu = heap.Cpu + (nuint)offset;
                foreach (var range in table.Ranges)
                {
                    for (int element = 0; element < range.Count; element++)
                    {
                        WriteBinding(layout, range, range.Slot + element, reuse ? 0 : cpu);
                        cpu += heap.Increment;
                    }
                    if (reuse) DescriptorReuses += range.Count;
                    else
                    {
                        heap.Used += range.Count;
                        DescriptorWrites += range.Count;
                    }
                }
                if (!reuse && layout.LastViews?[i] is { } snapshot)
                {
                    snapshot.Heap = heap.Pointer;
                    snapshot.Submission = _submitted;
                    snapshot.Handle = handle;
                }
            }
            ((delegate* unmanaged[Stdcall]<nint, int, ulong, void>)V(list)[compute ? 31 : 32])(list, i, handle);
        }
    }
}
