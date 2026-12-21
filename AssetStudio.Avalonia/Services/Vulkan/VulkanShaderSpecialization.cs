using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using AssetStudio.Avalonia.Services.SpirV;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed record VulkanPackedSpecialization(
    VulkanApi.VkSpecializationMapEntry[] MapEntries,
    byte[] Data,
    string CanonicalKey,
    ulong SignatureHash)
{
    internal static readonly VulkanPackedSpecialization Empty = new([], [], string.Empty, 0UL);
    internal bool HasEntries => MapEntries.Length > 0 && Data.Length > 0;
}

internal static class VulkanShaderSpecialization
{
    internal static IReadOnlyList<PreviewSpecializationConstantMetadata> ReflectSpecializationConstants(ReadOnlySpan<byte> spirvBytes)
    {
        if (spirvBytes.Length < SpirVConstants.HeaderByteSize || (spirvBytes.Length & 3) != 0)
        {
            throw new InvalidDataException($"Invalid SPIR-V bytecode length ({spirvBytes.Length}).");
        }

        ReadOnlySpan<uint> words = MemoryMarshal.Cast<byte, uint>(spirvBytes);
        if (words[0] != SpirVConstants.MagicNumber)
        {
            throw new InvalidDataException($"Invalid SPIR-V magic 0x{words[0]:X8}.");
        }

        var names = new Dictionary<uint, string>();
        var specIds = new Dictionary<uint, uint>();
        var boolTypes = new HashSet<uint>();
        var intTypes = new Dictionary<uint, (uint Width, uint Signedness)>();
        var floatTypes = new Dictionary<uint, uint>();
        var specConstDecls = new List<(uint ResultId, uint TypeId, ulong DefaultBits, bool IsBoolConst)>();

        int pos = SpirVConstants.HeaderWordCount;
        while (pos < words.Length)
        {
            uint header = words[pos];
            int wordCount = (int)(header >> 16);
            uint opcode = header & 0xFFFFu;
            if (wordCount <= 0 || pos + wordCount > words.Length)
            {
                throw new InvalidDataException($"Invalid SPIR-V instruction at word {pos}.");
            }

            switch (opcode)
            {
                case SpirVOp.Name when wordCount >= 3:
                {
                    uint target = words[pos + 1];
                    SpirVBinaryValidator.TryDecodeSpirVString(words.Slice(pos + 2, wordCount - 2), requireNulTermination: false, out string decodedName, out _);
                    names[target] = decodedName;
                    break;
                }
                case SpirVOp.TypeBool when wordCount >= 2:
                {
                    boolTypes.Add(words[pos + 1]);
                    break;
                }
                case SpirVOp.TypeInt when wordCount >= 4:
                {
                    intTypes[words[pos + 1]] = (words[pos + 2], words[pos + 3]);
                    break;
                }
                case SpirVOp.TypeFloat when wordCount >= 3:
                {
                    floatTypes[words[pos + 1]] = words[pos + 2];
                    break;
                }
                case SpirVOp.SpecConstantTrue when wordCount >= 3:
                {
                    specConstDecls.Add((words[pos + 2], words[pos + 1], 1UL, true));
                    break;
                }
                case SpirVOp.SpecConstantFalse when wordCount >= 3:
                {
                    specConstDecls.Add((words[pos + 2], words[pos + 1], 0UL, true));
                    break;
                }
                case SpirVOp.SpecConstant when wordCount >= 4:
                {
                    ulong raw = words[pos + 3];
                    if (wordCount >= 5)
                    {
                        raw |= ((ulong)words[pos + 4]) << 32;
                    }
                    specConstDecls.Add((words[pos + 2], words[pos + 1], raw, false));
                    break;
                }
                case SpirVOp.Decorate when wordCount >= 4:
                {
                    if (words[pos + 2] == SpirVDecoration.SpecId)
                    {
                        specIds[words[pos + 1]] = words[pos + 3];
                    }
                    break;
                }
            }

            pos += wordCount;
        }

        return BuildSpecializationMetadata(names, specIds, boolTypes, intTypes, floatTypes, specConstDecls);
    }

    internal static IReadOnlyList<PreviewSpecializationConstantMetadata> BuildSpecializationMetadata(
        Dictionary<uint, string> names,
        Dictionary<uint, uint> specIds,
        HashSet<uint> boolTypes,
        Dictionary<uint, (uint Width, uint Signedness)> intTypes,
        Dictionary<uint, uint> floatTypes,
        List<(uint ResultId, uint TypeId, ulong DefaultBits, bool IsBoolConst)> specConstDecls)
    {
        if (specConstDecls.Count == 0 || specIds.Count == 0)
        {
            return Array.Empty<PreviewSpecializationConstantMetadata>();
        }

        var results = new List<PreviewSpecializationConstantMetadata>(specConstDecls.Count);
        var seenSpecIds = new HashSet<uint>();
        for (int i = 0; i < specConstDecls.Count; i++)
        {
            var (resultId, typeId, defaultBits, isBoolConst) = specConstDecls[i];
            if (!specIds.TryGetValue(resultId, out uint specId))
            {
                continue;
            }
            if (!seenSpecIds.Add(specId))
            {
                throw new InvalidDataException($"SPIR-V declares duplicate specialization constant SpecId {specId}.");
            }

            PreviewSpecializationConstantType type;
            uint byteSize;
            if (isBoolConst || boolTypes.Contains(typeId))
            {
                type = PreviewSpecializationConstantType.Bool;
                byteSize = 4u;
            }
            else if (intTypes.TryGetValue(typeId, out var intInfo))
            {
                if (intInfo.Width == 32u)
                {
                    type = intInfo.Signedness != 0u
                        ? PreviewSpecializationConstantType.Int32
                        : PreviewSpecializationConstantType.UInt32;
                    byteSize = 4u;
                }
                else if (intInfo.Width == 64u)
                {
                    type = intInfo.Signedness != 0u
                        ? PreviewSpecializationConstantType.Int64
                        : PreviewSpecializationConstantType.UInt64;
                    byteSize = 8u;
                }
                else
                {
                    throw new InvalidDataException($"Unsupported SPIR-V integer bit width {intInfo.Width} for SpecId {specId}.");
                }
            }
            else if (floatTypes.TryGetValue(typeId, out uint floatWidth))
            {
                if (floatWidth == 32u)
                {
                    type = PreviewSpecializationConstantType.Float32;
                    byteSize = 4u;
                }
                else if (floatWidth == 64u)
                {
                    type = PreviewSpecializationConstantType.Float64;
                    byteSize = 8u;
                }
                else
                {
                    throw new InvalidDataException($"Unsupported SPIR-V float bit width {floatWidth} for SpecId {specId}.");
                }
            }
            else
            {
                throw new InvalidDataException($"Unsupported SPIR-V specialization constant type id {typeId} for SpecId {specId}.");
            }

            results.Add(new PreviewSpecializationConstantMetadata(
                ConstantId: specId,
                Type: type,
                ByteSize: byteSize,
                DefaultRawBits: type == PreviewSpecializationConstantType.Bool ? (defaultBits != 0 ? 1UL : 0UL) : defaultBits,
                Name: names.GetValueOrDefault(resultId, string.Empty)));
        }

        results.Sort(static (a, b) => a.ConstantId.CompareTo(b.ConstantId));
        return results;
    }

    internal static VulkanPackedSpecialization ResolveSpecialization(
        IReadOnlyList<PreviewSpecializationConstantMetadata> declared,
        IReadOnlyList<PreviewSpecializationConstantOverride>? overrides,
        ShaderPreviewProgramKind stage)
    {
        if (overrides == null || overrides.Count == 0)
        {
            return VulkanPackedSpecialization.Empty;
        }

        if (declared == null || declared.Count == 0)
        {
            throw new InvalidDataException(
                $"Vulkan {stage} stage does not declare any SPIR-V OpSpecConstant SpecId entries, but {overrides.Count} specialization override(s) were supplied (first SpecId={overrides[0].ConstantId}).");
        }

        var declaredById = new Dictionary<uint, PreviewSpecializationConstantMetadata>(declared.Count);
        for (int i = 0; i < declared.Count; i++)
        {
            declaredById[declared[i].ConstantId] = declared[i];
        }

        var resolved = new List<(PreviewSpecializationConstantMetadata Meta, ulong EffectiveBits)>(overrides.Count);
        HashSet<uint> seenOverrideIds = [with(capacity: overrides.Count)];

        for (int i = 0; i < overrides.Count; i++)
        {
            var ov = overrides[i];
            if (!seenOverrideIds.Add(ov.ConstantId))
            {
                throw new InvalidDataException(
                    $"Duplicate Vulkan specialization override for SpecId {ov.ConstantId} in {stage} stage.");
            }

            if (!declaredById.TryGetValue(ov.ConstantId, out var meta))
            {
                string declaredIds = string.Join(", ", declaredById.Keys);
                throw new InvalidDataException(
                    $"Unknown Vulkan specialization SpecId {ov.ConstantId} for {stage} stage. Declared SpecIds: [{declaredIds}].");
            }

            if (!ov.OverrideValue.HasValue)
            {
                throw new InvalidDataException(
                    $"Uninitialized Vulkan specialization override for SpecId {ov.ConstantId} in {stage} stage.");
            }

            if (ov.Type != meta.Type)
            {
                throw new InvalidDataException(
                    $"Incompatible Vulkan specialization type for SpecId {ov.ConstantId} ('{meta.Name}') in {stage} stage: expected {meta.Type} ({meta.ByteSize} bytes), received {ov.Type}.");
            }

            ulong normalizedBits = ov.OverrideValue switch
            {
                bool b => b ? 1UL : 0UL,
                int iVal => unchecked((uint)iVal),
                uint u => u,
                float f => BitConverter.SingleToUInt32Bits(f),
                long l => unchecked((ulong)l),
                ulong ul => ul,
                double d => BitConverter.DoubleToUInt64Bits(d)
            };
            resolved.Add((meta, normalizedBits));
        }

        resolved.Sort(static (a, b) => a.Meta.ConstantId.CompareTo(b.Meta.ConstantId));

        uint totalBytes = 0;
        for (int i = 0; i < resolved.Count; i++)
        {
            totalBytes = checked(totalBytes + resolved[i].Meta.ByteSize);
        }

        var entries = new VulkanApi.VkSpecializationMapEntry[resolved.Count];
        var data = new byte[totalBytes];
        var keyBuilder = new StringBuilder(resolved.Count * 20);
        ulong hash = 14695981039346656037UL;
        uint offset = 0;

        for (int i = 0; i < resolved.Count; i++)
        {
            var (meta, bits) = resolved[i];
            entries[i] = new VulkanApi.VkSpecializationMapEntry
            {
                ConstantID = meta.ConstantId,
                Offset = offset,
                Size = (nuint)meta.ByteSize
            };

            if (meta.ByteSize == 4u)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan((int)offset, 4), (uint)bits);
            }
            else
            {
                BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan((int)offset, 8), bits);
            }

            if (i > 0) keyBuilder.Append(';');
            keyBuilder.Append(meta.ConstantId).Append(':').Append((int)meta.Type).Append('=').Append(bits.ToString("X"));

            hash = (hash ^ meta.ConstantId) * 1099511628211UL;
            hash = (hash ^ (uint)meta.Type) * 1099511628211UL;
            hash = (hash ^ bits) * 1099511628211UL;
            offset += meta.ByteSize;
        }

        return new VulkanPackedSpecialization(entries, data, keyBuilder.ToString(), hash);
    }
}
