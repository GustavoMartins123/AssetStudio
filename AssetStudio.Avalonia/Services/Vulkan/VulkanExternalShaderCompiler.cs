using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.SpirV;
using AssetStudio.Processes;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal static class VulkanExternalShaderCompiler
{
    private readonly record struct ToolFingerprintEntry(long FileSize, long LastWriteUtcTicks, string Fingerprint);

    private static readonly ConcurrentDictionary<string, ToolFingerprintEntry> FingerprintCache = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private static readonly ConcurrentDictionary<(string BaseName, string PathEnv, string VulkanSdk), string?> ExecutableLookupCache = new();

    internal static void ClearExecutableLookupCache()
    {
        ExecutableLookupCache.Clear();
    }

    internal static string GetToolFingerprint(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return string.Empty;
        }

        try
        {
            string fullPath = Path.GetFullPath(executablePath);
            var info = new FileInfo(fullPath);
            if (!info.Exists)
            {
                FingerprintCache.TryRemove(fullPath, out _);
                return string.Empty;
            }

            long size = info.Length;
            long ticks = info.LastWriteTimeUtc.Ticks;
            if (FingerprintCache.TryGetValue(fullPath, out var cached)
                && cached.FileSize == size
                && cached.LastWriteUtcTicks == ticks)
            {
                return cached.Fingerprint;
            }

            string fingerprint = $"{fullPath}|{size}|{ticks}";
            FingerprintCache[fullPath] = new ToolFingerprintEntry(size, ticks, fingerprint);
            return fingerprint;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return string.Empty;
        }
    }

    internal static string GetToolFingerprintForBaseName(string baseName) =>
        TryFindExecutable(baseName, out string? fullPath) ? GetToolFingerprint(fullPath) : string.Empty;

    // D3D registers are per stage and per register class. External vkd3d emits each module
    // independently, so its sequential bindings can collide when linking VS and PS.
    internal static void MapDxbcRegisters(byte[] module, DxbcProgram program)
    {
        var registers = new Dictionary<string, int>(StringComparer.Ordinal);
        void Register(string name, int bank, int slot)
        {
            registers.Add(name, VulkanDxbcToSpirVTranslator.ComputeDxbcBinding(program.Stage, bank, slot));
        }
        foreach (var cb in program.ConstantBuffers) Register($"cb{cb.Slot}_0", SpirVDescriptorBindings.CbvBank, cb.Slot);
        foreach (var t in program.Resources) Register($"t{t.Slot}", SpirVDescriptorBindings.SrvBank, t.Slot);
        foreach (var s in program.Samplers) Register($"s{s.Slot}", SpirVDescriptorBindings.SamplerBank, s.Slot);
        foreach (var u in program.UnorderedAccessViews) Register($"u{u.Slot}", SpirVDescriptorBindings.UavBank, u.Slot);

        var names = new Dictionary<uint, string>();
        var words = MemoryMarshal.Cast<byte, uint>(module.AsSpan());
        for (int pos = SpirVConstants.HeaderWordCount; pos < words.Length;)
        {
            int size = (int)(words[pos] >> 16);
            if (size == 0 || size > words.Length - pos)
            {
                throw new InvalidDataException("Malformed translated SPIR-V.");
            }
            uint op = words[pos] & 0xFFFFu;
            if (op == SpirVOp.Name && size >= 3)
            {
                if (!SpirVBinaryValidator.TryDecodeSpirVString(words.Slice(pos + 2, size - 2), requireNulTermination: true, out string decodedName, out _))
                {
                    throw new InvalidDataException("Malformed translated resource name.");
                }
                names[words[pos + 1]] = decodedName;
            }
            if (op == SpirVOp.Decorate && size == 4 && words[pos + 2] == SpirVDecoration.Binding)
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

    internal static bool TryFindExecutable(string baseName, out string? fullPath)
    {
        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        string sdkEnv = Environment.GetEnvironmentVariable("VULKAN_SDK") ?? string.Empty;
        var key = (baseName, pathEnv, sdkEnv);

        if (ExecutableLookupCache.TryGetValue(key, out string? cachedPath))
        {
            if (cachedPath == null)
            {
                fullPath = null;
                return false;
            }

            if (File.Exists(cachedPath))
            {
                fullPath = cachedPath;
                return true;
            }

            ExecutableLookupCache.TryRemove(new KeyValuePair<(string BaseName, string PathEnv, string VulkanSdk), string?>(key, cachedPath));
        }

        string? probed = ProbeExecutable(baseName, pathEnv, sdkEnv);
        ExecutableLookupCache[key] = probed;
        fullPath = probed;
        return probed != null;
    }

    private static string? ProbeExecutable(string baseName, string pathEnv, string sdkEnv)
    {
        string[] extensions = OperatingSystem.IsWindows() ? [".exe", ".cmd", ".bat", ""] : [""];
        var searchDirs = new List<string>();
        if (!string.IsNullOrEmpty(pathEnv))
        {
            searchDirs.AddRange(pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }
        if (!string.IsNullOrEmpty(sdkEnv))
        {
            searchDirs.Add(Path.Combine(sdkEnv, "Bin"));
            searchDirs.Add(Path.Combine(sdkEnv, "bin"));
        }

        foreach (string dir in searchDirs)
        {
            foreach (string ext in extensions)
            {
                string candidate = Path.Combine(dir, baseName + ext);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }
        return null;
    }

    internal static byte[] CompileExternal(
        byte[] source,
        PreviewShaderIrFormat format,
        ShaderPreviewProgramKind stage,
        VulkanShaderTargetProfile profile,
        string compilerExecutable,
        CancellationToken cancellationToken = default)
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
            cancellationToken.ThrowIfCancellationRequested();
            using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {compilerExecutable}.");
            using var processRegistration = ManagedChildProcessRegistry.Register(process);
            using var cancelRegistration = cancellationToken.CanBeCanceled
                ? cancellationToken.Register(static state =>
                {
                    var proc = (Process)state!;
                    try
                    {
                        if (!proc.HasExited)
                        {
                            proc.Kill(entireProcessTree: true);
                        }
                    }
                    catch (InvalidOperationException)
                    {
                    }
                    catch (Win32Exception)
                    {
                    }
                }, process)
                : default;
            var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
            var messages = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            bool outputsAwaited = false;
            try
            {
                try
                {
                    process.WaitForExitAsync(cancellationToken).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    try
                    {
                        if (!process.HasExited)
                        {
                            process.Kill(entireProcessTree: true);
                        }
                    }
                    catch (InvalidOperationException)
                    {
                    }
                    catch (Win32Exception)
                    {
                    }

                    process.WaitForExit();
                    throw;
                }

                process.WaitForExit();
                string stderr = errors.GetAwaiter().GetResult();
                string stdout = messages.GetAwaiter().GetResult();
                outputsAwaited = true;
                if (process.ExitCode != 0 || !File.Exists(output))
                {
                    throw new InvalidDataException($"{Path.GetFileName(compilerExecutable)} failed for {stage}: {stderr} {stdout}");
                }
                byte[] bytes = File.ReadAllBytes(output);
                if (bytes.Length < SpirVConstants.HeaderByteSize || bytes.Length % 4 != 0 || !bytes.AsSpan().StartsWith("\x03\x02#\x07"u8))
                {
                    throw new InvalidDataException("Shader compiler did not produce a SPIR-V module.");
                }
                return bytes;
            }
            finally
            {
                if (!outputsAwaited)
                {
                    try
                    {
                        _ = errors.GetAwaiter().GetResult();
                    }
                    catch (Exception ex)
                    {
                        Logger.Warning($"Vulkan external shader compiler stderr drain failed: {ex.Message}");
                    }
                    try
                    {
                        _ = messages.GetAwaiter().GetResult();
                    }
                    catch (Exception ex)
                    {
                        Logger.Warning($"Vulkan external shader compiler stdout drain failed: {ex.Message}");
                    }
                }
            }
        }
        catch (Win32Exception ex)
        {
            throw new NotSupportedException($"Vulkan {format} translation could not execute {compilerExecutable}.", ex);
        }
        finally
        {
            try
            {
                directory.Delete(recursive: true);
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to delete temporary shader compiler directory '{directory.FullName}': {ex.Message}");
            }
        }
    }
}
