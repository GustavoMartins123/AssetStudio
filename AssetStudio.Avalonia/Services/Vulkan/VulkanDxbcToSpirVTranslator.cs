using System;
using System.Collections.Immutable;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.SpirV;
using AssetStudio.Avalonia.Services.Vulkan.DxbcSpirV;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal enum FallbackMdiLayoutMode
{
    Standard = 0,
    Extended = 1
}

/// <summary>
/// Self-contained, deterministic SM4/SM5 DXBC to Vulkan SPIR-V 1.0–1.6 translator facade.
/// Delegates translation to modular emitters in <see cref="DxbcSpirV"/>, shared binding computation
/// to <see cref="SpirVDescriptorBindings"/>, and built-in compaction compute kernels to
/// <see cref="VulkanBuiltinSpirVKernels"/>.
/// Fails explicitly on any unsupported stage, opcode, operand, or resource declaration.
/// </summary>
internal sealed class VulkanDxbcToSpirVTranslator
{
    internal const string TranslatorVersion = "dxbc-spirv-v1";
    internal const int FallbackMdiDrawDataSlot = 10;
    internal const uint FallbackMdiDrawDataStrideUInts = 68u;
    internal const uint FallbackMdiExtendedDrawDataStrideUInts = 116u;
    internal const uint FallbackMdiExtendedCbWordOffset = 72u;
    internal const int FallbackExtendedCbSlot = 7;
    internal const int FallbackDetailAlbedoMapSlot = 38;
    internal const int FallbackDetailNormalMapSlot = 39;
    internal const int FallbackHeightMapSlot = 40;
    internal const uint FallbackMdiDrawIndexLocation = 8u;

    internal static int ComputeDxbcBinding(DxbcShaderStage stage, int bank, int slot) =>
        SpirVDescriptorBindings.ComputeD3DRegisterBinding((int)stage, bank, slot);

    internal static byte[] Translate(DxbcProgram program, VulkanShaderTargetProfile targetProfile)
    {
        ArgumentNullException.ThrowIfNull(program);
        if (program.Stage is not (DxbcShaderStage.Vertex or DxbcShaderStage.Pixel or DxbcShaderStage.Compute
            or DxbcShaderStage.Geometry or DxbcShaderStage.Hull or DxbcShaderStage.Domain))
        {
            throw SpirVTranslationDiagnostics.UnsupportedStage("DXBC", program.Stage.ToString());
        }
        return DxbcSpirVInstructionDispatcher.Translate(program, targetProfile);
    }

    internal static byte[] TranslateFallbackPbrMdi(DxbcProgram program, VulkanShaderTargetProfile targetProfile, bool bindless) =>
        TranslateFallbackPbrMdi(program, targetProfile, bindless, FallbackMdiLayoutMode.Standard, artifactHub: null);

    internal static byte[] TranslateFallbackPbrMdi(
        DxbcProgram program,
        VulkanShaderTargetProfile targetProfile,
        bool bindless,
        IShaderArtifactShareHub? artifactHub) =>
        TranslateFallbackPbrMdi(program, targetProfile, bindless, FallbackMdiLayoutMode.Standard, artifactHub);

    internal static byte[] TranslateFallbackPbrMdi(
        DxbcProgram program,
        VulkanShaderTargetProfile targetProfile,
        bool bindless,
        FallbackMdiLayoutMode layoutMode,
        IShaderArtifactShareHub? artifactHub = null)
    {
        ArgumentNullException.ThrowIfNull(program);
        if (program.Stage is not (DxbcShaderStage.Vertex or DxbcShaderStage.Pixel))
        {
            throw SpirVTranslationDiagnostics.UnsupportedFeature(
                program.Stage.ToString(),
                "Fallback PBR MDI",
                $"Fallback PBR MDI specialization only supports Vertex and Pixel stages (got {program.Stage}).");
        }
        if (bindless && !targetProfile.SupportsBindlessTextures)
        {
            throw SpirVTranslationDiagnostics.CapabilityRequired(
                program.Stage.ToString(),
                "BindlessTextures",
                "Bindless Fallback PBR specialization requires enabled sampled image descriptor indexing.");
        }

        bool extended = layoutMode == FallbackMdiLayoutMode.Extended;
        IShaderArtifactShareHub hub = artifactHub ?? ShaderArtifactShareHub.Default;
        var stage = (ShaderPreviewProgramKind)program.Stage;
        ShaderContentDigest capabilityDigest = VulkanShaderArtifactCache.ComputeVulkanCapabilityDigest(targetProfile);
        if (extended)
        {
            using var capBuilder = ShaderDigestBuilder.Create();
            capBuilder.AppendDigest(capabilityDigest);
            capBuilder.AppendInt32((int)layoutMode);
            capabilityDigest = capBuilder.Finish();
        }
        var key = new ShaderTranslationCacheKey(
            SourceDigest: ComputeProgramDigest(program),
            SourceFormat: (int)PreviewShaderIrFormat.Dxbc,
            Stage: (int)stage,
            EntryPoint: "main",
            SpecializationMode: ShaderTranslationSpecializationMode.FallbackMdi,
            Bindless: bindless,
            EnableDynamicDescriptorIndexing: false,
            EnableTypedBuffers: false,
            EffectiveCapabilityDigest: capabilityDigest,
            TranslatorVersion: TranslatorVersion,
            ExternalToolFingerprint: string.Empty,
            CodeFingerprint: hub.CodeFingerprint);

        ShaderContentDigest configDigest;
        using (var builder = ShaderDigestBuilder.Create())
        {
            builder.AppendInt32((int)ShaderTranslationSpecializationMode.FallbackMdi);
            builder.AppendBool(bindless);
            if (extended)
            {
                builder.AppendInt32((int)layoutMode);
            }
            builder.AppendDigest(capabilityDigest);
            configDigest = builder.Finish();
        }

        ShaderCacheInvalidationStamp stamp = ShaderCacheInvalidationStamp.Create(
            translatorVersion: TranslatorVersion,
            backendKind: ShaderCacheBackendKind.Vulkan,
            configurationFingerprint: configDigest,
            capabilityFingerprint: capabilityDigest,
            hardwareFingerprint: ShaderContentDigest.Zero,
            externalToolFingerprint: string.Empty,
            codeFingerprintOverride: hub.CodeFingerprint);

        ImmutableArray<byte> translated = hub.GetOrTranslateSpirV(
            key,
            stamp,
            ShaderPipelineStage.DxbcToSpirV,
            () =>
            {
                byte[] produced = DxbcSpirVInstructionDispatcher.Translate(
                    program,
                    targetProfile,
                    new DxbcSpirVFallbackMdiStrategy(bindless, extended));
                VulkanShaderTranslator.ValidateSpirV(produced, stage, "main", targetProfile.MaxSpirVVersion);
                return produced;
            },
            bytes => VulkanShaderTranslator.TryValidateSpirVForCache(bytes, stage, "main", targetProfile.MaxSpirVVersion));
        return translated.AsSpan().ToArray();
    }

    internal static byte[] BuildCompactVisibleIndirectDrawsSpirV() =>
        VulkanBuiltinSpirVKernels.BuildCompactVisibleIndirectDrawsSpirV();

    private static ShaderContentDigest ComputeProgramDigest(DxbcProgram program)
    {
        using var builder = ShaderDigestBuilder.Create();
        builder.AppendInt32((int)program.Stage);
        builder.AppendInt32(program.MajorVersion);
        builder.AppendInt32(program.MinorVersion);
        builder.AppendInt32(program.TempRegisterCount);
        builder.AppendUInt32(program.ThreadsX);
        builder.AppendUInt32(program.ThreadsY);
        builder.AppendUInt32(program.ThreadsZ);
        builder.AppendUInt32(program.InputControlPoints);
        builder.AppendUInt32(program.OutputControlPoints);
        builder.AppendInt32((int)program.TessellatorDomain);
        builder.AppendInt32((int)program.TessellatorPartitioning);
        builder.AppendInt32((int)program.TessellatorOutputPrimitive);
        builder.AppendInt32((int)program.GeometryInputPrimitive);
        builder.AppendInt32((int)program.GeometryOutputTopology);
        builder.AppendUInt32(program.GeometryMaxOutputVertices);

        AppendSignatures(builder, program.Inputs);
        AppendSignatures(builder, program.Outputs);
        AppendSignatures(builder, program.PatchConstants);

        builder.AppendInt32(program.IndexableTemps.Count);
        for (int i = 0; i < program.IndexableTemps.Count; i++)
        {
            var t = program.IndexableTemps[i];
            builder.AppendInt32(t.Index);
            builder.AppendUInt32(t.RegisterCount);
            builder.AppendUInt32(t.ComponentCount);
        }

        builder.AppendInt32(program.ConstantBuffers.Count);
        for (int i = 0; i < program.ConstantBuffers.Count; i++)
        {
            var cb = program.ConstantBuffers[i];
            builder.AppendInt32(cb.Slot);
            builder.AppendInt32(cb.Vec4Count);
            builder.AppendBool(cb.DynamicIndexed);
        }

        builder.AppendInt32(program.Resources.Count);
        for (int i = 0; i < program.Resources.Count; i++)
        {
            var r = program.Resources[i];
            builder.AppendInt32(r.Slot);
            builder.AppendUInt32((uint)r.Dimension);
            builder.AppendUInt32((uint)r.ReturnType);
            builder.AppendUInt32(r.SampleCount);
            builder.AppendUInt32(r.Stride);
        }

        builder.AppendInt32(program.Samplers.Count);
        for (int i = 0; i < program.Samplers.Count; i++)
        {
            var s = program.Samplers[i];
            builder.AppendInt32(s.Slot);
            builder.AppendBool(s.IsComparison);
        }

        builder.AppendInt32(program.UnorderedAccessViews.Count);
        for (int i = 0; i < program.UnorderedAccessViews.Count; i++)
        {
            var u = program.UnorderedAccessViews[i];
            builder.AppendInt32(u.Slot);
            builder.AppendUInt32((uint)u.Dimension);
            builder.AppendUInt32((uint)u.ReturnType);
            builder.AppendUInt32(u.Stride);
            builder.AppendBool(u.GloballyCoherent);
            builder.AppendBool(u.HasCounter);
        }

        builder.AppendInt32(program.ThreadGroupSharedMemories.Count);
        for (int i = 0; i < program.ThreadGroupSharedMemories.Count; i++)
        {
            var g = program.ThreadGroupSharedMemories[i];
            builder.AppendInt32(g.Slot);
            builder.AppendUInt32(g.Stride);
            builder.AppendUInt32(g.Count);
            builder.AppendBool(g.IsStructured);
        }

        builder.AppendInt32(program.InputDeclarations.Count);
        for (int i = 0; i < program.InputDeclarations.Count; i++)
        {
            var d = program.InputDeclarations[i];
            builder.AppendUInt32(d.Register);
            builder.AppendByte(d.Mask);
            builder.AppendUInt32((uint)d.Interpolation);
            builder.AppendUInt32((uint)d.SystemValue);
            builder.AppendBool(d.IsIndexed);
            builder.AppendUInt32(d.ArrayLength);
        }

        builder.AppendInt32(program.OutputDeclarations.Count);
        for (int i = 0; i < program.OutputDeclarations.Count; i++)
        {
            var d = program.OutputDeclarations[i];
            builder.AppendUInt32(d.Register);
            builder.AppendByte(d.Mask);
            builder.AppendUInt32((uint)d.SystemValue);
            builder.AppendBool(d.IsIndexed);
            builder.AppendUInt32(d.ArrayLength);
        }

        builder.AppendInt32(program.ImmediateConstantBuffer.Length);
        for (int i = 0; i < program.ImmediateConstantBuffer.Length; i++)
        {
            builder.AppendUInt32(program.ImmediateConstantBuffer[i]);
        }

        builder.AppendInt32(program.Instructions.Count);
        for (int i = 0; i < program.Instructions.Count; i++)
        {
            var inst = program.Instructions[i];
            builder.AppendUInt32(inst.Opcode);
            builder.AppendUInt32(inst.OpcodeToken);
            builder.AppendBool(inst.Saturate);
            builder.AppendBool(inst.TestNonZero);
            builder.AppendUInt32(inst.PreciseMask);
            builder.AppendUInt32(inst.Controls);
            builder.AppendInt32(inst.TexOffsetU);
            builder.AppendInt32(inst.TexOffsetV);
            builder.AppendInt32(inst.TexOffsetW);
            builder.AppendBool(inst.HasTexOffset);
            builder.AppendUInt32((uint)inst.ExtendedResourceDim);
            builder.AppendUInt32(inst.ExtendedReturnTypes);

            builder.AppendInt32(inst.Operands.Length);
            for (int j = 0; j < inst.Operands.Length; j++)
            {
                AppendOperand(builder, inst.Operands[j]);
            }

            builder.AppendInt32(inst.RawCustomData.Length);
            for (int j = 0; j < inst.RawCustomData.Length; j++)
            {
                builder.AppendUInt32(inst.RawCustomData[j]);
            }
        }

        return builder.Finish();
    }

    private static void AppendSignatures(ShaderDigestBuilder builder, System.Collections.Generic.IReadOnlyList<DxbcSignatureElement> elements)
    {
        builder.AppendInt32(elements.Count);
        for (int i = 0; i < elements.Count; i++)
        {
            var e = elements[i];
            builder.AppendUtf8(e.SemanticName);
            builder.AppendUInt32(e.SemanticIndex);
            builder.AppendUInt32((uint)e.SystemValue);
            builder.AppendUInt32((uint)e.ComponentType);
            builder.AppendUInt32(e.Register);
            builder.AppendByte(e.Mask);
            builder.AppendByte(e.ReadWriteMask);
            builder.AppendUInt32(e.Stream);
        }
    }

    private static void AppendOperand(ShaderDigestBuilder builder, DxbcOperand op)
    {
        builder.AppendUInt32((uint)op.Type);
        builder.AppendInt32(op.ComponentCount);
        builder.AppendUInt32((uint)op.SelectionMode);
        builder.AppendByte(op.WriteMask);
        builder.AppendByte(op.SwizzleX);
        builder.AppendByte(op.SwizzleY);
        builder.AppendByte(op.SwizzleZ);
        builder.AppendByte(op.SwizzleW);
        builder.AppendBool(op.Negate);
        builder.AppendBool(op.Absolute);

        builder.AppendInt32(op.Indices.Length);
        for (int i = 0; i < op.Indices.Length; i++)
        {
            var idx = op.Indices[i];
            builder.AppendUInt32(idx.Immediate);
            builder.AppendBool(idx.IsRelative);
            builder.AppendBool(idx.Relative != null);
            if (idx.Relative != null)
            {
                AppendOperand(builder, idx.Relative);
            }
        }

        builder.AppendInt32(op.ImmediateValues.Length);
        for (int i = 0; i < op.ImmediateValues.Length; i++)
        {
            builder.AppendUInt32(op.ImmediateValues[i]);
        }
    }
}
