using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using AssetStudio.Shaders.SpirV;
using Smolv;

namespace AssetStudio;

internal sealed record UnityShaderSnippet(int Slot, int Offset, byte[]? Bytes, SpirvProgram? Module, ShaderIssue? Error);

internal static class UnityShaderPayload
{
    internal static ShaderStageKind ToUnity(this SpirvStage stage) => stage switch
    {
        SpirvStage.Vertex => ShaderStageKind.Vertex, SpirvStage.Fragment => ShaderStageKind.Fragment,
        SpirvStage.Hull => ShaderStageKind.Hull, SpirvStage.Domain => ShaderStageKind.Domain,
        SpirvStage.Geometry => ShaderStageKind.Geometry, SpirvStage.Compute => ShaderStageKind.Compute,
        _ => throw new InvalidDataException($"Unknown execution model {stage}.")
    };

    internal static SpirvStage ToSpirv(this ShaderStageKind stage) => stage switch
    {
        ShaderStageKind.Vertex => SpirvStage.Vertex, ShaderStageKind.Fragment => SpirvStage.Fragment,
        ShaderStageKind.Hull => SpirvStage.Hull, ShaderStageKind.Domain => SpirvStage.Domain,
        ShaderStageKind.Geometry => SpirvStage.Geometry, ShaderStageKind.Compute => SpirvStage.Compute,
        _ => throw new InvalidDataException($"Unknown shader stage {stage}.")
    };

    private readonly record struct Interval(int Slot, int Start, int Length)
    {
        internal long End => (long)Start + Length;
    }

    internal static List<UnityShaderSnippet> Extract(ReadOnlySpan<byte> program, CancellationToken token = default)
    {
        var results = new List<UnityShaderSnippet>();
        if (program.Length < sizeof(uint)) return [Failure(-1, 0, "Missing shader header.")];
        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(program);
        if (magic is SmolvDecoder.SmolHeaderMagic or SmolvDecoder.SpirVHeaderMagic or 0x03022307)
            return [ReadSnippet(program, new(-1, 0, program.Length), token)];

        const int legacyTable = sizeof(int) + 5 * (sizeof(int) * 2);
        const int extendedTable = legacyTable + sizeof(int) * 2;
        if (program.Length < legacyTable) return [Failure(-1, 0, "Truncated Unity shader table.")];
        var intervals = new List<Interval>();
        int first = program.Length;
        for (int slot = 0; slot < 6; slot++)
        {
            if (slot == 5 && (first < extendedTable || program.Length < extendedTable)) break;
            var pair = program[(4 + slot * 8)..];
            int start = BinaryPrimitives.ReadInt32LittleEndian(pair);
            int size = BinaryPrimitives.ReadInt32LittleEndian(pair[4..]);
            if (size == 0) continue;
            if (start < legacyTable || size < 0 || start > program.Length - size)
            {
                results.Add(Failure(slot, start, "Invalid Unity snippet bounds."));
                continue;
            }
            first = Math.Min(first, start);
            intervals.Add(new(slot, start, size));
        }
        foreach (var range in intervals)
        {
            bool overlap = intervals.Any(other => other.Slot != range.Slot &&
                other.Start < range.End && range.Start < other.End);
            results.Add(overlap ? Failure(range.Slot, range.Start, "Overlapping Unity shader snippets.")
                : ReadSnippet(program.Slice(range.Start, range.Length), range, token));
        }
        if (results.Count == 0) results.Add(Failure(-1, 0, "No Unity shader snippets."));
        return results;
    }

    private static UnityShaderSnippet ReadSnippet(ReadOnlySpan<byte> data, Interval range, CancellationToken token)
    {
        if (token.IsCancellationRequested)
            return new(range.Slot, range.Start, null, null, new(ShaderStatus.Cancelled, "Extraction cancelled."));
        if (!TryUnpack(data, out var bytes)) return Failure(range.Slot, range.Start, "Invalid SPIR-V or SMOL-V data.");
        var read = SpirvProgram.Read(bytes, token);
        if (!read.IsSuccess) return new(range.Slot, range.Start, bytes, null, read.Error);
        if (read.Value.Entries.IsEmpty) return Failure(range.Slot, range.Start, "No supported entry point in shader.");
        return new(range.Slot, range.Start, bytes, read.Value, null);
    }

    internal static bool TryUnpack(ReadOnlySpan<byte> data, out byte[] bytes)
    {
        bytes = [];
        if (data.Length < 20) return false;
        if (BinaryPrimitives.ReadUInt32LittleEndian(data) == 0x03022307)
        {
            if (data.Length % 4 != 0) return false;
            bytes = new byte[data.Length];
            for (int n = 0; n < data.Length; n += 4)
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(n), BinaryPrimitives.ReadUInt32BigEndian(data[n..]));
            return true;
        }
        return MultiIrShaderExtractor.TryDecodeSmolv(data, out bytes);
    }

    internal static InvalidDataException Error(UnityShaderSnippet snippet) =>
        new($"Shader slot {snippet.Slot}, offset {snippet.Offset}, word {snippet.Error?.Word}: {snippet.Error?.Message}");

    private static UnityShaderSnippet Failure(int slot, int offset, string message) =>
        new(slot, offset, null, null, new(ShaderStatus.Invalid, message, Operation: "Unity"));
}
