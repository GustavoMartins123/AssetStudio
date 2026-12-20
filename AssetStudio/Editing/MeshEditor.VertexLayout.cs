#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Format = AssetStudio.MeshHelper.VertexFormat;

namespace AssetStudio.Editing;

public static partial class MeshEditor
{
    private enum VertexSemantic
    {
        Position = 0,
        Normal = 1,
        Tangent = 2,
        Color = 3,
        UV0 = 4,
        UV1 = 5,
        UV2 = 6,
        UV3 = 7,
        UV4 = 8,
        UV5 = 9,
        UV6 = 10,
        UV7 = 11,
        BoneWeights = 12,
        BoneIndices = 13
    }

    private sealed record PackedVertexPayload(
        ChannelInfo[] Channels, byte[] VertexBufferBytes, SkinPayload Skin, MeshVertexLayout Layout);

    internal sealed record VertexWriteProof(MeshVertexLayout Layout, string StreamPath, byte[] Digest);

    private static UnityFormatProfile CreateLayoutProfile(int[] version) => new(
        SerializedFileFormatVersion.Unknown_9,
        version,
        BuildTarget.StandaloneWindows64,
        isBigEndian: false);

    private static void ValidateSpecForProfile(MeshReplacementSpec spec, UnityFormatProfile profile)
    {
        if (!profile.HasMeshVertexData)
        {
            throw new NotSupportedException("Mesh editing requires Unity 3.5 or newer with explicit m_VertexData.");
        }
        if (spec.BlendShapes.Length > 0 && !profile.HasMeshBlendShapes)
        {
            throw new NotSupportedException("Mesh blend shapes require Unity 4.1 or newer.");
        }
        if (spec.InfluencesPerVertex > 4 && !profile.HasMeshBonesAabb)
        {
            throw new NotSupportedException("Variable bone count weights (> 4 influences per vertex) require Unity 2019.1 or newer.");
        }
        if (profile.MeshChannelSchema == MeshChannelSchema.Channels6_4x)
        {
            for (int uv = 2; uv < 8; uv++)
            {
                if (spec.GetUV(uv) != null)
                {
                    throw new NotSupportedException("UV channels 2-7 require Unity 5.0 or newer.");
                }
            }
        }
        else if (profile.MeshChannelSchema == MeshChannelSchema.Channels8_5xTo2017)
        {
            for (int uv = 4; uv < 8; uv++)
            {
                if (spec.GetUV(uv) != null)
                {
                    throw new NotSupportedException("UV channels 4-7 require Unity 2018.1 or newer.");
                }
            }
        }
    }

    private static int GetChannelCount(MeshChannelSchema schema) => schema switch
    {
        MeshChannelSchema.Channels6_4x => 6,
        MeshChannelSchema.Channels8_5xTo2017 => 8,
        MeshChannelSchema.Channels14_2018Plus => 14,
        _ => throw new NotSupportedException($"Mesh vertex channel schema '{schema}' is not supported.")
    };

    private static VertexSemantic SemanticForChannel(MeshChannelSchema schema, int channel) => schema switch
    {
        MeshChannelSchema.Channels14_2018Plus => channel switch
        {
            0 => VertexSemantic.Position,
            1 => VertexSemantic.Normal,
            2 => VertexSemantic.Tangent,
            3 => VertexSemantic.Color,
            >= 4 and <= 11 => VertexSemantic.UV0 + (channel - 4),
            12 => VertexSemantic.BoneWeights,
            13 => VertexSemantic.BoneIndices,
            _ => throw new ArgumentOutOfRangeException(nameof(channel))
        },
        MeshChannelSchema.Channels8_5xTo2017 => channel switch
        {
            0 => VertexSemantic.Position,
            1 => VertexSemantic.Normal,
            2 => VertexSemantic.Color,
            3 => VertexSemantic.UV0,
            4 => VertexSemantic.UV1,
            5 => VertexSemantic.UV2,
            6 => VertexSemantic.UV3,
            7 => VertexSemantic.Tangent,
            _ => throw new ArgumentOutOfRangeException(nameof(channel))
        },
        MeshChannelSchema.Channels6_4x => channel switch
        {
            0 => VertexSemantic.Position,
            1 => VertexSemantic.Normal,
            2 => VertexSemantic.Color,
            3 => VertexSemantic.UV0,
            4 => VertexSemantic.UV1,
            5 => VertexSemantic.Tangent,
            _ => throw new ArgumentOutOfRangeException(nameof(channel))
        },
        _ => throw new NotSupportedException($"Mesh vertex channel schema '{schema}' is not supported.")
    };

    private static bool IsUvSemantic(VertexSemantic semantic) => semantic is >= VertexSemantic.UV0 and <= VertexSemantic.UV7;

    private static float[]? Attribute(MeshReplacementSpec spec, VertexSemantic semantic) => semantic switch
    {
        VertexSemantic.Position => spec.Positions,
        VertexSemantic.Normal => spec.Normals,
        VertexSemantic.Tangent => spec.Tangents,
        VertexSemantic.Color => spec.Colors,
        >= VertexSemantic.UV0 and <= VertexSemantic.UV7 => spec.GetUV((int)(semantic - VertexSemantic.UV0)),
        VertexSemantic.BoneWeights => spec.BoneWeights,
        _ => throw new ArgumentOutOfRangeException(nameof(semantic))
    };

    private static int Width(VertexSemantic semantic) => semantic switch
    {
        VertexSemantic.Position or VertexSemantic.Normal => 3,
        >= VertexSemantic.UV0 and <= VertexSemantic.UV7 => 2,
        VertexSemantic.Tangent or VertexSemantic.Color or VertexSemantic.BoneWeights or VertexSemantic.BoneIndices => 4,
        _ => throw new ArgumentOutOfRangeException(nameof(semantic))
    };

    private static byte ToRawChannelFormat(Format format, MeshVertexFormatVersion formatVersion) => formatVersion switch
    {
        MeshVertexFormatVersion.Format2019Plus => (byte)format,
        MeshVertexFormatVersion.Format2017_To2018 => format switch
        {
            Format.Float => (byte)MeshHelper.VertexFormat2017.Float,
            Format.Float16 => (byte)MeshHelper.VertexFormat2017.Float16,
            Format.UNorm8 => (byte)MeshHelper.VertexFormat2017.UNorm8,
            Format.SNorm8 => (byte)MeshHelper.VertexFormat2017.SNorm8,
            Format.UNorm16 => (byte)MeshHelper.VertexFormat2017.UNorm16,
            Format.SNorm16 => (byte)MeshHelper.VertexFormat2017.SNorm16,
            Format.UInt8 => (byte)MeshHelper.VertexFormat2017.UInt8,
            Format.SInt8 => (byte)MeshHelper.VertexFormat2017.SInt8,
            Format.UInt16 => (byte)MeshHelper.VertexFormat2017.UInt16,
            Format.SInt16 => (byte)MeshHelper.VertexFormat2017.SInt16,
            Format.UInt32 => (byte)MeshHelper.VertexFormat2017.UInt32,
            Format.SInt32 => (byte)MeshHelper.VertexFormat2017.SInt32,
            _ => throw new InvalidDataException($"Unsupported vertex format {format} for Unity 2017-2018.")
        },
        MeshVertexFormatVersion.ChannelFormat_4xTo5x => format switch
        {
            Format.Float => (byte)MeshHelper.VertexChannelFormat.Float,
            Format.Float16 => (byte)MeshHelper.VertexChannelFormat.Float16,
            Format.UNorm8 => (byte)MeshHelper.VertexChannelFormat.Color,
            Format.UInt8 => (byte)MeshHelper.VertexChannelFormat.Byte,
            Format.UInt32 => (byte)MeshHelper.VertexChannelFormat.UInt32,
            _ => throw new InvalidDataException($"Unsupported vertex format {format} for Unity 3.5-5.x.")
        },
        _ => throw new ArgumentOutOfRangeException(nameof(formatVersion))
    };

    // A change in vertex count affects stream starts, never the per-vertex offsets.
    // For a new skinned layout use the three groups from the official weighted mesh.
    internal static MeshVertexLayout PlanVertices(MeshVertexLayout source, MeshReplacementSpec spec, int[] version)
    {
        var profile = CreateLayoutProfile(version);
        ValidateSpecForProfile(spec, profile);
        source.Validate(version);

        var schema = profile.MeshChannelSchema;
        var formatVersion = profile.MeshVertexFormatVersion;
        int channelCount = GetChannelCount(schema);
        bool isUnity35 = profile.Major < 4;
        bool usesVertexSkinChannels = !profile.HasMeshTopLevelSkin;

        if (source.Streams.Count > 4 || source.Channels.Skip(channelCount).Any(c => c.Dimension != 0))
            throw new InvalidDataException("Mesh uses unsupported vertex streams or semantics.");

        bool Has(int channel)
        {
            var semantic = SemanticForChannel(schema, channel);
            return semantic switch
            {
                VertexSemantic.BoneWeights => usesVertexSkinChannels && spec.BoneWeights != null,
                VertexSemantic.BoneIndices => usesVertexSkinChannels && spec.BoneIndices != null,
                _ => Attribute(spec, semantic) != null
            };
        }

        bool multi = source.Streams.Count > 1;
        bool addSkin = usesVertexSkinChannels
            && multi
            && Has(12)
            && !source.Channels.Any(c => c.Index == 12 && c.Dimension > 0);
        bool variable = spec.InfluencesPerVertex > 4;
        bool sameSet = !isUnity35
            && source.Channels.Count == channelCount
            && source.Channels.All(c => Has(c.Index) == (c.Dimension > 0));
        int firstUv = source.Channels
            .Where(c => c.Index < channelCount && IsUvSemantic(SemanticForChannel(schema, c.Index)) && c.Dimension > 0)
            .Select(c => (int)c.Stream)
            .DefaultIfEmpty(0)
            .First();

        var channels = new MeshVertexChannelLayout[channelCount];
        for (int i = 0; i < channels.Length; i++)
        {
            var semantic = SemanticForChannel(schema, i);
            var old = i < source.Channels.Count ? source.Channels[i] : null;
            if (!Has(i))
            {
                channels[i] = old is { Dimension: 0 } && !isUnity35 ? old : new(i, 0, 0, 0, 0);
                continue;
            }

            int width = Width(semantic);
            var format = semantic switch
            {
                VertexSemantic.Color when isUnity35 => Format.UNorm8,
                VertexSemantic.BoneWeights when variable => Format.UNorm16,
                VertexSemantic.BoneIndices when variable => Format.UInt16,
                VertexSemantic.BoneIndices => Format.UInt32,
                _ => Format.Float
            };

            if (isUnity35)
            {
                if (semantic == VertexSemantic.Color && !FitsNormalized(spec.Colors!, 0f, 1f))
                    throw new InvalidDataException("Unity 3.5 vertex colors must be normalized within [0, 1].");
                int stream35 = old is { Dimension: > 0 } ? Math.Min((int)old.Stream, 3)
                    : IsUvSemantic(semantic) ? firstUv : 0;
                channels[i] = new(i, checked((byte)stream35), 0, ToRawChannelFormat(format, formatVersion), checked((byte)width));
                continue;
            }

            if (!addSkin && old is { Dimension: > 0 })
            {
                var oldCanonical = MeshHelper.ToVertexFormat(old.Format, version);
                bool isLegacyPackedColor = profile.Major < 2018
                    && semantic == VertexSemantic.Color
                    && old.Format == 2
                    && old.Dimension == 1;
                bool compatibleWidth = old.Dimension == width
                    || (semantic is VertexSemantic.Position or VertexSemantic.Normal && old.Dimension == 4 && old.DimensionFlags == 0x30)
                    || isLegacyPackedColor;
                bool compatibleSkin = semantic is not (VertexSemantic.BoneWeights or VertexSemantic.BoneIndices)
                    || !variable
                    || oldCanonical == format;
                bool compatibleFormat = CanPreserveFormat(semantic, oldCanonical, spec);
                if (compatibleWidth && compatibleSkin && compatibleFormat)
                {
                    if (isLegacyPackedColor)
                    {
                        channels[i] = old with { Dimension = 4, DimensionFlags = 0 };
                        sameSet = false;
                    }
                    else
                    {
                        channels[i] = old;
                    }
                    continue;
                }
                sameSet = false;
            }

            int stream = addSkin ? (i >= 12 ? 2 : i >= 3 ? 1 : 0)
                : old is { Dimension: > 0 } ? old.Stream
                : IsUvSemantic(semantic) ? firstUv : 0;
            channels[i] = new(i, checked((byte)stream), 0, ToRawChannelFormat(format, formatVersion), checked((byte)width));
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
                    var canonical = MeshHelper.ToVertexFormat(c.Format, version);
                    expectedOffset = checked(expectedOffset + c.Dimension * (int)MeshHelper.GetFormatSize(canonical));
                }
                if (sameSet && (s >= source.Streams.Count || (uint)expectedOffset != source.Streams[s].Stride))
                    sameSet = false;
            }
        }
        int streamSlotCount = isUnity35 ? 4 : groups.Length;
        var streams = new MeshVertexStreamLayout[streamSlotCount];
        int size = 0;
        for (int s = 0; s < groups.Length; s++)
        {
            int stride = 0;
            uint mask = 0;
            foreach (var c in channels.Where(c => c.Dimension > 0 && c.Stream == groups[s])
                         .OrderBy(c => sameSet ? c.Offset : c.Index).ToArray())
            {
                channels[c.Index] = c with { Stream = checked((byte)s), Offset = checked((byte)stride) };
                var canonical = MeshHelper.ToVertexFormat(c.Format, version);
                stride = checked(stride + c.Dimension * (int)MeshHelper.GetFormatSize(canonical));
                if (stride > byte.MaxValue)
                    throw new InvalidDataException($"Vertex stream {s} stride exceeds 255 bytes.");
                mask |= 1u << c.Index;
            }
            size = checked(size + 15) & ~15;
            int bytes = checked(stride * spec.VertexCount);
            streams[s] = new(s, (uint)size, (uint)stride, mask, (ulong)bytes);
            size = checked(size + bytes);
        }
        for (int s = groups.Length; s < streamSlotCount; s++)
        {
            streams[s] = new(s, 0u, 0u, 0u, 0UL);
        }
        var plan = new MeshVertexLayout(checked((uint)spec.VertexCount), channels, streams, size, "", 0, 0);
        plan.Validate(version);
        return plan;
    }

    private static bool CanPreserveFormat(VertexSemantic semantic, Format oldFormat, MeshReplacementSpec spec)
    {
        if (semantic == VertexSemantic.BoneIndices)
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

        var values = Attribute(spec, semantic)!;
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
        UnityFormatProfile profile,
        Stream cabStream,
        SerializedFile serializedFile,
        IReadOnlyList<ObjectInfo> objectList,
        ObjectInfo targetInfo,
        bool isBigEndian)
    {
        var plan = PlanVertices(MeshVertexLayout.From(current), spec, current.version);
        var skin = BuildSkin(spec, current, profile, cabStream, serializedFile, objectList, targetInfo);
        var buffer = new byte[plan.InlineDataSize];
        var channels = new ChannelInfo[plan.Channels.Count];
        var schema = profile.MeshChannelSchema;
        foreach (var channel in plan.Channels)
        {
            int i = channel.Index;
            channels[i] = new ChannelInfo
            {
                stream = channel.Stream, offset = channel.Offset, format = channel.Format,
                dimension = channel.Dimension, dimensionFlags = channel.DimensionFlags
            };
            if (channel.Dimension == 0) continue;
            var semantic = SemanticForChannel(schema, i);
            var stream = plan.Streams[channel.Stream];
            var format = MeshHelper.ToVertexFormat(channel.Format, current.version);
            int componentSize = (int)MeshHelper.GetFormatSize(format);
            int width = Width(semantic);
            var values = semantic == VertexSemantic.BoneIndices ? null
                : semantic == VertexSemantic.BoneWeights ? skin.TopWeights
                : Attribute(spec, semantic);
            for (int vertex = 0; vertex < spec.VertexCount; vertex++)
            {
                int row = checked((int)stream.Offset + vertex * (int)stream.Stride + channel.Offset);
                for (int k = 0; k < width; k++)
                {
                    Span<byte> dst = buffer.AsSpan(row + k * componentSize, componentSize);
                    int index = vertex * width + k;
                    if (semantic == VertexSemantic.BoneIndices) WriteJoint(dst, format, skin.IndexData[index], isBigEndian);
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
