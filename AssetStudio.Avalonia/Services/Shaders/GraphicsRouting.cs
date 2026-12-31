using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using AssetStudio.ProjectStorage;

namespace AssetStudio.Avalonia.Services;

internal enum ShaderTranslationPolicy { Compatibility, Automatic, Prefer, Require }

internal readonly record struct GraphicsPreferences(ShaderPreviewBackendKind? Renderer, ShaderTranslationPolicy Policy)
{
    internal static GraphicsPreferences Read(AppSettings settings, out string? warning)
    {
        warning = null;
        var requested = settings.GraphicsRenderer?.Trim();
        var renderer = ShaderPreviewRendererFactory.ParseBackendOverride(requested ?? "");
        if (!string.IsNullOrEmpty(requested) && renderer == null)
            warning = $"Unknown renderer '{requested}'.";
        var value = settings.ShaderTranslation?.Trim();
        var policy = ShaderTranslationPolicy.Compatibility;
        if (!string.IsNullOrEmpty(value) && (!Enum.TryParse(value, true, out policy) ||
            !Enum.IsDefined(policy) || !string.Equals(policy.ToString(), value, StringComparison.OrdinalIgnoreCase)))
        {
            warning = $"Unknown shader translation policy '{value}'.";
            policy = ShaderTranslationPolicy.Compatibility;
        }
        return new(renderer, policy);
    }

    internal void Write(AppSettings settings)
    {
        settings.GraphicsRenderer = Renderer?.ToString();
        settings.ShaderTranslation = Policy.ToString();
    }
}

internal sealed record ShaderExecutionRecord(ShaderPreviewBackendKind Backend, string Program, string Stage,
    string Origin, string Profile, bool Translated, string? Reason, bool Rejected, string? CompiledSourceDigest = null,
    string? SourceBytecodeDigest = null, string? PipelineBytecodeDigest = null);

internal sealed class ShaderExecutionLog
{
    private readonly ConcurrentDictionary<(ShaderPreviewBackendKind, string, string), ShaderExecutionRecord> _programs = new();
    private ShaderExecutionRecord? _last;

    internal ShaderExecutionRecord? Last => Volatile.Read(ref _last);
    internal ShaderExecutionRecord? Find(ShaderPreviewBackendKind backend, string program, string stage) =>
        _programs.TryGetValue((backend, program, stage), out var record) ? record : null;

    internal ShaderExecutionRecord? Find(string program, string stage)
    {
        if (Last is { } last && last.Program == program && last.Stage == stage) return last;
        foreach (var pair in _programs)
            if (pair.Key.Item2 == program && pair.Key.Item3 == stage) return pair.Value;
        return null;
    }

    internal ShaderExecutionRecord[] Snapshot() => _programs.Values.OrderBy(p => p.Program, StringComparer.Ordinal)
        .ThenBy(p => p.Stage, StringComparer.Ordinal).ToArray();

    internal void Report(ShaderExecutionRecord entry)
    {
        _programs[(entry.Backend, entry.Program, entry.Stage)] = entry;
        Volatile.Write(ref _last, entry);
    }
}

internal readonly record struct GraphicsDecision(ShaderPreviewBackendKind? Backend, bool Translate,
    ShaderTranslationPolicy Policy, string? Reason, bool Rejected)
{
    internal GraphicsDecision EnsureSupported()
    {
        if (Rejected) throw new NotSupportedException(Reason);
        return this;
    }
}

internal sealed record GraphicsRoute(ShaderPreviewBackendKind? Backend, ShaderTranslationPolicy Policy,
    long Generation = 0, bool LegacySource = false, string? Error = null, string? EnvironmentBackend = null,
    ShaderPreviewBackendKind? RequestedBackend = null)
{
    internal string? Warning { get; init; }
    internal bool SourceDisabled { get; init; }
    internal string? VerifiedComputeProgram { get; init; }
    internal CancellationToken Token { get; init; }
    internal ShaderExecutionLog Executions { get; init; } = new();
    internal ShaderExecutionRecord? LastExecution => Executions.Last;
    internal bool RequestsSource => Policy is ShaderTranslationPolicy.Prefer or ShaderTranslationPolicy.Require;
    internal bool UsesOpenGlSpirvSource => Backend == ShaderPreviewBackendKind.OpenGL && (LegacySource || RequestsSource);
    internal string? Setting => Error ?? Backend?.ToString();

    internal GraphicsRoute WithPolicy(ShaderTranslationPolicy? policy) =>
        this with { Policy = LegacySource || SourceDisabled ? Policy : policy ?? Policy, Executions = new() };

    internal void Report(ShaderPreviewBackendKind backend, string program, string stage, string origin,
        string profile, bool translated, string? reason = null, bool rejected = false, string? compiledSourceDigest = null,
        string? sourceBytecodeDigest = null, string? pipelineBytecodeDigest = null) =>
        Executions.Report(new(backend, program, stage, origin, profile, translated, reason, rejected, compiledSourceDigest,
            sourceBytecodeDigest, pipelineBytecodeDigest));

    internal GraphicsDecision Decide(bool nativeSpirv, ShaderPreviewBackendKind? pinned = null,
        ShaderPreviewBackendKind? available = null, bool supportsProfile = true, bool validatedTranslation = false)
    {
        var backend = Backend ?? pinned;
        if (Error != null) return Reject(Error);
        if (Backend.HasValue && pinned.HasValue && pinned != Backend)
            return Reject($"Preview backend '{Backend}' conflicts with '{pinned}'.");
        if (nativeSpirv && !backend.HasValue && !RequestsSource)
            backend = ShaderPreviewBackendKind.Vulkan;
        backend ??= available;
        bool source = backend is ShaderPreviewBackendKind.OpenGL or ShaderPreviewBackendKind.Direct3D11
            or ShaderPreviewBackendKind.Direct3D12;
        bool requested = RequestsSource || LegacySource ||
            (Policy == ShaderTranslationPolicy.Automatic && nativeSpirv && validatedTranslation);
        if (backend == ShaderPreviewBackendKind.Direct3D12 && requested && supportsProfile)
            supportsProfile = OperatingSystem.IsWindows() && D3D12ShaderCompiler.IsAvailable;
        bool translate = source && supportsProfile && requested;
        if (Policy == ShaderTranslationPolicy.Require && !translate)
            return Reject(!source ? $"{backend} does not execute a generated text profile for this preview."
                : $"The requested shader profile is unavailable on {backend}.");
        if (nativeSpirv && backend != ShaderPreviewBackendKind.Vulkan && !translate)
            return Reject($"Native SPIR-V requires Vulkan or a supported translation on '{backend}'.");
        string? reason = Policy == ShaderTranslationPolicy.Prefer && !translate
            ? $"Using the compatible program on {backend}. The requested text profile is unavailable." : null;
        return new(backend, translate, Policy, reason, false);

        GraphicsDecision Reject(string reason) => new(backend, false, Policy, reason, true);
    }
}

internal sealed class GraphicsSession
{
    private sealed record State(GraphicsPreferences Preferences, long Generation, ShaderExecutionLog Log);
    private State _state = new(default, 0, new());
    private readonly Func<string, string?> _read;
    private readonly object _sync = new();
    private (State? State, string? Backend, string? Source, GraphicsRoute? Route) _last;

    internal GraphicsSession(Func<string, string?>? read = null) => _read = read ?? Environment.GetEnvironmentVariable;
    // The window's graphics API is fixed when the Avalonia application is built.
    internal ShaderPreviewBackendKind? WindowsSurfaceBackend { get; set; }
    internal GraphicsPreferences Preferences => Volatile.Read(ref _state).Preferences;
    internal long Generation => Volatile.Read(ref _state).Generation;

    internal bool CanShareSurface(ShaderPreviewBackendKind? renderer) =>
        renderer != ShaderPreviewBackendKind.Direct3D12 &&
        (WindowsSurfaceBackend == null || renderer == WindowsSurfaceBackend);

    internal void Set(GraphicsPreferences preferences)
    {
        lock (_sync)
        {
            var state = _state;
            Volatile.Write(ref _state, new State(preferences, state.Generation + 1, new()));
            _last = default;
        }
    }

    internal GraphicsRoute Capture(GraphicsPreferences? temporary = null)
    {
        var raw = _read(ShaderPreviewRendererFactory.BackendOverrideEnvVar)?.Trim();
        var source = _read("ASSETSTUDIO_OPENGL_SPIRV_SOURCE")?.Trim();
        lock (_sync)
        {
            var state = _state;
            if (!temporary.HasValue && _last.State == state && _last.Backend == raw && _last.Source == source)
                return _last.Route!;
            var prefs = temporary ?? state.Preferences;
            var backend = prefs.Renderer;
            string? error = null;
            if (!string.IsNullOrEmpty(raw))
            {
                backend = ShaderPreviewRendererFactory.ParseBackendOverride(raw);
                if (backend == null) error = $"Unknown preview backend '{raw}'.";
            }
            if (source is not (null or "" or "0" or "1"))
                error = "ASSETSTUDIO_OPENGL_SPIRV_SOURCE accepts only 0 or 1.";
            bool legacy = source == "1" && backend == ShaderPreviewBackendKind.OpenGL;
            var policy = legacy ? ShaderTranslationPolicy.Compatibility :
                source == "0" && backend == ShaderPreviewBackendKind.OpenGL ? ShaderTranslationPolicy.Compatibility : prefs.Policy;
            var route = new GraphicsRoute(backend, policy, state.Generation, legacy, error, raw, prefs.Renderer)
            {
                Executions = temporary.HasValue ? new() : state.Log,
                SourceDisabled = source == "0" && backend == ShaderPreviewBackendKind.OpenGL,
                Warning = source == "1" && !legacy ? "ASSETSTUDIO_OPENGL_SPIRV_SOURCE=1 requires OpenGL." : null
            };
            if (!temporary.HasValue) _last = (state, raw, source, route);
            return route;
        }
    }
}

internal static class GraphicsRouting
{
    private static readonly AsyncLocal<GraphicsRoute?> Scoped = new();
    internal static GraphicsSession Session => ShaderPreviewRendererFactory.Default.Session;
    internal static GraphicsRoute Current => Scoped.Value ?? Session.Capture();

    internal static IDisposable Push(GraphicsRoute route)
    {
        var scope = new Restore(Scoped.Value);
        Scoped.Value = route;
        return scope;
    }

    private sealed class Restore(GraphicsRoute? previous) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (!_disposed) Scoped.Value = previous;
            _disposed = true;
        }
    }
}
