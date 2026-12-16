using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Dxil;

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
        MaxSpirVVersion: 0x00010300u,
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
            MaxSpirVVersion: is12OrNewer ? 0x00010500u : 0x00010300u,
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
/// external vkd3d-compiler fallback for unsupported stages when present on PATH).
/// GLSL translates via glslang / glslangValidator when present.
/// Cache is keyed by source SHA-256, format, stage, entry point, target Vulkan environment, and
/// relevant device capabilities with zero artificial entry-count caps.
/// </summary>
internal sealed class VulkanShaderTranslator
{
    private const uint SpirVMagic = 0x07230203u;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly Regex GlslIncludeRegex = new(
        @"#\s*include\b|GL_GOOGLE_include_directive|GL_ARB_shading_language_include",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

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

    internal static PreviewShaderIrFormat Detect(ReadOnlySpan<byte> source)
    {
        if (source.IsEmpty)
        {
            throw new InvalidDataException("Shader bytecode payload is empty.");
        }
        if (source.StartsWith("\x03\x02#\x07"u8))
        {
            return PreviewShaderIrFormat.SpirV;
        }
        if (source.StartsWith("DXBC"u8))
        {
            if (source.Length < 36)
            {
                throw new NotSupportedException("Incomplete DXBC container.");
            }
            return MultiIrShaderExtractor.DetectDxContainerFormat(source) switch
            {
                ShaderIrFormat.Dxbc => PreviewShaderIrFormat.Dxbc,
                ShaderIrFormat.Dxil => DxilContainerParser.TryPeekProgramHeader(source, out _)
                    ? PreviewShaderIrFormat.Dxil
                    : throw new NotSupportedException("Unsupported or truncated DXIL container (missing valid DXIL program header)."),
                _ => throw new InvalidDataException("Invalid Direct3D shader container.")
            };
        }

        if (source.Contains((byte)0))
        {
            throw new NotSupportedException("Unknown binary shader format.");
        }

        string glsl;
        try
        {
            glsl = StrictUtf8.GetString(source).TrimStart();
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException("Shader payload is neither valid binary IR nor UTF-8 GLSL source.", ex);
        }

        if (!glsl.StartsWith("#version", StringComparison.Ordinal))
        {
            throw new NotSupportedException("GLSL requires an explicit #version directive.");
        }
        int end = glsl.IndexOf('\n');
        var version = glsl.AsSpan(0, end >= 0 ? end : glsl.Length);
        if (glsl.Contains("include", StringComparison.Ordinal) && GlslIncludeRegex.IsMatch(glsl))
        {
            throw new NotSupportedException("Only self-contained GLSL is supported.");
        }
        return version.TrimEnd().EndsWith(" es", StringComparison.Ordinal)
            ? PreviewShaderIrFormat.GlslEs
            : PreviewShaderIrFormat.GlslCore;
    }

    internal static void ValidateSpirV(ReadOnlySpan<byte> spirv, ShaderPreviewProgramKind stage, string entryPoint, uint maxSpirVVersion)
    {
        if (spirv.Length < 20 || (spirv.Length & 3) != 0)
        {
            throw new InvalidDataException($"Invalid SPIR-V bytecode length ({spirv.Length} bytes; must be >= 20 and multiple of 4).");
        }

        ReadOnlySpan<uint> words = MemoryMarshal.Cast<byte, uint>(spirv);
        if (words[0] != SpirVMagic)
        {
            throw new InvalidDataException($"Invalid SPIR-V magic 0x{words[0]:X8} (expected 0x07230203).");
        }
        if (words[3] == 0 || words[4] != 0 || words[1] < 0x00010000u || words[1] > maxSpirVVersion)
        {
            throw new InvalidDataException($"Invalid or unsupported SPIR-V header (version=0x{words[1]:X8}, bound={words[3]}, reserved={words[4]}, maxVersion=0x{maxSpirVVersion:X8}).");
        }

        uint expectedExecModel = stage switch
        {
            ShaderPreviewProgramKind.Vertex => 0u,
            ShaderPreviewProgramKind.Hull => 1u,
            ShaderPreviewProgramKind.Domain => 2u,
            ShaderPreviewProgramKind.Geometry => 3u,
            ShaderPreviewProgramKind.Pixel => 4u,
            ShaderPreviewProgramKind.Compute => 5u,
            _ => throw new NotSupportedException($"Unsupported SPIR-V shader stage {stage}.")
        };

        bool foundMatchingEntry = false;
        bool foundAnyEntryForName = false;
        int pos = 5;
        while (pos < words.Length)
        {
            uint header = words[pos];
            int wordCount = (int)(header >> 16);
            uint opcode = header & 0xFFFFu;
            if (wordCount <= 0 || pos + wordCount > words.Length)
            {
                throw new InvalidDataException($"Malformed SPIR-V instruction at word {pos}.");
            }
            if (opcode == 15u && wordCount >= 4) // OpEntryPoint
            {
                uint execModel = words[pos + 1];
                ReadOnlySpan<byte> nameBytes = MemoryMarshal.AsBytes(words.Slice(pos + 3, wordCount - 3));
                int nul = nameBytes.IndexOf((byte)0);
                if (nul < 0)
                {
                    throw new InvalidDataException("Unterminated SPIR-V entry point string.");
                }
                string name = Encoding.UTF8.GetString(nameBytes[..nul]);
                if (name.Equals(entryPoint, StringComparison.Ordinal))
                {
                    foundAnyEntryForName = true;
                    if (execModel == expectedExecModel)
                    {
                        foundMatchingEntry = true;
                    }
                }
            }
            pos += wordCount;
        }

        if (!foundMatchingEntry)
        {
            if (foundAnyEntryForName)
            {
                throw new InvalidDataException($"SPIR-V entry point '{entryPoint}' does not match requested execution model for {stage}.");
            }
            throw new InvalidDataException($"SPIR-V entry point '{entryPoint}' for {stage} was not found.");
        }
    }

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
            if (compiled.Length < 20 || compiled.Length % 4 != 0 || !compiled.AsSpan().StartsWith("\x03\x02#\x07"u8))
            {
                throw new InvalidDataException("Shader compiler did not produce a SPIR-V module.");
            }
            if (dxbc != null)
            {
                MapDxbcRegisters(compiled, dxbc);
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
                // If an external vkd3d-compiler is present on PATH (e.g., for GS/Tessellation), use it deterministically.
                if (TryFindExecutable("vkd3d-compiler", out string? vkd3dPath))
                {
                    byte[] compiled = CompileExternal(source, format, stage, profile, vkd3dPath!);
                    MapDxbcRegisters(compiled, dxbc!);
                    return compiled;
                }
                throw new NotSupportedException(
                    $"Built-in DXBC-to-SPIR-V translation failed ({builtInEx.Message}) and no external vkd3d-compiler was found on PATH.",
                    builtInEx);
            }
        }

        // GLSL -> SPIR-V via glslang / glslangValidator
        string? glslCompiler = null;
        if (!TryFindExecutable("glslang", out glslCompiler) && !TryFindExecutable("glslangValidator", out glslCompiler))
        {
            throw new NotSupportedException($"Vulkan {format} translation requires an executable glslang or glslangValidator on PATH.");
        }
        return CompileExternal(source, format, stage, profile, glslCompiler!);
    }

    // D3D registers are per stage and per register class. vkd3d emits each module
    // independently, so its sequential bindings can collide when linking VS and PS.
    internal static void MapDxbcRegisters(byte[] module, DxbcProgram program)
    {
        var registers = new Dictionary<string, int>(StringComparer.Ordinal);
        void Register(string name, int bank, int slot)
        {
            registers.Add(name, VulkanDxbcToSpirVTranslator.ComputeDxbcBinding(program.Stage, bank, slot));
        }
        foreach (var cb in program.ConstantBuffers) Register($"cb{cb.Slot}_0", 0, cb.Slot);
        foreach (var t in program.Resources) Register($"t{t.Slot}", 1, t.Slot);
        foreach (var s in program.Samplers) Register($"s{s.Slot}", 2, s.Slot);
        foreach (var u in program.UnorderedAccessViews) Register($"u{u.Slot}", 3, u.Slot);

        var names = new Dictionary<uint, string>();
        var words = MemoryMarshal.Cast<byte, uint>(module.AsSpan());
        for (int pos = 5; pos < words.Length;)
        {
            int size = (int)(words[pos] >> 16);
            if (size == 0 || size > words.Length - pos)
            {
                throw new InvalidDataException("Malformed translated SPIR-V.");
            }
            uint op = words[pos] & 65535u;
            if (op == 5u && size >= 3)
            {
                var bytes = MemoryMarshal.AsBytes(words.Slice(pos + 2, size - 2));
                int end = bytes.IndexOf((byte)0);
                if (end < 0) throw new InvalidDataException("Malformed translated resource name.");
                names[words[pos + 1]] = Encoding.UTF8.GetString(bytes[..end]);
            }
            if (op == 71u && size == 4 && words[pos + 2] == 33u)
            {
                if (!names.TryGetValue(words[pos + 1], out string? name) || !registers.Remove(name, out int binding))
                {
                    throw new InvalidDataException($"Cannot map translated descriptor '{name}' to a declared {program.Stage} register.");
                }
                words[pos + 3] = (uint)binding;
            }
            pos += size;
        }
    }

    private static bool TryFindExecutable(string baseName, out string? fullPath)
    {
        string[] extensions = OperatingSystem.IsWindows() ? [".exe", ".cmd", ".bat", ""] : [""];
        var searchDirs = new List<string>();
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            searchDirs.AddRange(pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }
        string? sdk = Environment.GetEnvironmentVariable("VULKAN_SDK");
        if (!string.IsNullOrEmpty(sdk))
        {
            searchDirs.Add(Path.Combine(sdk, "Bin"));
            searchDirs.Add(Path.Combine(sdk, "bin"));
        }

        foreach (string dir in searchDirs)
        {
            foreach (string ext in extensions)
            {
                string candidate = Path.Combine(dir, baseName + ext);
                if (File.Exists(candidate))
                {
                    fullPath = candidate;
                    return true;
                }
            }
        }
        fullPath = null;
        return false;
    }

    private static byte[] CompileExternal(
        byte[] source,
        PreviewShaderIrFormat format,
        ShaderPreviewProgramKind stage,
        VulkanShaderTargetProfile profile,
        string compilerExecutable)
    {
        string suffix = stage switch
        {
            ShaderPreviewProgramKind.Vertex => "vert",
            ShaderPreviewProgramKind.Pixel => "frag",
            ShaderPreviewProgramKind.Geometry => "geom",
            ShaderPreviewProgramKind.Hull => "tesc",
            ShaderPreviewProgramKind.Domain => "tese",
            ShaderPreviewProgramKind.Compute => "comp",
            _ => throw new NotSupportedException($"Unknown shader stage {stage}.")
        };
        bool dxbc = format == PreviewShaderIrFormat.Dxbc;
        var directory = Directory.CreateTempSubdirectory("AssetStudioShader-");
        try
        {
            string input = Path.Combine(directory.FullName, dxbc ? "shader.dxbc" : "shader." + suffix);
            string output = Path.Combine(directory.FullName, "shader.spv");
            File.WriteAllBytes(input, source);
            var start = new ProcessStartInfo(compilerExecutable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = directory.FullName,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            string[] options = dxbc
                ? ["-x", "dxbc-tpf", "-b", "spirv-binary"]
                : ["-V", "--target-env", profile.GlslangTargetEnv, "-S", suffix];
            foreach (string arg in options) start.ArgumentList.Add(arg);
            start.ArgumentList.Add("-o");
            start.ArgumentList.Add(output);
            start.ArgumentList.Add(input);
            using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {compilerExecutable}.");
            var errors = process.StandardError.ReadToEndAsync();
            var messages = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(30000))
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit();
                throw new TimeoutException($"{Path.GetFileName(compilerExecutable)} exceeded 30 seconds.");
            }
            if (process.ExitCode != 0 || !File.Exists(output))
            {
                throw new InvalidDataException($"{Path.GetFileName(compilerExecutable)} failed for {stage}: {errors.GetAwaiter().GetResult()} {messages.GetAwaiter().GetResult()}");
            }
            byte[] bytes = File.ReadAllBytes(output);
            if (bytes.Length < 20 || bytes.Length % 4 != 0 || !bytes.AsSpan().StartsWith("\x03\x02#\x07"u8))
            {
                throw new InvalidDataException("Shader compiler did not produce a SPIR-V module.");
            }
            return bytes;
        }
        catch (Win32Exception ex)
        {
            throw new NotSupportedException($"Vulkan {format} translation could not execute {compilerExecutable}.", ex);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
