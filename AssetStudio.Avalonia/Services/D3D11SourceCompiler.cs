using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services.Shaders.Caching;

namespace AssetStudio.Avalonia.Services;

internal sealed class D3D11SourceCompiler
{
    private readonly record struct Key(ShaderContentDigest Text, string Profile, string Entry, uint Flags);
    private readonly ConcurrentDictionary<Key, Lazy<Task<byte[]>>> _inFlight = new();

    [DllImport("d3dcompiler_47.dll", ExactSpelling = true, CharSet = CharSet.Ansi)]
    private static extern int D3DCompile(byte[] source, nuint length, nint name, nint defines, nint include,
        string entry, string target, uint flags, uint effectFlags, out nint binary, out nint errors);

    internal static byte[] Compile(string source, string profile, string entry = "main")
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("D3DCompile requires Windows.");
        var token = GraphicsRouting.Current.Token;
        token.ThrowIfCancellationRequested();
        var hub = ShaderArtifactShareHub.Default;
        var bytes = Encoding.UTF8.GetBytes(source);
        var key = new Key(ShaderContentDigest.Compute(bytes), profile, entry, 0);
        var cache = hub.GetOrCreateCache<Key, byte[]>("preview.d3d11.sm5.v1");
        if (cache.TryGet(key, out var cached))
            return cached;
        var compiler = hub.GetOrCreateCache<int, D3D11SourceCompiler>("preview.d3d11.compilers")
            .GetOrAdd(0, static _ => new D3D11SourceCompiler(), static _ => IntPtr.Size);
        var deadline = Environment.GetEnvironmentVariable("ASSETSTUDIO_SHADER_FIRST_FRAME_MS");
        TimeSpan timeout = Timeout.InfiniteTimeSpan;
        if (!string.IsNullOrEmpty(deadline))
        {
            if (!uint.TryParse(deadline, out var milliseconds) || milliseconds is 0 or uint.MaxValue)
                throw new ArgumentException("Invalid ASSETSTUDIO_SHADER_FIRST_FRAME_MS.");
            timeout = TimeSpan.FromMilliseconds(milliseconds);
        }
        // D3DCompile cannot be interrupted. Only a waiting consumer is allowed
        // to publish a result. A timeout leaves the native call deduplicated.
        var work = compiler._inFlight.GetOrAdd(key, k => new Lazy<Task<byte[]>>(() => Task.Run(() =>
        {
            long start = Stopwatch.GetTimestamp();
            try { return Build(bytes, k); }
            finally
            {
                compiler._inFlight.TryRemove(k, out _);
                hub.Telemetry.RecordStage(ShaderPipelineStage.ShaderCompilation, Stopwatch.GetTimestamp() - start);
            }
        }))).Value;
        var compiled = work.WaitAsync(timeout, token).GetAwaiter().GetResult();
        token.ThrowIfCancellationRequested();
        return cache.GetOrAdd(key, _ => compiled, static code => code.LongLength);
    }

    private static byte[] Build(byte[] bytes, Key key)
    {
        int hr = D3DCompile(bytes, (nuint)bytes.Length, 0, 0, 0, key.Entry, key.Profile, key.Flags, 0,
            out var binary, out var errors);
        try
        {
            if (hr < 0 || binary == 0)
            {
                string detail = errors == 0 ? $"HRESULT {hr:X8}" : Encoding.UTF8.GetString(Read(errors)).TrimEnd('\0');
                throw new InvalidDataException($"D3DCompile {key.Profile}, {key.Entry}: {detail}");
            }
            return Read(binary);
        }
        finally
        {
            if (binary != 0) Marshal.Release(binary);
            if (errors != 0) Marshal.Release(errors);
        }
    }

    private static unsafe byte[] Read(nint blob)
    {
        var data = ((delegate* unmanaged[Stdcall]<nint, byte*>)D3D11Native.Slot(blob, 3))(blob);
        var length = ((delegate* unmanaged[Stdcall]<nint, nuint>)D3D11Native.Slot(blob, 4))(blob);
        return new ReadOnlySpan<byte>(data, checked((int)length)).ToArray();
    }
}
