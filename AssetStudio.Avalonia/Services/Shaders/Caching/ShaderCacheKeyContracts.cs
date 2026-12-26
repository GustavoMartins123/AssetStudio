using System;

namespace AssetStudio.Avalonia.Services.Shaders.Caching;

internal enum ShaderCacheBackendKind
{
    Unknown = 0,
    D3D11 = 1,
    Vulkan = 2,
    OpenGl = 3,
    CpuFallback = 4
}

internal enum ShaderTranslationSpecializationMode
{
    Standard = 0,
    FallbackMdi = 1
}

/// <summary>
/// Deterministic build/schema fingerprint used to invalidate cached artifacts when
/// translator or cache-serialization code changes.
/// </summary>
internal static class ShaderCacheCodeFingerprint
{
    internal const uint CacheSchemaVersion = 2u;

    internal static string Current { get; } = ComputeDefaultFingerprint();

    internal static string Resolve(string? overrideFingerprint) =>
        string.IsNullOrWhiteSpace(overrideFingerprint) ? Current : overrideFingerprint;

    private static string ComputeDefaultFingerprint()
    {
        Guid avaloniaMvid = typeof(ShaderCacheCodeFingerprint).Assembly.ManifestModule.ModuleVersionId;
        Guid utilityMvid = typeof(global::AssetStudio.LegacyShaderPreview).Assembly.ManifestModule.ModuleVersionId;
        Guid coreMvid = typeof(global::AssetStudio.Shader).Assembly.ManifestModule.ModuleVersionId;
        return $"avalonia:{avaloniaMvid:N}:utility:{utilityMvid:N}:core:{coreMvid:N}:schema:{CacheSchemaVersion}";
    }
}

internal readonly record struct ShaderCacheHardwareFingerprint(
    uint VendorId,
    uint DeviceId,
    uint DriverVersion,
    string DriverInfo,
    string PipelineCacheUuid,
    string DeviceName)
{
    public string DriverInfo { get; init; } = DriverInfo ?? string.Empty;
    public string PipelineCacheUuid { get; init; } = PipelineCacheUuid ?? string.Empty;
    public string DeviceName { get; init; } = DeviceName ?? string.Empty;

    internal static ShaderCacheHardwareFingerprint Empty =>
        new(0u, 0u, 0u, string.Empty, string.Empty, string.Empty);

    internal ShaderContentDigest ComputeDigest()
    {
        using var builder = ShaderDigestBuilder.Create();
        builder.AppendUInt32(VendorId);
        builder.AppendUInt32(DeviceId);
        builder.AppendUInt32(DriverVersion);
        builder.AppendUtf8(DriverInfo ?? string.Empty);
        builder.AppendUtf8(PipelineCacheUuid ?? string.Empty);
        builder.AppendUtf8(DeviceName ?? string.Empty);
        return builder.Finish();
    }
}

internal readonly record struct ShaderCacheCapabilityFingerprint(
    uint TargetApiVersion,
    uint MaxSpirVVersion,
    int GlslVersion,
    bool SupportsBindlessTextures,
    bool SupportsClipControlZeroToOne,
    bool FlipClipY,
    bool SupportsGeometryShader,
    bool SupportsTessellationShader,
    bool SupportsFragmentStoresAndAtomics,
    bool SupportsImageCubeArray,
    bool SupportsShaderOutputLayer,
    bool SupportsShaderStorageBuffers,
    bool SupportsComputeShaders,
    bool SupportsVertexLayerOutput,
    bool SupportsTextureQueryLevels,
    ShaderContentDigest TextureLimitsDigest,
    bool EnableDynamicDescriptorIndexing,
    bool EnableTypedBuffers,
    bool AllowNonRasterStages,
    bool SupportsShaderOutputViewportIndex = false,
    uint MaxBoundDescriptorSets = 0u)
{
    internal static ShaderCacheCapabilityFingerprint Empty => default;

    internal ShaderContentDigest ComputeDigest()
    {
        using var builder = ShaderDigestBuilder.Create();
        builder.AppendUInt32(TargetApiVersion);
        builder.AppendUInt32(MaxSpirVVersion);
        builder.AppendInt32(GlslVersion);
        builder.AppendBool(SupportsBindlessTextures);
        builder.AppendBool(SupportsClipControlZeroToOne);
        builder.AppendBool(FlipClipY);
        builder.AppendBool(SupportsGeometryShader);
        builder.AppendBool(SupportsTessellationShader);
        builder.AppendBool(SupportsFragmentStoresAndAtomics);
        builder.AppendBool(SupportsImageCubeArray);
        builder.AppendBool(SupportsShaderOutputLayer);
        builder.AppendBool(SupportsShaderStorageBuffers);
        builder.AppendBool(SupportsComputeShaders);
        builder.AppendBool(SupportsVertexLayerOutput);
        builder.AppendBool(SupportsTextureQueryLevels);
        builder.AppendDigest(TextureLimitsDigest);
        builder.AppendBool(EnableDynamicDescriptorIndexing);
        builder.AppendBool(EnableTypedBuffers);
        builder.AppendBool(AllowNonRasterStages);
        builder.AppendBool(SupportsShaderOutputViewportIndex);
        builder.AppendUInt32(MaxBoundDescriptorSets);
        return builder.Finish();
    }

    internal static ShaderContentDigest ComputeTextureLimitsDigest(
        int pixel,
        int vertex,
        int geometry,
        int hull,
        int domain,
        int combined,
        bool bindless)
    {
        using var builder = ShaderDigestBuilder.Create();
        builder.AppendInt32(pixel);
        builder.AppendInt32(vertex);
        builder.AppendInt32(geometry);
        builder.AppendInt32(hull);
        builder.AppendInt32(domain);
        builder.AppendInt32(combined);
        builder.AppendBool(bindless);
        return builder.Finish();
    }
}

/// <summary>
/// Captures all invalidation dimensions required to detect stale disk-cached shader artifacts.
/// </summary>
internal readonly record struct ShaderCacheInvalidationStamp(
    string CodeFingerprint,
    string TranslatorVersion,
    ShaderCacheBackendKind BackendKind,
    ShaderContentDigest ConfigurationFingerprint,
    ShaderContentDigest CapabilityFingerprint,
    ShaderContentDigest HardwareFingerprint,
    string ExternalToolFingerprint)
{
    public string CodeFingerprint { get; init; } = CodeFingerprint ?? string.Empty;
    public string TranslatorVersion { get; init; } = TranslatorVersion ?? string.Empty;
    public string ExternalToolFingerprint { get; init; } = ExternalToolFingerprint ?? string.Empty;

    internal static ShaderCacheInvalidationStamp Create(
        string translatorVersion,
        ShaderCacheBackendKind backendKind,
        ShaderContentDigest configurationFingerprint,
        ShaderContentDigest capabilityFingerprint,
        ShaderContentDigest hardwareFingerprint,
        string? externalToolFingerprint = null,
        string? codeFingerprintOverride = null) =>
        new(
            CodeFingerprint: ShaderCacheCodeFingerprint.Resolve(codeFingerprintOverride),
            TranslatorVersion: translatorVersion ?? string.Empty,
            BackendKind: backendKind,
            ConfigurationFingerprint: configurationFingerprint,
            CapabilityFingerprint: capabilityFingerprint,
            HardwareFingerprint: hardwareFingerprint,
            ExternalToolFingerprint: externalToolFingerprint ?? string.Empty);

    internal ShaderContentDigest ComputeDigest()
    {
        using var builder = ShaderDigestBuilder.Create();
        builder.AppendUtf8(CodeFingerprint ?? string.Empty);
        builder.AppendUtf8(TranslatorVersion ?? string.Empty);
        builder.AppendInt32((int)BackendKind);
        builder.AppendDigest(ConfigurationFingerprint);
        builder.AppendDigest(CapabilityFingerprint);
        builder.AppendDigest(HardwareFingerprint);
        builder.AppendUtf8(ExternalToolFingerprint ?? string.Empty);
        return builder.Finish();
    }
}

internal readonly record struct ShaderVariantCacheKey(
    ShaderContentDigest ShaderContentDigest,
    ShaderCacheBackendKind BackendKind,
    string TranslatorVersion,
    string ShaderModel,
    string EntryPoint,
    ShaderContentDigest KeywordsDigest,
    ShaderContentDigest DefinesDigest,
    string RenderPipeline,
    string PassName,
    int PassIndex,
    ShaderContentDigest RenderStateDigest,
    ShaderCacheCapabilityFingerprint CapabilityFingerprint,
    ShaderCacheHardwareFingerprint HardwareFingerprint,
    RenderPathKind RenderingPath = RenderPathKind.Unknown,
    int QualityLevel = -1,
    int RendererIndex = -1,
    BuildTarget Platform = BuildTarget.NoTarget,
    bool IsLwrp = false,
    int SupportedLitShaderMode = -1)
{
    public string TranslatorVersion { get; init; } = TranslatorVersion ?? string.Empty;
    public string ShaderModel { get; init; } = ShaderModel ?? string.Empty;
    public string EntryPoint { get; init; } = EntryPoint ?? string.Empty;
    public string RenderPipeline { get; init; } = RenderPipeline ?? string.Empty;
    public string PassName { get; init; } = PassName ?? string.Empty;

    internal ShaderContentDigest ComputeDigest()
    {
        using var builder = ShaderDigestBuilder.Create();
        builder.AppendDigest(ShaderContentDigest);
        builder.AppendInt32((int)BackendKind);
        builder.AppendUtf8(TranslatorVersion ?? string.Empty);
        builder.AppendUtf8(ShaderModel ?? string.Empty);
        builder.AppendUtf8(EntryPoint ?? string.Empty);
        builder.AppendDigest(KeywordsDigest);
        builder.AppendDigest(DefinesDigest);
        builder.AppendUtf8(RenderPipeline ?? string.Empty);
        builder.AppendUtf8(PassName ?? string.Empty);
        builder.AppendInt32(PassIndex);
        builder.AppendDigest(RenderStateDigest);
        builder.AppendDigest(CapabilityFingerprint.ComputeDigest());
        builder.AppendDigest(HardwareFingerprint.ComputeDigest());
        builder.AppendByte((byte)RenderingPath);
        builder.AppendInt32(QualityLevel);
        builder.AppendInt32(RendererIndex);
        builder.AppendInt32((int)Platform);
        builder.AppendBool(IsLwrp);
        builder.AppendInt32(SupportedLitShaderMode);
        return builder.Finish();
    }
}

internal readonly record struct ShaderTranslationCacheKey(
    ShaderContentDigest SourceDigest,
    int SourceFormat,
    int Stage,
    string EntryPoint,
    ShaderTranslationSpecializationMode SpecializationMode,
    bool Bindless,
    bool EnableDynamicDescriptorIndexing,
    bool EnableTypedBuffers,
    ShaderContentDigest EffectiveCapabilityDigest,
    string TranslatorVersion,
    string ExternalToolFingerprint,
    string CodeFingerprint)
{
    public string EntryPoint { get; init; } = EntryPoint ?? string.Empty;
    public string TranslatorVersion { get; init; } = TranslatorVersion ?? string.Empty;
    public string ExternalToolFingerprint { get; init; } = ExternalToolFingerprint ?? string.Empty;
    public string CodeFingerprint { get; init; } = CodeFingerprint ?? string.Empty;

    internal ShaderContentDigest ComputeDigest()
    {
        using var builder = ShaderDigestBuilder.Create();
        builder.AppendDigest(SourceDigest);
        builder.AppendInt32(SourceFormat);
        builder.AppendInt32(Stage);
        builder.AppendUtf8(EntryPoint ?? string.Empty);
        builder.AppendInt32((int)SpecializationMode);
        builder.AppendBool(Bindless);
        builder.AppendBool(EnableDynamicDescriptorIndexing);
        builder.AppendBool(EnableTypedBuffers);
        builder.AppendDigest(EffectiveCapabilityDigest);
        builder.AppendUtf8(TranslatorVersion ?? string.Empty);
        builder.AppendUtf8(ExternalToolFingerprint ?? string.Empty);
        builder.AppendUtf8(CodeFingerprint ?? string.Empty);
        return builder.Finish();
    }
}

internal readonly record struct GlslGraphicsTranslationCacheKey(
    ShaderContentDigest VertexDigest,
    ShaderContentDigest HullDigest,
    ShaderContentDigest DomainDigest,
    ShaderContentDigest GeometryDigest,
    ShaderContentDigest FragmentDigest,
    ShaderContentDigest ProfileDigest,
    bool ForceLayerArrayOutput,
    bool HasAppendBuffer,
    ShaderContentDigest SharedFragmentTexturesDigest,
    string TranslatorVersion,
    string CodeFingerprint)
{
    public string TranslatorVersion { get; init; } = TranslatorVersion ?? string.Empty;
    public string CodeFingerprint { get; init; } = CodeFingerprint ?? string.Empty;

    internal static ShaderContentDigest ComputeSharedTextureSlotsDigest(ReadOnlySpan<(int Slot, int Source, int Layer)> pairs)
    {
        if (pairs.IsEmpty)
        {
            return ShaderContentDigest.Zero;
        }

        var sorted = pairs.ToArray();
        Array.Sort(sorted, static (a, b) =>
        {
            int cmp = a.Slot.CompareTo(b.Slot);
            if (cmp != 0) return cmp;
            cmp = a.Source.CompareTo(b.Source);
            return cmp != 0 ? cmp : a.Layer.CompareTo(b.Layer);
        });

        using var builder = ShaderDigestBuilder.Create();
        builder.AppendInt32(sorted.Length);
        for (int i = 0; i < sorted.Length; i++)
        {
            builder.AppendInt32(sorted[i].Slot);
            builder.AppendInt32(sorted[i].Source);
            builder.AppendInt32(sorted[i].Layer);
        }
        return builder.Finish();
    }

    internal ShaderContentDigest ComputeDigest()
    {
        using var builder = ShaderDigestBuilder.Create();
        builder.AppendDigest(VertexDigest);
        builder.AppendDigest(HullDigest);
        builder.AppendDigest(DomainDigest);
        builder.AppendDigest(GeometryDigest);
        builder.AppendDigest(FragmentDigest);
        builder.AppendDigest(ProfileDigest);
        builder.AppendBool(ForceLayerArrayOutput);
        builder.AppendBool(HasAppendBuffer);
        builder.AppendDigest(SharedFragmentTexturesDigest);
        builder.AppendUtf8(TranslatorVersion ?? string.Empty);
        builder.AppendUtf8(CodeFingerprint ?? string.Empty);
        return builder.Finish();
    }
}

internal readonly record struct GlslComputeTranslationCacheKey(
    ShaderContentDigest ComputeSourceDigest,
    ShaderContentDigest ProfileDigest,
    ShaderContentDigest UavTextureFormatsDigest,
    string TranslatorVersion,
    string CodeFingerprint)
{
    public string TranslatorVersion { get; init; } = TranslatorVersion ?? string.Empty;
    public string CodeFingerprint { get; init; } = CodeFingerprint ?? string.Empty;

    internal static ShaderContentDigest ComputeUavTextureFormatsDigest(ReadOnlySpan<(int Slot, int Format)> uavFormats)
    {
        if (uavFormats.IsEmpty)
        {
            return ShaderContentDigest.Zero;
        }

        var sorted = uavFormats.ToArray();
        Array.Sort(sorted, static (a, b) =>
        {
            int cmp = a.Slot.CompareTo(b.Slot);
            return cmp != 0 ? cmp : a.Format.CompareTo(b.Format);
        });

        using var builder = ShaderDigestBuilder.Create();
        builder.AppendInt32(sorted.Length);
        for (int i = 0; i < sorted.Length; i++)
        {
            builder.AppendInt32(sorted[i].Slot);
            builder.AppendInt32(sorted[i].Format);
        }
        return builder.Finish();
    }

    internal ShaderContentDigest ComputeDigest()
    {
        using var builder = ShaderDigestBuilder.Create();
        builder.AppendDigest(ComputeSourceDigest);
        builder.AppendDigest(ProfileDigest);
        builder.AppendDigest(UavTextureFormatsDigest);
        builder.AppendUtf8(TranslatorVersion ?? string.Empty);
        builder.AppendUtf8(CodeFingerprint ?? string.Empty);
        return builder.Finish();
    }
}

internal readonly record struct SpirVReflectionCacheKey(
    ShaderContentDigest SpirVDigest,
    global::AssetStudio.ShaderPreviewProgramKind ProgramKind,
    uint MaxSpirVVersion,
    bool SupportsBindlessTextures,
    bool UpdateAfterBind,
    int RuntimeTextureCount,
    string ReflectorVersion,
    ShaderContentDigest LimitsDigest = default)
{
    public string ReflectorVersion { get; init; } = ReflectorVersion ?? string.Empty;

    internal static ShaderContentDigest ComputeSpirVLimitsDigest(
        uint maxSamplers,
        uint maxSampledImages,
        uint maxResources,
        uint maxBindlessTextures)
    {
        using var builder = ShaderDigestBuilder.Create();
        builder.AppendUInt32(maxSamplers);
        builder.AppendUInt32(maxSampledImages);
        builder.AppendUInt32(maxResources);
        builder.AppendUInt32(maxBindlessTextures);
        return builder.Finish();
    }

    internal ShaderContentDigest ComputeDigest()
    {
        using var builder = ShaderDigestBuilder.Create();
        builder.AppendDigest(SpirVDigest);
        builder.AppendInt32((int)ProgramKind);
        builder.AppendUInt32(MaxSpirVVersion);
        builder.AppendBool(SupportsBindlessTextures);
        builder.AppendBool(UpdateAfterBind);
        builder.AppendInt32(RuntimeTextureCount);
        builder.AppendUtf8(ReflectorVersion ?? string.Empty);
        builder.AppendDigest(LimitsDigest);
        return builder.Finish();
    }
}

internal readonly record struct DxilParseCacheKey(
    ShaderContentDigest BytecodeDigest,
    bool AllowNonRasterStages,
    string ReflectorVersion)
{
    public string ReflectorVersion { get; init; } = ReflectorVersion ?? string.Empty;

    internal ShaderContentDigest ComputeDigest()
    {
        using var builder = ShaderDigestBuilder.Create();
        builder.AppendDigest(BytecodeDigest);
        builder.AppendBool(AllowNonRasterStages);
        builder.AppendUtf8(ReflectorVersion ?? string.Empty);
        return builder.Finish();
    }
}
