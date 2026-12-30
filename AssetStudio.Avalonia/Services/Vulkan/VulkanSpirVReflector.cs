using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using AssetStudio.Shaders.SpirV;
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

internal readonly record struct SpirVStageIoVariable(
    int Location,
    string Name,
    int ComponentCount,
    VertexComponentKind ComponentKind,
    bool IsOutput,
    uint BuiltIn = uint.MaxValue);

internal readonly record struct SpirVStructMemberLayout(
    int Index,
    string Name,
    uint TypeId,
    int ByteOffset,
    int MatrixStride,
    bool IsRowMajor,
    bool IsColMajor,
    int ArrayStride,
    int MatrixColumns,
    int MatrixRows,
    bool IsMatrix,
    bool IsRuntimeArray)
{
    public int ByteSize { get; init; }
}

internal readonly record struct SpirVStructLayout(
    uint TypeId,
    string Name,
    bool IsBlock,
    bool IsBufferBlock,
    IReadOnlyList<SpirVStructMemberLayout> Members)
{
    public int ByteSize { get; init; }
}

internal readonly record struct SpirVPushConstantInfo(
    string Name,
    uint TypeId,
    SpirVStructLayout? Layout)
{
    public int ByteOffset { get; init; }
    public int ByteSize { get; init; }
    public uint StageFlags { get; init; }
}

internal readonly record struct SpirVLocalWorkgroupSize(
    uint X,
    uint Y,
    uint Z,
    bool UsesSpecializationOrId);

internal readonly record struct SpirVDescriptorBinding(
    int Set,
    int Binding,
    uint DescriptorType,
    int DescriptorCount,
    ShaderPreviewTextureDimension TextureDimension,
    string Name,
    bool IsRuntimeArray = false)
{
    public uint ImageDim { get; init; } = SpirVDim.Dim2D;
    public uint ImageDepth { get; init; } = 0u;
    public bool IsArrayed { get; init; } = false;
    public bool IsMultisampled { get; init; } = false;
    public uint ImageFormat { get; init; } = SpirVImageFormat.Unknown;
}

internal sealed record SpirVReflection(
    IReadOnlyList<SpirVEntryPoint> EntryPoints,
    IReadOnlyList<SpirVVertexInput> VertexInputs,
    IReadOnlyList<SpirVDescriptorBinding> DescriptorBindings,
    int OutputVertices,
    IReadOnlyList<PreviewSpecializationConstantMetadata> SpecializationConstants)
{
    public IReadOnlyList<SpirVStageIoVariable> StageInputs { get; init; } = Array.Empty<SpirVStageIoVariable>();
    public IReadOnlyList<SpirVStageIoVariable> StageOutputs { get; init; } = Array.Empty<SpirVStageIoVariable>();
    public IReadOnlyList<SpirVStructLayout> StructLayouts { get; init; } = Array.Empty<SpirVStructLayout>();
    public IReadOnlyList<SpirVPushConstantInfo> PushConstants { get; init; } = Array.Empty<SpirVPushConstantInfo>();
    public SpirVLocalWorkgroupSize? LocalWorkgroupSize { get; init; }
}

/// <summary>Validates native SPIR-V against the selected device without owning a shader module.</summary>
internal sealed unsafe class VulkanSpirVReflector(
    uint maxSpirVVersion,
    VkPhysicalDeviceLimits limits,
    bool updateAfterBind,
    PreviewDeviceCapabilities capabilities,
    IShaderArtifactShareHub? artifactHub = null)
{
    internal const string ReflectorVersion = "spirv-reflect-v3";
    private const string EntryReflectorVersion = "spirv-entry-v2";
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
        ShaderContentDigest spirvDigest,
        ShaderQuery? selected = null)
    {
        ArgumentNullException.ThrowIfNull(spirvBytes);
        long startTicks = Stopwatch.GetTimestamp();
        if (selected != null)
        {
            using var builder = ShaderDigestBuilder.Create();
            builder.AppendDigest(spirvDigest);
            builder.AppendUtf8(selected.Entry.Name);
            builder.AppendUInt32(selected.Entry.Function);
            foreach (var pair in selected.Interface.Specializations.OrderBy(p => p.Key))
            {
                builder.AppendUInt32(pair.Key);
                builder.AppendUInt64(pair.Value);
            }
            spirvDigest = builder.Finish();
        }
        var key = new SpirVReflectionCacheKey(
            SpirVDigest: spirvDigest,
            ProgramKind: programKind,
            MaxSpirVVersion: maxSpirVVersion,
            SupportsBindlessTextures: capabilities.SupportsBindlessTextures,
            UpdateAfterBind: updateAfterBind,
            RuntimeTextureCount: runtimeTextureCount,
            ReflectorVersion: selected == null ? ReflectorVersion : EntryReflectorVersion,
            LimitsDigest: _limitsDigest);
        var cache = _artifactHub.GetOrCreateCache<SpirVReflectionCacheKey, SpirVReflection>(ReflectionCacheSlot);
        SpirVReflection result = cache.GetOrAdd(
            key,
            _ => MakeImmutableReflection(ReflectSpirVUncached(spirvBytes, programKind, runtimeTextureCount, selected)),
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
            reflection.SpecializationConstants.ToImmutableArray())
        {
            StageInputs = reflection.StageInputs.ToImmutableArray(),
            StageOutputs = reflection.StageOutputs.ToImmutableArray(),
            StructLayouts = reflection.StructLayouts.ToImmutableArray(),
            PushConstants = reflection.PushConstants.ToImmutableArray(),
            LocalWorkgroupSize = reflection.LocalWorkgroupSize
        };

    private SpirVReflection ReflectSpirVUncached(byte[] spirvBytes, ShaderPreviewProgramKind programKind, int runtimeTextureCount,
        ShaderQuery? selected)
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
        var memberNames = new Dictionary<(uint StructId, uint MemberIdx), string>();
        var locations = new Dictionary<uint, uint>();
        var bindings = new Dictionary<uint, uint>();
        var descriptorSets = new Dictionary<uint, uint>();
        var specIds = new Dictionary<uint, uint>();
        var builtIns = new Dictionary<uint, uint>();
        var blockTypes = new HashSet<uint>();
        var bufferBlockTypes = new HashSet<uint>();
        var arrayStrides = new Dictionary<uint, uint>();
        var memberOffsets = new Dictionary<(uint StructId, uint MemberIdx), uint>();
        var memberMatrixStrides = new Dictionary<(uint StructId, uint MemberIdx), uint>();
        var memberRowMajor = new HashSet<(uint StructId, uint MemberIdx)>();
        var memberColMajor = new HashSet<(uint StructId, uint MemberIdx)>();

        var boolTypes = new HashSet<uint>();
        var intTypes = new Dictionary<uint, (uint Width, uint Signedness)>();
        var floatTypes = new Dictionary<uint, uint>();
        var vectorTypes = new Dictionary<uint, (uint ComponentType, uint Count)>();
        var matrixTypes = new Dictionary<uint, (uint ColumnType, uint ColumnCount)>();
        var structTypes = new Dictionary<uint, uint[]>();
        var imageTypes = new Dictionary<uint, (uint SampledType, uint Dim, uint Depth, uint Arrayed, uint Ms, uint Sampled, uint Format)>();
        var samplerTypes = new HashSet<uint>();
        var sampledImageTypes = new Dictionary<uint, uint>();
        var runtimeArrays = new Dictionary<uint, uint>();
        var arrayTypes = new Dictionary<uint, (uint ElementType, uint LengthId)>();
        var pointerTypes = new Dictionary<uint, (uint StorageClass, uint PointeeType)>();
        var uintConstants = new Dictionary<uint, uint>();
        var specConstDecls = new List<(uint ResultId, uint TypeId, ulong DefaultBits, bool IsBoolConst)>();
        var variables = new List<(uint ResultType, uint ResultId, uint StorageClass)>();
        int outputVertices = 0;
        SpirVLocalWorkgroupSize? localWorkgroupSize = null;
        (uint XId, uint YId, uint ZId)? localSizeIds = null;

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
                case SpirVOp.MemberName when wordCount >= 4:
                {
                    memberNames[(words[pos + 1], words[pos + 2])] = ReadSpirVString(words.Slice(pos + 3, wordCount - 3));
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
                    if (selected != null && words[pos + 1] != selected.Entry.Function) break;
                    uint mode = words[pos + 2];
                    if (mode == SpirVExecutionMode.OutputVertices)
                    {
                        outputVertices = (int)words[pos + 3];
                    }
                    else if (mode == SpirVExecutionMode.LocalSize && wordCount >= 6)
                    {
                        localWorkgroupSize = new SpirVLocalWorkgroupSize(words[pos + 3], words[pos + 4], words[pos + 5], false);
                    }
                    break;
                }
                case SpirVOp.ExecutionModeId when wordCount >= 6:
                {
                    if (selected != null && words[pos + 1] != selected.Entry.Function) break;
                    if (words[pos + 2] == SpirVExecutionMode.LocalSizeId)
                    {
                        localSizeIds = (words[pos + 3], words[pos + 4], words[pos + 5]);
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
                case SpirVOp.TypeMatrix when wordCount >= 4:
                {
                    matrixTypes[words[pos + 1]] = (words[pos + 2], words[pos + 3]);
                    break;
                }
                case SpirVOp.TypeStruct when wordCount >= 2:
                {
                    int memberCount = wordCount - 2;
                    structTypes[words[pos + 1]] = memberCount > 0 ? words.Slice(pos + 2, memberCount).ToArray() : Array.Empty<uint>();
                    break;
                }
                case SpirVOp.TypeImage when wordCount >= 9:
                {
                    imageTypes[words[pos + 1]] = (
                        words[pos + 2],
                        words[pos + 3],
                        words[pos + 4],
                        words[pos + 5],
                        words[pos + 6],
                        words[pos + 7],
                        words[pos + 8]);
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
                    if (intTypes.TryGetValue(words[pos + 1], out var intInfo) && intInfo.Width == 32u)
                    {
                        uintConstants[words[pos + 2]] = words[pos + 3];
                    }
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
                    else if (decoration == SpirVDecoration.Block)
                    {
                        blockTypes.Add(target);
                    }
                    else if (decoration == SpirVDecoration.BufferBlock)
                    {
                        bufferBlockTypes.Add(target);
                    }
                    else if (decoration == SpirVDecoration.BuiltIn && wordCount >= 4)
                    {
                        builtIns[target] = words[pos + 3];
                    }
                    else if (decoration == SpirVDecoration.ArrayStride && wordCount >= 4)
                    {
                        arrayStrides[target] = words[pos + 3];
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
                case SpirVOp.MemberDecorate when wordCount >= 4:
                {
                    var key = (words[pos + 1], words[pos + 2]);
                    uint decoration = words[pos + 3];
                    if (decoration == SpirVDecoration.Offset && wordCount >= 5)
                    {
                        memberOffsets[key] = words[pos + 4];
                    }
                    else if (decoration == SpirVDecoration.MatrixStride && wordCount >= 5)
                    {
                        memberMatrixStrides[key] = words[pos + 4];
                    }
                    else if (decoration == SpirVDecoration.RowMajor)
                    {
                        memberRowMajor.Add(key);
                    }
                    else if (decoration == SpirVDecoration.ColMajor)
                    {
                        memberColMajor.Add(key);
                    }
                    break;
                }
            }

            pos += wordCount;
        }

        if (localSizeIds.HasValue && !localWorkgroupSize.HasValue)
        {
            var ids = localSizeIds.Value;
            bool xOk = uintConstants.TryGetValue(ids.XId, out uint lx);
            bool yOk = uintConstants.TryGetValue(ids.YId, out uint ly);
            bool zOk = uintConstants.TryGetValue(ids.ZId, out uint lz);
            localWorkgroupSize = new SpirVLocalWorkgroupSize(
                xOk ? lx : 0u,
                yOk ? ly : 0u,
                zOk ? lz : 0u,
                UsesSpecializationOrId: !(xOk && yOk && zOk));
        }

        var reflectedInputs = new List<SpirVVertexInput>();
        var stageInputs = new List<SpirVStageIoVariable>();
        var stageOutputs = new List<SpirVStageIoVariable>();
        var reflectedBindings = new List<SpirVDescriptorBinding>();
        var pushConstants = new List<SpirVPushConstantInfo>();
        var layoutStructIds = new HashSet<uint>(blockTypes);
        layoutStructIds.UnionWith(bufferBlockTypes);
        HashSet<uint>? active = null;
        if (selected != null)
        {
            var info = selected.Interface;
            active = new HashSet<uint>();
            foreach (var item in info.Inputs)
                if (item.Usage != ShaderUsage.Declared) active.Add(item.Id);
            foreach (var item in info.Outputs)
                if (item.Usage != ShaderUsage.Declared) active.Add(item.Id);
            foreach (var item in info.Resources)
                if (item.Usage != ShaderUsage.Declared) active.Add(item.Id);
            if (info.WorkgroupSize is [uint x, uint y, uint z])
                localWorkgroupSize = new SpirVLocalWorkgroupSize(x, y, z, localSizeIds.HasValue);
            foreach (var item in selected.Constants)
                if (item.Value <= uint.MaxValue) uintConstants[item.Key] = (uint)item.Value;
        }

        foreach (var (ptrTypeId, varId, storageClass) in variables)
        {
            if (active != null && !active.Contains(varId))
                continue;
            if (!pointerTypes.TryGetValue(ptrTypeId, out var ptrInfo))
            {
                continue;
            }

            uint pointeeType = ptrInfo.PointeeType;
            string name = names.GetValueOrDefault(varId, string.Empty);

            if (storageClass is SpirVStorageClass.Input or SpirVStorageClass.Output)
            {
                bool isOutput = storageClass == SpirVStorageClass.Output;
                bool hasBuiltIn = builtIns.TryGetValue(varId, out uint builtInVal);
                bool hasLocation = locations.TryGetValue(varId, out uint loc);
                if (hasLocation || hasBuiltIn)
                {
                    var (compCount, compKind) = ClassifyIoType(pointeeType, vectorTypes, matrixTypes, arrayTypes, floatTypes, intTypes);
                    var ioVar = new SpirVStageIoVariable(
                        hasLocation ? (int)loc : -1,
                        name,
                        compCount,
                        compKind,
                        isOutput,
                        hasBuiltIn ? builtInVal : uint.MaxValue);
                    if (isOutput)
                    {
                        stageOutputs.Add(ioVar);
                    }
                    else
                    {
                        stageInputs.Add(ioVar);
                    }

                    if (programKind == ShaderPreviewProgramKind.Vertex && !isOutput && !hasBuiltIn && hasLocation)
                    {
                        reflectedInputs.Add(new SpirVVertexInput((int)loc, name, compCount, compKind));
                    }
                }
                continue;
            }

            if (storageClass == SpirVStorageClass.PushConstant)
            {
                uint pcBaseType = UnwrapArrayElementType(pointeeType, arrayTypes, runtimeArrays);
                if (structTypes.ContainsKey(pcBaseType))
                {
                    layoutStructIds.Add(pcBaseType);
                }
                pushConstants.Add(new SpirVPushConstantInfo(name, pcBaseType, null)
                {
                    StageFlags = MapShaderStageFlags(programKind)
                });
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
            if (limits.MaxBoundDescriptorSets > 0u && rawSet >= limits.MaxBoundDescriptorSets)
            {
                throw new InvalidDataException($"SPIR-V variable declares descriptor set {rawSet} exceeding maxBoundDescriptorSets ({limits.MaxBoundDescriptorSets}).");
            }
            int setNum = (int)rawSet;

            int descriptorCount = 1;
            uint baseType = pointeeType;
            bool runtime = runtimeArrays.TryGetValue(baseType, out uint elementType);
            if (runtime)
            {
                if (!capabilities.SupportsBindlessTextures || storageClass != SpirVStorageClass.UniformConstant ||
                    !(sampledImageTypes.ContainsKey(elementType) ||
                      imageTypes.TryGetValue(elementType, out var image) && image.Sampled == 1u && image.Dim != SpirVDim.Buffer))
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
            if ((ulong)bindingNum + (ulong)descriptorCount > 65536UL)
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
                    imageTypes.TryGetValue(imgTypeId, out var imgInfo);
                    var texDim = ResolveImageDimension(imgInfo);
                    uint descType = imgInfo.Dim == SpirVDim.Buffer
                        ? VK_DESCRIPTOR_TYPE_UNIFORM_TEXEL_BUFFER
                        : VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
                    reflectedBindings.Add(new SpirVDescriptorBinding(setNum, (int)bindingNum, descType,
                        descriptorCount, texDim, name, runtime)
                    {
                        ImageDim = imgInfo.Dim,
                        ImageDepth = imgInfo.Depth,
                        IsArrayed = imgInfo.Arrayed != 0u,
                        IsMultisampled = imgInfo.Ms != 0u,
                        ImageFormat = imgInfo.Format
                    });
                }
                else if (imageTypes.TryGetValue(baseType, out var imgInfo))
                {
                    var texDim = ResolveImageDimension(imgInfo);
                    uint descType = imgInfo.Dim == SpirVDim.Buffer
                        ? (imgInfo.Sampled == 2u ? VK_DESCRIPTOR_TYPE_STORAGE_TEXEL_BUFFER : VK_DESCRIPTOR_TYPE_UNIFORM_TEXEL_BUFFER)
                        : (imgInfo.Sampled == 2u ? VK_DESCRIPTOR_TYPE_STORAGE_IMAGE : VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE);
                    reflectedBindings.Add(new SpirVDescriptorBinding(setNum, (int)bindingNum, descType,
                        descriptorCount, texDim, name, runtime)
                    {
                        ImageDim = imgInfo.Dim,
                        ImageDepth = imgInfo.Depth,
                        IsArrayed = imgInfo.Arrayed != 0u,
                        IsMultisampled = imgInfo.Ms != 0u,
                        ImageFormat = imgInfo.Format
                    });
                }
            }
            else if (storageClass == SpirVStorageClass.Uniform)
            {
                if (structTypes.ContainsKey(baseType))
                {
                    layoutStructIds.Add(baseType);
                }
                uint descType = bufferBlockTypes.Contains(baseType)
                    ? VK_DESCRIPTOR_TYPE_STORAGE_BUFFER
                    : VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER;
                reflectedBindings.Add(new SpirVDescriptorBinding(setNum, (int)bindingNum, descType,
                    descriptorCount, ShaderPreviewTextureDimension.Texture2D, name));
            }
            else if (storageClass == SpirVStorageClass.StorageBuffer)
            {
                if (structTypes.ContainsKey(baseType))
                {
                    layoutStructIds.Add(baseType);
                }
                reflectedBindings.Add(new SpirVDescriptorBinding(setNum, (int)bindingNum, VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,
                    descriptorCount, ShaderPreviewTextureDimension.Texture2D, name));
            }
        }

        var structLayoutsById = new Dictionary<uint, SpirVStructLayout>();
        var pendingStructs = new Stack<uint>(layoutStructIds);
        while (pendingStructs.Count > 0)
        {
            uint structId = pendingStructs.Pop();
            if (structLayoutsById.ContainsKey(structId) || !structTypes.TryGetValue(structId, out uint[]? memberTypes))
            {
                continue;
            }

            var reflectedMembers = new SpirVStructMemberLayout[memberTypes.Length];
            int structEnd = 0;
            for (int m = 0; m < memberTypes.Length; m++)
            {
                uint memberIdx = (uint)m;
                uint memberType = memberTypes[m];
                bool isRuntimeArray = runtimeArrays.ContainsKey(memberType);
                int arrayStride = arrayStrides.TryGetValue(memberType, out uint strideVal) ? (int)strideVal : 0;
                uint elemType = UnwrapArrayElementType(memberType, arrayTypes, runtimeArrays);
                bool isMatrix = matrixTypes.TryGetValue(elemType, out var matInfo);
                int matCols = isMatrix ? (int)matInfo.ColumnCount : 0;
                int matRows = isMatrix && vectorTypes.TryGetValue(matInfo.ColumnType, out var colVec) ? (int)colVec.Count : 0;
                if (structTypes.ContainsKey(elemType) && !structLayoutsById.ContainsKey(elemType))
                {
                    pendingStructs.Push(elemType);
                }

                var key = (structId, memberIdx);
                int byteOffset = memberOffsets.TryGetValue(key, out uint offVal) ? (int)offVal : -1;
                int matStride = memberMatrixStrides.TryGetValue(key, out uint msVal) ? (int)msVal : 0;
                bool isRowMajor = memberRowMajor.Contains(key);
                bool isColMajor = memberColMajor.Contains(key);
                int memberSize = ComputeTypeByteSize(
                    memberType,
                    matStride,
                    isRowMajor,
                    boolTypes,
                    intTypes,
                    floatTypes,
                    vectorTypes,
                    matrixTypes,
                    structTypes,
                    arrayTypes,
                    runtimeArrays,
                    arrayStrides,
                    memberOffsets,
                    memberMatrixStrides,
                    memberRowMajor,
                    uintConstants,
                    visitingStructs: new HashSet<uint> { structId });
                if (byteOffset >= 0 && memberSize > 0)
                {
                    int memberEnd = checked(byteOffset + memberSize);
                    if (memberEnd > structEnd)
                    {
                        structEnd = memberEnd;
                    }
                }
                reflectedMembers[m] = new SpirVStructMemberLayout(
                    m,
                    memberNames.GetValueOrDefault(key, string.Empty),
                    memberType,
                    byteOffset,
                    matStride,
                    isRowMajor,
                    isColMajor,
                    arrayStride,
                    matCols,
                    matRows,
                    isMatrix,
                    isRuntimeArray)
                {
                    ByteSize = memberSize
                };
            }

            structLayoutsById[structId] = new SpirVStructLayout(
                structId,
                names.GetValueOrDefault(structId, string.Empty),
                blockTypes.Contains(structId),
                bufferBlockTypes.Contains(structId),
                reflectedMembers)
            {
                ByteSize = structEnd
            };
        }

        for (int i = 0; i < pushConstants.Count; i++)
        {
            var pc = pushConstants[i];
            if (structLayoutsById.TryGetValue(pc.TypeId, out var pcLayout))
            {
                ComputePushConstantRange(pcLayout, out int pcOffset, out int pcSize);
                pushConstants[i] = pc with
                {
                    Layout = pcLayout,
                    ByteOffset = pcOffset,
                    ByteSize = pcSize
                };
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
        stageInputs.Sort(static (a, b) => a.Location.CompareTo(b.Location));
        stageOutputs.Sort(static (a, b) => a.Location.CompareTo(b.Location));
        var specConstants = VulkanShaderSpecialization.BuildSpecializationMetadata(
            names,
            specIds,
            boolTypes,
            intTypes,
            floatTypes,
            specConstDecls);
        return new SpirVReflection(entryPoints, reflectedInputs, reflectedBindings, outputVertices, specConstants)
        {
            StageInputs = stageInputs,
            StageOutputs = stageOutputs,
            StructLayouts = new List<SpirVStructLayout>(structLayoutsById.Values),
            PushConstants = pushConstants,
            LocalWorkgroupSize = localWorkgroupSize
        };
    }

    private static uint MapShaderStageFlags(ShaderPreviewProgramKind kind) => kind switch
    {
        ShaderPreviewProgramKind.Vertex => VK_SHADER_STAGE_VERTEX_BIT,
        ShaderPreviewProgramKind.Hull => VK_SHADER_STAGE_TESSELLATION_CONTROL_BIT,
        ShaderPreviewProgramKind.Domain => VK_SHADER_STAGE_TESSELLATION_EVALUATION_BIT,
        ShaderPreviewProgramKind.Geometry => VK_SHADER_STAGE_GEOMETRY_BIT,
        ShaderPreviewProgramKind.Pixel => VK_SHADER_STAGE_FRAGMENT_BIT,
        ShaderPreviewProgramKind.Compute => VK_SHADER_STAGE_COMPUTE_BIT,
        _ => 0u
    };

    private static void ComputePushConstantRange(SpirVStructLayout layout, out int byteOffset, out int byteSize)
    {
        int minOffset = int.MaxValue;
        int maxEnd = 0;
        for (int i = 0; i < layout.Members.Count; i++)
        {
            var member = layout.Members[i];
            if (member.ByteOffset < 0)
            {
                continue;
            }
            if (member.ByteOffset < minOffset)
            {
                minOffset = member.ByteOffset;
            }
            int end = member.ByteSize > 0 ? checked(member.ByteOffset + member.ByteSize) : member.ByteOffset;
            if (end > maxEnd)
            {
                maxEnd = end;
            }
        }

        if (minOffset == int.MaxValue || maxEnd <= minOffset)
        {
            byteOffset = 0;
            byteSize = layout.ByteSize > 0 ? checked((layout.ByteSize + 3) & ~3) : 0;
            return;
        }

        int alignedOffset = minOffset & ~3;
        int alignedEnd = checked((maxEnd + 3) & ~3);
        byteOffset = alignedOffset;
        byteSize = alignedEnd - alignedOffset;
    }

    private static int ComputeTypeByteSize(
        uint typeId,
        int memberMatrixStride,
        bool memberRowMajor,
        HashSet<uint> boolTypes,
        Dictionary<uint, (uint Width, uint Signedness)> intTypes,
        Dictionary<uint, uint> floatTypes,
        Dictionary<uint, (uint ComponentType, uint Count)> vectorTypes,
        Dictionary<uint, (uint ColumnType, uint ColumnCount)> matrixTypes,
        Dictionary<uint, uint[]> structTypes,
        Dictionary<uint, (uint ElementType, uint LengthId)> arrayTypes,
        Dictionary<uint, uint> runtimeArrays,
        Dictionary<uint, uint> arrayStrides,
        Dictionary<(uint StructId, uint MemberIdx), uint> memberOffsets,
        Dictionary<(uint StructId, uint MemberIdx), uint> memberMatrixStrides,
        HashSet<(uint StructId, uint MemberIdx)> memberRowMajorSet,
        Dictionary<uint, uint> uintConstants,
        HashSet<uint> visitingStructs)
    {
        if (runtimeArrays.ContainsKey(typeId))
        {
            return 0;
        }
        if (floatTypes.TryGetValue(typeId, out uint floatWidth))
        {
            return Math.Max(1, (int)(floatWidth >> 3));
        }
        if (intTypes.TryGetValue(typeId, out var intInfo))
        {
            return Math.Max(1, (int)(intInfo.Width >> 3));
        }
        if (boolTypes.Contains(typeId))
        {
            return 4;
        }
        if (vectorTypes.TryGetValue(typeId, out var vec))
        {
            int scalarSize = ComputeTypeByteSize(
                vec.ComponentType,
                0,
                false,
                boolTypes,
                intTypes,
                floatTypes,
                vectorTypes,
                matrixTypes,
                structTypes,
                arrayTypes,
                runtimeArrays,
                arrayStrides,
                memberOffsets,
                memberMatrixStrides,
                memberRowMajorSet,
                uintConstants,
                visitingStructs);
            return checked(scalarSize * (int)vec.Count);
        }
        if (matrixTypes.TryGetValue(typeId, out var mat))
        {
            if (memberMatrixStride > 0)
            {
                int majorCount = memberRowMajor && vectorTypes.TryGetValue(mat.ColumnType, out var colVec)
                    ? (int)colVec.Count
                    : (int)mat.ColumnCount;
                return checked(majorCount * memberMatrixStride);
            }
            int colSize = ComputeTypeByteSize(
                mat.ColumnType,
                0,
                false,
                boolTypes,
                intTypes,
                floatTypes,
                vectorTypes,
                matrixTypes,
                structTypes,
                arrayTypes,
                runtimeArrays,
                arrayStrides,
                memberOffsets,
                memberMatrixStrides,
                memberRowMajorSet,
                uintConstants,
                visitingStructs);
            return checked(colSize * (int)mat.ColumnCount);
        }
        if (arrayTypes.TryGetValue(typeId, out var arr))
        {
            if (!uintConstants.TryGetValue(arr.LengthId, out uint len) || len == 0u)
            {
                return 0;
            }
            int stride = arrayStrides.TryGetValue(typeId, out uint explicitStride) && explicitStride > 0u
                ? (int)explicitStride
                : ComputeTypeByteSize(
                    arr.ElementType,
                    memberMatrixStride,
                    memberRowMajor,
                    boolTypes,
                    intTypes,
                    floatTypes,
                    vectorTypes,
                    matrixTypes,
                    structTypes,
                    arrayTypes,
                    runtimeArrays,
                    arrayStrides,
                    memberOffsets,
                    memberMatrixStrides,
                    memberRowMajorSet,
                    uintConstants,
                    visitingStructs);
            return checked((int)len * stride);
        }
        if (structTypes.TryGetValue(typeId, out uint[]? members))
        {
            if (!visitingStructs.Add(typeId))
            {
                return 0;
            }
            try
            {
                int maxEnd = 0;
                for (int m = 0; m < members.Length; m++)
                {
                    var key = (typeId, (uint)m);
                    if (!memberOffsets.TryGetValue(key, out uint offVal))
                    {
                        continue;
                    }
                    int subMatStride = memberMatrixStrides.TryGetValue(key, out uint msVal) ? (int)msVal : 0;
                    bool subRowMajor = memberRowMajorSet.Contains(key);
                    int subSize = ComputeTypeByteSize(
                        members[m],
                        subMatStride,
                        subRowMajor,
                        boolTypes,
                        intTypes,
                        floatTypes,
                        vectorTypes,
                        matrixTypes,
                        structTypes,
                        arrayTypes,
                        runtimeArrays,
                        arrayStrides,
                        memberOffsets,
                        memberMatrixStrides,
                        memberRowMajorSet,
                        uintConstants,
                        visitingStructs);
                    int end = checked((int)offVal + subSize);
                    if (end > maxEnd)
                    {
                        maxEnd = end;
                    }
                }
                return maxEnd;
            }
            finally
            {
                visitingStructs.Remove(typeId);
            }
        }
        return 0;
    }

    private static uint UnwrapArrayElementType(
        uint typeId,
        Dictionary<uint, (uint ElementType, uint LengthId)> arrayTypes,
        Dictionary<uint, uint> runtimeArrays)
    {
        uint current = typeId;
        while (true)
        {
            if (arrayTypes.TryGetValue(current, out var arr))
            {
                current = arr.ElementType;
            }
            else if (runtimeArrays.TryGetValue(current, out uint elem))
            {
                current = elem;
            }
            else
            {
                return current;
            }
        }
    }

    private static (int ComponentCount, VertexComponentKind ComponentKind) ClassifyIoType(
        uint pointeeType,
        Dictionary<uint, (uint ComponentType, uint Count)> vectorTypes,
        Dictionary<uint, (uint ColumnType, uint ColumnCount)> matrixTypes,
        Dictionary<uint, (uint ElementType, uint LengthId)> arrayTypes,
        Dictionary<uint, uint> floatTypes,
        Dictionary<uint, (uint Width, uint Signedness)> intTypes)
    {
        uint baseType = pointeeType;
        while (arrayTypes.TryGetValue(baseType, out var arr))
        {
            baseType = arr.ElementType;
        }
        if (matrixTypes.TryGetValue(baseType, out var mat))
        {
            baseType = mat.ColumnType;
        }
        if (vectorTypes.TryGetValue(baseType, out var vec))
        {
            return ((int)vec.Count, ClassifyScalar(vec.ComponentType, floatTypes, intTypes));
        }
        return (1, ClassifyScalar(baseType, floatTypes, intTypes));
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
        (uint SampledType, uint Dim, uint Depth, uint Arrayed, uint Ms, uint Sampled, uint Format) info) => info.Dim switch
    {
        SpirVDim.Dim3D => ShaderPreviewTextureDimension.Texture3D,
        SpirVDim.Cube when info.Arrayed != 0 => ShaderPreviewTextureDimension.TextureCubeArray,
        SpirVDim.Cube => ShaderPreviewTextureDimension.Cube,
        SpirVDim.Dim2D when info.Arrayed != 0 => ShaderPreviewTextureDimension.Texture2DArray,
        SpirVDim.Dim1D when info.Arrayed != 0 => ShaderPreviewTextureDimension.Texture2DArray,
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
