using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal enum VertexComponentKind
{
    Float,
    SInt32,
    UInt32
}

internal readonly record struct SpirVEntryPoint(uint ExecutionModel, string Name);

internal readonly record struct SpirVVertexInput(int Location, string Name, int ComponentCount, VertexComponentKind ComponentKind);

internal readonly record struct SpirVDescriptorBinding(
    int Set,
    int Binding,
    uint DescriptorType,
    int DescriptorCount,
    ShaderPreviewTextureDimension TextureDimension,
    string Name,
    bool IsRuntimeArray = false);

internal sealed record SpirVReflection(
    IReadOnlyList<SpirVEntryPoint> EntryPoints,
    IReadOnlyList<SpirVVertexInput> VertexInputs,
    IReadOnlyList<SpirVDescriptorBinding> DescriptorBindings,
    int OutputVertices,
    IReadOnlyList<PreviewSpecializationConstantMetadata> SpecializationConstants);

/// <summary>Validates native SPIR-V against the selected device without owning a shader module.</summary>
internal sealed unsafe class VulkanSpirVReflector(
    uint maxSpirVVersion,
    VkPhysicalDeviceLimits limits,
    bool updateAfterBind,
    PreviewDeviceCapabilities capabilities)
{
    private const uint SpirVHeaderMagic = 0x07230203u;

    internal SpirVReflection ReflectSpirV(byte[] spirvBytes, ShaderPreviewProgramKind programKind, int runtimeTextureCount)
    {
        if (spirvBytes.Length < 20 || (spirvBytes.Length & 3) != 0)
        {
            throw new InvalidDataException($"Invalid SPIR-V bytecode length ({spirvBytes.Length}).");
        }

        ReadOnlySpan<uint> words = MemoryMarshal.Cast<byte, uint>(spirvBytes);
        if (words[0] != SpirVHeaderMagic)
        {
            throw new InvalidDataException($"Invalid SPIR-V magic 0x{words[0]:X8}.");
        }

        if (words[3] == 0 || words[4] != 0 || words[1] < 0x10000 || words[1] > maxSpirVVersion)
            throw new InvalidDataException("Invalid or unsupported SPIR-V header.");

        var entryPoints = new List<SpirVEntryPoint>();
        var names = new Dictionary<uint, string>();
        var locations = new Dictionary<uint, uint>();
        var bindings = new Dictionary<uint, uint>();
        var descriptorSets = new Dictionary<uint, uint>();
        var builtIns = new HashSet<uint>();
        var bufferBlockTypes = new HashSet<uint>();

        var intTypes = new Dictionary<uint, (uint Width, uint Signedness)>();
        var floatTypes = new HashSet<uint>();
        var vectorTypes = new Dictionary<uint, (uint ComponentType, uint Count)>();
        var imageTypes = new Dictionary<uint, (uint Dim, uint Arrayed, uint Sampled)>();
        var samplerTypes = new HashSet<uint>();
        var sampledImageTypes = new Dictionary<uint, uint>(); // id -> imageTypeId
        var runtimeArrays = new Dictionary<uint, uint>();
        var arrayTypes = new Dictionary<uint, (uint ElementType, uint LengthId)>();
        var pointerTypes = new Dictionary<uint, (uint StorageClass, uint PointeeType)>();
        var uintConstants = new Dictionary<uint, uint>();
        var variables = new List<(uint ResultType, uint ResultId, uint StorageClass)>();
        int outputVertices = 0;

        int pos = 5;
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
                case 5 when wordCount >= 3: // OpName
                {
                    uint target = words[pos + 1];
                    names[target] = ReadSpirVString(words.Slice(pos + 2, wordCount - 2));
                    break;
                }
                case 15 when wordCount >= 4: // OpEntryPoint
                {
                    uint execModel = words[pos + 1];
                    string epName = ReadSpirVString(words.Slice(pos + 3, wordCount - 3));
                    entryPoints.Add(new SpirVEntryPoint(execModel, epName));
                    break;
                }
                case 16 when wordCount >= 4: // OpExecutionMode
                {
                    uint mode = words[pos + 2];
                    if (mode == 1) // OutputVertices
                    {
                        outputVertices = (int)words[pos + 3];
                    }
                    break;
                }
                case 21 when wordCount >= 4: // OpTypeInt
                {
                    intTypes[words[pos + 1]] = (words[pos + 2], words[pos + 3]);
                    break;
                }
                case 22 when wordCount >= 3: // OpTypeFloat
                {
                    floatTypes.Add(words[pos + 1]);
                    break;
                }
                case 23 when wordCount >= 4: // OpTypeVector
                {
                    vectorTypes[words[pos + 1]] = (words[pos + 2], words[pos + 3]);
                    break;
                }
                case 25 when wordCount >= 9: // OpTypeImage
                {
                    imageTypes[words[pos + 1]] = (words[pos + 3], words[pos + 5], words[pos + 7]);
                    break;
                }
                case 26 when wordCount >= 2: // OpTypeSampler
                {
                    samplerTypes.Add(words[pos + 1]);
                    break;
                }
                case 27 when wordCount >= 3: // OpTypeSampledImage
                {
                    sampledImageTypes[words[pos + 1]] = words[pos + 2];
                    break;
                }
                case 17 when wordCount == 2: // OpCapability (1 operand -> wordCount == 2)
                {
                    uint cap = words[pos + 1];
                    if (cap is 5301 or 5302 or 5307) // ShaderNonUniform, RuntimeDescriptorArray, SampledImageArrayNonUniformIndexing
                    {
                        if (!capabilities.SupportsBindlessTextures)
                        {
                            throw new NotSupportedException($"Vulkan sampled image descriptor indexing (SPIR-V capability {cap}) is unavailable on this device.");
                        }
                    }
                    else if (cap is 5306 or 5308 or 5309 or 5310 or 5311 or 5312)
                    {
                        throw new NotSupportedException($"SPIR-V descriptor indexing capability {cap} is not enabled on this Vulkan device.");
                    }
                    break;
                }
                case 29 when wordCount == 3: // OpTypeRuntimeArray
                    runtimeArrays.Add(words[pos + 1], words[pos + 2]);
                    break;
                case 28 when wordCount >= 4: // OpTypeArray
                {
                    arrayTypes[words[pos + 1]] = (words[pos + 2], words[pos + 3]);
                    break;
                }
                case 32 when wordCount >= 4: // OpTypePointer
                {
                    pointerTypes[words[pos + 1]] = (words[pos + 2], words[pos + 3]);
                    break;
                }
                case 43 when wordCount >= 4: // OpConstant
                {
                    uintConstants[words[pos + 2]] = words[pos + 3];
                    break;
                }
                case 59 when wordCount >= 4: // OpVariable
                {
                    variables.Add((words[pos + 1], words[pos + 2], words[pos + 3]));
                    break;
                }
                case 71 when wordCount >= 3: // OpDecorate
                {
                    uint target = words[pos + 1];
                    uint decoration = words[pos + 2];
                    if (decoration == 3) // BufferBlock
                    {
                        bufferBlockTypes.Add(target);
                    }
                    else if (decoration == 11) // BuiltIn
                    {
                        builtIns.Add(target);
                    }
                    else if (decoration == 30 && wordCount >= 4) // Location
                    {
                        locations[target] = words[pos + 3];
                    }
                    else if (decoration == 33 && wordCount >= 4) // Binding
                    {
                        bindings[target] = words[pos + 3];
                    }
                    else if (decoration == 34 && wordCount >= 4) // DescriptorSet
                    {
                        descriptorSets[target] = words[pos + 3];
                    }
                    break;
                }
            }

            pos += wordCount;
        }

        var reflectedInputs = new List<SpirVVertexInput>();
        var reflectedBindings = new List<SpirVDescriptorBinding>();

        foreach (var (ptrTypeId, varId, storageClass) in variables)
        {
            if (!pointerTypes.TryGetValue(ptrTypeId, out var ptrInfo))
            {
                continue;
            }

            uint pointeeType = ptrInfo.PointeeType;
            string name = names.GetValueOrDefault(varId, string.Empty);

            // Vertex shader inputs (StorageClass.Input == 1)
            if (programKind == ShaderPreviewProgramKind.Vertex && storageClass == 1 &&
                !builtIns.Contains(varId) && locations.TryGetValue(varId, out uint loc))
            {
                int compCount = 4;
                VertexComponentKind compKind = VertexComponentKind.Float;
                if (vectorTypes.TryGetValue(pointeeType, out var vec))
                {
                    compCount = (int)vec.Count;
                    compKind = ClassifyScalar(vec.ComponentType, floatTypes, intTypes);
                }
                else
                {
                    compCount = 1;
                    compKind = ClassifyScalar(pointeeType, floatTypes, intTypes);
                }
                reflectedInputs.Add(new SpirVVertexInput((int)loc, name, compCount, compKind));
                continue;
            }

            // Descriptor bindings: UniformConstant(0), Uniform(2), StorageBuffer(12)
            if (!bindings.TryGetValue(varId, out uint bindingNum))
            {
                if (storageClass is 0 or 2 or 12)
                    throw new InvalidDataException($"SPIR-V resource {varId} has no binding.");
                continue;
            }
            if (!descriptorSets.TryGetValue(varId, out uint rawSet))
                throw new InvalidDataException($"SPIR-V resource {varId} has no descriptor set.");
            if (rawSet >= 32u)
            {
                throw new InvalidDataException($"SPIR-V variable declares descriptor set {rawSet} exceeding supported maximum 31.");
            }
            int setNum = (int)rawSet;

            int descriptorCount = 1;
            uint baseType = pointeeType;
            bool runtime = runtimeArrays.TryGetValue(baseType, out uint elementType);
            if (runtime)
            {
                if (!capabilities.SupportsBindlessTextures || storageClass != 0 ||
                    !(sampledImageTypes.ContainsKey(elementType) ||
                      imageTypes.TryGetValue(elementType, out var image) && image.Sampled == 1))
                    throw new NotSupportedException("Runtime arrays require enabled sampled image descriptor indexing.");
                if (runtimeTextureCount <= 0 || runtimeTextureCount > capabilities.MaxBindlessTextures)
                    throw new InvalidDataException($"RuntimeTextureCount must be between 1 and {capabilities.MaxBindlessTextures}.");
                descriptorCount = runtimeTextureCount;
                baseType = elementType;
            }
            else if (arrayTypes.TryGetValue(baseType, out var arrInfo))
            {
                baseType = arrInfo.ElementType;
                if (uintConstants.TryGetValue(arrInfo.LengthId, out uint len) && len > 0)
                {
                    uint maxAllowed = (uint)Math.Max((long)limits.MaxPerStageResources, capabilities.MaxBindlessTextures);
                    if (len > maxAllowed || len > int.MaxValue)
                    {
                        throw new InvalidDataException($"SPIR-V descriptor array length {len} exceeds physical device descriptor limit ({maxAllowed}).");
                    }
                    descriptorCount = (int)len;
                }
                else throw new InvalidDataException("Descriptor array length is unresolved.");
            }
            if (bindingNum > 65536 - descriptorCount)
                throw new InvalidDataException("Descriptor range exceeds the packed binding space.");

            if (storageClass == 0) // UniformConstant
            {
                if (samplerTypes.Contains(baseType))
                {
                    reflectedBindings.Add(new SpirVDescriptorBinding(setNum, (int)bindingNum, VK_DESCRIPTOR_TYPE_SAMPLER,
                        descriptorCount, ShaderPreviewTextureDimension.Texture2D, name));
                }
                else if (sampledImageTypes.TryGetValue(baseType, out uint imgTypeId))
                {
                    var texDim = ResolveImageDimension(imageTypes, imgTypeId);
                    reflectedBindings.Add(new SpirVDescriptorBinding(setNum, (int)bindingNum, VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER,
                        descriptorCount, texDim, name, runtime));
                }
                else if (imageTypes.TryGetValue(baseType, out var imgInfo))
                {
                    var texDim = ResolveImageDimension(imgInfo);
                    uint descType = imgInfo.Sampled == 2u ? VK_DESCRIPTOR_TYPE_STORAGE_IMAGE : VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE;
                    reflectedBindings.Add(new SpirVDescriptorBinding(setNum, (int)bindingNum, descType,
                        descriptorCount, texDim, name, runtime));
                }
            }
            else if (storageClass == 2) // Uniform (UBO or legacy SPIR-V 1.0 BufferBlock SSBO)
            {
                uint descType = bufferBlockTypes.Contains(baseType)
                    ? VK_DESCRIPTOR_TYPE_STORAGE_BUFFER
                    : VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER;
                reflectedBindings.Add(new SpirVDescriptorBinding(setNum, (int)bindingNum, descType,
                    descriptorCount, ShaderPreviewTextureDimension.Texture2D, name));
            }
            else if (storageClass == 12) // StorageBuffer
            {
                reflectedBindings.Add(new SpirVDescriptorBinding(setNum, (int)bindingNum, VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,
                    descriptorCount, ShaderPreviewTextureDimension.Texture2D, name));
            }
        }

        long images = 0, samplers = 0, resources = 0;
        bool hasRuntimeArray = false;
        foreach (var binding in reflectedBindings)
        {
            if (binding.IsRuntimeArray) hasRuntimeArray = true;
            if (binding.DescriptorType is VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE or VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER)
                images += binding.DescriptorCount;
            if (binding.DescriptorType is VK_DESCRIPTOR_TYPE_SAMPLER or VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER)
                samplers += binding.DescriptorCount;
            if (binding.DescriptorType != VK_DESCRIPTOR_TYPE_SAMPLER)
                resources += binding.DescriptorCount;
        }
        long maxStageImages = hasRuntimeArray && updateAfterBind
            ? Math.Max((long)limits.MaxPerStageDescriptorSampledImages, capabilities.MaxBindlessTextures)
            : limits.MaxPerStageDescriptorSampledImages;
        long maxStageSamplers = hasRuntimeArray && updateAfterBind
            ? Math.Max((long)limits.MaxPerStageDescriptorSamplers, capabilities.MaxBindlessTextures)
            : limits.MaxPerStageDescriptorSamplers;
        long maxStageResources = hasRuntimeArray && updateAfterBind
            ? Math.Max((long)limits.MaxPerStageResources, capabilities.MaxBindlessTextures)
            : limits.MaxPerStageResources;
        if (images > maxStageImages || samplers > maxStageSamplers || resources > maxStageResources)
            throw new NotSupportedException($"{programKind} shader exceeds per-stage Vulkan descriptor limits.");
        reflectedInputs.Sort(static (a, b) => a.Location.CompareTo(b.Location));
        var specConstants = VulkanShaderTranslator.ReflectSpecializationConstants(spirvBytes);
        return new SpirVReflection(entryPoints, reflectedInputs, reflectedBindings, outputVertices, specConstants);
    }

    private static VertexComponentKind ClassifyScalar(
        uint scalarTypeId,
        HashSet<uint> floatTypes,
        Dictionary<uint, (uint Width, uint Signedness)> intTypes)
    {
        if (floatTypes.Contains(scalarTypeId)) return VertexComponentKind.Float;
        if (intTypes.TryGetValue(scalarTypeId, out var info))
        {
            return info.Signedness != 0 ? VertexComponentKind.SInt32 : VertexComponentKind.UInt32;
        }
        return VertexComponentKind.Float;
    }

    private static ShaderPreviewTextureDimension ResolveImageDimension(
        Dictionary<uint, (uint Dim, uint Arrayed, uint Sampled)> imageTypes, uint imgTypeId) =>
        imageTypes.TryGetValue(imgTypeId, out var info) ? ResolveImageDimension(info) : ShaderPreviewTextureDimension.Texture2D;

    private static ShaderPreviewTextureDimension ResolveImageDimension((uint Dim, uint Arrayed, uint Sampled) info) => info.Dim switch
    {
        2u => ShaderPreviewTextureDimension.Texture3D,
        3u when info.Arrayed != 0 => ShaderPreviewTextureDimension.TextureCubeArray,
        3u => ShaderPreviewTextureDimension.Cube,
        1u when info.Arrayed != 0 => ShaderPreviewTextureDimension.Texture2DArray,
        _ => ShaderPreviewTextureDimension.Texture2D
    };

    private static string ReadSpirVString(ReadOnlySpan<uint> words)
    {
        ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(words);
        int zero = bytes.IndexOf((byte)0);
        if (zero < 0) throw new InvalidDataException("Unterminated SPIR-V string.");
        return Encoding.UTF8.GetString(bytes.Slice(0, zero));
    }

    internal static string ResolveEntryPoint(SpirVReflection reflection, ShaderPreviewProgramKind kind, string requested)
    {
        uint expectedModel = kind switch
        {
            ShaderPreviewProgramKind.Vertex => 0u,
            ShaderPreviewProgramKind.Hull => 1u,
            ShaderPreviewProgramKind.Domain => 2u,
            ShaderPreviewProgramKind.Geometry => 3u,
            ShaderPreviewProgramKind.Pixel => 4u,
            ShaderPreviewProgramKind.Compute => 5u,
            _ => throw new NotSupportedException($"Unsupported SPIR-V stage {kind}.")
        };

        foreach (var ep in reflection.EntryPoints)
        {
            if (ep.ExecutionModel == expectedModel && ep.Name.Equals(requested, StringComparison.Ordinal))
            {
                return ep.Name;
            }
        }
        throw new InvalidDataException($"SPIR-V entry point '{requested}' for {kind} was not found.");
    }
}
