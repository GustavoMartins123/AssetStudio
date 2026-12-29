using System;
using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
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

        private static int s_memoryInfoInitialized;
        private static long s_lastMemoryInfoTimestamp;
        private static long s_cachedTotalAvailableBytes;
        private static int s_cachedHighMemoryLoad;

        private static (long TotalAvailableBytes, bool HighMemoryLoad) GetCachedMemoryInfo()
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            long last = Volatile.Read(ref s_lastMemoryInfoTimestamp);
            if (Volatile.Read(ref s_memoryInfoInitialized) == 0 || unchecked(now - last) >= System.Diagnostics.Stopwatch.Frequency)
            {
                var info = GC.GetGCMemoryInfo();
                long total = info.TotalAvailableMemoryBytes;
                int highLoad = (info.HighMemoryLoadThresholdBytes > 0 && info.MemoryLoadBytes >= info.HighMemoryLoadThresholdBytes) ? 1 : 0;
                Volatile.Write(ref s_cachedTotalAvailableBytes, total);
                Volatile.Write(ref s_cachedHighMemoryLoad, highLoad);
                Volatile.Write(ref s_lastMemoryInfoTimestamp, now);
                Volatile.Write(ref s_memoryInfoInitialized, 1);
                return (total, highLoad != 0);
            }
            return (Volatile.Read(ref s_cachedTotalAvailableBytes), Volatile.Read(ref s_cachedHighMemoryLoad) != 0);
        }

        private static long ComputeAdaptiveBudgetBytes(long divisor)
        {
            var (total, highLoad) = GetCachedMemoryInfo();
            if (total <= 0)
            {
                return Math.Max(1L, Environment.WorkingSet / divisor);
            }
            long budget = Math.Max(1L, total / divisor);
            if (highLoad)
            {
                budget = Math.Max(1L, budget / 4);
            }
            return budget;
        }

        internal static long SharedSegmentCacheMaxBytes => ComputeAdaptiveBudgetBytes(divisor: 64);
        internal static long MaxCachedStageBytesPerReader => ComputeAdaptiveBudgetBytes(divisor: 128);
        internal static long MaxCachedSelectionBytesPerReader => ComputeAdaptiveBudgetBytes(divisor: 512);

        private static readonly object s_segmentCacheLock = new();
        private static readonly Dictionary<SegmentCacheKey, LinkedListNode<SegmentCacheEntry>> s_sharedSegments = new();
        private static readonly LinkedList<SegmentCacheEntry> s_sharedSegmentLru = new();
        private static long s_sharedSegmentBytes;

        private readonly bool _isVulkan;
        private readonly string _name;
        private readonly string _fallbackName;
        private readonly string[] _keywordNames;
        private readonly byte[] _keywordFlags;
        private readonly ShaderCompilerPlatform _platform;
        private readonly ShaderCompilerPlatform[] _availablePlatforms;
        private readonly int[] _version;
        private readonly Dictionary<string, NumericsVector4> _values = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _textureDefaults = new(StringComparer.Ordinal);
        private readonly HashSet<string> _propertyKeywords = new(StringComparer.Ordinal);
        private readonly List<string> _defaultKeywords = [];
        private readonly List<LinearMaterialProperty>? _linearProperties;
        internal ReadOnlySpan<LinearMaterialProperty> LinearProperties =>
            System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_linearProperties);
        private readonly byte[]? _compressedBlob;
        private readonly uint[] _segmentOffsets;
        private readonly uint[] _segmentCompressedLengths;
        private readonly uint[] _segmentDecompressedLengths;
        private readonly SegmentCacheKey?[] _segmentCacheKeys;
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

        internal readonly record struct SegmentCacheKey(
            ulong Hash0,
            ulong Hash1,
            ulong Hash2,
            ulong Hash3,
            uint CompressedLength,
            uint DecompressedLength,
            int SegmentIndex);
        private readonly record struct SegmentCacheEntry(SegmentCacheKey Key, byte[] Bytes);
        private sealed record ProgramTable(byte[] EntryTableBytes, int EntryCount, int EntrySize, int TableEnd, int SegmentCount);

        private readonly record struct StageCacheKey(
            int PassIndex,
            ShaderPreviewProgramKind Kind,
            uint BlobIndex,
            uint ParameterIndexValue,
            bool HasParameterIndex,
            ShaderGpuProgramType ProgramType,
            int LegacyVariantIndex,
            bool IsCombined = false);

        private readonly record struct StageCacheEntry(StageCacheKey Key, ShaderPreviewStage Stage, long EstimatedBytes);

        private readonly record struct SelectionCacheKey(int PassIndex, string EnabledDeclaredKeywordsKey);

        private abstract record CachedSelection(string[] Keywords);

        private sealed record SelectedPassVariants(
            Variant Vertex,
            Variant Pixel,
            Variant? Hull,
            Variant? Domain,
            Variant? Geometry,
            string[] Keywords) : CachedSelection(Keywords);

        private sealed record SelectedVulkanPass(
            VulkanProgramHeader Program,
            string[] Keywords,
            bool HasDecals4Rt) : CachedSelection(Keywords);

        private readonly record struct SelectionCacheEntry(SelectionCacheKey Key, CachedSelection Selection, long EstimatedBytes);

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
            _isVulkan = vulkan;
            _name = form.m_Name ?? string.Empty;
            _fallbackName = form.m_FallbackName ?? string.Empty;
            _keywordNames = form.m_KeywordNames ?? [];
            _keywordFlags = form.m_KeywordFlags ?? [];
            _availablePlatforms = shader.platforms?.ToArray() ?? [];
            var platform = vulkan ? ShaderCompilerPlatform.Vulkan : ShaderCompilerPlatform.D3D11;
            _platform = platform;
            int api = shader.platforms == null ? -1 : Array.IndexOf(shader.platforms, platform);
            if (api < 0)
            {
                string available = _availablePlatforms.Length == 0
                    ? "none"
                    : string.Join(", ", _availablePlatforms);
                var ex = new NotSupportedException($"'{Name}' has no compiled {(vulkan ? "Vulkan" : "Direct3D 11")} programs (available platforms: [{available}]).");
                ex.Data["AvailablePlatforms"] = available;
                if (_fallbackName.Length > 0)
                {
                    ex.Data["FallbackName"] = _fallbackName;
                }
                throw ex;
            }
            if (form.m_SubShaders.Length == 0 && _fallbackName.Length > 0)
            {
                string available = _availablePlatforms.Length == 0
                    ? "none"
                    : string.Join(", ", _availablePlatforms);
                var ex = new NotSupportedException($"'{Name}' defines no passes and declares Fallback '{_fallbackName}' (available platforms: [{available}]).");
                ex.Data["FallbackName"] = _fallbackName;
                ex.Data["AvailablePlatforms"] = available;
                throw ex;
            }

            _version = shader.version != null ? ShaderConverter.ResolveEffectiveShaderVersion(shader).ToArray() : [];
            ExtractPlatformProgramBlob(
                shader,
                api,
                out _hasProgramBlobData,
                out _compressedBlob,
                out _segmentOffsets,
                out _segmentCompressedLengths,
                out _segmentDecompressedLengths);
            _segmentCacheKeys = _segmentOffsets.Length == 0 ? [] : new SegmentCacheKey?[_segmentOffsets.Length];
            bool hasUsableVulkanBlob = vulkan
                && _hasProgramBlobData
                && _compressedBlob != null
                && _segmentOffsets.Length > 0
                && _segmentCompressedLengths.Length == _segmentOffsets.Length
                && _segmentDecompressedLengths.Length == _segmentOffsets.Length;

            bool legacyHdr = (shader.version ?? shader.assetsFile?.version) is [> 0 and < 2018, ..];
            foreach (var property in form.m_PropInfo.m_Props)
            {
                if (LinearMaterialProperty.Classify(property, legacyHdr) is { } transfer)
                    (_linearProperties ??= []).Add(transfer);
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
                    if (vulkan && source.m_Type == PassType.Normal)
                    {
                        passes[p] = ReadVulkanPass(source, subShader.m_Tags, form, hasUsableVulkanBlob, ref nextPassIndex);
                    }
                    else
                    {
                        passes[p] = ReadPass(source, subShader.m_Tags, keywordNames, ref nextPassIndex);
                    }
                }
                subShaders[s] = new ShaderPreviewSubShader(ReadTags(subShader.m_Tags), "", passes)
                {
                    Lod = subShader.m_LOD
                };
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
        public override string FallbackName => _fallbackName;
        public override IReadOnlyList<string> KeywordNames => _keywordNames;
        public override IReadOnlyList<byte> KeywordFlags => _keywordFlags;
        public override ShaderCompilerPlatform Platform => _platform;
        public override IReadOnlyList<ShaderCompilerPlatform> AvailablePlatforms => _availablePlatforms;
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

        private static void ExtractPlatformProgramBlob(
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
                ulong totalPlatformBytes = 0;
                for (int i = 0; i < srcOffsets.Length; i++)
                {
                    uint len = srcLengths[i];
                    if (len == 0 || (ulong)srcOffsets[i] + len > (ulong)srcBlob.Length)
                    {
                        allValid = false;
                        break;
                    }
                    totalPlatformBytes += len;
                    if (totalPlatformBytes > (ulong)int.MaxValue)
                    {
                        allValid = false;
                        break;
                    }
                }

                if (allValid && totalPlatformBytes > 0 && totalPlatformBytes < (ulong)srcBlob.Length)
                {
                    // Copy only the selected platform's segments so unused platform blobs are released.
                    var sliced = new byte[(int)totalPlatformBytes];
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
            if (_linearProperties != null)
                bytes += 32L + (long)_linearProperties.Capacity * System.Runtime.CompilerServices.Unsafe.SizeOf<LinearMaterialProperty>();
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
                    {
                        bytes += 256L + (long)vk.Names.Count * 48L + (long)vk.DeclaredKeywordsSet.Count * 24L
                            + (long)vk.Programs.Length * 96L;
                        for (int v = 0; v < vk.Programs.Length; v++)
                        {
                            bytes += (long)vk.Programs[v].Keywords.Length * 16L;
                        }
                    }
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
            int LegacyVariantIndex, long ShaderRequirements = 0, string[]? LocalKeywords = null, string[]? GlobalKeywords = null);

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

        private static ShaderPreviewPassDefinition ReadPass(SerializedPass source, SerializedTagMap subShaderTags, string[] keywordNames, ref int nextPassIndex)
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

            var tags = MergeTags(subShaderTags, source.m_Tags, source.m_State.m_Tags, out bool hasLightModeTag, out string lightMode);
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
            return new Pass(passIndex, source.m_State.m_Name, lightMode, source.m_State, names,
                vertex, pixel, geometry, hull, domain, frozenDeclared)
            {
                HasLightModeTag = hasLightModeTag,
                Lod = source.m_State.m_LOD,
                HasInstancingVariant = source.m_HasInstancingVariant,
                HasProceduralInstancingVariant = source.m_HasProceduralInstancingVariant,
                LocalKeywordMask = source.m_LocalKeywordMask ?? [],
                GlobalKeywordMask = source.m_GlobalKeywordMask ?? [],
                SerializedKeywordStateMask = source.m_SerializedKeywordStateMask ?? [],
                SerializedDynamicBranchKeywordMask = source.m_SerializedDynamicBranchKeywordMask ?? [],
                Tags = tags
            };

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
                        string[] localKws = sub.m_LocalKeywordIndices is { Length: > 0 }
                            ? sub.m_LocalKeywordIndices.Select(ResolveKeyword).ToArray()
                            : [];
                        string[] globalKws = sub.m_GlobalKeywordIndices is { Length: > 0 }
                            ? sub.m_GlobalKeywordIndices.Select(ResolveKeyword).ToArray()
                            : [];
                        legacyList.Add(new Variant(sub.m_BlobIndex, sub.m_GpuProgramType, sub.m_ShaderHardwareTier,
                            sub.m_KeywordIndices.Select(ResolveKeyword).ToArray(),
                            program.m_CommonParameters, sub, null, legacyIdx++,
                            sub.m_ShaderRequirements, localKws, globalKws));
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
                            program.m_CommonParameters, null, paramIndex, LegacyVariantIndex: -1,
                            sub.m_ShaderRequirements));
                    }
                }
                return variants.ToArray();
            }
        }

        private static Dictionary<string, string> ReadTags(SerializedTagMap tags) =>
            tags.tags.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);

        private static Dictionary<string, string> MergeTags(
            SerializedTagMap subShaderTags,
            SerializedTagMap passTags,
            SerializedTagMap stateTags,
            out bool hasLightModeTag,
            out string lightMode)
        {
            var merged = new Dictionary<string, string>(
                subShaderTags.tags.Length + passTags.tags.Length + stateTags.tags.Length,
                StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < subShaderTags.tags.Length; i++)
            {
                var pair = subShaderTags.tags[i];
                merged[pair.Key] = pair.Value;
            }
            hasLightModeTag = false;
            lightMode = "Always";
            for (int i = 0; i < passTags.tags.Length; i++)
            {
                var pair = passTags.tags[i];
                merged[pair.Key] = pair.Value;
                if (string.Equals(pair.Key, "LightMode", StringComparison.OrdinalIgnoreCase))
                {
                    hasLightModeTag = true;
                    lightMode = pair.Value;
                }
            }
            for (int i = 0; i < stateTags.tags.Length; i++)
            {
                var pair = stateTags.tags[i];
                merged[pair.Key] = pair.Value;
                if (string.Equals(pair.Key, "LightMode", StringComparison.OrdinalIgnoreCase))
                {
                    hasLightModeTag = true;
                    lightMode = pair.Value;
                }
            }
            return merged;
        }

        private static int ResolveRenderTargetCount(string lightMode, string[] keywords)
        {
            if (lightMode.Equals("DBufferMesh", StringComparison.OrdinalIgnoreCase)
                || lightMode.Equals("DBufferProjector", StringComparison.OrdinalIgnoreCase))
            {
                return ArrayContainsOrdinal(keywords, "DECALS_4RT") ? 4 : 3;
            }
            if (lightMode.Equals("UniversalGBuffer", StringComparison.OrdinalIgnoreCase)
                || lightMode.Equals("GBuffer", StringComparison.OrdinalIgnoreCase)
                || lightMode.Equals("Deferred", StringComparison.OrdinalIgnoreCase))
            {
                return 4;
            }
            return 1;
        }

        private static string ReadNameIndex(IReadOnlyDictionary<int, string> names, int index) => names.TryGetValue(index, out var name)
            ? name : throw new InvalidDataException($"The shader pass has no name for index {index}.");

        private const byte VulkanOptionalStageKnown = 0x80;
        private const byte VulkanOptionalGeometry = 0x01;
        private const byte VulkanOptionalHull = 0x02;
        private const byte VulkanOptionalDomain = 0x04;

        private sealed class VulkanProgramHeader(
            MultiIrShaderExtractor.StageCandidate vertex,
            MultiIrShaderExtractor.StageCandidate? fragment,
            MultiIrShaderExtractor.StageCandidate? geometry,
            MultiIrShaderExtractor.StageCandidate? hull,
            MultiIrShaderExtractor.StageCandidate? domain,
            string[] keywords,
            string canonicalKeywordsKey,
            int hardwareTier,
            bool isCombined,
            long shaderRequirements = 0,
            string[]? localKeywords = null,
            string[]? globalKeywords = null)
        {
            private int _optionalStageMask;

            public MultiIrShaderExtractor.StageCandidate Vertex { get; } = vertex;
            public MultiIrShaderExtractor.StageCandidate? Fragment { get; } = fragment;
            public MultiIrShaderExtractor.StageCandidate? Geometry { get; } = geometry;
            public MultiIrShaderExtractor.StageCandidate? Hull { get; } = hull;
            public MultiIrShaderExtractor.StageCandidate? Domain { get; } = domain;
            public string[] Keywords { get; } = keywords;
            public string CanonicalKeywordsKey { get; } = canonicalKeywordsKey;
            public int HardwareTier { get; } = hardwareTier;
            public bool IsCombined { get; } = isCombined;
            public long ShaderRequirements { get; } = shaderRequirements;
            public string[] LocalKeywords { get; } = localKeywords ?? [];
            public string[] GlobalKeywords { get; } = globalKeywords ?? [];

            public int OptionalStageMask => Volatile.Read(ref _optionalStageMask);
            public void SetOptionalStageMask(int mask) => Volatile.Write(ref _optionalStageMask, mask);
        }

        private sealed record VulkanPass(
            int PassIndex,
            string PassName,
            string Mode,
            SerializedShaderState State,
            IReadOnlyDictionary<int, string> Names,
            VulkanProgramHeader[] Programs,
            FrozenSet<string> DeclaredKeywordsSet)
            : ShaderPreviewPassDefinition(PassType.Normal, PassName, Mode, "", [], [])
        {
            public override bool HasGraphicsProgram => Programs.Length != 0;
        }

        private static VulkanPass ReadVulkanPass(
            SerializedPass source,
            SerializedTagMap subShaderTags,
            SerializedShader form,
            bool hasUsableBlob,
            ref int nextPassIndex)
        {
            var tags = MergeTags(subShaderTags, source.m_Tags, source.m_State.m_Tags, out bool hasLightModeTag, out string lightMode);
            var names = source.m_NameIndices.Length == 0
                ? (IReadOnlyDictionary<int, string>)FrozenDictionary<int, string>.Empty
                : source.m_NameIndices.ToDictionary(pair => pair.Value, pair => pair.Key);
            int passIndex = nextPassIndex++;

            if (!hasUsableBlob)
            {
                return new VulkanPass(
                    passIndex,
                    source.m_State.m_Name,
                    lightMode,
                    source.m_State,
                    names,
                    [],
                    FrozenSet<string>.Empty)
                {
                    HasLightModeTag = hasLightModeTag,
                    Lod = source.m_State.m_LOD,
                    HasInstancingVariant = source.m_HasInstancingVariant,
                    HasProceduralInstancingVariant = source.m_HasProceduralInstancingVariant,
                    LocalKeywordMask = source.m_LocalKeywordMask ?? [],
                    GlobalKeywordMask = source.m_GlobalKeywordMask ?? [],
                    SerializedKeywordStateMask = source.m_SerializedKeywordStateMask ?? [],
                    SerializedDynamicBranchKeywordMask = source.m_SerializedDynamicBranchKeywordMask ?? [],
                    Tags = tags
                };
            }

            var vsCandidates = MultiIrShaderExtractor.CollectCandidates(source.progVertex, form, names, ShaderCompilerPlatform.Vulkan);
            var fsCandidates = MultiIrShaderExtractor.CollectCandidates(source.progFragment, form, names, ShaderCompilerPlatform.Vulkan);
            var declared = new HashSet<string>(StringComparer.Ordinal);
            VulkanProgramHeader[] programs;

            if (vsCandidates.Count > 0 && fsCandidates.Count == 0)
            {
                programs = new VulkanProgramHeader[vsCandidates.Count];
                for (int i = 0; i < vsCandidates.Count; i++)
                {
                    var vs = vsCandidates[i];
                    string key = BuildCanonicalKeywordsKey(vs.Keywords, out var sortedKeywords);
                    AddKeywordsToSet(declared, sortedKeywords);
                    programs[i] = new VulkanProgramHeader(
                        vs,
                        fragment: null,
                        geometry: null,
                        hull: null,
                        domain: null,
                        sortedKeywords,
                        key,
                        vs.HardwareTier,
                        isCombined: true,
                        vs.ShaderRequirements,
                        vs.LocalKeywords,
                        vs.GlobalKeywords);
                }
            }
            else if (vsCandidates.Count > 0)
            {
                var gsCandidates = MultiIrShaderExtractor.CollectCandidates(source.progGeometry, form, names, ShaderCompilerPlatform.Vulkan);
                var hsCandidates = MultiIrShaderExtractor.CollectCandidates(source.progHull, form, names, ShaderCompilerPlatform.Vulkan);
                var dsCandidates = MultiIrShaderExtractor.CollectCandidates(source.progDomain, form, names, ShaderCompilerPlatform.Vulkan);
                var fsIndex = MultiIrShaderExtractor.StageCandidateIndex.Build(fsCandidates);
                var gsIndex = MultiIrShaderExtractor.StageCandidateIndex.Build(gsCandidates);
                var hsIndex = MultiIrShaderExtractor.StageCandidateIndex.Build(hsCandidates);
                var dsIndex = MultiIrShaderExtractor.StageCandidateIndex.Build(dsCandidates);

                var list = new List<VulkanProgramHeader>(vsCandidates.Count);
                var combinedList = new List<string>(8);
                var localList = new List<string>(4);
                var globalList = new List<string>(4);
                for (int i = 0; i < vsCandidates.Count; i++)
                {
                    var vs = vsCandidates[i];
                    var matchedFs = fsIndex?.Match(vs.Keywords, vs.HardwareTier);
                    if (matchedFs == null)
                    {
                        continue;
                    }
                    var matchedGs = gsIndex?.Match(vs.Keywords, vs.HardwareTier);
                    var matchedHs = hsIndex?.Match(vs.Keywords, vs.HardwareTier);
                    var matchedDs = dsIndex?.Match(vs.Keywords, vs.HardwareTier);

                    combinedList.Clear();
                    combinedList.AddRange(vs.Keywords);
                    combinedList.AddRange(matchedFs.Keywords);
                    if (matchedGs != null) combinedList.AddRange(matchedGs.Keywords);
                    if (matchedHs != null) combinedList.AddRange(matchedHs.Keywords);
                    if (matchedDs != null) combinedList.AddRange(matchedDs.Keywords);

                    localList.Clear();
                    globalList.Clear();
                    long combinedReq = vs.ShaderRequirements | matchedFs.ShaderRequirements;
                    if (vs.LocalKeywords != null) localList.AddRange(vs.LocalKeywords);
                    if (matchedFs.LocalKeywords != null) localList.AddRange(matchedFs.LocalKeywords);
                    if (vs.GlobalKeywords != null) globalList.AddRange(vs.GlobalKeywords);
                    if (matchedFs.GlobalKeywords != null) globalList.AddRange(matchedFs.GlobalKeywords);
                    if (matchedGs != null)
                    {
                        combinedReq |= matchedGs.ShaderRequirements;
                        if (matchedGs.LocalKeywords != null) localList.AddRange(matchedGs.LocalKeywords);
                        if (matchedGs.GlobalKeywords != null) globalList.AddRange(matchedGs.GlobalKeywords);
                    }
                    if (matchedHs != null)
                    {
                        combinedReq |= matchedHs.ShaderRequirements;
                        if (matchedHs.LocalKeywords != null) localList.AddRange(matchedHs.LocalKeywords);
                        if (matchedHs.GlobalKeywords != null) globalList.AddRange(matchedHs.GlobalKeywords);
                    }
                    if (matchedDs != null)
                    {
                        combinedReq |= matchedDs.ShaderRequirements;
                        if (matchedDs.LocalKeywords != null) localList.AddRange(matchedDs.LocalKeywords);
                        if (matchedDs.GlobalKeywords != null) globalList.AddRange(matchedDs.GlobalKeywords);
                    }

                    BuildCanonicalKeywordsKey(localList, out var localSorted);
                    BuildCanonicalKeywordsKey(globalList, out var globalSorted);
                    string key = BuildCanonicalKeywordsKey(combinedList, out var sortedKeywords);
                    AddKeywordsToSet(declared, sortedKeywords);
                    list.Add(new VulkanProgramHeader(
                        vs,
                        matchedFs,
                        matchedGs,
                        matchedHs,
                        matchedDs,
                        sortedKeywords,
                        key,
                        vs.HardwareTier,
                        isCombined: false,
                        combinedReq,
                        localSorted,
                        globalSorted));
                }
                programs = list.Count == 0 ? [] : list.ToArray();
            }
            else
            {
                programs = [];
            }

            var frozenDeclared = declared.Count == 0
                ? FrozenSet<string>.Empty
                : declared.ToFrozenSet(StringComparer.Ordinal);
            return new VulkanPass(
                passIndex,
                source.m_State.m_Name,
                lightMode,
                source.m_State,
                names,
                programs,
                frozenDeclared)
            {
                HasLightModeTag = hasLightModeTag,
                Lod = source.m_State.m_LOD,
                HasInstancingVariant = source.m_HasInstancingVariant,
                HasProceduralInstancingVariant = source.m_HasProceduralInstancingVariant,
                LocalKeywordMask = source.m_LocalKeywordMask ?? [],
                GlobalKeywordMask = source.m_GlobalKeywordMask ?? [],
                SerializedKeywordStateMask = source.m_SerializedKeywordStateMask ?? [],
                SerializedDynamicBranchKeywordMask = source.m_SerializedDynamicBranchKeywordMask ?? [],
                Tags = tags
            };

            static void AddKeywordsToSet(HashSet<string> target, string[] kws)
            {
                for (int k = 0; k < kws.Length; k++)
                {
                    target.Add(kws[k]);
                }
            }
        }

        private static int PackVulkanSlot(int set, int index)
        {
            if ((uint)set > 32 || (uint)index > ushort.MaxValue)
            {
                throw new InvalidDataException($"Invalid descriptor set {set}, binding {index}.");
            }
            return (set << 16) | index;
        }

        private static ShaderPreviewStage NativeStage(ExtractedShaderStageIr stage)
        {
            if (stage.Format != ShaderIrFormat.SpirV || string.IsNullOrWhiteSpace(stage.EntryPoint))
            {
                throw new InvalidDataException("Vulkan requires a SPIR-V module with an entry point.");
            }

            int validBufferCount = 0;
            for (int i = 0; i < stage.Buffers.Length; i++)
            {
                if (stage.Buffers[i].Slot >= 0)
                {
                    validBufferCount++;
                }
            }
            ShaderPreviewBuffer[] buffers;
            if (validBufferCount == 0)
            {
                buffers = [];
            }
            else
            {
                buffers = new ShaderPreviewBuffer[validBufferCount];
                int dst = 0;
                for (int i = 0; i < stage.Buffers.Length; i++)
                {
                    var b = stage.Buffers[i];
                    if (b.Slot >= 0)
                    {
                        buffers[dst++] = b with { Slot = PackVulkanSlot(b.DescriptorSet, b.Slot) };
                    }
                }
            }

            ShaderPreviewTextureBinding[] textures;
            if (stage.Textures.Length == 0)
            {
                textures = [];
            }
            else
            {
                textures = new ShaderPreviewTextureBinding[stage.Textures.Length];
                for (int i = 0; i < stage.Textures.Length; i++)
                {
                    var t = stage.Textures[i];
                    textures[i] = t with
                    {
                        Slot = PackVulkanSlot(t.DescriptorSet, t.Slot),
                        SamplerSlot = t.SamplerSlot < 0 ? -1 : PackVulkanSlot(t.DescriptorSet, t.SamplerSlot)
                    };
                }
            }

            ShaderPreviewStructuredBufferBinding[] structuredBuffers;
            if (stage.StructuredBuffers.Length == 0)
            {
                structuredBuffers = [];
            }
            else
            {
                structuredBuffers = new ShaderPreviewStructuredBufferBinding[stage.StructuredBuffers.Length];
                for (int i = 0; i < stage.StructuredBuffers.Length; i++)
                {
                    var b = stage.StructuredBuffers[i];
                    structuredBuffers[i] = b with { Slot = PackVulkanSlot(b.DescriptorSet, b.Slot) };
                }
            }

            return new ShaderPreviewStage(stage.Payload, buffers, textures)
            {
                VertexChannels = stage.VertexChannels,
                EntryPoint = stage.EntryPoint,
                StructuredBuffers = structuredBuffers,
                InlineSamplers = stage.InlineSamplers,
                Uavs = stage.Uavs,
                SpecializationConstants = stage.SpecializationConstants,
                ShaderRequirements = stage.ShaderRequirements,
                ShaderModel = ShaderRequirementsDecoder.GetShaderModelRank(stage.GpuProgramType),
                GpuProgramType = stage.GpuProgramType,
                LocalKeywords = stage.LocalKeywords,
                GlobalKeywords = stage.GlobalKeywords
            };
        }

        private static StageCacheKey MakeVulkanStageKey(
            int passIndex,
            ShaderPreviewProgramKind kind,
            MultiIrShaderExtractor.StageCandidate candidate,
            bool isCombined) =>
            new(
                passIndex,
                kind,
                candidate.BlobIndex,
                candidate.ParameterBlobIndex ?? 0u,
                candidate.ParameterBlobIndex.HasValue,
                candidate.GpuProgramType,
                candidate.LegacyVariantIndex,
                isCombined);

        private List<ExtractedShaderStageIr> DecodeVulkanStages(
            VulkanPass vk,
            MultiIrShaderExtractor.StageCandidate candidate,
            ShaderStageKind expectedStage) =>
            ReadEntry(candidate.BlobIndex, blobReader =>
                MultiIrShaderExtractor.ExtractStagesFromReader(
                    blobReader,
                    paramIdx => ReadEntry(paramIdx, static paramReader => ReadPlayerBindings(paramReader, decodeVulkanBindings: true)),
                    candidate,
                    vk.Names,
                    ShaderCompilerPlatform.Vulkan,
                    expectedStage,
                    decodeVulkanBindings: true,
                    strict: true));

        private ShaderPreviewStage StoreStage(StageCacheKey key, ShaderPreviewStage stage)
        {
            long estimatedBytes = EstimateStageMemoryBytes(stage);
            long maxStageBytes = MaxCachedStageBytesPerReader;
            if (estimatedBytes <= maxStageBytes)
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

                    while (_stageCacheBytes > maxStageBytes && _stageCacheLru.Last is { } oldest)
                    {
                        _stageCacheLru.RemoveLast();
                        _stageCache.Remove(oldest.Value.Key);
                        _stageCacheBytes -= oldest.Value.EstimatedBytes;
                    }
                }
            }
            return stage;
        }

        private ShaderPreviewStage? TryGetCachedStage(StageCacheKey key)
        {
            lock (_memoLock)
            {
                if (_stageCache.TryGetValue(key, out var cachedNode))
                {
                    Promote(_stageCacheLru, cachedNode);
                    _stageCacheHits++;
                    return cachedNode.Value.Stage;
                }
                _stageCacheMisses++;
                return null;
            }
        }

        private ShaderPreviewStage ReadVulkanSingleStage(
            VulkanPass vk,
            ShaderPreviewProgramKind kind,
            ShaderStageKind stageKind,
            MultiIrShaderExtractor.StageCandidate candidate)
        {
            var key = MakeVulkanStageKey(vk.PassIndex, kind, candidate, isCombined: false);
            if (TryGetCachedStage(key) is { } cached)
            {
                return cached;
            }

            var extracted = DecodeVulkanStages(vk, candidate, stageKind);
            ExtractedShaderStageIr? match = null;
            for (int i = 0; i < extracted.Count; i++)
            {
                if (extracted[i].Stage == stageKind)
                {
                    match = extracted[i];
                    break;
                }
            }
            if (match == null)
            {
                throw new InvalidDataException($"Vulkan pass '{vk.DisplayName}' blob {candidate.BlobIndex} does not contain stage {stageKind}.");
            }

            return StoreStage(key, NativeStage(match));
        }

        private LegacyShaderPreviewPass PrepareVulkanPass(
            VulkanPass vk,
            IReadOnlySet<string> enabledKeywords,
            IReadOnlyDictionary<string, NumericsVector4> values)
        {
            string keywordsKey = BuildSelectionKeywordsKey(vk.DeclaredKeywordsSet, enabledKeywords);
            var selectionKey = new SelectionCacheKey(vk.PassIndex, keywordsKey);
            SelectedVulkanPass? selected = null;

            lock (_memoLock)
            {
                if (_selectionCache.TryGetValue(selectionKey, out var cachedNode))
                {
                    Promote(_selectionCacheLru, cachedNode);
                    _selectionCacheHits++;
                    selected = (SelectedVulkanPass)cachedNode.Value.Selection;
                }
                else
                {
                    _selectionCacheMisses++;
                }
            }

            if (selected == null)
            {
                VulkanProgramHeader? program = null;
                for (int i = 0; i < vk.Programs.Length; i++)
                {
                    var candidate = vk.Programs[i];
                    if (!string.Equals(candidate.CanonicalKeywordsKey, keywordsKey, StringComparison.Ordinal))
                    {
                        continue;
                    }
                    if (program == null || candidate.HardwareTier > program.HardwareTier)
                    {
                        program = candidate;
                    }
                }
                if (program == null)
                {
                    string requestedText = keywordsKey.Length == 0 ? string.Empty : keywordsKey.Replace("\0", ", ");
                    throw new NotSupportedException($"No matching Vulkan variant for '{vk.DisplayName}' ({requestedText}).");
                }

                selected = new SelectedVulkanPass(
                    program,
                    program.Keywords,
                    ArrayContainsOrdinal(program.Keywords, "DECALS_4RT"));
                StoreSelection(selectionKey, selected);
            }

            int targets = ResolveRenderTargetCount(vk.LightMode, selected.Keywords);
            var state = SerializedShaderPreviewState.ReadPassState(vk.State, values, targets);
            var header = selected.Program;

            if (!header.IsCombined)
            {
                var vs = ReadVulkanSingleStage(vk, ShaderPreviewProgramKind.Vertex, ShaderStageKind.Vertex, header.Vertex);
                var fs = ReadVulkanSingleStage(vk, ShaderPreviewProgramKind.Pixel, ShaderStageKind.Fragment, header.Fragment!);
                var gs = header.Geometry == null ? null : ReadVulkanSingleStage(vk, ShaderPreviewProgramKind.Geometry, ShaderStageKind.Geometry, header.Geometry);
                var hs = header.Hull == null ? null : ReadVulkanSingleStage(vk, ShaderPreviewProgramKind.Hull, ShaderStageKind.Hull, header.Hull);
                var ds = header.Domain == null ? null : ReadVulkanSingleStage(vk, ShaderPreviewProgramKind.Domain, ShaderStageKind.Domain, header.Domain);
                return new LegacyShaderPreviewPass(Name, vk.Name, vk.LightMode, selected.Keywords, state, vs, fs)
                {
                    Geometry = gs,
                    Hull = hs,
                    Domain = ds,
                    ShaderRequirements = header.ShaderRequirements,
                    LocalKeywords = header.LocalKeywords,
                    GlobalKeywords = header.GlobalKeywords,
                    Platform = _platform.ToString()
                };
            }

            var vsKey = MakeVulkanStageKey(vk.PassIndex, ShaderPreviewProgramKind.Vertex, header.Vertex, isCombined: true);
            var fsKey = MakeVulkanStageKey(vk.PassIndex, ShaderPreviewProgramKind.Pixel, header.Vertex, isCombined: true);
            var gsKey = MakeVulkanStageKey(vk.PassIndex, ShaderPreviewProgramKind.Geometry, header.Vertex, isCombined: true);
            var hsKey = MakeVulkanStageKey(vk.PassIndex, ShaderPreviewProgramKind.Hull, header.Vertex, isCombined: true);
            var dsKey = MakeVulkanStageKey(vk.PassIndex, ShaderPreviewProgramKind.Domain, header.Vertex, isCombined: true);

            int optMask = header.OptionalStageMask;
            if ((optMask & VulkanOptionalStageKnown) != 0)
            {
                bool needGs = (optMask & VulkanOptionalGeometry) != 0;
                bool needHs = (optMask & VulkanOptionalHull) != 0;
                bool needDs = (optMask & VulkanOptionalDomain) != 0;

                ShaderPreviewStage? cachedVs = null;
                ShaderPreviewStage? cachedFs = null;
                ShaderPreviewStage? cachedGs = null;
                ShaderPreviewStage? cachedHs = null;
                ShaderPreviewStage? cachedDs = null;
                bool allHit;

                lock (_memoLock)
                {
                    allHit = TryGetStageLocked(vsKey, out cachedVs)
                        && TryGetStageLocked(fsKey, out cachedFs)
                        && (!needGs || TryGetStageLocked(gsKey, out cachedGs))
                        && (!needHs || TryGetStageLocked(hsKey, out cachedHs))
                        && (!needDs || TryGetStageLocked(dsKey, out cachedDs));
                    if (allHit)
                    {
                        int hitCount = 2 + (needGs ? 1 : 0) + (needHs ? 1 : 0) + (needDs ? 1 : 0);
                        _stageCacheHits += hitCount;
                    }
                    else
                    {
                        _stageCacheMisses++;
                    }
                }

                if (allHit)
                {
                    return new LegacyShaderPreviewPass(Name, vk.Name, vk.LightMode, selected.Keywords, state, cachedVs!, cachedFs!)
                    {
                        Geometry = cachedGs,
                        Hull = cachedHs,
                        Domain = cachedDs,
                        ShaderRequirements = header.ShaderRequirements,
                        LocalKeywords = header.LocalKeywords,
                        GlobalKeywords = header.GlobalKeywords,
                        Platform = _platform.ToString()
                    };
                }
            }
            else
            {
                lock (_memoLock)
                {
                    _stageCacheMisses++;
                }
            }

            var extractedStages = DecodeVulkanStages(vk, header.Vertex, ShaderStageKind.Vertex);
            ShaderPreviewStage? decodedVs = null;
            ShaderPreviewStage? decodedFs = null;
            ShaderPreviewStage? decodedGs = null;
            ShaderPreviewStage? decodedHs = null;
            ShaderPreviewStage? decodedDs = null;
            int computedMask = VulkanOptionalStageKnown;

            for (int i = 0; i < extractedStages.Count; i++)
            {
                var item = extractedStages[i];
                switch (item.Stage)
                {
                    case ShaderStageKind.Vertex:
                        decodedVs ??= StoreStage(vsKey, NativeStage(item));
                        break;
                    case ShaderStageKind.Fragment:
                        decodedFs ??= StoreStage(fsKey, NativeStage(item));
                        break;
                    case ShaderStageKind.Geometry:
                        if (decodedGs == null)
                        {
                            decodedGs = StoreStage(gsKey, NativeStage(item));
                            computedMask |= VulkanOptionalGeometry;
                        }
                        break;
                    case ShaderStageKind.Hull:
                        if (decodedHs == null)
                        {
                            decodedHs = StoreStage(hsKey, NativeStage(item));
                            computedMask |= VulkanOptionalHull;
                        }
                        break;
                    case ShaderStageKind.Domain:
                        if (decodedDs == null)
                        {
                            decodedDs = StoreStage(dsKey, NativeStage(item));
                            computedMask |= VulkanOptionalDomain;
                        }
                        break;
                }
            }

            if (decodedVs == null || decodedFs == null)
            {
                throw new InvalidDataException($"Vulkan pass '{vk.DisplayName}' blob {header.Vertex.BlobIndex} is missing a vertex or fragment SPIR-V stage.");
            }

            header.SetOptionalStageMask(computedMask);
            return new LegacyShaderPreviewPass(Name, vk.Name, vk.LightMode, selected.Keywords, state, decodedVs, decodedFs)
            {
                Geometry = decodedGs,
                Hull = decodedHs,
                Domain = decodedDs,
                ShaderRequirements = header.ShaderRequirements,
                LocalKeywords = header.LocalKeywords,
                GlobalKeywords = header.GlobalKeywords,
                Platform = _platform.ToString()
            };

            bool TryGetStageLocked(StageCacheKey key, out ShaderPreviewStage? stage)
            {
                if (_stageCache.TryGetValue(key, out var node))
                {
                    Promote(_stageCacheLru, node);
                    stage = node.Value.Stage;
                    return true;
                }
                stage = null;
                return false;
            }
        }

        protected override IEnumerable<IReadOnlyList<string>> GetVariantKeywords(ShaderPreviewPassDefinition pass, ShaderPreviewProgramKind kind)
        {
            if (pass is VulkanPass vk)
            {
                return GetVulkanVariantKeywords(vk, kind);
            }
            if (pass is Pass definition)
            {
                return definition.GetVariants(kind).Select(variant => variant.Keywords);
            }
            return [];
        }

        private static IEnumerable<IReadOnlyList<string>> GetVulkanVariantKeywords(VulkanPass vk, ShaderPreviewProgramKind kind)
        {
            for (int i = 0; i < vk.Programs.Length; i++)
            {
                var p = vk.Programs[i];
                bool hasStage = kind switch
                {
                    ShaderPreviewProgramKind.Vertex => true,
                    ShaderPreviewProgramKind.Pixel => p.IsCombined || p.Fragment != null,
                    ShaderPreviewProgramKind.Geometry => p.Geometry != null,
                    ShaderPreviewProgramKind.Hull => p.Hull != null,
                    ShaderPreviewProgramKind.Domain => p.Domain != null,
                    _ => throw new ArgumentOutOfRangeException(nameof(kind))
                };
                if (hasStage)
                {
                    yield return p.Keywords;
                }
            }
        }

        public override LegacyShaderPreviewPass PreparePass(ShaderPreviewSubShader subShader, ShaderPreviewPassDefinition pass,
            IReadOnlySet<string> enabledKeywords, IReadOnlyDictionary<string, NumericsVector4> values)
        {
            if (pass is VulkanPass vk)
            {
                return PrepareVulkanPass(vk, enabledKeywords, values);
            }
            if (pass is not Pass { HasDirect3D11: true } definition)
            {
                throw new NotSupportedException($"Pass '{pass.DisplayName}' has no Direct3D 11 vertex/pixel program pair.");
            }
            if ((definition.Hull.Length == 0) != (definition.Domain.Length == 0))
            {
                throw new InvalidDataException($"Pass '{pass.DisplayName}' has an incomplete Direct3D 11 hull/domain program pair.");
            }

            var selectionKey = new SelectionCacheKey(definition.PassIndex, BuildSelectionKeywordsKey(definition.DeclaredKeywordsSet, enabledKeywords));
            SelectedPassVariants? selected = null;
            ShaderPreviewStage? preloadedVertexStage = null;

            lock (_memoLock)
            {
                if (_selectionCache.TryGetValue(selectionKey, out var cachedNode))
                {
                    Promote(_selectionCacheLru, cachedNode);
                    _selectionCacheHits++;
                    selected = (SelectedPassVariants)cachedNode.Value.Selection;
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

            int renderTargetCount = ResolveRenderTargetCount(pass.LightMode, selected.Keywords);
            var vsStage = preloadedVertexStage ?? ReadStage(definition, ShaderPreviewProgramKind.Vertex, selected.Vertex);
            var psStage = ReadStage(definition, ShaderPreviewProgramKind.Pixel, selected.Pixel);
            var gsStage = selected.Geometry == null ? null : ReadStage(definition, ShaderPreviewProgramKind.Geometry, selected.Geometry);
            var hsStage = selected.Hull == null ? null : ReadStage(definition, ShaderPreviewProgramKind.Hull, selected.Hull);
            var dsStage = selected.Domain == null ? null : ReadStage(definition, ShaderPreviewProgramKind.Domain, selected.Domain);
            long combinedReq = vsStage.ShaderRequirements | psStage.ShaderRequirements
                | (gsStage?.ShaderRequirements ?? 0L)
                | (hsStage?.ShaderRequirements ?? 0L)
                | (dsStage?.ShaderRequirements ?? 0L);
            string[] localKws = vsStage.LocalKeywords
                .Concat(psStage.LocalKeywords)
                .Concat(gsStage?.LocalKeywords ?? [])
                .Concat(hsStage?.LocalKeywords ?? [])
                .Concat(dsStage?.LocalKeywords ?? [])
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            string[] globalKws = vsStage.GlobalKeywords
                .Concat(psStage.GlobalKeywords)
                .Concat(gsStage?.GlobalKeywords ?? [])
                .Concat(hsStage?.GlobalKeywords ?? [])
                .Concat(dsStage?.GlobalKeywords ?? [])
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

            return new LegacyShaderPreviewPass(Name, pass.Name, pass.LightMode, selected.Keywords,
                SerializedShaderPreviewState.ReadPassState(definition.State, values, renderTargetCount),
                vsStage,
                psStage)
            {
                Geometry = gsStage,
                Hull = hsStage,
                Domain = dsStage,
                ShaderRequirements = combinedReq,
                LocalKeywords = localKws,
                GlobalKeywords = globalKws,
                Platform = _platform.ToString()
            };

            Variant SelectStage(ShaderPreviewProgramKind kind)
            {
                var variants = definition.GetVariants(kind);
                if (variants.Length == 0)
                {
                    throw new NotSupportedException($"Pass '{pass.DisplayName}' has no exact D3D11 {kind.ToString().ToLowerInvariant()} variant for [].");
                }

                List<Variant>? candidates = null;
                int enabledCount = enabledKeywords.Count;
                if (enabledCount == 0)
                {
                    for (int i = 0; i < variants.Length; i++)
                    {
                        if (variants[i].Keywords.Length == 0)
                        {
                            (candidates ??= new List<Variant>(2)).Add(variants[i]);
                        }
                    }
                    if (candidates == null || candidates.Count == 0)
                    {
                        throw new NotSupportedException($"Pass '{pass.DisplayName}' has no exact D3D11 {kind.ToString().ToLowerInvariant()} variant for [].");
                    }
                }
                else
                {
                    var enabledArr = new string[enabledCount];
                    int idx = 0;
                    foreach (string kw in enabledKeywords)
                    {
                        enabledArr[idx++] = kw;
                    }
                    Span<bool> seenInStage = enabledCount <= 256 ? stackalloc bool[enabledCount] : new bool[enabledCount];
                    int seenCount = 0;
                    bool allSeen = false;

                    for (int i = 0; i < variants.Length; i++)
                    {
                        var v = variants[i];
                        var kws = v.Keywords;
                        int kwLen = kws.Length;
                        bool subset = true;
                        for (int j = 0; j < kwLen; j++)
                        {
                            string kw = kws[j];
                            if (!enabledKeywords.Contains(kw))
                            {
                                subset = false;
                                if (allSeen)
                                {
                                    break;
                                }
                                continue;
                            }
                            if (!allSeen)
                            {
                                for (int e = 0; e < enabledCount; e++)
                                {
                                    if (!seenInStage[e] && string.Equals(enabledArr[e], kw, StringComparison.Ordinal))
                                    {
                                        seenInStage[e] = true;
                                        seenCount++;
                                        if (seenCount == enabledCount)
                                        {
                                            allSeen = true;
                                        }
                                        break;
                                    }
                                }
                            }
                        }

                        if (subset && kwLen >= seenCount)
                        {
                            (candidates ??= new List<Variant>(2)).Add(v);
                        }
                    }

                    if (candidates == null || candidates.Count == 0)
                    {
                        var missingList = new List<string>(seenCount);
                        for (int e = 0; e < enabledCount; e++)
                        {
                            if (seenInStage[e])
                            {
                                missingList.Add(enabledArr[e]);
                            }
                        }
                        missingList.Sort(StringComparer.Ordinal);
                        throw new NotSupportedException($"Pass '{pass.DisplayName}' has no exact D3D11 {kind.ToString().ToLowerInvariant()} variant for [{string.Join(", ", missingList)}].");
                    }

                    if (seenCount > 0)
                    {
                        var expectedSet = new HashSet<string>(seenCount, StringComparer.Ordinal);
                        for (int e = 0; e < enabledCount; e++)
                        {
                            if (seenInStage[e])
                            {
                                expectedSet.Add(enabledArr[e]);
                            }
                        }
                        candidates.RemoveAll(v => !expectedSet.SetEquals(v.Keywords));
                        if (candidates.Count == 0)
                        {
                            var missingList = expectedSet.Order(StringComparer.Ordinal);
                            throw new NotSupportedException($"Pass '{pass.DisplayName}' has no exact D3D11 {kind.ToString().ToLowerInvariant()} variant for [{string.Join(", ", missingList)}].");
                        }
                    }
                }

                if (candidates.Count == 1)
                {
                    return candidates[0];
                }
                var matches = candidates.ToArray();
                var eligible = matches.Where(variant => variant.Tier is 0 or PreviewHardwareTier).ToArray();
                if (eligible.Length == 0)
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
                    int bestShaderModel = eligible.Max(variant => ShaderRequirementsDecoder.GetShaderModelRank(variant.ProgramType));
                    eligible = eligible
                        .Where(variant => ShaderRequirementsDecoder.GetShaderModelRank(variant.ProgramType) == bestShaderModel)
                        .ToArray();
                }
                if (eligible.Length > 1)
                {
                    throw AmbiguousVariant(pass, kind, matches[0].Keywords);
                }
                return eligible[0];
            }
        }

        internal static string BuildCanonicalKeywordsKey(IReadOnlyList<string> keywords, out string[] sortedUnique)
        {
            int count = keywords.Count;
            if (count == 0)
            {
                sortedUnique = [];
                return string.Empty;
            }
            if (count == 1)
            {
                string single = keywords[0];
                sortedUnique = keywords as string[] ?? [single];
                return single;
            }

            bool orderedAndUnique = true;
            for (int i = 1; i < count; i++)
            {
                if (string.CompareOrdinal(keywords[i - 1], keywords[i]) >= 0)
                {
                    orderedAndUnique = false;
                    break;
                }
            }

            if (orderedAndUnique)
            {
                if (keywords is string[] arr)
                {
                    sortedUnique = arr;
                }
                else
                {
                    var copy = new string[count];
                    for (int i = 0; i < count; i++)
                    {
                        copy[i] = keywords[i];
                    }
                    sortedUnique = copy;
                }
                return string.Join('\0', sortedUnique);
            }

            var work = new string[count];
            for (int i = 0; i < count; i++)
            {
                work[i] = keywords[i];
            }
            Array.Sort(work, StringComparer.Ordinal);
            int write = 1;
            for (int i = 1; i < count; i++)
            {
                if (!string.Equals(work[write - 1], work[i], StringComparison.Ordinal))
                {
                    work[write++] = work[i];
                }
            }
            if (write < count)
            {
                Array.Resize(ref work, write);
            }
            sortedUnique = work;
            return write == 1 ? work[0] : string.Join('\0', work);
        }

        internal static string BuildCanonicalKeywordsKey(List<string>? keywords)
        {
            if (keywords == null || keywords.Count == 0)
            {
                return string.Empty;
            }
            if (keywords.Count == 1)
            {
                return keywords[0];
            }
            return BuildCanonicalKeywordsKey(keywords, out _);
        }

        private static bool ArrayContainsOrdinal(string[] array, string value)
        {
            for (int i = 0; i < array.Length; i++)
            {
                if (string.Equals(array[i], value, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        private static string BuildSelectionKeywordsKey(FrozenSet<string> declaredKeywords, IReadOnlySet<string> enabledKeywords)
        {
            if (enabledKeywords.Count == 0 || declaredKeywords.Count == 0)
            {
                return string.Empty;
            }

            List<string>? matched = null;
            if (enabledKeywords.Count <= declaredKeywords.Count)
            {
                foreach (string kw in enabledKeywords)
                {
                    if (declaredKeywords.Contains(kw))
                    {
                        (matched ??= new List<string>(4)).Add(kw);
                    }
                }
            }
            else
            {
                foreach (string kw in declaredKeywords)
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

        private void StoreSelection(SelectionCacheKey key, CachedSelection selection)
        {
            long estimatedBytes = 128L
                + (long)key.EnabledDeclaredKeywordsKey.Length * 2L
                + (long)selection.Keywords.Length * 24L;
            long maxSelectionBytes = MaxCachedSelectionBytesPerReader;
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

                while (_selectionCacheBytes > maxSelectionBytes && _selectionCacheLru.Last is { } oldest)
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

            var tierCandidates = new List<Variant>(allVertex.Length);
            int bestTier = int.MinValue;
            for (int i = 0; i < allVertex.Length; i++)
            {
                var variant = allVertex[i];
                if (variant.Tier > bestTier)
                {
                    bestTier = variant.Tier;
                }
                if (variant.Tier is 0 or PreviewHardwareTier)
                {
                    tierCandidates.Add(variant);
                }
            }
            if (tierCandidates.Count == 0)
            {
                for (int i = 0; i < allVertex.Length; i++)
                {
                    if (allVertex[i].Tier == bestTier)
                    {
                        tierCandidates.Add(allVertex[i]);
                    }
                }
            }

            var expected = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < allVertex.Length; i++)
            {
                var kws = allVertex[i].Keywords;
                for (int k = 0; k < kws.Length; k++)
                {
                    string kw = kws[k];
                    if (enabledKeywords.Contains(kw))
                    {
                        expected.Add(kw);
                    }
                }
            }

            int minExtra = int.MaxValue;
            var minimal = new List<Variant>();
            for (int i = 0; i < tierCandidates.Count; i++)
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

            var distinctKeywordSets = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < minimal.Count; i++)
            {
                distinctKeywordSets.Add(BuildCanonicalKeywordsKey(minimal[i].Keywords, out _));
            }
            if (distinctKeywordSets.Count < 2)
            {
                return false;
            }

            var seenPrograms = new HashSet<(uint, uint?, ShaderGpuProgramType, SerializedSubProgram?)>();
            var uniquePrograms = new List<Variant>(minimal.Count);
            for (int i = 0; i < minimal.Count; i++)
            {
                var candidate = minimal[i];
                if (seenPrograms.Add((candidate.BlobIndex, candidate.ParameterIndex, candidate.ProgramType, candidate.LegacyProgram)))
                {
                    uniquePrograms.Add(candidate);
                }
            }

            ShaderPreviewStage firstStage;
            try
            {
                firstStage = ReadStage(definition, ShaderPreviewProgramKind.Vertex, uniquePrograms[0]);
            }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException && !IsFatalProgramBlobException(ex))
            {
                return false;
            }

            for (int i = 1; i < uniquePrograms.Count; i++)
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
            if (expected.Count == 0)
            {
                reportedKeywords = [];
            }
            else
            {
                reportedKeywords = expected.ToArray();
                if (reportedKeywords.Length > 1)
                {
                    Array.Sort(reportedKeywords, StringComparer.Ordinal);
                }
            }
            return true;
        }

        private static bool IsExcludedVertexFallbackKeyword(string keyword) =>
            keyword is "INSTANCING_ON" or "DOTS_INSTANCING_ON" or "PROCEDURAL_INSTANCING_ON" or "UNITY_SINGLE_PASS_STEREO"
            || keyword.StartsWith("STEREO_", StringComparison.Ordinal);

        private static readonly Comparison<ShaderPreviewBuffer> BufferComparison = static (x, y) =>
        {
            int cmp = x.Slot.CompareTo(y.Slot);
            if (cmp != 0) return cmp;
            cmp = x.DescriptorSet.CompareTo(y.DescriptorSet);
            return cmp != 0 ? cmp : string.CompareOrdinal(x.Name, y.Name);
        };

        private static readonly Comparison<ShaderPreviewParameter> ParameterComparison = static (x, y) =>
        {
            int cmp = x.Offset.CompareTo(y.Offset);
            return cmp != 0 ? cmp : string.CompareOrdinal(x.Name, y.Name);
        };

        private static readonly Comparison<ShaderPreviewInstancedArray> InstancedArrayComparison = static (x, y) =>
        {
            int cmp = x.BaseOffset.CompareTo(y.BaseOffset);
            return cmp != 0 ? cmp : string.CompareOrdinal(x.Name, y.Name);
        };

        private static readonly Comparison<ShaderPreviewTextureBinding> TextureComparison = static (x, y) =>
        {
            int cmp = x.Slot.CompareTo(y.Slot);
            if (cmp != 0) return cmp;
            cmp = x.DescriptorSet.CompareTo(y.DescriptorSet);
            return cmp != 0 ? cmp : string.CompareOrdinal(x.Name, y.Name);
        };

        private static readonly Comparison<ShaderPreviewStructuredBufferBinding> StructuredBufferComparison = static (x, y) =>
        {
            int cmp = x.Slot.CompareTo(y.Slot);
            if (cmp != 0) return cmp;
            cmp = x.DescriptorSet.CompareTo(y.DescriptorSet);
            return cmp != 0 ? cmp : string.CompareOrdinal(x.Name, y.Name);
        };

        private static readonly Comparison<ShaderPreviewSamplerBinding> SamplerComparison = static (x, y) =>
        {
            int cmp = x.Slot.CompareTo(y.Slot);
            if (cmp != 0) return cmp;
            cmp = x.Filter.CompareTo(y.Filter);
            if (cmp != 0) return cmp;
            cmp = x.WrapU.CompareTo(y.WrapU);
            if (cmp != 0) return cmp;
            cmp = x.WrapV.CompareTo(y.WrapV);
            if (cmp != 0) return cmp;
            cmp = x.WrapW.CompareTo(y.WrapW);
            return cmp != 0 ? cmp : x.CompareMode.CompareTo(y.CompareMode);
        };

        private static readonly Comparison<ShaderPreviewUavBinding> UavComparison = static (x, y) =>
        {
            int cmp = x.Slot.CompareTo(y.Slot);
            if (cmp != 0) return cmp;
            cmp = x.DescriptorSet.CompareTo(y.DescriptorSet);
            if (cmp != 0) return cmp;
            cmp = x.OriginalSlot.CompareTo(y.OriginalSlot);
            return cmp != 0 ? cmp : string.CompareOrdinal(x.Name, y.Name);
        };

        private static readonly Comparison<ShaderPreviewSpecializationConstant> SpecConstantComparison = static (x, y) =>
        {
            int cmp = x.Slot.CompareTo(y.Slot);
            if (cmp != 0) return cmp;
            cmp = x.EncodedData.CompareTo(y.EncodedData);
            return cmp != 0 ? cmp : string.CompareOrdinal(x.Name, y.Name);
        };

        private static bool AreUnorderedEqual<T>(T[] a, T[] b, Comparison<T> comparison)
        {
            int len = a.Length;
            if (len != b.Length)
            {
                return false;
            }
            if (len == 0)
            {
                return true;
            }
            var comparer = EqualityComparer<T>.Default;
            if (len == 1)
            {
                return comparer.Equals(a[0], b[0]);
            }

            bool orderedEqual = true;
            for (int i = 0; i < len; i++)
            {
                if (!comparer.Equals(a[i], b[i]))
                {
                    orderedEqual = false;
                    break;
                }
            }
            if (orderedEqual)
            {
                return true;
            }

            var sortedA = (T[])a.Clone();
            var sortedB = (T[])b.Clone();
            Array.Sort(sortedA, comparison);
            Array.Sort(sortedB, comparison);
            for (int i = 0; i < len; i++)
            {
                if (!comparer.Equals(sortedA[i], sortedB[i]))
                {
                    return false;
                }
            }
            return true;
        }

        private static bool AreBuffersEqual(ShaderPreviewBuffer[] a, ShaderPreviewBuffer[] b)
        {
            int len = a.Length;
            if (len != b.Length)
            {
                return false;
            }
            if (len == 0)
            {
                return true;
            }
            if (len == 1)
            {
                return AreBufferItemsEqual(a[0], b[0]);
            }

            bool orderedEqual = true;
            for (int i = 0; i < len; i++)
            {
                if (!AreBufferItemsEqual(a[i], b[i]))
                {
                    orderedEqual = false;
                    break;
                }
            }
            if (orderedEqual)
            {
                return true;
            }

            var sortedA = (ShaderPreviewBuffer[])a.Clone();
            var sortedB = (ShaderPreviewBuffer[])b.Clone();
            Array.Sort(sortedA, BufferComparison);
            Array.Sort(sortedB, BufferComparison);
            for (int i = 0; i < len; i++)
            {
                if (!AreBufferItemsEqual(sortedA[i], sortedB[i]))
                {
                    return false;
                }
            }
            return true;

            static bool AreBufferItemsEqual(ShaderPreviewBuffer ba, ShaderPreviewBuffer bb) =>
                ba.Slot == bb.Slot
                && ba.Size == bb.Size
                && ba.DescriptorSet == bb.DescriptorSet
                && string.Equals(ba.Name, bb.Name, StringComparison.Ordinal)
                && AreUnorderedEqual(ba.Parameters, bb.Parameters, ParameterComparison)
                && AreInstancedArraysEqual(ba.InstancedArrays, bb.InstancedArrays);
        }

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

            return AreBuffersEqual(a.Buffers, b.Buffers)
                && AreUnorderedEqual(a.Textures, b.Textures, TextureComparison)
                && AreUnorderedEqual(a.StructuredBuffers, b.StructuredBuffers, StructuredBufferComparison)
                && AreUnorderedEqual(a.InlineSamplers, b.InlineSamplers, SamplerComparison)
                && AreUnorderedEqual(a.Uavs, b.Uavs, UavComparison)
                && AreUnorderedEqual(a.SpecializationConstants, b.SpecializationConstants, SpecConstantComparison);
        }

        private ProgramTable ReadProgramTable()
        {
            string apiLabel = _isVulkan ? "Vulkan" : "Direct3D 11";
            if (!_hasProgramBlobData || _compressedBlob is not { })
            {
                throw CreateFatalProgramBlobException($"Missing serialized {apiLabel} program data.");
            }
            int entrySize = ShaderSubProgramEntry.SerializedSize(_version);
            if (_segmentOffsets.Length == 0
                || _segmentCompressedLengths.Length != _segmentOffsets.Length
                || _segmentDecompressedLengths.Length != _segmentOffsets.Length
                || (entrySize == 2 * sizeof(int) && _segmentOffsets.Length != 1))
            {
                throw CreateFatalProgramBlobException($"Invalid serialized {apiLabel} program segment table.");
            }

            ReadSegment(0, out byte[] tableBytes, out int tableLength, out bool rented);
            try
            {
                if (tableLength < sizeof(int))
                {
                    throw CreateFatalProgramBlobException($"Truncated serialized {apiLabel} program table.");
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

        internal static void ReadProgramEntry(
            byte[] entryTableBytes,
            int tableOffset,
            int entrySize,
            out int offset,
            out int length,
            out int segment)
        {
            var span = entryTableBytes.AsSpan(tableOffset, entrySize);
            offset = BinaryPrimitives.ReadInt32LittleEndian(span);
            length = BinaryPrimitives.ReadInt32LittleEndian(span[4..]);
            segment = entrySize >= 12 ? BinaryPrimitives.ReadInt32LittleEndian(span[8..]) : 0;
        }

        private static SegmentCacheKey ComputeSegmentCacheKey(
            ReadOnlySpan<byte> compressedSlice,
            uint decompressedLength,
            int segmentIndex)
        {
            Span<byte> digest = stackalloc byte[32];
            SHA256.HashData(compressedSlice, digest);
            return new SegmentCacheKey(
                BinaryPrimitives.ReadUInt64LittleEndian(digest[0..8]),
                BinaryPrimitives.ReadUInt64LittleEndian(digest[8..16]),
                BinaryPrimitives.ReadUInt64LittleEndian(digest[16..24]),
                BinaryPrimitives.ReadUInt64LittleEndian(digest[24..32]),
                (uint)compressedSlice.Length,
                decompressedLength,
                segmentIndex);
        }

        internal static byte[] DecodeSegmentShared(
            byte[] compressed,
            uint offset,
            uint compressedLength,
            uint decompressedLength,
            int segmentIndex,
            SegmentCacheKey? precomputedKey = null)
        {
            if (decompressedLength == 0
                || decompressedLength > (uint)Array.MaxLength
                || compressedLength == 0
                || (ulong)offset + compressedLength > (ulong)compressed.Length
                || (ulong)decompressedLength > (ulong)compressedLength * 256UL + 64UL)
            {
                throw CreateFatalProgramBlobException($"Invalid bounds for serialized shader program segment {segmentIndex}.");
            }

            int expectedSize = (int)decompressedLength;
            long maxSharedBytes = SharedSegmentCacheMaxBytes;
            if (expectedSize > maxSharedBytes)
            {
                var uncached = new byte[expectedSize];
                if (LZ4Codec.Decode(compressed.AsSpan((int)offset, (int)compressedLength), uncached) != expectedSize)
                {
                    throw CreateFatalProgramBlobException($"Serialized shader program segment {segmentIndex} could not be decompressed.");
                }
                return uncached;
            }

            var cacheKey = precomputedKey
                ?? ComputeSegmentCacheKey(compressed.AsSpan((int)offset, (int)compressedLength), decompressedLength, segmentIndex);
            lock (s_segmentCacheLock)
            {
                if (s_sharedSegments.TryGetValue(cacheKey, out var cachedNode))
                {
                    Promote(s_sharedSegmentLru, cachedNode);
                    return cachedNode.Value.Bytes;
                }
            }

            var decoded = new byte[expectedSize];
            if (LZ4Codec.Decode(compressed.AsSpan((int)offset, (int)compressedLength), decoded) != expectedSize)
            {
                throw CreateFatalProgramBlobException($"Serialized shader program segment {segmentIndex} could not be decompressed.");
            }

            lock (s_segmentCacheLock)
            {
                if (s_sharedSegments.TryGetValue(cacheKey, out var existing))
                {
                    Promote(s_sharedSegmentLru, existing);
                    return existing.Value.Bytes;
                }

                var node = new LinkedListNode<SegmentCacheEntry>(new SegmentCacheEntry(cacheKey, decoded));
                s_sharedSegmentLru.AddFirst(node);
                s_sharedSegments.Add(cacheKey, node);
                s_sharedSegmentBytes += decoded.LongLength;

                while (s_sharedSegmentBytes > maxSharedBytes && s_sharedSegmentLru.Last is { } oldest)
                {
                    s_sharedSegmentLru.RemoveLast();
                    s_sharedSegments.Remove(oldest.Value.Key);
                    s_sharedSegmentBytes -= oldest.Value.Bytes.LongLength;
                }
            }

            return decoded;
        }

        private void ReadSegment(int segment, out byte[] buffer, out int length, out bool rented)
        {
            if (_compressedBlob is not { } compressed)
            {
                throw CreateFatalProgramBlobException($"Missing serialized {(_isVulkan ? "Vulkan" : "Direct3D 11")} program data.");
            }

            uint offset = _segmentOffsets[segment];
            uint compressedLength = _segmentCompressedLengths[segment];
            uint size = _segmentDecompressedLengths[segment];
            if (size == 0
                || size > (uint)Array.MaxLength
                || compressedLength == 0
                || (ulong)offset + compressedLength > (ulong)compressed.Length
                || (ulong)size > (ulong)compressedLength * 256UL + 64UL)
            {
                throw CreateFatalProgramBlobException($"Invalid bounds for serialized {(_isVulkan ? "Vulkan" : "Direct3D 11")} program segment {segment}.");
            }

            int expectedSize = (int)size;
            if (expectedSize <= SharedSegmentCacheMaxBytes)
            {
                SegmentCacheKey cacheKey;
                bool hasCachedKey;
                lock (_memoLock)
                {
                    if (_segmentCacheKeys[segment] is { } existingKey)
                    {
                        cacheKey = existingKey;
                        hasCachedKey = true;
                    }
                    else
                    {
                        cacheKey = default;
                        hasCachedKey = false;
                    }
                }
                if (!hasCachedKey)
                {
                    cacheKey = ComputeSegmentCacheKey(compressed.AsSpan((int)offset, (int)compressedLength), size, segment);
                    lock (_memoLock)
                    {
                        _segmentCacheKeys[segment] ??= cacheKey;
                    }
                }

                buffer = DecodeSegmentShared(compressed, offset, compressedLength, size, segment, cacheKey);
                length = expectedSize;
                rented = false;
                return;
            }

            // Large segments (> SharedSegmentCacheMaxBytes) bypass the strong shared LRU to keep its byte
            // budget bounded, while using a per-reader WeakReference so consecutive reads on the same
            // shader avoid repeated full-segment LZ4 decodes.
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
                throw CreateFatalProgramBlobException($"Serialized {(_isVulkan ? "Vulkan" : "Direct3D 11")} program segment {segment} could not be decompressed.");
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
            ReadProgramEntry(programs.EntryTableBytes, entryOffset, programs.EntrySize, out int offset, out int length, out int segment);
            if ((uint)segment >= (uint)programs.SegmentCount)
            {
                throw new InvalidDataException($"Invalid segment {segment} for serialized GPU program {index}.");
            }

            ReadSegment(segment, out byte[] bytes, out int segmentLength, out bool rented);
            try
            {
                int minOffset = segment == 0 ? programs.TableEnd : 0;
                if (offset < minOffset || (offset & 3) != 0 ||
                    length <= 0 || offset > segmentLength - length)
                {
                    throw new InvalidDataException($"Invalid bounds for serialized GPU program {index}.");
                }
                using var stream = new ReadOnlyMemoryStream(bytes.AsMemory(offset, length));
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

            if (TryGetCachedStage(key) is { } cached)
            {
                return cached;
            }

            var stage = ReadStageUncached(variant, definition.Names);
            return StoreStage(key, stage);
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

            var (bytecode, inlineEmbedded, blobLocalKeywords, blobGlobalKeywords) = ReadEntry(index, reader =>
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

                string[]? localFromBlob = code.m_LocalKeywords is { Length: > 0 } ? code.m_LocalKeywords : null;
                string[]? globalFromBlob = code.Version >= 201806140 && code.Version < 202012090 && code.m_Keywords is { Length: > 0 }
                    ? code.m_Keywords
                    : null;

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
                    return (dxbc, (EmbeddedBindings?)null, localFromBlob, globalFromBlob);
                }

                EmbeddedBindings parsedEmbedded = code.m_ProgramCode.Length > 0
                    && code.m_ProgramCode[0] == 2
                    && reader.BaseStream.Position < reader.BaseStream.Length
                        ? ReadEmbeddedBindings(reader, decodeVulkanBindings: false)
                        : EmbeddedBindings.Empty;
                return (dxbc, (EmbeddedBindings?)parsedEmbedded, localFromBlob, globalFromBlob);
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
            string[] resolvedLocalKws = variant.LocalKeywords is { Length: > 0 }
                ? variant.LocalKeywords
                : (blobLocalKeywords ?? []);
            string[] resolvedGlobalKws = variant.GlobalKeywords is { Length: > 0 }
                ? variant.GlobalKeywords
                : (blobGlobalKeywords ?? []);

            return new ShaderPreviewStage(bytecode, buffers.ToArray(), textures)
            {
                StructuredBuffers = structuredBuffers,
                InlineSamplers = samplers,
                Uavs = uavs,
                SpecializationConstants = specConstants,
                ShaderRequirements = variant.ShaderRequirements,
                ShaderModel = ShaderRequirementsDecoder.GetShaderModelRank(variant.ProgramType),
                GpuProgramType = variant.ProgramType,
                LocalKeywords = resolvedLocalKws,
                GlobalKeywords = resolvedGlobalKws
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
            if (lenA == 1)
            {
                return AreInstancedArrayItemsEqual(a![0], b![0]);
            }

            bool orderedEqual = true;
            for (int i = 0; i < lenA; i++)
            {
                if (!AreInstancedArrayItemsEqual(a![i], b![i]))
                {
                    orderedEqual = false;
                    break;
                }
            }
            if (orderedEqual)
            {
                return true;
            }

            var orderedA = (ShaderPreviewInstancedArray[])a!.Clone();
            var orderedB = (ShaderPreviewInstancedArray[])b!.Clone();
            Array.Sort(orderedA, InstancedArrayComparison);
            Array.Sort(orderedB, InstancedArrayComparison);
            for (int i = 0; i < lenA; i++)
            {
                if (!AreInstancedArrayItemsEqual(orderedA[i], orderedB[i]))
                {
                    return false;
                }
            }
            return true;

            static bool AreInstancedArrayItemsEqual(ShaderPreviewInstancedArray ia, ShaderPreviewInstancedArray ib) =>
                string.Equals(ia.Name, ib.Name, StringComparison.Ordinal)
                && ia.BaseOffset == ib.BaseOffset
                && ia.ElementStride == ib.ElementStride
                && ia.MaxInstances == ib.MaxInstances
                && ia.Members.AsSpan().SequenceEqual(ib.Members);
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
