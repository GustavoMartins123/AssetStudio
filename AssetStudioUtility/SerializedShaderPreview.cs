using System;
using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using K4os.Compression.LZ4;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio
{
    internal sealed class SerializedShaderPreview : ShaderPreviewReader
    {
        private const int PreviewHardwareTier = 3;
        internal const int PlayerParamFormat2020 = 202012090;
        internal const int PlayerParamFormatTuanjie2023 = 202310270;
        internal const int PlayerParamFormatUnity7 = 202609280;

        internal const long SharedSegmentCacheMaxBytes = 16L * 1024 * 1024;
        internal const int SharedSegmentCacheMaxEntries = 32;
        internal const int MaxCachedStagesPerReader = 256;
        internal const long MaxCachedStageBytesPerReader = 8L * 1024 * 1024;
        internal const int MaxCachedSelectionsPerReader = 256;

        private static long s_nextReaderId;
        private static readonly object s_segmentCacheLock = new();
        private static readonly Dictionary<SegmentCacheKey, LinkedListNode<SegmentCacheEntry>> s_sharedSegments = new();
        private static readonly LinkedList<SegmentCacheEntry> s_sharedSegmentLru = new();
        private static long s_sharedSegmentBytes;

        private readonly long _readerId = Interlocked.Increment(ref s_nextReaderId);
        private readonly string _name;
        private readonly int[] _version;
        private readonly Dictionary<string, NumericsVector4> _values = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _textureDefaults = new(StringComparer.Ordinal);
        private readonly HashSet<string> _propertyKeywords = new(StringComparer.Ordinal);
        private readonly List<string> _defaultKeywords = [];
        private readonly byte[]? _compressedBlob;
        private readonly uint[] _segmentOffsets;
        private readonly uint[] _segmentCompressedLengths;
        private readonly uint[] _segmentDecompressedLengths;
        private readonly bool _hasProgramBlobData;
        private readonly long _baseEstimatedMemoryBytes;
        private readonly Lazy<ProgramTable> _programs;

        private readonly object _memoLock = new();
        private readonly Dictionary<StageCacheKey, LinkedListNode<StageCacheEntry>> _stageCache = new();
        private readonly LinkedList<StageCacheEntry> _stageCacheLru = new();
        private long _stageCacheBytes;
        private long _stageCacheHits;
        private long _stageCacheMisses;

        private readonly Dictionary<SelectionCacheKey, LinkedListNode<SelectionCacheEntry>> _selectionCache = new();
        private readonly LinkedList<SelectionCacheEntry> _selectionCacheLru = new();
        private long _selectionCacheBytes;
        private long _selectionCacheHits;
        private long _selectionCacheMisses;
        private int _lastLargeSegmentIndex = -1;
        private WeakReference<byte[]>? _lastLargeSegmentData;

        private readonly record struct SegmentCacheKey(long ReaderId, int SegmentIndex);
        private readonly record struct SegmentCacheEntry(SegmentCacheKey Key, byte[] Bytes);
        private sealed record ProgramTable(byte[] EntryTableBytes, int EntryCount, int EntrySize, int TableEnd, int SegmentCount);

        private readonly record struct StageCacheKey(
            int PassIndex,
            ShaderPreviewProgramKind Kind,
            uint BlobIndex,
            uint ParameterIndexValue,
            bool HasParameterIndex,
            ShaderGpuProgramType ProgramType,
            int LegacyVariantIndex);

        private readonly record struct StageCacheEntry(StageCacheKey Key, ShaderPreviewStage Stage, long EstimatedBytes);

        private readonly record struct SelectionCacheKey(int PassIndex, string EnabledDeclaredKeywordsKey);

        private sealed record SelectedPassVariants(
            Variant Vertex,
            Variant Pixel,
            Variant? Hull,
            Variant? Domain,
            Variant? Geometry,
            string[] Keywords);

        private readonly record struct SelectionCacheEntry(SelectionCacheKey Key, SelectedPassVariants Selection, long EstimatedBytes);

        internal sealed record ConstantBufferLayout(
            string Name,
            int Size,
            bool IsPartial,
            ShaderPreviewParameter[] Parameters,
            ShaderPreviewInstancedArray[]? InstancedArrays = null);
        internal sealed record EmbeddedResourceBinding(string Name, int Slot, int DescriptorSet = 0, byte StageMask = 0);
        internal sealed record EmbeddedTextureEntry(ShaderPreviewTextureBinding Binding, byte StageMask = 0);
        internal sealed record EmbeddedUavEntry(ShaderPreviewUavBinding Binding, byte StageMask = 0);
        internal sealed record EmbeddedSamplerEntry(ShaderPreviewSamplerBinding Binding, byte StageMask = 0);
        internal sealed record EmbeddedBindings(
            IReadOnlyList<ConstantBufferLayout> Layouts,
            IReadOnlyList<EmbeddedResourceBinding> Buffers,
            IReadOnlyList<EmbeddedTextureEntry> Textures,
            IReadOnlyList<EmbeddedResourceBinding> StructuredBuffers,
            IReadOnlyList<EmbeddedUavEntry> Uavs,
            IReadOnlyList<EmbeddedSamplerEntry> Samplers,
            IReadOnlyList<ShaderPreviewSpecializationConstant> SpecializationConstants)
        {
            internal static readonly EmbeddedBindings Empty = new([], [], [], [], [], [], []);
        }

        internal SerializedShaderPreview(Shader shader, bool vulkan = false)
        {
            var form = shader.m_ParsedForm ?? throw new InvalidDataException("The shader has no serialized ShaderLab data.");
            _name = form.m_Name ?? string.Empty;
            var platform = vulkan ? ShaderCompilerPlatform.Vulkan : ShaderCompilerPlatform.D3D11;
            int api = shader.platforms == null ? -1 : Array.IndexOf(shader.platforms, platform);
            if (api < 0)
            {
                throw new NotSupportedException($"'{Name}' has no compiled {(vulkan ? "Vulkan" : "Direct3D 11")} programs.");
            }
            if (form.m_SubShaders.Length == 0 && form.m_FallbackName.Length > 0)
            {
                throw new NotSupportedException($"'{Name}' defines no passes and declares Fallback '{form.m_FallbackName}'.");
            }

            _version = shader.version != null ? shader.version.ToArray() : [];
            var native = vulkan ? MultiIrShaderExtractor.Extract(shader, ShaderCompilerPlatform.Vulkan)
                .Where(p => p.Vertex != null && p.Fragment != null)
                .ToLookup(p => (p.SubShaderIndex, p.PassIndex)) : null;
            if (vulkan)
            {
                _segmentOffsets = _segmentCompressedLengths = _segmentDecompressedLengths = [];
            }
            else ExtractD3d11ProgramBlob(
                shader,
                api,
                out _hasProgramBlobData,
                out _compressedBlob,
                out _segmentOffsets,
                out _segmentCompressedLengths,
                out _segmentDecompressedLengths);

            foreach (var property in form.m_PropInfo.m_Props)
            {
                if (property.m_Type == SerializedPropertyType.Texture)
                {
                    _textureDefaults[property.m_Name] = property.m_DefTexture.m_DefaultName;
                }
                else
                {
                    float[] value = property.m_DefValue;
                    _values[property.m_Name] = property.m_Type switch
                    {
                        SerializedPropertyType.Color or SerializedPropertyType.Vector => new NumericsVector4(value[0], value[1], value[2], value[3]),
                        SerializedPropertyType.Float or SerializedPropertyType.Range or SerializedPropertyType.Int => new NumericsVector4(value[0], 0, 0, 0),
                        _ => throw new NotSupportedException($"Unsupported type '{property.m_Type}' for shader property '{property.m_Name}'.")
                    };
                }
                foreach (string raw in property.m_Attributes)
                {
                    int open = raw.IndexOf('(');
                    string attribute = open >= 0 ? raw[..open].TrimEnd() : raw;
                    string[] arguments = open >= 0 && raw.EndsWith(')')
                        ? raw[(open + 1)..^1].Split(',', StringSplitOptions.TrimEntries) : [];
                    float? defaultValue = property.m_Type is SerializedPropertyType.Float or SerializedPropertyType.Range or SerializedPropertyType.Int
                        ? property.m_DefValue[0] : null;
                    if (AddPropertyKeywords(_propertyKeywords, property.m_Name, attribute, arguments, defaultValue) is { } keyword)
                    {
                        _defaultKeywords.Add(keyword);
                    }
                }
            }

            Dependencies = form.m_Dependencies.ToDictionary(dependency => dependency.from, dependency => dependency.to, StringComparer.Ordinal);
            var keywordNames = form.m_KeywordNames ?? [];
            int nextPassIndex = 0;
            var subShaders = new ShaderPreviewSubShader[form.m_SubShaders.Length];
            for (int s = 0; s < form.m_SubShaders.Length; s++)
            {
                var subShader = form.m_SubShaders[s];
                var passes = new ShaderPreviewPassDefinition[subShader.m_Passes.Length];
                for (int p = 0; p < subShader.m_Passes.Length; p++)
                {
                    var source = subShader.m_Passes[p];
                    if (native != null && source.m_Type == PassType.Normal)
                    {
                        var tags = ReadTags(source.m_State.m_Tags.tags.Length != 0 ? source.m_State.m_Tags : source.m_Tags);
                        passes[p] = new VulkanPass(source.m_State.m_Name, tags.GetValueOrDefault("LightMode", "Always"),
                            source.m_State, native[(s, p)].ToArray()) { HasLightModeTag = tags.ContainsKey("LightMode") };
                    }
                    else passes[p] = ReadPass(source, keywordNames, ref nextPassIndex);
                }
                subShaders[s] = new ShaderPreviewSubShader(ReadTags(subShader.m_Tags), "", passes);
            }
            SubShaders = subShaders;
            _baseEstimatedMemoryBytes = ComputeBaseEstimatedMemoryBytes();
            _programs = new Lazy<ProgramTable>(ReadProgramTable);
        }

        public override string Name => _name ?? string.Empty;
        public override IReadOnlyDictionary<string, NumericsVector4> Values => _values;
        public override IReadOnlyDictionary<string, string> TextureDefaults => _textureDefaults;
        public override IReadOnlyDictionary<string, string> Dependencies { get; }
        public override IReadOnlySet<string> PropertyKeywords => _propertyKeywords;
        public override IReadOnlyList<string> DefaultKeywords => _defaultKeywords;
        public override IReadOnlyList<ShaderPreviewSubShader> SubShaders { get; }

        public override long EstimatedMemoryBytes
        {
            get
            {
                long total = _baseEstimatedMemoryBytes;
                if (_programs is { IsValueCreated: true })
                {
                    try
                    {
                        total += _programs.Value.EntryTableBytes.LongLength;
                    }
                    catch
                    {
                        // Faulted lazy initialization holds no entry table bytes.
                    }
                }
                total += Volatile.Read(ref _stageCacheBytes);
                total += Volatile.Read(ref _selectionCacheBytes);
                return Math.Max(256L, total);
            }
        }

        internal int StageCacheCount
        {
            get
            {
                lock (_memoLock)
                {
                    return _stageCache.Count;
                }
            }
        }

        internal long StageCacheHits
        {
            get
            {
                lock (_memoLock)
                {
                    return _stageCacheHits;
                }
            }
        }

        internal long StageCacheMisses
        {
            get
            {
                lock (_memoLock)
                {
                    return _stageCacheMisses;
                }
            }
        }

        internal long SelectionCacheHits
        {
            get
            {
                lock (_memoLock)
                {
                    return _selectionCacheHits;
                }
            }
        }

        internal long SelectionCacheMisses
        {
            get
            {
                lock (_memoLock)
                {
                    return _selectionCacheMisses;
                }
            }
        }

        internal static long SharedSegmentCacheBytes
        {
            get
            {
                lock (s_segmentCacheLock)
                {
                    return s_sharedSegmentBytes;
                }
            }
        }

        internal static int SharedSegmentCacheCount
        {
            get
            {
                lock (s_segmentCacheLock)
                {
                    return s_sharedSegments.Count;
                }
            }
        }

        public static void ClearSharedSegmentCache()
        {
            lock (s_segmentCacheLock)
            {
                s_sharedSegments.Clear();
                s_sharedSegments.TrimExcess();
                s_sharedSegmentLru.Clear();
                s_sharedSegmentBytes = 0;
            }
        }

        private static void ExtractD3d11ProgramBlob(
            Shader shader,
            int api,
            out bool hasProgramBlobData,
            out byte[]? compressedBlob,
            out uint[] segmentOffsets,
            out uint[] segmentCompressedLengths,
            out uint[] segmentDecompressedLengths)
        {
            if (shader.compressedBlob is not { } srcBlob
                || shader.offsets == null
                || shader.compressedLengths == null
                || shader.decompressedLengths == null
                || api < 0
                || api >= shader.offsets.Length
                || api >= shader.compressedLengths.Length
                || api >= shader.decompressedLengths.Length)
            {
                hasProgramBlobData = false;
                compressedBlob = null;
                segmentOffsets = [];
                segmentCompressedLengths = [];
                segmentDecompressedLengths = [];
                return;
            }

            hasProgramBlobData = true;
            var srcOffsets = shader.offsets[api] ?? [];
            var srcLengths = shader.compressedLengths[api] ?? [];
            var srcSizes = shader.decompressedLengths[api] ?? [];

            if (srcOffsets.Length > 0
                && srcLengths.Length == srcOffsets.Length
                && srcSizes.Length == srcOffsets.Length)
            {
                bool allValid = true;
                ulong totalD3d11Bytes = 0;
                for (int i = 0; i < srcOffsets.Length; i++)
                {
                    uint len = srcLengths[i];
                    if (len == 0 || (ulong)srcOffsets[i] + len > (ulong)srcBlob.Length)
                    {
                        allValid = false;
                        break;
                    }
                    totalD3d11Bytes += len;
                    if (totalD3d11Bytes > (ulong)int.MaxValue)
                    {
                        allValid = false;
                        break;
                    }
                }

                if (allValid && totalD3d11Bytes > 0 && totalD3d11Bytes < (ulong)srcBlob.Length)
                {
                    // Copy only the D3D11 segments so non-D3D11 platform blobs (Vulkan/Metal/GL/D3D12) are dropped.
                    var sliced = new byte[(int)totalD3d11Bytes];
                    var rebasedOffsets = new uint[srcOffsets.Length];
                    int cursor = 0;
                    for (int i = 0; i < srcOffsets.Length; i++)
                    {
                        int len = (int)srcLengths[i];
                        rebasedOffsets[i] = (uint)cursor;
                        Buffer.BlockCopy(srcBlob, (int)srcOffsets[i], sliced, cursor, len);
                        cursor += len;
                    }

                    compressedBlob = sliced;
                    segmentOffsets = rebasedOffsets;
                    segmentCompressedLengths = srcLengths.ToArray();
                    segmentDecompressedLengths = srcSizes.ToArray();
                    return;
                }
            }

            compressedBlob = srcBlob;
            segmentOffsets = srcOffsets.ToArray();
            segmentCompressedLengths = srcLengths.ToArray();
            segmentDecompressedLengths = srcSizes.ToArray();
        }

        private long ComputeBaseEstimatedMemoryBytes()
        {
            long bytes = 256L + (_name.Length * 2L);
            if (_compressedBlob != null)
            {
                bytes += _compressedBlob.LongLength;
            }
            bytes += (long)_segmentOffsets.Length * (sizeof(uint) * 3L);
            bytes += (long)_values.Count * 48L;
            bytes += (long)_textureDefaults.Count * 48L;
            bytes += (long)_propertyKeywords.Count * 32L;
            bytes += (long)_defaultKeywords.Count * 16L;
            bytes += (long)Dependencies.Count * 64L;

            for (int s = 0; s < SubShaders.Count; s++)
            {
                var passes = SubShaders[s].Passes;
                bytes += 64L + (long)passes.Count * 48L;
                for (int p = 0; p < passes.Count; p++)
                {
                    if (passes[p] is VulkanPass vk)
                        foreach (var variant in vk.Programs)
                            foreach (var stage in variant.Stages) bytes += stage.Payload.LongLength + 128;
                    if (passes[p] is Pass pass)
                    {
                        bytes += 256L + (long)pass.Names.Count * 48L + (long)pass.DeclaredKeywordsSet.Count * 24L;
                        bytes += EstimateVariantArrayBytes(pass.Vertex);
                        bytes += EstimateVariantArrayBytes(pass.Pixel);
                        bytes += EstimateVariantArrayBytes(pass.Geometry);
                        bytes += EstimateVariantArrayBytes(pass.Hull);
                        bytes += EstimateVariantArrayBytes(pass.Domain);
                    }
                }
            }

            return bytes;

            static long EstimateVariantArrayBytes(Variant[] variants)
            {
                long total = 32L + (long)variants.Length * 64L;
                for (int i = 0; i < variants.Length; i++)
                {
                    total += (long)variants[i].Keywords.Length * 16L;
                }
                return total;
            }
        }

        private sealed record Variant(uint BlobIndex, ShaderGpuProgramType ProgramType, int Tier, string[] Keywords,
            SerializedProgramParameters? CommonParameters, SerializedSubProgram? LegacyProgram, uint? ParameterIndex,
            int LegacyVariantIndex);

        private sealed record Pass(int PassIndex, string PassName, string Mode, SerializedShaderState State,
            IReadOnlyDictionary<int, string> Names, Variant[] Vertex, Variant[] Pixel, Variant[] Geometry, Variant[] Hull,
            Variant[] Domain, FrozenSet<string> DeclaredKeywordsSet) :
            ShaderPreviewPassDefinition(PassType.Normal, PassName, Mode, "", [], [])
        {
            public override bool HasDirect3D11 => Vertex.Length != 0 && Pixel.Length != 0;

            public Variant[] GetVariants(ShaderPreviewProgramKind kind) => kind switch
            {
                ShaderPreviewProgramKind.Vertex => Vertex,
                ShaderPreviewProgramKind.Pixel => Pixel,
                ShaderPreviewProgramKind.Geometry => Geometry,
                ShaderPreviewProgramKind.Hull => Hull,
                ShaderPreviewProgramKind.Domain => Domain,
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            };
        }

        private static ShaderPreviewPassDefinition ReadPass(SerializedPass source, string[] keywordNames, ref int nextPassIndex)
        {
            switch (source.m_Type)
            {
                case PassType.Use:
                    return new ShaderPreviewPassDefinition(PassType.Use, source.m_UseName, "", "", [], []);
                case PassType.Grab:
                    bool named = source.m_TextureName.Length != 0;
                    return new ShaderPreviewPassDefinition(PassType.Grab, named ? source.m_TextureName : "_GrabTexture", "", "", [], [], named);
                case PassType.Normal:
                    break;
                default:
                    throw new InvalidDataException($"Unknown serialized ShaderLab pass type '{source.m_Type}'.");
            }

            var tags = ReadTags(source.m_State.m_Tags.tags.Length != 0 ? source.m_State.m_Tags : source.m_Tags);
            var names = source.m_NameIndices.ToDictionary(pair => pair.Value, pair => pair.Key);
            var vertex = Variants(source.progVertex, ShaderPreviewProgramKind.Vertex);
            var pixel = Variants(source.progFragment, ShaderPreviewProgramKind.Pixel);
            var geometry = Variants(source.progGeometry, ShaderPreviewProgramKind.Geometry);
            var hull = Variants(source.progHull, ShaderPreviewProgramKind.Hull);
            var domain = Variants(source.progDomain, ShaderPreviewProgramKind.Domain);

            var declaredSet = new HashSet<string>(StringComparer.Ordinal);
            AddKeywords(declaredSet, vertex);
            AddKeywords(declaredSet, pixel);
            AddKeywords(declaredSet, geometry);
            AddKeywords(declaredSet, hull);
            AddKeywords(declaredSet, domain);
            var frozenDeclared = declaredSet.Count == 0
                ? FrozenSet<string>.Empty
                : declaredSet.ToFrozenSet(StringComparer.Ordinal);

            int passIndex = nextPassIndex++;
            return new Pass(passIndex, source.m_State.m_Name, tags.GetValueOrDefault("LightMode", "Always"), source.m_State, names,
                vertex, pixel, geometry, hull, domain, frozenDeclared) { HasLightModeTag = tags.ContainsKey("LightMode") };

            static void AddKeywords(HashSet<string> target, Variant[] stageVariants)
            {
                for (int i = 0; i < stageVariants.Length; i++)
                {
                    var kws = stageVariants[i].Keywords;
                    for (int k = 0; k < kws.Length; k++)
                    {
                        target.Add(kws[k]);
                    }
                }
            }

            string ResolveKeyword(ushort index)
            {
                if (keywordNames.Length > 0)
                {
                    return index < keywordNames.Length
                        ? keywordNames[index]
                        : throw new InvalidDataException($"Invalid shader keyword index {index}.");
                }
                return ReadNameIndex(names, index);
            }

            Variant[] Variants(SerializedProgram program, ShaderPreviewProgramKind kind)
            {
                bool hasPlayerSubPrograms = program.m_PlayerSubPrograms is { Length: > 0 }
                    && program.m_PlayerSubPrograms.Any(static tier => tier.Length > 0);
                if (!hasPlayerSubPrograms)
                {
                    var legacyList = new List<Variant>();
                    int legacyIdx = 0;
                    for (int i = 0; i < program.m_SubPrograms.Length; i++)
                    {
                        var sub = program.m_SubPrograms[i];
                        if (!IsDirect3D11Stage(sub.m_GpuProgramType, kind))
                        {
                            continue;
                        }
                        legacyList.Add(new Variant(sub.m_BlobIndex, sub.m_GpuProgramType, sub.m_ShaderHardwareTier,
                            sub.m_KeywordIndices.Select(ResolveKeyword).ToArray(),
                            program.m_CommonParameters, sub, null, legacyIdx++));
                    }
                    return legacyList.ToArray();
                }

                var variants = new List<Variant>();
                var tiers = program.m_PlayerSubPrograms;
                var paramTiers = program.m_ParameterBlobIndices;
                if (paramTiers.Length != 0 && tiers.Length != paramTiers.Length)
                {
                    throw new InvalidDataException("Shader player program and parameter tiers do not match.");
                }
                for (int tier = 0; tier < tiers.Length; tier++)
                {
                    var tierPrograms = tiers[tier];
                    var indices = tier < paramTiers.Length ? paramTiers[tier] : Array.Empty<uint>();
                    if (paramTiers.Length != 0 && tierPrograms.Length != indices.Length)
                    {
                        throw new InvalidDataException("Shader player program and parameter counts do not match.");
                    }
                    for (int i = 0; i < tierPrograms.Length; i++)
                    {
                        var sub = tierPrograms[i];
                        if (!IsDirect3D11Stage(sub.m_GpuProgramType, kind))
                        {
                            continue;
                        }
                        var keywords = sub.m_KeywordIndices.Select(ResolveKeyword).ToArray();
                        uint? paramIndex = i < indices.Length ? indices[i] : null;
                        variants.Add(new Variant(sub.m_BlobIndex, sub.m_GpuProgramType, tier, keywords,
                            program.m_CommonParameters, null, paramIndex, LegacyVariantIndex: -1));
                    }
                }
                return variants.ToArray();
            }
        }

        private static Dictionary<string, string> ReadTags(SerializedTagMap tags) =>
            tags.tags.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);

        private static string ReadNameIndex(IReadOnlyDictionary<int, string> names, int index) => names.TryGetValue(index, out var name)
            ? name : throw new InvalidDataException($"The shader pass has no name for index {index}.");

        private sealed record VulkanPass(string PassName, string Mode, SerializedShaderState State, ExtractedMultiIrProgram[] Programs)
            : ShaderPreviewPassDefinition(PassType.Normal, PassName, Mode, "", [], [])
        {
            public override bool HasGraphicsProgram => Programs.Length != 0;
        }

        private static ShaderPreviewStage NativeStage(ExtractedShaderStageIr stage)
        {
            if (stage.Format != ShaderIrFormat.SpirV || string.IsNullOrWhiteSpace(stage.EntryPoint))
                throw new InvalidDataException("Vulkan requires a SPIR-V module with an entry point.");
            static int Slot(int set, int index)
            {
                if ((uint)set > 32 || (uint)index > ushort.MaxValue)
                    throw new InvalidDataException($"Invalid descriptor set {set}, binding {index}.");
                return (set << 16) | index;
            }
            return new ShaderPreviewStage(stage.Payload,
                stage.Buffers.Where(b => b.Slot >= 0).Select(b => b with { Slot = Slot(b.DescriptorSet, b.Slot) }).ToArray(),
                stage.Textures.Select(t => t with
                {
                    Slot = Slot(t.DescriptorSet, t.Slot),
                    SamplerSlot = t.SamplerSlot < 0 ? -1 : Slot(t.DescriptorSet, t.SamplerSlot)
                }).ToArray())
            {
                VertexChannels = stage.VertexChannels,
                EntryPoint = stage.EntryPoint,
                StructuredBuffers = stage.StructuredBuffers.Select(b => b with { Slot = Slot(b.DescriptorSet, b.Slot) }).ToArray(),
                InlineSamplers = stage.InlineSamplers,
                Uavs = stage.Uavs, SpecializationConstants = stage.SpecializationConstants
            };
        }

        protected override IEnumerable<IReadOnlyList<string>> GetVariantKeywords(ShaderPreviewPassDefinition pass, ShaderPreviewProgramKind kind) =>
            pass is VulkanPass vk ? vk.Programs.Where(p => p.GetStage((ShaderStageKind)(kind switch
            {
                ShaderPreviewProgramKind.Vertex => ShaderStageKind.Vertex,
                ShaderPreviewProgramKind.Pixel => ShaderStageKind.Fragment,
                ShaderPreviewProgramKind.Geometry => ShaderStageKind.Geometry,
                ShaderPreviewProgramKind.Domain => ShaderStageKind.Domain,
                ShaderPreviewProgramKind.Hull => ShaderStageKind.Hull,
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            })) != null).Select(p => p.Keywords) :
            pass is Pass definition ? definition.GetVariants(kind).Select(variant => variant.Keywords) : [];

        public override LegacyShaderPreviewPass PreparePass(ShaderPreviewSubShader subShader, ShaderPreviewPassDefinition pass,
            IReadOnlySet<string> enabledKeywords, IReadOnlyDictionary<string, NumericsVector4> values)
        {
            if (pass is VulkanPass vk)
            {
                var declared = GetDeclaredKeywords(pass);
                var requested = enabledKeywords.Where(declared.Contains).ToHashSet(StringComparer.Ordinal);
                var program = vk.Programs.Where(p => requested.SetEquals(p.Keywords))
                    .OrderByDescending(p => p.Vertex!.HardwareTier).FirstOrDefault()
                    ?? throw new NotSupportedException($"No matching Vulkan variant for '{pass.DisplayName}' ({string.Join(", ", requested)}).");
                int targets = pass.LightMode is "DBufferMesh" or "DBufferProjector" ? (requested.Contains("DECALS_4RT") ? 4 : 3) : 1;
                return new LegacyShaderPreviewPass(Name, pass.Name, pass.LightMode, program.Keywords,
                    SerializedShaderPreviewState.ReadPassState(vk.State, values, targets),
                    NativeStage(program.Vertex!), NativeStage(program.Fragment!))
                {
                    Geometry = program.Geometry is { } gs ? NativeStage(gs) : null,
                    Hull = program.Hull is { } hs ? NativeStage(hs) : null,
                    Domain = program.Domain is { } ds ? NativeStage(ds) : null
                };
            }
            if (pass is not Pass { HasDirect3D11: true } definition)
            {
                throw new NotSupportedException($"Pass '{pass.DisplayName}' has no Direct3D 11 vertex/pixel program pair.");
            }
            if ((definition.Hull.Length == 0) != (definition.Domain.Length == 0))
            {
                throw new InvalidDataException($"Pass '{pass.DisplayName}' has an incomplete Direct3D 11 hull/domain program pair.");
            }

            var selectionKey = new SelectionCacheKey(definition.PassIndex, BuildSelectionKeywordsKey(definition, enabledKeywords));
            SelectedPassVariants? selected = null;
            ShaderPreviewStage? preloadedVertexStage = null;

            lock (_memoLock)
            {
                if (_selectionCache.TryGetValue(selectionKey, out var cachedNode))
                {
                    Promote(_selectionCacheLru, cachedNode);
                    _selectionCacheHits++;
                    selected = cachedNode.Value.Selection;
                }
                else
                {
                    _selectionCacheMisses++;
                }
            }

            if (selected == null)
            {
                Variant? vertex = null;
                string[]? vertexKeywords = null;
                NotSupportedException? vertexError = null;
                try
                {
                    vertex = SelectStage(ShaderPreviewProgramKind.Vertex);
                    vertexKeywords = vertex.Keywords;
                }
                catch (NotSupportedException ex)
                {
                    vertexError = ex;
                }

                Variant pixel;
                if (vertexError != null)
                {
                    try
                    {
                        pixel = SelectStage(ShaderPreviewProgramKind.Pixel);
                    }
                    catch (NotSupportedException)
                    {
                        throw vertexError;
                    }
                }
                else
                {
                    pixel = SelectStage(ShaderPreviewProgramKind.Pixel);
                }

                var hull = definition.Hull.Length == 0 ? null : SelectStage(ShaderPreviewProgramKind.Hull);
                var domain = definition.Domain.Length == 0 ? null : SelectStage(ShaderPreviewProgramKind.Domain);
                var geometry = definition.Geometry.Length != 0 ? SelectStage(ShaderPreviewProgramKind.Geometry) : null;
                if (vertex == null)
                {
                    if (!TrySelectInvariantVertexStage(definition, enabledKeywords, out vertex, out preloadedVertexStage, out vertexKeywords))
                    {
                        throw vertexError!;
                    }
                }

                IEnumerable<string> stageKeywords = vertexKeywords!
                    .Concat(pixel.Keywords)
                    .Concat(hull?.Keywords ?? [])
                    .Concat(domain?.Keywords ?? [])
                    .Concat(geometry?.Keywords ?? []);
                var keywords = stageKeywords.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                selected = new SelectedPassVariants(vertex, pixel, hull, domain, geometry, keywords);

                StoreSelection(selectionKey, selected);
            }

            int renderTargetCount = pass.LightMode.Equals("DBufferMesh", StringComparison.OrdinalIgnoreCase)
                || pass.LightMode.Equals("DBufferProjector", StringComparison.OrdinalIgnoreCase)
                    ? (selected.Keywords.Contains("DECALS_4RT") ? 4 : 3)
                    : 1;

            return new LegacyShaderPreviewPass(Name, pass.Name, pass.LightMode, selected.Keywords,
                SerializedShaderPreviewState.ReadPassState(definition.State, values, renderTargetCount),
                preloadedVertexStage ?? ReadStage(definition, ShaderPreviewProgramKind.Vertex, selected.Vertex),
                ReadStage(definition, ShaderPreviewProgramKind.Pixel, selected.Pixel))
            {
                Geometry = selected.Geometry == null ? null : ReadStage(definition, ShaderPreviewProgramKind.Geometry, selected.Geometry),
                Hull = selected.Hull == null ? null : ReadStage(definition, ShaderPreviewProgramKind.Hull, selected.Hull),
                Domain = selected.Domain == null ? null : ReadStage(definition, ShaderPreviewProgramKind.Domain, selected.Domain)
            };

            Variant SelectStage(ShaderPreviewProgramKind kind)
            {
                var matches = MatchVariants(definition.GetVariants(kind), variant => variant.Keywords, enabledKeywords, pass, kind);
                var eligible = matches.Where(variant => variant.Tier is 0 or PreviewHardwareTier).ToArray();
                if (eligible.Length == 0 && matches.Length > 0)
                {
                    int bestTier = matches.Max(variant => variant.Tier);
                    eligible = matches.Where(variant => variant.Tier == bestTier).ToArray();
                }
                if (eligible.Length == 0)
                {
                    throw new NotSupportedException($"Pass '{pass.DisplayName}' has no matching D3D11 {kind} program for hardware tier {PreviewHardwareTier}.");
                }
                if (eligible.Length > 1)
                {
                    eligible = eligible
                        .DistinctBy(variant => (variant.BlobIndex, variant.ParameterIndex, variant.ProgramType))
                        .ToArray();
                }
                if (eligible.Length > 1)
                {
                    throw AmbiguousVariant(pass, kind, matches[0].Keywords);
                }
                return eligible[0];
            }
        }

        private static string BuildSelectionKeywordsKey(Pass definition, IReadOnlySet<string> enabledKeywords)
        {
            if (enabledKeywords.Count == 0 || definition.DeclaredKeywordsSet.Count == 0)
            {
                return string.Empty;
            }

            List<string>? matched = null;
            if (enabledKeywords.Count <= definition.DeclaredKeywordsSet.Count)
            {
                foreach (string kw in enabledKeywords)
                {
                    if (definition.DeclaredKeywordsSet.Contains(kw))
                    {
                        (matched ??= new List<string>(4)).Add(kw);
                    }
                }
            }
            else
            {
                foreach (string kw in definition.DeclaredKeywordsSet)
                {
                    if (enabledKeywords.Contains(kw))
                    {
                        (matched ??= new List<string>(4)).Add(kw);
                    }
                }
            }

            if (matched == null || matched.Count == 0)
            {
                return string.Empty;
            }

            if (matched.Count == 1)
            {
                return matched[0];
            }

            matched.Sort(StringComparer.Ordinal);
            return string.Join('\0', matched);
        }

        private void StoreSelection(SelectionCacheKey key, SelectedPassVariants selection)
        {
            long estimatedBytes = 128L
                + (long)key.EnabledDeclaredKeywordsKey.Length * 2L
                + (long)selection.Keywords.Length * 24L;
            lock (_memoLock)
            {
                if (_selectionCache.TryGetValue(key, out var existing))
                {
                    Promote(_selectionCacheLru, existing);
                    return;
                }

                var node = new LinkedListNode<SelectionCacheEntry>(new SelectionCacheEntry(key, selection, estimatedBytes));
                _selectionCacheLru.AddFirst(node);
                _selectionCache.Add(key, node);
                _selectionCacheBytes += estimatedBytes;

                while (_selectionCache.Count > MaxCachedSelectionsPerReader && _selectionCacheLru.Last is { } oldest)
                {
                    _selectionCacheLru.RemoveLast();
                    _selectionCache.Remove(oldest.Value.Key);
                    _selectionCacheBytes -= oldest.Value.EstimatedBytes;
                }
            }
        }

        private bool TrySelectInvariantVertexStage(
            Pass definition,
            IReadOnlySet<string> enabledKeywords,
            out Variant selected,
            out ShaderPreviewStage? stage,
            out string[]? reportedKeywords)
        {
            selected = null!;
            stage = null;
            reportedKeywords = null;

            var allVertex = definition.Vertex;
            if (allVertex.Length == 0)
            {
                return false;
            }

            var tierCandidates = allVertex.Where(variant => variant.Tier is 0 or PreviewHardwareTier).ToArray();
            if (tierCandidates.Length == 0)
            {
                int bestTier = allVertex.Max(variant => variant.Tier);
                tierCandidates = allVertex.Where(variant => variant.Tier == bestTier).ToArray();
            }

            var expected = new HashSet<string>(allVertex.SelectMany(variant => variant.Keywords), StringComparer.Ordinal);
            expected.IntersectWith(enabledKeywords);

            int minExtra = int.MaxValue;
            var minimal = new List<Variant>();
            for (int i = 0; i < tierCandidates.Length; i++)
            {
                var candidate = tierCandidates[i];
                if (!expected.IsSubsetOf(candidate.Keywords))
                {
                    continue;
                }

                int extraCount = 0;
                bool excluded = false;
                for (int k = 0; k < candidate.Keywords.Length; k++)
                {
                    string kw = candidate.Keywords[k];
                    if (expected.Contains(kw))
                    {
                        continue;
                    }
                    if (IsExcludedVertexFallbackKeyword(kw))
                    {
                        excluded = true;
                        break;
                    }
                    extraCount++;
                }

                if (excluded || extraCount <= 0)
                {
                    continue;
                }

                if (extraCount < minExtra)
                {
                    minExtra = extraCount;
                    minimal.Clear();
                    minimal.Add(candidate);
                }
                else if (extraCount == minExtra)
                {
                    minimal.Add(candidate);
                }
            }

            if (minimal.Count < 2)
            {
                return false;
            }

            // Require at least two distinct extra-keyword combinations whose compiled vertex bytecode and
            // parameter layout are byte-for-byte identical, proving the vertex stage does not branch on them.
            var distinctKeywordSets = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < minimal.Count; i++)
            {
                distinctKeywordSets.Add(string.Join('\0', minimal[i].Keywords.Order(StringComparer.Ordinal)));
            }
            if (distinctKeywordSets.Count < 2)
            {
                return false;
            }

            var uniquePrograms = minimal
                .DistinctBy(variant => (variant.BlobIndex, variant.ParameterIndex, variant.ProgramType, variant.LegacyProgram))
                .ToArray();

            ShaderPreviewStage firstStage;
            try
            {
                firstStage = ReadStage(definition, ShaderPreviewProgramKind.Vertex, uniquePrograms[0]);
            }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException && !IsFatalProgramBlobException(ex))
            {
                return false;
            }

            for (int i = 1; i < uniquePrograms.Length; i++)
            {
                ShaderPreviewStage otherStage;
                try
                {
                    otherStage = ReadStage(definition, ShaderPreviewProgramKind.Vertex, uniquePrograms[i]);
                }
                catch (Exception ex) when (ex is NotSupportedException or InvalidDataException && !IsFatalProgramBlobException(ex))
                {
                    return false;
                }

                if (!AreStagesIdentical(firstStage, otherStage))
                {
                    return false;
                }
            }

            selected = uniquePrograms[0];
            stage = firstStage;
            reportedKeywords = expected.Order(StringComparer.Ordinal).ToArray();
            return true;
        }

        private static bool IsExcludedVertexFallbackKeyword(string keyword) =>
            keyword is "INSTANCING_ON" or "DOTS_INSTANCING_ON" or "PROCEDURAL_INSTANCING_ON" or "UNITY_SINGLE_PASS_STEREO"
            || keyword.StartsWith("STEREO_", StringComparison.Ordinal);

        internal static bool AreStagesIdentical(ShaderPreviewStage a, ShaderPreviewStage b)
        {
            if (!a.Bytecode.AsSpan().SequenceEqual(b.Bytecode) ||
                a.Buffers.Length != b.Buffers.Length ||
                a.Textures.Length != b.Textures.Length ||
                a.StructuredBuffers.Length != b.StructuredBuffers.Length ||
                a.InlineSamplers.Length != b.InlineSamplers.Length ||
                a.Uavs.Length != b.Uavs.Length ||
                a.SpecializationConstants.Length != b.SpecializationConstants.Length)
            {
                return false;
            }

            var buffersA = a.Buffers.OrderBy(buf => buf.Slot).ThenBy(buf => buf.DescriptorSet).ThenBy(buf => buf.Name, StringComparer.Ordinal).ToArray();
            var buffersB = b.Buffers.OrderBy(buf => buf.Slot).ThenBy(buf => buf.DescriptorSet).ThenBy(buf => buf.Name, StringComparer.Ordinal).ToArray();
            for (int i = 0; i < buffersA.Length; i++)
            {
                var ba = buffersA[i];
                var bb = buffersB[i];
                if (ba.Slot != bb.Slot || ba.Size != bb.Size || ba.DescriptorSet != bb.DescriptorSet ||
                    !string.Equals(ba.Name, bb.Name, StringComparison.Ordinal) ||
                    ba.Parameters.Length != bb.Parameters.Length ||
                    !AreInstancedArraysEqual(ba.InstancedArrays, bb.InstancedArrays))
                {
                    return false;
                }
                var paramsA = ba.Parameters.OrderBy(p => p.Offset).ThenBy(p => p.Name, StringComparer.Ordinal);
                var paramsB = bb.Parameters.OrderBy(p => p.Offset).ThenBy(p => p.Name, StringComparer.Ordinal);
                if (!paramsA.SequenceEqual(paramsB))
                {
                    return false;
                }
            }

            if (!a.Textures.OrderBy(t => t.Slot).ThenBy(t => t.DescriptorSet).ThenBy(t => t.Name, StringComparer.Ordinal)
                .SequenceEqual(b.Textures.OrderBy(t => t.Slot).ThenBy(t => t.DescriptorSet).ThenBy(t => t.Name, StringComparer.Ordinal)))
            {
                return false;
            }
            if (!a.StructuredBuffers.OrderBy(s => s.Slot).ThenBy(s => s.DescriptorSet).ThenBy(s => s.Name, StringComparer.Ordinal)
                .SequenceEqual(b.StructuredBuffers.OrderBy(s => s.Slot).ThenBy(s => s.DescriptorSet).ThenBy(s => s.Name, StringComparer.Ordinal)))
            {
                return false;
            }
            if (!a.InlineSamplers.OrderBy(s => s.Slot).ThenBy(s => s.Filter).ThenBy(s => s.WrapU).ThenBy(s => s.WrapV).ThenBy(s => s.WrapW).ThenBy(s => s.CompareMode)
                .SequenceEqual(b.InlineSamplers.OrderBy(s => s.Slot).ThenBy(s => s.Filter).ThenBy(s => s.WrapU).ThenBy(s => s.WrapV).ThenBy(s => s.WrapW).ThenBy(s => s.CompareMode)))
            {
                return false;
            }
            if (!a.Uavs.OrderBy(u => u.Slot).ThenBy(u => u.DescriptorSet).ThenBy(u => u.OriginalSlot).ThenBy(u => u.Name, StringComparer.Ordinal)
                .SequenceEqual(b.Uavs.OrderBy(u => u.Slot).ThenBy(u => u.DescriptorSet).ThenBy(u => u.OriginalSlot).ThenBy(u => u.Name, StringComparer.Ordinal)))
            {
                return false;
            }
            return a.SpecializationConstants.OrderBy(c => c.Slot).ThenBy(c => c.EncodedData).ThenBy(c => c.Name, StringComparer.Ordinal)
                .SequenceEqual(b.SpecializationConstants.OrderBy(c => c.Slot).ThenBy(c => c.EncodedData).ThenBy(c => c.Name, StringComparer.Ordinal));
        }

        private ProgramTable ReadProgramTable()
        {
            if (!_hasProgramBlobData || _compressedBlob is not { })
            {
                throw CreateFatalProgramBlobException("Missing serialized Direct3D 11 program data.");
            }
            int entrySize = ShaderSubProgramEntry.SerializedSize(_version);
            if (_segmentOffsets.Length == 0
                || _segmentCompressedLengths.Length != _segmentOffsets.Length
                || _segmentDecompressedLengths.Length != _segmentOffsets.Length
                || (entrySize == 2 * sizeof(int) && _segmentOffsets.Length != 1))
            {
                throw CreateFatalProgramBlobException("Invalid serialized Direct3D 11 program segment table.");
            }

            ReadSegment(0, out byte[] tableBytes, out int tableLength, out bool rented);
            try
            {
                if (tableLength < sizeof(int))
                {
                    throw CreateFatalProgramBlobException("Truncated serialized Direct3D 11 program table.");
                }
                int count = BinaryPrimitives.ReadInt32LittleEndian(tableBytes.AsSpan(0, tableLength));
                if (count < 0 || count > (tableLength - sizeof(int)) / entrySize)
                {
                    throw CreateFatalProgramBlobException("Invalid serialized shader program table size.");
                }
                int tableByteLength = count * entrySize;
                var entryTable = tableByteLength == 0 ? Array.Empty<byte>() : new byte[tableByteLength];
                if (tableByteLength > 0)
                {
                    Buffer.BlockCopy(tableBytes, sizeof(int), entryTable, 0, tableByteLength);
                }
                return new ProgramTable(entryTable, count, entrySize, sizeof(int) + tableByteLength, _segmentOffsets.Length);
            }
            finally
            {
                if (rented)
                {
                    BigArrayPool<byte>.Shared.Return(tableBytes);
                }
            }
        }

        private void ReadSegment(int segment, out byte[] buffer, out int length, out bool rented)
        {
            if (_compressedBlob is not { } compressed)
            {
                throw CreateFatalProgramBlobException("Missing serialized Direct3D 11 program data.");
            }

            uint offset = _segmentOffsets[segment];
            uint compressedLength = _segmentCompressedLengths[segment];
            uint size = _segmentDecompressedLengths[segment];
            // Validate structural bounds without imposing an artificial size ceiling on valid monolithic
            // pre-2019.3 shader blobs, while rejecting impossible LZ4 expansion ratios from corrupt headers.
            if (size == 0
                || size > (uint)Array.MaxLength
                || compressedLength == 0
                || (ulong)offset + compressedLength > (ulong)compressed.Length
                || (ulong)size > (ulong)compressedLength * 256UL + 64UL)
            {
                throw CreateFatalProgramBlobException($"Invalid bounds for serialized Direct3D 11 program segment {segment}.");
            }

            var cacheKey = new SegmentCacheKey(_readerId, segment);
            lock (s_segmentCacheLock)
            {
                if (s_sharedSegments.TryGetValue(cacheKey, out var cachedNode))
                {
                    Promote(s_sharedSegmentLru, cachedNode);
                    buffer = cachedNode.Value.Bytes;
                    length = buffer.Length;
                    rented = false;
                    return;
                }
            }

            int expectedSize = (int)size;
            if (expectedSize <= SharedSegmentCacheMaxBytes)
            {
                var decoded = new byte[expectedSize];
                if (LZ4Codec.Decode(compressed.AsSpan((int)offset, (int)compressedLength), decoded) != decoded.Length)
                {
                    throw CreateFatalProgramBlobException($"Serialized Direct3D 11 program segment {segment} could not be decompressed.");
                }

                lock (s_segmentCacheLock)
                {
                    if (s_sharedSegments.TryGetValue(cacheKey, out var existing))
                    {
                        Promote(s_sharedSegmentLru, existing);
                        buffer = existing.Value.Bytes;
                        length = buffer.Length;
                        rented = false;
                        return;
                    }

                    var node = new LinkedListNode<SegmentCacheEntry>(new SegmentCacheEntry(cacheKey, decoded));
                    s_sharedSegmentLru.AddFirst(node);
                    s_sharedSegments.Add(cacheKey, node);
                    s_sharedSegmentBytes += decoded.LongLength;

                    while ((s_sharedSegments.Count > SharedSegmentCacheMaxEntries || s_sharedSegmentBytes > SharedSegmentCacheMaxBytes)
                        && s_sharedSegmentLru.Last is { } oldest)
                    {
                        s_sharedSegmentLru.RemoveLast();
                        s_sharedSegments.Remove(oldest.Value.Key);
                        s_sharedSegmentBytes -= oldest.Value.Bytes.LongLength;
                    }
                }

                buffer = decoded;
                length = expectedSize;
                rented = false;
                return;
            }

            // Large segments (> SharedSegmentCacheMaxBytes, e.g., monolithic Unity 5.5-2018.x blobs) bypass the
            // strong shared LRU to keep its byte budget bounded, while using a per-reader WeakReference so
            // consecutive stage/table reads on the same shader avoid repeated full-segment LZ4 decodes.
            lock (_memoLock)
            {
                if (_lastLargeSegmentIndex == segment
                    && _lastLargeSegmentData != null
                    && _lastLargeSegmentData.TryGetTarget(out var cachedLarge)
                    && cachedLarge.Length == expectedSize)
                {
                    buffer = cachedLarge;
                    length = expectedSize;
                    rented = false;
                    return;
                }
            }

            var decodedLarge = new byte[expectedSize];
            if (LZ4Codec.Decode(compressed.AsSpan((int)offset, (int)compressedLength), decodedLarge) != expectedSize)
            {
                throw CreateFatalProgramBlobException($"Serialized Direct3D 11 program segment {segment} could not be decompressed.");
            }

            lock (_memoLock)
            {
                _lastLargeSegmentIndex = segment;
                _lastLargeSegmentData = new WeakReference<byte[]>(decodedLarge);
            }

            buffer = decodedLarge;
            length = expectedSize;
            rented = false;
        }

        private T ReadEntry<T>(uint index, Func<BinaryReader, T> read)
        {
            var programs = _programs.Value;
            if (index >= (uint)programs.EntryCount)
            {
                throw new InvalidDataException($"Invalid serialized GPU program index {index}.");
            }
            int entryOffset = (int)index * programs.EntrySize;
            ShaderSubProgramEntry entry;
            using (var entryReader = new BinaryReader(new ReadOnlyMemoryStream(programs.EntryTableBytes.AsMemory(entryOffset, programs.EntrySize))))
            {
                entry = new ShaderSubProgramEntry(entryReader, _version);
            }
            if ((uint)entry.Segment >= (uint)programs.SegmentCount)
            {
                throw new InvalidDataException($"Invalid segment {entry.Segment} for serialized GPU program {index}.");
            }

            ReadSegment(entry.Segment, out byte[] bytes, out int segmentLength, out bool rented);
            try
            {
                int minOffset = entry.Segment == 0 ? programs.TableEnd : 0;
                if (entry.Offset < minOffset || (entry.Offset & 3) != 0 ||
                    entry.Length <= 0 || entry.Offset > segmentLength - entry.Length)
                {
                    throw new InvalidDataException($"Invalid bounds for serialized GPU program {index}.");
                }
                using var stream = new ReadOnlyMemoryStream(bytes.AsMemory(entry.Offset, entry.Length));
                using var reader = new BinaryReader(stream);
                return read(reader);
            }
            finally
            {
                if (rented)
                {
                    BigArrayPool<byte>.Shared.Return(bytes);
                }
            }
        }

        private ShaderPreviewStage ReadStage(Pass definition, ShaderPreviewProgramKind kind, Variant variant)
        {
            var key = new StageCacheKey(
                definition.PassIndex,
                kind,
                variant.BlobIndex,
                variant.ParameterIndex ?? 0u,
                variant.ParameterIndex.HasValue,
                variant.ProgramType,
                variant.LegacyVariantIndex);

            lock (_memoLock)
            {
                if (_stageCache.TryGetValue(key, out var cachedNode))
                {
                    Promote(_stageCacheLru, cachedNode);
                    _stageCacheHits++;
                    return cachedNode.Value.Stage;
                }
                _stageCacheMisses++;
            }

            var stage = ReadStageUncached(variant, definition.Names);
            long estimatedBytes = EstimateStageMemoryBytes(stage);

            if (estimatedBytes <= MaxCachedStageBytesPerReader)
            {
                lock (_memoLock)
                {
                    if (_stageCache.TryGetValue(key, out var existing))
                    {
                        Promote(_stageCacheLru, existing);
                        return existing.Value.Stage;
                    }

                    var node = new LinkedListNode<StageCacheEntry>(new StageCacheEntry(key, stage, estimatedBytes));
                    _stageCacheLru.AddFirst(node);
                    _stageCache.Add(key, node);
                    _stageCacheBytes += estimatedBytes;

                    while ((_stageCache.Count > MaxCachedStagesPerReader || _stageCacheBytes > MaxCachedStageBytesPerReader)
                        && _stageCacheLru.Last is { } oldest)
                    {
                        _stageCacheLru.RemoveLast();
                        _stageCache.Remove(oldest.Value.Key);
                        _stageCacheBytes -= oldest.Value.EstimatedBytes;
                    }
                }
            }

            return stage;
        }

        private static long EstimateStageMemoryBytes(ShaderPreviewStage stage)
        {
            long bytes = 256L + (stage.Bytecode?.LongLength ?? 0L);
            if (stage.Buffers != null)
            {
                for (int i = 0; i < stage.Buffers.Length; i++)
                {
                    var buf = stage.Buffers[i];
                    bytes += 64L + (long)buf.Parameters.Length * 48L + (long)buf.InstancedArrays.Length * 96L;
                }
            }
            bytes += (long)(stage.Textures?.Length ?? 0) * 48L;
            bytes += (long)(stage.StructuredBuffers?.Length ?? 0) * 32L;
            bytes += (long)(stage.InlineSamplers?.Length ?? 0) * 32L;
            bytes += (long)(stage.Uavs?.Length ?? 0) * 40L;
            bytes += (long)(stage.SpecializationConstants?.Length ?? 0) * 32L;
            return bytes;
        }

        private static void Promote<T>(LinkedList<T> list, LinkedListNode<T> node)
        {
            if (!ReferenceEquals(list.First, node))
            {
                list.Remove(node);
                list.AddFirst(node);
            }
        }

        private ShaderPreviewStage ReadStageUncached(Variant variant, IReadOnlyDictionary<int, string> names)
        {
            var sub = variant.LegacyProgram;
            uint index = variant.BlobIndex;
            var specific = sub?.m_Parameters;
            var common = variant.CommonParameters;

            var (bytecode, inlineEmbedded) = ReadEntry(index, reader =>
            {
                var code = new ShaderSubProgram(reader);
                var dxbc = DxbcDisassembler.GetBytecode(code.m_ProgramCode).ToArray();
                if (code.m_ProgramType != variant.ProgramType)
                {
                    throw new InvalidDataException($"GPU program {index} does not contain the declared Direct3D 11 stage.");
                }
                if ((specific != null || variant.ParameterIndex.HasValue) != (common != null))
                {
                    throw new InvalidDataException("The stage has an incomplete common and per-variant parameter layout.");
                }

                if (variant.ParameterIndex.HasValue)
                {
                    if (reader.BaseStream.Position < reader.BaseStream.Length)
                    {
                        ReadProgramChannels(reader);
                        if (reader.BaseStream.Position != reader.BaseStream.Length)
                        {
                            throw new InvalidDataException("Unexpected data after the player program channels.");
                        }
                    }
                    return (dxbc, (EmbeddedBindings?)null);
                }

                EmbeddedBindings parsedEmbedded = code.m_ProgramCode.Length > 0
                    && code.m_ProgramCode[0] == 2
                    && reader.BaseStream.Position < reader.BaseStream.Length
                        ? ReadEmbeddedBindings(reader, decodeVulkanBindings: false)
                        : EmbeddedBindings.Empty;
                return (dxbc, (EmbeddedBindings?)parsedEmbedded);
            });

            string NameOf(int id) => ReadNameIndex(names, id);
            string TryNameOf(int id, string fallbackPrefix) => names.TryGetValue(id, out var n) ? n : $"{fallbackPrefix}_{id}";

            EmbeddedBindings embedded = variant.ParameterIndex is uint parametersIndex
                ? ReadEntry(parametersIndex, static parameters => ReadPlayerBindings(parameters, decodeVulkanBindings: false))
                : inlineEmbedded ?? EmbeddedBindings.Empty;

            var layoutList = Parameters(sub?.m_ConstantBuffers, p => p.m_ConstantBuffers)
                .Select(ReadLayout)
                .Concat(embedded.Layouts)
                .ToList();

            // Fold any ungrouped vector/matrix parameters into a synthetic $Globals layout if present.
            var ungroupedParams = new List<ShaderPreviewParameter>();
            foreach (var v in Parameters(sub?.m_VectorParams, p => p.m_VectorParams))
            {
                ungroupedParams.Add(new ShaderPreviewParameter(NameOf(v.m_NameIndex), v.m_Type, 1, v.m_Dim, false, ReadArraySize(v.m_ArraySize), v.m_Index));
            }
            foreach (var m in Parameters(sub?.m_MatrixParams, p => p.m_MatrixParams))
            {
                ungroupedParams.Add(new ShaderPreviewParameter(NameOf(m.m_NameIndex), m.m_Type, m.m_RowCount, 4, true, ReadArraySize(m.m_ArraySize), m.m_Index));
            }
            if (ungroupedParams.Count > 0)
            {
                int computedSize = ComputeMinimumBufferSize(ungroupedParams);
                layoutList.Add(new ConstantBufferLayout("$Globals", computedSize, true, ungroupedParams.ToArray()));
            }

            var constants = layoutList
                .GroupBy(layout => layout.Name, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
            var buffers = new List<ShaderPreviewBuffer>();
            var slots = new HashSet<int>();
            var bindings = Parameters(sub?.m_ConstantBufferBindings, p => p.m_ConstantBufferBindings)
                .Select(binding => (Name: NameOf(binding.m_NameIndex), Slot: binding.m_Index))
                .Concat(embedded.Buffers.Select(b => (b.Name, b.Slot))).Distinct();
            foreach (var (name, slot) in bindings)
            {
                if (slot is < 0 or >= 14 || !slots.Add(slot) || !constants.Remove(name, out var layouts) ||
                    layouts.Count(layout => !layout.IsPartial) > 1)
                {
                    throw new InvalidDataException($"Invalid constant buffer binding '{name}'.");
                }
                int size = layouts.Max(layout => layout.Size);
                if (size is <= 0 or > 65536)
                {
                    throw new InvalidDataException($"Invalid constant buffer size for '{name}'.");
                }
                var parameters = MergeConstantBufferParameters(name, layouts);
                var instancedArrays = MergeConstantBufferInstancedArrays(layouts);
                buffers.Add(new ShaderPreviewBuffer(name, slot, size, parameters)
                {
                    InstancedArrays = instancedArrays
                });
            }
            if (constants.Values.SelectMany(layouts => layouts).Any(layout => layout.Parameters.Length != 0))
            {
                throw new InvalidDataException("The stage contains constants with no buffer binding.");
            }

            var textures = Parameters(sub?.m_TextureParams, p => p.m_TextureParams)
                .Select(binding => ReadTextureBinding(NameOf(binding.m_NameIndex), binding.m_Index, binding.m_SamplerIndex, binding.m_Dim, binding.m_MultiSampled))
                .Concat(embedded.Textures.Select(t => t.Binding))
                .Distinct()
                .ToArray();
            var samplers = Parameters(sub?.m_Samplers, p => p.m_Samplers)
                .Select(binding => ReadInlineSampler(binding.sampler, binding.bindPoint))
                .Concat(embedded.Samplers.Select(s => s.Binding))
                .Distinct()
                .ToArray();
            var structuredBuffers = Parameters(sub?.m_BufferParams, p => p.m_BufferParams)
                .Select(binding => new ShaderPreviewStructuredBufferBinding(NameOf(binding.m_NameIndex), binding.m_Index))
                .Concat(embedded.StructuredBuffers.Select(b => new ShaderPreviewStructuredBufferBinding(b.Name, b.Slot)))
                .Distinct()
                .ToArray();
            var uavs = Parameters(sub?.m_UAVParams, p => p.m_UAVParams)
                .Select(binding => new ShaderPreviewUavBinding(NameOf(binding.m_NameIndex), binding.m_Index, binding.m_OriginalIndex))
                .Concat(embedded.Uavs.Select(u => u.Binding))
                .Distinct()
                .ToArray();
            var specConstants = (common?.m_SpecializationConstantParams ?? [])
                .Concat(specific?.m_SpecializationConstantParams ?? [])
                .Select(p => new ShaderPreviewSpecializationConstant(
                    TryNameOf(p.NameIndex, "spec"),
                    unchecked((int)p.Binding.Slot),
                    p.Binding.EncodedData))
                .Concat(embedded.SpecializationConstants)
                .Distinct()
                .ToArray();
            return new ShaderPreviewStage(bytecode, buffers.ToArray(), textures)
            {
                StructuredBuffers = structuredBuffers,
                InlineSamplers = samplers,
                Uavs = uavs,
                SpecializationConstants = specConstants
            };

            // Unity 2020.3.2 and later share bindings across the variants of a stage.
            IEnumerable<T> Parameters<T>(T[]? legacy, Func<SerializedProgramParameters, T[]> select) =>
                common == null ? (legacy ?? []) : specific == null ? select(common) : select(common).Concat(select(specific));

            ConstantBufferLayout ReadLayout(ConstantBuffer buffer) =>
                ReadConstantBufferLayout(buffer, NameOf);
        }

        internal static ConstantBufferLayout ReadConstantBufferLayout(ConstantBuffer buffer, Func<int, string> nameOf)
        {
            string name = nameOf(buffer.m_NameIndex);
            var parameters = new List<ShaderPreviewParameter>(
                buffer.m_MatrixParams.Length + buffer.m_VectorParams.Length);
            List<ShaderPreviewInstancedArray>? instancedArrays = null;

            foreach (var m in buffer.m_MatrixParams)
            {
                var param = new ShaderPreviewParameter(
                    nameOf(m.m_NameIndex), m.m_Type, m.m_RowCount, 4, true, ReadArraySize(m.m_ArraySize), m.m_Index);
                parameters.Add(param);
                TryAddPlainInstancedArray(name, param, ref instancedArrays);
            }

            foreach (var v in buffer.m_VectorParams)
            {
                var param = new ShaderPreviewParameter(
                    nameOf(v.m_NameIndex), v.m_Type, 1, v.m_Dim, false, ReadArraySize(v.m_ArraySize), v.m_Index);
                parameters.Add(param);
                TryAddPlainInstancedArray(name, param, ref instancedArrays);
            }

            foreach (var s in buffer.m_StructParams)
            {
                string structName = nameOf(s.m_NameIndex);
                var members = new List<ShaderPreviewParameter>(s.m_MatrixParams.Length + s.m_VectorParams.Length);
                foreach (var m in s.m_MatrixParams)
                {
                    members.Add(new ShaderPreviewParameter(
                        nameOf(m.m_NameIndex), m.m_Type, m.m_RowCount, 4, true, ReadArraySize(m.m_ArraySize), m.m_Index));
                }
                foreach (var v in s.m_VectorParams)
                {
                    members.Add(new ShaderPreviewParameter(
                        nameOf(v.m_NameIndex), v.m_Type, 1, v.m_Dim, false, ReadArraySize(v.m_ArraySize), v.m_Index));
                }
                UnfoldStructMembers(parameters, ref instancedArrays, name, structName, s.m_Index, s.m_ArraySize, s.m_StructSize, members);
            }

            return new ConstantBufferLayout(name, buffer.m_Size, buffer.m_IsPartialCB, parameters.ToArray(),
                instancedArrays?.ToArray());
        }

        internal static void UnfoldStructMembers(
            List<ShaderPreviewParameter> destination,
            string structName,
            int structBaseOffset,
            int structArraySize,
            int structSize,
            IReadOnlyList<ShaderPreviewParameter> members)
        {
            List<ShaderPreviewInstancedArray>? unused = null;
            UnfoldStructMembersCore(destination, ref unused, bufferName: string.Empty, structName,
                structBaseOffset, structArraySize, structSize, members, allowInstancedCompaction: false);
        }

        internal static void UnfoldStructMembers(
            List<ShaderPreviewParameter> destination,
            ref List<ShaderPreviewInstancedArray>? instancedArrays,
            string bufferName,
            string structName,
            int structBaseOffset,
            int structArraySize,
            int structSize,
            IReadOnlyList<ShaderPreviewParameter> members) =>
            UnfoldStructMembersCore(destination, ref instancedArrays, bufferName, structName,
                structBaseOffset, structArraySize, structSize, members, allowInstancedCompaction: true);

        private static void UnfoldStructMembersCore(
            List<ShaderPreviewParameter> destination,
            ref List<ShaderPreviewInstancedArray>? instancedArrays,
            string bufferName,
            string structName,
            int structBaseOffset,
            int structArraySize,
            int structSize,
            IReadOnlyList<ShaderPreviewParameter> members,
            bool allowInstancedCompaction)
        {
            int count = ReadArraySize(structArraySize);
            if (members.Count == 0)
            {
                return;
            }

            bool membersAreAbsolute = structBaseOffset > 0 && structSize > 0
                && members.All(m => m.Offset >= structBaseOffset && m.Offset < structBaseOffset + structSize);

            int stride = structSize;
            if (stride <= 0 && count > 1)
            {
                int maxEnd = 0;
                foreach (var m in members)
                {
                    int rel = membersAreAbsolute ? m.Offset - structBaseOffset : m.Offset;
                    int width = m.IsMatrix ? m.Rows * 16 : m.Columns * sizeof(float);
                    int elemStride = m.IsMatrix ? width : 16;
                    int end = rel + (ReadArraySize(m.ArraySize) - 1) * elemStride + width;
                    if (end > maxEnd)
                    {
                        maxEnd = end;
                    }
                }
                stride = (maxEnd + 15) & ~15;
            }

            if (allowInstancedCompaction && IsInstancedStructArray(bufferName, structName, count))
            {
                var instMembers = new ShaderPreviewInstancedMember[members.Count];
                for (int i = 0; i < members.Count; i++)
                {
                    var member = members[i];
                    int relOffset = membersAreAbsolute ? member.Offset - structBaseOffset : member.Offset;
                    int memberArraySize = ReadArraySize(member.ArraySize);
                    string cleanName = StripStructPrefix(structName, member.Name);
                    instMembers[i] = new ShaderPreviewInstancedMember(
                        cleanName, member.Type, member.Rows, member.Columns, member.IsMatrix, memberArraySize, relOffset);
                    string fullName = FormatStructMemberName(structName, member.Name, count, 0);
                    destination.Add(member with
                    {
                        Name = fullName,
                        ArraySize = memberArraySize,
                        Offset = structBaseOffset + relOffset
                    });
                }
                instancedArrays ??= [];
                instancedArrays.Add(new ShaderPreviewInstancedArray(structName, structBaseOffset, stride, count, instMembers));
                return;
            }

            for (int element = 0; element < count; element++)
            {
                int elementOffset = structBaseOffset + element * stride;
                foreach (var member in members)
                {
                    int relOffset = membersAreAbsolute ? member.Offset - structBaseOffset : member.Offset;
                    string fullName = FormatStructMemberName(structName, member.Name, count, element);
                    destination.Add(member with
                    {
                        Name = fullName,
                        ArraySize = ReadArraySize(member.ArraySize),
                        Offset = elementOffset + relOffset
                    });
                }
            }
        }

        internal static bool IsInstancedStructArray(string bufferName, string structName, int arrayCount)
        {
            if (arrayCount <= 1)
            {
                return false;
            }
            if (bufferName.StartsWith("UnityInstancing_", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (structName.EndsWith("Array", StringComparison.Ordinal) &&
                (structName.StartsWith("unity_", StringComparison.OrdinalIgnoreCase) || arrayCount >= 8))
            {
                return true;
            }
            return arrayCount >= 16;
        }

        internal static bool IsPlainInstancedArrayParameter(string bufferName, ShaderPreviewParameter param)
        {
            if (param.ArraySize <= 1)
            {
                return false;
            }
            if (bufferName.StartsWith("UnityInstancing_", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return param.Name.EndsWith("Array", StringComparison.Ordinal) &&
                (param.Name.StartsWith("unity_", StringComparison.Ordinal) || param.Name.StartsWith("_", StringComparison.Ordinal));
        }

        private static void TryAddPlainInstancedArray(
            string bufferName,
            ShaderPreviewParameter param,
            ref List<ShaderPreviewInstancedArray>? instancedArrays)
        {
            if (!IsPlainInstancedArrayParameter(bufferName, param))
            {
                return;
            }
            int elementStride = param.IsMatrix ? param.Rows * 16 : 16;
            instancedArrays ??= [];
            instancedArrays.Add(new ShaderPreviewInstancedArray(
                param.Name,
                param.Offset,
                elementStride,
                param.ArraySize,
                [
                    new ShaderPreviewInstancedMember(
                        param.Name, param.Type, param.Rows, param.Columns, param.IsMatrix, 1, 0)
                ]));
        }

        private static string StripStructPrefix(string structName, string memberName)
        {
            if (!string.IsNullOrEmpty(structName) && memberName.StartsWith(structName + ".", StringComparison.Ordinal))
            {
                return memberName[(structName.Length + 1)..];
            }
            return memberName;
        }

        internal static ShaderPreviewInstancedArray[] MergeConstantBufferInstancedArrays(IEnumerable<ConstantBufferLayout> layouts)
        {
            List<ShaderPreviewInstancedArray>? merged = null;
            foreach (var layout in layouts)
            {
                if (layout.InstancedArrays is not { Length: > 0 } arrays)
                {
                    continue;
                }
                merged ??= [];
                foreach (var arr in arrays)
                {
                    bool duplicate = false;
                    for (int i = 0; i < merged.Count; i++)
                    {
                        var existing = merged[i];
                        if (string.Equals(existing.Name, arr.Name, StringComparison.Ordinal) &&
                            existing.BaseOffset == arr.BaseOffset &&
                            existing.ElementStride == arr.ElementStride &&
                            existing.MaxInstances == arr.MaxInstances)
                        {
                            if (arr.Members.Length > existing.Members.Length)
                            {
                                merged[i] = arr;
                            }
                            duplicate = true;
                            break;
                        }
                    }
                    if (!duplicate)
                    {
                        merged.Add(arr);
                    }
                }
            }
            return merged == null ? [] : merged.ToArray();
        }

        private static bool AreInstancedArraysEqual(ShaderPreviewInstancedArray[]? a, ShaderPreviewInstancedArray[]? b)
        {
            int lenA = a?.Length ?? 0;
            int lenB = b?.Length ?? 0;
            if (lenA != lenB)
            {
                return false;
            }
            if (lenA == 0)
            {
                return true;
            }
            var orderedA = a!.OrderBy(x => x.BaseOffset).ThenBy(x => x.Name, StringComparer.Ordinal).ToArray();
            var orderedB = b!.OrderBy(x => x.BaseOffset).ThenBy(x => x.Name, StringComparer.Ordinal).ToArray();
            for (int i = 0; i < lenA; i++)
            {
                var ia = orderedA[i];
                var ib = orderedB[i];
                if (!string.Equals(ia.Name, ib.Name, StringComparison.Ordinal) ||
                    ia.BaseOffset != ib.BaseOffset ||
                    ia.ElementStride != ib.ElementStride ||
                    ia.MaxInstances != ib.MaxInstances ||
                    !ia.Members.SequenceEqual(ib.Members))
                {
                    return false;
                }
            }
            return true;
        }

        private static string FormatStructMemberName(string structName, string memberName, int arrayCount, int elementIndex)
        {
            if (string.IsNullOrEmpty(structName))
            {
                return arrayCount > 1 ? $"[{elementIndex}].{memberName}" : memberName;
            }

            string suffix = memberName;
            if (memberName.StartsWith(structName + ".", StringComparison.Ordinal))
            {
                suffix = memberName[(structName.Length + 1)..];
            }
            else if (memberName.StartsWith(structName + "[", StringComparison.Ordinal))
            {
                return memberName;
            }

            return arrayCount > 1
                ? $"{structName}[{elementIndex}].{suffix}"
                : $"{structName}.{suffix}";
        }

        internal static ShaderPreviewParameter[] MergeConstantBufferParameters(string bufferName, IEnumerable<ConstantBufferLayout> layouts)
        {
            var byOffset = new Dictionary<int, ShaderPreviewParameter>();
            foreach (var parameter in layouts.SelectMany(layout => layout.Parameters))
            {
                if (!byOffset.TryGetValue(parameter.Offset, out var existing))
                {
                    byOffset.Add(parameter.Offset, parameter);
                    continue;
                }

                bool compatible = string.Equals(existing.Name, parameter.Name, StringComparison.Ordinal)
                    && existing.Rows == parameter.Rows
                    && existing.Columns == parameter.Columns
                    && existing.IsMatrix == parameter.IsMatrix
                    && existing.ArraySize == parameter.ArraySize;
                if (!compatible)
                {
                    throw new InvalidDataException($"Constant buffer '{bufferName}' has conflicting declarations for offset {parameter.Offset} ('{existing.Name}' vs '{parameter.Name}').");
                }
            }

            return byOffset.Values.ToArray();
        }

        private static int ComputeMinimumBufferSize(IReadOnlyList<ShaderPreviewParameter> parameters)
        {
            int maxEnd = 0;
            foreach (var p in parameters)
            {
                int width = p.IsMatrix ? p.Rows * 16 : p.Columns * sizeof(float);
                int stride = p.IsMatrix ? width : 16;
                int end = p.Offset + (ReadArraySize(p.ArraySize) - 1) * stride + width;
                if (end > maxEnd)
                {
                    maxEnd = end;
                }
            }
            return (maxEnd + 15) & ~15;
        }

        internal static EmbeddedBindings ReadPlayerBindings(BinaryReader reader, bool decodeVulkanBindings = false)
        {
            int version = reader.ReadInt32();
            return version switch
            {
                PlayerParamFormatUnity7 => ReadPlayerBindingsUnity7(reader, decodeVulkanBindings),
                PlayerParamFormat2020 => ReadPlayerBindings2020OrTuanjie(reader, isTuanjie: false, decodeVulkanBindings),
                PlayerParamFormatTuanjie2023 => ReadPlayerBindings2020OrTuanjie(reader, isTuanjie: true, decodeVulkanBindings),
                _ => throw new NotSupportedException($"Unsupported player shader parameter format {version}.")
            };
        }

        private static EmbeddedBindings ReadPlayerBindings2020OrTuanjie(BinaryReader reader, bool isTuanjie, bool decodeVulkanBindings)
        {
            int groupCount = ReadCount(reader, 64);
            var layouts = new List<ConstantBufferLayout>(groupCount);
            for (int i = 0; i < groupCount; i++)
            {
                string name = ReadString(reader);
                int size = ReadCount(reader, 65536);
                if (isTuanjie)
                {
                    _ = reader.ReadInt32(); // m_totalParameterCount
                }

                int paramCount = ReadCount(reader, 4096);
                var fields = new List<ShaderPreviewParameter>(paramCount);
                List<ShaderPreviewInstancedArray>? instancedArrays = null;
                for (int j = 0; j < paramCount; j++)
                {
                    var parameter = ReadProgramParameter(reader);
                    if (isTuanjie)
                    {
                        _ = reader.ReadInt32(); // m_IndexInCB
                    }
                    var normalized = parameter with { ArraySize = ReadArraySize(parameter.ArraySize) };
                    fields.Add(normalized);
                    TryAddPlainInstancedArray(name, normalized, ref instancedArrays);
                }

                int structCount = ReadCount(reader, 4096);
                for (int j = 0; j < structCount; j++)
                {
                    string structName = ReadString(reader);
                    int structIndex = reader.ReadInt32();
                    int structArraySize = ReadCount(reader, 4096);
                    int structSize = ReadCount(reader, 65536);
                    if (isTuanjie)
                    {
                        _ = reader.ReadInt32(); // m_IndexInCB
                    }
                    int memberCount = ReadCount(reader, 4096);
                    var members = new ShaderPreviewParameter[memberCount];
                    for (int k = 0; k < memberCount; k++)
                    {
                        var member = ReadProgramParameter(reader);
                        if (isTuanjie)
                        {
                            _ = reader.ReadInt32(); // m_IndexInCB
                        }
                        members[k] = member with { ArraySize = ReadArraySize(member.ArraySize) };
                    }
                    UnfoldStructMembers(fields, ref instancedArrays, name, structName, structIndex, structArraySize, structSize, members);
                }

                if (name.Length != 0 || size != 0 || fields.Count != 0)
                {
                    layouts.Add(new ConstantBufferLayout(name, size, true, fields.ToArray(), instancedArrays?.ToArray()));
                }
            }

            return ReadResourceList(reader, layouts, decodeVulkanBindings);
        }

        private static EmbeddedBindings ReadPlayerBindingsUnity7(BinaryReader reader, bool decodeVulkanBindings)
        {
            int specCount = ReadCount(reader, 256);
            var specConstants = new ShaderPreviewSpecializationConstant[specCount];
            for (int i = 0; i < specCount; i++)
            {
                string name = ReadString(reader);
                var binding = ReadUnity7Binding(reader, expectedKind: -1);
                specConstants[i] = new ShaderPreviewSpecializationConstant(name, binding.Slot, binding.Encoded);
            }
            var layouts = new ConstantBufferLayout[ReadCount(reader, 64)];
            for (int i = 0; i < layouts.Length; i++)
            {
                string name = ReadString(reader);
                int size = ReadCount(reader, 65536);
                var fields = new List<ShaderPreviewParameter>();
                List<ShaderPreviewInstancedArray>? instancedArrays = null;
                ReadUnity7Fields(reader, name, size, matrix: false, fields);
                ReadUnity7Fields(reader, name, size, matrix: true, fields);
                for (int f = 0; f < fields.Count; f++)
                {
                    TryAddPlainInstancedArray(name, fields[f], ref instancedArrays);
                }

                int structCount = ReadCount(reader, 4096);
                for (int j = 0; j < structCount; j++)
                {
                    string structName = ReadString(reader);
                    int structIndex = ReadCount(reader, size);
                    int structArraySize = ReadCount(reader, 4096);
                    int structSize = ReadCount(reader, 65536);
                    var members = new List<ShaderPreviewParameter>();
                    ReadUnity7Fields(reader, structName, size, matrix: false, members);
                    ReadUnity7Fields(reader, structName, size, matrix: true, members);
                    UnfoldStructMembers(fields, ref instancedArrays, name, structName, structIndex, structArraySize, structSize, members);
                }

                layouts[i] = new ConstantBufferLayout(name, size, true, fields.ToArray(), instancedArrays?.ToArray());
            }

            int maxSlot = decodeVulkanBindings ? 65536 : 128;
            int maxSamplerSlot = decodeVulkanBindings ? 65536 : 16;

            var textures = new EmbeddedTextureEntry[ReadCount(reader, 128)];
            for (int i = 0; i < textures.Length; i++)
            {
                string name = ReadString(reader);
                var texBind = ReadUnity7Binding(reader, expectedKind: 0x30);
                var sampBind = ReadUnity7Binding(reader, expectedKind: 0x50);
                int rawDim = reader.ReadInt32();
                bool multiSampled = (rawDim & 1) != 0;
                int dim = rawDim >> 1;
                DecodeSlot(texBind.Slot, decodeVulkanBindings, out int slot, out int descriptorSet, out byte stageMask);
                int samplerSlot = sampBind.Slot == -1
                    ? -1
                    : (decodeVulkanBindings ? (int)(unchecked((uint)sampBind.Slot) & 0xFFFFu) : sampBind.Slot);
                textures[i] = new EmbeddedTextureEntry(
                    ReadTextureBinding(name, slot, samplerSlot, dim, multiSampled, descriptorSet, maxSlot, maxSamplerSlot),
                    stageMask);
            }

            var structuredBuffers = new EmbeddedResourceBinding[ReadCount(reader, 128)];
            for (int i = 0; i < structuredBuffers.Length; i++)
            {
                string name = ReadString(reader);
                var bind = ReadUnity7Binding(reader, expectedKind: -1);
                DecodeSlot(bind.Slot, decodeVulkanBindings, out int slot, out int descriptorSet, out byte stageMask);
                structuredBuffers[i] = new EmbeddedResourceBinding(name, slot, descriptorSet, stageMask);
            }

            var buffers = new EmbeddedResourceBinding[ReadCount(reader, 64)];
            for (int i = 0; i < buffers.Length; i++)
            {
                string name = ReadString(reader);
                var bind = ReadUnity7Binding(reader, expectedKind: 0);
                DecodeSlot(bind.Slot, decodeVulkanBindings, out int slot, out int descriptorSet, out byte stageMask);
                buffers[i] = new EmbeddedResourceBinding(name, slot, descriptorSet, stageMask);
            }

            var uavs = new EmbeddedUavEntry[ReadCount(reader, 64)];
            for (int i = 0; i < uavs.Length; i++)
            {
                string name = ReadString(reader);
                var bind = ReadUnity7Binding(reader, expectedKind: -1);
                var orig = ReadUnity7Binding(reader, expectedKind: -1);
                DecodeSlot(bind.Slot, decodeVulkanBindings, out int slot, out int descriptorSet, out byte stageMask);
                uavs[i] = new EmbeddedUavEntry(
                    new ShaderPreviewUavBinding(name, slot, orig.Slot) { DescriptorSet = descriptorSet },
                    stageMask);
            }

            var samplers = new EmbeddedSamplerEntry[ReadCount(reader, 64)];
            for (int i = 0; i < samplers.Length; i++)
            {
                uint encodedSampler = reader.ReadUInt32();
                var bind = ReadUnity7Binding(reader, expectedKind: -1);
                DecodeSlot(bind.Slot, decodeVulkanBindings, out int slot, out _, out byte stageMask);
                samplers[i] = new EmbeddedSamplerEntry(ReadInlineSampler(encodedSampler, slot, maxSamplerSlot), stageMask);
            }

            if (reader.BaseStream.Position != reader.BaseStream.Length)
            {
                throw new InvalidDataException("Unexpected data after player shader bindings.");
            }
            return new EmbeddedBindings(layouts, buffers, textures, structuredBuffers, uavs, samplers, specConstants);
        }

        private static void ReadUnity7Fields(BinaryReader reader, string ownerName, int size, bool matrix, List<ShaderPreviewParameter> fields)
        {
            int fieldCount = ReadCount(reader, 4096);
            for (int j = 0; j < fieldCount; j++)
            {
                string field = ReadString(reader);
                int dimension = reader.ReadInt32();
                if (dimension is < 1 or > 4)
                {
                    throw new NotSupportedException($"Unsupported player shader field layout {dimension} for '{field}'.");
                }
                int count = ReadArraySize(ReadCount(reader, 4096));
                int offset = ReadCount(reader, size);
                int width = matrix ? dimension * 16 : dimension * sizeof(float);
                int stride = matrix ? width : 16;
                if (size > 0 && offset + (count - 1) * stride + width > size)
                {
                    throw new InvalidDataException($"Shader field '{field}' exceeds constant buffer '{ownerName}'.");
                }
                fields.Add(new ShaderPreviewParameter(field, 0, matrix ? dimension : 1, matrix ? 4 : dimension, matrix, count, offset));
            }
        }

        private static (uint Encoded, int Slot) ReadUnity7Binding(BinaryReader reader, int expectedKind)
        {
            uint encoded = reader.ReadUInt32();
            int slot = reader.ReadInt32();
            uint extra = reader.ReadUInt32();
            if (extra != 0 && expectedKind >= 0 && slot != -1)
            {
                throw new NotSupportedException($"Unsupported player shader resource binding extra data 0x{extra:X8} (0x{encoded:X8}).");
            }
            if (expectedKind >= 0 && slot != -1 && (encoded >> 24) != (uint)expectedKind)
            {
                throw new NotSupportedException($"Unsupported player shader resource binding 0x{encoded:X8}.");
            }
            return (encoded, slot);
        }

        internal static EmbeddedBindings ReadEmbeddedBindings(BinaryReader reader, bool decodeVulkanBindings = false)
        {
            // The extended program stores the rest of each layout and the per-program bindings after bytecode.
            ReadProgramChannels(reader);
            int groupCount = ReadCount(reader, 64);
            var layouts = new List<ConstantBufferLayout>(groupCount);
            for (int i = 0; i < groupCount; i++)
            {
                string name = ReadString(reader);
                int size = ReadCount(reader, 65536);
                int paramCount = ReadCount(reader, 4096);
                var fields = new List<ShaderPreviewParameter>(paramCount);
                List<ShaderPreviewInstancedArray>? instancedArrays = null;
                for (int j = 0; j < paramCount; j++)
                {
                    var parameter = ReadProgramParameter(reader);
                    var normalized = parameter with { ArraySize = ReadArraySize(parameter.ArraySize) };
                    fields.Add(normalized);
                    TryAddPlainInstancedArray(name, normalized, ref instancedArrays);
                }

                int structCount = ReadCount(reader, 4096);
                for (int j = 0; j < structCount; j++)
                {
                    string structName = ReadString(reader);
                    int structIndex = reader.ReadInt32();
                    int structArraySize = ReadCount(reader, 4096);
                    int structSize = ReadCount(reader, 65536);
                    int memberCount = ReadCount(reader, 4096);
                    var members = new ShaderPreviewParameter[memberCount];
                    for (int k = 0; k < memberCount; k++)
                    {
                        var member = ReadProgramParameter(reader);
                        members[k] = member with { ArraySize = ReadArraySize(member.ArraySize) };
                    }
                    UnfoldStructMembers(fields, ref instancedArrays, name, structName, structIndex, structArraySize, structSize, members);
                }

                if (name.Length != 0 || size != 0 || fields.Count != 0)
                {
                    layouts.Add(new ConstantBufferLayout(name, size, true, fields.ToArray(), instancedArrays?.ToArray()));
                }
            }

            return ReadResourceList(reader, layouts, decodeVulkanBindings);
        }

        private static EmbeddedBindings ReadResourceList(
            BinaryReader reader,
            List<ConstantBufferLayout> layouts,
            bool decodeVulkanBindings)
        {
            int resourceCount = ReadCount(reader, 256);
            int maxSlot = decodeVulkanBindings ? 65536 : 128;
            int maxSamplerSlot = decodeVulkanBindings ? 65536 : 16;

            var buffers = new List<EmbeddedResourceBinding>();
            var textures = new List<EmbeddedTextureEntry>();
            var structuredBuffers = new List<EmbeddedResourceBinding>();
            var uavs = new List<EmbeddedUavEntry>();
            var samplers = new List<EmbeddedSamplerEntry>();

            for (int i = 0; i < resourceCount; i++)
            {
                string name = ReadString(reader);
                int kind = reader.ReadInt32();
                int rawSlot = reader.ReadInt32();
                int extra = reader.ReadInt32();
                DecodeSlot(rawSlot, decodeVulkanBindings, out int slot, out int descriptorSet, out byte stageMask);
                switch (kind)
                {
                    case 0:
                    {
                        // The texture dimension is stored above the multisample flag.
                        int rawDim = reader.ReadInt32();
                        bool multiSampled = (rawDim & 1) != 0;
                        int dim = rawDim >> 1;
                        int samplerSlot = extra == -1
                            ? -1
                            : (decodeVulkanBindings ? (int)(unchecked((uint)extra) & 0xFFFFu) : extra);
                        textures.Add(new EmbeddedTextureEntry(
                            ReadTextureBinding(name, slot, samplerSlot, dim, multiSampled, descriptorSet, maxSlot, maxSamplerSlot),
                            stageMask));
                        break;
                    }
                    case 1:
                        buffers.Add(new EmbeddedResourceBinding(name, slot, descriptorSet, stageMask));
                        break;
                    case 2 when slot >= 0 && slot < maxSlot:
                        structuredBuffers.Add(new EmbeddedResourceBinding(name, slot, descriptorSet, stageMask));
                        break;
                    case 3 when slot >= 0 && slot < maxSlot:
                        uavs.Add(new EmbeddedUavEntry(
                            new ShaderPreviewUavBinding(name, slot, extra) { DescriptorSet = descriptorSet },
                            stageMask));
                        break;
                    case 4:
                        samplers.Add(new EmbeddedSamplerEntry(ReadInlineSampler(unchecked((uint)extra), slot, maxSamplerSlot), stageMask));
                        break;
                    default:
                        throw new NotSupportedException($"Unsupported embedded shader resource '{name}' (type {kind}, slot {rawSlot}).");
                }
            }
            if (reader.BaseStream.Position != reader.BaseStream.Length)
            {
                throw new InvalidDataException("The shader program contains extra binding data.");
            }
            return new EmbeddedBindings(layouts, buffers, textures, structuredBuffers, uavs, samplers, []);
        }

        internal static void DecodeSlot(int rawSlot, bool decodeVulkanBindings, out int slot, out int descriptorSet, out byte stageMask)
        {
            if (decodeVulkanBindings && rawSlot != -1)
            {
                uint u = unchecked((uint)rawSlot);
                slot = (int)(u & 0xFFFFu);
                descriptorSet = (int)((u >> 16) & 0xFFu);
                stageMask = (byte)((u >> 24) & 0xFFu);
            }
            else
            {
                slot = rawSlot;
                descriptorSet = 0;
                stageMask = 0;
            }
        }

        private static ShaderPreviewTextureBinding ReadTextureBinding(
            string name,
            int slot,
            int sampler,
            int dimension,
            bool multiSampled = false,
            int descriptorSet = 0,
            int maxSlot = 128,
            int maxSamplerSlot = 16)
        {
            var textureDimension = (ShaderPreviewTextureDimension)dimension;
            if (slot < 0 || slot >= maxSlot || sampler < -1 || sampler >= maxSamplerSlot || !Enum.IsDefined(textureDimension))
            {
                throw new NotSupportedException($"Unsupported shader texture '{name}' (dimension {dimension}, slot {slot}, sampler {sampler}).");
            }
            return new ShaderPreviewTextureBinding(name, slot, sampler, textureDimension)
            {
                IsMultiSampled = multiSampled,
                DescriptorSet = descriptorSet
            };
        }

        // The serialized layout uses a zero array count for single parameters.
        internal static int ReadArraySize(int size) => size <= 0 ? 1 : size;
    }
}
