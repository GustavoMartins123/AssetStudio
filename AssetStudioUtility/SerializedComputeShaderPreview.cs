#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace AssetStudio
{
    public enum ComputeShaderRenderer
    {
        OpenGL = 0,
        Direct3D9 = 1,
        Direct3D11 = 2,
        Null = 4,
        OpenGLES20 = 8,
        OpenGLES30 = 11,
        PlayStation4 = 13,
        XboxOne = 14,
        Metal = 16,
        OpenGLCore = 17,
        Direct3D12 = 18,
        Vulkan = 21,
        Switch = 22,
        XboxOneD3D12 = 23,
        GameCoreXboxOne = 24,
        GameCoreScarlett = 25,
        PlayStation5 = 26,
        PlayStation5Nggc = 27,
        WebGpu = 28,
        Switch2 = 29
    }

    public enum ShaderPreviewComputeBufferKind
    {
        StructuredBuffer = 0,
        RWStructuredBuffer = 1,
        ByteAddressBuffer = 2,
        RWByteAddressBuffer = 3,
        AppendConsumeBuffer = 4,
        CounterBuffer = 5,
        IndirectArgsBuffer = 6,
        RWTexture = 7
    }

    public sealed record ShaderPreviewComputeOutput(
        string Name,
        int Slot,
        ShaderPreviewTextureDimension? Dimension)
    {
        public ShaderPreviewComputeBufferKind Kind { get; init; } = Dimension.HasValue
            ? ShaderPreviewComputeBufferKind.RWTexture
            : ShaderPreviewComputeBufferKind.RWStructuredBuffer;
        public int CounterSlot { get; init; } = -1;
        public bool HasCounter => CounterSlot >= 0 || Kind is ShaderPreviewComputeBufferKind.AppendConsumeBuffer or ShaderPreviewComputeBufferKind.CounterBuffer;
        public bool IsIndirectArgs => Kind == ShaderPreviewComputeBufferKind.IndirectArgsBuffer;
    }

    public sealed record ShaderPreviewComputeCounterBinding(string BufferName, int BufferSlot, int CounterSlot);

    public sealed record ShaderPreviewComputeIndirectArgsBinding(string Name, int Slot, bool IsReadWrite);

    public sealed record ShaderPreviewComputeVariantInfo(
        ComputeShaderRenderer Renderer,
        ShaderCompilerPlatform Platform,
        int TargetLevel,
        ShaderIrFormat IrFormat,
        int KernelCount,
        int ConstantBufferCount,
        bool ResourcesResolved,
        bool IsSupported,
        string? DiagnosticMessage = null);

    public sealed record ShaderPreviewComputeKernel(
        string ShaderName,
        string Name,
        ShaderPreviewStage Stage,
        uint ThreadsX,
        uint ThreadsY,
        uint ThreadsZ,
        ShaderPreviewComputeOutput[] Outputs)
    {
        public ComputeShaderRenderer Renderer { get; init; } = ComputeShaderRenderer.Direct3D11;
        public ShaderCompilerPlatform Platform { get; init; } = ShaderCompilerPlatform.D3D11;
        public ShaderIrFormat IrFormat { get; init; } = ShaderIrFormat.Dxbc;
        public string? SourceText { get; init; }
        public IReadOnlyList<string> Keywords { get; init; } = Array.Empty<string>();
        public ShaderPreviewComputeCounterBinding[] Counters { get; init; } = Array.Empty<ShaderPreviewComputeCounterBinding>();
        public ShaderPreviewComputeIndirectArgsBinding[] IndirectArgsBuffers { get; init; } = Array.Empty<ShaderPreviewComputeIndirectArgsBinding>();
    }

    public sealed class SerializedComputeShaderPreview
    {
        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

        private readonly List<ParsedVariant> _variants = new();
        private readonly List<ShaderPreviewComputeVariantInfo> _variantInfos = new();
        private readonly ParsedVariant? _defaultVariant;

        public string m_Name { get; }
        public int[] version { get; }
        public ComputeShaderInspectionReport InspectionReport { get; }
        public IReadOnlyList<ShaderPreviewComputeVariantInfo> Variants => _variantInfos;
        public IReadOnlyList<ShaderCompilerPlatform> SupportedPlatforms => _variants.Select(static v => v.Platform).Distinct().ToArray();

        private SerializedComputeShaderPreview(ComputeShaderInspectionReport report, TargetGraphicsBackend? preferredBackend)
        {
            InspectionReport = report;
            m_Name = report.Name;
            version = report.EffectiveUnityVersion;

            if (!report.Success)
            {
                var err = report.Diagnostics.FirstOrDefault(static d => d.Severity == ComputeShaderDiagnosticSeverity.Error);
                throw new InvalidDataException(err?.Message ?? $"ComputeShader '{m_Name}' has an invalid serialized layout.");
            }

            bool is2020OrUp = IsVersionAtLeast(version, 2020, 1);

            for (int v = 0; v < report.Variants.Count; v++)
            {
                var variant = report.Variants[v];
                var renderer = variant.TargetRenderer;
                bool isSupported = TryMapPreviewRendererToPlatform(renderer, out var platform);
                ShaderIrFormat detectedIr = DetectVariantIrFormat(variant);

                if (!isSupported)
                {
                    _variantInfos.Add(new ShaderPreviewComputeVariantInfo(
                        renderer,
                        ShaderCompilerPlatform.None,
                        variant.TargetLevel,
                        detectedIr,
                        variant.KernelParents.Count,
                        variant.ConstantBuffers.Count,
                        variant.ResourcesResolved,
                        IsSupported: false,
                        DiagnosticMessage: $"Unsupported ComputeShader renderer '{renderer}' ({variant.RawTargetRenderer})."));
                    continue;
                }

                if (!variant.ResourcesResolved || variant.KernelParents.Count == 0)
                {
                    if (renderer == ComputeShaderRenderer.Direct3D11 && !is2020OrUp)
                    {
                        throw new InvalidDataException($"ComputeShader '{m_Name}' has an invalid Direct3D 11 variant.");
                    }

                    _variantInfos.Add(new ShaderPreviewComputeVariantInfo(
                        renderer,
                        platform,
                        variant.TargetLevel,
                        detectedIr,
                        variant.KernelParents.Count,
                        variant.ConstantBuffers.Count,
                        variant.ResourcesResolved,
                        IsSupported: false,
                        DiagnosticMessage: !variant.ResourcesResolved
                            ? $"ComputeShader '{m_Name}' {renderer} variant has unresolved resource bindings."
                            : $"ComputeShader '{m_Name}' {renderer} variant declares zero kernels."));
                    continue;
                }

                var kernelMap = new Dictionary<string, ComputeShaderKernelParentReport>(variant.KernelParents.Count, StringComparer.Ordinal);
                for (int p = 0; p < variant.KernelParents.Count; p++)
                {
                    var parent = variant.KernelParents[p];
                    if (!kernelMap.TryAdd(parent.Name, parent))
                    {
                        var existing = kernelMap[parent.Name];
                        uint baseOffset = (uint)existing.UniqueVariants.Count;
                        var mergedVariants = existing.UniqueVariants.Concat(parent.UniqueVariants).ToArray();
                        var mergedAliases = existing.VariantAliases
                            .Concat(parent.VariantAliases.Select(a => a with { UniqueVariantIndex = a.UniqueVariantIndex + baseOffset }))
                            .ToArray();
                        kernelMap[parent.Name] = existing with
                        {
                            GlobalKeywords = existing.GlobalKeywords.Concat(parent.GlobalKeywords).Distinct(StringComparer.Ordinal).ToArray(),
                            LocalKeywords = existing.LocalKeywords.Concat(parent.LocalKeywords).Distinct(StringComparer.Ordinal).ToArray(),
                            DynamicKeywords = existing.DynamicKeywords.Concat(parent.DynamicKeywords).Distinct(StringComparer.Ordinal).ToArray(),
                            ValidKeywords = existing.ValidKeywords.Concat(parent.ValidKeywords).Distinct(StringComparer.Ordinal).ToArray(),
                            InvalidKeywords = existing.InvalidKeywords.Concat(parent.InvalidKeywords).Distinct(StringComparer.Ordinal).ToArray(),
                            VariantAliases = mergedAliases,
                            UniqueVariants = mergedVariants
                        };
                    }
                }

                if (renderer == ComputeShaderRenderer.Direct3D11 &&
                    _variants.Any(static existing => existing.Renderer == ComputeShaderRenderer.Direct3D11) &&
                    !is2020OrUp)
                {
                    throw new InvalidDataException($"ComputeShader '{m_Name}' has an invalid duplicate Direct3D 11 variant.");
                }

                var parsed = new ParsedVariant(renderer, platform, variant.TargetLevel, detectedIr, kernelMap);
                _variants.Add(parsed);
                _variantInfos.Add(new ShaderPreviewComputeVariantInfo(
                    renderer,
                    platform,
                    variant.TargetLevel,
                    detectedIr,
                    kernelMap.Count,
                    variant.ConstantBuffers.Count,
                    variant.ResourcesResolved,
                    IsSupported: true));
            }

            if (_variants.Count == 0)
            {
                throw BuildNoSupportedVariantException();
            }

            _defaultVariant = SelectDefaultVariant(preferredBackend);
        }

        public static SerializedComputeShaderPreview Read(Object asset, TargetGraphicsBackend? preferredBackend = null)
        {
            ArgumentNullException.ThrowIfNull(asset);
            if (asset.type != ClassIDType.ComputeShader)
            {
                throw new InvalidDataException("The compute resource does not reference a ComputeShader asset.");
            }

            var effectiveVersion = asset is ComputeShader cs
                ? cs.GetEffectiveUnityVersion()
                : ComputeShaderInspector.NormalizeUnityVersion(asset.version, asset.assetsFile?.IsTuanjie == true, asset.assetsFile?.unityVersion);

            if (!SupportsVersion(effectiveVersion))
            {
                throw new NotSupportedException(
                    $"Unsupported Unity version {string.Join(".", asset.version)} for ComputeShader preview (supported: Unity 5.x through 6000.x+).");
            }

            var report = ComputeShaderInspector.TryInspect(asset);
            return new SerializedComputeShaderPreview(report, preferredBackend);
        }

        public static SerializedComputeShaderPreview ReadFromPayload(
            string shaderName,
            int[] unityVersion,
            byte[] serializedVariantsPayload,
            TargetGraphicsBackend? preferredBackend = null)
        {
            ArgumentNullException.ThrowIfNull(unityVersion);
            ArgumentNullException.ThrowIfNull(serializedVariantsPayload);

            var effectiveVersion = ComputeShaderInspector.NormalizeUnityVersion(unityVersion);
            if (!SupportsVersion(effectiveVersion))
            {
                throw new NotSupportedException(
                    $"Unsupported Unity version {string.Join(".", unityVersion)} for ComputeShader preview (supported: Unity 5.x through 6000.x+).");
            }

            var report = ComputeShaderInspector.InspectMemory(serializedVariantsPayload, unityVersion, shaderName ?? string.Empty);
            return new SerializedComputeShaderPreview(report, preferredBackend);
        }

        public static bool SupportsVersion(int[]? unityVersion) =>
            unityVersion is [1, ..]
            or [5, ..]
            or [>= 2017 and <= 2023, ..]
            or [>= 6000 and <= 7999, ..];

        public IReadOnlyList<string> GetKernelNames(TargetGraphicsBackend? backend = null)
        {
            var variant = SelectVariant(backend);
            return variant.Kernels.Keys.ToArray();
        }

        public ShaderPreviewComputeKernel GetKernel(string name)
        {
            if (_defaultVariant == null)
            {
                throw BuildNoSupportedVariantException();
            }
            return GetKernelFromVariant(_defaultVariant, name, keywords: null);
        }

        public ShaderPreviewComputeKernel GetKernel(string name, TargetGraphicsBackend backend, IReadOnlySet<string>? keywords = null)
        {
            var variant = SelectVariant(backend);
            return GetKernelFromVariant(variant, name, keywords);
        }

        public ShaderPreviewComputeKernel GetKernel(string name, ShaderCompilerPlatform platform, IReadOnlySet<string>? keywords = null)
        {
            var variant = _variants.FirstOrDefault(v => v.Platform == platform);
            if (variant == null)
            {
                string available = _variants.Count == 0
                    ? "none"
                    : string.Join(", ", _variants.Select(static v => v.Platform.ToString()).Distinct());
                throw new NotSupportedException(
                    $"ComputeShader '{m_Name}' does not contain a compiled {platform} variant. Available supported platforms: [{available}].");
            }
            return GetKernelFromVariant(variant, name, keywords);
        }

        private ParsedVariant SelectVariant(TargetGraphicsBackend? backend)
        {
            if (_variants.Count == 0)
            {
                throw BuildNoSupportedVariantException();
            }

            if (!backend.HasValue)
            {
                return _defaultVariant ?? _variants[0];
            }

            ReadOnlySpan<ShaderCompilerPlatform> order = backend.Value switch
            {
                TargetGraphicsBackend.Direct3D11 => [ShaderCompilerPlatform.D3D11, ShaderCompilerPlatform.D3D12, ShaderCompilerPlatform.Vulkan],
                TargetGraphicsBackend.Direct3D12 => [ShaderCompilerPlatform.D3D12, ShaderCompilerPlatform.D3D11, ShaderCompilerPlatform.Vulkan],
                TargetGraphicsBackend.Vulkan => [ShaderCompilerPlatform.Vulkan, ShaderCompilerPlatform.D3D11, ShaderCompilerPlatform.D3D12],
                TargetGraphicsBackend.OpenGL => [ShaderCompilerPlatform.OpenGLCore, ShaderCompilerPlatform.GLES3Plus, ShaderCompilerPlatform.GL],
                TargetGraphicsBackend.OpenGLES => [ShaderCompilerPlatform.GLES3Plus, ShaderCompilerPlatform.OpenGLCore],
                TargetGraphicsBackend.Metal => [ShaderCompilerPlatform.Metal, ShaderCompilerPlatform.Vulkan],
                TargetGraphicsBackend.WebGPU => [ShaderCompilerPlatform.WebGPU, ShaderCompilerPlatform.Vulkan, ShaderCompilerPlatform.D3D11],
                _ => [ShaderCompilerPlatform.D3D11]
            };

            for (int i = 0; i < order.Length; i++)
            {
                var target = order[i];
                var match = _variants.FirstOrDefault(v => v.Platform == target);
                if (match != null)
                {
                    return match;
                }
            }

            string available = string.Join(", ", _variants.Select(static v => v.Platform.ToString()).Distinct());
            throw new NotSupportedException(
                $"ComputeShader '{m_Name}' has no compatible variant for backend {backend.Value}. Available supported platforms: [{available}].");
        }

        private ParsedVariant SelectDefaultVariant(TargetGraphicsBackend? preferredBackend)
        {
            if (preferredBackend.HasValue)
            {
                return SelectVariant(preferredBackend);
            }

            ReadOnlySpan<ComputeShaderRenderer> order =
            [
                ComputeShaderRenderer.Direct3D11,
                ComputeShaderRenderer.Direct3D12,
                ComputeShaderRenderer.Vulkan,
                ComputeShaderRenderer.OpenGLCore,
                ComputeShaderRenderer.OpenGLES30,
                ComputeShaderRenderer.Metal,
                ComputeShaderRenderer.WebGpu
            ];
            for (int i = 0; i < order.Length; i++)
            {
                var target = order[i];
                var found = _variants.FirstOrDefault(v => v.Renderer == target);
                if (found != null)
                {
                    return found;
                }
            }
            return _variants[0];
        }

        private NotSupportedException BuildNoSupportedVariantException()
        {
            if (_variantInfos.Count == 0)
            {
                return new NotSupportedException($"ComputeShader '{m_Name}' contains zero compiled variants.");
            }
            string found = string.Join(", ", _variantInfos.Select(static v => $"{v.Renderer}({(int)v.Renderer})"));
            return new NotSupportedException(
                $"ComputeShader '{m_Name}' has no supported graphics API compute variants (found: [{found}]; supported: Direct3D11, Direct3D12, Vulkan, OpenGLCore, OpenGLES30, Metal).");
        }

        internal static ShaderPreviewComputeKernel PrepareSelection(
            ComputeShaderInspectionReport report, ComputeShaderKernelVariantReport selection)
        {
            var preview = new SerializedComputeShaderPreview(report, preferredBackend: null);
            foreach (var variant in preview._variants)
            {
                foreach (var parent in variant.Kernels.Values)
                {
                    if (parent.UniqueVariants.Any(kernel => ReferenceEquals(selection, kernel)))
                        return preview.Prepare(variant, selection);
                }
            }
            throw new InvalidDataException($"The selected kernel '{selection.KernelName}' is not in a resolved platform variant.");
        }

        private ShaderPreviewComputeKernel GetKernelFromVariant(
            ParsedVariant variant,
            string name,
            IReadOnlySet<string>? keywords)
        {
            if (!variant.Kernels.TryGetValue(name, out var parent) || parent.UniqueVariants.Count == 0)
            {
                throw new NotSupportedException($"ComputeShader '{m_Name}' has no {variant.Platform} kernel '{name}'.");
            }

            var selected = SelectKernelSubVariant(parent, keywords);
            return Prepare(variant, selected);
        }

        private static ComputeShaderKernelVariantReport SelectKernelSubVariant(
            ComputeShaderKernelParentReport parent,
            IReadOnlySet<string>? keywords)
        {
            if (parent.UniqueVariants.Count == 1)
            {
                return parent.UniqueVariants[0];
            }

            if (keywords == null || keywords.Count == 0)
            {
                for (int i = 0; i < parent.VariantAliases.Count; i++)
                {
                    var alias = parent.VariantAliases[i];
                    if (alias.Keywords.Count == 0 && alias.UniqueVariantIndex < (uint)parent.UniqueVariants.Count)
                    {
                        return parent.UniqueVariants[(int)alias.UniqueVariantIndex];
                    }
                }
                for (int i = 0; i < parent.UniqueVariants.Count; i++)
                {
                    if (parent.UniqueVariants[i].Keywords.Count == 0)
                    {
                        return parent.UniqueVariants[i];
                    }
                }
                return parent.UniqueVariants[0];
            }

            if (parent.VariantAliases.Count > 0)
            {
                ComputeShaderKernelVariantReport best = parent.UniqueVariants[0];
                int bestScore = int.MinValue;
                for (int i = 0; i < parent.VariantAliases.Count; i++)
                {
                    var alias = parent.VariantAliases[i];
                    if (alias.UniqueVariantIndex >= (uint)parent.UniqueVariants.Count)
                    {
                        continue;
                    }
                    int score = 0;
                    for (int k = 0; k < alias.Keywords.Count; k++)
                    {
                        score += keywords.Contains(alias.Keywords[k]) ? 4 : -1;
                    }
                    if (score > bestScore)
                    {
                        bestScore = score;
                        best = parent.UniqueVariants[(int)alias.UniqueVariantIndex];
                    }
                }
                return best;
            }

            ComputeShaderKernelVariantReport bestVariant = parent.UniqueVariants[0];
            int bestVariantScore = int.MinValue;
            for (int i = 0; i < parent.UniqueVariants.Count; i++)
            {
                var candidate = parent.UniqueVariants[i];
                int score = 0;
                for (int k = 0; k < candidate.Keywords.Count; k++)
                {
                    score += keywords.Contains(candidate.Keywords[k]) ? 4 : -1;
                }
                if (score > bestVariantScore)
                {
                    bestVariantScore = score;
                    bestVariant = candidate;
                }
            }
            return bestVariant;
        }

        private ShaderPreviewComputeKernel Prepare(ParsedVariant variant, ComputeShaderKernelVariantReport kernel)
        {
            if (string.IsNullOrEmpty(kernel.KernelName) || kernel.RawCode.IsEmpty)
            {
                throw new InvalidDataException($"ComputeShader '{m_Name}' has an empty or unnamed kernel '{kernel.KernelName}'.");
            }

            byte[] decodedCode = DecodePayload(variant.Renderer, kernel.RawCode.Span, kernel.BytecodeFormat, out var irFormat, out string? sourceText);
            uint tx = kernel.ThreadGroupSizeX;
            uint ty = kernel.ThreadGroupSizeY;
            uint tz = kernel.ThreadGroupSizeZ;

            if (tx == 0 || ty == 0 || tz == 0)
            {
                throw new InvalidDataException($"ComputeShader '{m_Name}' kernel '{kernel.KernelName}' has invalid zero thread group size ({tx}, {ty}, {tz}).");
            }

            var buffers = new ShaderPreviewBuffer[kernel.ConstantBuffers.Count];
            for (int i = 0; i < kernel.ConstantBuffers.Count; i++)
            {
                var binding = kernel.ConstantBuffers[i];
                var layout = binding.ConstantBufferLayout;
                if (binding.Slot < 0 || layout == null || layout.ByteSize <= 0)
                {
                    throw BindError(kernel.KernelName, binding);
                }

                var parameters = new ShaderPreviewParameter[layout.Params.Count];
                for (int p = 0; p < layout.Params.Count; p++)
                {
                    var prm = layout.Params[p];
                    parameters[p] = new ShaderPreviewParameter(
                        prm.Name,
                        prm.RawType,
                        (int)prm.RowCount,
                        (int)prm.ColCount,
                        prm.RowCount > 1,
                        prm.ArraySize == 0 ? 1 : (int)prm.ArraySize,
                        (int)prm.Offset);
                }

                buffers[i] = new ShaderPreviewBuffer(layout.Name, binding.Slot, layout.ByteSize, parameters)
                {
                    DescriptorSet = binding.DecodedBindPoint.DescriptorSet
                };
            }

            var textures = new ShaderPreviewTextureBinding[kernel.Textures.Count];
            for (int i = 0; i < kernel.Textures.Count; i++)
            {
                var binding = kernel.Textures[i];
                if (binding.Slot < 0)
                {
                    throw BindError(kernel.KernelName, binding);
                }
                var dimension = Enum.IsDefined((ShaderPreviewTextureDimension)binding.TextureDimension)
                    ? (ShaderPreviewTextureDimension)binding.TextureDimension
                    : ShaderPreviewTextureDimension.Texture2D;
                textures[i] = new ShaderPreviewTextureBinding(binding.Name, binding.Slot, binding.SecondaryBindPoint, dimension)
                {
                    DescriptorSet = binding.DecodedBindPoint.DescriptorSet
                };
            }

            var counters = new List<ShaderPreviewComputeCounterBinding>();
            var indirectArgs = new List<ShaderPreviewComputeIndirectArgsBinding>();

            var inputs = new ShaderPreviewStructuredBufferBinding[kernel.InBuffers.Count];
            for (int i = 0; i < kernel.InBuffers.Count; i++)
            {
                var binding = kernel.InBuffers[i];
                if (binding.Slot < 0)
                {
                    throw BindError(kernel.KernelName, binding);
                }
                inputs[i] = new ShaderPreviewStructuredBufferBinding(binding.Name, binding.Slot)
                {
                    DescriptorSet = binding.DecodedBindPoint.DescriptorSet
                };
                if (binding.InferredKind == ComputeShaderResourceKind.IndirectArgumentsBuffer)
                {
                    indirectArgs.Add(new ShaderPreviewComputeIndirectArgsBinding(binding.Name, binding.Slot, IsReadWrite: false));
                }
            }

            var outputs = new ShaderPreviewComputeOutput[kernel.OutBuffers.Count];
            for (int i = 0; i < kernel.OutBuffers.Count; i++)
            {
                var binding = kernel.OutBuffers[i];
                if (binding.Slot < 0)
                {
                    throw BindError(kernel.KernelName, binding);
                }

                ShaderPreviewTextureDimension? texDim = binding.TextureDimension >= 0 && Enum.IsDefined((ShaderPreviewTextureDimension)binding.TextureDimension)
                    ? (ShaderPreviewTextureDimension)binding.TextureDimension
                    : null;

                var previewKind = binding.InferredKind switch
                {
                    ComputeShaderResourceKind.RWTexture => ShaderPreviewComputeBufferKind.RWTexture,
                    ComputeShaderResourceKind.IndirectArgumentsBuffer => ShaderPreviewComputeBufferKind.IndirectArgsBuffer,
                    ComputeShaderResourceKind.CounterStructuredBuffer => ShaderPreviewComputeBufferKind.CounterBuffer,
                    ComputeShaderResourceKind.AppendStructuredBuffer or ComputeShaderResourceKind.ConsumeStructuredBuffer => ShaderPreviewComputeBufferKind.AppendConsumeBuffer,
                    ComputeShaderResourceKind.RWByteAddressBuffer => ShaderPreviewComputeBufferKind.RWByteAddressBuffer,
                    ComputeShaderResourceKind.ByteAddressBuffer => ShaderPreviewComputeBufferKind.ByteAddressBuffer,
                    ComputeShaderResourceKind.StructuredBuffer => ShaderPreviewComputeBufferKind.StructuredBuffer,
                    _ => texDim.HasValue ? ShaderPreviewComputeBufferKind.RWTexture : ShaderPreviewComputeBufferKind.RWStructuredBuffer
                };

                if (binding.CounterSlot >= 0 || previewKind is ShaderPreviewComputeBufferKind.AppendConsumeBuffer or ShaderPreviewComputeBufferKind.CounterBuffer)
                {
                    counters.Add(new ShaderPreviewComputeCounterBinding(
                        binding.Name,
                        binding.Slot,
                        binding.CounterSlot >= 0 ? binding.CounterSlot : binding.Slot));
                }

                if (previewKind == ShaderPreviewComputeBufferKind.IndirectArgsBuffer)
                {
                    indirectArgs.Add(new ShaderPreviewComputeIndirectArgsBinding(binding.Name, binding.Slot, IsReadWrite: true));
                }

                outputs[i] = new ShaderPreviewComputeOutput(binding.Name, binding.Slot, texDim)
                {
                    Kind = previewKind,
                    CounterSlot = binding.CounterSlot
                };
            }

            // Include GLSL atomic_uint counters reflected from source text
            if (irFormat is ShaderIrFormat.GlslCore or ShaderIrFormat.GlslEs)
            {
                foreach (var reflected in kernel.BytecodeReflection.Resources)
                {
                    if (reflected.Kind == ComputeShaderResourceKind.CounterStructuredBuffer &&
                        !counters.Any(c => string.Equals(c.BufferName, reflected.Name, StringComparison.Ordinal)))
                    {
                        counters.Add(new ShaderPreviewComputeCounterBinding(reflected.Name, reflected.BindPoint, reflected.BindPoint));
                    }
                }
            }

            var inlineSamplers = new ShaderPreviewSamplerBinding[kernel.BuiltinSamplers.Count];
            for (int i = 0; i < kernel.BuiltinSamplers.Count; i++)
            {
                var s = kernel.BuiltinSamplers[i];
                inlineSamplers[i] = ShaderPreviewReader.ReadInlineSampler(s.RawSamplerState, s.Slot, maxSlot: Math.Max(16, s.Slot + 1));
            }

            var stage = new ShaderPreviewStage(decodedCode, buffers, textures)
            {
                StructuredBuffers = inputs,
                InlineSamplers = inlineSamplers,
                EntryPoint = kernel.KernelName
            };

            return new ShaderPreviewComputeKernel(m_Name, kernel.KernelName, stage, tx, ty, tz, outputs)
            {
                Renderer = variant.Renderer,
                Platform = variant.Platform,
                IrFormat = irFormat,
                SourceText = sourceText,
                Keywords = kernel.Keywords,
                Counters = counters.ToArray(),
                IndirectArgsBuffers = indirectArgs.ToArray()
            };
        }

        private InvalidDataException BindError(string kernelName, ComputeShaderResourceReport binding) =>
            new($"Invalid resource '{binding.Name}' (rawSlot={binding.RawBindPoint}, slot={binding.Slot}, secondary={binding.SecondaryBindPoint}, dim={binding.TextureDimension}) in compute kernel '{m_Name}/{kernelName}'.");

        private static byte[] DecodePayload(
            ComputeShaderRenderer renderer,
            ReadOnlySpan<byte> rawCode,
            ComputeShaderBytecodeFormat detectedFormat,
            out ShaderIrFormat irFormat,
            out string? sourceText)
        {
            sourceText = null;

            switch (detectedFormat)
            {
                case ComputeShaderBytecodeFormat.Dxbc:
                    irFormat = ShaderIrFormat.Dxbc;
                    return rawCode.ToArray();

                case ComputeShaderBytecodeFormat.Dxil:
                    irFormat = ShaderIrFormat.Dxil;
                    return rawCode.ToArray();

                case ComputeShaderBytecodeFormat.SpirV:
                case ComputeShaderBytecodeFormat.SmolV:
                    if (!ComputeShaderInspector.TryDecodeSpirVPayload(rawCode, renderer, out var decodedSpirV, out _, out var err))
                    {
                        throw new InvalidDataException(err ?? "Invalid SPIR-V/SMOL-V compute shader payload.");
                    }
                    irFormat = ShaderIrFormat.SpirV;
                    return decodedSpirV;

                case ComputeShaderBytecodeFormat.MetalLib:
                    irFormat = ShaderIrFormat.MetalAir;
                    return rawCode.ToArray();

                case ComputeShaderBytecodeFormat.MetalMsl:
                    irFormat = ShaderIrFormat.MetalSource;
                    sourceText = ComputeShaderInspector.ExtractMetalSourceText(rawCode);
                    return rawCode.ToArray();

                case ComputeShaderBytecodeFormat.Glsl:
                    irFormat = renderer == ComputeShaderRenderer.OpenGLES30 ? ShaderIrFormat.GlslEs : ShaderIrFormat.GlslCore;
                    sourceText = Utf8NoBom.GetString(rawCode).TrimEnd('\0');
                    return rawCode.ToArray();

                case ComputeShaderBytecodeFormat.WgslGwcs:
                    irFormat = ShaderIrFormat.Wgsl;
                    if (ComputeShaderInspector.TryExtractGwcsWgsl(rawCode, out _, out var wgsl))
                    {
                        sourceText = wgsl;
                    }
                    return rawCode.ToArray();

                case ComputeShaderBytecodeFormat.Wgsl:
                    irFormat = ShaderIrFormat.Wgsl;
                    sourceText = Utf8NoBom.GetString(rawCode).TrimEnd('\0');
                    return rawCode.ToArray();

                default:
                    if (renderer is ComputeShaderRenderer.Direct3D11 or ComputeShaderRenderer.Direct3D12)
                    {
                        throw new InvalidDataException($"{renderer} compute kernel payload does not contain a valid DXBC/DXIL container.");
                    }
                    if (renderer == ComputeShaderRenderer.Vulkan)
                    {
                        throw new InvalidDataException("Vulkan compute kernel payload does not contain valid SPIR-V or SMOL-V bytecode.");
                    }
                    irFormat = ShaderIrFormat.Unknown;
                    return rawCode.ToArray();
            }
        }

        private static ShaderIrFormat DetectVariantIrFormat(ComputeShaderVariantReport variant)
        {
            for (int p = 0; p < variant.KernelParents.Count; p++)
            {
                var uvs = variant.KernelParents[p].UniqueVariants;
                for (int u = 0; u < uvs.Count; u++)
                {
                    if (uvs[u].BytecodeFormat != ComputeShaderBytecodeFormat.Empty)
                    {
                        return MapBytecodeFormatToIr(variant.TargetRenderer, uvs[u].BytecodeFormat);
                    }
                }
            }

            return variant.TargetRenderer switch
            {
                ComputeShaderRenderer.Direct3D11 => ShaderIrFormat.Dxbc,
                ComputeShaderRenderer.Direct3D12 => ShaderIrFormat.Dxil,
                ComputeShaderRenderer.Vulkan => ShaderIrFormat.SpirV,
                ComputeShaderRenderer.OpenGLCore or ComputeShaderRenderer.OpenGL => ShaderIrFormat.GlslCore,
                ComputeShaderRenderer.OpenGLES30 => ShaderIrFormat.GlslEs,
                ComputeShaderRenderer.Metal => ShaderIrFormat.MetalSource,
                ComputeShaderRenderer.WebGpu => ShaderIrFormat.Wgsl,
                _ => ShaderIrFormat.Unknown
            };
        }

        private static ShaderIrFormat MapBytecodeFormatToIr(ComputeShaderRenderer renderer, ComputeShaderBytecodeFormat fmt) => fmt switch
        {
            ComputeShaderBytecodeFormat.Dxbc => ShaderIrFormat.Dxbc,
            ComputeShaderBytecodeFormat.Dxil => ShaderIrFormat.Dxil,
            ComputeShaderBytecodeFormat.SpirV or ComputeShaderBytecodeFormat.SmolV => ShaderIrFormat.SpirV,
            ComputeShaderBytecodeFormat.Glsl => renderer == ComputeShaderRenderer.OpenGLES30 ? ShaderIrFormat.GlslEs : ShaderIrFormat.GlslCore,
            ComputeShaderBytecodeFormat.MetalMsl => ShaderIrFormat.MetalSource,
            ComputeShaderBytecodeFormat.MetalLib => ShaderIrFormat.MetalAir,
            ComputeShaderBytecodeFormat.WgslGwcs or ComputeShaderBytecodeFormat.Wgsl => ShaderIrFormat.Wgsl,
            _ => ShaderIrFormat.Unknown
        };

        private static bool TryMapPreviewRendererToPlatform(ComputeShaderRenderer renderer, out ShaderCompilerPlatform platform)
        {
            switch (renderer)
            {
                case ComputeShaderRenderer.Direct3D11:
                    platform = ShaderCompilerPlatform.D3D11;
                    return true;
                case ComputeShaderRenderer.Direct3D12:
                    platform = ShaderCompilerPlatform.D3D12;
                    return true;
                case ComputeShaderRenderer.Vulkan:
                    platform = ShaderCompilerPlatform.Vulkan;
                    return true;
                case ComputeShaderRenderer.OpenGLCore:
                    platform = ShaderCompilerPlatform.OpenGLCore;
                    return true;
                case ComputeShaderRenderer.OpenGLES30:
                    platform = ShaderCompilerPlatform.GLES3Plus;
                    return true;
                case ComputeShaderRenderer.Metal:
                    platform = ShaderCompilerPlatform.Metal;
                    return true;
                case ComputeShaderRenderer.WebGpu:
                    platform = ShaderCompilerPlatform.WebGPU;
                    return true;
                default:
                    platform = ShaderCompilerPlatform.None;
                    return false;
            }
        }

        private static bool IsVersionAtLeast(int[] ver, int major, int minor) =>
            ver.Length > 0 && (ver[0] > major || (ver[0] == major && (ver.Length > 1 ? ver[1] : 0) >= minor));

        private sealed record ParsedVariant(
            ComputeShaderRenderer Renderer,
            ShaderCompilerPlatform Platform,
            int TargetLevel,
            ShaderIrFormat IrFormat,
            Dictionary<string, ComputeShaderKernelParentReport> Kernels);
    }
}
