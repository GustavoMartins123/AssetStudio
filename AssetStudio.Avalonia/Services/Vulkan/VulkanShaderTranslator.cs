using System;
using AssetStudio.Avalonia.Services.Dxbc;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace AssetStudio.Avalonia.Services.Vulkan;

// Per-device cache. Compiler targets are fixed and independent of optional GPU features.
internal sealed class VulkanShaderTranslator
{
    private readonly Dictionary<(string Hash, PreviewShaderIrFormat Format, ShaderPreviewProgramKind Stage, string Entry), byte[]> _cache = new();
    private readonly Func<byte[], PreviewShaderIrFormat, ShaderPreviewProgramKind, byte[]> _compile;

    internal VulkanShaderTranslator(Func<byte[], PreviewShaderIrFormat, ShaderPreviewProgramKind, byte[]>? compile = null)
        => _compile = compile ?? Compile;

    internal byte[] Resolve(byte[] source, PreviewShaderIrFormat? declared, ShaderPreviewProgramKind stage, string entry)
    {
        var format = Detect(source);
        if (declared.HasValue && declared != format)
            throw new InvalidDataException($"Declared {declared} shader contains {format} data.");
        if (format == PreviewShaderIrFormat.SpirV) return source;
        if (entry != "main") throw new NotSupportedException("Translated Vulkan stages require the main entry point.");

        var key = (Convert.ToHexString(SHA256.HashData(source)), format, stage, entry);
        if (_cache.TryGetValue(key, out var cached)) return cached;
        var dxbc = format == PreviewShaderIrFormat.Dxbc ? DxbcParser.Parse(source) : null;
        if (dxbc != null && dxbc.Stage != (DxbcShaderStage)stage)
            throw new InvalidDataException($"DXBC shader stage does not match {stage}.");
        byte[] result = _compile(source, format, stage);
        if (result.Length < 20 || result.Length % 4 != 0 || !result.AsSpan().StartsWith("\x03\x02#\x07"u8))
            throw new InvalidDataException("Shader compiler did not produce a SPIR-V module.");
        if (dxbc != null) MapDxbcRegisters(result, dxbc);
        if (_cache.Count >= 256) _cache.Remove(System.Linq.Enumerable.First(_cache.Keys));
        _cache.Add(key, result);
        return result;
    }

    // D3D registers are per stage and per register class. vkd3d emits each module
    // independently, so its sequential bindings can collide when linking VS and PS.
    private static void MapDxbcRegisters(byte[] module, DxbcProgram program)
    {
        var registers = new Dictionary<string, int>(StringComparer.Ordinal);
        void Register(string name, int bank, int slot)
        {
            if ((uint)slot >= 256) throw new NotSupportedException($"Invalid DXBC register {name}.");
            registers.Add(name, ((int)program.Stage * 4 + bank) * 256 + slot);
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
            if (size == 0 || size > words.Length - pos) throw new InvalidDataException("Malformed translated SPIR-V.");
            uint op = words[pos] & 65535;
            if (op == 5 && size >= 3)
            {
                var bytes = MemoryMarshal.AsBytes(words.Slice(pos + 2, size - 2));
                int end = bytes.IndexOf((byte)0);
                if (end < 0) throw new InvalidDataException("Malformed translated resource name.");
                names[words[pos + 1]] = Encoding.UTF8.GetString(bytes[..end]);
            }
            if (op == 71 && size == 4 && words[pos + 2] == 33)
            {
                if (!names.TryGetValue(words[pos + 1], out string? name) || !registers.Remove(name, out int binding))
                    throw new InvalidDataException($"Cannot map vkd3d descriptor '{name}' to a declared {program.Stage} register.");
                words[pos + 3] = (uint)binding;
            }
            pos += size;
        }
    }

    private static PreviewShaderIrFormat Detect(ReadOnlySpan<byte> source)
    {
        if (source.StartsWith("\x03\x02#\x07"u8)) return PreviewShaderIrFormat.SpirV;
        if (source.StartsWith("DXBC"u8))
        {
            if (source.Length < 36)
                throw new NotSupportedException("Incomplete DXBC container.");
            return MultiIrShaderExtractor.DetectDxContainerFormat(source) switch
            {
                ShaderIrFormat.Dxbc => PreviewShaderIrFormat.Dxbc,
                ShaderIrFormat.Dxil => throw new NotSupportedException("DXIL cannot be translated by the DXBC compiler."),
                _ => throw new InvalidDataException("Invalid Direct3D shader container.")
            };
        }

        if (source.Contains((byte)0)) throw new NotSupportedException("Unknown binary shader format.");
        string glsl = new UTF8Encoding(false, true).GetString(source).TrimStart();
        if (!glsl.StartsWith("#version", StringComparison.Ordinal))
            throw new NotSupportedException("GLSL requires an explicit #version directive.");
        int end = glsl.IndexOf('\n');
        var version = glsl.AsSpan(0, end >= 0 ? end : glsl.Length);
        if (glsl.Contains("include", StringComparison.Ordinal) &&
            System.Text.RegularExpressions.Regex.IsMatch(glsl, @"#\s*include\b|GL_GOOGLE_include_directive|GL_ARB_shading_language_include"))
            throw new NotSupportedException("Only self-contained GLSL is supported.");
        return version.TrimEnd().EndsWith(" es", StringComparison.Ordinal)
            ? PreviewShaderIrFormat.GlslEs : PreviewShaderIrFormat.GlslCore;
    }

    private static byte[] Compile(byte[] source, PreviewShaderIrFormat format, ShaderPreviewProgramKind stage)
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
        string compiler = dxbc ? "vkd3d-compiler" : "glslang";
        var directory = Directory.CreateTempSubdirectory("AssetStudioShader-");
        try
        {
            string input = Path.Combine(directory.FullName, dxbc ? "shader.dxbc" : "shader." + suffix);
            string output = Path.Combine(directory.FullName, "shader.spv");
            File.WriteAllBytes(input, source);
            var start = new ProcessStartInfo(compiler)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = directory.FullName,
                RedirectStandardError = true, RedirectStandardOutput = true
            };
            string[] options = dxbc ? ["-x", "dxbc-tpf", "-b", "spirv-binary"] : ["-V", "--target-env", "vulkan1.1", "-S", suffix];
            foreach (string arg in options) start.ArgumentList.Add(arg);
            start.ArgumentList.Add("-o");
            start.ArgumentList.Add(output);
            start.ArgumentList.Add(input);
            using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {compiler}.");
            var errors = process.StandardError.ReadToEndAsync();
            var messages = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(30000))
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit();
                throw new TimeoutException($"{compiler} exceeded 30 seconds.");
            }
            if (process.ExitCode != 0 || !File.Exists(output))
                throw new InvalidDataException($"{compiler} failed for {stage}: {errors.GetAwaiter().GetResult()} {messages.GetAwaiter().GetResult()}");
            return File.ReadAllBytes(output);
        }
        catch (Win32Exception ex)
        {
            throw new NotSupportedException($"Vulkan {format} translation requires an executable {compiler} on PATH.", ex);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
