using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.SpirV;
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
    PreviewDeviceCapabilities capabilities,
    IShaderArtifactShareHub? artifactHub = null)
{
    internal const string ReflectorVersion = "spirv-reflect-v1";
    private const string ReflectionCacheSlot = "spirv.reflection";

    private readonly IShaderArtifactShareHub _artifactHub = artifactHub ?? ShaderArtifactShareHub.Default;
    private readonly ShaderContentDigest _limitsDigest = SpirVReflectionCacheKey.ComputeSpirVLimitsDigest(
        limits.MaxPerStageDescriptorSamplers,
        limits.MaxPerStageDescriptorSampledImages,
        limits.MaxPerStageResources,
        (uint)Math.Max(0, capabilities.MaxBindlessTextures));

    internal SpirVReflection ReflectSpirV(byte[] spirvBytes, ShaderPreviewProgramKind programKind, int runtimeTextureCount)
    {
        ArgumentNullException.ThrowIfNull(spirvBytes);
        return ReflectSpirV(spirvBytes, programKind, runtimeTextureCount, ShaderContentDigest.Compute(spirvBytes));
    }

    internal SpirVReflection ReflectSpirV(
        byte[] spirvBytes,
        ShaderPreviewProgramKind programKind,
        int runtimeTextureCount,
        ShaderContentDigest spirvDigest)
    {
        ArgumentNullException.ThrowIfNull(spirvBytes);
        long startTicks = Stopwatch.GetTimestamp();
        var key = new SpirVReflectionCacheKey(
            SpirVDigest: spirvDigest,
            ProgramKind: programKind,
            MaxSpirVVersion: maxSpirVVersion,
            SupportsBindlessTextures: capabilities.SupportsBindlessTextures,
            UpdateAfterBind: updateAfterBind,
            RuntimeTextureCount: runtimeTextureCount,
            ReflectorVersion: ReflectorVersion,
            LimitsDigest: _limitsDigest);
        var cache = _artifactHub.GetOrCreateCache<SpirVReflectionCacheKey, SpirVReflection>(ReflectionCacheSlot);
        SpirVReflection result = cache.GetOrAdd(
            key,
            _ => MakeImmutableReflection(ReflectSpirVUncached(spirvBytes, programKind, runtimeTextureCount)),
            out bool wasCacheHit,
            out bool wasCoalesced);
        _artifactHub.Telemetry.RecordStage(
            ShaderPipelineStage.Reflection,
            Stopwatch.GetTimestamp() - startTicks,
            cacheHit: wasCacheHit,
            coalesced: wasCoalesced);
        return result;
    }

    private static SpirVReflection MakeImmutableReflection(SpirVReflection reflection) =>
        new(
            reflection.EntryPoints.ToImmutableArray(),
            reflection.VertexInputs.ToImmutableArray(),
            reflection.DescriptorBindings.ToImmutableArray(),
            reflection.OutputVertices,
            reflection.SpecializationConstants.ToImmutableArray());

    private SpirVReflection ReflectSpirVUncached(byte[] spirvBytes, ShaderPreviewProgramKind programKind, int runtimeTextureCount)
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

        if (words[3] == 0 || words[4] != 0 || words[1] < SpirVConstants.Version10 || words[1] > maxSpirVVersion)
            throw new InvalidDataException("Invalid or unsupported SPIR-V header.");

        var entryPoints = new List<SpirVEntryPoint>();
        var names = new Dictionary<uint, string>();
        var locations = new Dictionary<uint, uint>();
        var bindings = new Dictionary<uint, uint>();
        var descriptorSets = new Dictionary<uint, uint>();
        var specIds = new Dictionary<uint, uint>();
        var builtIns = new HashSet<uint>();
        var bufferBlockTypes = new HashSet<uint>();

        var boolTypes = new HashSet<uint>();
        var intTypes = new Dictionary<uint, (uint Width, uint Signedness)>();
        var floatTypes = new Dictionary<uint, uint>();
        var vectorTypes = new Dictionary<uint, (uint ComponentType, uint Count)>();
        var imageTypes = new Dictionary<uint, (uint Dim, uint Arrayed, uint Sampled)>();
        var samplerTypes = new HashSet<uint>();
        var sampledImageTypes = new Dictionary<uint, uint>();
        var runtimeArrays = new Dictionary<uint, uint>();
        var arrayTypes = new Dictionary<uint, (uint ElementType, uint LengthId)>();
        var pointerTypes = new Dictionary<uint, (uint StorageClass, uint PointeeType)>();
        var uintConstants = new Dictionary<uint, uint>();
        var specConstDecls = new List<(uint ResultId, uint TypeId, ulong DefaultBits, bool IsBoolConst)>();
        var variables = new List<(uint ResultType, uint ResultId, uint StorageClass)>();
        int outputVertices = 0;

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
                    names[target] = ReadSpirVString(words.Slice(pos + 2, wordCount - 2));
                    break;
                }
                case SpirVOp.EntryPoint when wordCount >= 4:
                {
                    uint execModel = words[pos + 1];
                    string epName = ReadSpirVString(words.Slice(pos + 3, wordCount - 3));
                    entryPoints.Add(new SpirVEntryPoint(execModel, epName));
                    break;
                }
                case SpirVOp.ExecutionMode when wordCount >= 4:
                {
                    uint mode = words[pos + 2];
                    if (mode == SpirVExecutionMode.OutputVertices)
                    {
                        outputVertices = (int)words[pos + 3];
                    }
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
                case SpirVOp.TypeVector when wordCount >= 4:
                {
                    vectorTypes[words[pos + 1]] = (words[pos + 2], words[pos + 3]);
                    break;
                }
                case SpirVOp.TypeImage when wordCount >= 9:
                {
                    imageTypes[words[pos + 1]] = (words[pos + 3], words[pos + 5], words[pos + 7]);
                    break;
                }
                case SpirVOp.TypeSampler when wordCount >= 2:
                {
                    samplerTypes.Add(words[pos + 1]);
                    break;
                }
                case SpirVOp.TypeSampledImage when wordCount >= 3:
                {
                    sampledImageTypes[words[pos + 1]] = words[pos + 2];
                    break;
                }
                case SpirVOp.Capability when wordCount == 2:
                {
                    uint cap = words[pos + 1];
                    if (cap is SpirVCapability.ShaderNonUniform
                        or SpirVCapability.RuntimeDescriptorArray
                        or SpirVCapability.SampledImageArrayNonUniformIndexing)
                    {
                        if (!capabilities.SupportsBindlessTextures)
                        {
                            throw new NotSupportedException($"Vulkan sampled image descriptor indexing (SPIR-V capability {cap}) is unavailable on this device.");
                        }
                    }
                    else if (cap is SpirVCapability.UniformBufferArrayNonUniformIndexing
                        or SpirVCapability.StorageBufferArrayNonUniformIndexing
                        or SpirVCapability.StorageImageArrayNonUniformIndexing
                        or SpirVCapability.InputAttachmentArrayNonUniformIndexing
                        or SpirVCapability.UniformTexelBufferArrayNonUniformIndexing
                        or SpirVCapability.StorageTexelBufferArrayNonUniformIndexing)
                    {
                        throw new NotSupportedException($"SPIR-V descriptor indexing capability {cap} is not enabled on this Vulkan device.");
                    }
                    break;
                }
                case SpirVOp.TypeRuntimeArray when wordCount == 3:
                    runtimeArrays.Add(words[pos + 1], words[pos + 2]);
                    break;
                case SpirVOp.TypeArray when wordCount >= 4:
                {
                    arrayTypes[words[pos + 1]] = (words[pos + 2], words[pos + 3]);
                    break;
                }
                case SpirVOp.TypePointer when wordCount >= 4:
                {
                    pointerTypes[words[pos + 1]] = (words[pos + 2], words[pos + 3]);
                    break;
                }
                case SpirVOp.Constant when wordCount >= 4:
                {
                    uintConstants[words[pos + 2]] = words[pos + 3];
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
                case SpirVOp.Variable when wordCount >= 4:
                {
                    variables.Add((words[pos + 1], words[pos + 2], words[pos + 3]));
                    break;
                }
                case SpirVOp.Decorate when wordCount >= 3:
                {
                    uint target = words[pos + 1];
                    uint decoration = words[pos + 2];
                    if (decoration == SpirVDecoration.SpecId && wordCount >= 4)
                    {
                        specIds[target] = words[pos + 3];
                    }
                    else if (decoration == SpirVDecoration.BufferBlock)
                    {
                        bufferBlockTypes.Add(target);
                    }
                    else if (decoration == SpirVDecoration.BuiltIn)
                    {
                        builtIns.Add(target);
                    }
                    else if (decoration == SpirVDecoration.Location && wordCount >= 4)
                    {
                        locations[target] = words[pos + 3];
                    }
                    else if (decoration == SpirVDecoration.Binding && wordCount >= 4)
                    {
                        bindings[target] = words[pos + 3];
                    }
                    else if (decoration == SpirVDecoration.DescriptorSet && wordCount >= 4)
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

            if (programKind == ShaderPreviewProgramKind.Vertex && storageClass == SpirVStorageClass.Input &&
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

            if (!bindings.TryGetValue(varId, out uint bindingNum))
            {
                if (storageClass is SpirVStorageClass.UniformConstant or SpirVStorageClass.Uniform or SpirVStorageClass.StorageBuffer)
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
                if (!capabilities.SupportsBindlessTextures || storageClass != SpirVStorageClass.UniformConstant ||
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

            if (storageClass == SpirVStorageClass.UniformConstant)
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
            else if (storageClass == SpirVStorageClass.Uniform)
            {
                uint descType = bufferBlockTypes.Contains(baseType)
                    ? VK_DESCRIPTOR_TYPE_STORAGE_BUFFER
                    : VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER;
                reflectedBindings.Add(new SpirVDescriptorBinding(setNum, (int)bindingNum, descType,
                    descriptorCount, ShaderPreviewTextureDimension.Texture2D, name));
            }
            else if (storageClass == SpirVStorageClass.StorageBuffer)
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
        var specConstants = VulkanShaderSpecialization.BuildSpecializationMetadata(
            names,
            specIds,
            boolTypes,
            intTypes,
            floatTypes,
            specConstDecls);
        return new SpirVReflection(entryPoints, reflectedInputs, reflectedBindings, outputVertices, specConstants);
    }

    private static VertexComponentKind ClassifyScalar(
        uint scalarTypeId,
        Dictionary<uint, uint> floatTypes,
        Dictionary<uint, (uint Width, uint Signedness)> intTypes)
    {
        if (floatTypes.ContainsKey(scalarTypeId)) return VertexComponentKind.Float;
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
        SpirVDim.Dim3D => ShaderPreviewTextureDimension.Texture3D,
        SpirVDim.Cube when info.Arrayed != 0 => ShaderPreviewTextureDimension.TextureCubeArray,
        SpirVDim.Cube => ShaderPreviewTextureDimension.Cube,
        SpirVDim.Dim2D when info.Arrayed != 0 => ShaderPreviewTextureDimension.Texture2DArray,
        _ => ShaderPreviewTextureDimension.Texture2D
    };

    private static string ReadSpirVString(ReadOnlySpan<uint> words)
    {
        if (!SpirVBinaryValidator.TryDecodeSpirVString(words, requireNulTermination: true, out string decoded, out _))
        {
            throw new InvalidDataException("Unterminated SPIR-V string.");
        }
        return decoded;
    }

    internal static string ResolveEntryPoint(SpirVReflection reflection, ShaderPreviewProgramKind kind, string requested)
    {
        uint expectedModel = kind switch
        {
            ShaderPreviewProgramKind.Vertex => SpirVExecutionModel.Vertex,
            ShaderPreviewProgramKind.Hull => SpirVExecutionModel.TessellationControl,
            ShaderPreviewProgramKind.Domain => SpirVExecutionModel.TessellationEvaluation,
            ShaderPreviewProgramKind.Geometry => SpirVExecutionModel.Geometry,
            ShaderPreviewProgramKind.Pixel => SpirVExecutionModel.Fragment,
            ShaderPreviewProgramKind.Compute => SpirVExecutionModel.GLCompute,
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
