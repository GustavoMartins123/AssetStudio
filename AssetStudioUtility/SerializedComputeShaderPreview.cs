#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Smolv;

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
        WebGpu = 28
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
        private const uint SpirVMagic = 0x07230203u;
        private const uint SmolvMagic = 0x534D4F4Cu; // 'LOMS' little-endian
        private const uint MetalHeaderFourCc = 0xF00DCAFEu;
        private const uint MetalLibMagic = 0x424C544Du; // 'MTLB'
        private const uint LlvmBitcodeMagic = 0xDEC04342u;
        private const uint LlvmBitcodeWrapperMagic = 0x0B17C0DEu;

        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);
        private static readonly Regex GlslLocalSizeRegex = new(
            @"layout\s*\([^)]*local_size_x\s*=\s*(\d+)(?:[^)]*local_size_y\s*=\s*(\d+))?(?:[^)]*local_size_z\s*=\s*(\d+))?",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex GlslAtomicCounterRegex = new(
            @"\batomic_uint\s+([A-Za-z_][A-Za-z0-9_]*)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex MetalNumThreadsRegex = new(
            @"numthreads\s*\(\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)\s*\)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private sealed class ComputeAssetHeader : NamedObject
        {
            public ComputeAssetHeader(ObjectReader reader) : base(reader)
            {
            }
        }

        private readonly List<ParsedVariant> _variants = new();
        private readonly List<ShaderPreviewComputeVariantInfo> _variantInfos = new();
        private readonly ParsedVariant? _defaultVariant;

        public string m_Name { get; }
        public int[] version { get; }
        public IReadOnlyList<ShaderPreviewComputeVariantInfo> Variants => _variantInfos;
        public IReadOnlyList<ShaderCompilerPlatform> SupportedPlatforms => _variants.Select(static v => v.Platform).Distinct().ToArray();

        private SerializedComputeShaderPreview(ObjectReader reader, TargetGraphicsBackend? preferredBackend)
        {
            var header = new ComputeAssetHeader(reader);
            m_Name = header.m_Name ?? string.Empty;
            version = header.version;
            ParseAllVariants(reader, version, preferredBackend, out _defaultVariant);
        }

        private SerializedComputeShaderPreview(string name, int[] unityVersion, byte[] payload, TargetGraphicsBackend? preferredBackend)
        {
            m_Name = name;
            version = unityVersion;
            using var ms = new MemoryStream(payload, writable: false);
            using var br = new EndianBinaryReader(ms, EndianType.LittleEndian);
            ParseVariantsFromBinaryReader(br, payload.LongLength, unityVersion, preferredBackend, out _defaultVariant);
        }

        public static SerializedComputeShaderPreview Read(Object asset, TargetGraphicsBackend? preferredBackend = null)
        {
            ArgumentNullException.ThrowIfNull(asset);
            if (asset.type != ClassIDType.ComputeShader)
            {
                throw new InvalidDataException("The compute resource does not reference a ComputeShader asset.");
            }
            if (!SupportsVersion(asset.version))
            {
                throw new NotSupportedException(
                    $"Unsupported Unity version {string.Join(".", asset.version)} for ComputeShader preview (supported: Unity 5.x through 6000.x+).");
            }
            var file = asset.assetsFile;
            using var stream = file.reader.Clone();
            return new SerializedComputeShaderPreview(new ObjectReader(stream, file, file.ObjectInfoDic[asset.m_PathID]), preferredBackend);
        }

        public static SerializedComputeShaderPreview ReadFromPayload(
            string shaderName,
            int[] unityVersion,
            byte[] serializedVariantsPayload,
            TargetGraphicsBackend? preferredBackend = null)
        {
            ArgumentNullException.ThrowIfNull(unityVersion);
            ArgumentNullException.ThrowIfNull(serializedVariantsPayload);
            if (!SupportsVersion(unityVersion))
            {
                throw new NotSupportedException(
                    $"Unsupported Unity version {string.Join(".", unityVersion)} for ComputeShader preview (supported: Unity 5.x through 6000.x+).");
            }
            return new SerializedComputeShaderPreview(shaderName ?? string.Empty, unityVersion, serializedVariantsPayload, preferredBackend);
        }

        public static bool SupportsVersion(int[]? unityVersion) =>
            unityVersion is [>= 5 and <= 5, ..]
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
                    : string.Join(", ", _variants.Select(v => v.Platform.ToString()).Distinct());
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

            string available = string.Join(", ", _variants.Select(v => v.Platform.ToString()).Distinct());
            throw new NotSupportedException(
                $"ComputeShader '{m_Name}' has no compatible variant for backend {backend.Value}. Available supported platforms: [{available}].");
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

        private void ParseAllVariants(ObjectReader reader, int[] unityVersion, TargetGraphicsBackend? preferredBackend, out ParsedVariant? defaultVariant)
        {
            long objectEnd = reader.byteStart + reader.byteSize;
            ParseVariantsFromBinaryReader(reader, objectEnd, unityVersion, preferredBackend, out defaultVariant);
            if (reader.Position != objectEnd)
            {
                // Unity 2020.2+ may trail with optional m_HasErrors (bool + align) or empty padding bytes.
                long remaining = objectEnd - reader.Position;
                if (remaining == 4)
                {
                    reader.ReadInt32();
                }
                else if (remaining > 0 && remaining <= 16)
                {
                    reader.ReadBytes((int)remaining);
                }
                else if (remaining != 0)
                {
                    throw new InvalidDataException($"ComputeShader '{m_Name}' has an unexpected serialized layout ({remaining} unread bytes).");
                }
            }
        }

        private void ParseVariantsFromBinaryReader(
            EndianBinaryReader reader,
            long streamEnd,
            int[] unityVersion,
            TargetGraphicsBackend? preferredBackend,
            out ParsedVariant? defaultVariant)
        {
            bool is2020OrUp = IsVersionAtLeast(unityVersion, 2020, 1);
            bool is2020_2OrUp = IsVersionAtLeast(unityVersion, 2020, 2);
            bool is2021_2OrUp = IsVersionAtLeast(unityVersion, 2021, 2);
            bool is2018OrUp = IsVersionAtLeast(unityVersion, 2018, 1);
            bool is2017OrUp = IsVersionAtLeast(unityVersion, 2017, 1);
            bool hasBuiltinSamplers = IsVersionAtLeast(unityVersion, 5, 4);

            int variantCount = ReadCount(reader, streamEnd, 12);
            for (int v = 0; v < variantCount; v++)
            {
                int rawRenderer = reader.ReadInt32();
                var renderer = (ComputeShaderRenderer)rawRenderer;
                int targetLevel = reader.ReadInt32();

                List<KernelGroup> kernelGroups;
                if (is2020OrUp)
                {
                    int parentCount = ReadCount(reader, streamEnd, 16);
                    kernelGroups = new List<KernelGroup>(parentCount);
                    for (int p = 0; p < parentCount; p++)
                    {
                        kernelGroups.Add(ReadKernelParent2020(reader, streamEnd, is2021_2OrUp, hasBuiltinSamplers));
                    }
                }
                else
                {
                    int kernelCount = ReadCount(reader, streamEnd, 20);
                    kernelGroups = new List<KernelGroup>(kernelCount);
                    for (int k = 0; k < kernelCount; k++)
                    {
                        var kernel = ReadKernelLegacy(reader, streamEnd, is2018OrUp, hasBuiltinSamplers);
                        kernelGroups.Add(new KernelGroup(kernel.Name, [kernel]));
                    }
                }

                int cbCount = ReadCount(reader, streamEnd, 12);
                var layouts = new ShaderPreviewBuffer[cbCount];
                for (int c = 0; c < cbCount; c++)
                {
                    layouts[c] = ReadBufferLayout(reader, streamEnd, hasStructs: is2020_2OrUp);
                }

                bool resolved = true;
                if (is2017OrUp)
                {
                    resolved = reader.ReadBoolean();
                    reader.AlignStream();
                }

                bool isSupported = TryMapRendererToPlatform(renderer, out var platform);
                ShaderIrFormat detectedIr = DetectVariantIrFormat(renderer, kernelGroups);

                if (!isSupported)
                {
                    _variantInfos.Add(new ShaderPreviewComputeVariantInfo(
                        renderer,
                        ShaderCompilerPlatform.None,
                        targetLevel,
                        detectedIr,
                        kernelGroups.Count,
                        layouts.Length,
                        resolved,
                        IsSupported: false,
                        DiagnosticMessage: $"Unsupported ComputeShader renderer '{renderer}' ({rawRenderer})."));
                    continue;
                }

                if (!resolved || kernelGroups.Count == 0)
                {
                    if (renderer == ComputeShaderRenderer.Direct3D11 && !is2020OrUp)
                    {
                        throw new InvalidDataException($"ComputeShader '{m_Name}' has an invalid Direct3D 11 variant.");
                    }

                    _variantInfos.Add(new ShaderPreviewComputeVariantInfo(
                        renderer,
                        platform,
                        targetLevel,
                        detectedIr,
                        kernelGroups.Count,
                        layouts.Length,
                        resolved,
                        IsSupported: false,
                        DiagnosticMessage: !resolved
                            ? $"ComputeShader '{m_Name}' {renderer} variant has unresolved resource bindings."
                            : $"ComputeShader '{m_Name}' {renderer} variant declares zero kernels."));
                    continue;
                }

                var layoutMap = new Dictionary<string, ShaderPreviewBuffer>(layouts.Length, StringComparer.Ordinal);
                for (int c = 0; c < layouts.Length; c++)
                {
                    layoutMap[layouts[c].Name] = layouts[c];
                }

                var kernelMap = new Dictionary<string, KernelGroup>(kernelGroups.Count, StringComparer.Ordinal);
                foreach (var group in kernelGroups)
                {
                    if (!kernelMap.TryAdd(group.Name, group))
                    {
                        throw new InvalidDataException($"ComputeShader '{m_Name}' contains duplicate kernel '{group.Name}'.");
                    }
                }

                if (renderer == ComputeShaderRenderer.Direct3D11 && _variants.Any(existing => existing.Renderer == ComputeShaderRenderer.Direct3D11) && !is2020OrUp)
                {
                    throw new InvalidDataException($"ComputeShader '{m_Name}' has an invalid duplicate Direct3D 11 variant.");
                }

                var parsed = new ParsedVariant(renderer, platform, targetLevel, detectedIr, kernelMap, layoutMap);
                _variants.Add(parsed);
                _variantInfos.Add(new ShaderPreviewComputeVariantInfo(
                    renderer,
                    platform,
                    targetLevel,
                    detectedIr,
                    kernelMap.Count,
                    layouts.Length,
                    resolved,
                    IsSupported: true));
            }

            if (_variants.Count == 0)
            {
                throw BuildNoSupportedVariantException();
            }

            defaultVariant = SelectDefaultVariant(preferredBackend);
        }

        private ParsedVariant SelectDefaultVariant(TargetGraphicsBackend? preferredBackend)
        {
            if (preferredBackend.HasValue)
            {
                return SelectVariant(preferredBackend);
            }

            // Default preference preserves Direct3D 11 compatibility first, then D3D12, Vulkan, OpenGLCore, GLES3, Metal.
            ReadOnlySpan<ComputeShaderRenderer> order =
            [
                ComputeShaderRenderer.Direct3D11,
                ComputeShaderRenderer.Direct3D12,
                ComputeShaderRenderer.Vulkan,
                ComputeShaderRenderer.OpenGLCore,
                ComputeShaderRenderer.OpenGLES30,
                ComputeShaderRenderer.Metal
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

        private ShaderPreviewComputeKernel GetKernelFromVariant(ParsedVariant variant, string name, IReadOnlySet<string>? keywords)
        {
            if (!variant.Kernels.TryGetValue(name, out var group) || group.Variants.Length == 0)
            {
                throw new NotSupportedException($"ComputeShader '{m_Name}' has no {variant.Platform} kernel '{name}'.");
            }

            var selected = SelectKernelSubVariant(group, keywords);
            return Prepare(variant, selected);
        }

        private static Kernel SelectKernelSubVariant(KernelGroup group, IReadOnlySet<string>? keywords)
        {
            if (group.Variants.Length == 1 || keywords == null || keywords.Count == 0)
            {
                return group.Variants[0];
            }

            Kernel best = group.Variants[0];
            int bestScore = int.MinValue;
            for (int i = 0; i < group.Variants.Length; i++)
            {
                var candidate = group.Variants[i];
                int score = 0;
                for (int k = 0; k < candidate.Keywords.Length; k++)
                {
                    score += keywords.Contains(candidate.Keywords[k]) ? 4 : -1;
                }
                if (score > bestScore)
                {
                    bestScore = score;
                    best = candidate;
                }
            }
            return best;
        }

        private ShaderPreviewComputeKernel Prepare(ParsedVariant variant, Kernel kernel)
        {
            if (string.IsNullOrEmpty(kernel.Name) || kernel.Code.Length == 0)
            {
                throw new InvalidDataException($"ComputeShader '{m_Name}' has an empty or unnamed kernel '{kernel.Name}'.");
            }

            byte[] decodedCode = DecodePayload(variant.Renderer, kernel.Code, out var irFormat, out string? sourceText);
            var (tx, ty, tz) = ResolveThreadGroupSize(kernel, irFormat, decodedCode, sourceText);

            if (tx == 0 || ty == 0 || tz == 0)
            {
                throw new InvalidDataException($"ComputeShader '{m_Name}' kernel '{kernel.Name}' has invalid zero thread group size ({tx}, {ty}, {tz}).");
            }

            var buffers = new ShaderPreviewBuffer[kernel.Buffers.Length];
            for (int i = 0; i < kernel.Buffers.Length; i++)
            {
                var binding = kernel.Buffers[i];
                if (binding.Slot < 0 || !variant.Layouts.TryGetValue(binding.Name, out var layout) || layout.Size <= 0)
                {
                    throw BindError(kernel.Name, binding);
                }
                buffers[i] = layout with { Slot = binding.Slot };
            }

            var textures = new ShaderPreviewTextureBinding[kernel.Textures.Length];
            for (int i = 0; i < kernel.Textures.Length; i++)
            {
                var binding = kernel.Textures[i];
                var dimension = Enum.IsDefined((ShaderPreviewTextureDimension)binding.Dimension)
                    ? (ShaderPreviewTextureDimension)binding.Dimension
                    : ShaderPreviewTextureDimension.Texture2D;
                if (binding.Slot < 0)
                {
                    throw BindError(kernel.Name, binding);
                }
                textures[i] = new ShaderPreviewTextureBinding(binding.Name, binding.Slot, binding.SamplerSlot, dimension);
            }

            var counters = new List<ShaderPreviewComputeCounterBinding>();
            var indirectArgs = new List<ShaderPreviewComputeIndirectArgsBinding>();

            var inputs = new ShaderPreviewStructuredBufferBinding[kernel.Inputs.Length];
            for (int i = 0; i < kernel.Inputs.Length; i++)
            {
                var binding = kernel.Inputs[i];
                if (binding.Slot < 0)
                {
                    throw BindError(kernel.Name, binding);
                }
                inputs[i] = new ShaderPreviewStructuredBufferBinding(binding.Name, binding.Slot);
                if (LooksLikeIndirectArgsBuffer(binding.Name))
                {
                    indirectArgs.Add(new ShaderPreviewComputeIndirectArgsBinding(binding.Name, binding.Slot, IsReadWrite: false));
                }
            }

            var dxbcCounterSlots = irFormat is ShaderIrFormat.Dxbc or ShaderIrFormat.Dxil
                ? InspectDxbcUavCounterSlots(decodedCode)
                : null;

            var outputs = new ShaderPreviewComputeOutput[kernel.Outputs.Length];
            for (int i = 0; i < kernel.Outputs.Length; i++)
            {
                var binding = kernel.Outputs[i];
                if (binding.Slot < 0)
                {
                    throw BindError(kernel.Name, binding);
                }
                ShaderPreviewTextureDimension? texDim = binding.Dimension >= 0 && Enum.IsDefined((ShaderPreviewTextureDimension)binding.Dimension)
                    ? (ShaderPreviewTextureDimension)binding.Dimension
                    : null;

                bool hasDxbcCounter = dxbcCounterSlots != null && dxbcCounterSlots.Contains(binding.Slot);
                bool hasSecondaryCounter = binding.SamplerSlot >= 0 && !texDim.HasValue;
                bool nameIndicatesCounter = LooksLikeCounterOrAppendBuffer(binding.Name);
                bool isIndirect = !texDim.HasValue && LooksLikeIndirectArgsBuffer(binding.Name);
                bool isRaw = !texDim.HasValue && LooksLikeRawByteAddressBuffer(binding.Name);

                var kind = texDim.HasValue
                    ? ShaderPreviewComputeBufferKind.RWTexture
                    : isIndirect
                        ? ShaderPreviewComputeBufferKind.IndirectArgsBuffer
                        : (hasDxbcCounter || hasSecondaryCounter || nameIndicatesCounter)
                            ? (binding.Name.Contains("Counter", StringComparison.OrdinalIgnoreCase)
                                ? ShaderPreviewComputeBufferKind.CounterBuffer
                                : ShaderPreviewComputeBufferKind.AppendConsumeBuffer)
                            : isRaw
                                ? ShaderPreviewComputeBufferKind.RWByteAddressBuffer
                                : ShaderPreviewComputeBufferKind.RWStructuredBuffer;

                int counterSlot = hasSecondaryCounter ? binding.SamplerSlot : (hasDxbcCounter ? binding.Slot : -1);
                if (counterSlot >= 0 || kind is ShaderPreviewComputeBufferKind.AppendConsumeBuffer or ShaderPreviewComputeBufferKind.CounterBuffer)
                {
                    counters.Add(new ShaderPreviewComputeCounterBinding(binding.Name, binding.Slot, counterSlot >= 0 ? counterSlot : binding.Slot));
                }
                if (isIndirect)
                {
                    indirectArgs.Add(new ShaderPreviewComputeIndirectArgsBinding(binding.Name, binding.Slot, IsReadWrite: true));
                }

                outputs[i] = new ShaderPreviewComputeOutput(binding.Name, binding.Slot, texDim)
                {
                    Kind = kind,
                    CounterSlot = counterSlot
                };
            }

            if (sourceText != null && irFormat is ShaderIrFormat.GlslCore or ShaderIrFormat.GlslEs)
            {
                foreach (Match m in GlslAtomicCounterRegex.Matches(sourceText))
                {
                    string counterName = m.Groups[1].Value;
                    if (!counters.Any(c => string.Equals(c.BufferName, counterName, StringComparison.Ordinal)))
                    {
                        counters.Add(new ShaderPreviewComputeCounterBinding(counterName, 0, 0));
                    }
                }
            }

            var stage = new ShaderPreviewStage(decodedCode, buffers, textures)
            {
                StructuredBuffers = inputs,
                InlineSamplers = kernel.Samplers.Select(static binding => ShaderPreviewReader.ReadInlineSampler(binding.sampler, binding.bindPoint)).ToArray(),
                EntryPoint = kernel.Name
            };

            return new ShaderPreviewComputeKernel(m_Name, kernel.Name, stage, tx, ty, tz, outputs)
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

        private InvalidDataException BindError(string kernelName, Resource binding) =>
            new($"Invalid resource '{binding.Name}' (slot={binding.Slot}, secondary={binding.SamplerSlot}, dim={binding.Dimension}) in compute kernel '{m_Name}/{kernelName}'.");

        private static byte[] DecodePayload(
            ComputeShaderRenderer renderer,
            byte[] rawCode,
            out ShaderIrFormat irFormat,
            out string? sourceText)
        {
            sourceText = null;
            if (rawCode.Length >= 4)
            {
                uint magic = BinaryPrimitives.ReadUInt32LittleEndian(rawCode);
                if (rawCode.AsSpan(0, 4).SequenceEqual("DXBC"u8))
                {
                    irFormat = ContainsDxilChunk(rawCode) ? ShaderIrFormat.Dxil : ShaderIrFormat.Dxbc;
                    return rawCode;
                }
                if (magic == SpirVMagic)
                {
                    irFormat = ShaderIrFormat.SpirV;
                    return rawCode;
                }
                if (magic == SmolvMagic)
                {
                    int decodedSize = SmolvDecoder.GetDecodedBufferSize(rawCode);
                    if (decodedSize <= 0 || (decodedSize & 3) != 0)
                    {
                        throw new InvalidDataException("Invalid SMOL-V compute shader payload.");
                    }
                    var decoded = new byte[decodedSize];
                    if (!SmolvDecoder.Decode(rawCode, decoded))
                    {
                        throw new InvalidDataException("Failed to decode SMOL-V compute shader payload to SPIR-V.");
                    }
                    irFormat = ShaderIrFormat.SpirV;
                    return decoded;
                }
                if (magic is MetalLibMagic or LlvmBitcodeMagic or LlvmBitcodeWrapperMagic)
                {
                    irFormat = ShaderIrFormat.MetalAir;
                    return rawCode;
                }
                if (magic == MetalHeaderFourCc)
                {
                    // Unity Metal wrapper header: 4B magic + null-terminated entry/source payload.
                    int payloadStart = 4;
                    while (payloadStart < rawCode.Length && rawCode[payloadStart] == 0) payloadStart++;
                    if (payloadStart + 4 <= rawCode.Length)
                    {
                        uint innerMagic = BinaryPrimitives.ReadUInt32LittleEndian(rawCode.AsSpan(payloadStart));
                        if (innerMagic is MetalLibMagic or LlvmBitcodeMagic or LlvmBitcodeWrapperMagic)
                        {
                            irFormat = ShaderIrFormat.MetalAir;
                            return rawCode[payloadStart..];
                        }
                    }
                    sourceText = Utf8NoBom.GetString(rawCode, payloadStart, rawCode.Length - payloadStart).TrimEnd('\0');
                    irFormat = ShaderIrFormat.MetalSource;
                    return rawCode;
                }
            }

            if (renderer == ComputeShaderRenderer.Vulkan)
            {
                // Some Unity Vulkan compute blobs prepend a small header before SPIR-V or SMOL-V magic.
                for (int offset = 4; offset <= Math.Min(64, rawCode.Length - 20); offset += 4)
                {
                    uint w = BinaryPrimitives.ReadUInt32LittleEndian(rawCode.AsSpan(offset));
                    if (w == SpirVMagic)
                    {
                        irFormat = ShaderIrFormat.SpirV;
                        return rawCode[offset..];
                    }
                    if (w == SmolvMagic)
                    {
                        var slice = rawCode[offset..];
                        int decodedSize = SmolvDecoder.GetDecodedBufferSize(slice);
                        if (decodedSize > 0 && (decodedSize & 3) == 0)
                        {
                            var decoded = new byte[decodedSize];
                            if (SmolvDecoder.Decode(slice, decoded))
                            {
                                irFormat = ShaderIrFormat.SpirV;
                                return decoded;
                            }
                        }
                    }
                }
                throw new InvalidDataException("Vulkan compute kernel payload does not contain valid SPIR-V or SMOL-V bytecode.");
            }

            if (renderer is ComputeShaderRenderer.OpenGLCore or ComputeShaderRenderer.OpenGL)
            {
                irFormat = ShaderIrFormat.GlslCore;
                sourceText = Utf8NoBom.GetString(rawCode).TrimEnd('\0');
                return rawCode;
            }

            if (renderer == ComputeShaderRenderer.OpenGLES30)
            {
                irFormat = ShaderIrFormat.GlslEs;
                sourceText = Utf8NoBom.GetString(rawCode).TrimEnd('\0');
                return rawCode;
            }

            if (renderer == ComputeShaderRenderer.Metal)
            {
                irFormat = ShaderIrFormat.MetalSource;
                sourceText = Utf8NoBom.GetString(rawCode).TrimEnd('\0');
                return rawCode;
            }

            if (renderer is ComputeShaderRenderer.Direct3D11 or ComputeShaderRenderer.Direct3D12)
            {
                throw new InvalidDataException($"{renderer} compute kernel payload does not contain a valid DXBC/DXIL container.");
            }

            irFormat = ShaderIrFormat.Unknown;
            return rawCode;
        }

        private static (uint X, uint Y, uint Z) ResolveThreadGroupSize(
            Kernel kernel,
            ShaderIrFormat irFormat,
            byte[] decodedCode,
            string? sourceText)
        {
            if (kernel.Threads is [> 0, > 0, > 0])
            {
                return (kernel.Threads[0], kernel.Threads[1], kernel.Threads[2]);
            }

            if (irFormat == ShaderIrFormat.SpirV && TryReadSpirVLocalSize(decodedCode, out uint sx, out uint sy, out uint sz))
            {
                return (sx, sy, sz);
            }

            if (irFormat is ShaderIrFormat.Dxbc or ShaderIrFormat.Dxil && TryReadDxbcThreadGroupSize(decodedCode, out uint dx, out uint dy, out uint dz))
            {
                return (dx, dy, dz);
            }

            if (sourceText != null)
            {
                var glslMatch = GlslLocalSizeRegex.Match(sourceText);
                if (glslMatch.Success)
                {
                    uint gx = uint.Parse(glslMatch.Groups[1].Value, CultureInfo.InvariantCulture);
                    uint gy = glslMatch.Groups[2].Success ? uint.Parse(glslMatch.Groups[2].Value, CultureInfo.InvariantCulture) : 1u;
                    uint gz = glslMatch.Groups[3].Success ? uint.Parse(glslMatch.Groups[3].Value, CultureInfo.InvariantCulture) : 1u;
                    return (gx, gy, gz);
                }

                var mslMatch = MetalNumThreadsRegex.Match(sourceText);
                if (mslMatch.Success)
                {
                    return (
                        uint.Parse(mslMatch.Groups[1].Value, CultureInfo.InvariantCulture),
                        uint.Parse(mslMatch.Groups[2].Value, CultureInfo.InvariantCulture),
                        uint.Parse(mslMatch.Groups[3].Value, CultureInfo.InvariantCulture));
                }
            }

            return kernel.Threads.Length >= 3
                ? (kernel.Threads[0], kernel.Threads[1], kernel.Threads[2])
                : (1u, 1u, 1u);
        }

        private static bool ContainsDxilChunk(ReadOnlySpan<byte> dxbc)
        {
            if (dxbc.Length < 32 || !dxbc[..4].SequenceEqual("DXBC"u8))
            {
                return false;
            }
            uint chunkCount = BinaryPrimitives.ReadUInt32LittleEndian(dxbc[28..]);
            if (chunkCount > 64 || 32 + chunkCount * 4 > (uint)dxbc.Length)
            {
                return false;
            }
            for (uint i = 0; i < chunkCount; i++)
            {
                uint offset = BinaryPrimitives.ReadUInt32LittleEndian(dxbc[(int)(32 + i * 4)..]);
                if (offset <= (uint)(dxbc.Length - 8) && dxbc.Slice((int)offset, 4).SequenceEqual("DXIL"u8))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool TryReadDxbcThreadGroupSize(ReadOnlySpan<byte> dxbc, out uint x, out uint y, out uint z)
        {
            x = y = z = 0;
            if (!TryLocateDxbcChunk(dxbc, "SHEX"u8, out var program) && !TryLocateDxbcChunk(dxbc, "SHDR"u8, out program))
            {
                return false;
            }
            if (program.Length < 8 || (program.Length & 3) != 0)
            {
                return false;
            }
            int pos = 8;
            while (pos + 4 <= program.Length)
            {
                uint token = BinaryPrimitives.ReadUInt32LittleEndian(program[pos..]);
                uint opcode = token & 0x7FFu;
                uint words = (token >> 24) & 0x7Fu;
                if (words == 0 || pos + (int)words * 4 > program.Length)
                {
                    break;
                }
                // D3D11_SB_OPCODE_DCL_THREAD_GROUP == 155 (4 words: opcode, x, y, z)
                if (opcode == 155u && words >= 4u)
                {
                    x = BinaryPrimitives.ReadUInt32LittleEndian(program[(pos + 4)..]);
                    y = BinaryPrimitives.ReadUInt32LittleEndian(program[(pos + 8)..]);
                    z = BinaryPrimitives.ReadUInt32LittleEndian(program[(pos + 12)..]);
                    return x > 0 && y > 0 && z > 0;
                }
                pos += (int)words * 4;
            }
            return false;
        }

        private static HashSet<int>? InspectDxbcUavCounterSlots(ReadOnlySpan<byte> dxbc)
        {
            if (!TryLocateDxbcChunk(dxbc, "SHEX"u8, out var program))
            {
                return null;
            }
            HashSet<int>? slots = null;
            int pos = 8;
            while (pos + 4 <= program.Length)
            {
                uint token = BinaryPrimitives.ReadUInt32LittleEndian(program[pos..]);
                uint opcode = token & 0x7FFu;
                uint words = (token >> 24) & 0x7Fu;
                if (words == 0 || pos + (int)words * 4 > program.Length)
                {
                    break;
                }
                // DCL_UNORDERED_ACCESS_VIEW_STRUCTURED == 165, HasOrderPreservingCounter bit == (1 << 23)
                if (opcode == 165u && words >= 4u && (token & (1u << 23)) != 0)
                {
                    int slot = (int)BinaryPrimitives.ReadUInt32LittleEndian(program[(pos + 8)..]);
                    slots ??= new HashSet<int>();
                    slots.Add(slot);
                }
                pos += (int)words * 4;
            }
            return slots;
        }

        private static bool TryLocateDxbcChunk(ReadOnlySpan<byte> dxbc, ReadOnlySpan<byte> fourCc, out ReadOnlySpan<byte> payload)
        {
            payload = default;
            if (dxbc.Length < 32 || !dxbc[..4].SequenceEqual("DXBC"u8))
            {
                return false;
            }
            uint chunkCount = BinaryPrimitives.ReadUInt32LittleEndian(dxbc[28..]);
            if (chunkCount > 64 || 32 + chunkCount * 4 > (uint)dxbc.Length)
            {
                return false;
            }
            for (uint i = 0; i < chunkCount; i++)
            {
                uint offset = BinaryPrimitives.ReadUInt32LittleEndian(dxbc[(int)(32 + i * 4)..]);
                if (offset + 8 > (uint)dxbc.Length)
                {
                    continue;
                }
                var chunk = dxbc[(int)offset..];
                uint len = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
                if (len > (uint)(chunk.Length - 8))
                {
                    continue;
                }
                if (chunk[..4].SequenceEqual(fourCc))
                {
                    payload = chunk.Slice(8, (int)len);
                    return true;
                }
            }
            return false;
        }

        private static bool TryReadSpirVLocalSize(ReadOnlySpan<byte> spirv, out uint x, out uint y, out uint z)
        {
            x = y = z = 0;
            if (spirv.Length < 20 || (spirv.Length & 3) != 0)
            {
                return false;
            }
            var words = MemoryMarshal.Cast<byte, uint>(spirv);
            if (words[0] != SpirVMagic)
            {
                return false;
            }
            int pos = 5;
            while (pos < words.Length)
            {
                uint header = words[pos];
                int wordCount = (int)(header >> 16);
                uint opcode = header & 0xFFFFu;
                if (wordCount <= 0 || pos + wordCount > words.Length)
                {
                    break;
                }
                // OpExecutionMode (16) LocalSize (17): [header, entryPointId, 17, x, y, z]
                if (opcode == 16u && wordCount >= 6 && words[pos + 2] == 17u)
                {
                    x = words[pos + 3];
                    y = words[pos + 4];
                    z = words[pos + 5];
                    return x > 0 && y > 0 && z > 0;
                }
                pos += wordCount;
            }
            return false;
        }

        private static ShaderIrFormat DetectVariantIrFormat(ComputeShaderRenderer renderer, List<KernelGroup> groups)
        {
            byte[]? firstCode = groups.SelectMany(static g => g.Variants).Select(static k => k.Code).FirstOrDefault(static c => c.Length >= 4);
            if (firstCode != null)
            {
                uint magic = BinaryPrimitives.ReadUInt32LittleEndian(firstCode);
                if (firstCode.AsSpan(0, 4).SequenceEqual("DXBC"u8))
                {
                    return ContainsDxilChunk(firstCode) ? ShaderIrFormat.Dxil : ShaderIrFormat.Dxbc;
                }
                if (magic is SpirVMagic or SmolvMagic)
                {
                    return ShaderIrFormat.SpirV;
                }
                if (magic is MetalLibMagic or LlvmBitcodeMagic or LlvmBitcodeWrapperMagic)
                {
                    return ShaderIrFormat.MetalAir;
                }
            }

            return renderer switch
            {
                ComputeShaderRenderer.Direct3D11 => ShaderIrFormat.Dxbc,
                ComputeShaderRenderer.Direct3D12 => ShaderIrFormat.Dxil,
                ComputeShaderRenderer.Vulkan => ShaderIrFormat.SpirV,
                ComputeShaderRenderer.OpenGLCore or ComputeShaderRenderer.OpenGL => ShaderIrFormat.GlslCore,
                ComputeShaderRenderer.OpenGLES30 => ShaderIrFormat.GlslEs,
                ComputeShaderRenderer.Metal => ShaderIrFormat.MetalSource,
                _ => ShaderIrFormat.Unknown
            };
        }

        private static bool TryMapRendererToPlatform(ComputeShaderRenderer renderer, out ShaderCompilerPlatform platform)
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
                default:
                    platform = ShaderCompilerPlatform.None;
                    return false;
            }
        }

        private static bool LooksLikeCounterOrAppendBuffer(string name) =>
            name.Contains("Append", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Consume", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Counter", StringComparison.OrdinalIgnoreCase);

        private static bool LooksLikeIndirectArgsBuffer(string name) =>
            name.Contains("Indirect", StringComparison.OrdinalIgnoreCase)
            || name.Contains("DrawArgs", StringComparison.OrdinalIgnoreCase)
            || name.Contains("DispatchArgs", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("Args", StringComparison.OrdinalIgnoreCase);

        private static bool LooksLikeRawByteAddressBuffer(string name) =>
            name.Contains("ByteAddress", StringComparison.OrdinalIgnoreCase)
            || name.Contains("RawBuffer", StringComparison.OrdinalIgnoreCase);

        private static bool IsVersionAtLeast(int[] ver, int major, int minor) =>
            ver.Length > 0 && (ver[0] > major || (ver[0] == major && (ver.Length > 1 ? ver[1] : 0) >= minor));

        private sealed record Resource(string Name, string GeneratedName, int Slot, int SamplerSlot, int Dimension);

        private sealed record Kernel(
            string Name,
            Resource[] Buffers,
            Resource[] Textures,
            SamplerParameter[] Samplers,
            Resource[] Inputs,
            Resource[] Outputs,
            byte[] Code,
            uint[] Threads,
            string[] Keywords);

        private sealed record KernelGroup(string Name, Kernel[] Variants);

        private sealed record ParsedVariant(
            ComputeShaderRenderer Renderer,
            ShaderCompilerPlatform Platform,
            int TargetLevel,
            ShaderIrFormat IrFormat,
            Dictionary<string, KernelGroup> Kernels,
            Dictionary<string, ShaderPreviewBuffer> Layouts);

        private static KernelGroup ReadKernelParent2020(
            EndianBinaryReader reader,
            long streamEnd,
            bool is2021_2OrUp,
            bool hasBuiltinSamplers)
        {
            string parentName = reader.ReadAlignedString();
            int uniqueCount = ReadCount(reader, streamEnd, 24);
            var uniqueVariants = new Kernel[uniqueCount];
            for (int i = 0; i < uniqueCount; i++)
            {
                var buffers = ReadArray(reader, streamEnd, 16, ReadResource);
                var textures = ReadArray(reader, streamEnd, 16, ReadResource);
                var samplers = hasBuiltinSamplers ? ReadArray(reader, streamEnd, 8, static r => new SamplerParameter(r)) : Array.Empty<SamplerParameter>();
                var inputs = ReadArray(reader, streamEnd, 16, ReadResource);
                var outputs = ReadArray(reader, streamEnd, 16, ReadResource);
                var code = reader.ReadBytes(ReadCount(reader, streamEnd, 1));
                reader.AlignStream();
                var threads = ReadArray(reader, streamEnd, sizeof(uint), static r => r.ReadUInt32());
                if (is2021_2OrUp)
                {
                    _ = reader.ReadInt64(); // requirements mask
                }
                uniqueVariants[i] = new Kernel(parentName, buffers, textures, samplers, inputs, outputs, code, threads, Array.Empty<string>());
            }

            // Unity 2020.1+ variant keyword table: validKeywords (string[]), invalidKeywords (string[]), variantMap (pair<string[], uint>[]).
            int validKwCount = ReadCount(reader, streamEnd, 4);
            var validKeywords = new string[validKwCount];
            for (int i = 0; i < validKwCount; i++)
            {
                validKeywords[i] = reader.ReadAlignedString();
            }

            int invalidKwCount = ReadCount(reader, streamEnd, 4);
            for (int i = 0; i < invalidKwCount; i++)
            {
                _ = reader.ReadAlignedString();
            }

            int variantMapCount = ReadCount(reader, streamEnd, 8);
            for (int i = 0; i < variantMapCount; i++)
            {
                int keyLen = ReadCount(reader, streamEnd, 4);
                var combo = new string[keyLen];
                for (int k = 0; k < keyLen; k++)
                {
                    combo[k] = reader.ReadAlignedString();
                }
                uint targetVariantIndex = reader.ReadUInt32();
                if (targetVariantIndex < (uint)uniqueVariants.Length && uniqueVariants[targetVariantIndex].Keywords.Length == 0)
                {
                    uniqueVariants[targetVariantIndex] = uniqueVariants[targetVariantIndex] with { Keywords = combo };
                }
            }

            return new KernelGroup(parentName, uniqueVariants);
        }

        private static Kernel ReadKernelLegacy(
            EndianBinaryReader reader,
            long streamEnd,
            bool hasThreadGroupSize,
            bool hasBuiltinSamplers)
        {
            string name = reader.ReadAlignedString();
            var buffers = ReadArray(reader, streamEnd, 16, ReadResource);
            var textures = ReadArray(reader, streamEnd, 16, ReadResource);
            var samplers = hasBuiltinSamplers ? ReadArray(reader, streamEnd, 8, static r => new SamplerParameter(r)) : Array.Empty<SamplerParameter>();
            var inputs = ReadArray(reader, streamEnd, 16, ReadResource);
            var outputs = ReadArray(reader, streamEnd, 16, ReadResource);
            var code = reader.ReadBytes(ReadCount(reader, streamEnd, 1));
            reader.AlignStream();
            var threads = hasThreadGroupSize
                ? ReadArray(reader, streamEnd, sizeof(uint), static r => r.ReadUInt32())
                : Array.Empty<uint>();
            return new Kernel(name, buffers, textures, samplers, inputs, outputs, code, threads, Array.Empty<string>());
        }

        private static Resource ReadResource(EndianBinaryReader reader)
        {
            string name = reader.ReadAlignedString();
            string generatedName = reader.ReadAlignedString();
            int bindPoint = reader.ReadInt32();
            int samplerOrSecondary = reader.ReadInt32();
            int texDimension = reader.ReadInt32();
            return new Resource(name, generatedName, bindPoint, samplerOrSecondary, texDimension);
        }

        private static ShaderPreviewBuffer ReadBufferLayout(EndianBinaryReader reader, long streamEnd, bool hasStructs)
        {
            string name = reader.ReadAlignedString();
            int size = reader.ReadInt32();
            var parameters = ReadArray(reader, streamEnd, 24, ReadParameter);
            if (hasStructs)
            {
                int structCount = ReadCount(reader, streamEnd, 12);
                for (int s = 0; s < structCount; s++)
                {
                    _ = reader.ReadAlignedString(); // struct name
                    _ = reader.ReadInt32(); // struct byteSize
                    _ = ReadArray(reader, streamEnd, 24, ReadParameter);
                }
            }
            return new ShaderPreviewBuffer(name, -1, size, parameters);
        }

        private static ShaderPreviewParameter ReadParameter(EndianBinaryReader input)
        {
            string parameter = input.ReadAlignedString();
            int type = input.ReadInt32();
            int offset = input.ReadInt32();
            int count = input.ReadInt32();
            int rows = input.ReadInt32();
            int columns = input.ReadInt32();
            return new ShaderPreviewParameter(parameter, type, rows, columns, rows > 1, count == 0 ? 1 : count, offset);
        }

        private static T[] ReadArray<T>(EndianBinaryReader reader, long streamEnd, int minimumItemBytes, Func<EndianBinaryReader, T> read)
        {
            var items = new T[ReadCount(reader, streamEnd, minimumItemBytes)];
            for (int i = 0; i < items.Length; i++)
            {
                items[i] = read(reader);
            }
            return items;
        }

        private static int ReadCount(EndianBinaryReader reader, long streamEnd, int minimumItemBytes)
        {
            if (streamEnd - reader.Position < sizeof(int))
            {
                throw new InvalidDataException("Unexpected end of ComputeShader stream.");
            }
            int count = reader.ReadInt32();
            if (count < 0 || count > (streamEnd - reader.Position) / Math.Max(1, minimumItemBytes))
            {
                throw new InvalidDataException($"Invalid ComputeShader array length ({count}).");
            }
            return count;
        }
    }
}
