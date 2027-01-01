using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Shaders.Caching;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice
{
    internal const int PushConstantRegisterSpace = 999;
    internal const int PushConstantRegister = 0;
    internal const int MaxRootCbvDeclaredBytes = 4096;

    internal enum TableKind : byte { Srv, Uav, Cbv, Sampler }

    private readonly record struct Table(
        int RootIndex,
        ShaderPreviewProgramKind Stage,
        TableKind Kind,
        BindingRange[] Ranges,
        int TotalSlots)
    {
        public bool Samplers => Kind == TableKind.Sampler;
    }

    private readonly record struct RootCbvBinding(
        int RootIndex,
        ShaderPreviewProgramKind Stage,
        int Register,
        int Space,
        int Slot,
        int ConstantByteSize);

    private readonly record struct RootSrvBinding(
        int RootIndex,
        ShaderPreviewProgramKind Stage,
        int Register,
        int Space,
        int Slot,
        int Stride,
        bool AllStages);

    private sealed class PipelineLayout(
        bool isCompute,
        int parameterCount,
        int pushConstantRootIndex,
        int pushConstantDwords,
        RootCbvBinding[] rootCbvs,
        RootSrvBinding[] rootSrvs,
        Table[] tables,
        int views,
        int samplers,
        bool usesResourceDescriptorHeap,
        bool usesSamplerDescriptorHeap,
        bool hasUavs)
    {
        public readonly bool IsCompute = isCompute;
        public readonly int ParameterCount = parameterCount;
        public readonly int PushConstantRootIndex = pushConstantRootIndex;
        public readonly int PushConstantDwords = pushConstantDwords;
        public readonly RootCbvBinding[] RootCbvs = rootCbvs;
        public readonly RootSrvBinding[] RootSrvs = rootSrvs;
        public readonly Table[] Tables = tables;
        public readonly int Views = views, Samplers = samplers;
        public readonly bool UsesResourceDescriptorHeap = usesResourceDescriptorHeap;
        public readonly bool UsesSamplerDescriptorHeap = usesSamplerDescriptorHeap;
        public readonly bool HasUavs = hasUavs;
        public ShaderContentDigest StructureDigest;
        public ShaderContentDigest SignatureDigest;
        public nint Signature;
        public PersistentSrvTableCache?[]? PersistentSrvCaches;
    }

    private sealed class SignatureEntry(nint native, ShaderContentDigest blobDigest)
    {
        public readonly nint Native = native;
        public readonly ShaderContentDigest BlobDigest = blobDigest;
        public int References = 1;
    }

    private readonly struct ReflectedStageInput(
        ShaderPreviewProgramKind stage,
        StageReflection reflection,
        bool isEngineInternal)
    {
        public readonly ShaderPreviewProgramKind Stage = stage;
        public readonly StageReflection Reflection = reflection;
        public readonly bool IsEngineInternal = isEngineInternal;
    }

    private sealed class StageBucket(ShaderPreviewProgramKind stage)
    {
        public readonly ShaderPreviewProgramKind Stage = stage;
        public readonly List<BindingRange> Srvs = [];
        public readonly List<BindingRange> Uavs = [];
        public readonly List<BindingRange> ScalarCbvs = [];
        public readonly List<BindingRange> OverflowCbvs = [];
        public readonly List<BindingRange> Samplers = [];
        public readonly List<BindingRange> RootCbvs = [];
    }

    private readonly Dictionary<ShaderContentDigest, SignatureEntry> _signatures = [];
    internal bool UseRootCbvs { get; init; }
    internal long RootSignatureCacheHits { get; private set; }
    internal long RootSignatureCacheMisses { get; private set; }

    private void AddStage(List<ReflectedStageInput> stages, ShaderPreviewProgramKind stage, byte[]? bytes,
        ShaderPreviewComputeKernel? kernel = null, bool isEngineInternal = false)
    {
        if (bytes == null) return;
        stages.Add(new(stage, ReflectStage(bytes, stage, kernel, allowDynamicHeaps: BindlessEnabled), isEngineInternal));
    }

    private static int StageVisibility(ShaderPreviewProgramKind stage) => stage switch
    {
        ShaderPreviewProgramKind.Compute => 0,
        ShaderPreviewProgramKind.Vertex => 1,
        ShaderPreviewProgramKind.Hull => 2,
        ShaderPreviewProgramKind.Domain => 3,
        ShaderPreviewProgramKind.Geometry => 4,
        ShaderPreviewProgramKind.Pixel => 5,
        _ => throw new InvalidDataException("Invalid shader visibility.")
    };

    private static bool MatchesStaticSampler(in BindingRange range, ReadOnlySpan<StaticSamplerDesc> staticSamplers)
    {
        if (range.Count != 1 || staticSamplers.IsEmpty) return false;
        int stageVis = StageVisibility(range.Stage);
        for (int i = 0; i < staticSamplers.Length; i++)
        {
            ref readonly var s = ref staticSamplers[i];
            if (s.Register == range.Register && s.Space == range.Space && (s.Visibility == 0 || s.Visibility == stageVis))
                return true;
        }
        return false;
    }

    private PipelineLayout CreateLayout(List<ReflectedStageInput> stages, bool graphics,
        ReadOnlySpan<StaticSamplerDesc> staticSamplers = default)
    {
        bool usesResourceHeap = false;
        bool usesSamplerHeap = false;
        bool hasUavs = false;
        int pushConstantDwords = 0;

        bool allEngineInternal = stages.Count > 0;
        var buckets = new List<StageBucket>(stages.Count);
        for (int s = 0; s < stages.Count; s++)
        {
            var item = stages[s];
            allEngineInternal &= item.IsEngineInternal;
            var refl = item.Reflection;
            usesResourceHeap |= refl.UsesResourceDescriptorHeap;
            usesSamplerHeap |= refl.UsesSamplerDescriptorHeap;
            if (refl.Ranges.Length == 0) continue;

            var bucket = new StageBucket(item.Stage);
            foreach (var range in refl.Ranges)
            {
                if (range.Kind == RangeKind.Cbv && range.Space == PushConstantRegisterSpace)
                {
                    if (range.Register != PushConstantRegister || range.Count != 1)
                        throw new NotSupportedException($"Root constant space {PushConstantRegisterSpace} only supports scalar register b{PushConstantRegister}.");
                    int dwords = Math.Max(1, (range.ConstantByteSize + 3) / 4);
                    if (dwords > pushConstantDwords) pushConstantDwords = dwords;
                    continue;
                }
                switch (range.Kind)
                {
                    case RangeKind.Srv:
                        bucket.Srvs.Add(range);
                        break;
                    case RangeKind.Uav:
                        bucket.Uavs.Add(range);
                        hasUavs = true;
                        break;
                    case RangeKind.Cbv:
                        // Large constant buffers (> 1 page / 4 KiB, e.g. instancing or bone arrays)
                        // are commonly bound with partial SetConstantBufferRange slices; keep them
                        // in the CBV descriptor table so hardware bounds checks clamp OOB reads
                        // without GPU padding copies or mid-pass barriers.
                        if (range.Count == 1 && range.ConstantByteSize is > 0 and <= MaxRootCbvDeclaredBytes)
                            bucket.ScalarCbvs.Add(range);
                        else
                            bucket.OverflowCbvs.Add(range);
                        break;
                    case RangeKind.Sampler:
                        if (!MatchesStaticSampler(in range, staticSamplers))
                            bucket.Samplers.Add(range);
                        break;
                }
            }
            buckets.Add(bucket);
        }

        List<BindingRange> sharedRootSrvCandidates = [];
        if (graphics && allEngineInternal)
        {
            StageBucket? vsBucket = null;
            StageBucket? psBucket = null;
            for (int i = 0; i < buckets.Count; i++)
            {
                if (buckets[i].Stage == ShaderPreviewProgramKind.Vertex) vsBucket = buckets[i];
                else if (buckets[i].Stage == ShaderPreviewProgramKind.Pixel) psBucket = buckets[i];
            }
            if (vsBucket != null && psBucket != null && vsBucket.Srvs.Count > 0 && psBucket.Srvs.Count > 0)
            {
                for (int v = vsBucket.Srvs.Count - 1; v >= 0; v--)
                {
                    var vr = vsBucket.Srvs[v];
                    if (vr.Count != 1 || vr.Dimension is not (Dxbc.DxbcResourceDimension.StructuredBuffer or Dxbc.DxbcResourceDimension.RawBuffer))
                        continue;
                    int pIdx = -1;
                    for (int p = 0; p < psBucket.Srvs.Count; p++)
                    {
                        var pr = psBucket.Srvs[p];
                        if (pr.Count == 1 && pr.Register == vr.Register && pr.Space == vr.Space &&
                            pr.Dimension == vr.Dimension && pr.Stride == vr.Stride)
                        {
                            pIdx = p;
                            break;
                        }
                    }
                    if (pIdx >= 0)
                    {
                        sharedRootSrvCandidates.Add(vr);
                        vsBucket.Srvs.RemoveAt(v);
                        psBucket.Srvs.RemoveAt(pIdx);
                    }
                }
                if (sharedRootSrvCandidates.Count > 1)
                    sharedRootSrvCandidates.Sort(static (a, c) => (a.Space, a.Register).CompareTo((c.Space, c.Register)));
            }
        }

        int reservedDwords = pushConstantDwords + sharedRootSrvCandidates.Count * 2;
        for (int i = 0; i < buckets.Count; i++)
        {
            var b = buckets[i];
            if (b.Srvs.Count > 0) reservedDwords++;
            if (b.Uavs.Count > 0) reservedDwords++;
            if (b.Samplers.Count > 0) reservedDwords++;
            if (b.ScalarCbvs.Count > 0 || b.OverflowCbvs.Count > 0) reservedDwords++;
        }
        if (reservedDwords > 64)
            throw new NotSupportedException("Root signature exceeds 64 DWORDs.");

        int remainingBudget = 64 - reservedDwords;
        for (int i = 0; i < buckets.Count; i++)
        {
            var b = buckets[i];
            if (b.ScalarCbvs.Count == 0) continue;
            if (!UseRootCbvs)
            {
                b.OverflowCbvs.AddRange(b.ScalarCbvs);
                b.OverflowCbvs.Sort(static (a, c) => (a.Space, a.Register).CompareTo((c.Space, c.Register)));
                continue;
            }
            if (b.OverflowCbvs.Count == 0)
            {
                int promoteAllNetCost = b.ScalarCbvs.Count * 2 - 1;
                if (promoteAllNetCost <= remainingBudget)
                {
                    b.RootCbvs.AddRange(b.ScalarCbvs);
                    remainingBudget -= promoteAllNetCost;
                    continue;
                }
            }
            int canPromote = Math.Min(b.ScalarCbvs.Count, remainingBudget / 2);
            for (int c = 0; c < b.ScalarCbvs.Count; c++)
            {
                if (c < canPromote) b.RootCbvs.Add(b.ScalarCbvs[c]);
                else b.OverflowCbvs.Add(b.ScalarCbvs[c]);
            }
            remainingBudget -= canPromote * 2;
            if (b.OverflowCbvs.Count > 1)
                b.OverflowCbvs.Sort(static (a, c) => (a.Space, a.Register).CompareTo((c.Space, c.Register)));
        }

        List<RootCbvBinding> rootCbvs = [];
        List<RootSrvBinding> rootSrvs = [];
        List<Table> tables = [];
        int paramIndex = 0;
        int pushConstantRootIndex = -1;
        if (pushConstantDwords > 0)
            pushConstantRootIndex = paramIndex++;

        for (int i = 0; i < buckets.Count; i++)
        {
            var b = buckets[i];
            for (int c = 0; c < b.RootCbvs.Count; c++)
            {
                var r = b.RootCbvs[c];
                rootCbvs.Add(new(paramIndex++, b.Stage, r.Register, r.Space, r.Slot, r.ConstantByteSize));
            }
        }

        for (int s = 0; s < sharedRootSrvCandidates.Count; s++)
        {
            var r = sharedRootSrvCandidates[s];
            rootSrvs.Add(new(paramIndex++, ShaderPreviewProgramKind.Vertex, r.Register, r.Space, r.Slot, r.Stride, AllStages: true));
        }

        int views = 0, samplers = 0, rangeCount = 0;
        for (int i = 0; i < buckets.Count; i++)
            AddTable(buckets[i].Stage, TableKind.Srv, buckets[i].Srvs);
        for (int i = 0; i < buckets.Count; i++)
            AddTable(buckets[i].Stage, TableKind.Uav, buckets[i].Uavs);
        for (int i = 0; i < buckets.Count; i++)
            AddTable(buckets[i].Stage, TableKind.Cbv, buckets[i].OverflowCbvs);
        for (int i = 0; i < buckets.Count; i++)
            AddTable(buckets[i].Stage, TableKind.Sampler, buckets[i].Samplers);

        void AddTable(ShaderPreviewProgramKind stage, TableKind kind, List<BindingRange> list)
        {
            if (list.Count == 0) return;
            int total = 0;
            for (int j = 0; j < list.Count; j++) total = checked(total + list[j].Count);
            if (kind == TableKind.Sampler) samplers = checked(samplers + total);
            else views = checked(views + total);
            rangeCount = checked(rangeCount + list.Count);
            tables.Add(new(paramIndex++, stage, kind, list.ToArray(), total));
        }

        if (paramIndex > 64)
            throw new NotSupportedException("Root signature exceeds 64 parameters.");

        int flags = graphics ? 1 : 0;
        if (usesResourceHeap) flags |= 0x400;
        if (usesSamplerHeap) flags |= 0x800;

        var layout = new PipelineLayout(
            isCompute: !graphics,
            parameterCount: paramIndex,
            pushConstantRootIndex: pushConstantRootIndex,
            pushConstantDwords: pushConstantDwords,
            rootCbvs: rootCbvs.ToArray(),
            rootSrvs: rootSrvs.ToArray(),
            tables: tables.ToArray(),
            views: views,
            samplers: samplers,
            usesResourceDescriptorHeap: usesResourceHeap,
            usesSamplerDescriptorHeap: usesSamplerHeap,
            hasUavs: hasUavs);

        int rangeSize = RootSignatureVersion == 2 ? 6 : 5;
        // Static descriptors with volatile data keep driver descriptor prefetching active while
        // remaining GBV-clean across mid-command-list RT/UAV/Copy transitions on the same root slot.
        int rootDescriptorFlags = RootSignatureVersion == 2 ? 2 : 0;
        var structureDigest = ComputeStructureDigest(
            RootSignatureVersion, flags, pushConstantDwords, rootDescriptorFlags,
            layout.RootCbvs, layout.RootSrvs, layout.Tables, staticSamplers);
        layout.StructureDigest = structureDigest;

        if (_signatures.TryGetValue(structureDigest, out var existing))
        {
            existing.References++;
            layout.SignatureDigest = existing.BlobDigest;
            layout.Signature = existing.Native;
            RootSignatureCacheHits++;
            return layout;
        }

        int[] words = rangeCount > 0 ? new int[checked(rangeSize * rangeCount)] : [];
        RootParameter* parameters = stackalloc RootParameter[Math.Max(1, paramIndex)];
        fixed (int* descriptors = words)
        fixed (StaticSamplerDesc* staticSamplerPtr = staticSamplers)
        {
            int cursor = 0;
            if (pushConstantRootIndex >= 0)
            {
                parameters[pushConstantRootIndex] = new RootParameter
                {
                    Type = 1,
                    Constants = new()
                    {
                        Register = PushConstantRegister,
                        Space = PushConstantRegisterSpace,
                        Num32BitValues = pushConstantDwords
                    },
                    Visibility = 0
                };
            }

            for (int c = 0; c < layout.RootCbvs.Length; c++)
            {
                var cbv = layout.RootCbvs[c];
                parameters[cbv.RootIndex] = new RootParameter
                {
                    Type = 2,
                    Descriptor = new()
                    {
                        Register = cbv.Register,
                        Space = cbv.Space,
                        Flags = rootDescriptorFlags
                    },
                    Visibility = StageVisibility(cbv.Stage)
                };
            }

            for (int s = 0; s < layout.RootSrvs.Length; s++)
            {
                var srv = layout.RootSrvs[s];
                parameters[srv.RootIndex] = new RootParameter
                {
                    Type = 3,
                    Descriptor = new()
                    {
                        Register = srv.Register,
                        Space = srv.Space,
                        Flags = rootDescriptorFlags
                    },
                    Visibility = srv.AllStages ? 0 : StageVisibility(srv.Stage)
                };
            }

            for (int i = 0; i < layout.Tables.Length; i++)
            {
                var table = layout.Tables[i];
                // Overflow/table CBVs keep DESCRIPTORS_VOLATILE | DATA_VOLATILE; SRV/UAV ranges keep
                // static-descriptor prefetching while preserving hardware and GBV buffer bounds checks.
                int rangeFlags = table.Kind switch
                {
                    TableKind.Sampler => 0,
                    TableKind.Cbv => 3,
                    _ => 0x10002
                };
                parameters[table.RootIndex] = new RootParameter
                {
                    Type = 0,
                    Table = new() { Count = table.Ranges.Length, Ranges = descriptors + cursor },
                    Visibility = StageVisibility(table.Stage)
                };
                foreach (var range in table.Ranges)
                {
                    words[cursor++] = (int)range.Kind;
                    words[cursor++] = range.Count;
                    words[cursor++] = range.Register;
                    words[cursor++] = range.Space;
                    if (rangeSize == 6) words[cursor++] = rangeFlags;
                    words[cursor++] = -1;
                }
            }

            var signature = new VersionedSignature
            {
                Version = RootSignatureVersion,
                Description = new()
                {
                    Count = paramIndex,
                    Parameters = paramIndex > 0 ? parameters : null,
                    Samplers = staticSamplers.Length,
                    StaticSamplers = staticSamplers.IsEmpty ? null : staticSamplerPtr,
                    Flags = flags
                }
            };
            nint blob = 0, error = 0;
            try
            {
                int hr = RootSignatureVersion == 2
                    ? D3D12SerializeVersionedRootSignature(&signature, &blob, &error)
                    : D3D12SerializeRootSignature(&signature.Description, 1, &blob, &error);
                if (hr < 0)
                {
                    string? message = error == 0 ? null : Marshal.PtrToStringUTF8(BlobData(error), checked((int)BlobSize(error)));
                    Check(hr, $"SerializeRootSignature {message}");
                }
                nint data = BlobData(blob);
                nuint size = BlobSize(blob);
                var blobDigest = ShaderContentDigest.Compute(new ReadOnlySpan<byte>((void*)data, checked((int)size)));
                Guid iid = new("c54a6b66-72df-4ee8-8be5-a946a1429214");
                nint native = 0;
                Check(((delegate* unmanaged[Stdcall]<nint, uint, nint, nuint, Guid*, nint*, int>)V(_device)[16])
                    (_device, 0, data, size, &iid, &native), "CreateRootSignature");
                try { _signatures.Add(structureDigest, new(native, blobDigest)); }
                catch { Release(native); throw; }
                layout.SignatureDigest = blobDigest;
                layout.Signature = native;
                RootSignatureCacheMisses++;
                return layout;
            }
            finally
            {
                Release(error);
                Release(blob);
            }
        }

        static nint BlobData(nint obj) => ((delegate* unmanaged[Stdcall]<nint, nint>)V(obj)[3])(obj);
        static nuint BlobSize(nint obj) => ((delegate* unmanaged[Stdcall]<nint, nuint>)V(obj)[4])(obj);
    }

    private static ShaderContentDigest ComputeStructureDigest(
        int version,
        int flags,
        int pushConstantDwords,
        int rootDescriptorFlags,
        RootCbvBinding[] rootCbvs,
        RootSrvBinding[] rootSrvs,
        Table[] tables,
        ReadOnlySpan<StaticSamplerDesc> staticSamplers)
    {
        using var builder = ShaderDigestBuilder.Create();
        builder.AppendInt32(version);
        builder.AppendInt32(flags);
        builder.AppendInt32(pushConstantDwords);
        builder.AppendInt32(rootDescriptorFlags);
        builder.AppendInt32(rootCbvs.Length);
        for (int i = 0; i < rootCbvs.Length; i++)
        {
            var cbv = rootCbvs[i];
            builder.AppendInt32(cbv.RootIndex);
            builder.AppendInt32(StageVisibility(cbv.Stage));
            builder.AppendInt32(cbv.Register);
            builder.AppendInt32(cbv.Space);
        }
        builder.AppendInt32(rootSrvs.Length);
        for (int i = 0; i < rootSrvs.Length; i++)
        {
            var srv = rootSrvs[i];
            builder.AppendInt32(srv.RootIndex);
            builder.AppendInt32(srv.AllStages ? 0 : StageVisibility(srv.Stage));
            builder.AppendInt32(srv.Register);
            builder.AppendInt32(srv.Space);
        }
        builder.AppendInt32(tables.Length);
        for (int i = 0; i < tables.Length; i++)
        {
            var table = tables[i];
            builder.AppendInt32(table.RootIndex);
            builder.AppendInt32(StageVisibility(table.Stage));
            builder.AppendByte((byte)table.Kind);
            builder.AppendInt32(table.Ranges.Length);
            for (int r = 0; r < table.Ranges.Length; r++)
            {
                var range = table.Ranges[r];
                builder.AppendInt32((int)range.Kind);
                builder.AppendInt32(range.Count);
                builder.AppendInt32(range.Register);
                builder.AppendInt32(range.Space);
            }
        }
        builder.AppendInt32(staticSamplers.Length);
        for (int i = 0; i < staticSamplers.Length; i++)
        {
            ref readonly var s = ref staticSamplers[i];
            builder.AppendInt32(s.Filter);
            builder.AppendInt32(s.U);
            builder.AppendInt32(s.V);
            builder.AppendInt32(s.W);
            builder.AppendInt32(BitConverter.SingleToInt32Bits(s.Bias));
            builder.AppendInt32(s.Anisotropy);
            builder.AppendInt32(s.Comparison);
            builder.AppendInt32(s.BorderColor);
            builder.AppendInt32(BitConverter.SingleToInt32Bits(s.MinLod));
            builder.AppendInt32(BitConverter.SingleToInt32Bits(s.MaxLod));
            builder.AppendInt32(s.Register);
            builder.AppendInt32(s.Space);
            builder.AppendInt32(s.Visibility);
        }
        return builder.Finish();
    }

    private void DestroyLayout(PipelineLayout layout)
    {
        if (!_signatures.TryGetValue(layout.StructureDigest, out var entry)) return;
        if (--entry.References == 0)
        {
            _signatures.Remove(layout.StructureDigest);
            RetireCommandSignaturesForRoot(entry.Native);
            Retire(entry.Native);
        }
    }
}
