#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Format = AssetStudio.MeshHelper.VertexFormat;

namespace AssetStudio.Editing;

public static partial class MeshEditor
{
    private sealed record PackedVertexPayload(
        ChannelInfo[] Channels, byte[] VertexBufferBytes, SkinPayload Skin, MeshVertexLayout Layout);

    internal sealed record VertexWriteProof(MeshVertexLayout Layout, string StreamPath, byte[] Digest);

    private static float[]? Attribute(MeshReplacementSpec spec, int channel) => channel switch
    {
        0 => spec.Positions,
        1 => spec.Normals,
        2 => spec.Tangents,
        3 => spec.Colors,
        >= 4 and <= 11 => spec.GetUV(channel - 4),
        12 => spec.BoneWeights,
        _ => throw new ArgumentOutOfRangeException(nameof(channel))
    };

    private static int Width(int channel) => channel switch
    {
        0 or 1 => 3,
        >= 4 and <= 11 => 2,
        _ => 4
    };

    // A change in vertex count affects stream starts, never the per-vertex offsets.
    // For a new skinned layout use the three groups from the official weighted mesh.
    internal static MeshVertexLayout PlanVertices(MeshVertexLayout source, MeshReplacementSpec spec, int[] version)
    {
        source.Validate(version);
        if (source.Streams.Count > 4 || source.Channels.Skip(14).Any(c => c.Dimension != 0))
            throw new InvalidDataException("Mesh uses unsupported vertex streams or semantics.");
        bool Has(int channel) => channel == 13 ? spec.BoneIndices != null : Attribute(spec, channel) != null;
        bool multi = source.Streams.Count > 1;
        bool addSkin = multi && Has(12) && !source.Channels.Any(c => c.Index == 12 && c.Dimension > 0);
        bool variable = spec.InfluencesPerVertex > 4;
        bool sameSet = source.Channels.Count == 14 && source.Channels.All(c => Has(c.Index) == (c.Dimension > 0));
        int firstUv = source.Channels.Where(c => c.Index is >= 4 and < 12 && c.Dimension > 0)
            .Select(c => (int)c.Stream).DefaultIfEmpty(0).First();
        var channels = new MeshVertexChannelLayout[14];
        for (int i = 0; i < channels.Length; i++)
        {
            var old = i < source.Channels.Count ? source.Channels[i] : null;
            if (!Has(i))
            {
                channels[i] = old is { Dimension: 0 } ? old : new(i, 0, 0, 0, 0);
                continue;
            }

            var format = i switch
            {
                12 when variable => Format.UNorm16,
                13 when variable => Format.UInt16,
                13 => Format.UInt32,
                _ => Format.Float
            };
            if (!addSkin && old is { Dimension: > 0 })
            {
                bool compatibleWidth = old.Dimension == Width(i)
                    || (i is 0 or 1 && old.Dimension == 4 && old.DimensionFlags == 0x30);
                bool compatibleSkin = i < 12 || !variable || old.Format == (byte)format;
                bool compatibleFormat = CanPreserveFormat(i, MeshHelper.ToVertexFormat(old.Format, version), old.Format, spec);
                if (compatibleWidth && compatibleSkin && compatibleFormat)
                {
                    channels[i] = old;
                    continue;
                }
                sameSet = false;
            }

            int stream = addSkin ? (i >= 12 ? 2 : i >= 3 ? 1 : 0)
                : old is { Dimension: > 0 } ? old.Stream
                : i is >= 4 and < 12 ? firstUv : 0;
            channels[i] = new(i, checked((byte)stream), 0, (byte)format, checked((byte)Width(i)));
        }

        // Remove empty streams only when an entire group was removed. A channel
        // still in the same group keeps its order relative to the other attributes.
        int[] groups = channels.Where(c => c.Dimension != 0).Select(c => (int)c.Stream).Distinct().Order().ToArray();
        if (sameSet)
        {
            for (int s = 0; s < groups.Length && sameSet; s++)
            {
                if (groups[s] != s)
                {
                    sameSet = false;
                    break;
                }
                int expectedOffset = 0;
                foreach (var c in channels.Where(c => c.Dimension > 0 && c.Stream == groups[s]).OrderBy(c => c.Offset))
                {
                    if (c.Offset != expectedOffset)
                    {
                        sameSet = false;
                        break;
                    }
                    expectedOffset = checked(expectedOffset + c.Dimension * (int)MeshHelper.GetFormatSize((Format)c.Format));
                }
                if (sameSet && (uint)expectedOffset != source.Streams[s].Stride)
                    sameSet = false;
            }
        }
        var streams = new MeshVertexStreamLayout[groups.Length];
        int size = 0;
        for (int s = 0; s < groups.Length; s++)
        {
            int stride = 0;
            uint mask = 0;
            foreach (var c in channels.Where(c => c.Dimension > 0 && c.Stream == groups[s])
                         .OrderBy(c => sameSet ? c.Offset : c.Index).ToArray())
            {
                channels[c.Index] = c with { Stream = checked((byte)s), Offset = checked((byte)stride) };
                stride = checked(stride + c.Dimension * (int)MeshHelper.GetFormatSize((Format)c.Format));
                if (stride > byte.MaxValue)
                    throw new InvalidDataException($"Vertex stream {s} stride exceeds 255 bytes.");
                mask |= 1u << c.Index;
            }
            size = checked(size + 15) & ~15;
            int bytes = checked(stride * spec.VertexCount);
            streams[s] = new(s, (uint)size, (uint)stride, mask, (ulong)bytes);
            size = checked(size + bytes);
        }
        var plan = new MeshVertexLayout(checked((uint)spec.VertexCount), channels, streams, size, "", 0, 0);
        plan.Validate(version);
        return plan;
    }

    private static bool CanPreserveFormat(int channel, Format oldFormat, byte rawFormat, MeshReplacementSpec spec)
    {
        if ((byte)oldFormat != rawFormat) return false;
        if (channel == 13)
        {
            uint maxAllowed = oldFormat switch
            {
                Format.UInt8 => byte.MaxValue,
                Format.UInt16 => ushort.MaxValue,
                Format.UInt32 => uint.MaxValue,
                _ => 0u
            };
            if (maxAllowed == 0u) return false;
            // Remapped joint indices in BuildSkin can occupy any slot in [0, BindPoses.Length - 1].
            if (spec.BindPoses.Length > 0 && (uint)(spec.BindPoses.Length - 1) > maxAllowed)
                return false;
            var indices = spec.BoneIndices!;
            for (int i = 0; i < indices.Length; i++)
                if (indices[i] > maxAllowed) return false;
            return true;
        }

        var values = Attribute(spec, channel)!;
        return oldFormat switch
        {
            Format.Float => true,
            Format.Float16 => FitsFloat16(values),
            Format.UNorm8 or Format.UNorm16 => FitsNormalized(values, 0f, 1f),
            Format.SNorm8 or Format.SNorm16 => FitsNormalized(values, -1f, 1f),
            _ => false
        };
    }

    private static bool FitsFloat16(float[] values)
    {
        float maxHalf = (float)Half.MaxValue;
        for (int i = 0; i < values.Length; i++)
        {
            float v = values[i];
            if (!float.IsFinite(v) || v < -maxHalf || v > maxHalf)
                return false;
        }
        return true;
    }

    private static bool FitsNormalized(float[] values, float min, float max)
    {
        for (int i = 0; i < values.Length; i++)
        {
            float v = values[i];
            if (!float.IsFinite(v) || v < min || v > max)
                return false;
        }
        return true;
    }

    private static PackedVertexPayload BuildPackedVertexPayload(
        MeshReplacementSpec spec,
        Mesh current,
        Stream cabStream,
        SerializedFile serializedFile,
        IReadOnlyList<ObjectInfo> objectList,
        ObjectInfo targetInfo,
        bool isBigEndian)
    {
        var plan = PlanVertices(MeshVertexLayout.From(current), spec, current.version);
        var skin = BuildSkin(spec, current, cabStream, serializedFile, objectList, targetInfo);
        var buffer = new byte[plan.InlineDataSize];
        var channels = new ChannelInfo[plan.Channels.Count];
        foreach (var channel in plan.Channels)
        {
            int i = channel.Index;
            channels[i] = new ChannelInfo
            {
                stream = channel.Stream, offset = channel.Offset, format = channel.Format,
                dimension = channel.Dimension, dimensionFlags = channel.DimensionFlags
            };
            if (channel.Dimension == 0) continue;
            var stream = plan.Streams[channel.Stream];
            var format = (Format)channel.Format;
            int componentSize = (int)MeshHelper.GetFormatSize(format);
            int width = Width(i);
            var values = i == 13 ? null : i == 12 ? skin.TopWeights : Attribute(spec, i);
            for (int vertex = 0; vertex < spec.VertexCount; vertex++)
            {
                int row = checked((int)stream.Offset + vertex * (int)stream.Stride + channel.Offset);
                for (int k = 0; k < width; k++)
                {
                    Span<byte> dst = buffer.AsSpan(row + k * componentSize, componentSize);
                    int index = vertex * width + k;
                    if (i == 13) WriteJoint(dst, format, skin.IndexData[index], isBigEndian);
                    else WriteAttribute(dst, format, values![index], isBigEndian);
                }
            }
        }
        return new(channels, buffer, skin, plan);
    }

    private static void WriteJoint(Span<byte> dst, Format format, uint value, bool isBigEndian)
    {
        switch (format)
        {
            case Format.UInt8: dst[0] = checked((byte)value); break;
            case Format.UInt16: EndianWriteHelper.WriteUInt16(dst, checked((ushort)value), isBigEndian); break;
            case Format.UInt32: EndianWriteHelper.WriteUInt32(dst, value, isBigEndian); break;
            default: throw new InvalidDataException($"Unsupported joint format {format}.");
        }
    }

    private static int Quantize(float value, int scale, bool signed)
    {
        if (!float.IsFinite(value) || value < (signed ? -1 : 0) || value > 1)
            throw new InvalidDataException($"Attribute value {value} exceeds its normalized range.");
        return (int)MathF.Round(value * scale);
    }

    private static void WriteAttribute(Span<byte> dst, Format format, float value, bool isBigEndian)
    {
        switch (format)
        {
            case Format.Float: EndianWriteHelper.WriteSingle(dst, value, isBigEndian); break;
            case Format.Float16:
                var half = (Half)value;
                if (!Half.IsFinite(half)) throw new InvalidDataException("Attribute exceeds Float16 range.");
                EndianWriteHelper.WriteHalf(dst, half, isBigEndian);
                break;
            case Format.UNorm8: dst[0] = (byte)Quantize(value, 255, false); break;
            case Format.SNorm8: dst[0] = unchecked((byte)Quantize(value, 127, true)); break;
            case Format.UNorm16: EndianWriteHelper.WriteUInt16(dst, (ushort)Quantize(value, 65535, false), isBigEndian); break;
            case Format.SNorm16: EndianWriteHelper.WriteInt16(dst, (short)Quantize(value, 32767, true), isBigEndian); break;
            default: throw new InvalidDataException($"Unsupported vertex format {format}.");
        }
    }

    private static float StoredValue(float value, Format format) => format switch
    {
        Format.Float => value,
        Format.Float16 => (float)(Half)value,
        Format.UNorm8 => Quantize(value, 255, false) / 255f,
        Format.SNorm8 => Quantize(value, 127, true) / 127f,
        Format.UNorm16 => Quantize(value, 65535, false) / 65535f,
        Format.SNorm16 => Quantize(value, 32767, true) / 32767f,
        _ => throw new InvalidDataException($"Unsupported vertex format {format}.")
    };
}
