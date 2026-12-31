using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Shaders.Caching;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice
{
    private readonly record struct Table(ShaderPreviewProgramKind Stage, bool Samplers, BindingRange[] Ranges);

    private sealed class PipelineLayout(Table[] tables, int views, int samplers)
    {
        public readonly Table[] Tables = tables;
        internal TableSnapshot?[]? LastViews;
        public readonly int Views = views, Samplers = samplers;
        public ShaderContentDigest SignatureDigest;
        public nint Signature;
    }

    private sealed class SignatureEntry(nint native)
    {
        public readonly nint Native = native;
        public int References = 1;
    }

    private readonly Dictionary<ShaderContentDigest, SignatureEntry> _signatures = [];

    private static void AddStage(List<Table> tables, ShaderPreviewProgramKind stage, byte[]? bytes,
        ShaderPreviewComputeKernel? kernel = null)
    {
        if (bytes == null) return;
        var ranges = ReflectBindings(bytes, stage, kernel);
        if (ranges.Length == 0) return;
        int split = Array.FindIndex(ranges, static r => r.Kind == RangeKind.Sampler);
        if (split < 0)
        {
            tables.Add(new(stage, false, ranges));
            return;
        }
        if (split > 0) tables.Add(new(stage, false, ranges[..split]));
        tables.Add(new(stage, true, split == 0 ? ranges : ranges[split..]));
    }

    private PipelineLayout CreateLayout(List<Table> tables, bool graphics)
    {
        int rangeCount = 0, views = 0, samplers = 0;
        foreach (var table in tables)
        {
            rangeCount = checked(rangeCount + table.Ranges.Length);
            foreach (var range in table.Ranges)
            {
                if (table.Samplers) samplers = checked(samplers + range.Count);
                else views = checked(views + range.Count);
            }
        }
        // Each stage contributes at most one view table and one sampler table, one DWORD each.
        if (tables.Count > 64) throw new NotSupportedException("Root signature exceeds 64 DWORDs.");
        var layout = new PipelineLayout(tables.ToArray(), views, samplers);
        int rangeSize = RootSignatureVersion == 2 ? 6 : 5;
        int[] words = new int[checked(rangeSize * rangeCount)];
        RootParameter* parameters = stackalloc RootParameter[tables.Count];
        fixed (int* descriptors = words)
        {
            int cursor = 0;
            for (int i = 0; i < tables.Count; ++i)
            {
                var table = tables[i];
                parameters[i] = new RootParameter
                {
                    Table = new() { Count = table.Ranges.Length, Ranges = descriptors + cursor },
                    Visibility = table.Stage switch
                    {
                        ShaderPreviewProgramKind.Compute => 0,
                        ShaderPreviewProgramKind.Vertex => 1,
                        ShaderPreviewProgramKind.Hull => 2,
                        ShaderPreviewProgramKind.Domain => 3,
                        ShaderPreviewProgramKind.Geometry => 4,
                        ShaderPreviewProgramKind.Pixel => 5,
                        _ => throw new InvalidDataException("Invalid shader visibility.")
                    }
                };
                foreach (var range in table.Ranges)
                {
                    words[cursor++] = (int)range.Kind;
                    words[cursor++] = range.Count;
                    words[cursor++] = range.Register;
                    words[cursor++] = range.Space;
                    if (rangeSize == 6) words[cursor++] = table.Samplers ? 1 : 3;
                    words[cursor++] = -1; // D3D12_DESCRIPTOR_RANGE_OFFSET_APPEND
                }
            }
            var signature = new VersionedSignature
            {
                Version = RootSignatureVersion,
                Description = new() { Count = tables.Count, Parameters = parameters, Flags = graphics ? 1 : 0 }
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
                layout.SignatureDigest = ShaderContentDigest.Compute(new ReadOnlySpan<byte>((void*)data, checked((int)size)));
                if (_signatures.TryGetValue(layout.SignatureDigest, out var entry))
                {
                    entry.References++;
                    layout.Signature = entry.Native;
                }
                else
                {
                    Guid iid = new("c54a6b66-72df-4ee8-8be5-a946a1429214");
                    nint native = 0;
                    Check(((delegate* unmanaged[Stdcall]<nint, uint, nint, nuint, Guid*, nint*, int>)V(_device)[16])
                        (_device, 0, data, size, &iid, &native), "CreateRootSignature");
                    try { _signatures.Add(layout.SignatureDigest, new(native)); }
                    catch { Release(native); throw; }
                    layout.Signature = native;
                }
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

    private void DestroyLayout(PipelineLayout layout)
    {
        var entry = _signatures[layout.SignatureDigest];
        if (--entry.References == 0)
        {
            _signatures.Remove(layout.SignatureDigest);
            Retire(entry.Native);
        }
    }
}
