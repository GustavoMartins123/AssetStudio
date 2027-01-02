using System;
using System.Collections.Generic;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed record CompiledSpirVStage(
    ShaderPreviewProgramKind ProgramKind,
    uint VkStageBit,
    ulong Module,
    string EntryPoint,
    SpirVReflection Reflection,
    ShaderPreviewStage? LegacyStage,
    bool Translated,
    bool FromDxbc,
    VulkanPackedSpecialization Specialization,
    ShaderContentDigest SpirVDigest = default,
    ulong SharedModule = 0,
    VulkanShaderOrigin Origin = VulkanShaderOrigin.EngineSpirV,
    int SpirVByteLength = 0)
{
    internal ulong EffectiveModule => SharedModule != 0 ? SharedModule : Module;
    internal global::AssetStudio.Shaders.SpirV.ShaderInterface? SelectedInterface { get; init; }
}

internal readonly record struct GraphicsPipelineVariantKey(
    RenderPassKey RenderPassKey,
    PreviewPrimitiveTopology Topology,
    ulong SpecializationHash,
    string SpecializationKey);

internal sealed class VkGraphicsPipelineResource(
    PreviewGraphicsPipelineDesc desc,
    IReadOnlyList<CompiledSpirVStage> stages,
    IReadOnlyList<MergedDescriptorSet> descriptorSets,
    ulong[] setLayouts,
    ulong pipelineLayout,
    MergedDescriptorSet?[] setsByIndex,
    int[] entriesPerSet,
    VulkanDescriptorCounts[] requiredCountsPerSet,
    bool[] setUsesUpdateAfterBind,
    bool[] setHasRuntimeArray,
    VkVertexInputBindingDescription[] vertexBindings,
    VkVertexInputAttributeDescription[] vertexAttributes,
    int patchControlPoints)
{
    public PreviewGraphicsPipelineDesc Desc { get; } = desc;
    internal required bool UsesPushDescriptorSet0 { get; init; }
    internal required VkPushConstantRange[] PushConstantRanges { get; init; }
    public IReadOnlyList<CompiledSpirVStage> Stages { get; } = stages;
    internal (string Key, ulong Hash) Specialization { get; } = VulkanPipelineLibrary.BuildCanonicalPipelineSpecializationKey(stages);
    public IReadOnlyList<MergedDescriptorSet> DescriptorSets { get; } = descriptorSets;
    public ulong[] SetLayouts { get; } = setLayouts;
    public ulong PipelineLayout { get; internal set; } = pipelineLayout;
    public MergedDescriptorSet?[] SetsByIndex { get; } = setsByIndex;
    public int[] EntriesPerSet { get; } = entriesPerSet;
    public VulkanDescriptorCounts[] RequiredCountsPerSet { get; } = requiredCountsPerSet;
    public bool[] SetUsesUpdateAfterBind { get; } = setUsesUpdateAfterBind;
    public bool[] SetHasRuntimeArray { get; } = setHasRuntimeArray;
    public required PersistentBindlessSet?[] PersistentBindlessSets { get; init; }
    public VkVertexInputBindingDescription[] VertexBindings { get; } = vertexBindings;
    public VkVertexInputAttributeDescription[] VertexAttributes { get; } = vertexAttributes;
    public int PatchControlPoints { get; } = patchControlPoints;
    public Dictionary<GraphicsPipelineVariantKey, ulong> CompiledVariants { get; } = new();
    internal Dictionary<GraphicsPipelineVariantKey, ulong> SharedCompiledVariants { get; } = new();

    internal void DetachSharedHandlesForRetirement()
    {
        SharedCompiledVariants.Clear();
        PipelineLayout = 0;
        Array.Clear(SetLayouts);
    }
}

internal sealed class VkComputePipelineResource(
    PreviewComputePipelineDesc desc,
    CompiledSpirVStage stage,
    IReadOnlyList<MergedDescriptorSet> descriptorSets,
    ulong[] setLayouts,
    ulong pipelineLayout,
    MergedDescriptorSet?[] setsByIndex,
    int[] entriesPerSet,
    VulkanDescriptorCounts[] requiredCountsPerSet,
    bool[] setUsesUpdateAfterBind,
    bool[] setHasRuntimeArray,
    ulong pipeline)
{
    public PreviewComputePipelineDesc Desc { get; } = desc;
    internal required bool UsesPushDescriptorSet0 { get; init; }
    internal required VkPushConstantRange[] PushConstantRanges { get; init; }
    public CompiledSpirVStage Stage { get; internal set; } = stage;
    public IReadOnlyList<MergedDescriptorSet> DescriptorSets { get; } = descriptorSets;
    public ulong[] SetLayouts { get; } = setLayouts;
    public ulong PipelineLayout { get; internal set; } = pipelineLayout;
    public MergedDescriptorSet?[] SetsByIndex { get; } = setsByIndex;
    public int[] EntriesPerSet { get; } = entriesPerSet;
    public VulkanDescriptorCounts[] RequiredCountsPerSet { get; } = requiredCountsPerSet;
    public bool[] SetUsesUpdateAfterBind { get; } = setUsesUpdateAfterBind;
    public bool[] SetHasRuntimeArray { get; } = setHasRuntimeArray;
    public required PersistentBindlessSet?[] PersistentBindlessSets { get; init; }
    public ulong Pipeline { get; internal set; } = pipeline;
    private ulong _computeUseSequence;

    internal void DetachSharedHandlesForRetirement()
    {
        Pipeline = 0;
        PipelineLayout = 0;
        Array.Clear(SetLayouts);
    }

    internal void RecordComputeUse(ulong computeSequence)
    {
        if (computeSequence != 0)
        {
            _computeUseSequence = computeSequence;
        }
    }

    internal bool IsUsedByCompute(ulong pendingSequence) =>
        pendingSequence != 0 && _computeUseSequence == pendingSequence;
}
