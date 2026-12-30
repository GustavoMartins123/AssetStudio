using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Threading;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Dxil;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.SpirV;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed record CachedDxilModule(DxilProgram Program, DxilReflectionInfo Reflection);

internal readonly record struct SpirVExternalValidationCacheKey(ShaderContentDigest SpirVDigest, string TargetEnv);

internal readonly record struct SpirVExternalValidationOutcome(bool ToolAvailable, bool IsValid, string? Diagnostics);

internal static class VulkanShaderArtifactCache
{
    private const string DxilCacheSlot = "dxil.modules";
    private const string SpirVValidationCacheSlot = "spirv.validation";
    private const string ExternalSpirVValCacheSlot = "spirv.external_val";

    internal static CachedDxilModule GetOrParseDxil(
        IShaderArtifactShareHub hub,
        ReadOnlySpan<byte> bytecode,
        bool allowNonRasterStages = false,
        ShaderContentDigest digest = default)
    {
        ArgumentNullException.ThrowIfNull(hub);
        long startTicks = Stopwatch.GetTimestamp();
        ShaderContentDigest resolvedDigest = digest.IsZero ? ShaderContentDigest.Compute(bytecode) : digest;
        var key = new DxilParseCacheKey(resolvedDigest, allowNonRasterStages, ShaderArtifactShareHub.DefaultDxilReflectorVersion);
        var cache = hub.GetOrCreateCache<DxilParseCacheKey, CachedDxilModule>(DxilCacheSlot);
        if (cache.TryGet(key, out CachedDxilModule? cached))
        {
            hub.Telemetry.RecordStage(ShaderPipelineStage.Reflection, Stopwatch.GetTimestamp() - startTicks, cacheHit: true);
            return cached;
        }

        byte[] copy = bytecode.ToArray();
        CachedDxilModule result = cache.GetOrAdd(
            key,
            k =>
            {
                DxilProgram program = k.AllowNonRasterStages
                    ? DxilProgramParser.ParseAnyStage(copy)
                    : DxilProgramParser.Parse(copy);
                return new CachedDxilModule(program, program.Reflection);
            },
            out bool wasCacheHit,
            out bool wasCoalesced);
        hub.Telemetry.RecordStage(ShaderPipelineStage.Reflection, Stopwatch.GetTimestamp() - startTicks, cacheHit: wasCacheHit, coalesced: wasCoalesced);
        return result;
    }

    internal static SpirVValidationResult GetOrValidateSpirV(
        IShaderArtifactShareHub hub,
        ReadOnlySpan<byte> spirvBytes,
        ShaderContentDigest digest = default)
    {
        ArgumentNullException.ThrowIfNull(hub);
        long startTicks = Stopwatch.GetTimestamp();
        ShaderContentDigest resolvedDigest = digest.IsZero ? ShaderContentDigest.Compute(spirvBytes) : digest;
        var cache = hub.GetOrCreateCache<ShaderContentDigest, SpirVValidationResult>(SpirVValidationCacheSlot);
        if (cache.TryGet(resolvedDigest, out SpirVValidationResult cached))
        {
            hub.Telemetry.RecordStage(ShaderPipelineStage.Parsing, Stopwatch.GetTimestamp() - startTicks, cacheHit: true);
            return cached;
        }

        byte[] copy = spirvBytes.ToArray();
        SpirVValidationResult result = cache.GetOrAdd(
            resolvedDigest,
            _ => MakeImmutableValidationResult(SpirVBinaryValidator.Validate(copy)),
            out bool wasCacheHit,
            out bool wasCoalesced);
        hub.Telemetry.RecordStage(ShaderPipelineStage.Parsing, Stopwatch.GetTimestamp() - startTicks, cacheHit: wasCacheHit, coalesced: wasCoalesced);
        return result;
    }

    internal static SpirVExternalValidationOutcome GetOrValidateWithSpirVVal(
        IShaderArtifactShareHub hub,
        ReadOnlySpan<byte> spirvBytes,
        string targetEnv,
        ShaderContentDigest digest = default)
    {
        ArgumentNullException.ThrowIfNull(hub);
        ShaderContentDigest resolvedDigest = digest.IsZero ? ShaderContentDigest.Compute(spirvBytes) : digest;
        string normalizedEnv = string.IsNullOrWhiteSpace(targetEnv) ? string.Empty : targetEnv.Trim();
        var key = new SpirVExternalValidationCacheKey(resolvedDigest, normalizedEnv);
        var cache = hub.GetOrCreateCache<SpirVExternalValidationCacheKey, SpirVExternalValidationOutcome>(ExternalSpirVValCacheSlot);
        if (cache.TryGet(key, out SpirVExternalValidationOutcome cached))
        {
            return cached;
        }

        byte[] copy = spirvBytes.ToArray();
        return cache.GetOrAdd(
            key,
            k =>
            {
                bool ok = SpirVExternalValidator.TryValidateWithSpirVVal(copy, k.TargetEnv, out string? diagnostics, out bool toolAvailable);
                return new SpirVExternalValidationOutcome(toolAvailable, ok, diagnostics);
            },
            out _,
            out _);
    }

    internal static ShaderContentDigest ComputeVulkanCapabilityDigest(
        VulkanShaderTargetProfile profile,
        bool enableDynamicDescriptorIndexing = false,
        bool enableTypedBuffers = false)
    {
        ShaderContentDigest baseDigest = new ShaderCacheCapabilityFingerprint(
            TargetApiVersion: profile.TargetApiVersion,
            MaxSpirVVersion: profile.MaxSpirVVersion,
            GlslVersion: 0,
            SupportsBindlessTextures: profile.SupportsBindlessTextures,
            SupportsClipControlZeroToOne: profile.SupportsClipControlZeroToOne,
            FlipClipY: profile.FlipPositionY,
            SupportsGeometryShader: profile.SupportsGeometryShader,
            SupportsTessellationShader: profile.SupportsTessellationShader,
            SupportsFragmentStoresAndAtomics: profile.SupportsFragmentStoresAndAtomics,
            SupportsImageCubeArray: profile.SupportsImageCubeArray,
            SupportsShaderOutputLayer: profile.SupportsShaderOutputLayer,
            SupportsShaderStorageBuffers: false,
            SupportsComputeShaders: false,
            SupportsVertexLayerOutput: false,
            SupportsTextureQueryLevels: false,
            TextureLimitsDigest: ShaderContentDigest.Zero,
            EnableDynamicDescriptorIndexing: enableDynamicDescriptorIndexing,
            EnableTypedBuffers: enableTypedBuffers,
            AllowNonRasterStages: false,
            SupportsShaderOutputViewportIndex: profile.SupportsShaderOutputViewportIndex,
            MaxBoundDescriptorSets: profile.MaxBoundDescriptorSets).ComputeDigest();

        using var builder = ShaderDigestBuilder.Create();
        builder.AppendDigest(baseDigest);
        builder.AppendBool(profile.UseDemoteToHelperInvocation);
        builder.AppendBool(profile.UseScalarBlockLayout);
        builder.AppendBool(profile.SupportsStorageBufferUpdateAfterBind);
        builder.AppendBool(profile.SupportsBufferDeviceAddress);
        builder.AppendUInt32(profile.MaxPushConstantsSize);
        builder.AppendBool(profile.SupportsNegativeViewportHeight);
        builder.AppendBool(profile.SupportsImageGatherExtended);
        builder.AppendBool(profile.SupportsClipDistance);
        builder.AppendBool(profile.SupportsCullDistance);
        builder.AppendBool(profile.SupportsSampleRateShading);
        builder.AppendBool(profile.SupportsMultiViewport);
        builder.AppendBool(profile.SupportsStorageImageReadWithoutFormat);
        builder.AppendBool(profile.SupportsStorageImageWriteWithoutFormat);
        return builder.Finish();
    }

    private static SpirVValidationResult MakeImmutableValidationResult(SpirVValidationResult result) =>
        new(
            result.Version,
            result.Bound,
            result.InstructionCount,
            result.Capabilities.ToImmutableArray())
        {
            Extensions = result.Extensions.ToImmutableArray(),
            ExecutionModels = result.ExecutionModels.ToImmutableArray(),
            ExecutionModes = result.ExecutionModes.ToImmutableArray(),
            EntryPoints = result.EntryPoints.ToImmutableArray(),
            FunctionCount = result.FunctionCount,
            BasicBlockCount = result.BasicBlockCount
        };
}

internal readonly record struct VulkanShaderTargetProfile(
    uint TargetApiVersion,
    uint MaxSpirVVersion,
    bool SupportsBindlessTextures,
    bool SupportsClipControlZeroToOne,
    bool SupportsGeometryShader,
    bool SupportsTessellationShader,
    bool SupportsFragmentStoresAndAtomics,
    bool SupportsImageCubeArray,
    bool SupportsShaderOutputLayer = true)
{
    private readonly bool? _supportsShaderOutputViewportIndex;

    public bool SupportsShaderOutputViewportIndex
    {
        get => _supportsShaderOutputViewportIndex ?? SupportsShaderOutputLayer;
        init => _supportsShaderOutputViewportIndex = value;
    }

    public uint MaxBoundDescriptorSets { get; init; } = 0u;
    public bool SupportsNegativeViewportHeight { get; init; } = true;
    public bool SupportsImageGatherExtended { get; init; } = true;
    public bool SupportsClipDistance { get; init; } = true;
    public bool SupportsCullDistance { get; init; } = true;
    public bool SupportsSampleRateShading { get; init; } = true;
    public bool SupportsMultiViewport { get; init; } = true;
    public bool SupportsStorageImageReadWithoutFormat { get; init; } = true;
    public bool SupportsStorageImageWriteWithoutFormat { get; init; } = true;
    public bool SupportsImageViewFormatSwizzle { get; init; } = true;
    public bool SupportsMutableComparisonSamplers { get; init; } = true;
    public bool SupportsPointPolygons { get; init; } = true;
    public bool SupportsImageViewFormatReinterpretation { get; init; } = true;
    public bool FlipPositionY { get; init; } = false;
    public bool UseDemoteToHelperInvocation { get; init; } = false;
    public bool UseScalarBlockLayout { get; init; } = false;
    public bool SupportsStorageBufferUpdateAfterBind { get; init; } = false;
    public bool SupportsBufferDeviceAddress { get; init; } = false;
    public uint MaxPushConstantsSize { get; init; } = 0u;
    public uint TargetSpirVVersion => MaxSpirVVersion;

    public bool Equals(VulkanShaderTargetProfile other) =>
        TargetApiVersion == other.TargetApiVersion &&
        MaxSpirVVersion == other.MaxSpirVVersion &&
        SupportsBindlessTextures == other.SupportsBindlessTextures &&
        SupportsClipControlZeroToOne == other.SupportsClipControlZeroToOne &&
        SupportsGeometryShader == other.SupportsGeometryShader &&
        SupportsTessellationShader == other.SupportsTessellationShader &&
        SupportsFragmentStoresAndAtomics == other.SupportsFragmentStoresAndAtomics &&
        SupportsImageCubeArray == other.SupportsImageCubeArray &&
        SupportsShaderOutputLayer == other.SupportsShaderOutputLayer &&
        SupportsShaderOutputViewportIndex == other.SupportsShaderOutputViewportIndex &&
        MaxBoundDescriptorSets == other.MaxBoundDescriptorSets &&
        SupportsNegativeViewportHeight == other.SupportsNegativeViewportHeight &&
        SupportsImageGatherExtended == other.SupportsImageGatherExtended &&
        SupportsClipDistance == other.SupportsClipDistance &&
        SupportsCullDistance == other.SupportsCullDistance &&
        SupportsSampleRateShading == other.SupportsSampleRateShading &&
        SupportsMultiViewport == other.SupportsMultiViewport &&
        SupportsStorageImageReadWithoutFormat == other.SupportsStorageImageReadWithoutFormat &&
        SupportsStorageImageWriteWithoutFormat == other.SupportsStorageImageWriteWithoutFormat &&
        SupportsImageViewFormatSwizzle == other.SupportsImageViewFormatSwizzle &&
        SupportsMutableComparisonSamplers == other.SupportsMutableComparisonSamplers &&
        SupportsPointPolygons == other.SupportsPointPolygons &&
        SupportsImageViewFormatReinterpretation == other.SupportsImageViewFormatReinterpretation &&
        FlipPositionY == other.FlipPositionY &&
        UseDemoteToHelperInvocation == other.UseDemoteToHelperInvocation &&
        UseScalarBlockLayout == other.UseScalarBlockLayout &&
        SupportsStorageBufferUpdateAfterBind == other.SupportsStorageBufferUpdateAfterBind &&
        SupportsBufferDeviceAddress == other.SupportsBufferDeviceAddress &&
        MaxPushConstantsSize == other.MaxPushConstantsSize;

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(TargetApiVersion);
        hash.Add(MaxSpirVVersion);
        hash.Add(SupportsBindlessTextures);
        hash.Add(SupportsClipControlZeroToOne);
        hash.Add(SupportsGeometryShader);
        hash.Add(SupportsTessellationShader);
        hash.Add(SupportsFragmentStoresAndAtomics);
        hash.Add(SupportsImageCubeArray);
        hash.Add(SupportsShaderOutputLayer);
        hash.Add(SupportsShaderOutputViewportIndex);
        hash.Add(MaxBoundDescriptorSets);
        hash.Add(SupportsNegativeViewportHeight);
        hash.Add(SupportsImageGatherExtended);
        hash.Add(SupportsClipDistance);
        hash.Add(SupportsCullDistance);
        hash.Add(SupportsSampleRateShading);
        hash.Add(SupportsMultiViewport);
        hash.Add(SupportsStorageImageReadWithoutFormat);
        hash.Add(SupportsStorageImageWriteWithoutFormat);
        hash.Add(SupportsImageViewFormatSwizzle);
        hash.Add(SupportsMutableComparisonSamplers);
        hash.Add(SupportsPointPolygons);
        hash.Add(SupportsImageViewFormatReinterpretation);
        hash.Add(FlipPositionY);
        hash.Add(UseDemoteToHelperInvocation);
        hash.Add(UseScalarBlockLayout);
        hash.Add(SupportsStorageBufferUpdateAfterBind);
        hash.Add(SupportsBufferDeviceAddress);
        hash.Add(MaxPushConstantsSize);
        return hash.ToHashCode();
    }

    internal static VulkanShaderTargetProfile DefaultVulkan11 => new(
        TargetApiVersion: VulkanApi.VK_API_VERSION_1_1,
        MaxSpirVVersion: SpirVConstants.Version13,
        SupportsBindlessTextures: false,
        SupportsClipControlZeroToOne: true,
        SupportsGeometryShader: false,
        SupportsTessellationShader: false,
        SupportsFragmentStoresAndAtomics: false,
        SupportsImageCubeArray: true,
        SupportsShaderOutputLayer: false);

    internal static VulkanShaderTargetProfile FromCapabilities(VulkanContextCapabilities caps, bool supportsImageCubeArray)
    {
        uint api13 = VulkanApi.MakeApiVersion(0, 1, 3, 0);
        uint api14 = VulkanApi.MakeApiVersion(0, 1, 4, 0);
        uint effectiveApi = caps.EffectiveApiVersion != 0u
            ? caps.EffectiveApiVersion
            : VulkanApi.MakeApiVersion(0, (uint)Math.Max(0, caps.ApiMajor), (uint)Math.Max(0, caps.ApiMinor), (uint)Math.Max(0, caps.ApiPatch));
        uint targetApi = effectiveApi >= api14
            ? api14
            : effectiveApi >= api13
                ? api13
                : effectiveApi >= VulkanApi.VK_API_VERSION_1_2
                    ? VulkanApi.VK_API_VERSION_1_2
                    : VulkanApi.VK_API_VERSION_1_1;
        uint defaultMaxSpirV = targetApi >= api13
            ? SpirVConstants.Version16
            : targetApi >= VulkanApi.VK_API_VERSION_1_2
                ? SpirVConstants.Version15
                : SpirVConstants.Version13;
        uint maxSpirV = caps.MaxSpirVVersion != 0u
            ? Math.Min(caps.MaxSpirVVersion, SpirVConstants.Version16)
            : defaultMaxSpirV;

        return new VulkanShaderTargetProfile(
            TargetApiVersion: targetApi,
            MaxSpirVVersion: maxSpirV,
            SupportsBindlessTextures: caps.BindlessTextures,
            SupportsClipControlZeroToOne: true,
            SupportsGeometryShader: caps.SupportsGeometryShader,
            SupportsTessellationShader: caps.SupportsTessellationShader,
            SupportsFragmentStoresAndAtomics: caps.SupportsFragmentStoresAndAtomics,
            SupportsImageCubeArray: supportsImageCubeArray,
            SupportsShaderOutputLayer: caps.SupportsShaderOutputLayer)
        {
            SupportsShaderOutputViewportIndex = caps.SupportsShaderOutputViewportIndex,
            MaxBoundDescriptorSets = caps.MaxBoundDescriptorSets,
            SupportsNegativeViewportHeight = caps.SupportsNegativeViewportHeight,
            SupportsImageGatherExtended = caps.SupportsShaderImageGatherExtended,
            SupportsClipDistance = caps.SupportsClipDistance,
            SupportsCullDistance = caps.SupportsCullDistance,
            SupportsSampleRateShading = caps.SupportsSampleRateShading,
            SupportsMultiViewport = caps.SupportsMultiViewport,
            SupportsStorageImageReadWithoutFormat = caps.SupportsStorageImageReadWithoutFormat,
            SupportsStorageImageWriteWithoutFormat = caps.SupportsStorageImageWriteWithoutFormat,
            SupportsImageViewFormatSwizzle = caps.SupportsImageViewFormatSwizzle,
            SupportsMutableComparisonSamplers = caps.SupportsMutableComparisonSamplers,
            SupportsPointPolygons = caps.SupportsPointPolygons,
            SupportsImageViewFormatReinterpretation = caps.SupportsImageViewFormatReinterpretation,
            UseDemoteToHelperInvocation = caps.SupportsDemoteToHelperInvocation,
            UseScalarBlockLayout = caps.SupportsScalarBlockLayout,
            SupportsStorageBufferUpdateAfterBind = caps.SupportsStorageBufferUpdateAfterBind,
            SupportsBufferDeviceAddress = caps.SupportsBufferDeviceAddress,
            MaxPushConstantsSize = caps.MaxPushConstantsSize
        };
    }

    internal string GlslangTargetEnv =>
        TargetApiVersion >= VulkanApi.MakeApiVersion(0, 1, 4, 0) ? "vulkan1.4" :
        TargetApiVersion >= VulkanApi.MakeApiVersion(0, 1, 3, 0) ? "vulkan1.3" :
        TargetApiVersion >= VulkanApi.VK_API_VERSION_1_2 ? "vulkan1.2" : "vulkan1.1";
}

internal readonly record struct VulkanResolvedShader(
    byte[] SpirV,
    PreviewShaderIrFormat SourceFormat,
    bool WasTranslated,
    bool FromCache)
{
    private readonly VulkanShaderOrigin? _origin;

    public VulkanShaderOrigin Origin
    {
        get => _origin ?? VulkanShaderFormatDetector.ClassifyOrigin(SourceFormat);
        init => _origin = value;
    }

    public bool IsDirect3D => Origin == VulkanShaderOrigin.Direct3D;
}

/// <summary>
/// Deterministic off-frame shader format detector and SPIR-V translation cache for Vulkan.
/// Valid SPIR-V payloads pass straight through with zero conversion.
/// DXBC translates deterministically via the built-in pure-C# SM4/SM5 translator (with optional
/// external vkd3d-compiler fallback for unsupported opcodes when present on PATH).
/// GLSL translates via glslang / glslangValidator when present.
/// Cache is keyed by source SHA-256, format, stage, entry point, target Vulkan environment, and
/// relevant device capabilities with zero artificial entry-count caps.
/// </summary>
internal sealed class VulkanShaderTranslator
{
    internal const string GlslTranslatorVersion = "glsl-spirv-v1";
    private const string BuiltInDxbcToolFingerprint = "builtin";

    private readonly SingleFlightCache<ShaderTranslationCacheKey, byte[]> _localCache = new();
    private readonly IShaderArtifactShareHub _artifactHub;
    private readonly Func<byte[], PreviewShaderIrFormat, ShaderPreviewProgramKind, VulkanShaderTargetProfile, byte[]>? _customCompile;
    private readonly VulkanShaderTargetProfile _defaultProfile;
    private readonly ShaderContentDigest _defaultStandardCapDigest;
    private readonly ShaderContentDigest _defaultDxilCapDigest;
    private readonly bool _defaultDxilDynamicIndexing;
    private readonly bool _defaultDxilTypedBuffers;
    private long _nativeSpirVCount;
    private long _translationCount;
    private long _cacheHitCount;
    private long _diskHitCount;
    private long _inFlightCoalescedCount;

    internal IShaderArtifactShareHub ArtifactShareHub => _artifactHub;
    public bool ValidateWithExternalSpirVVal { get; init; }
    internal long NativeSpirVCount => Interlocked.Read(ref _nativeSpirVCount);
    internal long TranslationCount => Interlocked.Read(ref _translationCount);
    internal long CacheHitCount => Interlocked.Read(ref _cacheHitCount);
    internal long DiskHitCount => Interlocked.Read(ref _diskHitCount);
    internal long InFlightCoalescedCount => Interlocked.Read(ref _inFlightCoalescedCount);
    internal int CacheEntryCount => _localCache.Count;

    internal void ResetCounters()
    {
        Interlocked.Exchange(ref _nativeSpirVCount, 0);
        Interlocked.Exchange(ref _translationCount, 0);
        Interlocked.Exchange(ref _cacheHitCount, 0);
        Interlocked.Exchange(ref _diskHitCount, 0);
        Interlocked.Exchange(ref _inFlightCoalescedCount, 0);
    }

    internal void ClearCache() => _localCache.Clear();

    internal VulkanShaderTranslator(VulkanShaderTargetProfile defaultProfile, IShaderArtifactShareHub? artifactHub = null)
    {
        _defaultProfile = defaultProfile;
        _artifactHub = artifactHub ?? ShaderArtifactShareHub.Default;
        _defaultStandardCapDigest = VulkanShaderArtifactCache.ComputeVulkanCapabilityDigest(defaultProfile);
        var dxilOptions = DxilToSpirVTranslator.DefaultOptionsForProfile(defaultProfile);
        _defaultDxilDynamicIndexing = dxilOptions.EnableDynamicDescriptorIndexing;
        _defaultDxilTypedBuffers = dxilOptions.EnableTypedBuffers;
        _defaultDxilCapDigest = VulkanShaderArtifactCache.ComputeVulkanCapabilityDigest(
            defaultProfile, _defaultDxilDynamicIndexing, _defaultDxilTypedBuffers);
    }

    internal VulkanShaderTranslator(
        Func<byte[], PreviewShaderIrFormat, ShaderPreviewProgramKind, byte[]>? compile = null,
        VulkanShaderTargetProfile? defaultProfile = null,
        IShaderArtifactShareHub? artifactHub = null)
    {
        _defaultProfile = defaultProfile ?? VulkanShaderTargetProfile.DefaultVulkan11;
        _artifactHub = artifactHub ?? ShaderArtifactShareHub.Default;
        _defaultStandardCapDigest = VulkanShaderArtifactCache.ComputeVulkanCapabilityDigest(_defaultProfile);
        var dxilOptions = DxilToSpirVTranslator.DefaultOptionsForProfile(_defaultProfile);
        _defaultDxilDynamicIndexing = dxilOptions.EnableDynamicDescriptorIndexing;
        _defaultDxilTypedBuffers = dxilOptions.EnableTypedBuffers;
        _defaultDxilCapDigest = VulkanShaderArtifactCache.ComputeVulkanCapabilityDigest(
            _defaultProfile, _defaultDxilDynamicIndexing, _defaultDxilTypedBuffers);
        if (compile != null)
        {
            _customCompile = (src, fmt, stage, _) => compile(src, fmt, stage);
        }
    }

    internal VulkanShaderTranslator(
        Func<byte[], PreviewShaderIrFormat, ShaderPreviewProgramKind, VulkanShaderTargetProfile, byte[]> compile,
        VulkanShaderTargetProfile? defaultProfile = null,
        IShaderArtifactShareHub? artifactHub = null)
    {
        ArgumentNullException.ThrowIfNull(compile);
        _customCompile = compile;
        _defaultProfile = defaultProfile ?? VulkanShaderTargetProfile.DefaultVulkan11;
        _artifactHub = artifactHub ?? ShaderArtifactShareHub.Default;
        _defaultStandardCapDigest = VulkanShaderArtifactCache.ComputeVulkanCapabilityDigest(_defaultProfile);
        var dxilOptions = DxilToSpirVTranslator.DefaultOptionsForProfile(_defaultProfile);
        _defaultDxilDynamicIndexing = dxilOptions.EnableDynamicDescriptorIndexing;
        _defaultDxilTypedBuffers = dxilOptions.EnableTypedBuffers;
        _defaultDxilCapDigest = VulkanShaderArtifactCache.ComputeVulkanCapabilityDigest(
            _defaultProfile, _defaultDxilDynamicIndexing, _defaultDxilTypedBuffers);
    }

    internal byte[] Resolve(
        byte[] source,
        PreviewShaderIrFormat? declared,
        ShaderPreviewProgramKind stage,
        string entry) =>
        ResolveStage(source, declared, stage, entry, _defaultProfile).SpirV;

    internal byte[] Resolve(
        byte[] source,
        PreviewShaderIrFormat? declared,
        ShaderPreviewProgramKind stage,
        string entry,
        VulkanShaderTargetProfile targetProfile) =>
        ResolveStage(source, declared, stage, entry, targetProfile).SpirV;

    internal VulkanResolvedShader ResolveStage(
        byte[] source,
        PreviewShaderIrFormat? declared,
        ShaderPreviewProgramKind stage,
        string entry,
        VulkanShaderTargetProfile? targetProfileOverride = null) =>
        ResolveStage(source, declared, stage, entry, targetProfileOverride, isEngineSpirV: false);

    internal VulkanResolvedShader ResolveStage(
        byte[] source,
        PreviewShaderIrFormat? declared,
        ShaderPreviewProgramKind stage,
        string entry,
        VulkanShaderTargetProfile? targetProfileOverride,
        bool isEngineSpirV)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(entry);
        if (source.Length == 0)
        {
            throw new InvalidDataException($"Empty Vulkan shader payload for {stage}.");
        }

        var profile = targetProfileOverride ?? _defaultProfile;
        var format = Detect(source);
        if (declared.HasValue && declared.Value != format)
        {
            throw new InvalidDataException($"Declared {declared.Value} shader contains {format} data.");
        }

        var origin = VulkanShaderFormatDetector.ClassifyOrigin(format, isEngineSpirV);
        var sourceDigest = ShaderContentDigest.Compute(source);
        if (format == PreviewShaderIrFormat.SpirV)
        {
            var validation = VulkanShaderArtifactCache.GetOrValidateSpirV(_artifactHub, source, sourceDigest);
            ValidateSpirVMetadata(in validation, stage, entry, profile.MaxSpirVVersion);
            RunExternalSpirVValIfEnabled(source, stage, profile, sourceDigest);
            Interlocked.Increment(ref _nativeSpirVCount);
            return new VulkanResolvedShader(source, PreviewShaderIrFormat.SpirV, WasTranslated: false, FromCache: false)
            {
                Origin = origin
            };
        }

        if (entry != "main")
        {
            throw new NotSupportedException($"Translated Vulkan {format} stages require the 'main' entry point (requested '{entry}').");
        }

        bool enableDynamicDescriptorIndexing = false;
        bool enableTypedBuffers = false;
        string translatorVersion;
        string externalToolFingerprint = string.Empty;
        string? resolvedExternalToolPath = null;
        ShaderPipelineStage telemetryStage;

        if (format == PreviewShaderIrFormat.Dxil)
        {
            var dxilOptions = DxilToSpirVTranslator.DefaultOptionsForProfile(profile);
            enableDynamicDescriptorIndexing = dxilOptions.EnableDynamicDescriptorIndexing;
            enableTypedBuffers = dxilOptions.EnableTypedBuffers;
            translatorVersion = DxilToSpirVTranslator.TranslatorVersion;
            telemetryStage = ShaderPipelineStage.DxilToSpirV;
        }
        else if (format == PreviewShaderIrFormat.Dxbc)
        {
            translatorVersion = VulkanDxbcToSpirVTranslator.TranslatorVersion;
            telemetryStage = ShaderPipelineStage.DxbcToSpirV;
            if (_customCompile == null)
            {
                externalToolFingerprint = BuiltInDxbcToolFingerprint;
            }
        }
        else
        {
            translatorVersion = GlslTranslatorVersion;
            telemetryStage = ShaderPipelineStage.ShaderCompilation;
            if (_customCompile == null &&
                (VulkanExternalShaderCompiler.TryFindExecutable("glslang", out string? glslCompiler) ||
                 VulkanExternalShaderCompiler.TryFindExecutable("glslangValidator", out glslCompiler)))
            {
                resolvedExternalToolPath = glslCompiler;
                externalToolFingerprint = VulkanExternalShaderCompiler.GetToolFingerprint(glslCompiler);
            }
        }

        bool isDefaultProfile = !targetProfileOverride.HasValue || profile.Equals(_defaultProfile);
        ShaderContentDigest effectiveCapabilityDigest = isDefaultProfile
            && enableDynamicDescriptorIndexing == _defaultDxilDynamicIndexing
            && enableTypedBuffers == _defaultDxilTypedBuffers
            && format == PreviewShaderIrFormat.Dxil
                ? _defaultDxilCapDigest
                : (isDefaultProfile && !enableDynamicDescriptorIndexing && !enableTypedBuffers
                    ? _defaultStandardCapDigest
                    : VulkanShaderArtifactCache.ComputeVulkanCapabilityDigest(
                        profile,
                        enableDynamicDescriptorIndexing: enableDynamicDescriptorIndexing,
                        enableTypedBuffers: enableTypedBuffers));

        var key = new ShaderTranslationCacheKey(
            SourceDigest: sourceDigest,
            SourceFormat: (int)format,
            Stage: (int)stage,
            EntryPoint: entry,
            SpecializationMode: ShaderTranslationSpecializationMode.Standard,
            Bindless: profile.SupportsBindlessTextures,
            EnableDynamicDescriptorIndexing: enableDynamicDescriptorIndexing,
            EnableTypedBuffers: enableTypedBuffers,
            EffectiveCapabilityDigest: effectiveCapabilityDigest,
            TranslatorVersion: translatorVersion,
            ExternalToolFingerprint: externalToolFingerprint,
            CodeFingerprint: _artifactHub.CodeFingerprint);

        if (_localCache.TryGet(key, out byte[]? cached))
        {
            Interlocked.Increment(ref _cacheHitCount);
            return new VulkanResolvedShader(cached, format, WasTranslated: true, FromCache: true) { Origin = origin };
        }

        bool hubDiskHit = false;
        bool hubCoalesced = false;
        byte[] stored;
        bool localHit;
        bool localCoalesced;

        try
        {
            stored = _localCache.GetOrAdd(
                key,
                k =>
                {
                    if (_customCompile != null)
                    {
                        DxbcProgram? customDxbc = null;
                        if (format == PreviewShaderIrFormat.Dxbc)
                        {
                            customDxbc = DxbcProgramCache.GetOrParse(_artifactHub, source, sourceDigest);
                            if (customDxbc.Stage != (DxbcShaderStage)stage)
                            {
                                throw new InvalidDataException($"DXBC shader stage ({customDxbc.Stage}) does not match requested Vulkan stage ({stage}).");
                            }
                        }
                        else if (format == PreviewShaderIrFormat.Dxil)
                        {
                            var customDxil = VulkanShaderArtifactCache.GetOrParseDxil(_artifactHub, source, allowNonRasterStages: false, sourceDigest);
                            if (customDxil.Reflection.Stage != (DxbcShaderStage)stage)
                            {
                                throw new InvalidDataException($"DXIL shader stage ({customDxil.Reflection.Stage}) does not match requested Vulkan stage ({stage}).");
                            }
                        }

                        byte[] customCompiled = TranslateCustom(source, format, stage, customDxbc, profile);
                        ValidateSpirV(customCompiled, stage, entry, profile.MaxSpirVVersion);
                        RunExternalSpirVValIfEnabled(customCompiled, stage, profile);
                        return customCompiled;
                    }

                    // Validate source container stage before consulting or writing the shared disk cache.
                    DxbcProgram? dxbc = null;
                    DxilProgram? dxil = null;
                    if (format == PreviewShaderIrFormat.Dxbc)
                    {
                        dxbc = DxbcProgramCache.GetOrParse(_artifactHub, source, sourceDigest);
                        if (dxbc.Stage != (DxbcShaderStage)stage)
                        {
                            throw new InvalidDataException($"DXBC shader stage ({dxbc.Stage}) does not match requested Vulkan stage ({stage}).");
                        }
                    }
                    else if (format == PreviewShaderIrFormat.Dxil)
                    {
                        dxil = VulkanShaderArtifactCache.GetOrParseDxil(_artifactHub, source, allowNonRasterStages: false, sourceDigest).Program;
                        if (dxil.Reflection.Stage != (DxbcShaderStage)stage)
                        {
                            throw new InvalidDataException($"DXIL shader stage ({dxil.Reflection.Stage}) does not match requested Vulkan stage ({stage}).");
                        }
                    }

                    ShaderCacheInvalidationStamp stamp = CreateTranslationStamp(k);

                    ImmutableArray<byte> immutable = _artifactHub.GetOrTranslateSpirV(
                        k,
                        stamp,
                        telemetryStage,
                        () =>
                        {
                            byte[] produced = TranslateBuiltInOrExternal(source, format, stage, dxbc, dxil, profile, resolvedExternalToolPath);
                            ValidateSpirV(produced, stage, entry, profile.MaxSpirVVersion);
                            RunExternalSpirVValIfEnabled(produced, stage, profile);
                            return produced;
                        },
                        bytes => TryValidateSpirVForCache(bytes, stage, entry, profile.MaxSpirVVersion),
                        out _,
                        out hubDiskHit,
                        out hubCoalesced);

                    return immutable.AsSpan().ToArray();
                },
                out localHit,
                out localCoalesced);
        }
        catch (BuiltInDxbcUnsupportedException ex) when (format == PreviewShaderIrFormat.Dxbc && _customCompile == null)
        {
            if (!VulkanExternalShaderCompiler.TryFindExecutable("vkd3d-compiler", out string? vkd3dPath) ||
                string.IsNullOrEmpty(vkd3dPath))
            {
                throw new NotSupportedException(
                    $"Built-in DXBC-to-SPIR-V translation failed ({ex.Reason.Message}) and no external vkd3d-compiler was found on PATH.",
                    ex.Reason);
            }

            string resolvedVkd3dPath = vkd3dPath;
            string vkd3dFingerprint = VulkanExternalShaderCompiler.GetToolFingerprint(resolvedVkd3dPath);
            var fallbackKey = key with { ExternalToolFingerprint = vkd3dFingerprint };
            if (_localCache.TryGet(fallbackKey, out byte[]? fallbackCached))
            {
                Interlocked.Increment(ref _cacheHitCount);
                return new VulkanResolvedShader(fallbackCached, format, WasTranslated: true, FromCache: true) { Origin = origin };
            }

            hubDiskHit = false;
            hubCoalesced = false;
            stored = _localCache.GetOrAdd(
                fallbackKey,
                fk =>
                {
                    DxbcProgram fallbackDxbc = DxbcProgramCache.GetOrParse(_artifactHub, source, sourceDigest);
                    ShaderCacheInvalidationStamp fallbackStamp = CreateTranslationStamp(fk);

                    ImmutableArray<byte> immutable = _artifactHub.GetOrTranslateSpirV(
                        fk,
                        fallbackStamp,
                        telemetryStage,
                        () =>
                        {
                            byte[] compiled = VulkanExternalShaderCompiler.CompileExternal(source, format, stage, profile, resolvedVkd3dPath);
                            VulkanExternalShaderCompiler.MapDxbcRegisters(compiled, fallbackDxbc);
                            ValidateSpirV(compiled, stage, entry, profile.MaxSpirVVersion);
                            RunExternalSpirVValIfEnabled(compiled, stage, profile);
                            return compiled;
                        },
                        bytes => TryValidateSpirVForCache(bytes, stage, entry, profile.MaxSpirVVersion),
                        out _,
                        out hubDiskHit,
                        out hubCoalesced);

                    return immutable.AsSpan().ToArray();
                },
                out localHit,
                out localCoalesced);
        }

        if (localHit)
        {
            Interlocked.Increment(ref _cacheHitCount);
            return new VulkanResolvedShader(stored, format, WasTranslated: true, FromCache: true) { Origin = origin };
        }

        if (localCoalesced || hubCoalesced)
        {
            Interlocked.Increment(ref _inFlightCoalescedCount);
        }
        if (hubDiskHit)
        {
            Interlocked.Increment(ref _diskHitCount);
        }

        Interlocked.Increment(ref _translationCount);
        return new VulkanResolvedShader(stored, format, WasTranslated: true, FromCache: false) { Origin = origin };
    }

    internal static PreviewShaderIrFormat Detect(ReadOnlySpan<byte> source) =>
        VulkanShaderFormatDetector.Detect(source);

    internal static void ValidateSpirVMetadata(
        in SpirVValidationResult validation,
        ShaderPreviewProgramKind stage,
        string entryPoint,
        uint maxSpirVVersion)
    {
        if (validation.Version > maxSpirVVersion)
        {
            throw new InvalidDataException($"SPIR-V version 0x{validation.Version:X8} exceeds maximum supported version 0x{maxSpirVVersion:X8}.");
        }

        uint expectedExecModel = MapExecutionModel(stage);
        bool foundNameMatch = false;
        var entryPoints = validation.EntryPoints;
        for (int i = 0; i < entryPoints.Count; i++)
        {
            var ep = entryPoints[i];
            bool nameOk = ep.Name.Equals(entryPoint, StringComparison.Ordinal);
            bool modelOk = ep.ExecutionModel == expectedExecModel;
            if (nameOk && modelOk)
            {
                return;
            }
            if (nameOk)
            {
                foundNameMatch = true;
            }
        }

        throw new InvalidDataException(
            foundNameMatch
                ? $"SPIR-V entry point '{entryPoint}' does not match requested execution model {expectedExecModel}."
                : $"SPIR-V entry point '{entryPoint}' for execution model {expectedExecModel} was not found.");
    }

    internal static bool TryValidateSpirVForCache(
        ReadOnlySpan<byte> spirv,
        ShaderPreviewProgramKind stage,
        string entryPoint,
        uint maxSpirVVersion)
    {
        try
        {
            ValidateSpirV(spirv, stage, entryPoint, maxSpirVVersion);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or FormatException or ArgumentException)
        {
            Logger.Warning($"Cached SPIR-V failed validation and will be re-translated: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            return false;
        }
    }

    internal SpirVExternalValidationOutcome ValidateWithExternalSpirVValIfAvailable(
        ReadOnlySpan<byte> spirv,
        string targetEnv,
        ShaderContentDigest digest = default) =>
        VulkanShaderArtifactCache.GetOrValidateWithSpirVVal(_artifactHub, spirv, targetEnv, digest);

    private void RunExternalSpirVValIfEnabled(
        ReadOnlySpan<byte> spirv,
        ShaderPreviewProgramKind stage,
        VulkanShaderTargetProfile profile,
        ShaderContentDigest digest = default)
    {
        if (!ValidateWithExternalSpirVVal)
        {
            return;
        }

        string targetEnv = profile.GlslangTargetEnv;
        SpirVExternalValidationOutcome outcome = VulkanShaderArtifactCache.GetOrValidateWithSpirVVal(_artifactHub, spirv, targetEnv, digest);
        if (!outcome.ToolAvailable)
        {
            Logger.Warning($"Optional spirv-val validation requested for {stage} ({targetEnv}), but spirv-val was not found.");
            return;
        }
        if (!outcome.IsValid)
        {
            throw new InvalidDataException($"spirv-val validation failed for {stage} ({targetEnv}): {outcome.Diagnostics}");
        }
    }

    internal static void ValidateSpirV(ReadOnlySpan<byte> spirv, ShaderPreviewProgramKind stage, string entryPoint, uint maxSpirVVersion)
    {
        uint expectedExecModel = MapExecutionModel(stage);

        SpirVBinaryValidator.Validate(
            spirv,
            new SpirVValidationOptions(
                MaxSpirVVersion: maxSpirVVersion,
                ExpectedExecutionModel: expectedExecModel,
                ExpectedEntryPoint: entryPoint,
                RequireStrictStringTermination: true));
    }

    private static uint MapExecutionModel(ShaderPreviewProgramKind stage) => stage switch
    {
        ShaderPreviewProgramKind.Vertex => SpirVExecutionModel.Vertex,
        ShaderPreviewProgramKind.Hull => SpirVExecutionModel.TessellationControl,
        ShaderPreviewProgramKind.Domain => SpirVExecutionModel.TessellationEvaluation,
        ShaderPreviewProgramKind.Geometry => SpirVExecutionModel.Geometry,
        ShaderPreviewProgramKind.Pixel => SpirVExecutionModel.Fragment,
        ShaderPreviewProgramKind.Compute => SpirVExecutionModel.GLCompute,
        _ => throw new NotSupportedException($"Unsupported SPIR-V shader stage {stage}.")
    };

    internal static void MapDxbcRegisters(byte[] module, DxbcProgram program) =>
        VulkanExternalShaderCompiler.MapDxbcRegisters(module, program);

    internal static IReadOnlyList<PreviewSpecializationConstantMetadata> ReflectSpecializationConstants(ReadOnlySpan<byte> spirvBytes) =>
        VulkanShaderSpecialization.ReflectSpecializationConstants(spirvBytes);

    internal static VulkanPackedSpecialization ResolveSpecialization(
        IReadOnlyList<PreviewSpecializationConstantMetadata> declared,
        IReadOnlyList<PreviewSpecializationConstantOverride>? overrides,
        ShaderPreviewProgramKind stage) =>
        VulkanShaderSpecialization.ResolveSpecialization(declared, overrides, stage);

    private byte[] TranslateCustom(
        byte[] source,
        PreviewShaderIrFormat format,
        ShaderPreviewProgramKind stage,
        DxbcProgram? dxbc,
        VulkanShaderTargetProfile profile)
    {
        byte[] compiled = _customCompile!(source, format, stage, profile);
        if (compiled.Length < SpirVConstants.HeaderByteSize || compiled.Length % 4 != 0 || !compiled.AsSpan().StartsWith("\x03\x02#\x07"u8))
        {
            throw new InvalidDataException("Shader compiler did not produce a SPIR-V module.");
        }
        if (dxbc != null)
        {
            VulkanExternalShaderCompiler.MapDxbcRegisters(compiled, dxbc);
        }
        return compiled;
    }

    private ShaderCacheInvalidationStamp CreateTranslationStamp(ShaderTranslationCacheKey key)
    {
        ShaderContentDigest configDigest;
        using (var builder = ShaderDigestBuilder.Create())
        {
            builder.AppendInt32((int)key.SpecializationMode);
            builder.AppendBool(key.Bindless);
            builder.AppendBool(key.EnableDynamicDescriptorIndexing);
            builder.AppendBool(key.EnableTypedBuffers);
            builder.AppendDigest(key.EffectiveCapabilityDigest);
            configDigest = builder.Finish();
        }

        return ShaderCacheInvalidationStamp.Create(
            translatorVersion: key.TranslatorVersion,
            backendKind: ShaderCacheBackendKind.Vulkan,
            configurationFingerprint: configDigest,
            capabilityFingerprint: key.EffectiveCapabilityDigest,
            hardwareFingerprint: ShaderContentDigest.Zero,
            externalToolFingerprint: key.ExternalToolFingerprint,
            codeFingerprintOverride: _artifactHub.CodeFingerprint);
    }

    private sealed class BuiltInDxbcUnsupportedException(NotSupportedException reason)
        : Exception(reason.Message, reason)
    {
        internal NotSupportedException Reason { get; } = reason;
    }

    private static byte[] TranslateBuiltInOrExternal(
        byte[] source,
        PreviewShaderIrFormat format,
        ShaderPreviewProgramKind stage,
        DxbcProgram? dxbc,
        DxilProgram? dxil,
        VulkanShaderTargetProfile profile,
        string? resolvedExternalToolPath)
    {
        if (format == PreviewShaderIrFormat.Dxil)
        {
            var dxilOptions = DxilToSpirVTranslator.DefaultOptionsForProfile(profile);
            return DxilToSpirVTranslator.Translate(dxil!, profile, dxilOptions);
        }

        if (format == PreviewShaderIrFormat.Dxbc)
        {
            try
            {
                return VulkanDxbcToSpirVTranslator.Translate(dxbc!, profile);
            }
            catch (NotSupportedException builtInEx)
            {
                throw new BuiltInDxbcUnsupportedException(builtInEx);
            }
        }

        if (string.IsNullOrEmpty(resolvedExternalToolPath))
        {
            throw new NotSupportedException($"Vulkan {format} translation requires an executable glslang or glslangValidator on PATH.");
        }
        return VulkanExternalShaderCompiler.CompileExternal(source, format, stage, profile, resolvedExternalToolPath);
    }
}
