using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using AssetStudio.Avalonia.Services.Shaders.Caching;

namespace AssetStudio.Avalonia.Services.Dxbc;

internal static class DxbcToGlslTranslator
{
    internal const string DxbcToGlslTranslatorVersion = "dxbc-glsl-v1";
    private const string GraphicsTranslationSlotName = "glsl.graphics.translations";
    private const string ComputeTranslationSlotName = "glsl.compute.translations";

    private static readonly ConditionalWeakTable<IShaderArtifactShareHub, SingleFlightCache<ShaderContentDigest, ImmutableDictionary<int, int>>> ArraySamplersByHub = new();

    internal static IReadOnlyDictionary<int, int> GetArraySamplers(byte[] bytecode) =>
        GetArraySamplers(bytecode, ShaderArtifactShareHub.Default);

    internal static IReadOnlyDictionary<int, int> GetArraySamplers(byte[] bytecode, IShaderArtifactShareHub? hub)
    {
        ArgumentNullException.ThrowIfNull(bytecode);
        var resolvedHub = hub ?? ShaderArtifactShareHub.Default;
        var cache = ArraySamplersByHub.GetValue(
            resolvedHub,
            static _ => new SingleFlightCache<ShaderContentDigest, ImmutableDictionary<int, int>>());
        var digest = ShaderContentDigest.Compute(bytecode);
        return cache.GetOrAdd(digest, d =>
        {
            var program = DxbcProgramCache.GetOrParse(resolvedHub, bytecode, d);
            var slots = new Dictionary<int, int>();
            foreach (var resource in program.Resources)
                if (resource.Dimension == DxbcResourceDimension.Texture2D && resource.ReturnType == DxbcReturnType.Float)
                    slots.Add(resource.Slot, -1);
            foreach (var instruction in program.Instructions)
            {
                var ops = instruction.Operands;
                foreach (var op in ops)
                {
                    if (op.Type != DxbcOperandType.Resource) continue;
                    if (op.Indices is not [{ IsRelative: false }]) return ImmutableDictionary<int, int>.Empty;
                    int slot = (int)op.Indices[0].Immediate;
                    if (!slots.TryGetValue(slot, out int previous)) continue;
                    if (instruction.Opcode is not (DxbcOpcode.Sample or DxbcOpcode.SampleL or DxbcOpcode.SampleB or DxbcOpcode.SampleD)
                        || ops.Length < 4 || ops[2] != op || ops[3].Type != DxbcOperandType.Sampler
                        || ops[3].Indices is not [{ IsRelative: false }])
                    {
                        slots.Remove(slot);
                        continue;
                    }
                    int sampler = (int)ops[3].Indices[0].Immediate;
                    if (previous != -1 && previous != sampler)
                        slots.Remove(slot);
                    else
                        slots[slot] = sampler;
                }
            }
            foreach (var pair in slots)
                if (!program.Samplers.Any(s => s.Slot == pair.Value && !s.IsComparison))
                    slots.Remove(pair.Key);
            return slots.Count == 0 ? ImmutableDictionary<int, int>.Empty : slots.ToImmutableDictionary();
        });
    }

    internal static TranslatedGraphicsProgram TranslateGraphics(DxbcGraphicsTranslationRequest request) =>
        TranslateGraphics(request, ShaderArtifactShareHub.Default);

    internal static TranslatedGraphicsProgram TranslateGraphics(
        DxbcGraphicsTranslationRequest request,
        IShaderArtifactShareHub? hub) =>
        TranslateGraphics(request, hub, out _, out _, out _);

    internal static TranslatedGraphicsProgram TranslateGraphics(
        DxbcGraphicsTranslationRequest request,
        IShaderArtifactShareHub? hub,
        out bool wasMemoryHit,
        out bool wasDiskHit,
        out bool wasCoalesced)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.VertexBytecode);
        ArgumentNullException.ThrowIfNull(request.Profile);

        var resolvedHub = hub ?? ShaderArtifactShareHub.Default;
        var vsDigest = ShaderContentDigest.Compute(request.VertexBytecode);
        var psDigest = request.FragmentBytecode != null ? ShaderContentDigest.Compute(request.FragmentBytecode) : ShaderContentDigest.Zero;
        var gsDigest = request.GeometryBytecode != null ? ShaderContentDigest.Compute(request.GeometryBytecode) : ShaderContentDigest.Zero;
        var hsDigest = request.HullBytecode != null ? ShaderContentDigest.Compute(request.HullBytecode) : ShaderContentDigest.Zero;
        var dsDigest = request.DomainBytecode != null ? ShaderContentDigest.Compute(request.DomainBytecode) : ShaderContentDigest.Zero;

        ShaderContentDigest sharedTexturesDigest = ShaderContentDigest.Zero;
        if (request.FragmentBytecode != null && request.SharedFragmentTextures != null)
        {
            var psProgram = DxbcProgramCache.GetOrParse(resolvedHub, request.FragmentBytecode, psDigest);
            sharedTexturesDigest = request.SharedFragmentTextures.ComputeDigest(psProgram.Resources, psProgram.Instructions);
        }

        var profileDigest = DxbcProgramCache.ComputeProfileDigest(request.Profile);
        var key = new GlslGraphicsTranslationCacheKey(
            VertexDigest: vsDigest,
            HullDigest: hsDigest,
            DomainDigest: dsDigest,
            GeometryDigest: gsDigest,
            FragmentDigest: psDigest,
            ProfileDigest: profileDigest,
            ForceLayerArrayOutput: request.ForceLayerArrayOutput,
            HasAppendBuffer: request.HasAppendBuffer,
            SharedFragmentTexturesDigest: sharedTexturesDigest,
            TranslatorVersion: DxbcToGlslTranslatorVersion,
            CodeFingerprint: resolvedHub.CodeFingerprint);

        var stampDigest = ShaderCacheInvalidationStamp.Create(
            translatorVersion: DxbcToGlslTranslatorVersion,
            backendKind: ShaderCacheBackendKind.OpenGl,
            configurationFingerprint: ShaderContentDigest.Zero,
            capabilityFingerprint: profileDigest,
            hardwareFingerprint: ShaderContentDigest.Zero,
            externalToolFingerprint: null,
            codeFingerprintOverride: resolvedHub.CodeFingerprint).ComputeDigest();

        return resolvedHub.GetOrLoadOrComputeArtifact(
            slotName: GraphicsTranslationSlotName,
            key: key,
            diskKind: ShaderDiskArtifactKind.GlslGraphicsTranslation,
            diskKeyDigest: key.ComputeDigest(),
            invalidationStampDigest: stampDigest,
            deserialize: static data =>
            {
                bool ok = GlslTranslationSerializer.TryDeserializeGraphics(data, out var value);
                return (ok, ok ? value! : default!);
            },
            serialize: static value => GlslTranslationSerializer.SerializeGraphics(value),
            compute: () => ImmutableGlslGraphicsTranslation.FromTranslated(
                TranslateGraphicsCore(request, resolvedHub, vsDigest, psDigest, gsDigest, hsDigest, dsDigest)),
            sizeEstimator: static value => value.EstimateByteSize(),
            stage: ShaderPipelineStage.DxbcToGlsl,
            wasMemoryHit: out wasMemoryHit,
            wasDiskHit: out wasDiskHit,
            wasCoalesced: out wasCoalesced)
            .ToTranslatedGraphicsProgram();
    }

    private static TranslatedGraphicsProgram TranslateGraphicsCore(
        DxbcGraphicsTranslationRequest request,
        IShaderArtifactShareHub hub,
        ShaderContentDigest vsDigest,
        ShaderContentDigest psDigest,
        ShaderContentDigest gsDigest,
        ShaderContentDigest hsDigest,
        ShaderContentDigest dsDigest)
    {
        var profile = request.Profile;
        var vsProgram = DxbcProgramCache.GetOrParse(hub, request.VertexBytecode, vsDigest);
        if (vsProgram.Stage != DxbcShaderStage.Vertex)
        {
            throw new InvalidDataException($"Expected vertex DXBC stage, got {vsProgram.Stage}.");
        }

        DxbcProgram? hsProgram = request.HullBytecode != null ? DxbcProgramCache.GetOrParse(hub, request.HullBytecode, hsDigest) : null;
        DxbcProgram? dsProgram = request.DomainBytecode != null ? DxbcProgramCache.GetOrParse(hub, request.DomainBytecode, dsDigest) : null;
        DxbcProgram? gsProgram = request.GeometryBytecode != null ? DxbcProgramCache.GetOrParse(hub, request.GeometryBytecode, gsDigest) : null;
        DxbcProgram? psProgram = request.FragmentBytecode != null ? DxbcProgramCache.GetOrParse(hub, request.FragmentBytecode, psDigest) : null;

        if ((hsProgram == null) != (dsProgram == null))
        {
            throw new InvalidDataException("Hull and domain shaders must both be provided for tessellation.");
        }

        bool vsWritesLayer = HasSystemValue(vsProgram.Outputs, DxbcSystemValue.RenderTargetArrayIndex, "SV_RenderTargetArrayIndex");
        bool synthesizeLayerGs = (vsWritesLayer || request.ForceLayerArrayOutput)
            && gsProgram == null
            && hsProgram == null
            && !profile.SupportsVertexLayerOutput;

        var uboBindings = new List<GlslUniformBufferBinding>();
        var samplerBindings = new List<GlslCombinedSamplerBinding>();
        var storageBindings = new List<GlslStorageBufferBinding>();
        var allocator = new BindingAllocator();

        // Determine inter-stage output interface for each stage
        var vsOutInterface = StageInterfaceMap.BuildFromOutputs(vsProgram.Outputs, "vs_io");
        StageInterfaceMap? tcsOutInterface = hsProgram != null ? StageInterfaceMap.BuildFromOutputs(hsProgram.Outputs, "tcs_io") : null;
        StageInterfaceMap? tcsPatchInterface = hsProgram != null ? StageInterfaceMap.BuildFromOutputs(hsProgram.PatchConstants, "patch_io") : null;
        StageInterfaceMap? tesOutInterface = dsProgram != null ? StageInterfaceMap.BuildFromOutputs(dsProgram.Outputs, "tes_io") : null;
        StageInterfaceMap? gsOutInterface = gsProgram != null ? StageInterfaceMap.BuildFromOutputs(gsProgram.Outputs, "gs_io") : null;

        bool vsAppliesClipTransform = hsProgram == null && gsProgram == null && !synthesizeLayerGs;
        var vsEmitter = new StageEmitter(
            vsProgram,
            profile,
            allocator,
            uboBindings,
            samplerBindings,
            storageBindings,
            imageBindings: null,
            uavFormats: null,
            producerInterface: null,
            producerPatchInterface: null,
            outputInterface: vsOutInterface,
            outputPatchInterface: null,
            applyClipTransform: vsAppliesClipTransform,
            emitLayerToVarying: synthesizeLayerGs,
            hasAppendBuffer: false);
        string vsGlsl = vsEmitter.Emit(out var vertexInputs, out _, out _);

        TranslatedGlslStage? tcsStage = null;
        TranslatedGlslStage? tesStage = null;
        if (hsProgram != null && dsProgram != null)
        {
            var tcsEmitter = new StageEmitter(
                hsProgram,
                profile,
                allocator,
                uboBindings,
                samplerBindings,
                storageBindings,
                imageBindings: null,
                uavFormats: null,
                producerInterface: vsOutInterface,
                producerPatchInterface: null,
                outputInterface: tcsOutInterface!,
                outputPatchInterface: tcsPatchInterface,
                applyClipTransform: false,
                emitLayerToVarying: false,
                hasAppendBuffer: false);
            tcsStage = new TranslatedGlslStage(DxbcShaderStage.Hull, tcsEmitter.Emit(out _, out _, out _));

            var tesEmitter = new StageEmitter(
                dsProgram,
                profile,
                allocator,
                uboBindings,
                samplerBindings,
                storageBindings,
                imageBindings: null,
                uavFormats: null,
                producerInterface: tcsOutInterface!,
                producerPatchInterface: tcsPatchInterface,
                outputInterface: tesOutInterface!,
                outputPatchInterface: null,
                applyClipTransform: gsProgram == null,
                emitLayerToVarying: false,
                hasAppendBuffer: false,
                hullProgram: hsProgram);
            tesStage = new TranslatedGlslStage(DxbcShaderStage.Domain, tesEmitter.Emit(out _, out _, out _));
        }

        TranslatedGlslStage? gsStage = null;
        StageInterfaceMap psProducerInterface;
        if (gsProgram != null)
        {
            var gsInputInterface = tesOutInterface ?? vsOutInterface;
            var gsEmitter = new StageEmitter(
                gsProgram,
                profile,
                allocator,
                uboBindings,
                samplerBindings,
                storageBindings,
                imageBindings: null,
                uavFormats: null,
                producerInterface: gsInputInterface,
                producerPatchInterface: null,
                outputInterface: gsOutInterface!,
                outputPatchInterface: null,
                applyClipTransform: true,
                emitLayerToVarying: false,
                hasAppendBuffer: false);
            gsStage = new TranslatedGlslStage(DxbcShaderStage.Geometry, gsEmitter.Emit(out _, out _, out _));
            psProducerInterface = gsOutInterface!;
        }
        else if (synthesizeLayerGs)
        {
            var synthGsOutInterface = StageInterfaceMap.BuildFromOutputs(vsProgram.Outputs, "sgs_io");
            string synthGs = EmitSynthesizedLayerGeometryShader(profile, vsOutInterface, synthGsOutInterface, vsEmitter.SynthesizedLayerLocation);
            gsStage = new TranslatedGlslStage(DxbcShaderStage.Geometry, synthGs);
            psProducerInterface = synthGsOutInterface;
        }
        else
        {
            psProducerInterface = tesOutInterface ?? vsOutInterface;
        }

        TranslatedGlslStage? psStage = null;
        IReadOnlyList<GlslFragmentOutputBinding> fragmentOutputs = [];
        bool writesDepth = false;
        if (psProgram != null)
        {
            if (psProgram.Stage != DxbcShaderStage.Pixel)
            {
                throw new InvalidDataException($"Expected pixel DXBC stage, got {psProgram.Stage}.");
            }

            var psEmitter = new StageEmitter(
                psProgram,
                profile,
                allocator,
                uboBindings,
                samplerBindings,
                storageBindings,
                imageBindings: null,
                uavFormats: null,
                producerInterface: psProducerInterface,
                producerPatchInterface: null,
                outputInterface: null,
                outputPatchInterface: null,
                applyClipTransform: false,
                emitLayerToVarying: false,
                hasAppendBuffer: request.HasAppendBuffer,
                sharedTextures: request.SharedFragmentTextures);
            string psGlsl = psEmitter.Emit(out _, out fragmentOutputs, out writesDepth);
            psStage = new TranslatedGlslStage(DxbcShaderStage.Pixel, psGlsl);
            if (psEmitter.Diagnostics.Count > 0)
            {
                return new TranslatedGraphicsProgram(
                    profile,
                    new TranslatedGlslStage(DxbcShaderStage.Vertex, vsGlsl),
                    psStage,
                    gsStage,
                    tcsStage,
                    tesStage,
                    synthesizeLayerGs,
                    vertexInputs,
                    uboBindings,
                    samplerBindings,
                    storageBindings,
                    fragmentOutputs,
                    writesDepth,
                    hsProgram != null ? (int)Math.Max(1u, hsProgram.InputControlPoints) : 0)
                {
                    InterfaceDiagnostics = psEmitter.Diagnostics.ToArray()
                };
            }
        }

        return new TranslatedGraphicsProgram(
            profile,
            new TranslatedGlslStage(DxbcShaderStage.Vertex, vsGlsl),
            psStage,
            gsStage,
            tcsStage,
            tesStage,
            synthesizeLayerGs,
            vertexInputs,
            uboBindings,
            samplerBindings,
            storageBindings,
            fragmentOutputs,
            writesDepth,
            hsProgram != null ? (int)Math.Max(1u, hsProgram.InputControlPoints) : 0);
    }

    internal static TranslatedComputeProgram TranslateCompute(DxbcComputeTranslationRequest request) =>
        TranslateCompute(request, ShaderArtifactShareHub.Default);

    internal static TranslatedComputeProgram TranslateCompute(
        DxbcComputeTranslationRequest request,
        IShaderArtifactShareHub? hub) =>
        TranslateCompute(request, hub, out _, out _, out _);

    internal static TranslatedComputeProgram TranslateCompute(
        DxbcComputeTranslationRequest request,
        IShaderArtifactShareHub? hub,
        out bool wasMemoryHit,
        out bool wasDiskHit,
        out bool wasCoalesced)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.ComputeBytecode);
        ArgumentNullException.ThrowIfNull(request.Profile);

        if (!request.Profile.SupportsComputeShaders)
        {
            throw new NotSupportedException(
                $"Target GLSL profile {request.Profile.GlslVersion} does not support compute shaders; use DxbcComputeInterpreter instead.");
        }

        var resolvedHub = hub ?? ShaderArtifactShareHub.Default;
        var csDigest = ShaderContentDigest.Compute(request.ComputeBytecode);
        var profileDigest = DxbcProgramCache.ComputeProfileDigest(request.Profile);
        var key = new GlslComputeTranslationCacheKey(
            ComputeSourceDigest: csDigest,
            ProfileDigest: profileDigest,
            UavTextureFormatsDigest: DxbcProgramCache.ComputeUavTextureFormatsDigest(request.UavTextureFormats),
            TranslatorVersion: DxbcToGlslTranslatorVersion,
            CodeFingerprint: resolvedHub.CodeFingerprint);

        var stampDigest = ShaderCacheInvalidationStamp.Create(
            translatorVersion: DxbcToGlslTranslatorVersion,
            backendKind: ShaderCacheBackendKind.OpenGl,
            configurationFingerprint: ShaderContentDigest.Zero,
            capabilityFingerprint: profileDigest,
            hardwareFingerprint: ShaderContentDigest.Zero,
            externalToolFingerprint: null,
            codeFingerprintOverride: resolvedHub.CodeFingerprint).ComputeDigest();

        return resolvedHub.GetOrLoadOrComputeArtifact(
            slotName: ComputeTranslationSlotName,
            key: key,
            diskKind: ShaderDiskArtifactKind.GlslComputeTranslation,
            diskKeyDigest: key.ComputeDigest(),
            invalidationStampDigest: stampDigest,
            deserialize: static data =>
            {
                bool ok = GlslTranslationSerializer.TryDeserializeCompute(data, out var value);
                return (ok, ok ? value! : default!);
            },
            serialize: static value => GlslTranslationSerializer.SerializeCompute(value),
            compute: () => ImmutableGlslComputeTranslation.FromTranslated(
                TranslateComputeCore(request, resolvedHub, csDigest)),
            sizeEstimator: static value => value.EstimateByteSize(),
            stage: ShaderPipelineStage.DxbcToGlsl,
            wasMemoryHit: out wasMemoryHit,
            wasDiskHit: out wasDiskHit,
            wasCoalesced: out wasCoalesced)
            .ToTranslatedComputeProgram();
    }

    private static TranslatedComputeProgram TranslateComputeCore(
        DxbcComputeTranslationRequest request,
        IShaderArtifactShareHub hub,
        ShaderContentDigest csDigest)
    {
        var csProgram = DxbcProgramCache.GetOrParse(hub, request.ComputeBytecode, csDigest);
        if (csProgram.Stage != DxbcShaderStage.Compute)
        {
            throw new InvalidDataException($"Expected compute DXBC stage, got {csProgram.Stage}.");
        }

        var uboBindings = new List<GlslUniformBufferBinding>();
        var samplerBindings = new List<GlslCombinedSamplerBinding>();
        var storageBindings = new List<GlslStorageBufferBinding>();
        var imageBindings = new List<GlslImageBinding>();
        var allocator = new BindingAllocator();

        var csEmitter = new StageEmitter(
            csProgram,
            request.Profile,
            allocator,
            uboBindings,
            samplerBindings,
            storageBindings,
            imageBindings,
            request.UavTextureFormats,
            producerInterface: null,
            producerPatchInterface: null,
            outputInterface: null,
            outputPatchInterface: null,
            applyClipTransform: false,
            emitLayerToVarying: false,
            hasAppendBuffer: false);
        string csGlsl = csEmitter.Emit(out _, out _, out _);

        return new TranslatedComputeProgram(
            request.Profile,
            new TranslatedGlslStage(DxbcShaderStage.Compute, csGlsl),
            csProgram.ThreadsX,
            csProgram.ThreadsY,
            csProgram.ThreadsZ,
            uboBindings,
            samplerBindings,
            storageBindings,
            imageBindings);
    }

    private static string EmitSynthesizedLayerGeometryShader(
        GlslTargetProfile profile,
        StageInterfaceMap inputInterface,
        StageInterfaceMap outputInterface,
        int layerLocation)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"#version {profile.GlslVersion} core");
        sb.AppendLine("layout(triangles) in;");
        sb.AppendLine("layout(triangle_strip, max_vertices = 3) out;");
        sb.AppendLine($"layout(location = {layerLocation}) flat in int dxbc_layer_out[];");

        foreach (var slot in inputInterface.VaryingSlots)
        {
            string flat = slot.Flat ? "flat " : "";
            sb.AppendLine($"layout(location = {slot.Location}) {flat}in vec4 {slot.GlslName}[];");
        }
        foreach (var slot in outputInterface.VaryingSlots)
        {
            string flat = slot.Flat ? "flat " : "";
            sb.AppendLine($"layout(location = {slot.Location}) {flat}out vec4 {slot.GlslName};");
        }

        sb.AppendLine("void main() {");
        sb.AppendLine("    int layer = dxbc_layer_out[0];");
        sb.AppendLine("    for (int i = 0; i < 3; ++i) {");
        sb.AppendLine("        gl_Layer = layer;");
        sb.AppendLine("        vec4 pos = gl_in[i].gl_Position;");
        if (profile.FlipClipY)
        {
            sb.AppendLine("        pos.y = -pos.y;");
        }
        if (!profile.UseClipControlZeroToOne)
        {
            sb.AppendLine("        pos.z = pos.z * 2.0 - pos.w;");
        }
        sb.AppendLine("        gl_Position = pos;");
        foreach (var slot in outputInterface.VaryingSlots)
        {
            var src = inputInterface.ByRegister[slot.Register];
            sb.AppendLine($"        {slot.GlslName} = {src.GlslName}[i];");
        }
        sb.AppendLine("        EmitVertex();");
        sb.AppendLine("    }");
        sb.AppendLine("    EndPrimitive();");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static bool HasSystemValue(IReadOnlyList<DxbcSignatureElement> elements, DxbcSystemValue sv, string semantic)
    {
        foreach (var e in elements)
        {
            if (e.SystemValue == sv || e.SemanticName.Equals(semantic, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private sealed class BindingAllocator
    {
        public int NextUboBinding;
        public int NextTextureUnit;
        public int NextStorageBinding;
        public int NextImageUnit;
    }

    private sealed record VaryingSlot(uint Register, int Location, string GlslName, DxbcComponentType ComponentType, bool Flat);

    private sealed class StageInterfaceMap
    {
        public List<VaryingSlot> VaryingSlots { get; } = [];
        public Dictionary<uint, VaryingSlot> ByRegister { get; } = [];
        public Dictionary<(string Semantic, uint Index), List<(DxbcSignatureElement Element, VaryingSlot Slot)>> BySemantic { get; } = [];
        public uint? PositionRegister { get; private set; }
        public uint? LayerRegister { get; private set; }
        public uint? ClipDistance0Register { get; private set; }
        public uint? ClipDistance1Register { get; private set; }
        public int NextFreeLocation { get; private set; }

        public static StageInterfaceMap BuildFromOutputs(IReadOnlyList<DxbcSignatureElement> outputs, string prefix)
        {
            var map = new StageInterfaceMap();
            int loc = 0;

            foreach (var elem in outputs)
            {
                if (IsPosition(elem))
                {
                    map.PositionRegister = elem.Register;
                    continue;
                }
                if (IsLayer(elem))
                {
                    map.LayerRegister = elem.Register;
                    continue;
                }
                if (elem.SystemValue == DxbcSystemValue.ClipDistance ||
                    elem.SemanticName.Equals("SV_ClipDistance", StringComparison.OrdinalIgnoreCase))
                {
                    if (elem.SemanticIndex == 0) map.ClipDistance0Register = elem.Register;
                    else if (elem.SemanticIndex == 1) map.ClipDistance1Register = elem.Register;
                    continue;
                }
                if (elem.SystemValue is DxbcSystemValue.FinalTriEdgeTessFactor or DxbcSystemValue.FinalTriInsideTessFactor
                    or DxbcSystemValue.FinalQuadEdgeTessFactor or DxbcSystemValue.FinalQuadInsideTessFactor
                    or DxbcSystemValue.FinalLineDetailTessFactor or DxbcSystemValue.FinalLineDensityTessFactor
                    or DxbcSystemValue.ViewportArrayIndex)
                {
                    continue;
                }

                if (!map.ByRegister.TryGetValue(elem.Register, out var slot))
                {
                    bool flat = elem.ComponentType is DxbcComponentType.SInt32 or DxbcComponentType.UInt32;
                    slot = new VaryingSlot(elem.Register, loc++, $"{prefix}_{elem.Register}", elem.ComponentType, flat);
                    map.ByRegister.Add(elem.Register, slot);
                    map.VaryingSlots.Add(slot);
                }

                var key = (elem.SemanticName.ToUpperInvariant(), elem.SemanticIndex);
                if (!map.BySemantic.TryGetValue(key, out var list))
                {
                    list = [];
                    map.BySemantic.Add(key, list);
                }
                list.Add((elem, slot));
            }

            map.NextFreeLocation = loc;
            return map;
        }

        public static bool IsPosition(DxbcSignatureElement e) =>
            e.SystemValue == DxbcSystemValue.Position || e.SemanticName.Equals("SV_Position", StringComparison.OrdinalIgnoreCase);

        public static bool IsLayer(DxbcSignatureElement e) =>
            e.SystemValue == DxbcSystemValue.RenderTargetArrayIndex || e.SemanticName.Equals("SV_RenderTargetArrayIndex", StringComparison.OrdinalIgnoreCase);

        public static bool IsViewportIndex(DxbcSignatureElement e) =>
            e.SystemValue == DxbcSystemValue.ViewportArrayIndex || e.SemanticName.Equals("SV_ViewportArrayIndex", StringComparison.OrdinalIgnoreCase);

        public static char FirstMaskComponent(byte mask)
        {
            if ((mask & 1) != 0) return 'x';
            if ((mask & 2) != 0) return 'y';
            if ((mask & 4) != 0) return 'z';
            if ((mask & 8) != 0) return 'w';
            return 'x';
        }
    }

    private sealed class StageEmitter
    {
        private readonly DxbcProgram _program;
        private readonly GlslTargetProfile _profile;
        private readonly BindingAllocator _allocator;
        private readonly List<GlslUniformBufferBinding> _uboBindings;
        private readonly List<GlslCombinedSamplerBinding> _samplerBindings;
        private readonly List<GlslStorageBufferBinding> _storageBindings;
        private readonly List<GlslImageBinding>? _imageBindings;
        private readonly IReadOnlyDictionary<int, DxbcImageFormat>? _uavFormats;
        private readonly StageInterfaceMap? _producerInterface;
        private readonly StageInterfaceMap? _producerPatchInterface;
        private readonly StageInterfaceMap? _outputInterface;
        private readonly StageInterfaceMap? _outputPatchInterface;
        private readonly bool _applyClipTransform;
        private readonly bool _emitLayerToVarying;
        private readonly bool _hasAppendBuffer;
        private readonly SharedTextureSlots? _sharedTextures;
        private readonly DxbcProgram? _hullProgram;
        private readonly string _prefix;

        private readonly Dictionary<int, DxbcResourceDecl> _resourcesBySlot = [];
        private readonly Dictionary<int, DxbcSamplerDecl> _samplersBySlot = [];
        private readonly Dictionary<int, DxbcUavDecl> _uavsBySlot = [];
        private readonly Dictionary<int, DxbcTgsmDecl> _tgsmsBySlot = [];
        private readonly Dictionary<int, GlslUniformBufferBinding> _stageUbos = [];
        private readonly Dictionary<(int TexSlot, int SampSlot, bool Shadow), GlslCombinedSamplerBinding> _stageSamplers = [];
        private readonly Dictionary<(int Slot, bool IsUav), GlslStorageBufferBinding> _stageStorageBuffers = [];
        private readonly Dictionary<int, GlslImageBinding> _stageImages = [];
        private readonly Dictionary<uint, DxbcInputDecl> _inputDeclsByReg = [];
        private readonly Dictionary<uint, DxbcOutputDecl> _outputDeclsByReg = [];
        private readonly HashSet<int> _readUavs = [];
        private readonly HashSet<int> _atomicUavs = [];
        private readonly HashSet<int> _appendUavs = [];
        private readonly List<string> _diagnostics = [];
        private bool _usesBindlessTextures;
        private bool _usesTextureSamples;
        private bool _usesCubeArrayShadowExplicitLod;

        private readonly HashSet<uint> _outputRegs = [];
        private readonly HashSet<uint> _patchOutputRegs = [];
        private uint? _positionOutReg;
        private uint? _layerOutReg;
        private char _layerOutComp = 'x';
        private uint? _viewportOutReg;
        private char _viewportOutComp = 'x';
        private readonly List<(uint Register, uint SemanticIndex, byte Mask)> _clipDistOutputs = [];
        private readonly List<(uint Register, uint SemanticIndex, byte Mask)> _cullDistOutputs = [];
        private bool _writesDepth;
        private bool _inHullPatchPhase;
        private bool _usePatchOutputArray;
        private uint _patchOutputArrayLength;
        private readonly Dictionary<uint, int> _psTargetRegs = [];
        private int _indent = 1;

        public IReadOnlyList<string> Diagnostics => _diagnostics;
        public int SynthesizedLayerLocation { get; private set; } = -1;

        public StageEmitter(
            DxbcProgram program,
            GlslTargetProfile profile,
            BindingAllocator allocator,
            List<GlslUniformBufferBinding> uboBindings,
            List<GlslCombinedSamplerBinding> samplerBindings,
            List<GlslStorageBufferBinding> storageBindings,
            List<GlslImageBinding>? imageBindings,
            IReadOnlyDictionary<int, DxbcImageFormat>? uavFormats,
            StageInterfaceMap? producerInterface,
            StageInterfaceMap? producerPatchInterface,
            StageInterfaceMap? outputInterface,
            StageInterfaceMap? outputPatchInterface,
            bool applyClipTransform,
            bool emitLayerToVarying,
            bool hasAppendBuffer,
            SharedTextureSlots? sharedTextures = null,
            DxbcProgram? hullProgram = null)
        {
            _program = program;
            _sharedTextures = sharedTextures;
            _hullProgram = hullProgram;
            _profile = profile;
            _allocator = allocator;
            _uboBindings = uboBindings;
            _samplerBindings = samplerBindings;
            _storageBindings = storageBindings;
            _imageBindings = imageBindings;
            _uavFormats = uavFormats;
            _producerInterface = producerInterface;
            _producerPatchInterface = producerPatchInterface;
            _outputInterface = outputInterface;
            _outputPatchInterface = outputPatchInterface;
            _applyClipTransform = applyClipTransform;
            _emitLayerToVarying = emitLayerToVarying;
            _hasAppendBuffer = hasAppendBuffer;
            _prefix = program.Stage switch
            {
                DxbcShaderStage.Vertex => "vs",
                DxbcShaderStage.Pixel => "ps",
                DxbcShaderStage.Geometry => "gs",
                DxbcShaderStage.Hull => "hs",
                DxbcShaderStage.Domain => "ds",
                DxbcShaderStage.Compute => "cs",
                _ => "st"
            };

            foreach (var r in program.Resources) _resourcesBySlot[r.Slot] = r;
            foreach (var s in program.Samplers) _samplersBySlot[s.Slot] = s;
            foreach (var u in program.UnorderedAccessViews) _uavsBySlot[u.Slot] = u;
            foreach (var g in program.ThreadGroupSharedMemories) _tgsmsBySlot[g.Slot] = g;
            foreach (var d in program.InputDeclarations) _inputDeclsByReg[d.Register] = d;
            foreach (var d in program.OutputDeclarations) _outputDeclsByReg[d.Register] = d;
        }

        public string Emit(
            out IReadOnlyList<GlslVertexInputBinding> vertexInputs,
            out IReadOnlyList<GlslFragmentOutputBinding> fragmentOutputs,
            out bool writesDepth)
        {
            bool usesImmediateConstants = PrescanResources();

            var sb = new StringBuilder(4096);
            int emittedVersion = _profile.GlslVersion;
            bool emitTextureSamplesExt = false;
            if (_usesTextureSamples && emittedVersion < 450)
            {
                if (_profile.UseClipControlZeroToOne)
                {
                    emittedVersion = 450;
                }
                else if (emittedVersion >= 430)
                {
                    emitTextureSamplesExt = true;
                }
            }
            sb.AppendLine($"#version {emittedVersion} core");
            if (emitTextureSamplesExt)
            {
                sb.AppendLine("#extension GL_ARB_shader_texture_image_samples : require");
            }
            if (_usesBindlessTextures)
                sb.AppendLine("#extension GL_ARB_bindless_texture : require");
            if (_cullDistOutputs.Count > 0 && emittedVersion < 450)
                sb.AppendLine("#extension GL_ARB_cull_distance : enable");
            if (_usesCubeArrayShadowExplicitLod)
                sb.AppendLine("#extension GL_EXT_texture_shadow_lod : enable");

            bool usesVertexLayerExtension = _program.Stage == DxbcShaderStage.Vertex
                && ((_layerOutReg.HasValue && !_emitLayerToVarying) || _viewportOutReg.HasValue)
                && _profile.SupportsVertexLayerOutput;
            if (usesVertexLayerExtension)
            {
                sb.AppendLine("#extension GL_ARB_shader_viewport_layer_array : require");
            }

            EmitStageLayoutQualifiers(sb);
            EmitConstantBuffers(sb);
            EmitSamplers(sb);
            EmitStorageBuffers(sb);
            EmitImages(sb);
            EmitTgsm(sb);
            if (usesImmediateConstants) EmitImmediateConstantBuffer(sb);
            EmitGlsl410HalfHelpersIfNeeded(sb);

            var vInputs = new List<GlslVertexInputBinding>();
            var fOutputs = new List<GlslFragmentOutputBinding>();

            EmitInputsAndOutputs(sb, vInputs, fOutputs);
            EmitTempsAndLocalVars(sb);

            if (_program.Stage == DxbcShaderStage.Hull)
            {
                EmitHullShaderMain(sb);
            }
            else
            {
                EmitStandardStageMain(sb);
            }

            vertexInputs = vInputs;
            fragmentOutputs = fOutputs;
            writesDepth = _writesDepth;
            return sb.ToString();
        }

        private struct BufferUsage
        {
            public UInt128 Constants, Resources, Uavs;
            public bool Immediate;

            public void Track(DxbcOperand operand)
            {
                switch (operand.Type)
                {
                    case DxbcOperandType.ConstantBuffer: Constants |= Mask(operand); break;
                    case DxbcOperandType.Resource: Resources |= Mask(operand); break;
                    case DxbcOperandType.UnorderedAccessView: Uavs |= Mask(operand); break;
                    case DxbcOperandType.ImmediateConstantBuffer: Immediate = true; break;
                }
                foreach (var index in operand.Indices)
                    if (index.Relative != null) Track(index.Relative);
            }

            // D3D11 has up to 128 resource slots. A relative register can address the entire class.
            private static UInt128 Mask(DxbcOperand operand) =>
                operand.Indices.Length == 0 || operand.Indices[0].IsRelative || operand.Indices[0].Immediate >= 128
                    ? UInt128.MaxValue : UInt128.One << GetSlot(operand);

            public static bool Contains(UInt128 mask, int slot) =>
                (uint)slot >= 128 || (mask & (UInt128.One << slot)) != 0;
        }

        private bool PrescanResources()
        {
            // Analyze outputs from signature
            foreach (var o in _program.Outputs)
            {
                if (_program.Stage == DxbcShaderStage.Pixel)
                {
                    if (o.SystemValue == DxbcSystemValue.Depth || o.SystemValue == DxbcSystemValue.DepthGreaterEqual
                        || o.SystemValue == DxbcSystemValue.DepthLessEqual
                        || o.SemanticName.Equals("SV_Depth", StringComparison.OrdinalIgnoreCase))
                    {
                        _writesDepth = true;
                    }
                    else if (o.SystemValue == DxbcSystemValue.Target || o.SemanticName.Equals("SV_Target", StringComparison.OrdinalIgnoreCase))
                    {
                        _psTargetRegs[o.Register] = (int)o.SemanticIndex;
                        _outputRegs.Add(o.Register);
                    }
                }
                else
                {
                    if (StageInterfaceMap.IsPosition(o)) _positionOutReg = o.Register;
                    else if (StageInterfaceMap.IsLayer(o))
                    {
                        _layerOutReg = o.Register;
                        _layerOutComp = StageInterfaceMap.FirstMaskComponent(o.Mask);
                    }
                    else if (StageInterfaceMap.IsViewportIndex(o))
                    {
                        _viewportOutReg = o.Register;
                        _viewportOutComp = StageInterfaceMap.FirstMaskComponent(o.Mask);
                    }
                    else if (o.SystemValue == DxbcSystemValue.ClipDistance || o.SemanticName.Equals("SV_ClipDistance", StringComparison.OrdinalIgnoreCase))
                    {
                        _clipDistOutputs.Add((o.Register, o.SemanticIndex, o.Mask == 0 ? (byte)0xF : o.Mask));
                    }
                    else if (o.SystemValue == DxbcSystemValue.CullDistance || o.SemanticName.Equals("SV_CullDistance", StringComparison.OrdinalIgnoreCase))
                    {
                        _cullDistOutputs.Add((o.Register, o.SemanticIndex, o.Mask == 0 ? (byte)0xF : o.Mask));
                    }
                    _outputRegs.Add(o.Register);
                }
            }

            foreach (var pc in _program.PatchConstants)
            {
                _patchOutputRegs.Add(pc.Register);
            }

            if (_program.Stage == DxbcShaderStage.Hull && _patchOutputRegs.Count > 0)
            {
                bool inPatchPhase = false;
                uint maxPatchReg = 0;
                foreach (uint reg in _patchOutputRegs)
                {
                    if (reg > maxPatchReg) maxPatchReg = reg;
                }
                foreach (var inst in _program.Instructions)
                {
                    if (inst.Opcode is DxbcOpcode.HsDecls or DxbcOpcode.HsControlPointPhase)
                    {
                        inPatchPhase = false;
                        continue;
                    }
                    if (inst.Opcode is DxbcOpcode.HsForkPhase or DxbcOpcode.HsJoinPhase)
                    {
                        inPatchPhase = true;
                        continue;
                    }
                    if (!inPatchPhase) continue;
                    foreach (var op in inst.Operands)
                    {
                        if (op.Type is DxbcOperandType.Output or DxbcOperandType.InputPatchConstant
                            && op.Indices.Length > 0 && op.Indices[0].IsRelative)
                        {
                            _usePatchOutputArray = true;
                            _patchOutputArrayLength = maxPatchReg + 1u;
                            break;
                        }
                    }
                    if (_usePatchOutputArray) break;
                }
            }

            bool graphics = _program.Stage != DxbcShaderStage.Compute;
            BufferUsage usage = default;
            // Prescan instructions for texture/sampler pairs, UAV reads, append counters, depth writes
            foreach (var inst in _program.Instructions)
            {
                switch (inst.Opcode)
                {
                    case DxbcOpcode.Sample:
                    case DxbcOpcode.SampleL:
                    case DxbcOpcode.SampleB:
                    case DxbcOpcode.SampleD:
                    case DxbcOpcode.Gather4:
                    case DxbcOpcode.Gather4Po:
                    case DxbcOpcode.Lod:
                    {
                        int tIdx = inst.Opcode == DxbcOpcode.Gather4Po ? 3 : 2;
                        int sIdx = tIdx + 1;
                        int tSlot = GetSlot(inst.Operands[tIdx]);
                        int sSlot = GetSlot(inst.Operands[sIdx]);
                        EnsureCombinedSampler(tSlot, sSlot, isShadow: false);
                        break;
                    }
                    case DxbcOpcode.SampleC:
                    case DxbcOpcode.SampleCLz:
                    case DxbcOpcode.Gather4C:
                    case DxbcOpcode.Gather4PoC:
                    {
                        int tIdx = inst.Opcode == DxbcOpcode.Gather4PoC ? 3 : 2;
                        int sIdx = tIdx + 1;
                        int tSlot = GetSlot(inst.Operands[tIdx]);
                        int sSlot = GetSlot(inst.Operands[sIdx]);
                        var shadowBinding = EnsureCombinedSampler(tSlot, sSlot, isShadow: true);
                        if (shadowBinding.Dimension == DxbcResourceDimension.TextureCubeArray &&
                            (inst.Opcode == DxbcOpcode.SampleCLz || (inst.Opcode == DxbcOpcode.SampleC && _program.Stage != DxbcShaderStage.Pixel)))
                        {
                            _usesCubeArrayShadowExplicitLod = true;
                        }
                        break;
                    }
                    case DxbcOpcode.Ld:
                    case DxbcOpcode.LdMs:
                    case DxbcOpcode.ResInfo:
                    case DxbcOpcode.SampleInfo:
                    case DxbcOpcode.SamplePos:
                    {
                        int tIdx = inst.Opcode switch
                        {
                            DxbcOpcode.SamplePos => 1,
                            DxbcOpcode.ResInfo or DxbcOpcode.SampleInfo => inst.Operands.Length - 1,
                            _ => 2
                        };
                        if (tIdx >= 0 && tIdx < inst.Operands.Length && inst.Operands[tIdx].Type == DxbcOperandType.Resource)
                        {
                            int tSlot = GetSlot(inst.Operands[tIdx]);
                            if (inst.Opcode is DxbcOpcode.SampleInfo or DxbcOpcode.SamplePos)
                            {
                                if (!NeedsSampleCount(tSlot)) break;
                                if (_resourcesBySlot.TryGetValue(tSlot, out var msDecl) &&
                                    msDecl.Dimension is DxbcResourceDimension.Texture2DMultisample or DxbcResourceDimension.Texture2DMultisampleArray)
                                {
                                    _usesTextureSamples = true;
                                }
                            }
                            if (!_resourcesBySlot.TryGetValue(tSlot, out var rDecl) ||
                                rDecl.Dimension is not (DxbcResourceDimension.StructuredBuffer or DxbcResourceDimension.RawBuffer))
                            {
                                EnsureCombinedSampler(tSlot, -1, isShadow: false);
                            }
                        }
                        break;
                    }
                    case DxbcOpcode.LdUavTyped:
                    {
                        int uSlot = GetSlot(inst.Operands[2]);
                        _readUavs.Add(uSlot);
                        break;
                    }
                    case DxbcOpcode.AtomicIAdd:
                    case DxbcOpcode.AtomicAnd:
                    case DxbcOpcode.AtomicOr:
                    case DxbcOpcode.AtomicXor:
                    case DxbcOpcode.AtomicIMin:
                    case DxbcOpcode.AtomicIMax:
                    case DxbcOpcode.AtomicUMin:
                    case DxbcOpcode.AtomicUMax:
                    case DxbcOpcode.AtomicCmpStore:
                    {
                        if (inst.Operands.Length > 0 && inst.Operands[0].Type == DxbcOperandType.UnorderedAccessView)
                        {
                            int uSlot = GetSlot(inst.Operands[0]);
                            _readUavs.Add(uSlot);
                            _atomicUavs.Add(uSlot);
                        }
                        break;
                    }
                    case DxbcOpcode.ImmAtomicIAdd:
                    case DxbcOpcode.ImmAtomicAnd:
                    case DxbcOpcode.ImmAtomicOr:
                    case DxbcOpcode.ImmAtomicXor:
                    case DxbcOpcode.ImmAtomicExch:
                    case DxbcOpcode.ImmAtomicCmpExch:
                    case DxbcOpcode.ImmAtomicIMin:
                    case DxbcOpcode.ImmAtomicIMax:
                    case DxbcOpcode.ImmAtomicUMin:
                    case DxbcOpcode.ImmAtomicUMax:
                    {
                        if (inst.Operands.Length > 1 && inst.Operands[1].Type == DxbcOperandType.UnorderedAccessView)
                        {
                            int uSlot = GetSlot(inst.Operands[1]);
                            _readUavs.Add(uSlot);
                            _atomicUavs.Add(uSlot);
                        }
                        break;
                    }
                    case DxbcOpcode.ImmAtomicAlloc:
                    case DxbcOpcode.ImmAtomicConsume:
                    {
                        int uSlot = GetSlot(inst.Operands[1]);
                        _appendUavs.Add(uSlot);
                        break;
                    }
                }

                // Detect oDepth writes even if signature omitted it
                foreach (var op in inst.Operands)
                {
                    if (graphics) usage.Track(op);
                    if (op.Type is DxbcOperandType.OutputDepth or DxbcOperandType.OutputDepthGreaterEqual or DxbcOperandType.OutputDepthLessEqual)
                    {
                        _writesDepth = true;
                    }
                    if (op.Type == DxbcOperandType.Output && op.Indices.Length > 0)
                    {
                        _outputRegs.Add(op.Indices[0].Immediate);
                    }
                }
            }

            if (graphics && _profile.TextureLimits is { } limits)
            {
                int textureBuffers = 0;
                if (!_profile.SupportsShaderStorageBuffers)
                    foreach (var resource in _program.Resources)
                        if (resource.Dimension is DxbcResourceDimension.StructuredBuffer or DxbcResourceDimension.RawBuffer &&
                            BufferUsage.Contains(usage.Resources, resource.Slot))
                            textureBuffers++;
                AssignTextureUnits(limits, textureBuffers);
            }

            // Register UBOs
            foreach (var cb in _program.ConstantBuffers)
            {
                if (graphics && !BufferUsage.Contains(usage.Constants, cb.Slot)) continue;
                if (_stageUbos.ContainsKey(cb.Slot)) continue;
                var binding = new GlslUniformBufferBinding(
                    _program.Stage,
                    cb.Slot,
                    $"{_prefix}_cb{cb.Slot}",
                    _allocator.NextUboBinding++,
                    Math.Max(1, cb.Vec4Count));
                _stageUbos[cb.Slot] = binding;
                _uboBindings.Add(binding);
            }

            // Register structured/raw SRV buffers
            foreach (var res in _program.Resources)
            {
                if (res.Dimension is DxbcResourceDimension.StructuredBuffer or DxbcResourceDimension.RawBuffer)
                {
                    if (graphics && !BufferUsage.Contains(usage.Resources, res.Slot)) continue;
                    bool useTbo = !_profile.SupportsShaderStorageBuffers;
                    var binding = new GlslStorageBufferBinding(
                        _program.Stage,
                        res.Slot,
                        IsUnorderedAccess: false,
                        IsAppendBuffer: false,
                        UsesTextureBuffer: useTbo,
                        BindingPoint: useTbo ? -1 : _allocator.NextStorageBinding++,
                        TextureUnit: useTbo ? _allocator.NextTextureUnit++ : -1,
                        CounterBindingPoint: -1,
                        GlslName: useTbo ? $"{_prefix}_t{res.Slot}_tbo" : $"{_prefix}_sb_t{res.Slot}",
                        ElementStride: res.Stride == 0 ? 4u : res.Stride);
                    _stageStorageBuffers[(res.Slot, false)] = binding;
                    _storageBindings.Add(binding);
                }
            }

            // Register UAVs (images or structured/raw/typed-buffer storage buffers)
            bool hasExplicitAppend = _appendUavs.Count > 0;
            int firstBufferUavSlot = -1;
            if (!hasExplicitAppend)
            {
                foreach (var candidateUav in _program.UnorderedAccessViews)
                {
                    if (candidateUav.HasCounter)
                    {
                        hasExplicitAppend = true;
                    }
                    if (firstBufferUavSlot < 0 &&
                        candidateUav.Dimension is DxbcResourceDimension.StructuredBuffer or DxbcResourceDimension.RawBuffer or DxbcResourceDimension.Buffer &&
                        (!graphics || BufferUsage.Contains(usage.Uavs, candidateUav.Slot)))
                    {
                        firstBufferUavSlot = candidateUav.Slot;
                    }
                }
            }
            foreach (var uav in _program.UnorderedAccessViews)
            {
                if (graphics && !BufferUsage.Contains(usage.Uavs, uav.Slot)) continue;
                if (uav.Dimension is DxbcResourceDimension.StructuredBuffer or DxbcResourceDimension.RawBuffer or DxbcResourceDimension.Buffer)
                {
                    if (!_profile.SupportsShaderStorageBuffers)
                    {
                        throw new NotSupportedException(
                            $"Target GLSL profile {_profile.GlslVersion} does not support UAV storage buffers (SSBO).");
                    }

                    bool isAppend = _appendUavs.Contains(uav.Slot) || uav.HasCounter
                        || (_hasAppendBuffer && _program.Stage == DxbcShaderStage.Pixel && !hasExplicitAppend && uav.Slot == firstBufferUavSlot);
                    int ssboBinding = _allocator.NextStorageBinding++;
                    int counterBinding = isAppend ? _allocator.NextStorageBinding++ : -1;
                    uint elemStride = uav.Dimension == DxbcResourceDimension.Buffer
                        ? GetTypedBufferElementWords(_program, DxbcOperandType.UnorderedAccessView, uav.Slot, uav.ReturnType, uav.Stride) * 4u
                        : (uav.Stride == 0 ? 4u : uav.Stride);
                    var binding = new GlslStorageBufferBinding(
                        _program.Stage,
                        uav.Slot,
                        IsUnorderedAccess: true,
                        IsAppendBuffer: isAppend,
                        UsesTextureBuffer: false,
                        BindingPoint: ssboBinding,
                        TextureUnit: -1,
                        CounterBindingPoint: counterBinding,
                        GlslName: $"{_prefix}_uav_u{uav.Slot}",
                        ElementStride: elemStride);
                    _stageStorageBuffers[(uav.Slot, true)] = binding;
                    _storageBindings.Add(binding);
                }
                else
                {
                    if (!_profile.SupportsShaderStorageBuffers || _profile.GlslVersion < 420)
                    {
                        throw new NotSupportedException(
                            $"Target GLSL profile {_profile.GlslVersion} does not support UAV image load/store.");
                    }

                    DxbcImageFormat fmt = DxbcImageFormat.Rgba16Float;
                    bool hasExplicitFmt = _uavFormats != null && _uavFormats.TryGetValue(uav.Slot, out fmt);
                    if (!hasExplicitFmt)
                    {
                        fmt = DxbcImageFormat.Rgba16Float;
                    }
                    bool isRw = _readUavs.Contains(uav.Slot);
                    string fmtQual = ResolveImageFormatQualifier(uav.Slot, uav.ReturnType, fmt, hasExplicitFmt);
                    var binding = new GlslImageBinding(
                        uav.Slot,
                        _allocator.NextImageUnit++,
                        $"{_prefix}_u{uav.Slot}",
                        uav.Dimension,
                        uav.ReturnType,
                        fmt,
                        isRw)
                    {
                        ExplicitGlslFormat = fmtQual
                    };
                    _stageImages[uav.Slot] = binding;
                    _imageBindings?.Add(binding);
                }
            }
            return !graphics || usage.Immediate;
        }

        private bool NeedsSampleCount(int slot) =>
            _program.Stage == DxbcShaderStage.Compute || !_resourcesBySlot.TryGetValue(slot, out var resource) ||
            resource.Dimension is DxbcResourceDimension.Texture2DMultisample or DxbcResourceDimension.Texture2DMultisampleArray;

        private void AssignTextureUnits(GlslTextureLimits limits, int textureBuffers)
        {
            int firstUnit = _allocator.NextTextureUnit - _stageSamplers.Count;
            int capacity = Math.Min(limits.ForStage(_program.Stage), limits.Combined - firstUnit);
            int requested = _stageSamplers.Count + textureBuffers;
            int overflow = requested - capacity;
            if (overflow <= 0) return;
            if (!limits.Bindless)
                throw new NotSupportedException($"OpenGL {_program.Stage} shader requires {requested} texture units, " +
                    $"but only {capacity} are available and GL_ARB_bindless_texture is unavailable.");

            int first = _samplerBindings.Count - _stageSamplers.Count;
            int unit = firstUnit + _stageSamplers.Count - overflow;
            for (int i = _samplerBindings.Count - 1; i >= first; i--)
            {
                var binding = _samplerBindings[i];
                bool bindless = overflow > 0 && !binding.IsShadowComparison &&
                    binding.ReturnType is not (DxbcReturnType.SInt or DxbcReturnType.UInt) &&
                    binding.Dimension is DxbcResourceDimension.Texture2D or DxbcResourceDimension.Texture2DArray;
                int next = bindless ? -1 : --unit;
                if (bindless) overflow--;
                if (next == binding.TextureUnit) continue;
                binding = binding with { TextureUnit = next };
                _samplerBindings[i] = binding;
                _stageSamplers[(binding.TextureSlot, binding.SamplerSlot, binding.IsShadowComparison)] = binding;
            }
            if (overflow > 0)
                throw new NotSupportedException($"OpenGL {_program.Stage} shader still exceeds the {capacity} available texture units " +
                    $"by {overflow} after moving eligible 2D textures to bindless samplers.");
            _allocator.NextTextureUnit = firstUnit + capacity - textureBuffers;
            _usesBindlessTextures = true;
        }

        private GlslCombinedSamplerBinding EnsureCombinedSampler(int tSlot, int sSlot, bool isShadow)
        {
            bool array = false;
            if (_sharedTextures != null)
            {
                var (source, layer) = _sharedTextures.Resolve(tSlot);
                array = layer >= 0;
                if (source != tSlot && _resourcesBySlot.TryGetValue(source, out var first) &&
                    _resourcesBySlot.TryGetValue(tSlot, out var current) &&
                    first.Dimension == DxbcResourceDimension.Texture2D && current.Dimension == first.Dimension &&
                    current.ReturnType == first.ReturnType)
                    tSlot = source;
            }
            if (sSlot >= 0 && _samplersBySlot.TryGetValue(sSlot, out var sDecl) && sDecl.IsComparison)
            {
                isShadow = true;
            }

            var key = (tSlot, sSlot, isShadow);
            if (_stageSamplers.TryGetValue(key, out var existing))
            {
                return existing;
            }

            var res = _resourcesBySlot.TryGetValue(tSlot, out var r)
                ? r
                : new DxbcResourceDecl(tSlot, DxbcResourceDimension.Texture2D, DxbcReturnType.Float, 0, 0);

            string suffix = sSlot >= 0 ? $"s{sSlot}{(isShadow ? "_cmp" : "")}" : "fetch";
            string name = $"{_prefix}_t{tSlot}_{suffix}";
            var binding = new GlslCombinedSamplerBinding(
                _program.Stage,
                tSlot,
                sSlot,
                name,
                _allocator.NextTextureUnit++,
                array ? DxbcResourceDimension.Texture2DArray : res.Dimension,
                isShadow,
                res.Dimension is DxbcResourceDimension.Texture2DMultisample or DxbcResourceDimension.Texture2DMultisampleArray,
                res.ReturnType);
            _stageSamplers[key] = binding;
            _samplerBindings.Add(binding);
            return binding;
        }

        private void EmitStageLayoutQualifiers(StringBuilder sb)
        {
            switch (_program.Stage)
            {
                case DxbcShaderStage.Compute:
                    sb.AppendLine($"layout(local_size_x = {_program.ThreadsX}, local_size_y = {_program.ThreadsY}, local_size_z = {_program.ThreadsZ}) in;");
                    break;
                case DxbcShaderStage.Geometry:
                {
                    string inPrim = _program.GeometryInputPrimitive switch
                    {
                        DxbcPrimitiveTopologyType.Point => "points",
                        DxbcPrimitiveTopologyType.Line => "lines",
                        DxbcPrimitiveTopologyType.Triangle => "triangles",
                        DxbcPrimitiveTopologyType.LineAdj => "lines_adjacency",
                        DxbcPrimitiveTopologyType.TriangleAdj => "triangles_adjacency",
                        _ => "points"
                    };
                    string outTopo = _program.GeometryOutputTopology switch
                    {
                        DxbcOutputTopology.PointList => "points",
                        DxbcOutputTopology.LineStrip => "line_strip",
                        _ => "triangle_strip"
                    };
                    uint maxVerts = Math.Max(1u, _program.GeometryMaxOutputVertices);
                    sb.AppendLine($"layout({inPrim}) in;");
                    sb.AppendLine($"layout({outTopo}, max_vertices = {maxVerts}) out;");
                    break;
                }
                case DxbcShaderStage.Hull:
                    sb.AppendLine($"layout(vertices = {Math.Max(1u, _program.OutputControlPoints)}) out;");
                    break;
                case DxbcShaderStage.Domain:
                {
                    var tessDomain = _program.TessellatorDomain != DxbcTessellatorDomain.Undefined
                        ? _program.TessellatorDomain
                        : (_hullProgram?.TessellatorDomain ?? DxbcTessellatorDomain.Triangle);
                    string domain = tessDomain switch
                    {
                        DxbcTessellatorDomain.Quad => "quads",
                        DxbcTessellatorDomain.Isoline => "isolines",
                        _ => "triangles"
                    };
                    var tessPartitioning = _program.TessellatorPartitioning != DxbcTessellatorPartitioning.Undefined
                        ? _program.TessellatorPartitioning
                        : (_hullProgram?.TessellatorPartitioning ?? DxbcTessellatorPartitioning.Integer);
                    string spacing = tessPartitioning switch
                    {
                        DxbcTessellatorPartitioning.FractionalOdd => "fractional_odd_spacing",
                        DxbcTessellatorPartitioning.FractionalEven => "fractional_even_spacing",
                        _ => "equal_spacing"
                    };
                    var tessOutputPrimitive = _program.TessellatorOutputPrimitive != DxbcTessellatorOutputPrimitive.Undefined
                        ? _program.TessellatorOutputPrimitive
                        : (_hullProgram?.TessellatorOutputPrimitive ?? DxbcTessellatorOutputPrimitive.TriangleCw);
                    if (tessOutputPrimitive == DxbcTessellatorOutputPrimitive.Point)
                    {
                        sb.AppendLine($"layout({domain}, {spacing}, point_mode) in;");
                    }
                    else if (tessDomain == DxbcTessellatorDomain.Isoline || tessOutputPrimitive == DxbcTessellatorOutputPrimitive.Line)
                    {
                        sb.AppendLine($"layout({domain}, {spacing}) in;");
                    }
                    else
                    {
                        string winding = tessOutputPrimitive == DxbcTessellatorOutputPrimitive.TriangleCcw ? "cw" : "ccw";
                        sb.AppendLine($"layout({domain}, {spacing}, {winding}) in;");
                    }
                    break;
                }
            }
        }

        private void EmitConstantBuffers(StringBuilder sb)
        {
            foreach (var cb in _stageUbos.Values.OrderBy(b => b.DxbcSlot))
            {
                sb.AppendLine($"layout(std140) uniform {cb.GlslBlockName} {{ vec4 data[{cb.Vec4Count}]; }} {cb.GlslBlockName}_buf;");
            }
        }

        private void EmitSamplers(StringBuilder sb)
        {
            foreach (var s in _stageSamplers.Values.OrderBy(b => b.TextureUnit))
            {
                string typePrefix = s.ReturnType switch
                {
                    DxbcReturnType.SInt => "i",
                    DxbcReturnType.UInt => "u",
                    _ => ""
                };
                string samplerType = (s.Dimension, s.IsShadowComparison) switch
                {
                    (DxbcResourceDimension.Texture1D, true) => "sampler1DShadow",
                    (DxbcResourceDimension.Texture1D, false) => $"{typePrefix}sampler1D",
                    (DxbcResourceDimension.Texture2D, true) => "sampler2DShadow",
                    (DxbcResourceDimension.Texture2D, false) => $"{typePrefix}sampler2D",
                    (DxbcResourceDimension.Texture2DMultisample, _) => $"{typePrefix}sampler2DMS",
                    (DxbcResourceDimension.Texture3D, _) => $"{typePrefix}sampler3D",
                    (DxbcResourceDimension.TextureCube, true) => "samplerCubeShadow",
                    (DxbcResourceDimension.TextureCube, false) => $"{typePrefix}samplerCube",
                    (DxbcResourceDimension.Texture1DArray, true) => "sampler1DArrayShadow",
                    (DxbcResourceDimension.Texture1DArray, false) => $"{typePrefix}sampler1DArray",
                    (DxbcResourceDimension.Texture2DArray, true) => "sampler2DArrayShadow",
                    (DxbcResourceDimension.Texture2DArray, false) => $"{typePrefix}sampler2DArray",
                    (DxbcResourceDimension.Texture2DMultisampleArray, _) => $"{typePrefix}sampler2DMSArray",
                    (DxbcResourceDimension.TextureCubeArray, true) => "samplerCubeArrayShadow",
                    (DxbcResourceDimension.TextureCubeArray, false) => $"{typePrefix}samplerCubeArray",
                    (DxbcResourceDimension.Buffer, _) => $"{typePrefix}samplerBuffer",
                    _ => $"{typePrefix}sampler2D"
                };
                if (s.IsBindless) sb.Append("layout(bindless_sampler) ");
                sb.AppendLine($"uniform {samplerType} {s.GlslUniformName};");
            }
        }

        private void EmitStorageBuffers(StringBuilder sb)
        {
            foreach (var b in _stageStorageBuffers.Values.OrderBy(x => x.IsUnorderedAccess).ThenBy(x => x.DxbcSlot))
            {
                if (b.UsesTextureBuffer)
                {
                    sb.AppendLine($"uniform usamplerBuffer {b.GlslName};");
                }
                else
                {
                    string access = b.IsUnorderedAccess ? "" : "readonly ";
                    sb.AppendLine($"layout(std430, binding = {b.BindingPoint}) {access}buffer {b.GlslName}_blk {{ uint data[]; }} {b.GlslName};");
                    if (b.IsAppendBuffer && b.CounterBindingPoint >= 0)
                    {
                        sb.AppendLine($"layout(std430, binding = {b.CounterBindingPoint}) buffer {b.GlslName}_cnt_blk {{ uint count; }} {b.GlslName}_cnt;");
                    }
                }
            }
        }

        private string ResolveImageFormatQualifier(int uavSlot, DxbcReturnType returnType, DxbcImageFormat format, bool hasExplicitFmt)
        {
            bool isAtomic = _atomicUavs.Contains(uavSlot);
            return returnType switch
            {
                DxbcReturnType.SInt => isAtomic || (hasExplicitFmt && format == DxbcImageFormat.R32Float) ? "r32i" : "rgba32i",
                DxbcReturnType.UInt => isAtomic || (hasExplicitFmt && format == DxbcImageFormat.R32Float) ? "r32ui" : "rgba32ui",
                _ => isAtomic
                    ? "r32f"
                    : format switch
                    {
                        DxbcImageFormat.Rgba32Float => "rgba32f",
                        DxbcImageFormat.Rgba16Float => "rgba16f",
                        DxbcImageFormat.Rgba8Unorm => "rgba8",
                        DxbcImageFormat.Rg16Float => "rg16f",
                        DxbcImageFormat.R32Float => "r32f",
                        DxbcImageFormat.Rg8Unorm => "rg8",
                        DxbcImageFormat.R16Float => "r16f",
                        DxbcImageFormat.R16Unorm => "r16",
                        DxbcImageFormat.R8Unorm or DxbcImageFormat.A8Unorm => "r8",
                        _ => "rgba16f"
                    }
            };
        }

        private static uint GetTypedBufferElementWords(DxbcProgram program, DxbcOperandType targetType, int slot, DxbcReturnType returnType, uint declaredStride)
        {
            if (declaredStride >= 4u && (declaredStride & 3u) == 0u)
            {
                return Math.Clamp(declaredStride / 4u, 1u, 4u);
            }

            if (returnType is not (DxbcReturnType.UInt or DxbcReturnType.SInt))
            {
                return 4u;
            }

            var instructions = program.Instructions;
            for (int i = 0; i < instructions.Count; i++)
            {
                var inst = instructions[i];
                if (inst.Opcode == DxbcOpcode.StoreUavTyped && inst.Operands.Length > 0)
                {
                    var dst = inst.Operands[0];
                    if (dst.Type == targetType && dst.Indices.Length > 0 && (int)dst.Indices[0].Immediate == slot)
                    {
                        byte mask = dst.WriteMask == 0 ? (byte)0xF : dst.WriteMask;
                        if ((mask & 0xE) != 0)
                        {
                            return 4u;
                        }
                    }
                    continue;
                }

                if (inst.Opcode is DxbcOpcode.Ld or DxbcOpcode.LdUavTyped && inst.Operands.Length >= 3)
                {
                    var src = inst.Operands[2];
                    if (src.Type == targetType && src.Indices.Length > 0 && (int)src.Indices[0].Immediate == slot)
                    {
                        if (src.SelectionMode == DxbcOperandSelectionMode.Select1)
                        {
                            if (src.SwizzleX != 0)
                            {
                                return 4u;
                            }
                        }
                        else if (src.SelectionMode == DxbcOperandSelectionMode.Swizzle)
                        {
                            byte dstMask = inst.Operands[0].WriteMask == 0 ? (byte)0xF : inst.Operands[0].WriteMask;
                            if (((dstMask & 0x1) != 0 && src.SwizzleX != 0)
                                || ((dstMask & 0x2) != 0 && src.SwizzleY != 0)
                                || ((dstMask & 0x4) != 0 && src.SwizzleZ != 0)
                                || ((dstMask & 0x8) != 0 && src.SwizzleW != 0))
                            {
                                return 4u;
                            }
                        }
                        else
                        {
                            byte mask = src.WriteMask == 0 ? (byte)0xF : src.WriteMask;
                            if ((mask & 0xE) != 0)
                            {
                                return 4u;
                            }
                        }
                    }
                }
            }

            return 1u;
        }

        private void EmitImages(StringBuilder sb)
        {
            foreach (var img in _stageImages.Values.OrderBy(x => x.DxbcUavSlot))
            {
                string typePrefix = img.ReturnType switch
                {
                    DxbcReturnType.SInt => "i",
                    DxbcReturnType.UInt => "u",
                    _ => ""
                };
                string imgType = img.Dimension switch
                {
                    DxbcResourceDimension.Texture1D => $"{typePrefix}image1D",
                    DxbcResourceDimension.Texture1DArray => $"{typePrefix}image1DArray",
                    DxbcResourceDimension.Texture2DMultisample => $"{typePrefix}image2DMS",
                    DxbcResourceDimension.Texture2DArray => $"{typePrefix}image2DArray",
                    DxbcResourceDimension.Texture2DMultisampleArray => $"{typePrefix}image2DMSArray",
                    DxbcResourceDimension.Texture3D => $"{typePrefix}image3D",
                    DxbcResourceDimension.TextureCube => $"{typePrefix}imageCube",
                    DxbcResourceDimension.TextureCubeArray => $"{typePrefix}imageCubeArray",
                    DxbcResourceDimension.Buffer => $"{typePrefix}imageBuffer",
                    _ => $"{typePrefix}image2D"
                };
                bool isAtomic = _atomicUavs.Contains(img.DxbcUavSlot);
                bool hasExplicitFmt = _uavFormats != null && _uavFormats.ContainsKey(img.DxbcUavSlot);
                string fmtQual = img.ExplicitGlslFormat ?? ResolveImageFormatQualifier(img.DxbcUavSlot, img.ReturnType, img.Format, hasExplicitFmt);

                if (!img.IsReadWrite && !hasExplicitFmt && !isAtomic && img.ReturnType is not (DxbcReturnType.SInt or DxbcReturnType.UInt))
                {
                    sb.AppendLine($"layout(binding = {img.ImageUnit}) writeonly uniform {imgType} {img.GlslName};");
                }
                else
                {
                    string qual = img.IsReadWrite ? "" : "writeonly ";
                    sb.AppendLine($"layout({fmtQual}, binding = {img.ImageUnit}) {qual}uniform {imgType} {img.GlslName};");
                }
            }
        }

        private void EmitTgsm(StringBuilder sb)
        {
            foreach (var g in _program.ThreadGroupSharedMemories.OrderBy(x => x.Slot))
            {
                uint wordCount = Math.Max(1u, g.IsStructured ? (g.Stride / 4u) * g.Count : g.Count);
                sb.AppendLine($"shared uint g{g.Slot}[{wordCount}];");
            }
        }

        private void EmitImmediateConstantBuffer(StringBuilder sb)
        {
            if (_program.ImmediateConstantBuffer.Length == 0) return;
            int vec4Count = (_program.ImmediateConstantBuffer.Length + 3) / 4;
            sb.Append($"const vec4 dxbc_icb[{vec4Count}] = vec4[{vec4Count}](");
            for (int i = 0; i < vec4Count; i++)
            {
                if (i > 0) sb.Append(", ");
                uint x = i * 4 + 0 < _program.ImmediateConstantBuffer.Length ? _program.ImmediateConstantBuffer[i * 4 + 0] : 0;
                uint y = i * 4 + 1 < _program.ImmediateConstantBuffer.Length ? _program.ImmediateConstantBuffer[i * 4 + 1] : 0;
                uint z = i * 4 + 2 < _program.ImmediateConstantBuffer.Length ? _program.ImmediateConstantBuffer[i * 4 + 2] : 0;
                uint w = i * 4 + 3 < _program.ImmediateConstantBuffer.Length ? _program.ImmediateConstantBuffer[i * 4 + 3] : 0;
                sb.Append($"vec4({FormatFloatBits(x)}, {FormatFloatBits(y)}, {FormatFloatBits(z)}, {FormatFloatBits(w)})");
            }
            sb.AppendLine(");");
        }

        private void EmitGlsl410HalfHelpersIfNeeded(StringBuilder sb)
        {
            if (_program.Instructions.Any(i => i.Opcode == DxbcOpcode.SamplePos))
            {
                sb.AppendLine("vec4 dxbc_sample_pos(int count, int idx) {");
                sb.AppendLine("    if (count == 2) {");
                sb.AppendLine("        const vec2 p2[2] = vec2[2](vec2(0.25, 0.25), vec2(-0.25, -0.25));");
                sb.AppendLine("        return vec4(p2[clamp(idx, 0, 1)], 0.0, 0.0);");
                sb.AppendLine("    }");
                sb.AppendLine("    if (count == 4) {");
                sb.AppendLine("        const vec2 p4[4] = vec2[4](vec2(-0.125, -0.375), vec2(0.375, -0.125), vec2(-0.375, 0.125), vec2(0.125, 0.375));");
                sb.AppendLine("        return vec4(p4[clamp(idx, 0, 3)], 0.0, 0.0);");
                sb.AppendLine("    }");
                sb.AppendLine("    if (count == 8) {");
                sb.AppendLine("        const vec2 p8[8] = vec2[8](vec2(0.0625, -0.1875), vec2(-0.0625, 0.1875), vec2(0.3125, 0.0625), vec2(-0.1875, -0.3125), vec2(-0.3125, 0.3125), vec2(-0.4375, -0.0625), vec2(0.1875, 0.4375), vec2(0.4375, -0.4375));");
                sb.AppendLine("        return vec4(p8[clamp(idx, 0, 7)], 0.0, 0.0);");
                sb.AppendLine("    }");
                sb.AppendLine("    if (count == 16) {");
                sb.AppendLine("        const vec2 p16[16] = vec2[16](vec2(0.0625, 0.0625), vec2(-0.0625, -0.1875), vec2(-0.1875, 0.125), vec2(0.25, -0.0625), vec2(-0.3125, -0.125), vec2(0.125, 0.3125), vec2(0.3125, 0.1875), vec2(0.1875, -0.3125), vec2(-0.125, 0.375), vec2(0.0, -0.4375), vec2(-0.25, -0.375), vec2(-0.4375, 0.0625), vec2(-0.375, 0.3125), vec2(0.4375, -0.1875), vec2(0.375, 0.4375), vec2(-0.5, -0.5));");
                sb.AppendLine("        return vec4(p16[clamp(idx, 0, 15)], 0.0, 0.0);");
                sb.AppendLine("    }");
                sb.AppendLine("    return vec4(0.0);");
                sb.AppendLine("}");
            }

            if (_profile.GlslVersion >= 420) return;
            bool needsHalf = _program.Instructions.Any(i => i.Opcode is DxbcOpcode.F16toF32 or DxbcOpcode.F32toF16);
            if (!needsHalf) return;
            sb.AppendLine("float dxbc_f16tof32(uint h) {");
            sb.AppendLine("    uint s = (h & 0x8000u) << 16u; uint e = (h >> 10u) & 0x1Fu; uint m = h & 0x3FFu;");
            sb.AppendLine("    if (e == 0u) return (m == 0u) ? uintBitsToFloat(s) : uintBitsToFloat(s) + (float(m) * exp2(-24.0)) * ((s != 0u) ? -1.0 : 1.0);");
            sb.AppendLine("    if (e == 31u) return uintBitsToFloat(s | 0x7F800000u | (m << 13u));");
            sb.AppendLine("    return uintBitsToFloat(s | ((e + 112u) << 23u) | (m << 13u));");
            sb.AppendLine("}");
            sb.AppendLine("uint dxbc_f32tof16(float f) {");
            sb.AppendLine("    uint x = floatBitsToUint(f); uint s = (x >> 16u) & 0x8000u; int e = int((x >> 23u) & 0xFFu) - 112; uint m = x & 0x7FFFFFu;");
            sb.AppendLine("    if (e <= 0) return s; if (e >= 31) return s | 0x7C00u; return s | (uint(e) << 10u) | (m >> 13u);");
            sb.AppendLine("}");
        }

        private void EmitInputsAndOutputs(
            StringBuilder sb,
            List<GlslVertexInputBinding> vertexInputs,
            List<GlslFragmentOutputBinding> fragmentOutputs)
        {
            if (_program.Stage == DxbcShaderStage.Vertex)
            {
                int location = 0;
                var declaredRegs = new HashSet<uint>();
                foreach (var inp in _program.Inputs)
                {
                    if (inp.SystemValue is DxbcSystemValue.VertexId or DxbcSystemValue.InstanceId
                        || inp.SemanticName.Equals("SV_VertexID", StringComparison.OrdinalIgnoreCase)
                        || inp.SemanticName.Equals("SV_InstanceID", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (!declaredRegs.Add(inp.Register)) continue;
                    int compCount = MaskToHighestComponent(inp.Mask);
                    string glslType = inp.ComponentType switch
                    {
                        DxbcComponentType.SInt32 => "ivec4",
                        DxbcComponentType.UInt32 => "uvec4",
                        _ => "vec4"
                    };
                    sb.AppendLine($"layout(location = {location}) in {glslType} vs_in_{inp.Register};");
                    vertexInputs.Add(new GlslVertexInputBinding(location, inp.SemanticName, inp.SemanticIndex, inp.Register, compCount, inp.ComponentType));
                    location++;
                }

                // Declare VS outputs matching outputInterface
                if (_outputInterface != null)
                {
                    foreach (var slot in _outputInterface.VaryingSlots)
                    {
                        string flat = slot.Flat ? "flat " : "";
                        sb.AppendLine($"layout(location = {slot.Location}) {flat}out vec4 {slot.GlslName};");
                    }
                    if (_emitLayerToVarying)
                    {
                        SynthesizedLayerLocation = _outputInterface.NextFreeLocation;
                        sb.AppendLine($"layout(location = {SynthesizedLayerLocation}) flat out int dxbc_layer_out;");
                    }
                }
            }
            else if (_program.Stage == DxbcShaderStage.Pixel)
            {
                // Declare inputs coming from producerInterface
                if (_producerInterface != null)
                {
                    var emittedLocations = new HashSet<int>();
                    foreach (var inp in _program.Inputs)
                    {
                        if (StageInterfaceMap.IsPosition(inp) || inp.SystemValue == DxbcSystemValue.IsFrontFace
                            || inp.SystemValue == DxbcSystemValue.PrimitiveId || inp.SystemValue == DxbcSystemValue.SampleIndex
                            || inp.SemanticName.Equals("SV_IsFrontFace", StringComparison.OrdinalIgnoreCase)
                            || inp.SemanticName.Equals("SV_PrimitiveID", StringComparison.OrdinalIgnoreCase)
                            || inp.SemanticName.Equals("SV_SampleIndex", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var slot = FindProducerSlot(_producerInterface, inp);
                        if (slot != null && emittedLocations.Add(slot.Location))
                        {
                            string interp = GetInterpolationQualifier(inp.Register, slot.Flat);
                            sb.AppendLine($"layout(location = {slot.Location}) {interp}in vec4 {slot.GlslName};");
                        }
                    }
                }

                foreach (var (reg, targetIndex) in _psTargetRegs.OrderBy(p => p.Value))
                {
                    string outName = $"ps_out_{targetIndex}";
                    sb.AppendLine($"layout(location = {targetIndex}) out vec4 {outName};");
                    fragmentOutputs.Add(new GlslFragmentOutputBinding(targetIndex, outName));
                }
            }
            else if (_program.Stage == DxbcShaderStage.Geometry)
            {
                if (_producerInterface != null)
                {
                    foreach (var slot in _producerInterface.VaryingSlots)
                    {
                        string flat = slot.Flat ? "flat " : "";
                        sb.AppendLine($"layout(location = {slot.Location}) {flat}in vec4 {slot.GlslName}[];");
                    }
                }
                if (_outputInterface != null)
                {
                    foreach (var slot in _outputInterface.VaryingSlots)
                    {
                        string flat = slot.Flat ? "flat " : "";
                        sb.AppendLine($"layout(location = {slot.Location}) {flat}out vec4 {slot.GlslName};");
                    }
                }
            }
            else if (_program.Stage == DxbcShaderStage.Hull)
            {
                if (_producerInterface != null)
                {
                    foreach (var slot in _producerInterface.VaryingSlots)
                    {
                        string flat = slot.Flat ? "flat " : "";
                        sb.AppendLine($"layout(location = {slot.Location}) {flat}in vec4 {slot.GlslName}[];");
                    }
                }
                if (_outputInterface != null)
                {
                    foreach (var slot in _outputInterface.VaryingSlots)
                    {
                        string flat = slot.Flat ? "flat " : "";
                        sb.AppendLine($"layout(location = {slot.Location}) {flat}out vec4 {slot.GlslName}[];");
                    }
                }
                if (_outputPatchInterface != null)
                {
                    int baseLoc = _outputInterface?.NextFreeLocation ?? 0;
                    foreach (var slot in _outputPatchInterface.VaryingSlots)
                    {
                        sb.AppendLine($"layout(location = {baseLoc + slot.Location}) patch out vec4 {slot.GlslName};");
                    }
                }
            }
            else if (_program.Stage == DxbcShaderStage.Domain)
            {
                if (_producerInterface != null)
                {
                    foreach (var slot in _producerInterface.VaryingSlots)
                    {
                        string flat = slot.Flat ? "flat " : "";
                        sb.AppendLine($"layout(location = {slot.Location}) {flat}in vec4 {slot.GlslName}[];");
                    }
                }
                if (_producerPatchInterface != null)
                {
                    int baseLoc = _producerInterface?.NextFreeLocation ?? 0;
                    foreach (var slot in _producerPatchInterface.VaryingSlots)
                    {
                        sb.AppendLine($"layout(location = {baseLoc + slot.Location}) patch in vec4 {slot.GlslName};");
                    }
                }
                if (_outputInterface != null)
                {
                    foreach (var slot in _outputInterface.VaryingSlots)
                    {
                        string flat = slot.Flat ? "flat " : "";
                        sb.AppendLine($"layout(location = {slot.Location}) {flat}out vec4 {slot.GlslName};");
                    }
                }
            }
        }

        private string GetInterpolationQualifier(uint psReg, bool producerFlat)
        {
            if (_inputDeclsByReg.TryGetValue(psReg, out var decl))
            {
                return decl.Interpolation switch
                {
                    DxbcInterpolationMode.Constant => "flat ",
                    DxbcInterpolationMode.LinearNoPerspective => "noperspective ",
                    DxbcInterpolationMode.LinearCentroid => "centroid ",
                    DxbcInterpolationMode.LinearNoPerspectiveCentroid => "noperspective centroid ",
                    DxbcInterpolationMode.LinearSample => "sample ",
                    DxbcInterpolationMode.LinearNoPerspectiveSample => "noperspective sample ",
                    _ => producerFlat ? "flat " : ""
                };
            }
            return producerFlat ? "flat " : "";
        }

        private void EmitTempsAndLocalVars(StringBuilder sb)
        {
            for (int i = 0; i < _program.TempRegisterCount; i++)
            {
                sb.AppendLine($"vec4 r{i} = vec4(0.0);");
            }

            foreach (var x in _program.IndexableTemps)
            {
                sb.AppendLine($"vec4 x{x.Index}[{Math.Max(1u, x.RegisterCount)}];");
            }

            // Local input registers v0..vN (for VS and PS)
            if (_program.Stage is DxbcShaderStage.Vertex or DxbcShaderStage.Pixel)
            {
                var inputRegs = new SortedSet<uint>();
                foreach (var inp in _program.Inputs) inputRegs.Add(inp.Register);
                foreach (var decl in _program.InputDeclarations) inputRegs.Add(decl.Register);
                foreach (uint reg in inputRegs)
                {
                    sb.AppendLine($"vec4 v{reg} = vec4(0.0);");
                }
            }

            // Local output registers o0..oN
            foreach (uint reg in _outputRegs.OrderBy(r => r))
            {
                sb.AppendLine($"vec4 o{reg} = vec4(0.0);");
            }

            if (_program.Stage == DxbcShaderStage.Hull)
            {
                sb.AppendLine("uint dxbc_phase_inst = 0u;");
                if (_usePatchOutputArray)
                {
                    sb.AppendLine($"vec4 opc_arr[{_patchOutputArrayLength}];");
                }
                else
                {
                    foreach (uint reg in _patchOutputRegs.OrderBy(r => r))
                    {
                        sb.AppendLine($"vec4 opc{reg} = vec4(0.0);");
                    }
                }
            }

            if (_writesDepth)
            {
                sb.AppendLine("float dxbc_oDepth = 0.0;");
            }
        }

        private void EmitStandardStageMain(StringBuilder sb)
        {
            var labels = new List<(uint LabelId, int StartIdx, int EndIdx)>();
            int mainEnd = _program.Instructions.Count;
            for (int i = 0; i < _program.Instructions.Count; i++)
            {
                if (_program.Instructions[i].Opcode == DxbcOpcode.Label)
                {
                    if (labels.Count == 0)
                    {
                        mainEnd = i;
                    }
                    else
                    {
                        var prev = labels[^1];
                        labels[^1] = (prev.LabelId, prev.StartIdx, i);
                    }
                    uint lblId = _program.Instructions[i].Operands.Length > 0 && _program.Instructions[i].Operands[0].Indices.Length > 0
                        ? _program.Instructions[i].Operands[0].Indices[0].Immediate
                        : (uint)labels.Count;
                    labels.Add((lblId, i + 1, _program.Instructions.Count));
                }
            }

            foreach (var lbl in labels)
            {
                sb.AppendLine($"void dxbc_label_{lbl.LabelId}();");
            }
            foreach (var lbl in labels)
            {
                sb.AppendLine($"void dxbc_label_{lbl.LabelId}() {{");
                _indent = 1;
                EmitInstructionRange(sb, lbl.StartIdx, lbl.EndIdx);
                sb.AppendLine("}");
            }

            sb.AppendLine("void dxbc_main() {");
            _indent = 1;
            EmitInputInitialization(sb);
            EmitInstructionRange(sb, 0, mainEnd);
            sb.AppendLine("}");

            sb.AppendLine("void main() {");
            sb.AppendLine("    dxbc_main();");
            if (_program.Stage != DxbcShaderStage.Geometry && _program.Stage != DxbcShaderStage.Compute)
            {
                EmitOutputEpilogue(sb, "    ");
            }
            sb.AppendLine("}");
        }

        private void EmitHullShaderMain(StringBuilder sb)
        {
            // Partition instructions into Control Point, Fork, and Join phases
            int cpStart = -1, cpEnd = -1;
            var forkPhases = new List<(int Start, int End)>();
            var joinPhases = new List<(int Start, int End)>();

            int currentPhase = 0; // 1=cp, 2=fork, 3=join
            int phaseStart = 0;
            for (int i = 0; i < _program.Instructions.Count; i++)
            {
                uint op = _program.Instructions[i].Opcode;
                if (op is DxbcOpcode.HsDecls or DxbcOpcode.HsControlPointPhase or DxbcOpcode.HsForkPhase or DxbcOpcode.HsJoinPhase)
                {
                    ClosePhase(i);
                    currentPhase = op switch
                    {
                        DxbcOpcode.HsControlPointPhase => 1,
                        DxbcOpcode.HsForkPhase => 2,
                        DxbcOpcode.HsJoinPhase => 3,
                        _ => 0
                    };
                    phaseStart = i + 1;
                }
            }
            ClosePhase(_program.Instructions.Count);

            void ClosePhase(int end)
            {
                if (currentPhase == 1) { cpStart = phaseStart; cpEnd = end; }
                else if (currentPhase == 2) forkPhases.Add((phaseStart, end));
                else if (currentPhase == 3) joinPhases.Add((phaseStart, end));
            }

            if (cpStart >= 0)
            {
                sb.AppendLine("void dxbc_cp_phase() {");
                _indent = 1;
                EmitInstructionRange(sb, cpStart, cpEnd);
                sb.AppendLine("}");
            }

            for (int f = 0; f < forkPhases.Count; f++)
            {
                sb.AppendLine($"void dxbc_fork_{f}() {{");
                _indent = 1;
                _inHullPatchPhase = true;
                try
                {
                    EmitInstructionRange(sb, forkPhases[f].Start, forkPhases[f].End);
                }
                finally
                {
                    _inHullPatchPhase = false;
                }
                sb.AppendLine("}");
            }

            for (int j = 0; j < joinPhases.Count; j++)
            {
                sb.AppendLine($"void dxbc_join_{j}() {{");
                _indent = 1;
                _inHullPatchPhase = true;
                try
                {
                    EmitInstructionRange(sb, joinPhases[j].Start, joinPhases[j].End);
                }
                finally
                {
                    _inHullPatchPhase = false;
                }
                sb.AppendLine("}");
            }

            sb.AppendLine("void main() {");
            if (cpStart >= 0)
            {
                sb.AppendLine("    dxbc_cp_phase();");
                if (_positionOutReg.HasValue)
                {
                    sb.AppendLine($"    gl_out[gl_InvocationID].gl_Position = o{_positionOutReg.Value};");
                }
                if (_outputInterface != null)
                {
                    foreach (var slot in _outputInterface.VaryingSlots)
                    {
                        sb.AppendLine($"    {slot.GlslName}[gl_InvocationID] = o{slot.Register};");
                    }
                }
            }
            else
            {
                // Implicit pass-through control points
                sb.AppendLine("    gl_out[gl_InvocationID].gl_Position = gl_in[gl_InvocationID].gl_Position;");
                if (_producerInterface != null && _outputInterface != null)
                {
                    foreach (var slot in _outputInterface.VaryingSlots)
                    {
                        if (_producerInterface.ByRegister.TryGetValue(slot.Register, out var src))
                        {
                            sb.AppendLine($"    {slot.GlslName}[gl_InvocationID] = {src.GlslName}[gl_InvocationID];");
                        }
                    }
                }
            }

            sb.AppendLine("    barrier();");
            sb.AppendLine("    if (gl_InvocationID == 0) {");
            if (_usePatchOutputArray)
            {
                sb.AppendLine($"        for (uint dxbc_i = 0u; dxbc_i < {_patchOutputArrayLength}u; dxbc_i++) opc_arr[dxbc_i] = vec4(0.0);");
            }
            for (int f = 0; f < forkPhases.Count; f++)
            {
                uint instCount = _program.HsForkPhaseInstanceCounts != null && f < _program.HsForkPhaseInstanceCounts.Count
                    ? _program.HsForkPhaseInstanceCounts[f]
                    : 1u;
                if (instCount > 1u)
                {
                    sb.AppendLine($"        for (dxbc_phase_inst = 0u; dxbc_phase_inst < {instCount}u; dxbc_phase_inst++) {{ dxbc_fork_{f}(); }}");
                }
                else
                {
                    sb.AppendLine($"        dxbc_phase_inst = 0u; dxbc_fork_{f}();");
                }
            }
            for (int j = 0; j < joinPhases.Count; j++)
            {
                uint instCount = _program.HsJoinPhaseInstanceCounts != null && j < _program.HsJoinPhaseInstanceCounts.Count
                    ? _program.HsJoinPhaseInstanceCounts[j]
                    : 1u;
                if (instCount > 1u)
                {
                    sb.AppendLine($"        for (dxbc_phase_inst = 0u; dxbc_phase_inst < {instCount}u; dxbc_phase_inst++) {{ dxbc_join_{j}(); }}");
                }
                else
                {
                    sb.AppendLine($"        dxbc_phase_inst = 0u; dxbc_join_{j}();");
                }
            }
            foreach (var pc in _program.PatchConstants)
            {
                string opcRef = _usePatchOutputArray ? $"opc_arr[{pc.Register}]" : $"opc{pc.Register}";
                if (pc.SystemValue == DxbcSystemValue.FinalTriEdgeTessFactor || pc.SystemValue == DxbcSystemValue.FinalQuadEdgeTessFactor)
                {
                    string comp = CompChar(FirstMaskBit(pc.Mask));
                    sb.AppendLine($"        gl_TessLevelOuter[{pc.SemanticIndex}] = {opcRef}.{comp};");
                }
                else if (pc.SystemValue == DxbcSystemValue.FinalTriInsideTessFactor || pc.SystemValue == DxbcSystemValue.FinalQuadInsideTessFactor)
                {
                    string comp = CompChar(FirstMaskBit(pc.Mask));
                    sb.AppendLine($"        gl_TessLevelInner[{pc.SemanticIndex}] = {opcRef}.{comp};");
                }
                else if (_outputPatchInterface != null && _outputPatchInterface.ByRegister.TryGetValue(pc.Register, out var patchSlot))
                {
                    sb.AppendLine($"        {patchSlot.GlslName} = {opcRef};");
                }
            }
            sb.AppendLine("    }");
            sb.AppendLine("}");
        }

        private void EmitInputInitialization(StringBuilder sb)
        {
            if (_program.Stage == DxbcShaderStage.Vertex)
            {
                foreach (var inp in _program.Inputs)
                {
                    if (inp.SystemValue == DxbcSystemValue.VertexId || inp.SemanticName.Equals("SV_VertexID", StringComparison.OrdinalIgnoreCase))
                    {
                        sb.AppendLine($"    v{inp.Register}.x = uintBitsToFloat(uint(gl_VertexID));");
                    }
                    else if (inp.SystemValue == DxbcSystemValue.InstanceId || inp.SemanticName.Equals("SV_InstanceID", StringComparison.OrdinalIgnoreCase))
                    {
                        sb.AppendLine($"    v{inp.Register}.x = uintBitsToFloat(uint(gl_InstanceID));");
                    }
                    else
                    {
                        string expr = inp.ComponentType switch
                        {
                            DxbcComponentType.SInt32 => $"intBitsToFloat(vs_in_{inp.Register})",
                            DxbcComponentType.UInt32 => $"uintBitsToFloat(vs_in_{inp.Register})",
                            _ => $"vs_in_{inp.Register}"
                        };
                        sb.AppendLine($"    v{inp.Register} = {expr};");
                    }
                }
            }
            else if (_program.Stage == DxbcShaderStage.Pixel)
            {
                foreach (var inp in _program.Inputs)
                {
                    if (StageInterfaceMap.IsPosition(inp))
                    {
                        sb.AppendLine($"    v{inp.Register} = gl_FragCoord;");
                    }
                    else if (inp.SystemValue == DxbcSystemValue.IsFrontFace || inp.SemanticName.Equals("SV_IsFrontFace", StringComparison.OrdinalIgnoreCase))
                    {
                        sb.AppendLine($"    v{inp.Register}.{StageInterfaceMap.FirstMaskComponent(inp.Mask)} = uintBitsToFloat(gl_FrontFacing ? 0xFFFFFFFFu : 0u);");
                    }
                    else if (inp.SystemValue == DxbcSystemValue.PrimitiveId || inp.SemanticName.Equals("SV_PrimitiveID", StringComparison.OrdinalIgnoreCase))
                    {
                        sb.AppendLine($"    v{inp.Register}.{StageInterfaceMap.FirstMaskComponent(inp.Mask)} = uintBitsToFloat(uint(gl_PrimitiveID));");
                    }
                    else if (inp.SystemValue == DxbcSystemValue.SampleIndex || inp.SemanticName.Equals("SV_SampleIndex", StringComparison.OrdinalIgnoreCase))
                    {
                        sb.AppendLine($"    v{inp.Register}.{StageInterfaceMap.FirstMaskComponent(inp.Mask)} = uintBitsToFloat(uint(gl_SampleID));");
                    }
                    else if (_producerInterface != null)
                    {
                        var (slot, srcMask, usedRegFallback) = FindProducerSlotWithMask(_producerInterface, inp);
                        if (slot != null)
                        {
                            if (usedRegFallback)
                            {
                                _diagnostics.Add($"VS->PS interface fallback: PS input '{inp.SemanticName}{inp.SemanticIndex}' (v{inp.Register}) matched producer register {slot.Register} by slot index rather than semantic.");
                            }
                            string dstSwiz = MaskToSwizzle(inp.Mask);
                            string srcSwiz = MaskToSwizzle(srcMask);
                            if (srcSwiz.Length >= dstSwiz.Length)
                            {
                                string sliced = srcSwiz.Length > dstSwiz.Length ? srcSwiz[..dstSwiz.Length] : srcSwiz;
                                if (dstSwiz.Length == 4 && sliced == "xyzw")
                                {
                                    sb.AppendLine($"    v{inp.Register} = {slot.GlslName};");
                                }
                                else if (dstSwiz.Length > 0)
                                {
                                    sb.AppendLine($"    v{inp.Register}.{dstSwiz} = {slot.GlslName}.{sliced};");
                                }
                            }
                            else
                            {
                                _diagnostics.Add($"VS->PS interface mask mismatch: PS input '{inp.SemanticName}{inp.SemanticIndex}' (v{inp.Register}.{dstSwiz}) is wider than producer output ({srcSwiz}); missing components zero-filled.");
                                var parts = new StringBuilder();
                                for (int c = 0; c < dstSwiz.Length; c++)
                                {
                                    if (c > 0) parts.Append(", ");
                                    parts.Append(c < srcSwiz.Length ? $"{slot.GlslName}.{srcSwiz[c]}" : "0.0");
                                }
                                string ctor = dstSwiz.Length == 1 ? parts.ToString() : $"{FloatType(dstSwiz.Length)}({parts})";
                                sb.AppendLine($"    v{inp.Register}.{dstSwiz} = {ctor};");
                            }
                        }
                        else
                        {
                            _diagnostics.Add($"VS->PS interface mismatch: no producer output matched PS input '{inp.SemanticName}{inp.SemanticIndex}' (v{inp.Register}); zero-initialized.");
                        }
                    }
                }
            }
        }

        private void EmitOutputEpilogue(StringBuilder sb, string indent)
        {
            if (_program.Stage == DxbcShaderStage.Pixel)
            {
                foreach (var (reg, targetIdx) in _psTargetRegs.OrderBy(p => p.Value))
                {
                    sb.AppendLine($"{indent}ps_out_{targetIdx} = o{reg};");
                }
                if (_writesDepth)
                {
                    sb.AppendLine($"{indent}gl_FragDepth = dxbc_oDepth;");
                }
                return;
            }

            if (_positionOutReg.HasValue)
            {
                sb.AppendLine($"{indent}{{");
                sb.AppendLine($"{indent}    vec4 dxbc_pos = o{_positionOutReg.Value};");
                if (_applyClipTransform)
                {
                    if (_profile.FlipClipY)
                    {
                        sb.AppendLine($"{indent}    dxbc_pos.y = -dxbc_pos.y;");
                    }
                    if (!_profile.UseClipControlZeroToOne)
                    {
                        sb.AppendLine($"{indent}    dxbc_pos.z = dxbc_pos.z * 2.0 - dxbc_pos.w;");
                    }
                }
                sb.AppendLine($"{indent}    gl_Position = dxbc_pos;");
                sb.AppendLine($"{indent}}}");
            }

            if (_layerOutReg.HasValue)
            {
                if (_emitLayerToVarying)
                {
                    sb.AppendLine($"{indent}dxbc_layer_out = floatBitsToInt(o{_layerOutReg.Value}.{_layerOutComp});");
                }
                else if (_profile.SupportsVertexLayerOutput || _program.Stage == DxbcShaderStage.Geometry)
                {
                    sb.AppendLine($"{indent}gl_Layer = floatBitsToInt(o{_layerOutReg.Value}.{_layerOutComp});");
                }
            }
            else if (_emitLayerToVarying)
            {
                sb.AppendLine($"{indent}dxbc_layer_out = 0;");
            }

            if (_viewportOutReg.HasValue && (_profile.SupportsVertexLayerOutput || _program.Stage == DxbcShaderStage.Geometry))
            {
                sb.AppendLine($"{indent}gl_ViewportIndex = floatBitsToInt(o{_viewportOutReg.Value}.{_viewportOutComp});");
            }

            if (_clipDistOutputs.Count > 0)
            {
                int clipIdx = 0;
                foreach (var (reg, _, mask) in _clipDistOutputs.OrderBy(static c => c.SemanticIndex).ThenBy(static c => c.Register))
                {
                    for (int lane = 0; lane < 4; lane++)
                    {
                        if ((mask & (1 << lane)) == 0) continue;
                        sb.AppendLine($"{indent}gl_ClipDistance[{clipIdx++}] = o{reg}.{CompChar(lane)};");
                    }
                }
            }

            if (_cullDistOutputs.Count > 0)
            {
                sb.AppendLine("#if __VERSION__ >= 450 || defined(GL_ARB_cull_distance)");
                int cullIdx = 0;
                foreach (var (reg, _, mask) in _cullDistOutputs.OrderBy(static c => c.SemanticIndex).ThenBy(static c => c.Register))
                {
                    for (int lane = 0; lane < 4; lane++)
                    {
                        if ((mask & (1 << lane)) == 0) continue;
                        sb.AppendLine($"{indent}gl_CullDistance[{cullIdx++}] = o{reg}.{CompChar(lane)};");
                    }
                }
                sb.AppendLine("#endif");
            }

            if (_outputInterface != null)
            {
                foreach (var slot in _outputInterface.VaryingSlots)
                {
                    sb.AppendLine($"{indent}{slot.GlslName} = o{slot.Register};");
                }
            }
        }

        private void EmitInstructionRange(StringBuilder sb, int start, int end)
        {
            for (int i = start; i < end; i++)
            {
                EmitInstruction(sb, _program.Instructions[i]);
            }
        }

        private void EmitInstruction(StringBuilder sb, DxbcInstruction inst)
        {
            string ind = new(' ', _indent * 4);
            var ops = inst.Operands;

            switch (inst.Opcode)
            {
                case DxbcOpcode.Nop:
                case DxbcOpcode.HsDecls:
                case DxbcOpcode.HsControlPointPhase:
                case DxbcOpcode.HsForkPhase:
                case DxbcOpcode.HsJoinPhase:
                    break;

                case DxbcOpcode.Label:
                    break;

                case DxbcOpcode.Call:
                {
                    uint lblId = ops.Length > 0 && ops[0].Indices.Length > 0 ? ops[0].Indices[0].Immediate : 0u;
                    sb.AppendLine($"{ind}dxbc_label_{lblId}();");
                    break;
                }

                case DxbcOpcode.CallC:
                {
                    uint lblId = ops.Length > 1 && ops[1].Indices.Length > 0 ? ops[1].Indices[0].Immediate : 0u;
                    sb.AppendLine($"{ind}if ({ConditionExpr(ops[0], inst.TestNonZero)}) {{ dxbc_label_{lblId}(); }}");
                    break;
                }

                case DxbcOpcode.Ret:
                    sb.AppendLine($"{ind}return;");
                    break;

                case DxbcOpcode.RetC:
                    sb.AppendLine($"{ind}if ({ConditionExpr(ops[0], inst.TestNonZero)}) {{ return; }}");
                    break;

                case DxbcOpcode.Discard:
                    sb.AppendLine($"{ind}if ({ConditionExpr(ops[0], inst.TestNonZero)}) {{ discard; }}");
                    break;

                case DxbcOpcode.If:
                    sb.AppendLine($"{ind}if ({ConditionExpr(ops[0], inst.TestNonZero)}) {{");
                    _indent++;
                    break;

                case DxbcOpcode.Else:
                    _indent = Math.Max(1, _indent - 1);
                    sb.AppendLine($"{new(' ', _indent * 4)}}} else {{");
                    _indent++;
                    break;

                case DxbcOpcode.EndIf:
                    _indent = Math.Max(1, _indent - 1);
                    sb.AppendLine($"{new(' ', _indent * 4)}}}");
                    break;

                case DxbcOpcode.Loop:
                    sb.AppendLine($"{ind}while (true) {{");
                    _indent++;
                    break;

                case DxbcOpcode.EndLoop:
                    _indent = Math.Max(1, _indent - 1);
                    sb.AppendLine($"{new(' ', _indent * 4)}}}");
                    break;

                case DxbcOpcode.Break:
                    sb.AppendLine($"{ind}break;");
                    break;

                case DxbcOpcode.BreakC:
                    sb.AppendLine($"{ind}if ({ConditionExpr(ops[0], inst.TestNonZero)}) {{ break; }}");
                    break;

                case DxbcOpcode.Continue:
                    sb.AppendLine($"{ind}continue;");
                    break;

                case DxbcOpcode.ContinueC:
                    sb.AppendLine($"{ind}if ({ConditionExpr(ops[0], inst.TestNonZero)}) {{ continue; }}");
                    break;

                case DxbcOpcode.Switch:
                    sb.AppendLine($"{ind}switch ({ReadInt(ops[0], 1)}) {{");
                    _indent++;
                    break;

                case DxbcOpcode.Case:
                    sb.AppendLine($"{new(' ', Math.Max(1, _indent - 1) * 4)}case {ReadInt(ops[0], 1)}:");
                    break;

                case DxbcOpcode.Default:
                    sb.AppendLine($"{new(' ', Math.Max(1, _indent - 1) * 4)}default:");
                    break;

                case DxbcOpcode.EndSwitch:
                    _indent = Math.Max(1, _indent - 1);
                    sb.AppendLine($"{new(' ', _indent * 4)}}}");
                    break;

                case DxbcOpcode.Emit:
                case DxbcOpcode.EmitStream:
                    EmitOutputEpilogue(sb, ind);
                    sb.AppendLine($"{ind}EmitVertex();");
                    break;

                case DxbcOpcode.Cut:
                case DxbcOpcode.CutStream:
                    sb.AppendLine($"{ind}EndPrimitive();");
                    break;

                case DxbcOpcode.EmitThenCut:
                case DxbcOpcode.EmitThenCutStream:
                    EmitOutputEpilogue(sb, ind);
                    sb.AppendLine($"{ind}EmitVertex();");
                    sb.AppendLine($"{ind}EndPrimitive();");
                    break;

                // Float ALU
                case DxbcOpcode.Mov:
                    WriteFloat(sb, ind, ops[0], ReadFloat(ops[1], DestMask(ops[0])), inst.Saturate);
                    break;

                case DxbcOpcode.MovC:
                {
                    byte m = DestMask(ops[0]);
                    int n = PopCount(m);
                    string cond = ReadUInt(ops[1], m);
                    string tVal = ReadFloat(ops[2], m);
                    string fVal = ReadFloat(ops[3], m);
                    string expr = n == 1
                        ? $"(({cond} != 0u) ? {tVal} : {fVal})"
                        : $"mix({fVal}, {tVal}, notEqual({cond}, uvec{n}(0u)))";
                    WriteFloat(sb, ind, ops[0], expr, inst.Saturate);
                    break;
                }

                case DxbcOpcode.Add:
                    EmitBinaryFloat(sb, ind, ops, "+", inst.Saturate);
                    break;
                case DxbcOpcode.Mul when _program.UsesDiscard || inst.PreciseMask != 0:
                {
                    byte mask = DestMask(ops[0]);
                    string prod = $"dxbc_prod_{sb.Length}";
                    sb.AppendLine($"{ind}precise {FloatType(PopCount(mask))} {prod} = {ReadFloat(ops[1], mask)} * {ReadFloat(ops[2], mask)};");
                    WriteFloat(sb, ind, ops[0], prod, inst.Saturate);
                    break;
                }
                case DxbcOpcode.Mul:
                    EmitBinaryFloat(sb, ind, ops, "*", inst.Saturate);
                    break;
                case DxbcOpcode.Div when _program.UsesDiscard || inst.PreciseMask != 0:
                {
                    // Replacing division with a reciprocal can change which pixels survive a zero divisor.
                    byte mask = DestMask(ops[0]);
                    string quotient = $"dxbc_quotient_{sb.Length}";
                    sb.AppendLine($"{ind}precise {FloatType(PopCount(mask))} {quotient} = {ReadFloat(ops[1], mask)} / {ReadFloat(ops[2], mask)};");
                    WriteFloat(sb, ind, ops[0], quotient, inst.Saturate);
                    break;
                }
                case DxbcOpcode.Div:
                    EmitBinaryFloat(sb, ind, ops, "/", inst.Saturate);
                    break;
                case DxbcOpcode.Mad:
                {
                    byte m = DestMask(ops[0]);
                    if (_program.UsesDiscard || inst.PreciseMask != 0)
                    {
                        string prod = $"dxbc_mad_p_{sb.Length}";
                        string sum = $"dxbc_mad_s_{sb.Length}";
                        sb.AppendLine($"{ind}precise {FloatType(PopCount(m))} {prod} = {ReadFloat(ops[1], m)} * {ReadFloat(ops[2], m)};");
                        sb.AppendLine($"{ind}precise {FloatType(PopCount(m))} {sum} = {prod} + {ReadFloat(ops[3], m)};");
                        WriteFloat(sb, ind, ops[0], sum, inst.Saturate);
                    }
                    else
                    {
                        string expr = $"({ReadFloat(ops[1], m)} * {ReadFloat(ops[2], m)} + {ReadFloat(ops[3], m)})";
                        WriteFloat(sb, ind, ops[0], expr, inst.Saturate);
                    }
                    break;
                }
                case DxbcOpcode.Min:
                {
                    byte m = DestMask(ops[0]);
                    int n = PopCount(m);
                    string ta = $"dxbc_mina_{sb.Length}";
                    string tb = $"dxbc_minb_{sb.Length}";
                    string ty = FloatType(n);
                    sb.AppendLine($"{ind}{ty} {ta} = {ReadFloat(ops[1], m)}; {ty} {tb} = {ReadFloat(ops[2], m)};");
                    string expr = n == 1
                        ? $"(isnan({ta}) ? {tb} : (isnan({tb}) ? {ta} : min({ta}, {tb})))"
                        : $"mix(mix(min({ta}, {tb}), {ta}, isnan({tb})), {tb}, isnan({ta}))";
                    WriteFloat(sb, ind, ops[0], expr, inst.Saturate);
                    break;
                }
                case DxbcOpcode.Max:
                {
                    byte m = DestMask(ops[0]);
                    int n = PopCount(m);
                    string ta = $"dxbc_maxa_{sb.Length}";
                    string tb = $"dxbc_maxb_{sb.Length}";
                    string ty = FloatType(n);
                    sb.AppendLine($"{ind}{ty} {ta} = {ReadFloat(ops[1], m)}; {ty} {tb} = {ReadFloat(ops[2], m)};");
                    string expr = n == 1
                        ? $"(isnan({ta}) ? {tb} : (isnan({tb}) ? {ta} : max({ta}, {tb})))"
                        : $"mix(mix(max({ta}, {tb}), {ta}, isnan({tb})), {tb}, isnan({ta}))";
                    WriteFloat(sb, ind, ops[0], expr, inst.Saturate);
                    break;
                }
                case DxbcOpcode.Dp2:
                    EmitDot(sb, ind, ops, 0x3, inst.Saturate);
                    break;
                case DxbcOpcode.Dp3:
                    EmitDot(sb, ind, ops, 0x7, inst.Saturate);
                    break;
                case DxbcOpcode.Dp4:
                    EmitDot(sb, ind, ops, 0xF, inst.Saturate);
                    break;
                case DxbcOpcode.Sqrt:
                    EmitUnaryFloatFunc(sb, ind, ops, "sqrt", inst.Saturate);
                    break;
                case DxbcOpcode.Rsq:
                    EmitUnaryFloatFunc(sb, ind, ops, "inversesqrt", inst.Saturate);
                    break;
                case DxbcOpcode.Rcp:
                {
                    byte m = DestMask(ops[0]);
                    int n = PopCount(m);
                    if (_program.UsesDiscard || inst.PreciseMask != 0)
                    {
                        string rcp = $"dxbc_rcp_{sb.Length}";
                        sb.AppendLine($"{ind}precise {FloatType(n)} {rcp} = {FloatType(n)}(1.0) / {ReadFloat(ops[1], m)};");
                        WriteFloat(sb, ind, ops[0], rcp, inst.Saturate);
                    }
                    else
                    {
                        WriteFloat(sb, ind, ops[0], $"({FloatType(n)}(1.0) / {ReadFloat(ops[1], m)})", inst.Saturate);
                    }
                    break;
                }
                case DxbcOpcode.Exp:
                    EmitUnaryFloatFunc(sb, ind, ops, "exp2", inst.Saturate);
                    break;
                case DxbcOpcode.Log:
                    EmitUnaryFloatFunc(sb, ind, ops, "log2", inst.Saturate);
                    break;
                case DxbcOpcode.Frc:
                    EmitUnaryFloatFunc(sb, ind, ops, "fract", inst.Saturate);
                    break;
                case DxbcOpcode.RoundNe:
                    EmitUnaryFloatFunc(sb, ind, ops, "roundEven", inst.Saturate);
                    break;
                case DxbcOpcode.RoundNi:
                    EmitUnaryFloatFunc(sb, ind, ops, "floor", inst.Saturate);
                    break;
                case DxbcOpcode.RoundPi:
                    EmitUnaryFloatFunc(sb, ind, ops, "ceil", inst.Saturate);
                    break;
                case DxbcOpcode.RoundZ:
                    EmitUnaryFloatFunc(sb, ind, ops, "trunc", inst.Saturate);
                    break;
                case DxbcOpcode.SinCos:
                {
                    if (ops[0].Type == DxbcOperandType.Null)
                    {
                        if (ops[1].Type != DxbcOperandType.Null)
                            WriteFloat(sb, ind, ops[1], $"cos({ReadFloat(ops[2], DestMask(ops[1]))})", inst.Saturate);
                        break;
                    }
                    byte sinMask = DestMask(ops[0]);
                    string angle = ReadFloat(ops[2], sinMask);
                    if (ops[1].Type != DxbcOperandType.Null)
                    {
                        // Both results read the original angle, even when the sine overwrites its register.
                        byte cosMask = DestMask(ops[1]);
                        string saved = $"dxbc_angle_{sb.Length}";
                        sb.AppendLine($"{ind}{FloatType(PopCount(cosMask))} {saved} = {ReadFloat(ops[2], cosMask)};");
                        WriteFloat(sb, ind, ops[0], $"sin({(sinMask == cosMask ? saved : angle)})", inst.Saturate);
                        WriteFloat(sb, ind, ops[1], $"cos({saved})", inst.Saturate);
                    }
                    else
                        WriteFloat(sb, ind, ops[0], $"sin({angle})", inst.Saturate);
                    break;
                }
                case DxbcOpcode.DerivRtx:
                case DxbcOpcode.DerivRtxCoarse:
                case DxbcOpcode.DerivRtxFine:
                    EmitUnaryFloatFunc(sb, ind, ops, "dFdx", inst.Saturate);
                    break;
                case DxbcOpcode.DerivRty:
                case DxbcOpcode.DerivRtyCoarse:
                case DxbcOpcode.DerivRtyFine:
                    EmitUnaryFloatFunc(sb, ind, ops, "dFdy", inst.Saturate);
                    break;

                // Float comparisons -> bitmask 0xFFFFFFFF / 0
                case DxbcOpcode.Eq:
                    EmitCompareFloat(sb, ind, ops, "==", "equal");
                    break;
                case DxbcOpcode.Ne:
                    EmitCompareFloat(sb, ind, ops, "!=", "notEqual");
                    break;
                case DxbcOpcode.Lt:
                    EmitCompareFloat(sb, ind, ops, "<", "lessThan");
                    break;
                case DxbcOpcode.Ge:
                    EmitCompareFloat(sb, ind, ops, ">=", "greaterThanEqual");
                    break;

                // Conversions
                case DxbcOpcode.FtoI:
                {
                    byte m = DestMask(ops[0]);
                    int n = PopCount(m);
                    string fTy = FloatType(n);
                    string iTy = IntType(n);
                    string srcV = $"dxbc_ftoi_s_{sb.Length}";
                    string safeV = $"dxbc_ftoi_c_{sb.Length}";
                    string resV = $"dxbc_ftoi_r_{sb.Length}";
                    sb.AppendLine($"{ind}{fTy} {srcV} = {ReadFloat(ops[1], m)};");
                    string noNan = n == 1 ? $"(isnan({srcV}) ? 0.0 : {srcV})" : $"mix({srcV}, {fTy}(0.0), isnan({srcV}))";
                    sb.AppendLine($"{ind}{fTy} {safeV} = clamp({noNan}, -2147483648.0, 2147483520.0);");
                    sb.AppendLine($"{ind}{iTy} {resV} = {iTy}({safeV});");
                    string clamped;
                    if (n == 1)
                    {
                        clamped = $"(isnan({srcV}) ? 0 : (({srcV} >= 2147483648.0) ? 2147483647 : (({srcV} <= -2147483648.0) ? (-2147483647 - 1) : {resV})))";
                    }
                    else
                    {
                        var parts = new string[n];
                        for (int i = 0; i < n; i++)
                        {
                            string c = CompChar(i);
                            parts[i] = $"(isnan({srcV}.{c}) ? 0 : (({srcV}.{c} >= 2147483648.0) ? 2147483647 : (({srcV}.{c} <= -2147483648.0) ? (-2147483647 - 1) : {resV}.{c})))";
                        }
                        clamped = $"{iTy}({string.Join(", ", parts)})";
                    }
                    WriteInt(sb, ind, ops[0], clamped);
                    break;
                }
                case DxbcOpcode.FtoU:
                {
                    byte m = DestMask(ops[0]);
                    int n = PopCount(m);
                    string fTy = FloatType(n);
                    string uTy = UIntType(n);
                    string srcV = $"dxbc_ftou_s_{sb.Length}";
                    string safeV = $"dxbc_ftou_c_{sb.Length}";
                    sb.AppendLine($"{ind}{fTy} {srcV} = {ReadFloat(ops[1], m)};");
                    string safeExpr = n == 1
                        ? $"(({srcV} > 0.0) ? min({srcV}, 4294967040.0) : 0.0)"
                        : $"mix({fTy}(0.0), min({srcV}, {fTy}(4294967040.0)), greaterThan({srcV}, {fTy}(0.0)))";
                    sb.AppendLine($"{ind}{fTy} {safeV} = {safeExpr};");
                    string resExpr;
                    if (n == 1)
                    {
                        resExpr = $"(({srcV} >= 4294967296.0) ? 0xFFFFFFFFu : uint({safeV}))";
                    }
                    else
                    {
                        var parts = new string[n];
                        for (int i = 0; i < n; i++)
                        {
                            string c = CompChar(i);
                            parts[i] = $"(({srcV}.{c} >= 4294967296.0) ? 0xFFFFFFFFu : uint({safeV}.{c}))";
                        }
                        resExpr = $"{uTy}({string.Join(", ", parts)})";
                    }
                    WriteUInt(sb, ind, ops[0], resExpr);
                    break;
                }
                case DxbcOpcode.ItoF:
                {
                    byte m = DestMask(ops[0]);
                    WriteFloat(sb, ind, ops[0], $"{FloatType(PopCount(m))}({ReadInt(ops[1], m)})", inst.Saturate);
                    break;
                }
                case DxbcOpcode.UtoF:
                {
                    byte m = DestMask(ops[0]);
                    WriteFloat(sb, ind, ops[0], $"{FloatType(PopCount(m))}({ReadUInt(ops[1], m)})", inst.Saturate);
                    break;
                }
                case DxbcOpcode.F16toF32:
                {
                    byte m = DestMask(ops[0]);
                    EmitPerComponent(sb, ind, ops[0], m, lane =>
                        _profile.GlslVersion >= 420
                            ? $"unpackHalf2x16({ReadUInt(ops[1], (byte)(1 << lane))}).x"
                            : $"dxbc_f16tof32({ReadUInt(ops[1], (byte)(1 << lane))})",
                        isFloat: true, saturate: inst.Saturate);
                    break;
                }
                case DxbcOpcode.F32toF16:
                {
                    byte m = DestMask(ops[0]);
                    EmitPerComponent(sb, ind, ops[0], m, lane =>
                        _profile.GlslVersion >= 420
                            ? $"packHalf2x16(vec2({ReadFloat(ops[1], (byte)(1 << lane))}, 0.0))"
                            : $"dxbc_f32tof16({ReadFloat(ops[1], (byte)(1 << lane))})",
                        isFloat: false, saturate: false);
                    break;
                }

                // Integer & Bitwise ALU
                case DxbcOpcode.IAdd:
                {
                    byte m = DestMask(ops[0]);
                    WriteInt(sb, ind, ops[0], $"({ReadInt(ops[1], m)} + {ReadInt(ops[2], m)})");
                    break;
                }
                case DxbcOpcode.INeg:
                {
                    byte m = DestMask(ops[0]);
                    WriteInt(sb, ind, ops[0], $"(-{ReadInt(ops[1], m)})");
                    break;
                }
                case DxbcOpcode.IMin:
                {
                    byte m = DestMask(ops[0]);
                    WriteInt(sb, ind, ops[0], $"min({ReadInt(ops[1], m)}, {ReadInt(ops[2], m)})");
                    break;
                }
                case DxbcOpcode.IMax:
                {
                    byte m = DestMask(ops[0]);
                    WriteInt(sb, ind, ops[0], $"max({ReadInt(ops[1], m)}, {ReadInt(ops[2], m)})");
                    break;
                }
                case DxbcOpcode.UMin:
                {
                    byte m = DestMask(ops[0]);
                    WriteUInt(sb, ind, ops[0], $"min({ReadUInt(ops[1], m)}, {ReadUInt(ops[2], m)})");
                    break;
                }
                case DxbcOpcode.UMax:
                {
                    byte m = DestMask(ops[0]);
                    WriteUInt(sb, ind, ops[0], $"max({ReadUInt(ops[1], m)}, {ReadUInt(ops[2], m)})");
                    break;
                }
                case DxbcOpcode.IMad:
                {
                    byte m = DestMask(ops[0]);
                    WriteInt(sb, ind, ops[0], $"({ReadInt(ops[1], m)} * {ReadInt(ops[2], m)} + {ReadInt(ops[3], m)})");
                    break;
                }
                case DxbcOpcode.UMad:
                {
                    byte m = DestMask(ops[0]);
                    WriteUInt(sb, ind, ops[0], $"({ReadUInt(ops[1], m)} * {ReadUInt(ops[2], m)} + {ReadUInt(ops[3], m)})");
                    break;
                }
                case DxbcOpcode.IMul:
                {
                    // dest0=hi (may be null), dest1=lo (may be null), src0, src1
                    if (ops[0].Type != DxbcOperandType.Null)
                    {
                        byte m = DestMask(ops[0]);
                        int n = PopCount(m);
                        string hiVar = $"dxbc_imul_hi_{sb.Length}";
                        string loVar = $"dxbc_imul_lo_{sb.Length}";
                        sb.AppendLine($"{ind}{IntType(n)} {hiVar}, {loVar}; imulExtended({ReadInt(ops[2], m)}, {ReadInt(ops[3], m)}, {hiVar}, {loVar});");
                        WriteInt(sb, ind, ops[0], hiVar);
                        if (ops[1].Type != DxbcOperandType.Null)
                        {
                            WriteInt(sb, ind, ops[1], loVar);
                        }
                    }
                    else if (ops[1].Type != DxbcOperandType.Null)
                    {
                        byte m = DestMask(ops[1]);
                        WriteInt(sb, ind, ops[1], $"({ReadInt(ops[2], m)} * {ReadInt(ops[3], m)})");
                    }
                    break;
                }
                case DxbcOpcode.UMul:
                {
                    if (ops[0].Type != DxbcOperandType.Null)
                    {
                        byte m = DestMask(ops[0]);
                        int n = PopCount(m);
                        string hiVar = $"dxbc_umul_hi_{sb.Length}";
                        string loVar = $"dxbc_umul_lo_{sb.Length}";
                        sb.AppendLine($"{ind}{UIntType(n)} {hiVar}, {loVar}; umulExtended({ReadUInt(ops[2], m)}, {ReadUInt(ops[3], m)}, {hiVar}, {loVar});");
                        WriteUInt(sb, ind, ops[0], hiVar);
                        if (ops[1].Type != DxbcOperandType.Null)
                        {
                            WriteUInt(sb, ind, ops[1], loVar);
                        }
                    }
                    else if (ops[1].Type != DxbcOperandType.Null)
                    {
                        byte m = DestMask(ops[1]);
                        WriteUInt(sb, ind, ops[1], $"({ReadUInt(ops[2], m)} * {ReadUInt(ops[3], m)})");
                    }
                    break;
                }
                case DxbcOpcode.UDiv:
                {
                    // dest0=quot, dest1=rem, src0, src1
                    if (ops[0].Type != DxbcOperandType.Null)
                    {
                        byte m = DestMask(ops[0]);
                        int n = PopCount(m);
                        string uTy = UIntType(n);
                        string numV = $"dxbc_udiv_n_{sb.Length}";
                        string denV = $"dxbc_udiv_d_{sb.Length}";
                        string safeV = $"dxbc_udiv_s_{sb.Length}";
                        sb.AppendLine($"{ind}{uTy} {numV} = {ReadUInt(ops[2], m)}; {uTy} {denV} = {ReadUInt(ops[3], m)}; {uTy} {safeV} = max({denV}, {uTy}(1u));");
                        string qExpr;
                        if (n == 1)
                        {
                            qExpr = $"(({denV} == 0u) ? 0xFFFFFFFFu : ({numV} / {safeV}))";
                        }
                        else
                        {
                            var parts = new string[n];
                            for (int i = 0; i < n; i++)
                            {
                                string c = CompChar(i);
                                parts[i] = $"(({denV}.{c} == 0u) ? 0xFFFFFFFFu : ({numV}.{c} / {safeV}.{c}))";
                            }
                            qExpr = $"{uTy}({string.Join(", ", parts)})";
                        }
                        WriteUInt(sb, ind, ops[0], qExpr);
                    }
                    if (ops[1].Type != DxbcOperandType.Null)
                    {
                        byte m = DestMask(ops[1]);
                        int n = PopCount(m);
                        string uTy = UIntType(n);
                        string numV = $"dxbc_umod_n_{sb.Length}";
                        string denV = $"dxbc_umod_d_{sb.Length}";
                        string safeV = $"dxbc_umod_s_{sb.Length}";
                        sb.AppendLine($"{ind}{uTy} {numV} = {ReadUInt(ops[2], m)}; {uTy} {denV} = {ReadUInt(ops[3], m)}; {uTy} {safeV} = max({denV}, {uTy}(1u));");
                        string rExpr;
                        if (n == 1)
                        {
                            rExpr = $"(({denV} == 0u) ? 0xFFFFFFFFu : ({numV} % {safeV}))";
                        }
                        else
                        {
                            var parts = new string[n];
                            for (int i = 0; i < n; i++)
                            {
                                string c = CompChar(i);
                                parts[i] = $"(({denV}.{c} == 0u) ? 0xFFFFFFFFu : ({numV}.{c} % {safeV}.{c}))";
                            }
                            rExpr = $"{uTy}({string.Join(", ", parts)})";
                        }
                        WriteUInt(sb, ind, ops[1], rExpr);
                    }
                    break;
                }
                case DxbcOpcode.UAddC:
                {
                    if (ops[0].Type == DxbcOperandType.Null && ops[1].Type == DxbcOperandType.Null) break;
                    byte m = ops[0].Type != DxbcOperandType.Null ? DestMask(ops[0]) : DestMask(ops[1]);
                    int n = PopCount(m);
                    string a = ReadUInt(ops[2], m);
                    string b = ReadUInt(ops[3], m);
                    string sumVar = $"dxbc_uaddc_{sb.Length}";
                    sb.AppendLine($"{ind}{UIntType(n)} {sumVar} = {a} + {b};");
                    if (ops[0].Type != DxbcOperandType.Null) WriteUInt(sb, ind, ops[0], sumVar);
                    if (ops[1].Type != DxbcOperandType.Null)
                    {
                        string carry = n == 1 ? $"(({sumVar} < {a}) ? 1u : 0u)" : $"uvec{n}(lessThan({sumVar}, {a}))";
                        WriteUInt(sb, ind, ops[1], carry);
                    }
                    break;
                }
                case DxbcOpcode.USubB:
                {
                    if (ops[0].Type == DxbcOperandType.Null && ops[1].Type == DxbcOperandType.Null) break;
                    byte m = ops[0].Type != DxbcOperandType.Null ? DestMask(ops[0]) : DestMask(ops[1]);
                    int n = PopCount(m);
                    string a = ReadUInt(ops[2], m);
                    string b = ReadUInt(ops[3], m);
                    if (ops[0].Type != DxbcOperandType.Null) WriteUInt(sb, ind, ops[0], $"({a} - {b})");
                    if (ops[1].Type != DxbcOperandType.Null)
                    {
                        string borrow = n == 1 ? $"(({a} < {b}) ? 1u : 0u)" : $"uvec{n}(lessThan({a}, {b}))";
                        WriteUInt(sb, ind, ops[1], borrow);
                    }
                    break;
                }
                case DxbcOpcode.SwapC:
                {
                    byte m = DestMask(ops[0]);
                    int n = PopCount(m);
                    string c = ReadUInt(ops[2], m);
                    string a = ReadFloat(ops[3], m);
                    string b = ReadFloat(ops[4], m);
                    string ta = $"dxbc_swapa_{sb.Length}";
                    string tb = $"dxbc_swapb_{sb.Length}";
                    sb.AppendLine($"{ind}{FloatType(n)} {ta} = {a}; {FloatType(n)} {tb} = {b};");
                    string d0 = n == 1 ? $"(({c} != 0u) ? {tb} : {ta})" : $"mix({ta}, {tb}, notEqual({c}, uvec{n}(0u)))";
                    string d1 = n == 1 ? $"(({c} != 0u) ? {ta} : {tb})" : $"mix({tb}, {ta}, notEqual({c}, uvec{n}(0u)))";
                    WriteFloat(sb, ind, ops[0], d0, inst.Saturate);
                    WriteFloat(sb, ind, ops[1], d1, inst.Saturate);
                    break;
                }
                case DxbcOpcode.EvalCentroid:
                case DxbcOpcode.EvalSampleIndex:
                case DxbcOpcode.EvalSnapped:
                {
                    byte m = DestMask(ops[0]);
                    string? varyingName = TryResolvePixelVaryingGlslName(ops[1]);
                    if (varyingName != null && _profile.GlslVersion >= 400)
                    {
                        string interpVec = inst.Opcode switch
                        {
                            DxbcOpcode.EvalCentroid => $"interpolateAtCentroid({varyingName})",
                            DxbcOpcode.EvalSampleIndex => $"interpolateAtSample({varyingName}, {ReadInt(ops[2], 1)})",
                            DxbcOpcode.EvalSnapped => $"interpolateAtOffset({varyingName}, vec2({ReadInt(ops[2], 0x3)}) * 0.0625)",
                            _ => varyingName
                        };
                        WriteFloat(sb, ind, ops[0], ApplySwizzleAndModifiers(interpVec, ops[1], m), inst.Saturate);
                    }
                    else
                    {
                        string reason = varyingName == null
                            ? "source operand could not be resolved to a pixel input varying"
                            : $"GLSL {_profile.GlslVersion} does not support interpolateAt* functions (requires GLSL 400+)";
                        _diagnostics.Add($"{inst.Opcode} fallback to standard varying load: {reason}.");
                        WriteFloat(sb, ind, ops[0], ReadFloat(ops[1], m), inst.Saturate);
                    }
                    break;
                }
                case DxbcOpcode.And:
                {
                    byte m = DestMask(ops[0]);
                    WriteUInt(sb, ind, ops[0], $"({ReadUInt(ops[1], m)} & {ReadUInt(ops[2], m)})");
                    break;
                }
                case DxbcOpcode.Or:
                {
                    byte m = DestMask(ops[0]);
                    WriteUInt(sb, ind, ops[0], $"({ReadUInt(ops[1], m)} | {ReadUInt(ops[2], m)})");
                    break;
                }
                case DxbcOpcode.Xor:
                {
                    byte m = DestMask(ops[0]);
                    WriteUInt(sb, ind, ops[0], $"({ReadUInt(ops[1], m)} ^ {ReadUInt(ops[2], m)})");
                    break;
                }
                case DxbcOpcode.Not:
                {
                    byte m = DestMask(ops[0]);
                    WriteUInt(sb, ind, ops[0], $"(~{ReadUInt(ops[1], m)})");
                    break;
                }
                case DxbcOpcode.IShl:
                {
                    byte m = DestMask(ops[0]);
                    WriteUInt(sb, ind, ops[0], $"({ReadUInt(ops[1], m)} << ({ReadUInt(ops[2], m)} & 31u))");
                    break;
                }
                case DxbcOpcode.IShr:
                {
                    byte m = DestMask(ops[0]);
                    WriteInt(sb, ind, ops[0], $"({ReadInt(ops[1], m)} >> ({ReadInt(ops[2], m)} & 31))");
                    break;
                }
                case DxbcOpcode.UShr:
                {
                    byte m = DestMask(ops[0]);
                    WriteUInt(sb, ind, ops[0], $"({ReadUInt(ops[1], m)} >> ({ReadUInt(ops[2], m)} & 31u))");
                    break;
                }
                case DxbcOpcode.IEq:
                    EmitCompareInt(sb, ind, ops, "==", "equal", signed: true);
                    break;
                case DxbcOpcode.INe:
                    EmitCompareInt(sb, ind, ops, "!=", "notEqual", signed: true);
                    break;
                case DxbcOpcode.ILt:
                    EmitCompareInt(sb, ind, ops, "<", "lessThan", signed: true);
                    break;
                case DxbcOpcode.IGe:
                    EmitCompareInt(sb, ind, ops, ">=", "greaterThanEqual", signed: true);
                    break;
                case DxbcOpcode.ULt:
                    EmitCompareInt(sb, ind, ops, "<", "lessThan", signed: false);
                    break;
                case DxbcOpcode.UGe:
                    EmitCompareInt(sb, ind, ops, ">=", "greaterThanEqual", signed: false);
                    break;
                case DxbcOpcode.CountBits:
                {
                    byte m = DestMask(ops[0]);
                    WriteInt(sb, ind, ops[0], $"bitCount({ReadUInt(ops[1], m)})");
                    break;
                }
                case DxbcOpcode.FirstBitHi:
                {
                    byte m = DestMask(ops[0]);
                    EmitPerComponent(sb, ind, ops[0], m, lane =>
                    {
                        string v = ReadUInt(ops[1], (byte)(1 << lane));
                        return $"(({v} == 0u) ? 0xFFFFFFFFu : uint(31 - findMSB({v})))";
                    }, isFloat: false, saturate: false);
                    break;
                }
                case DxbcOpcode.FirstBitLo:
                {
                    byte m = DestMask(ops[0]);
                    WriteInt(sb, ind, ops[0], $"findLSB({ReadUInt(ops[1], m)})");
                    break;
                }
                case DxbcOpcode.FirstBitSHi:
                {
                    byte m = DestMask(ops[0]);
                    EmitPerComponent(sb, ind, ops[0], m, lane =>
                    {
                        string v = ReadInt(ops[1], (byte)(1 << lane));
                        return $"((findMSB({v}) < 0) ? 0xFFFFFFFFu : uint(31 - findMSB({v})))";
                    }, isFloat: false, saturate: false);
                    break;
                }
                case DxbcOpcode.BfRev:
                {
                    byte m = DestMask(ops[0]);
                    WriteUInt(sb, ind, ops[0], $"bitfieldReverse({ReadUInt(ops[1], m)})");
                    break;
                }
                case DxbcOpcode.UBfe:
                {
                    byte m = DestMask(ops[0]);
                    int n = PopCount(m);
                    string uTy = UIntType(n);
                    string p = $"dxbc_ubfe_{sb.Length}";
                    var parts = new List<string>(4);
                    for (int lane = 0; lane < 4; lane++)
                    {
                        if ((m & (1 << lane)) == 0) continue;
                        byte lm = (byte)(1 << lane);
                        sb.AppendLine($"{ind}uint {p}_o{lane} = ({ReadUInt(ops[2], lm)} & 31u); uint {p}_w{lane} = min({ReadUInt(ops[1], lm)} & 31u, 32u - {p}_o{lane});");
                        parts.Add($"(({p}_w{lane} == 0u) ? 0u : bitfieldExtract({ReadUInt(ops[3], lm)}, int({p}_o{lane}), int({p}_w{lane})))");
                    }
                    WriteUInt(sb, ind, ops[0], parts.Count == 1 ? parts[0] : $"{uTy}({string.Join(", ", parts)})");
                    break;
                }
                case DxbcOpcode.IBfe:
                {
                    byte m = DestMask(ops[0]);
                    int n = PopCount(m);
                    string uTy = UIntType(n);
                    string p = $"dxbc_ibfe_{sb.Length}";
                    var parts = new List<string>(4);
                    for (int lane = 0; lane < 4; lane++)
                    {
                        if ((m & (1 << lane)) == 0) continue;
                        byte lm = (byte)(1 << lane);
                        sb.AppendLine($"{ind}uint {p}_o{lane} = ({ReadUInt(ops[2], lm)} & 31u); uint {p}_w{lane} = min({ReadUInt(ops[1], lm)} & 31u, 32u - {p}_o{lane});");
                        parts.Add($"(({p}_w{lane} == 0u) ? 0u : uint(bitfieldExtract({ReadInt(ops[3], lm)}, int({p}_o{lane}), int({p}_w{lane}))))");
                    }
                    WriteUInt(sb, ind, ops[0], parts.Count == 1 ? parts[0] : $"{uTy}({string.Join(", ", parts)})");
                    break;
                }
                case DxbcOpcode.Bfi:
                {
                    byte m = DestMask(ops[0]);
                    int n = PopCount(m);
                    string uTy = UIntType(n);
                    string p = $"dxbc_bfi_{sb.Length}";
                    var parts = new List<string>(4);
                    for (int lane = 0; lane < 4; lane++)
                    {
                        if ((m & (1 << lane)) == 0) continue;
                        byte lm = (byte)(1 << lane);
                        sb.AppendLine($"{ind}uint {p}_o{lane} = ({ReadUInt(ops[2], lm)} & 31u); uint {p}_w{lane} = min({ReadUInt(ops[1], lm)} & 31u, 32u - {p}_o{lane}); uint {p}_b{lane} = {ReadUInt(ops[4], lm)};");
                        parts.Add($"(({p}_w{lane} == 0u) ? {p}_b{lane} : bitfieldInsert({p}_b{lane}, {ReadUInt(ops[3], lm)}, int({p}_o{lane}), int({p}_w{lane})))");
                    }
                    WriteUInt(sb, ind, ops[0], parts.Count == 1 ? parts[0] : $"{uTy}({string.Join(", ", parts)})");
                    break;
                }

                // Texture sampling & loads
                case DxbcOpcode.Sample:
                case DxbcOpcode.SampleL:
                case DxbcOpcode.SampleB:
                case DxbcOpcode.SampleD:
                case DxbcOpcode.SampleC:
                case DxbcOpcode.SampleCLz:
                    EmitSample(sb, ind, inst);
                    break;

                case DxbcOpcode.Gather4:
                case DxbcOpcode.Gather4C:
                case DxbcOpcode.Gather4Po:
                case DxbcOpcode.Gather4PoC:
                    EmitGather(sb, ind, inst);
                    break;

                case DxbcOpcode.Ld:
                case DxbcOpcode.LdMs:
                    EmitTexelFetch(sb, ind, inst);
                    break;

                case DxbcOpcode.ResInfo:
                    EmitResInfo(sb, ind, inst);
                    break;

                case DxbcOpcode.SampleInfo:
                {
                    byte m = DestMask(ops[0]);
                    bool asUint = (inst.Controls & 1u) != 0u;
                    string sampleCountInt = ops[1].Type == DxbcOperandType.Rasterizer && _program.Stage == DxbcShaderStage.Pixel && _profile.GlslVersion >= 400
                        ? "gl_NumSamples"
                        : "1";
                    if (ops[1].Type == DxbcOperandType.Resource && NeedsSampleCount(GetSlot(ops[1])))
                    {
                        var binding = EnsureCombinedSampler(GetSlot(ops[1]), -1, isShadow: false);
                        if (binding.Dimension is DxbcResourceDimension.Texture2DMultisample or DxbcResourceDimension.Texture2DMultisampleArray)
                        {
                            sampleCountInt = $"textureSamples({binding.GlslUniformName})";
                        }
                    }
                    string expr = asUint ? $"uvec4(uint({sampleCountInt}), 0u, 0u, 0u)" : $"vec4(float({sampleCountInt}), 0.0, 0.0, 0.0)";
                    if (asUint) WriteUInt(sb, ind, ops[0], ApplyResourceSwizzle(expr, ops[1], m));
                    else WriteFloat(sb, ind, ops[0], ApplyResourceSwizzle(expr, ops[1], m), inst.Saturate);
                    break;
                }

                case DxbcOpcode.SamplePos:
                {
                    byte m = DestMask(ops[0]);
                    string sampleCountInt = ops[1].Type == DxbcOperandType.Rasterizer && _program.Stage == DxbcShaderStage.Pixel && _profile.GlslVersion >= 400
                        ? "gl_NumSamples"
                        : "1";
                    if (ops[1].Type == DxbcOperandType.Resource && NeedsSampleCount(GetSlot(ops[1])))
                    {
                        var binding = EnsureCombinedSampler(GetSlot(ops[1]), -1, isShadow: false);
                        if (binding.Dimension is DxbcResourceDimension.Texture2DMultisample or DxbcResourceDimension.Texture2DMultisampleArray)
                        {
                            sampleCountInt = $"textureSamples({binding.GlslUniformName})";
                        }
                    }
                    string idxExpr = ReadInt(ops[2], 1);
                    WriteFloat(sb, ind, ops[0], ApplyMask($"dxbc_sample_pos({sampleCountInt}, {idxExpr})", m), inst.Saturate);
                    break;
                }

                case DxbcOpcode.Lod:
                {
                    var binding = EnsureCombinedSampler(GetSlot(ops[2]), GetSlot(ops[3]), isShadow: false);
                    int coordCount = CoordCount(binding.Dimension);
                    string coord = ReadFloat(ops[1], (byte)((1 << coordCount) - 1));
                    string lodExpr = $"vec4(textureQueryLod({binding.GlslUniformName}, {coord}), 0.0, 0.0)";
                    WriteFloat(sb, ind, ops[0], ApplyResourceSwizzle(lodExpr, ops[2], DestMask(ops[0])), inst.Saturate);
                    break;
                }

                // Structured, Raw, UAV, TGSM, Atomics, Sync
                case DxbcOpcode.LdStructured:
                    EmitLoadStructured(sb, ind, ops);
                    break;
                case DxbcOpcode.StoreStructured:
                    EmitStoreStructured(sb, ind, ops);
                    break;
                case DxbcOpcode.LdRaw:
                    EmitLoadRaw(sb, ind, ops);
                    break;
                case DxbcOpcode.StoreRaw:
                    EmitStoreRaw(sb, ind, ops);
                    break;
                case DxbcOpcode.LdUavTyped:
                    EmitLoadUavTyped(sb, ind, ops, inst.Saturate);
                    break;
                case DxbcOpcode.StoreUavTyped:
                    EmitStoreUavTyped(sb, ind, ops);
                    break;
                case DxbcOpcode.Sync:
                    EmitSync(sb, ind, inst.Controls);
                    break;

                case DxbcOpcode.AtomicIAdd:
                case DxbcOpcode.AtomicAnd:
                case DxbcOpcode.AtomicOr:
                case DxbcOpcode.AtomicXor:
                case DxbcOpcode.AtomicIMin:
                case DxbcOpcode.AtomicIMax:
                case DxbcOpcode.AtomicUMin:
                case DxbcOpcode.AtomicUMax:
                case DxbcOpcode.AtomicCmpStore:
                case DxbcOpcode.ImmAtomicIAdd:
                case DxbcOpcode.ImmAtomicAnd:
                case DxbcOpcode.ImmAtomicOr:
                case DxbcOpcode.ImmAtomicXor:
                case DxbcOpcode.ImmAtomicExch:
                case DxbcOpcode.ImmAtomicCmpExch:
                case DxbcOpcode.ImmAtomicIMin:
                case DxbcOpcode.ImmAtomicIMax:
                case DxbcOpcode.ImmAtomicUMin:
                case DxbcOpcode.ImmAtomicUMax:
                case DxbcOpcode.ImmAtomicAlloc:
                case DxbcOpcode.ImmAtomicConsume:
                    EmitAtomic(sb, ind, inst);
                    break;

                case DxbcOpcode.BufInfo:
                {
                    EmitBufInfo(sb, ind, ops);
                    break;
                }

                default:
                    throw new NotSupportedException($"Unsupported DXBC opcode {inst.Opcode} in {_program.Stage} stage.");
            }
        }

        private void EmitSample(StringBuilder sb, string ind, DxbcInstruction inst)
        {
            var ops = inst.Operands;
            bool isShadow = inst.Opcode is DxbcOpcode.SampleC or DxbcOpcode.SampleCLz;
            int tSlot = GetSlot(ops[2]);
            int sSlot = GetSlot(ops[3]);
            var binding = EnsureCombinedSampler(tSlot, sSlot, isShadow);
            int layer = _sharedTextures?.Resolve(tSlot).Layer ?? -1;
            int coordCount = layer >= 0 ? 2 : CoordCount(binding.Dimension);
            string coord = ReadFloat(ops[1], (byte)((1 << coordCount) - 1));
            if (layer >= 0) coord = $"vec3({coord}, {layer}.0)";
            bool canOffset = inst.HasTexOffset && binding.Dimension is not (DxbcResourceDimension.TextureCube or DxbcResourceDimension.TextureCubeArray);
            string offsetArg = OffsetExpr(binding.Dimension, inst.TexOffsetU, inst.TexOffsetV, inst.TexOffsetW);

            bool forceExplicitLod = _program.Stage != DxbcShaderStage.Pixel;
            string call;
            switch (inst.Opcode)
            {
                case DxbcOpcode.Sample:
                    if (forceExplicitLod)
                    {
                        call = canOffset
                            ? $"textureLodOffset({binding.GlslUniformName}, {coord}, 0.0, {offsetArg})"
                            : $"textureLod({binding.GlslUniformName}, {coord}, 0.0)";
                    }
                    else
                    {
                        call = canOffset
                            ? $"textureOffset({binding.GlslUniformName}, {coord}, {offsetArg})"
                            : $"texture({binding.GlslUniformName}, {coord})";
                    }
                    break;
                case DxbcOpcode.SampleL:
                {
                    string lod = ReadFloat(ops[4], 1);
                    call = canOffset
                        ? $"textureLodOffset({binding.GlslUniformName}, {coord}, {lod}, {offsetArg})"
                        : $"textureLod({binding.GlslUniformName}, {coord}, {lod})";
                    break;
                }
                case DxbcOpcode.SampleB:
                {
                    if (forceExplicitLod)
                    {
                        call = canOffset
                            ? $"textureLodOffset({binding.GlslUniformName}, {coord}, 0.0, {offsetArg})"
                            : $"textureLod({binding.GlslUniformName}, {coord}, 0.0)";
                    }
                    else
                    {
                        string bias = ReadFloat(ops[4], 1);
                        call = canOffset
                            ? $"textureOffset({binding.GlslUniformName}, {coord}, {offsetArg}, {bias})"
                            : $"texture({binding.GlslUniformName}, {coord}, {bias})";
                    }
                    break;
                }
                case DxbcOpcode.SampleD:
                {
                    int gradCount = GradCount(binding.Dimension);
                    byte gm = (byte)((1 << gradCount) - 1);
                    string ddx = ReadFloat(ops[4], gm);
                    string ddy = ReadFloat(ops[5], gm);
                    call = canOffset
                        ? $"textureGradOffset({binding.GlslUniformName}, {coord}, {ddx}, {ddy}, {offsetArg})"
                        : $"textureGrad({binding.GlslUniformName}, {coord}, {ddx}, {ddy})";
                    break;
                }
                case DxbcOpcode.SampleC:
                case DxbcOpcode.SampleCLz:
                {
                    string cmp = ReadFloat(ops[4], 1);
                    bool useExplicitLod = inst.Opcode == DxbcOpcode.SampleCLz || forceExplicitLod;
                    if (binding.Dimension == DxbcResourceDimension.TextureCubeArray)
                    {
                        if (useExplicitLod)
                        {
                            string tmp = $"dxbc_cshadow_{sb.Length}";
                            sb.AppendLine($"{ind}vec4 {tmp};");
                            sb.AppendLine("#ifdef GL_EXT_texture_shadow_lod");
                            sb.AppendLine($"{ind}{tmp} = vec4(textureLod({binding.GlslUniformName}, {coord}, {cmp}, 0.0));");
                            sb.AppendLine("#else");
                            sb.AppendLine($"{ind}{tmp} = vec4(texture({binding.GlslUniformName}, {coord}, {cmp}));");
                            sb.AppendLine("#endif");
                            call = tmp;
                        }
                        else
                        {
                            call = $"vec4(texture({binding.GlslUniformName}, {coord}, {cmp}))";
                        }
                    }
                    else
                    {
                        string shadowCoord = coordCount switch
                        {
                            1 => $"vec3({coord}, 0.0, {cmp})",
                            2 => $"vec3({coord}, {cmp})",
                            3 => $"vec4({coord}, {cmp})",
                            _ => $"vec4({coord}, {cmp})"
                        };
                        if (useExplicitLod && binding.Dimension is DxbcResourceDimension.Texture1D or DxbcResourceDimension.Texture2D or DxbcResourceDimension.Texture1DArray)
                        {
                            call = canOffset
                                ? $"vec4(textureLodOffset({binding.GlslUniformName}, {shadowCoord}, 0.0, {offsetArg}))"
                                : $"vec4(textureLod({binding.GlslUniformName}, {shadowCoord}, 0.0))";
                        }
                        else if (useExplicitLod && binding.Dimension is DxbcResourceDimension.Texture2DArray or DxbcResourceDimension.TextureCube)
                        {
                            string zeroGrad = binding.Dimension == DxbcResourceDimension.TextureCube ? "vec3(0.0)" : "vec2(0.0)";
                            call = canOffset
                                ? $"vec4(textureGradOffset({binding.GlslUniformName}, {shadowCoord}, {zeroGrad}, {zeroGrad}, {offsetArg}))"
                                : $"vec4(textureGrad({binding.GlslUniformName}, {shadowCoord}, {zeroGrad}, {zeroGrad}))";
                        }
                        else
                        {
                            call = canOffset
                                ? $"vec4(textureOffset({binding.GlslUniformName}, {shadowCoord}, {offsetArg}))"
                                : $"vec4(texture({binding.GlslUniformName}, {shadowCoord}))";
                        }
                    }
                    break;
                }
                default:
                    throw new NotSupportedException($"Unexpected sample opcode {inst.Opcode}.");
            }

            if (binding.ReturnType == DxbcReturnType.SInt)
            {
                call = $"intBitsToFloat({call})";
            }
            else if (binding.ReturnType == DxbcReturnType.UInt)
            {
                call = $"uintBitsToFloat({call})";
            }

            WriteFloat(sb, ind, ops[0], ApplyResourceSwizzle(call, ops[2], DestMask(ops[0])), inst.Saturate);
        }

        private void EmitGather(StringBuilder sb, string ind, DxbcInstruction inst)
        {
            var ops = inst.Operands;
            bool isPo = inst.Opcode is DxbcOpcode.Gather4Po or DxbcOpcode.Gather4PoC;
            bool isShadow = inst.Opcode is DxbcOpcode.Gather4C or DxbcOpcode.Gather4PoC;
            int tIdx = isPo ? 3 : 2;
            int sIdx = tIdx + 1;
            int tSlot = GetSlot(ops[tIdx]);
            var binding = EnsureCombinedSampler(tSlot, GetSlot(ops[sIdx]), isShadow);
            int layer = _sharedTextures?.Resolve(tSlot).Layer ?? -1;
            int coordCount = layer >= 0 ? 2 : CoordCount(binding.Dimension);
            string coord = ReadFloat(ops[1], (byte)((1 << coordCount) - 1));
            if (layer >= 0) coord = $"vec3({coord}, {layer}.0)";
            int comp = ops[sIdx].SwizzleX;
            bool allowOffset = binding.Dimension is not (DxbcResourceDimension.TextureCube or DxbcResourceDimension.TextureCubeArray);

            string call;
            if (isShadow)
            {
                string cmp = ReadFloat(ops[sIdx + 1], 1);
                call = isPo && allowOffset
                    ? $"textureGatherOffset({binding.GlslUniformName}, {coord}, {cmp}, {ReadInt(ops[2], 0x3)})"
                    : inst.HasTexOffset && allowOffset
                        ? $"textureGatherOffset({binding.GlslUniformName}, {coord}, {cmp}, {OffsetExpr(binding.Dimension, inst.TexOffsetU, inst.TexOffsetV, inst.TexOffsetW)})"
                        : $"textureGather({binding.GlslUniformName}, {coord}, {cmp})";
            }
            else
            {
                call = isPo && allowOffset
                    ? $"textureGatherOffset({binding.GlslUniformName}, {coord}, {ReadInt(ops[2], 0x3)}, {comp})"
                    : inst.HasTexOffset && allowOffset
                        ? $"textureGatherOffset({binding.GlslUniformName}, {coord}, {OffsetExpr(binding.Dimension, inst.TexOffsetU, inst.TexOffsetV, inst.TexOffsetW)}, {comp})"
                        : $"textureGather({binding.GlslUniformName}, {coord}, {comp})";
            }

            if (binding.ReturnType == DxbcReturnType.SInt) call = $"intBitsToFloat({call})";
            else if (binding.ReturnType == DxbcReturnType.UInt) call = $"uintBitsToFloat({call})";

            byte dstMask = DestMask(ops[0]);
            string finalExpr = ops[tIdx].SelectionMode == DxbcOperandSelectionMode.Select1
                ? ApplyMask(call, dstMask)
                : ApplyResourceSwizzle(call, ops[tIdx], dstMask);
            WriteFloat(sb, ind, ops[0], finalExpr, inst.Saturate);
        }

        private void EmitTexelFetch(StringBuilder sb, string ind, DxbcInstruction inst)
        {
            var ops = inst.Operands;
            int tSlot = GetSlot(ops[2]);
            var binding = EnsureCombinedSampler(tSlot, -1, isShadow: false);
            int layer = _sharedTextures?.Resolve(tSlot).Layer ?? -1;
            string addr4 = ReadInt(ops[1], 0xF);
            string call;

            if (inst.Opcode == DxbcOpcode.LdMs)
            {
                string sampleIdx = ReadInt(ops[3], 1);
                string coord = layer >= 0
                    ? $"ivec3(({addr4}).xy, {layer})"
                    : binding.Dimension == DxbcResourceDimension.Texture2DMultisampleArray
                        ? $"({addr4}).xyz" : $"({addr4}).xy";
                call = $"texelFetch({binding.GlslUniformName}, {coord}, {sampleIdx})";
            }
            else if (binding.Dimension == DxbcResourceDimension.Buffer)
            {
                call = $"texelFetch({binding.GlslUniformName}, ({addr4}).x)";
            }
            else
            {
                string coord = layer >= 0
                    ? $"ivec3(({addr4}).xy, {layer})"
                    : binding.Dimension switch
                    {
                        DxbcResourceDimension.Texture1D => $"({addr4}).x",
                        DxbcResourceDimension.Texture2D or DxbcResourceDimension.Texture1DArray => $"({addr4}).xy",
                        DxbcResourceDimension.Texture3D or DxbcResourceDimension.Texture2DArray => $"({addr4}).xyz",
                        _ => $"({addr4}).xy"
                    };
                string lod = layer >= 0
                    ? $"({addr4}).z"
                    : binding.Dimension switch
                    {
                        DxbcResourceDimension.Texture1D => $"({addr4}).y",
                        DxbcResourceDimension.Texture2D or DxbcResourceDimension.Texture1DArray => $"({addr4}).z",
                        DxbcResourceDimension.Texture3D or DxbcResourceDimension.Texture2DArray => $"({addr4}).w",
                        _ => $"({addr4}).z"
                    };
                if (inst.HasTexOffset)
                {
                    string off = OffsetExpr(binding.Dimension, inst.TexOffsetU, inst.TexOffsetV, inst.TexOffsetW);
                    call = $"texelFetchOffset({binding.GlslUniformName}, {coord}, {lod}, {off})";
                }
                else
                {
                    call = $"texelFetch({binding.GlslUniformName}, {coord}, {lod})";
                }
            }

            if (binding.ReturnType == DxbcReturnType.SInt) call = $"intBitsToFloat({call})";
            else if (binding.ReturnType == DxbcReturnType.UInt) call = $"uintBitsToFloat({call})";

            WriteFloat(sb, ind, ops[0], ApplyResourceSwizzle(call, ops[2], DestMask(ops[0])), inst.Saturate);
        }

        private void EmitBufInfo(StringBuilder sb, string ind, DxbcOperand[] ops)
        {
            var resOp = ops[1];
            byte m = DestMask(ops[0]);
            bool isUav = resOp.Type == DxbcOperandType.UnorderedAccessView;
            int slot = GetSlot(resOp);
            string expr;
            if (_stageStorageBuffers.TryGetValue((slot, isUav), out var binding))
            {
                var dim = isUav
                    ? (_uavsBySlot.TryGetValue(slot, out var ud) ? ud.Dimension : DxbcResourceDimension.RawBuffer)
                    : (_resourcesBySlot.TryGetValue(slot, out var rd) ? rd.Dimension : DxbcResourceDimension.RawBuffer);
                string lenExpr = binding.UsesTextureBuffer
                    ? $"uint(textureSize({binding.GlslName}))"
                    : $"uint({binding.GlslName}.data.length())";
                if (dim == DxbcResourceDimension.StructuredBuffer)
                {
                    uint strideBytes = Math.Max(4u, binding.ElementStride);
                    uint strideWords = Math.Max(1u, strideBytes / 4u);
                    expr = $"uvec4({lenExpr} / {strideWords}u, {strideBytes}u, 0u, 0u)";
                }
                else if (dim == DxbcResourceDimension.RawBuffer)
                {
                    expr = $"uvec4({lenExpr} * 4u, 0u, 0u, 0u)";
                }
                else
                {
                    expr = $"uvec4({lenExpr}, 0u, 0u, 0u)";
                }
            }
            else if (!isUav && _resourcesBySlot.TryGetValue(slot, out var resDecl) && resDecl.Dimension == DxbcResourceDimension.Buffer)
            {
                var samp = EnsureCombinedSampler(slot, -1, isShadow: false);
                expr = $"uvec4(uint(textureSize({samp.GlslUniformName})), 0u, 0u, 0u)";
            }
            else
            {
                expr = "uvec4(0u)";
            }

            WriteUInt(sb, ind, ops[0], ApplyResourceSwizzle(expr, resOp, m));
        }

        private string? TryResolvePixelVaryingGlslName(DxbcOperand op)
        {
            if (_program.Stage != DxbcShaderStage.Pixel || op.Type != DxbcOperandType.Input || op.Indices.Length == 0 || _producerInterface == null)
            {
                return null;
            }
            uint reg = op.Indices[0].Immediate;
            foreach (var inp in _program.Inputs)
            {
                if (inp.Register != reg) continue;
                if (StageInterfaceMap.IsPosition(inp) || inp.SystemValue is DxbcSystemValue.IsFrontFace or DxbcSystemValue.PrimitiveId or DxbcSystemValue.SampleIndex)
                {
                    return null;
                }
                var slot = FindProducerSlot(_producerInterface, inp);
                if (slot != null && !slot.Flat)
                {
                    return slot.GlslName;
                }
            }
            return null;
        }

        private static string ApplySwizzleAndModifiers(string vec4Expr, DxbcOperand op, byte destMask)
        {
            string swiz = ApplyResourceSwizzle(vec4Expr, op, destMask);
            if (op.Absolute) swiz = $"abs({swiz})";
            if (op.Negate) swiz = $"(-{swiz})";
            return swiz;
        }

        private void EmitResInfo(StringBuilder sb, string ind, DxbcInstruction inst)
        {
            var ops = inst.Operands;
            var resOp = ops[2];
            int slot = GetSlot(resOp);
            string sizeVec;

            if (resOp.Type == DxbcOperandType.UnorderedAccessView)
            {
                if (_stageImages.TryGetValue(slot, out var img))
                {
                    sizeVec = img.Dimension switch
                    {
                        DxbcResourceDimension.Texture1D => $"ivec4(imageSize({img.GlslName}), 0, 0, 1)",
                        DxbcResourceDimension.Texture2D or DxbcResourceDimension.Texture1DArray => $"ivec4(imageSize({img.GlslName}), 0, 1)",
                        DxbcResourceDimension.Texture3D or DxbcResourceDimension.Texture2DArray => $"ivec4(imageSize({img.GlslName}), 1)",
                        _ => $"ivec4(imageSize({img.GlslName}), 0, 1)"
                    };
                }
                else if (_stageStorageBuffers.TryGetValue((slot, true), out var sbBind))
                {
                    var uavDim = _uavsBySlot.TryGetValue(slot, out var ud) ? ud.Dimension : DxbcResourceDimension.RawBuffer;
                    if (uavDim == DxbcResourceDimension.RawBuffer)
                    {
                        sizeVec = $"ivec4(int(uint({sbBind.GlslName}.data.length()) * 4u), 0, 0, 0)";
                    }
                    else
                    {
                        uint sw = Math.Max(1u, sbBind.ElementStride / 4u);
                        sizeVec = $"ivec4(int(uint({sbBind.GlslName}.data.length()) / {sw}u), 0, 0, 0)";
                    }
                }
                else
                {
                    sizeVec = "ivec4(0)";
                }
            }
            else if (_stageStorageBuffers.TryGetValue((slot, false), out var srvBuf))
            {
                var srvDim = _resourcesBySlot.TryGetValue(slot, out var rd) ? rd.Dimension : DxbcResourceDimension.RawBuffer;
                string rawLen = srvBuf.UsesTextureBuffer
                    ? $"uint(textureSize({srvBuf.GlslName}))"
                    : $"uint({srvBuf.GlslName}.data.length())";
                if (srvDim == DxbcResourceDimension.RawBuffer)
                {
                    sizeVec = $"ivec4(int({rawLen} * 4u), 0, 0, 0)";
                }
                else
                {
                    uint sw = Math.Max(1u, srvBuf.ElementStride / 4u);
                    sizeVec = $"ivec4(int({rawLen} / {sw}u), 0, 0, 0)";
                }
            }
            else
            {
                int layer = _sharedTextures?.Resolve(slot).Layer ?? -1;
                var binding = EnsureCombinedSampler(slot, -1, isShadow: false);
                string mip = ReadInt(ops[1], 1);
                string levelsExpr = _profile.SupportsTextureQueryLevels
                    ? $"textureQueryLevels({binding.GlslUniformName})" : "1";
                sizeVec = layer >= 0
                    ? $"ivec4(textureSize({binding.GlslUniformName}, {mip}).xy, 0, {levelsExpr})"
                    : binding.Dimension switch
                    {
                        DxbcResourceDimension.Buffer => $"ivec4(textureSize({binding.GlslUniformName}), 0, 0, 1)",
                        DxbcResourceDimension.Texture1D => $"ivec4(textureSize({binding.GlslUniformName}, {mip}), 0, 0, {levelsExpr})",
                        DxbcResourceDimension.Texture2D or DxbcResourceDimension.TextureCube => $"ivec4(textureSize({binding.GlslUniformName}, {mip}), 0, {levelsExpr})",
                        DxbcResourceDimension.Texture2DMultisample => $"ivec4(textureSize({binding.GlslUniformName}), 0, 1)",
                        DxbcResourceDimension.Texture3D or DxbcResourceDimension.Texture2DArray or DxbcResourceDimension.TextureCubeArray => $"ivec4(textureSize({binding.GlslUniformName}, {mip}), {levelsExpr})",
                        DxbcResourceDimension.Texture2DMultisampleArray => $"ivec4(textureSize({binding.GlslUniformName}), 1)",
                        _ => $"ivec4(textureSize({binding.GlslUniformName}, {mip}), 0, {levelsExpr})"
                    };
            }

            uint mode = inst.Controls & 3u;
            byte m = DestMask(ops[0]);
            if (mode == 2u) // uint
            {
                WriteUInt(sb, ind, ops[0], ApplyResourceSwizzle($"uvec4({sizeVec})", ops[2], m));
            }
            else if (mode == 1u) // rcpFloat
            {
                string rcp = $"(vec4(1.0) / vec4({sizeVec}))";
                WriteFloat(sb, ind, ops[0], ApplyResourceSwizzle(rcp, ops[2], m), inst.Saturate);
            }
            else
            {
                WriteFloat(sb, ind, ops[0], ApplyResourceSwizzle($"vec4({sizeVec})", ops[2], m), inst.Saturate);
            }
        }

        private void EmitLoadStructured(StringBuilder sb, string ind, DxbcOperand[] ops)
        {
            // ld_structured dest, srcAddress (elemIdx), srcByteOffset, srcResource (t# or u# or g#)
            var resOp = ops[3];
            string elemIdx = ReadUInt(ops[1], 1);
            string byteOff = ReadUInt(ops[2], 1);
            byte destMask = DestMask(ops[0]);

            if (resOp.Type == DxbcOperandType.ThreadGroupSharedMemory)
            {
                int gSlot = GetSlot(resOp);
                uint strideWords = Math.Max(1u, _tgsmsBySlot[gSlot].Stride / 4u);
                string baseIdx = $"({elemIdx} * {strideWords}u + ({byteOff} >> 2u))";
                EmitPerComponent(sb, ind, ops[0], destMask, lane =>
                {
                    int srcComp = SwizzleLane(resOp, lane);
                    return $"g{gSlot}[{baseIdx} + {srcComp}u]";
                }, isFloat: false, saturate: false);
                return;
            }

            bool isUav = resOp.Type == DxbcOperandType.UnorderedAccessView;
            int slot = GetSlot(resOp);
            var binding = _stageStorageBuffers[(slot, isUav)];
            uint strideU = Math.Max(1u, binding.ElementStride / 4u);
            string wordBase = $"({elemIdx} * {strideU}u + ({byteOff} >> 2u))";

            EmitPerComponent(sb, ind, ops[0], destMask, lane =>
            {
                int srcComp = SwizzleLane(resOp, lane);
                return binding.UsesTextureBuffer
                    ? $"texelFetch({binding.GlslName}, int({wordBase} + {srcComp}u)).r"
                    : $"{binding.GlslName}.data[{wordBase} + {srcComp}u]";
            }, isFloat: false, saturate: false);
        }

        private void EmitStoreStructured(StringBuilder sb, string ind, DxbcOperand[] ops)
        {
            // store_structured dest (u# or g#), elemIdx, byteOff, src
            var dstOp = ops[0];
            string elemIdx = ReadUInt(ops[1], 1);
            string byteOff = ReadUInt(ops[2], 1);
            byte mask = dstOp.WriteMask == 0 ? (byte)0xF : dstOp.WriteMask;

            if (dstOp.Type == DxbcOperandType.ThreadGroupSharedMemory)
            {
                int gSlot = GetSlot(dstOp);
                uint strideWords = Math.Max(1u, _tgsmsBySlot[gSlot].Stride / 4u);
                string baseIdx = $"({elemIdx} * {strideWords}u + ({byteOff} >> 2u))";
                int outOff = 0;
                for (int lane = 0; lane < 4; lane++)
                {
                    if ((mask & (1 << lane)) == 0) continue;
                    sb.AppendLine($"{ind}g{gSlot}[{baseIdx} + {outOff}u] = {ReadUInt(ops[3], (byte)(1 << lane))};");
                    outOff++;
                }
                return;
            }

            int slot = GetSlot(dstOp);
            var binding = _stageStorageBuffers[(slot, true)];
            uint strideU = Math.Max(1u, binding.ElementStride / 4u);
            string wordBase = $"({elemIdx} * {strideU}u + ({byteOff} >> 2u))";
            int compOff = 0;
            for (int lane = 0; lane < 4; lane++)
            {
                if ((mask & (1 << lane)) == 0) continue;
                sb.AppendLine($"{ind}{binding.GlslName}.data[{wordBase} + {compOff}u] = {ReadUInt(ops[3], (byte)(1 << lane))};");
                compOff++;
            }
        }

        private void EmitLoadRaw(StringBuilder sb, string ind, DxbcOperand[] ops)
        {
            // ld_raw dest, byteOff, res (t#/u#/g#)
            var resOp = ops[2];
            string byteOff = ReadUInt(ops[1], 1);
            byte destMask = DestMask(ops[0]);
            string wordBase = $"({byteOff} >> 2u)";

            if (resOp.Type == DxbcOperandType.ThreadGroupSharedMemory)
            {
                int gSlot = GetSlot(resOp);
                EmitPerComponent(sb, ind, ops[0], destMask, lane =>
                    $"g{gSlot}[{wordBase} + {SwizzleLane(resOp, lane)}u]", isFloat: false, saturate: false);
                return;
            }

            bool isUav = resOp.Type == DxbcOperandType.UnorderedAccessView;
            var binding = _stageStorageBuffers[(GetSlot(resOp), isUav)];
            EmitPerComponent(sb, ind, ops[0], destMask, lane =>
                binding.UsesTextureBuffer
                    ? $"texelFetch({binding.GlslName}, int({wordBase} + {SwizzleLane(resOp, lane)}u)).r"
                    : $"{binding.GlslName}.data[{wordBase} + {SwizzleLane(resOp, lane)}u]",
                isFloat: false, saturate: false);
        }

        private void EmitStoreRaw(StringBuilder sb, string ind, DxbcOperand[] ops)
        {
            var dstOp = ops[0];
            string wordBase = $"({ReadUInt(ops[1], 1)} >> 2u)";
            byte mask = dstOp.WriteMask == 0 ? (byte)0xF : dstOp.WriteMask;

            if (dstOp.Type == DxbcOperandType.ThreadGroupSharedMemory)
            {
                int gSlot = GetSlot(dstOp);
                int c = 0;
                for (int lane = 0; lane < 4; lane++)
                {
                    if ((mask & (1 << lane)) == 0) continue;
                    sb.AppendLine($"{ind}g{gSlot}[{wordBase} + {c}u] = {ReadUInt(ops[2], (byte)(1 << lane))};");
                    c++;
                }
                return;
            }

            var binding = _stageStorageBuffers[(GetSlot(dstOp), true)];
            int off = 0;
            for (int lane = 0; lane < 4; lane++)
            {
                if ((mask & (1 << lane)) == 0) continue;
                sb.AppendLine($"{ind}{binding.GlslName}.data[{wordBase} + {off}u] = {ReadUInt(ops[2], (byte)(1 << lane))};");
                off++;
            }
        }

        private void EmitLoadUavTyped(StringBuilder sb, string ind, DxbcOperand[] ops, bool saturate)
        {
            int slot = GetSlot(ops[2]);
            if (_stageStorageBuffers.TryGetValue((slot, true), out var sbBind))
            {
                uint elemWords = Math.Clamp(sbBind.ElementStride / 4u, 1u, 4u);
                var retType = _uavsBySlot.TryGetValue(slot, out var uavDecl) ? uavDecl.ReturnType : DxbcReturnType.Float;
                string vec4Float;
                if (elemWords == 1u && retType is DxbcReturnType.UInt or DxbcReturnType.SInt)
                {
                    string wordIdx = ReadUInt(ops[1], 1);
                    vec4Float = $"vec4(uintBitsToFloat({sbBind.GlslName}.data[{wordIdx}]))";
                }
                else
                {
                    string elemIdx = ReadUInt(ops[1], 1);
                    string wordBase = elemWords == 1u ? elemIdx : $"({elemIdx} * {elemWords}u)";
                    string w0 = $"{sbBind.GlslName}.data[{wordBase}]";
                    string w1 = elemWords > 1u ? $"{sbBind.GlslName}.data[{wordBase} + 1u]" : "0u";
                    string w2 = elemWords > 2u ? $"{sbBind.GlslName}.data[{wordBase} + 2u]" : "0u";
                    string w3 = elemWords > 3u ? $"{sbBind.GlslName}.data[{wordBase} + 3u]" : "0u";
                    vec4Float = $"uintBitsToFloat(uvec4({w0}, {w1}, {w2}, {w3}))";
                }
                WriteFloat(sb, ind, ops[0], ApplyResourceSwizzle(vec4Float, ops[2], DestMask(ops[0])), saturate);
                return;
            }
            var img = _stageImages[slot];
            string coord = img.Dimension switch
            {
                DxbcResourceDimension.Texture1D => ReadInt(ops[1], 1),
                DxbcResourceDimension.Texture2DArray or DxbcResourceDimension.Texture3D => ReadInt(ops[1], 0x7),
                _ => ReadInt(ops[1], 0x3)
            };
            string call = $"imageLoad({img.GlslName}, {coord})";
            if (img.ReturnType == DxbcReturnType.SInt) call = $"intBitsToFloat({call})";
            else if (img.ReturnType == DxbcReturnType.UInt) call = $"uintBitsToFloat({call})";
            WriteFloat(sb, ind, ops[0], ApplyResourceSwizzle(call, ops[2], DestMask(ops[0])), saturate);
        }

        private void EmitStoreUavTyped(StringBuilder sb, string ind, DxbcOperand[] ops)
        {
            int slot = GetSlot(ops[0]);
            if (_stageStorageBuffers.TryGetValue((slot, true), out var sbBind))
            {
                uint elemWords = Math.Clamp(sbBind.ElementStride / 4u, 1u, 4u);
                string elemIdx = ReadUInt(ops[1], 1);
                if (elemWords == 1u)
                {
                    byte scalarMask = ops[0].WriteMask == 0 ? (byte)0xF : ops[0].WriteMask;
                    if ((scalarMask & 1) != 0)
                    {
                        string laneVal = ReadUInt(ops[2], 1);
                        sb.AppendLine($"{ind}{sbBind.GlslName}.data[{elemIdx}] = {laneVal};");
                    }
                    return;
                }
                string wordBase = $"({elemIdx} * {elemWords}u)";
                byte mask = ops[0].WriteMask == 0 ? (byte)0xF : ops[0].WriteMask;
                for (int lane = 0; lane < (int)elemWords; lane++)
                {
                    if ((mask & (1 << lane)) == 0) continue;
                    string laneVal = ReadUInt(ops[2], (byte)(1 << lane));
                    sb.AppendLine($"{ind}{sbBind.GlslName}.data[{wordBase} + {lane}u] = {laneVal};");
                }
                return;
            }
            var img = _stageImages[slot];
            string coord = img.Dimension switch
            {
                DxbcResourceDimension.Texture1D => ReadInt(ops[1], 1),
                DxbcResourceDimension.Texture2DArray or DxbcResourceDimension.Texture3D => ReadInt(ops[1], 0x7),
                _ => ReadInt(ops[1], 0x3)
            };
            string val = img.ReturnType switch
            {
                DxbcReturnType.SInt => ReadInt(ops[2], 0xF),
                DxbcReturnType.UInt => ReadUInt(ops[2], 0xF),
                _ => ReadFloat(ops[2], 0xF)
            };
            sb.AppendLine($"{ind}imageStore({img.GlslName}, {coord}, {val});");
        }

        private void EmitSync(StringBuilder sb, string ind, uint controls)
        {
            if ((controls & 2u) != 0) sb.AppendLine($"{ind}memoryBarrierShared();");
            if ((controls & 12u) != 0)
            {
                sb.AppendLine($"{ind}memoryBarrierBuffer();");
                sb.AppendLine($"{ind}memoryBarrierImage();");
            }
            if ((controls & 1u) != 0) sb.AppendLine($"{ind}barrier();");
        }

        private void EmitAtomic(StringBuilder sb, string ind, DxbcInstruction inst)
        {
            var ops = inst.Operands;
            if (inst.Opcode is DxbcOpcode.ImmAtomicAlloc or DxbcOpcode.ImmAtomicConsume)
            {
                var binding = _stageStorageBuffers[(GetSlot(ops[1]), true)];
                string expr = inst.Opcode == DxbcOpcode.ImmAtomicAlloc
                    ? $"atomicAdd({binding.GlslName}_cnt.count, 1u)"
                    : $"(atomicAdd({binding.GlslName}_cnt.count, 0xFFFFFFFFu) - 1u)";
                WriteUInt(sb, ind, ops[0], expr);
                return;
            }

            bool isImm = inst.Opcode >= DxbcOpcode.ImmAtomicIAdd;
            int targetIdx = isImm ? 1 : 0;
            var targetOp = ops[targetIdx];
            var addrOp = ops[targetIdx + 1];

            if (targetOp.Type == DxbcOperandType.UnorderedAccessView && _stageImages.TryGetValue(GetSlot(targetOp), out var imgBind))
            {
                string coord = imgBind.Dimension switch
                {
                    DxbcResourceDimension.Texture1D => ReadInt(addrOp, 1),
                    DxbcResourceDimension.Texture2DArray or DxbcResourceDimension.Texture3D => ReadInt(addrOp, 0x7),
                    _ => ReadInt(addrOp, 0x3)
                };
                bool isSignedImg = imgBind.ReturnType == DxbcReturnType.SInt;
                string imgFunc = inst.Opcode switch
                {
                    DxbcOpcode.AtomicIAdd or DxbcOpcode.ImmAtomicIAdd => "imageAtomicAdd",
                    DxbcOpcode.AtomicAnd or DxbcOpcode.ImmAtomicAnd => "imageAtomicAnd",
                    DxbcOpcode.AtomicOr or DxbcOpcode.ImmAtomicOr => "imageAtomicOr",
                    DxbcOpcode.AtomicXor or DxbcOpcode.ImmAtomicXor => "imageAtomicXor",
                    DxbcOpcode.AtomicUMin or DxbcOpcode.ImmAtomicUMin or DxbcOpcode.AtomicIMin or DxbcOpcode.ImmAtomicIMin => "imageAtomicMin",
                    DxbcOpcode.AtomicUMax or DxbcOpcode.ImmAtomicUMax or DxbcOpcode.AtomicIMax or DxbcOpcode.ImmAtomicIMax => "imageAtomicMax",
                    DxbcOpcode.ImmAtomicExch => "imageAtomicExchange",
                    DxbcOpcode.AtomicCmpStore or DxbcOpcode.ImmAtomicCmpExch => "imageAtomicCompSwap",
                    _ => throw new NotSupportedException($"Unsupported atomic opcode {inst.Opcode}.")
                };
                string arg0 = isSignedImg ? ReadInt(ops[targetIdx + 2], 1) : ReadUInt(ops[targetIdx + 2], 1);
                string imgCall = imgFunc == "imageAtomicCompSwap"
                    ? $"imageAtomicCompSwap({imgBind.GlslName}, {coord}, {arg0}, {(isSignedImg ? ReadInt(ops[targetIdx + 3], 1) : ReadUInt(ops[targetIdx + 3], 1))})"
                    : $"{imgFunc}({imgBind.GlslName}, {coord}, {arg0})";
                if (isImm && ops[0].Type != DxbcOperandType.Null)
                {
                    if (isSignedImg) WriteInt(sb, ind, ops[0], imgCall);
                    else WriteUInt(sb, ind, ops[0], imgCall);
                }
                else
                {
                    sb.AppendLine($"{ind}{imgCall};");
                }
                return;
            }

            if (inst.Opcode is DxbcOpcode.AtomicIMin or DxbcOpcode.ImmAtomicIMin or DxbcOpcode.AtomicIMax or DxbcOpcode.ImmAtomicIMax)
            {
                // TGSM and SSBO backing arrays are uint[]; perform signed min/max via an atomicCompSwap CAS loop
                // so GLSL does not dispatch the unsigned atomicMin/atomicMax overload.
                var (arrayExpr, indexExpr) = BuildAtomicTargetParts(targetOp, addrOp);
                string cmpFunc = inst.Opcode is DxbcOpcode.AtomicIMin or DxbcOpcode.ImmAtomicIMin ? "min" : "max";
                string valExpr = ReadUInt(ops[targetIdx + 2], 1);
                string innerInd = ind + "    ";
                sb.AppendLine($"{ind}{{");
                sb.AppendLine($"{innerInd}uint dxbc_a_idx = {indexExpr};");
                sb.AppendLine($"{innerInd}int dxbc_a_val = int({valExpr});");
                sb.AppendLine($"{innerInd}uint dxbc_a_old = {arrayExpr}[dxbc_a_idx];");
                sb.AppendLine($"{innerInd}while (true) {{");
                sb.AppendLine($"{innerInd}    uint dxbc_a_new = uint({cmpFunc}(int(dxbc_a_old), dxbc_a_val));");
                sb.AppendLine($"{innerInd}    uint dxbc_a_prev = atomicCompSwap({arrayExpr}[dxbc_a_idx], dxbc_a_old, dxbc_a_new);");
                sb.AppendLine($"{innerInd}    if (dxbc_a_prev == dxbc_a_old) break;");
                sb.AppendLine($"{innerInd}    dxbc_a_old = dxbc_a_prev;");
                sb.AppendLine($"{innerInd}}}");
                if (isImm && ops[0].Type != DxbcOperandType.Null)
                {
                    WriteUInt(sb, innerInd, ops[0], "dxbc_a_old");
                }
                sb.AppendLine($"{ind}}}");
                return;
            }

            string targetRef = BuildAtomicTargetRef(targetOp, addrOp);

            string func = inst.Opcode switch
            {
                DxbcOpcode.AtomicIAdd or DxbcOpcode.ImmAtomicIAdd => "atomicAdd",
                DxbcOpcode.AtomicAnd or DxbcOpcode.ImmAtomicAnd => "atomicAnd",
                DxbcOpcode.AtomicOr or DxbcOpcode.ImmAtomicOr => "atomicOr",
                DxbcOpcode.AtomicXor or DxbcOpcode.ImmAtomicXor => "atomicXor",
                DxbcOpcode.AtomicUMin or DxbcOpcode.ImmAtomicUMin => "atomicMin",
                DxbcOpcode.AtomicUMax or DxbcOpcode.ImmAtomicUMax => "atomicMax",
                DxbcOpcode.ImmAtomicExch => "atomicExchange",
                DxbcOpcode.AtomicCmpStore or DxbcOpcode.ImmAtomicCmpExch => "atomicCompSwap",
                _ => throw new NotSupportedException($"Unsupported atomic opcode {inst.Opcode}.")
            };

            string call;
            if (func == "atomicCompSwap")
            {
                call = $"atomicCompSwap({targetRef}, {ReadUInt(ops[targetIdx + 2], 1)}, {ReadUInt(ops[targetIdx + 3], 1)})";
            }
            else
            {
                call = $"{func}({targetRef}, {ReadUInt(ops[targetIdx + 2], 1)})";
            }

            if (isImm && ops[0].Type != DxbcOperandType.Null)
            {
                WriteUInt(sb, ind, ops[0], call);
            }
            else
            {
                sb.AppendLine($"{ind}{call};");
            }
        }

        private string BuildAtomicTargetRef(DxbcOperand targetOp, DxbcOperand addrOp)
        {
            var (arrayExpr, indexExpr) = BuildAtomicTargetParts(targetOp, addrOp);
            return $"{arrayExpr}[{indexExpr}]";
        }

        private (string ArrayExpr, string IndexExpr) BuildAtomicTargetParts(DxbcOperand targetOp, DxbcOperand addrOp)
        {
            if (targetOp.Type == DxbcOperandType.ThreadGroupSharedMemory)
            {
                int gSlot = GetSlot(targetOp);
                var g = _tgsmsBySlot[gSlot];
                if (g.IsStructured)
                {
                    uint sw = Math.Max(1u, g.Stride / 4u);
                    return ($"g{gSlot}", $"{ReadUInt(addrOp, 1)} * {sw}u + ({ReadUInt(addrOp, 2)} >> 2u)");
                }
                return ($"g{gSlot}", $"{ReadUInt(addrOp, 1)} >> 2u");
            }

            var binding = _stageStorageBuffers[(GetSlot(targetOp), true)];
            var uavDecl = _uavsBySlot[binding.DxbcSlot];
            if (uavDecl.Dimension == DxbcResourceDimension.StructuredBuffer)
            {
                uint sw = Math.Max(1u, binding.ElementStride / 4u);
                return ($"{binding.GlslName}.data", $"{ReadUInt(addrOp, 1)} * {sw}u + ({ReadUInt(addrOp, 2)} >> 2u)");
            }
            if (uavDecl.Dimension == DxbcResourceDimension.Buffer)
            {
                return ($"{binding.GlslName}.data", ReadUInt(addrOp, 1));
            }
            return ($"{binding.GlslName}.data", $"{ReadUInt(addrOp, 1)} >> 2u");
        }

        private void EmitBinaryFloat(StringBuilder sb, string ind, DxbcOperand[] ops, string opSym, bool saturate)
        {
            byte m = DestMask(ops[0]);
            WriteFloat(sb, ind, ops[0], $"({ReadFloat(ops[1], m)} {opSym} {ReadFloat(ops[2], m)})", saturate);
        }

        private void EmitUnaryFloatFunc(StringBuilder sb, string ind, DxbcOperand[] ops, string func, bool saturate)
        {
            byte m = DestMask(ops[0]);
            WriteFloat(sb, ind, ops[0], $"{func}({ReadFloat(ops[1], m)})", saturate);
        }

        private void EmitDot(StringBuilder sb, string ind, DxbcOperand[] ops, byte srcMask, bool saturate)
        {
            byte dm = DestMask(ops[0]);
            int n = PopCount(dm);
            string dot = $"dot({ReadFloat(ops[1], srcMask)}, {ReadFloat(ops[2], srcMask)})";
            string expr = n == 1 ? dot : $"vec{n}({dot})";
            WriteFloat(sb, ind, ops[0], expr, saturate);
        }

        private void EmitCompareFloat(StringBuilder sb, string ind, DxbcOperand[] ops, string scalarOp, string vecFunc)
        {
            byte m = DestMask(ops[0]);
            int n = PopCount(m);
            string a = ReadFloat(ops[1], m);
            string b = ReadFloat(ops[2], m);
            string expr = n == 1
                ? $"(({a} {scalarOp} {b}) ? 0xFFFFFFFFu : 0u)"
                : $"(uvec{n}({vecFunc}({a}, {b})) * 0xFFFFFFFFu)";
            WriteUInt(sb, ind, ops[0], expr);
        }

        private void EmitCompareInt(StringBuilder sb, string ind, DxbcOperand[] ops, string scalarOp, string vecFunc, bool signed)
        {
            byte m = DestMask(ops[0]);
            int n = PopCount(m);
            string a = signed ? ReadInt(ops[1], m) : ReadUInt(ops[1], m);
            string b = signed ? ReadInt(ops[2], m) : ReadUInt(ops[2], m);
            string expr = n == 1
                ? $"(({a} {scalarOp} {b}) ? 0xFFFFFFFFu : 0u)"
                : $"(uvec{n}({vecFunc}({a}, {b})) * 0xFFFFFFFFu)";
            WriteUInt(sb, ind, ops[0], expr);
        }

        private void EmitPerComponent(StringBuilder sb, string ind, DxbcOperand dst, byte mask, Func<int, string> laneExpr, bool isFloat, bool saturate)
        {
            for (int lane = 0; lane < 4; lane++)
            {
                if ((mask & (1 << lane)) == 0) continue;
                byte singleMask = (byte)(1 << lane);
                string expr = laneExpr(lane);
                if (isFloat) WriteFloat(sb, ind, dst with { WriteMask = singleMask }, expr, saturate);
                else WriteUInt(sb, ind, dst with { WriteMask = singleMask }, expr);
            }
        }

        private string ConditionExpr(DxbcOperand op, bool testNonZero)
        {
            string u = ReadUInt(op, 1);
            return testNonZero ? $"({u} != 0u)" : $"({u} == 0u)";
        }

        private string ResolveCoverageMaskScalar(DxbcOperand dst, string expr)
        {
            if (_program.Stage != DxbcShaderStage.Pixel)
            {
                throw new NotSupportedException($"DXBC OutputCoverageMask (SV_Coverage) is only supported in Pixel stage (got {_program.Stage}).");
            }
            return PopCount(DestMask(dst)) == 1 ? expr : $"({expr}).x";
        }

        private void WriteFloat(StringBuilder sb, string ind, DxbcOperand dst, string expr, bool saturate)
        {
            if (dst.Type == DxbcOperandType.Null) return;
            if (dst.Type == DxbcOperandType.OutputCoverageMask)
            {
                sb.AppendLine($"{ind}gl_SampleMask[0] = int(floatBitsToUint({ResolveCoverageMaskScalar(dst, expr)}));");
                return;
            }
            if (saturate)
            {
                int satN = PopCount(DestMask(dst));
                string satTy = FloatType(satN);
                string satVar = $"dxbc_sat_{sb.Length}";
                sb.AppendLine($"{ind}{satTy} {satVar} = {expr};");
                string noNan = satN == 1 ? $"(isnan({satVar}) ? 0.0 : {satVar})" : $"mix({satVar}, {satTy}(0.0), isnan({satVar}))";
                expr = $"clamp({noNan}, 0.0, 1.0)";
            }

            if (dst.Type is DxbcOperandType.OutputDepth or DxbcOperandType.OutputDepthGreaterEqual or DxbcOperandType.OutputDepthLessEqual)
            {
                sb.AppendLine($"{ind}dxbc_oDepth = {expr};");
                return;
            }

            string lhs = FormatDest(dst, out string maskSwizzle);
            sb.AppendLine(maskSwizzle.Length == 4 ? $"{ind}{lhs} = {expr};" : $"{ind}{lhs}.{maskSwizzle} = {expr};");
        }

        private void WriteInt(StringBuilder sb, string ind, DxbcOperand dst, string expr)
        {
            if (dst.Type == DxbcOperandType.Null) return;
            if (dst.Type == DxbcOperandType.OutputCoverageMask)
            {
                sb.AppendLine($"{ind}gl_SampleMask[0] = {ResolveCoverageMaskScalar(dst, expr)};");
                return;
            }
            WriteFloat(sb, ind, dst, $"intBitsToFloat({expr})", saturate: false);
        }

        private void WriteUInt(StringBuilder sb, string ind, DxbcOperand dst, string expr)
        {
            if (dst.Type == DxbcOperandType.Null) return;
            if (dst.Type == DxbcOperandType.OutputCoverageMask)
            {
                sb.AppendLine($"{ind}gl_SampleMask[0] = int({ResolveCoverageMaskScalar(dst, expr)});");
                return;
            }
            WriteFloat(sb, ind, dst, $"uintBitsToFloat({expr})", saturate: false);
        }

        private string FormatDest(DxbcOperand dst, out string maskSwizzle)
        {
            byte m = DestMask(dst);
            maskSwizzle = MaskToSwizzle(m);
            return dst.Type switch
            {
                DxbcOperandType.Temp => $"r{dst.Indices[0].Immediate}",
                DxbcOperandType.IndexableTemp => $"x{dst.Indices[0].Immediate}[{FormatIndex(dst.Indices[1])}]",
                DxbcOperandType.Output => _program.Stage == DxbcShaderStage.Hull && _inHullPatchPhase
                    ? FormatPatchOutputReg(dst) : $"o{dst.Indices[0].Immediate}",
                DxbcOperandType.OutputControlPoint => $"o{dst.Indices[1].Immediate}",
                _ => throw new NotSupportedException($"Unsupported DXBC destination operand {dst.Type}.")
            };
        }

        private string ReadFloat(DxbcOperand op, byte laneMask)
        {
            int count = PopCount(laneMask);
            string baseExpr;

            if (op.Type == DxbcOperandType.Immediate32)
            {
                baseExpr = FormatImmediateFloat(op, laneMask);
            }
            else if (IsNativeUintOperand(op.Type))
            {
                baseExpr = $"uintBitsToFloat({ReadRawUintVector(op, laneMask)})";
            }
            else
            {
                string vec4 = FormatFloat4Source(op);
                string swiz = BuildSourceSwizzle(op, laneMask);
                baseExpr = swiz.Length == 4 && swiz == "xyzw" ? vec4 : $"{vec4}.{swiz}";
            }

            if (op.Absolute) baseExpr = $"abs({baseExpr})";
            if (op.Negate) baseExpr = $"(-({baseExpr}))";
            return baseExpr;
        }

        private string ReadInt(DxbcOperand op, byte laneMask)
        {
            if (op.Type == DxbcOperandType.Immediate32)
            {
                return FormatImmediateInt(op, laneMask, op.Negate, op.Absolute);
            }

            string expr = IsNativeUintOperand(op.Type)
                ? $"{IntType(PopCount(laneMask))}({ReadRawUintVector(op, laneMask)})"
                : $"floatBitsToInt({ReadFloatNoMod(op, laneMask)})";
            if (op.Absolute) expr = $"abs({expr})";
            if (op.Negate) expr = $"(-({expr}))";
            return expr;
        }

        private string ReadUInt(DxbcOperand op, byte laneMask)
        {
            if (op.Type == DxbcOperandType.Immediate32)
            {
                return FormatImmediateUInt(op, laneMask);
            }

            return IsNativeUintOperand(op.Type)
                ? ReadRawUintVector(op, laneMask)
                : $"floatBitsToUint({ReadFloatNoMod(op, laneMask)})";
        }

        private string ReadFloatNoMod(DxbcOperand op, byte laneMask)
        {
            string vec4 = FormatFloat4Source(op);
            string swiz = BuildSourceSwizzle(op, laneMask);
            return swiz == "xyzw" ? vec4 : $"{vec4}.{swiz}";
        }

        private string FormatFloat4Source(DxbcOperand op) => op.Type switch
        {
            DxbcOperandType.Temp => $"r{op.Indices[0].Immediate}",
            DxbcOperandType.IndexableTemp => $"x{op.Indices[0].Immediate}[{FormatIndex(op.Indices[1])}]",
            DxbcOperandType.ConstantBuffer => $"{_stageUbos[(int)op.Indices[0].Immediate].GlslBlockName}_buf.data[{FormatIndex(op.Indices[1])}]",
            DxbcOperandType.ImmediateConstantBuffer => $"dxbc_icb[{FormatIndex(op.Indices[0])}]",
            DxbcOperandType.Input => FormatInputSource(op),
            DxbcOperandType.InputControlPoint => FormatIndexedInputSource(op),
            DxbcOperandType.InputPatchConstant => FormatPatchConstantInput(op),
            DxbcOperandType.InputDomainPoint => "vec4(gl_TessCoord, 0.0)",
            DxbcOperandType.Output => _program.Stage == DxbcShaderStage.Hull && _inHullPatchPhase
                ? FormatPatchOutputReg(op) : $"o{op.Indices[0].Immediate}",
            DxbcOperandType.OutputControlPoint => FormatHullOutputControlPointSource(op),
            _ => throw new NotSupportedException($"Unsupported DXBC float source operand {op.Type}.")
        };

        private string FormatInputSource(DxbcOperand op)
        {
            if (_program.Stage == DxbcShaderStage.Geometry && op.Indices.Length >= 2)
            {
                return FormatIndexedInputSource(op);
            }
            uint reg = op.Indices.Length > 0 ? op.Indices[0].Immediate : 0;
            return $"v{reg}";
        }

        private string FormatIndexedInputSource(DxbcOperand op)
        {
            string vIdx = FormatIndex(op.Indices[0]);
            uint reg = op.Indices[1].Immediate;
            if (_producerInterface != null)
            {
                if (_producerInterface.PositionRegister == reg)
                {
                    return $"gl_in[{vIdx}].gl_Position";
                }
                if (_producerInterface.ByRegister.TryGetValue(reg, out var slot))
                {
                    return $"{slot.GlslName}[{vIdx}]";
                }
            }
            return "vec4(0.0)";
        }

        private string FormatHullOutputControlPointSource(DxbcOperand op)
        {
            string cpIdx = FormatIndex(op.Indices[0]);
            uint reg = op.Indices[1].Immediate;
            if (_outputInterface != null)
            {
                if (_outputInterface.PositionRegister == reg)
                {
                    return $"gl_out[{cpIdx}].gl_Position";
                }
                if (_outputInterface.ByRegister.TryGetValue(reg, out var slot))
                {
                    return $"{slot.GlslName}[{cpIdx}]";
                }
            }
            return "vec4(0.0)";
        }

        private string FormatPatchOutputReg(DxbcOperand op) =>
            _usePatchOutputArray
                ? $"opc_arr[{FormatIndex(op.Indices[0])}]"
                : $"opc{op.Indices[0].Immediate}";

        private string FormatPatchConstantInput(DxbcOperand op)
        {
            uint reg = op.Indices[0].Immediate;
            if (_program.Stage == DxbcShaderStage.Hull && _inHullPatchPhase)
            {
                return FormatPatchOutputReg(op);
            }
            if (_producerPatchInterface != null && _producerPatchInterface.ByRegister.TryGetValue(reg, out var patchSlot))
            {
                return patchSlot.GlslName;
            }
            return "vec4(0.0)";
        }

        private static bool IsNativeUintOperand(DxbcOperandType type) => type is
            DxbcOperandType.InputThreadId or DxbcOperandType.InputThreadGroupId or DxbcOperandType.InputThreadIdInGroup
            or DxbcOperandType.InputThreadIdInGroupFlattened or DxbcOperandType.OutputControlPointId
            or DxbcOperandType.InputPrimitiveId or DxbcOperandType.InputGsInstanceId
            or DxbcOperandType.InputForkInstanceId or DxbcOperandType.InputJoinInstanceId
            or DxbcOperandType.InputCoverageMask;

        private string ReadRawUintVector(DxbcOperand op, byte laneMask)
        {
            string vec4 = op.Type switch
            {
                DxbcOperandType.InputThreadId => "uvec4(gl_GlobalInvocationID, 0u)",
                DxbcOperandType.InputThreadGroupId => "uvec4(gl_WorkGroupID, 0u)",
                DxbcOperandType.InputThreadIdInGroup => "uvec4(gl_LocalInvocationID, 0u)",
                DxbcOperandType.InputThreadIdInGroupFlattened => "uvec4(gl_LocalInvocationIndex)",
                DxbcOperandType.OutputControlPointId => "uvec4(uint(gl_InvocationID))",
                DxbcOperandType.InputPrimitiveId => "uvec4(uint(gl_PrimitiveID))",
                DxbcOperandType.InputGsInstanceId => "uvec4(uint(gl_InvocationID))",
                DxbcOperandType.InputForkInstanceId or DxbcOperandType.InputJoinInstanceId => "uvec4(dxbc_phase_inst)",
                DxbcOperandType.InputCoverageMask => "uvec4(uint(gl_SampleMaskIn[0]))",
                _ => "uvec4(0u)"
            };
            string swiz = BuildSourceSwizzle(op, laneMask);
            return swiz == "xyzw" ? vec4 : $"{vec4}.{swiz}";
        }

        private string FormatIndex(DxbcOperandIndex idx)
        {
            if (!idx.IsRelative || idx.Relative == null)
            {
                return idx.Immediate.ToString(CultureInfo.InvariantCulture);
            }

            string rel = ReadInt(idx.Relative, 1);
            return idx.Immediate == 0 ? rel : $"({rel} + {(int)idx.Immediate})";
        }

        private static string FormatImmediateFloat(DxbcOperand op, byte laneMask)
        {
            int n = PopCount(laneMask);
            if (n == 1)
            {
                int lane = FirstMaskBit(laneMask);
                uint bits = op.ImmediateValues.Length == 1 ? op.ImmediateValues[0] : op.ImmediateValues[Math.Min(lane, op.ImmediateValues.Length - 1)];
                return FormatFloatBits(bits);
            }

            var sb = new StringBuilder();
            sb.Append($"vec{n}(");
            bool first = true;
            for (int lane = 0; lane < 4; lane++)
            {
                if ((laneMask & (1 << lane)) == 0) continue;
                if (!first) sb.Append(", ");
                first = false;
                uint bits = op.ImmediateValues.Length == 1 ? op.ImmediateValues[0] : op.ImmediateValues[Math.Min(lane, op.ImmediateValues.Length - 1)];
                sb.Append(FormatFloatBits(bits));
            }
            sb.Append(')');
            return sb.ToString();
        }

        private static string FormatImmediateInt(DxbcOperand op, byte laneMask, bool neg, bool abs)
        {
            int n = PopCount(laneMask);
            if (n == 1)
            {
                int lane = FirstMaskBit(laneMask);
                uint bits = op.ImmediateValues.Length == 1 ? op.ImmediateValues[0] : op.ImmediateValues[Math.Min(lane, op.ImmediateValues.Length - 1)];
                int val = unchecked((int)bits);
                if (abs && val != int.MinValue) val = Math.Abs(val);
                if (neg) val = unchecked(-val);
                return val == int.MinValue ? "(-2147483647 - 1)" : val.ToString(CultureInfo.InvariantCulture);
            }

            var sb = new StringBuilder();
            sb.Append($"ivec{n}(");
            bool first = true;
            for (int lane = 0; lane < 4; lane++)
            {
                if ((laneMask & (1 << lane)) == 0) continue;
                if (!first) sb.Append(", ");
                first = false;
                uint bits = op.ImmediateValues.Length == 1 ? op.ImmediateValues[0] : op.ImmediateValues[Math.Min(lane, op.ImmediateValues.Length - 1)];
                int val = unchecked((int)bits);
                if (abs && val != int.MinValue) val = Math.Abs(val);
                if (neg) val = unchecked(-val);
                sb.Append(val == int.MinValue ? "(-2147483647 - 1)" : val.ToString(CultureInfo.InvariantCulture));
            }
            sb.Append(')');
            return sb.ToString();
        }

        private static string FormatImmediateUInt(DxbcOperand op, byte laneMask)
        {
            int n = PopCount(laneMask);
            if (n == 1)
            {
                int lane = FirstMaskBit(laneMask);
                uint bits = op.ImmediateValues.Length == 1 ? op.ImmediateValues[0] : op.ImmediateValues[Math.Min(lane, op.ImmediateValues.Length - 1)];
                return $"0x{bits:X}u";
            }

            var sb = new StringBuilder();
            sb.Append($"uvec{n}(");
            bool first = true;
            for (int lane = 0; lane < 4; lane++)
            {
                if ((laneMask & (1 << lane)) == 0) continue;
                if (!first) sb.Append(", ");
                first = false;
                uint bits = op.ImmediateValues.Length == 1 ? op.ImmediateValues[0] : op.ImmediateValues[Math.Min(lane, op.ImmediateValues.Length - 1)];
                sb.Append($"0x{bits:X}u");
            }
            sb.Append(')');
            return sb.ToString();
        }

        private static string FormatFloatBits(uint bits)
        {
            if (bits == 0u) return "0.0";
            if (bits == 0x80000000u) return "-0.0";
            float f = BitConverter.UInt32BitsToSingle(bits);
            uint exp = (bits >> 23) & 0xFFu;
            if (!float.IsFinite(f) || exp == 0u)
            {
                return $"uintBitsToFloat(0x{bits:X}u)";
            }

            string s = f.ToString("G9", CultureInfo.InvariantCulture);
            if (!s.Contains('.') && !s.Contains('E') && !s.Contains('e'))
            {
                s += ".0";
            }
            return s;
        }

        private static string BuildSourceSwizzle(DxbcOperand op, byte laneMask)
        {
            var sb = new StringBuilder(4);
            for (int lane = 0; lane < 4; lane++)
            {
                if ((laneMask & (1 << lane)) == 0) continue;
                int srcComp = SwizzleLane(op, lane);
                sb.Append(CompChar(srcComp));
            }
            return sb.ToString();
        }

        private static int SwizzleLane(DxbcOperand op, int lane)
        {
            if (op.ComponentCount == 1) return 0;
            return op.SelectionMode switch
            {
                DxbcOperandSelectionMode.Swizzle => lane switch { 0 => op.SwizzleX, 1 => op.SwizzleY, 2 => op.SwizzleZ, _ => op.SwizzleW },
                DxbcOperandSelectionMode.Select1 => op.SwizzleX,
                _ => lane
            };
        }

        private static string ApplyResourceSwizzle(string expr, DxbcOperand resOp, byte destMask)
        {
            string swiz = BuildSourceSwizzle(resOp, destMask);
            return swiz == "xyzw" ? expr : $"({expr}).{swiz}";
        }

        private static string ApplyMask(string expr, byte destMask)
        {
            string swiz = MaskToSwizzle(destMask);
            return swiz == "xyzw" ? expr : $"({expr}).{swiz}";
        }

        private static VaryingSlot? FindProducerSlot(StageInterfaceMap producer, DxbcSignatureElement input) =>
            FindProducerSlotWithMask(producer, input).Slot;

        private static (VaryingSlot? Slot, byte SourceMask, bool UsedRegisterFallback) FindProducerSlotWithMask(StageInterfaceMap producer, DxbcSignatureElement input)
        {
            var key = (input.SemanticName.ToUpperInvariant(), input.SemanticIndex);
            if (producer.BySemantic.TryGetValue(key, out var matches) && matches.Count > 0)
            {
                return (matches[0].Slot, matches[0].Element.Mask, false);
            }
            if (producer.ByRegister.TryGetValue(input.Register, out var byReg))
            {
                return (byReg, input.Mask, true);
            }
            return (null, input.Mask, false);
        }

        private static int GetSlot(DxbcOperand op) => op.Indices.Length > 0 ? (int)op.Indices[0].Immediate : 0;

        private static byte DestMask(DxbcOperand dst) => dst.ComponentCount == 1 ? (byte)1 : (dst.WriteMask == 0 ? (byte)0xF : dst.WriteMask);

        private static int PopCount(byte mask) => System.Numerics.BitOperations.PopCount(mask);

        private static int FirstMaskBit(byte mask)
        {
            for (int i = 0; i < 4; i++)
            {
                if ((mask & (1 << i)) != 0) return i;
            }
            return 0;
        }

        private static int MaskToHighestComponent(byte mask)
        {
            for (int i = 3; i >= 0; i--)
            {
                if ((mask & (1 << i)) != 0) return i + 1;
            }
            return 4;
        }

        private static string MaskToSwizzle(byte mask)
        {
            var sb = new StringBuilder(4);
            if ((mask & 1) != 0) sb.Append('x');
            if ((mask & 2) != 0) sb.Append('y');
            if ((mask & 4) != 0) sb.Append('z');
            if ((mask & 8) != 0) sb.Append('w');
            return sb.Length == 0 ? "xyzw" : sb.ToString();
        }

        private static string CompChar(int c) => c switch { 0 => "x", 1 => "y", 2 => "z", _ => "w" };
        private static string FloatType(int n) => n == 1 ? "float" : $"vec{n}";
        private static string IntType(int n) => n == 1 ? "int" : $"ivec{n}";
        private static string UIntType(int n) => n == 1 ? "uint" : $"uvec{n}";

        private static int CoordCount(DxbcResourceDimension dim) => dim switch
        {
            DxbcResourceDimension.Texture1D => 1,
            DxbcResourceDimension.Texture2D or DxbcResourceDimension.Texture1DArray or DxbcResourceDimension.Texture2DMultisample => 2,
            DxbcResourceDimension.Texture3D or DxbcResourceDimension.TextureCube or DxbcResourceDimension.Texture2DArray or DxbcResourceDimension.Texture2DMultisampleArray => 3,
            DxbcResourceDimension.TextureCubeArray => 4,
            _ => 2
        };

        private static int GradCount(DxbcResourceDimension dim) => dim switch
        {
            DxbcResourceDimension.Texture1D or DxbcResourceDimension.Texture1DArray => 1,
            DxbcResourceDimension.Texture3D or DxbcResourceDimension.TextureCube or DxbcResourceDimension.TextureCubeArray => 3,
            _ => 2
        };

        private static string OffsetExpr(DxbcResourceDimension dim, int u, int v, int w) => dim switch
        {
            DxbcResourceDimension.Texture1D or DxbcResourceDimension.Texture1DArray => u.ToString(CultureInfo.InvariantCulture),
            DxbcResourceDimension.Texture3D => $"ivec3({u}, {v}, {w})",
            _ => $"ivec2({u}, {v})"
        };
    }
}
