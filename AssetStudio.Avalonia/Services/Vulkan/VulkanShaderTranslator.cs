using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Dxil;
using AssetStudio.Avalonia.Services.SpirV;

namespace AssetStudio.Avalonia.Services.Vulkan;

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
        bool is12OrNewer = caps.ApiMajor > 1 || (caps.ApiMajor == 1 && caps.ApiMinor >= 2);
        return new VulkanShaderTargetProfile(
            TargetApiVersion: is12OrNewer ? VulkanApi.VK_API_VERSION_1_2 : VulkanApi.VK_API_VERSION_1_1,
            MaxSpirVVersion: is12OrNewer ? SpirVConstants.Version15 : SpirVConstants.Version13,
            SupportsBindlessTextures: caps.BindlessTextures,
            SupportsClipControlZeroToOne: true,
            SupportsGeometryShader: caps.SupportsGeometryShader,
            SupportsTessellationShader: caps.SupportsTessellationShader,
            SupportsFragmentStoresAndAtomics: caps.SupportsFragmentStoresAndAtomics,
            SupportsImageCubeArray: supportsImageCubeArray,
            SupportsShaderOutputLayer: caps.SupportsShaderOutputLayer);
    }

    internal string GlslangTargetEnv =>
        TargetApiVersion >= VulkanApi.VK_API_VERSION_1_2 ? "vulkan1.2" : "vulkan1.1";
}

internal readonly record struct VulkanResolvedShader(
    byte[] SpirV,
    PreviewShaderIrFormat SourceFormat,
    bool WasTranslated,
    bool FromCache);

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
    private readonly record struct CacheKey(
        string SourceSha256,
        PreviewShaderIrFormat Format,
        ShaderPreviewProgramKind Stage,
        string EntryPoint,
        VulkanShaderTargetProfile TargetProfile);

    private readonly ConcurrentDictionary<CacheKey, byte[]> _cache = new();
    private readonly Func<byte[], PreviewShaderIrFormat, ShaderPreviewProgramKind, VulkanShaderTargetProfile, byte[]>? _customCompile;
    private readonly VulkanShaderTargetProfile _defaultProfile;
    private long _nativeSpirVCount;
    private long _translationCount;
    private long _cacheHitCount;

    internal long NativeSpirVCount => Interlocked.Read(ref _nativeSpirVCount);
    internal long TranslationCount => Interlocked.Read(ref _translationCount);
    internal long CacheHitCount => Interlocked.Read(ref _cacheHitCount);
    internal int CacheEntryCount => _cache.Count;

    internal void ResetCounters()
    {
        Interlocked.Exchange(ref _nativeSpirVCount, 0);
        Interlocked.Exchange(ref _translationCount, 0);
        Interlocked.Exchange(ref _cacheHitCount, 0);
    }

    internal void ClearCache() => _cache.Clear();

    internal VulkanShaderTranslator(VulkanShaderTargetProfile defaultProfile)
    {
        _defaultProfile = defaultProfile;
    }

    internal VulkanShaderTranslator(
        Func<byte[], PreviewShaderIrFormat, ShaderPreviewProgramKind, byte[]>? compile = null,
        VulkanShaderTargetProfile? defaultProfile = null)
    {
        _defaultProfile = defaultProfile ?? VulkanShaderTargetProfile.DefaultVulkan11;
        if (compile != null)
        {
            _customCompile = (src, fmt, stage, _) => compile(src, fmt, stage);
        }
    }

    internal VulkanShaderTranslator(
        Func<byte[], PreviewShaderIrFormat, ShaderPreviewProgramKind, VulkanShaderTargetProfile, byte[]> compile,
        VulkanShaderTargetProfile? defaultProfile = null)
    {
        ArgumentNullException.ThrowIfNull(compile);
        _customCompile = compile;
        _defaultProfile = defaultProfile ?? VulkanShaderTargetProfile.DefaultVulkan11;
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
        VulkanShaderTargetProfile? targetProfileOverride = null)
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

        if (format == PreviewShaderIrFormat.SpirV)
        {
            ValidateSpirV(source, stage, entry, profile.MaxSpirVVersion);
            Interlocked.Increment(ref _nativeSpirVCount);
            return new VulkanResolvedShader(source, PreviewShaderIrFormat.SpirV, WasTranslated: false, FromCache: false);
        }

        if (entry != "main")
        {
            throw new NotSupportedException($"Translated Vulkan {format} stages require the 'main' entry point (requested '{entry}').");
        }

        var key = new CacheKey(Convert.ToHexString(SHA256.HashData(source)), format, stage, entry, profile);
        if (_cache.TryGetValue(key, out byte[]? cached))
        {
            Interlocked.Increment(ref _cacheHitCount);
            return new VulkanResolvedShader(cached, format, WasTranslated: true, FromCache: true);
        }

        DxbcProgram? dxbc = null;
        DxilProgram? dxil = null;
        if (format == PreviewShaderIrFormat.Dxbc)
        {
            dxbc = DxbcParser.Parse(source);
            if (dxbc.Stage != (DxbcShaderStage)stage)
            {
                throw new InvalidDataException($"DXBC shader stage ({dxbc.Stage}) does not match requested Vulkan stage ({stage}).");
            }
        }
        else if (format == PreviewShaderIrFormat.Dxil)
        {
            dxil = DxilProgramParser.Parse(source);
            if (dxil.Reflection.Stage != (DxbcShaderStage)stage)
            {
                throw new InvalidDataException($"DXIL shader stage ({dxil.Reflection.Stage}) does not match requested Vulkan stage ({stage}).");
            }
        }

        byte[] translated = TranslateUncached(source, format, stage, dxbc, dxil, profile);
        ValidateSpirV(translated, stage, entry, profile.MaxSpirVVersion);

        Interlocked.Increment(ref _translationCount);
        byte[] stored = _cache.GetOrAdd(key, translated);
        return new VulkanResolvedShader(stored, format, WasTranslated: true, FromCache: false);
    }

    internal static PreviewShaderIrFormat Detect(ReadOnlySpan<byte> source) =>
        VulkanShaderFormatDetector.Detect(source);

    internal static void ValidateSpirV(ReadOnlySpan<byte> spirv, ShaderPreviewProgramKind stage, string entryPoint, uint maxSpirVVersion)
    {
        uint expectedExecModel = stage switch
        {
            ShaderPreviewProgramKind.Vertex => SpirVExecutionModel.Vertex,
            ShaderPreviewProgramKind.Hull => SpirVExecutionModel.TessellationControl,
            ShaderPreviewProgramKind.Domain => SpirVExecutionModel.TessellationEvaluation,
            ShaderPreviewProgramKind.Geometry => SpirVExecutionModel.Geometry,
            ShaderPreviewProgramKind.Pixel => SpirVExecutionModel.Fragment,
            ShaderPreviewProgramKind.Compute => SpirVExecutionModel.GLCompute,
            _ => throw new NotSupportedException($"Unsupported SPIR-V shader stage {stage}.")
        };

        SpirVBinaryValidator.Validate(
            spirv,
            new SpirVValidationOptions(
                MaxSpirVVersion: maxSpirVVersion,
                ExpectedExecutionModel: expectedExecModel,
                ExpectedEntryPoint: entryPoint,
                RequireStrictStringTermination: true));
    }

    internal static void MapDxbcRegisters(byte[] module, DxbcProgram program) =>
        VulkanExternalShaderCompiler.MapDxbcRegisters(module, program);

    internal static IReadOnlyList<PreviewSpecializationConstantMetadata> ReflectSpecializationConstants(ReadOnlySpan<byte> spirvBytes) =>
        VulkanShaderSpecialization.ReflectSpecializationConstants(spirvBytes);

    internal static VulkanPackedSpecialization ResolveSpecialization(
        IReadOnlyList<PreviewSpecializationConstantMetadata> declared,
        IReadOnlyList<PreviewSpecializationConstantOverride>? overrides,
        ShaderPreviewProgramKind stage) =>
        VulkanShaderSpecialization.ResolveSpecialization(declared, overrides, stage);

    private byte[] TranslateUncached(
        byte[] source,
        PreviewShaderIrFormat format,
        ShaderPreviewProgramKind stage,
        DxbcProgram? dxbc,
        DxilProgram? dxil,
        VulkanShaderTargetProfile profile)
    {
        if (_customCompile != null)
        {
            byte[] compiled = _customCompile(source, format, stage, profile);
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

        if (format == PreviewShaderIrFormat.Dxil)
        {
            return DxilToSpirVTranslator.Translate(dxil!, profile);
        }

        if (format == PreviewShaderIrFormat.Dxbc)
        {
            try
            {
                return VulkanDxbcToSpirVTranslator.Translate(dxbc!, profile);
            }
            catch (NotSupportedException builtInEx)
            {
                if (VulkanExternalShaderCompiler.TryFindExecutable("vkd3d-compiler", out string? vkd3dPath))
                {
                    byte[] compiled = VulkanExternalShaderCompiler.CompileExternal(source, format, stage, profile, vkd3dPath!);
                    VulkanExternalShaderCompiler.MapDxbcRegisters(compiled, dxbc!);
                    return compiled;
                }
                throw new NotSupportedException(
                    $"Built-in DXBC-to-SPIR-V translation failed ({builtInEx.Message}) and no external vkd3d-compiler was found on PATH.",
                    builtInEx);
            }
        }

        string? glslCompiler = null;
        if (!VulkanExternalShaderCompiler.TryFindExecutable("glslang", out glslCompiler) &&
            !VulkanExternalShaderCompiler.TryFindExecutable("glslangValidator", out glslCompiler))
        {
            throw new NotSupportedException($"Vulkan {format} translation requires an executable glslang or glslangValidator on PATH.");
        }
        return VulkanExternalShaderCompiler.CompileExternal(source, format, stage, profile, glslCompiler!);
    }
}
