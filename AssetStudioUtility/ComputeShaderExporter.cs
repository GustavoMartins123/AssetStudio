#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace AssetStudio
{
    public sealed record ComputeShaderExportOptions
    {
        public bool IncludeDisassemblyComments { get; init; } = false;
        public bool IncludeDiagnosticsComments { get; init; } = true;
        public bool EmitOnlyRenderersPragma { get; init; } = false;
        public bool EmitAllVariantsDisassembly { get; init; } = false;
        public ComputeShaderRenderer? PreferredRenderer { get; init; } = null;
        public string NewLine { get; init; } = "\n";

        public static ComputeShaderExportOptions Default { get; } = new();
    }

    public sealed record ComputeShaderMetaOptions
    {
        public int PreprocessorOverride { get; init; } = 0;
        public bool IncludePreprocessorOverride { get; init; } = true;
        public bool ForceShaderIncludeImporter { get; init; } = false;
        public string UserData { get; init; } = string.Empty;
        public string AssetBundleName { get; init; } = string.Empty;
        public string AssetBundleVariant { get; init; } = string.Empty;
        public string NewLine { get; init; } = "\n";

        public static ComputeShaderMetaOptions Default { get; } = new();
    }

    public static class ComputeShaderExporter
    {
        private static readonly ComputeShaderRenderer[] PreferredVariantOrder =
        [
            ComputeShaderRenderer.Direct3D11,
            ComputeShaderRenderer.Direct3D12,
            ComputeShaderRenderer.Vulkan,
            ComputeShaderRenderer.WebGpu,
            ComputeShaderRenderer.OpenGLCore,
            ComputeShaderRenderer.Metal,
            ComputeShaderRenderer.OpenGLES30
        ];

        public static string ReconstructComputeShader(
            ComputeShaderInspectionReport report,
            ComputeShaderExportOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(report);
            using var writer = new StringWriter(CultureInfo.InvariantCulture);
            WriteReconstructedComputeShader(writer, report, options, cancellationToken);
            return writer.ToString();
        }

        public static void WriteReconstructedComputeShader(
            TextWriter writer,
            ComputeShaderInspectionReport report,
            ComputeShaderExportOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(writer);
            ArgumentNullException.ThrowIfNull(report);
            cancellationToken.ThrowIfCancellationRequested();

            var opts = options ?? ComputeShaderExportOptions.Default;
            string nl = string.IsNullOrEmpty(opts.NewLine) ? "\n" : opts.NewLine;

            WriteProvenanceHeader(writer, report, opts, nl);

            if (!report.Success)
            {
                WriteLine(writer, "// Structural reconstruction skipped because the ComputeShader payload failed to parse.", nl);
                return;
            }

            if (report.IsIncludeOnly)
            {
                WriteLine(writer, "// This ComputeShader asset contains zero compiled variants (include-only or stripped asset).", nl);
                return;
            }

            var selectedVariant = SelectPrimaryVariant(report, opts.PreferredRenderer);
            if (selectedVariant == null)
            {
                WriteLine(writer, "// No compiled variants available for reconstruction.", nl);
                return;
            }

            WriteLine(writer, $"// Selected Variant: {ComputeShaderInspector.GetRendererDisplayName(selectedVariant.TargetRenderer)} (targetLevel={selectedVariant.TargetLevel}, kernels={selectedVariant.KernelParents.Count}, constantBuffers={selectedVariant.ConstantBuffers.Count})", nl);
            WriteLine(writer, string.Empty, nl);

            // Emit #pragma kernel directives without inline comments.
            var kernelNames = new List<string>(selectedVariant.KernelParents.Count);
            var declaredKernels = new HashSet<string>(StringComparer.Ordinal);
            foreach (var parent in selectedVariant.KernelParents)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string safeName = SanitizeHlslIdentifier(parent.Name, "CSMain");
                if (declaredKernels.Add(safeName))
                {
                    kernelNames.Add(safeName);
                    WriteLine(writer, $"#pragma kernel {safeName}", nl);
                }
            }

            // Emit keyword pragmas.
            var globalKeywords = new SortedSet<string>(StringComparer.Ordinal);
            var localKeywords = new SortedSet<string>(StringComparer.Ordinal);
            var dynamicKeywords = new SortedSet<string>(StringComparer.Ordinal);
            long combinedRequirements = 0L;

            foreach (var parent in selectedVariant.KernelParents)
            {
                foreach (var kw in parent.GlobalKeywords)
                {
                    if (IsValidKeyword(kw)) globalKeywords.Add(kw);
                }
                foreach (var kw in parent.ValidKeywords)
                {
                    if (IsValidKeyword(kw)) globalKeywords.Add(kw);
                }
                foreach (var kw in parent.LocalKeywords)
                {
                    if (IsValidKeyword(kw)) localKeywords.Add(kw);
                }
                foreach (var kw in parent.DynamicKeywords)
                {
                    if (IsValidKeyword(kw)) dynamicKeywords.Add(kw);
                }
                foreach (var uv in parent.UniqueVariants)
                {
                    combinedRequirements |= uv.Requirements;
                }
            }

            foreach (var kw in globalKeywords)
            {
                WriteLine(writer, $"#pragma multi_compile _ {kw}", nl);
            }
            foreach (var kw in localKeywords)
            {
                WriteLine(writer, $"#pragma multi_compile_local _ {kw}", nl);
            }
            foreach (var kw in dynamicKeywords)
            {
                WriteLine(writer, $"#pragma dynamic_branch _ {kw}", nl);
            }

            // Emit optional #pragma only_renderers and #pragma require directives.
            if (opts.EmitOnlyRenderersPragma)
            {
                var pragmaRenderers = report.Variants
                    .Select(static v => TryMapRendererToPragmaToken(v.TargetRenderer))
                    .Where(static t => !string.IsNullOrEmpty(t))
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
                if (pragmaRenderers.Length > 0)
                {
                    WriteLine(writer, $"#pragma only_renderers {string.Join(" ", pragmaRenderers)}", nl);
                }
            }

            var requireTokens = DecodeSafePragmaRequireTokens(combinedRequirements);
            if (requireTokens.Count > 0)
            {
                WriteLine(writer, $"#pragma require {string.Join(" ", requireTokens)}", nl);
            }
            if (combinedRequirements != 0L)
            {
                WriteLine(writer, $"// ShaderRequirements bitmask: 0x{combinedRequirements:X}", nl);
            }

            WriteLine(writer, string.Empty, nl);

            // Emit constant buffers and $Globals uniforms.
            var declaredGlobalIdentifiers = new HashSet<string>(StringComparer.Ordinal);
            WriteConstantBuffers(writer, selectedVariant, declaredGlobalIdentifiers, nl, cancellationToken);

            // Emit resource bindings (textures, samplers, SRVs, and UAVs).
            WriteResourceDeclarations(writer, selectedVariant, declaredGlobalIdentifiers, nl, cancellationToken);

            // Emit kernel stub functions.
            var emittedFunctions = new HashSet<string>(StringComparer.Ordinal);
            foreach (var parent in selectedVariant.KernelParents)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string safeName = SanitizeHlslIdentifier(parent.Name, "CSMain");
                if (!emittedFunctions.Add(safeName))
                {
                    continue;
                }

                var primary = parent.UniqueVariants.Count > 0 ? parent.UniqueVariants[0] : null;
                uint tx = primary?.ThreadGroupSizeX ?? 0u;
                uint ty = primary?.ThreadGroupSizeY ?? 0u;
                uint tz = primary?.ThreadGroupSizeZ ?? 0u;
                bool defaultedThreads = tx == 0u || ty == 0u || tz == 0u;
                if (defaultedThreads)
                {
                    tx = tx == 0u ? 1u : tx;
                    ty = ty == 0u ? 1u : ty;
                    tz = tz == 0u ? 1u : tz;
                }

                if (parent.UniqueVariants.Count > 1 || parent.VariantAliases.Count > 1)
                {
                    WriteLine(writer, $"// Kernel '{parent.Name}': {parent.UniqueVariants.Count} unique variant(s), {parent.VariantAliases.Count} keyword alias(es).", nl);
                }
                if (defaultedThreads)
                {
                    WriteLine(writer, "// Note: Serialized threadGroupSize contained zero component(s); defaulted to >= 1 for valid HLSL.", nl);
                }

                WriteLine(writer, $"[numthreads({tx.ToString(CultureInfo.InvariantCulture)}, {ty.ToString(CultureInfo.InvariantCulture)}, {tz.ToString(CultureInfo.InvariantCulture)})]", nl);
                WriteLine(writer, $"void {safeName}(uint3 id : SV_DispatchThreadID)", nl);
                WriteLine(writer, "{", nl);
                WriteLine(writer, "    // Structural stub — inspect disassembly for compiled GPU instructions.", nl);
                WriteLine(writer, "    // Apply bounds checks before reading/writing buffers or textures.", nl);
                WriteLine(writer, "    (void)id;", nl);
                WriteLine(writer, "}", nl);
                WriteLine(writer, string.Empty, nl);
            }

            // Emit optional disassembly comment blocks.
            if (opts.IncludeDisassemblyComments)
            {
                WriteDisassemblyCommentBlocks(writer, report, selectedVariant, opts, nl, cancellationToken);
            }
        }

        public static void WriteDisassembly(
            TextWriter writer,
            ComputeShaderInspectionReport report,
            ComputeShaderRenderer? filterRenderer = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(writer);
            ArgumentNullException.ThrowIfNull(report);
            cancellationToken.ThrowIfCancellationRequested();

            const string nl = "\n";
            WriteLine(writer, $"// ComputeShader Disassembly: {report.Name}", nl);
            WriteLine(writer, $"// Unity Version: {FormatVersion(report.UnityVersion)}", nl);

            if (!report.Success)
            {
                WriteLine(writer, "// Disassembly unavailable because ComputeShader failed to parse.", nl);
                return;
            }

            if (report.IsIncludeOnly)
            {
                WriteLine(writer, "// ComputeShader contains zero compiled variants.", nl);
                return;
            }

            foreach (var variant in report.Variants)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (filterRenderer.HasValue && variant.TargetRenderer != filterRenderer.Value)
                {
                    continue;
                }

                string rendererName = ComputeShaderInspector.GetRendererDisplayName(variant.TargetRenderer);
                WriteLine(writer, string.Empty, nl);
                WriteLine(writer, $"// Platform: {rendererName} (raw={variant.RawTargetRenderer}, targetLevel={variant.TargetLevel})", nl);

                foreach (var parent in variant.KernelParents)
                {
                    foreach (var uv in parent.UniqueVariants)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        string kwLabel = uv.Keywords.Count > 0 ? string.Join(" ", uv.Keywords) : "<default>";
                        WriteLine(writer, string.Empty, nl);
                        WriteLine(writer, $"// Kernel '{parent.Name}' [variant #{uv.UniqueVariantIndex}] keywords=[{kwLabel}] threads=({uv.ThreadGroupSizeX},{uv.ThreadGroupSizeY},{uv.ThreadGroupSizeZ}) format={uv.BytecodeFormat} size={uv.BytecodeSize}B", nl);

                        var disasm = ComputeShaderInspector.DisassembleKernel(uv, cancellationToken);
                        WriteTextNormalized(writer, disasm.Text, nl);
                        WriteLine(writer, string.Empty, nl);
                    }
                }
            }
        }

        public static string BuildComputeShaderMeta(
            string guid,
            ComputeShaderInspectionReport? report = null,
            ComputeShaderMetaOptions? options = null)
        {
            using var writer = new StringWriter(CultureInfo.InvariantCulture);
            if (report != null)
            {
                WriteComputeShaderMeta(writer, guid, report, options);
            }
            else
            {
                WriteComputeShaderMeta(writer, guid, options);
            }
            return writer.ToString();
        }

        public static void WriteComputeShaderMeta(
            TextWriter writer,
            string guid,
            ComputeShaderInspectionReport report,
            ComputeShaderMetaOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(report);
            var effectiveOpts = options ?? ComputeShaderMetaOptions.Default;
            if (report.IsIncludeOnly && !effectiveOpts.ForceShaderIncludeImporter)
            {
                effectiveOpts = effectiveOpts with { ForceShaderIncludeImporter = true };
            }
            WriteComputeShaderMeta(writer, guid, effectiveOpts);
        }

        public static void WriteComputeShaderMeta(
            TextWriter writer,
            string guid,
            ComputeShaderMetaOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(writer);
            if (string.IsNullOrWhiteSpace(guid))
            {
                throw new ArgumentException("GUID cannot be null or whitespace.", nameof(guid));
            }

            var opts = options ?? ComputeShaderMetaOptions.Default;
            string nl = string.IsNullOrEmpty(opts.NewLine) ? "\n" : opts.NewLine;
            string cleanGuid = guid.Trim().ToLowerInvariant();

            WriteLine(writer, "fileFormatVersion: 2", nl);
            WriteLine(writer, $"guid: {cleanGuid}", nl);
            if (opts.ForceShaderIncludeImporter)
            {
                WriteLine(writer, "ShaderIncludeImporter:", nl);
                WriteLine(writer, "  externalObjects: {}", nl);
            }
            else
            {
                WriteLine(writer, "ComputeShaderImporter:", nl);
                WriteLine(writer, "  externalObjects: {}", nl);
                if (opts.IncludePreprocessorOverride)
                {
                    WriteLine(writer, $"  preprocessorOverride: {opts.PreprocessorOverride.ToString(CultureInfo.InvariantCulture)}", nl);
                }
            }
            WriteLine(writer, FormatYamlField("  userData:", opts.UserData), nl);
            WriteLine(writer, FormatYamlField("  assetBundleName:", opts.AssetBundleName), nl);
            WriteLine(writer, FormatYamlField("  assetBundleVariant:", opts.AssetBundleVariant), nl);
        }

        private static void WriteProvenanceHeader(
            TextWriter writer,
            ComputeShaderInspectionReport report,
            ComputeShaderExportOptions opts,
            string nl)
        {
            WriteLine(writer, "// AssetStudio Reconstructed ComputeShader (Structural + Metadata)", nl);
            WriteLine(writer, "// Notice: Compiled Unity ComputeShader assets do not store original authored HLSL source.", nl);
            WriteLine(writer, "// This file is a structural reconstruction from serialized bindings and bytecode reflection.", nl);
            WriteLine(writer, $"// Asset Name: {report.Name}", nl);

            string rawVer = FormatVersion(report.UnityVersion);
            string effVer = FormatVersion(report.EffectiveUnityVersion);
            if (string.Equals(rawVer, effVer, StringComparison.Ordinal))
            {
                WriteLine(writer, $"// Unity Version: {rawVer}", nl);
            }
            else
            {
                WriteLine(writer, $"// Unity Version: {rawVer} (Effective Base: {effVer})", nl);
            }

            if (report.Variants.Count > 0)
            {
                var platforms = report.Variants
                    .Select(static v => ComputeShaderInspector.GetRendererDisplayName(v.TargetRenderer))
                    .Distinct(StringComparer.Ordinal);
                WriteLine(writer, $"// Compiled Platforms: {string.Join(", ", platforms)}", nl);
            }
            else
            {
                WriteLine(writer, "// Compiled Platforms: None (0 variants)", nl);
            }

            string? sourceHint = FindFirstSourcePathComment(report);
            if (!string.IsNullOrEmpty(sourceHint))
            {
                WriteLine(writer, $"// Embedded Source Path Comment: {sourceHint}", nl);
            }

            if (report.ParsedWithTypeTreeFallback)
            {
                WriteLine(writer, "// Parser Mode: Embedded TypeTree Fallback", nl);
            }

            if (opts.IncludeDiagnosticsComments && report.Diagnostics.Count > 0)
            {
                foreach (var diag in report.Diagnostics)
                {
                    WriteLine(writer, $"// Diagnostic [{diag.Severity}] {diag.Code}: {diag.Message}", nl);
                }
            }
        }

        private static void WriteConstantBuffers(
            TextWriter writer,
            ComputeShaderVariantReport variant,
            HashSet<string> declaredGlobalIdentifiers,
            string nl,
            CancellationToken cancellationToken)
        {
            var globalParams = new List<ComputeShaderParamReport>();
            var namedBuffers = new Dictionary<string, (int MaxByteSize, List<ComputeShaderParamReport> Params, HashSet<string> SeenParamNames)>(StringComparer.Ordinal);
            var namedBufferOrder = new List<string>();
            var visitedVariantCbIndices = new HashSet<int>();

            void CollectBuffer(ComputeShaderConstantBufferReport cb)
            {
                if (!visitedVariantCbIndices.Add(cb.VariantBufferIndex))
                {
                    return;
                }

                if (IsGlobalsBufferName(cb.Name))
                {
                    foreach (var p in cb.Params)
                    {
                        globalParams.Add(p);
                    }
                }
                else
                {
                    string safeCbName = SanitizeHlslIdentifier(cb.Name, $"CB_{cb.VariantBufferIndex}");
                    if (!namedBuffers.TryGetValue(safeCbName, out var entry))
                    {
                        entry = (cb.ByteSize, new List<ComputeShaderParamReport>(), new HashSet<string>(StringComparer.Ordinal));
                        namedBuffers[safeCbName] = entry;
                        namedBufferOrder.Add(safeCbName);
                    }
                    else if (cb.ByteSize > entry.MaxByteSize)
                    {
                        entry = (cb.ByteSize, entry.Params, entry.SeenParamNames);
                        namedBuffers[safeCbName] = entry;
                    }

                    foreach (var p in cb.Params)
                    {
                        string safeParam = SanitizeHlslIdentifier(p.Name, $"_Param_{p.Offset}");
                        if (entry.SeenParamNames.Add(safeParam))
                        {
                            entry.Params.Add(p);
                        }
                    }
                }
            }

            // Collect referenced CBs first via kernel cbVariantIndices resolution, then any remaining variant CBs.
            foreach (var parent in variant.KernelParents)
            {
                foreach (var uv in parent.UniqueVariants)
                {
                    foreach (var cbRes in uv.ConstantBuffers)
                    {
                        if (cbRes.ConstantBufferLayout != null)
                        {
                            CollectBuffer(cbRes.ConstantBufferLayout);
                        }
                    }
                }
            }

            foreach (var cb in variant.ConstantBuffers)
            {
                CollectBuffer(cb);
            }

            bool emittedAny = false;

            if (globalParams.Count > 0)
            {
                WriteLine(writer, "// Global Uniforms ($Globals)", nl);
                foreach (var p in globalParams.OrderBy(static x => x.Offset))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string safeParam = SanitizeHlslIdentifier(p.Name, $"_Global_{p.Offset}");
                    if (!declaredGlobalIdentifiers.Add(safeParam))
                    {
                        continue;
                    }
                    WriteLine(writer, $"{FormatParamDeclaration(p, safeParam)}; // offset {p.Offset.ToString(CultureInfo.InvariantCulture)}", nl);
                    emittedAny = true;
                }
                if (emittedAny)
                {
                    WriteLine(writer, string.Empty, nl);
                }
            }

            foreach (var cbName in namedBufferOrder)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (maxByteSize, parameters, _) = namedBuffers[cbName];
                WriteLine(writer, $"cbuffer {cbName} // size {maxByteSize.ToString(CultureInfo.InvariantCulture)} bytes", nl);
                WriteLine(writer, "{", nl);
                if (parameters.Count == 0)
                {
                    int vecCount = Math.Max(1, (maxByteSize + 15) / 16);
                    WriteLine(writer, $"    float4 _{cbName}_RawData[{vecCount.ToString(CultureInfo.InvariantCulture)}];", nl);
                }
                else
                {
                    foreach (var p in parameters.OrderBy(static x => x.Offset))
                    {
                        string safeParam = SanitizeHlslIdentifier(p.Name, $"_Param_{p.Offset}");
                        if (!declaredGlobalIdentifiers.Add(safeParam))
                        {
                            safeParam = MakeUniqueIdentifier($"{cbName}_{safeParam}", declaredGlobalIdentifiers);
                        }
                        WriteLine(writer, $"    {FormatParamDeclaration(p, safeParam)}; // offset {p.Offset.ToString(CultureInfo.InvariantCulture)}", nl);
                    }
                }
                WriteLine(writer, "};", nl);
                WriteLine(writer, string.Empty, nl);
            }
        }

        private static void WriteResourceDeclarations(
            TextWriter writer,
            ComputeShaderVariantReport variant,
            HashSet<string> declaredGlobalIdentifiers,
            string nl,
            CancellationToken cancellationToken)
        {
            // Collect outputs first so RW declarations take precedence if a resource is bound both RO and RW across kernels.
            var outByName = new Dictionary<string, ComputeShaderResourceReport>(StringComparer.Ordinal);
            var outOrder = new List<string>();
            var inByName = new Dictionary<string, ComputeShaderResourceReport>(StringComparer.Ordinal);
            var inOrder = new List<string>();
            var texByName = new Dictionary<string, ComputeShaderResourceReport>(StringComparer.Ordinal);
            var texOrder = new List<string>();
            var samplersByName = new Dictionary<string, ComputeShaderBuiltinSamplerReport>(StringComparer.Ordinal);
            var samplerOrder = new List<string>();

            foreach (var parent in variant.KernelParents)
            {
                foreach (var uv in parent.UniqueVariants)
                {
                    foreach (var ob in uv.OutBuffers)
                    {
                        string safe = SanitizeHlslIdentifier(ob.Name, $"_OutBuffer_{ob.Slot}");
                        if (outByName.TryAdd(safe, ob))
                        {
                            outOrder.Add(safe);
                        }
                    }

                    foreach (var ib in uv.InBuffers)
                    {
                        string safe = SanitizeHlslIdentifier(ib.Name, $"_InBuffer_{ib.Slot}");
                        if (inByName.TryAdd(safe, ib))
                        {
                            inOrder.Add(safe);
                        }
                    }

                    foreach (var tex in uv.Textures)
                    {
                        string safe = SanitizeHlslIdentifier(tex.Name, $"_Tex_{tex.Slot}");
                        if (texByName.TryAdd(safe, tex))
                        {
                            texOrder.Add(safe);
                        }
                    }

                    foreach (var smp in uv.BuiltinSamplers)
                    {
                        string safe = SanitizeHlslIdentifier(smp.HlslSamplerName, $"sampler_Builtin_{smp.Slot}");
                        if (samplersByName.TryAdd(safe, smp))
                        {
                            samplerOrder.Add(safe);
                        }
                    }
                }
            }

            bool emitted = false;

            // Textures + associated SamplerStates
            foreach (var name in texOrder)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (outByName.ContainsKey(name))
                {
                    continue;
                }
                if (!declaredGlobalIdentifiers.Add(name))
                {
                    continue;
                }
                var tex = texByName[name];
                string hlslType = FormatTextureType(tex.TextureDimension);
                string resTypeNote = tex.ResourceType != 0
                    ? $", resType={tex.ResourceType.ToString(CultureInfo.InvariantCulture)}"
                    : string.Empty;
                WriteLine(writer, $"{hlslType} {name}; // slot={tex.Slot.ToString(CultureInfo.InvariantCulture)}{resTypeNote}", nl);
                emitted = true;

                if (tex.SecondaryBindPoint >= 0)
                {
                    string samplerName = $"sampler_{name.TrimStart('_')}";
                    if (declaredGlobalIdentifiers.Add(samplerName))
                    {
                        WriteLine(writer, $"SamplerState {samplerName}; // samplerSlot={tex.SecondaryBindPoint.ToString(CultureInfo.InvariantCulture)}", nl);
                    }
                }
            }

            // Built-in Samplers
            foreach (var name in samplerOrder)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!declaredGlobalIdentifiers.Add(name))
                {
                    continue;
                }
                var smp = samplersByName[name];
                string type = smp.IsComparison ? "SamplerComparisonState" : "SamplerState";
                WriteLine(writer, $"{type} {name}; // slot={smp.Slot.ToString(CultureInfo.InvariantCulture)}", nl);
                emitted = true;
            }

            // Read-only InBuffers
            foreach (var name in inOrder)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (outByName.ContainsKey(name))
                {
                    continue;
                }
                if (!declaredGlobalIdentifiers.Add(name))
                {
                    continue;
                }
                var ib = inByName[name];
                string decl = ib.InferredKind switch
                {
                    ComputeShaderResourceKind.ByteAddressBuffer => $"ByteAddressBuffer {name}",
                    ComputeShaderResourceKind.Buffer => $"Buffer<uint> {name}",
                    ComputeShaderResourceKind.RayTracingAccelerationStructure => $"RaytracingAccelerationStructure {name}",
                    _ => $"StructuredBuffer<uint> {name}"
                };
                WriteLine(writer, $"{decl}; // slot={ib.Slot.ToString(CultureInfo.InvariantCulture)}", nl);
                emitted = true;
            }

            // Read-write OutBuffers & RWTextures
            foreach (var name in outOrder)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!declaredGlobalIdentifiers.Add(name))
                {
                    continue;
                }
                var ob = outByName[name];
                string decl = ob.InferredKind switch
                {
                    ComputeShaderResourceKind.RWTexture => $"{FormatRwTextureType(ob.TextureDimension, ob.StorageFormat)} {name}",
                    ComputeShaderResourceKind.AppendStructuredBuffer => $"AppendStructuredBuffer<uint> {name}",
                    ComputeShaderResourceKind.ConsumeStructuredBuffer => $"ConsumeStructuredBuffer<uint> {name}",
                    ComputeShaderResourceKind.RWByteAddressBuffer => $"RWByteAddressBuffer {name}",
                    ComputeShaderResourceKind.RWBuffer => $"RWBuffer<uint> {name}",
                    _ => $"RWStructuredBuffer<uint> {name}"
                };
                string extra = ob.CounterSlot >= 0
                    ? $" (counterSlot={ob.CounterSlot.ToString(CultureInfo.InvariantCulture)})"
                    : !string.IsNullOrEmpty(ob.StorageFormat)
                        ? $" (format={ob.StorageFormat})"
                        : string.Empty;
                string resTypeNote = ob.ResourceType != 0
                    ? $", resType={ob.ResourceType.ToString(CultureInfo.InvariantCulture)}"
                    : string.Empty;
                WriteLine(writer, $"{decl}; // uavSlot={ob.Slot.ToString(CultureInfo.InvariantCulture)}{extra}{resTypeNote}", nl);
                emitted = true;
            }

            if (emitted)
            {
                WriteLine(writer, string.Empty, nl);
            }
        }

        private static void WriteDisassemblyCommentBlocks(
            TextWriter writer,
            ComputeShaderInspectionReport report,
            ComputeShaderVariantReport selectedVariant,
            ComputeShaderExportOptions opts,
            string nl,
            CancellationToken cancellationToken)
        {
            IEnumerable<ComputeShaderVariantReport> variants = opts.EmitAllVariantsDisassembly
                ? report.Variants
                : [selectedVariant];

            foreach (var variant in variants)
            {
                string rendererName = ComputeShaderInspector.GetRendererDisplayName(variant.TargetRenderer);
                foreach (var parent in variant.KernelParents)
                {
                    int limit = opts.EmitAllVariantsDisassembly ? parent.UniqueVariants.Count : Math.Min(1, parent.UniqueVariants.Count);
                    for (int i = 0; i < limit; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var uv = parent.UniqueVariants[i];
                        var disasm = ComputeShaderInspector.DisassembleKernel(uv, cancellationToken);
                        string kwLabel = uv.Keywords.Count > 0 ? string.Join(" ", uv.Keywords) : "<default>";
                        WriteLine(writer, "/*", nl);
                        WriteLine(writer, $"Disassembly: {rendererName} | Kernel: {parent.Name} | Variant #{uv.UniqueVariantIndex} | Keywords: {kwLabel} | Format: {disasm.Format}", nl);
                        WriteTextNormalized(writer, SanitizeBlockCommentBody(disasm.Text), nl);
                        WriteLine(writer, string.Empty, nl);
                        WriteLine(writer, "*/", nl);
                        WriteLine(writer, string.Empty, nl);
                    }
                }
            }
        }

        private static ComputeShaderVariantReport? SelectPrimaryVariant(
            ComputeShaderInspectionReport report,
            ComputeShaderRenderer? preferred)
        {
            if (report.Variants.Count == 0)
            {
                return null;
            }

            if (preferred.HasValue)
            {
                var exact = report.Variants.FirstOrDefault(v => v.TargetRenderer == preferred.Value && v.KernelParents.Count > 0)
                    ?? report.Variants.FirstOrDefault(v => v.TargetRenderer == preferred.Value);
                if (exact != null)
                {
                    return exact;
                }
            }

            for (int i = 0; i < PreferredVariantOrder.Length; i++)
            {
                var target = PreferredVariantOrder[i];
                var match = report.Variants.FirstOrDefault(v => v.TargetRenderer == target && v.KernelParents.Count > 0);
                if (match != null)
                {
                    return match;
                }
            }

            return report.Variants.FirstOrDefault(static v => v.KernelParents.Count > 0) ?? report.Variants[0];
        }

        private static string FormatParamDeclaration(ComputeShaderParamReport param, string safeName)
        {
            string scalar = param.Type switch
            {
                ComputeShaderParamType.Float => "float",
                ComputeShaderParamType.Int => "int",
                ComputeShaderParamType.Bool => "bool",
                ComputeShaderParamType.Half => "half",
                ComputeShaderParamType.Short => "int",
                ComputeShaderParamType.UInt => "uint",
                _ => "float"
            };

            uint rows = param.RowCount == 0 ? 1u : param.RowCount;
            uint cols = param.ColCount == 0 ? 1u : param.ColCount;

            string hlslType;
            if (rows > 1 && cols > 1)
            {
                hlslType = string.Create(CultureInfo.InvariantCulture, $"{scalar}{rows}x{cols}");
            }
            else if (cols > 1)
            {
                hlslType = string.Create(CultureInfo.InvariantCulture, $"{scalar}{cols}");
            }
            else if (rows > 1)
            {
                hlslType = string.Create(CultureInfo.InvariantCulture, $"{scalar}{rows}");
            }
            else
            {
                hlslType = scalar;
            }

            string decl = param.ArraySize > 1
                ? string.Create(CultureInfo.InvariantCulture, $"{hlslType} {safeName}[{param.ArraySize}]")
                : $"{hlslType} {safeName}";
            return rows > 1 && cols > 1 ? $"column_major {decl}" : decl;
        }

        private static string FormatTextureType(int texDimension) => texDimension switch
        {
            1 => "Texture1D<float4>",
            2 => "Texture2D<float4>",
            3 => "Texture3D<float4>",
            4 => "TextureCube<float4>",
            5 => "Texture2DArray<float4>",
            6 => "TextureCubeArray<float4>",
            7 => "Texture1DArray<float4>",
            8 => "Texture2DMS<float4>",
            _ => "Texture2D<float4>"
        };

        private static string FormatRwTextureType(int texDimension, string? storageFormat)
        {
            string elemType = MapStorageFormatToHlslElementType(storageFormat);
            return texDimension switch
            {
                1 => $"RWTexture1D<{elemType}>",
                3 => $"RWTexture3D<{elemType}>",
                4 => $"RWTexture2DArray<{elemType}>",
                5 => $"RWTexture2DArray<{elemType}>",
                6 => $"RWTexture2DArray<{elemType}>",
                7 => $"RWTexture1DArray<{elemType}>",
                _ => $"RWTexture2D<{elemType}>"
            };
        }

        private static string MapStorageFormatToHlslElementType(string? storageFormat)
        {
            if (string.IsNullOrWhiteSpace(storageFormat))
            {
                return "float4";
            }

            string f = storageFormat.Trim().ToLowerInvariant();
            if (f.Contains("uint", StringComparison.Ordinal))
            {
                if (f.StartsWith("rgba", StringComparison.Ordinal)) return "uint4";
                if (f.StartsWith("rg", StringComparison.Ordinal)) return "uint2";
                return "uint";
            }
            if (f.Contains("sint", StringComparison.Ordinal))
            {
                if (f.StartsWith("rgba", StringComparison.Ordinal)) return "int4";
                if (f.StartsWith("rg", StringComparison.Ordinal)) return "int2";
                return "int";
            }
            if (f.StartsWith("rgba", StringComparison.Ordinal) || f.StartsWith("bgra", StringComparison.Ordinal) || f.StartsWith("rgb10a2", StringComparison.Ordinal))
            {
                return "float4";
            }
            if (f.StartsWith("rg11b10", StringComparison.Ordinal))
            {
                return "float3";
            }
            if (f.StartsWith("rg", StringComparison.Ordinal))
            {
                return "float2";
            }
            if (f.StartsWith("r32float", StringComparison.Ordinal) || f.StartsWith("r16float", StringComparison.Ordinal)
                || f.StartsWith("r8unorm", StringComparison.Ordinal) || f.StartsWith("r8snorm", StringComparison.Ordinal)
                || f.StartsWith("r16unorm", StringComparison.Ordinal) || f.StartsWith("r16snorm", StringComparison.Ordinal))
            {
                return "float";
            }
            return "float4";
        }

        private static List<string> DecodeSafePragmaRequireTokens(long requirements)
        {
            var tokens = new List<string>();
            if (requirements == 0L)
            {
                return tokens;
            }

            // Unity ShaderRequirements flags for compute features beyond baseline SM5.0 compute.
            if ((requirements & (1L << 8)) != 0) tokens.Add("2darray");
            if ((requirements & (1L << 11)) != 0) tokens.Add("cubearray");
            if ((requirements & (1L << 22)) != 0) tokens.Add("waveops");
            if ((requirements & (1L << 23)) != 0) tokens.Add("int64");
            if ((requirements & (1L << 25)) != 0) tokens.Add("native16bit");
            return tokens;
        }

        private static string? TryMapRendererToPragmaToken(ComputeShaderRenderer renderer) => renderer switch
        {
            ComputeShaderRenderer.Direct3D11 => "d3d11",
            ComputeShaderRenderer.Direct3D12 => "d3d12",
            ComputeShaderRenderer.Vulkan => "vulkan",
            ComputeShaderRenderer.OpenGLCore => "glcore",
            ComputeShaderRenderer.OpenGLES30 => "gles3",
            ComputeShaderRenderer.Metal => "metal",
            ComputeShaderRenderer.PlayStation4 => "ps4",
            ComputeShaderRenderer.PlayStation5 => "ps5",
            ComputeShaderRenderer.XboxOne => "xboxone",
            ComputeShaderRenderer.Switch => "switch",
            ComputeShaderRenderer.WebGpu => "webgpu",
            _ => null
        };

        private static bool IsGlobalsBufferName(string name) =>
            string.Equals(name, "$Globals", StringComparison.Ordinal)
            || string.Equals(name, "CGlobals", StringComparison.Ordinal);

        private static bool IsValidKeyword(string? keyword)
        {
            if (string.IsNullOrWhiteSpace(keyword) || keyword == "_")
            {
                return false;
            }
            for (int i = 0; i < keyword.Length; i++)
            {
                char ch = keyword[i];
                if (!((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '_'))
                {
                    return false;
                }
            }
            return true;
        }

        private static string SanitizeHlslIdentifier(string? name, string fallback)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return fallback;
            }

            var sb = new StringBuilder(name.Length + 1);
            for (int i = 0; i < name.Length; i++)
            {
                char ch = name[i];
                bool valid = (ch >= 'A' && ch <= 'Z')
                    || (ch >= 'a' && ch <= 'z')
                    || ch == '_'
                    || (i > 0 && ch >= '0' && ch <= '9');
                if (i == 0 && ch >= '0' && ch <= '9')
                {
                    sb.Append('_');
                    sb.Append(ch);
                }
                else
                {
                    sb.Append(valid ? ch : '_');
                }
            }

            string candidate = sb.ToString();
            return string.IsNullOrEmpty(candidate) ? fallback : candidate;
        }

        private static string MakeUniqueIdentifier(string baseName, HashSet<string> used)
        {
            if (used.Add(baseName))
            {
                return baseName;
            }
            int suffix = 1;
            while (true)
            {
                string candidate = string.Create(CultureInfo.InvariantCulture, $"{baseName}_{suffix}");
                if (used.Add(candidate))
                {
                    return candidate;
                }
                suffix++;
            }
        }

        private static string SanitizeBlockCommentBody(string text) =>
            text.Replace("*/", "* /", StringComparison.Ordinal);

        private static string? FindFirstSourcePathComment(ComputeShaderInspectionReport report)
        {
            foreach (var v in report.Variants)
            {
                foreach (var p in v.KernelParents)
                {
                    foreach (var uv in p.UniqueVariants)
                    {
                        if (!string.IsNullOrEmpty(uv.BytecodeReflection.SourcePathComment))
                        {
                            return uv.BytecodeReflection.SourcePathComment;
                        }
                    }
                }
            }
            return null;
        }

        private static string FormatYamlField(string key, string? value) =>
            string.IsNullOrEmpty(value) ? key + " " : key + " " + value;

        private static string FormatVersion(int[] ver) =>
            ver.Length == 0 ? "unknown" : string.Join(".", ver);

        private static void WriteLine(TextWriter writer, string text, string nl)
        {
            writer.Write(text);
            writer.Write(nl);
        }

        private static void WriteTextNormalized(TextWriter writer, string text, string nl)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            if (nl == "\n")
            {
                writer.Write(text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n'));
                return;
            }

            int start = 0;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '\r' || text[i] == '\n')
                {
                    if (i > start)
                    {
                        writer.Write(text.AsSpan(start, i - start));
                    }
                    writer.Write(nl);
                    if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                    {
                        i++;
                    }
                    start = i + 1;
                }
            }
            if (start < text.Length)
            {
                writer.Write(text.AsSpan(start));
            }
        }
    }
}
