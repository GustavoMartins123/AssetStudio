using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services.Dxil;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.Shaders.Preparation;
using AssetStudio.Scheduling;

namespace AssetStudio.Avalonia.Services;

internal static class D3D12ShaderCompiler
{
    private readonly record struct FailureCacheKey(ShaderContentDigest Digest, long Revision);
    private readonly record struct CachedCompileFailure(string Message);

    private static readonly Lazy<string?> WindowsSdkCompiler = new(FindWindowsSdkCompiler);
    private static long s_failureCacheRevision;
    private static long s_failureCacheHits;
    private static long s_failureCacheStores;

    internal static long FailureCacheRevision => Volatile.Read(ref s_failureCacheRevision);
    internal static long FailureCacheHits => Volatile.Read(ref s_failureCacheHits);
    internal static long FailureCacheStores => Volatile.Read(ref s_failureCacheStores);
    internal static long AdvanceFailureCacheRevision() => Interlocked.Increment(ref s_failureCacheRevision);

    internal static bool IsAvailable => OperatingSystem.IsWindows() && Executable is { } path && File.Exists(path);

    private static string? Executable
    {
        get
        {
            var configured = Environment.GetEnvironmentVariable("ASSETSTUDIO_DXC_EXE");
            if (configured == null) return WindowsSdkCompiler.Value;
            return Path.IsPathFullyQualified(configured) ? configured : null;
        }
    }

    private static string? FindWindowsSdkCompiler()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            "Windows Kits", "10", "bin");
        if (!Directory.Exists(root)) return null;
        var architecture = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        try
        {
            return Directory.EnumerateDirectories(root)
                .Select(path => (Path: path, Version: Version.TryParse(Path.GetFileName(path), out var v) ? v : null))
                .Where(item => item.Version != null).OrderByDescending(item => item.Version)
                .Select(item => Path.Combine(item.Path, architecture, "dxc.exe")).FirstOrDefault(File.Exists);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static string Profile(ShaderPreviewProgramKind stage, int shaderModel) =>
        Profile(stage, shaderModel, minimumShaderModel: 0x60);

    internal static string Profile(ShaderPreviewProgramKind stage, int shaderModel, int minimumShaderModel)
    {
        if (minimumShaderModel < 0x60 || (minimumShaderModel >> 4) != 6 || (minimumShaderModel & 15) > 15)
            throw new ArgumentOutOfRangeException(nameof(minimumShaderModel), $"Invalid Shader Model 6.x target 0x{minimumShaderModel:X}.");
        int minor = minimumShaderModel & 15;
        if (shaderModel < minimumShaderModel)
            throw new NotSupportedException($"The generated {stage} program requires Shader Model 6.{minor}.");
        string prefix = stage switch
        {
            ShaderPreviewProgramKind.Vertex => "vs",
            ShaderPreviewProgramKind.Pixel => "ps",
            ShaderPreviewProgramKind.Compute => "cs",
            ShaderPreviewProgramKind.Geometry => "gs",
            ShaderPreviewProgramKind.Hull => "hs",
            ShaderPreviewProgramKind.Domain => "ds",
            _ => throw new NotSupportedException($"No DXC profile for {stage}.")
        };
        return $"{prefix}_6_{minor}";
    }

    internal static bool UsesDynamicResources(string hlsl) =>
        hlsl.Contains("ResourceDescriptorHeap", StringComparison.Ordinal) ||
        hlsl.Contains("SamplerDescriptorHeap", StringComparison.Ordinal);

    internal static string BindRegisters(DeviceShaderSource source)
    {
        Dictionary<string, int> slots = new(StringComparer.Ordinal);
        foreach (var binding in source.Generated.Bindings)
        {
            var resource = source.Resource(binding.Id);
            int packed = binding.Register == "s" ? source.SamplerSlot(resource) : source.InputSlot(resource);
            if (packed < 0 || binding.Count > 65536UL - (uint)(packed & ushort.MaxValue))
                throw new NotSupportedException($"Unrepresentable {source.Kind} binding %{binding.Id}.");
            slots.Add($"{binding.Register}{binding.Slot}", packed);
        }
        return BindRegisters(source.Generated.Text, slots);
    }

    internal static string BindRegisters(string text, Dictionary<string, int> slots)
    {
        if (text.Contains('#'))
            throw new InvalidDataException("Generated DXC input cannot contain preprocessor directives.");
        if (slots.Count == 0) return text;
        const string prefix = "register(";
        StringBuilder result = new(text.Length);
        int start = 0;
        int index;
        while ((index = text.IndexOf(prefix, start, StringComparison.Ordinal)) >= 0)
        {
            int offset = index + prefix.Length;
            int end = text.IndexOf(')', offset);
            if (end <= offset || !slots.TryGetValue(text[offset..end], out int packed) || packed < 0)
                throw new InvalidDataException("Generated register does not match the shader binding layout.");
            result.Append(text, start, offset - start).Append(text[offset])
                .Append(packed & ushort.MaxValue).Append(", space").Append(packed >> 16);
            start = end;
        }
        return result.Append(text, start, text.Length - start).ToString();
    }

    internal static byte[] Compile(string hlsl, string entry, ShaderPreviewProgramKind stage, int shaderModel,
        CancellationToken token) =>
        Compile(hlsl, entry, stage, shaderModel, minimumShaderModel: null, token);

    internal static byte[] Compile(string hlsl, string entry, ShaderPreviewProgramKind stage, int shaderModel,
        int? minimumShaderModel, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int targetSm = minimumShaderModel ?? (UsesDynamicResources(hlsl) ? 0x66 : 0x60);
        int expectedMinor = targetSm & 15;
        var profile = Profile(stage, shaderModel, targetSm);
        if (!OperatingSystem.IsWindows() || Executable is not { } path || !File.Exists(path))
            throw new NotSupportedException($"DXC is unavailable for {profile}. Configure ASSETSTUDIO_DXC_EXE.");
        if (hlsl.Contains('#') || string.IsNullOrWhiteSpace(entry) || entry.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_'))
            throw new InvalidDataException($"Invalid generated source or entry point for {profile}.");

        var hub = ShaderArtifactShareHub.Default;
        using var identity = ShaderDigestBuilder.Create();
        identity.AppendUtf8(hub.CodeFingerprint);
        identity.AppendUtf8(profile);
        identity.AppendUtf8(entry);
        identity.AppendUtf8("-HV 2018 -Ges -O3");
        identity.AppendUtf8(path);
        identity.AppendInt64(File.GetLastWriteTimeUtc(path).Ticks);
        identity.AppendInt64(File.GetLastWriteTimeUtc(Path.Combine(Path.GetDirectoryName(path)!, "dxcompiler.dll")).Ticks);
        identity.AppendUtf8(hlsl);
        var digest = identity.Finish();
        var cache = hub.GetOrCreateCache<ShaderContentDigest, byte[]>("dx12.dxc.bytecode");
        if (cache.TryGet(digest, out var compiled)) return compiled;

        long revision = Volatile.Read(ref s_failureCacheRevision);
        var failureCache = hub.GetOrCreateCache<FailureCacheKey, CachedCompileFailure>("dx12.dxc.failures");
        var failureKey = new FailureCacheKey(digest, revision);
        if (failureCache.TryGet(failureKey, out var cachedFailure))
        {
            Interlocked.Increment(ref s_failureCacheHits);
            throw new InvalidDataException(cachedFailure.Message);
        }

        var jobs = hub.GetOrCreateCache<string, CompilerQueue>("dx12.dxc.pending")
            .GetOrAdd(hub.CodeFingerprint, static _ => new CompilerQueue());
        var bytes = jobs.Run(digest, async cancellation =>
        {
            if (cache.TryGet(digest, out var resident)) return resident;
            if (failureCache.TryGet(failureKey, out var priorFailure))
            {
                Interlocked.Increment(ref s_failureCacheHits);
                throw new InvalidDataException(priorFailure.Message);
            }
            string name = $"dx12-{digest}";
            byte[] result;
            if (hub.TryReadNamedDiskBlob(name, digest, out var stored) && Matches(stored, stage, expectedMinor))
                result = stored;
            else
            {
                try
                {
                    result = await InvokeAsync(path, profile, entry, hlsl, cancellation).ConfigureAwait(false);
                    if (!Matches(result, stage, expectedMinor))
                        throw new InvalidDataException($"DXC did not return valid {profile} bytecode.");
                }
                catch (InvalidDataException deterministic) when (!cancellation.IsCancellationRequested)
                {
                    string message = deterministic.Message;
                    failureCache.GetOrAdd(failureKey, _ =>
                    {
                        Interlocked.Increment(ref s_failureCacheStores);
                        return new CachedCompileFailure(message);
                    }, static entry => Math.Max(64L, entry.Message.Length * 2L));
                    throw;
                }
                hub.QueueWriteNamedDiskBlob(name, digest, result);
            }
            return cache.GetOrAdd(digest, _ => result, static blob => blob.LongLength);
        }, token);
        token.ThrowIfCancellationRequested();
        return bytes;
    }

    private static bool Matches(byte[] bytes, ShaderPreviewProgramKind stage, int expectedMinor)
    {
        if (!DxilContainerParser.TryPeekProgramHeader(bytes, out var header) ||
            header.ShaderModelMajor != 6 || header.ShaderModelMinor != expectedMinor || header.ShaderKind != (DxilShaderKind)stage)
            return false;
        try
        {
            return DxilContainerParser.Parse(bytes).Psv != null;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private sealed class CompilerQueue
    {
        private sealed class Compilation : IDisposable
        {
            private readonly CancellationTokenSource _source = new();
            internal readonly Task<byte[]> Result;
            internal int Consumers;

            internal Compilation(Func<CancellationToken, Task<byte[]>> compile)
            {
                Result = Task.Run(() => compile(_source.Token));
            }

            public void Dispose()
            {
                if (!Result.IsCompleted) _source.Cancel();
                _ = Result.ContinueWith(static (finished, state) =>
                {
                    _ = finished.Exception;
                    ((CancellationTokenSource)state!).Dispose();
                }, _source, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }

        private readonly object _gate = new();
        private readonly Dictionary<ShaderContentDigest, Compilation> _active = [];

        internal byte[] Run(ShaderContentDigest key, Func<CancellationToken, Task<byte[]>> compile, CancellationToken token)
        {
            Compilation job;
            lock (_gate)
            {
                if (!_active.TryGetValue(key, out job!))
                {
                    job = new(compile);
                    _active.Add(key, job);
                }
                job.Consumers++;
            }
            try
            {
                return job.Result.WaitAsync(token).GetAwaiter().GetResult();
            }
            finally
            {
                bool last;
                lock (_gate)
                {
                    last = --job.Consumers == 0;
                    if (last) _active.Remove(key);
                }
                if (last) job.Dispose();
            }
        }
    }

    private static async Task<byte[]> InvokeAsync(string executable, string profile, string entry,
        string hlsl, CancellationToken token)
    {
        using var lease = await GlobalWorkloadCoordinator.Default.AcquireLeaseAsync(
            new WorkloadDescriptor(WorkloadKind.CpuBound, WorkloadPriority.Interactive, Source: "DXC"), token)
            .ConfigureAwait(false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (Environment.GetEnvironmentVariable("ASSETSTUDIO_DXC_TIMEOUT_MS") is string configured)
        {
            if (!int.TryParse(configured, NumberStyles.None, CultureInfo.InvariantCulture, out int milliseconds) || milliseconds <= 0)
                throw new InvalidOperationException("ASSETSTUDIO_DXC_TIMEOUT_MS must specify a positive number of milliseconds.");
            deadline.CancelAfter(milliseconds);
        }
        var folder = Directory.CreateTempSubdirectory("assetstudio-dxc-");
        string source = Path.Combine(folder.FullName, "shader.hlsl");
        string output = Path.Combine(folder.FullName, "shader.dxil");
        try
        {
            await File.WriteAllTextAsync(source, hlsl, deadline.Token).ConfigureAwait(false);
            var start = new ProcessStartInfo(executable)
            {
                WorkingDirectory = folder.FullName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                ArgumentList = { "-T", profile, "-E", entry, "-HV", "2018", "-Ges", "-O3", "-Fo", output, source }
            };
            using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start DXC for {profile}.");
            var errors = process.StandardError.ReadToEndAsync();
            var messages = process.StandardOutput.ReadToEndAsync();
            try
            {
                await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill();
                await process.WaitForExitAsync().ConfigureAwait(false);
                throw;
            }
            await Task.WhenAll(errors, messages).ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new InvalidDataException($"DXC {profile} {entry} failed ({process.ExitCode}): {errors.Result} {messages.Result}");
            return await File.ReadAllBytesAsync(output, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException($"DXC {profile} reached the configured compilation deadline.", ex);
        }
        finally
        {
            File.Delete(output);
            File.Delete(source);
            folder.Delete();
        }
    }
}
