using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.ProjectStorage;

namespace AssetStudio.Avalonia.ViewModels;

public sealed class GraphicsSettingsViewModel : ViewModelBase, IDisposable
{
    private readonly LocalizationService _language;
    private readonly GraphicsSession _session;
    private readonly Func<GraphicsRoute, CancellationToken, GraphicsProbeResult> _probe;
    private readonly ShaderPreviewBackendKind?[] _backends;
    private Action<GraphicsPreferences>? _persist;
    private Action? _refresh;
    private string? _warning;
    private int _backend, _policy;
    private string _status = "";
    private bool _busy;
    private long _revision;
    private GraphicsProbeResult? _active;
    internal Func<Task>? ShowDialogAsync { get; set; }
    internal Func<GraphicsProbeResult, CancellationToken, Task>? PresentAsync { get; set; }
    internal Func<GraphicsRoute, CancellationToken, Task>? ValidatePreviewAsync { get; set; }
    internal Func<CancellationToken, Task>? PrepareSceneChangeAsync { get; set; }
    internal Func<ShaderPreviewBackendKind, CancellationToken, Task>? ApplySceneAsync { get; set; }
    internal Action? RestoreScene { get; set; }
    internal Func<SceneShaderRoutes?>? GetSceneRoutes { get; set; }
    internal Func<(OpenGlDesktopProfile Profile, Scene3DShaderPresentationPath Path, long Frames)?>? GetSceneOpenGl { get; set; }
    internal Func<(string Device, Scene3DShaderPresentationPath Path, long Frames)?>? GetSceneDirect3D12 { get; set; }
    internal event Action? CloseRequested;
    private int _cause;
    public bool HasScene => GetSceneRoutes?.Invoke() != null;
    public string[] Causes => [L("Sem desenho", "Not drawn"), L("Direto", "Direct"),
        L("Traduzido", "Translated"), L("Aproximado", "Approximate"), L("Rejeitado", "Rejected"),
        L("Sem confirmação", "Unconfirmed")];
    public string SceneSummary
    {
        get
        {
            if (GetSceneRoutes?.Invoke() is not { } routes) return "";
            var counts = routes.Counts;
            int[] totals = [counts.NotDrawn, counts.Direct, counts.Translated, counts.Approximate, counts.Rejected, counts.Unconfirmed];
            string presentation = GetSceneOpenGl?.Invoke() is { } gl
                ? $"{DescribeContext(gl.Profile)}\n{L("Apresentação da cena", "Scene presentation")} · {gl.Path} · " +
                    (gl.Frames == 0 ? L("aguardando imagem", "awaiting frame") : $"{gl.Frames} {L("quadros", "frames")}") + Environment.NewLine
                : "";
            if (GetSceneDirect3D12?.Invoke() is { } d3d12)
            {
                string transport = d3d12.Path switch
                {
                    Scene3DShaderPresentationPath.D3D12Readback => L("Leitura pela CPU", "CPU readback"),
                    Scene3DShaderPresentationPath.D3D12CompositionCopy => L("Cópia na GPU via Direct3D 11", "GPU copy via Direct3D 11"),
                    _ => L("Aguardando imagem", "Awaiting frame")
                };
                presentation = $"{d3d12.Device}\n{transport} · {d3d12.Frames} {L("quadros", "frames")}" + Environment.NewLine;
            }
            return presentation + L("Cena · desenhos preparados", "Scene · prepared draws") + Environment.NewLine +
                string.Join(" · ", Causes.Select((label, i) => $"{label} {totals[i]}"));
        }
    }
    public int CauseIndex
    {
        get => _cause;
        set
        {
            if (value >= 0 && value < Causes.Length && SetProperty(ref _cause, value))
                OnPropertyChanged(nameof(SceneItems));
        }
    }
    public IEnumerable<string> SceneItems => GetSceneRoutes?.Invoke()?.Filter((SceneShaderPath)_cause)
        .Select(item => $"#{item.ObjectIndex} · {L("Material", "Material")} {item.MaterialKey} · {item.Program?.Profile} {item.Program?.Reason}") ?? [];

    internal GraphicsSettingsViewModel(LocalizationService language, GraphicsSession? session = null,
        Func<GraphicsRoute, CancellationToken, GraphicsProbeResult>? probe = null)
        : this(language, session ?? GraphicsRouting.Session, probe ?? GraphicsConfigurationProbe.Test, OperatingSystem.IsWindows())
    {
    }

    internal GraphicsSettingsViewModel(LocalizationService language, GraphicsSession session,
        Func<GraphicsRoute, CancellationToken, GraphicsProbeResult> probe, bool windows)
    {
        _language = language;
        _session = session;
        _probe = probe;
        _backends = new ShaderPreviewBackendKind?[] { null }.Concat(
            ShaderPreviewRendererFactory.GetAllBuiltInBackends()
                .Where(b => windows || b.Kind is not (ShaderPreviewBackendKind.Direct3D11 or ShaderPreviewBackendKind.Direct3D12))
                .Select(b => (ShaderPreviewBackendKind?)b.Kind)).Distinct().ToArray();
        OpenCommand = new AsyncRelayCommand(OpenAsync);
        ApplyCommand = new AsyncRelayCommand(token => CheckAsync(true, token));
        TestCommand = new AsyncRelayCommand(token => CheckAsync(false, token));
        TestMetalCommand = new AsyncRelayCommand(token => CheckAsync(false, token, metal: true));
        CancelCommand = new RelayCommand(Cancel);
        DefaultsCommand = new RelayCommand(() => Select(default));
        language.CultureChanged += CultureChanged;
    }

    public AsyncRelayCommand OpenCommand { get; }
    public AsyncRelayCommand ApplyCommand { get; }
    public AsyncRelayCommand TestCommand { get; }
    public AsyncRelayCommand TestMetalCommand { get; }
    public bool CanProbeMetal => OperatingSystem.IsMacOS();
    public string TestMetalLabel => L("Testar Metal experimental", "Test experimental Metal");
    public RelayCommand CancelCommand { get; }
    public RelayCommand DefaultsCommand { get; }
    public bool IsBusy { get => _busy; private set => SetProperty(ref _busy, value); }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public int RendererIndex
    {
        get => _backend;
        set { if ((uint)value < _backends.Length && SetProperty(ref _backend, value)) Changed(); }
    }
    public int PolicyIndex
    {
        get => _policy;
        set { if (Enum.IsDefined((ShaderTranslationPolicy)value) && SetProperty(ref _policy, value)) Changed(); }
    }
    internal GraphicsPreferences Selected => new(_backends[_backend], (ShaderTranslationPolicy)_policy);

    private string L(string pt, string en) => _language.CurrentCulture.TwoLetterISOLanguageName == "pt" ? pt : en;
    public string Title => L("Gráficos e shaders", "Graphics and shaders");
    public string RendererLabel => L("Renderizador do preview", "Preview renderer");
    public string PolicyLabel => L("Tradução de shaders", "Shader translation");
    public string ApplyLabel => L("Aplicar", "Apply");
    public string TestLabel => L("Testar configuração", "Test configuration");
    public string CancelLabel => L("Cancelar", "Cancel");
    public string DefaultsLabel => L("Restaurar padrões", "Restore defaults");
    public string[] Renderers => _backends.Select(Name).ToArray();
    public string[] Policies => [L("Compatibilidade", "Compatibility"), L("Automática", "Automatic"),
        L("Preferir tradução própria", "Prefer built-in translation"), L("Exigir tradução própria", "Require built-in translation")];
    public string Explanation => Selected.Policy switch
    {
        ShaderTranslationPolicy.Compatibility => L("Mantém o comportamento anterior e as conversões necessárias.", "Keep the previous behavior and required conversions."),
        ShaderTranslationPolicy.Automatic => L("Prioriza o programa direto. Só usa traduções verificadas para o dispositivo.", "Prefer the direct program. Only verified translations are eligible."),
        ShaderTranslationPolicy.Prefer => L("Experimental. Tenta traduzir e informa quando usa uma rota compatível.", "Experimental. Try translation first and report any compatible alternative."),
        _ => L("Diagnóstico. Mostra um erro se a tradução não puder ser executada.", "Diagnostic. Report an error if the translation cannot run.")
    };
    public string Current
    {
        get
        {
            var route = _session.Capture();
            var latest = route.LastExecution;
            string active = latest != null
                ? (_active?.Backend == latest.Backend ? $"{_active.Api} · {_active.Adapter}" : Name(latest.Backend))
                : _active != null ? Describe(_active) : Name(route.Backend);
            string origin = !string.IsNullOrEmpty(route.EnvironmentBackend) || route.LegacySource
                ? L(" · definido pelo ambiente", " · environment override") : "";
            string detail = latest == null ? "" : $"\n{latest.Stage} · {latest.Origin} → {latest.Profile} {latest.Reason}";
            return $"{L("Sessão", "Session")} · {active} · {Policies[(int)route.Policy]}{origin}{detail}";
        }
    }

    private string Name(ShaderPreviewBackendKind? kind) => kind switch
    {
        null => L("Automático", "Automatic"),
        ShaderPreviewBackendKind.Direct3D11 => "Direct3D 11",
        ShaderPreviewBackendKind.Direct3D12 => "Direct3D 12",
        _ => kind.ToString()!
    };

    private string Describe(GraphicsProbeResult result) => result.Direct3D12 is { } d3d12
        ? $"{d3d12}\n{L("Teste", "Probe")} · {result.Profile} · {L("Leitura pela CPU", "CPU readback")}"
        : result.OpenGl is { } gl
        ? $"{DescribeContext(gl)}\n{L("Teste", "Probe")} · {result.Profile}"
        : $"{result.Api} · {result.Adapter} · {(result.Capabilities.IsSoftwareRenderer ? "Software" : "Hardware")} · {result.Profile}";

    private string DescribeContext(OpenGlDesktopProfile gl)
    {
        string translation = gl.GeneratedGraphics ? L("disponível", "available") : L("requer OpenGL 4.5, GLSL 4.50 e clip control", "requires OpenGL 4.5, GLSL 4.50 and clip control");
        string compute = gl.NativeCompute ? L("disponível", "available") : L("indisponível", "unavailable");
        return $"{gl.Renderer} · {(gl.IsSoftware ? "Software" : "Hardware")}\n" +
            $"{gl.Api} · OpenGL {gl.Major}.{gl.Minor} {gl.ContextProfile} · GLSL {gl.ShadingLanguage}\n" +
            $"SPIR-V → GLSL · {translation} · {L("Compute nativo", "Native compute")} · {compute}";
    }

    internal void Configure(AppSettings settings, Action<GraphicsPreferences> persist, Action refresh)
    {
        _persist = persist;
        _refresh = refresh;
        var preferences = GraphicsPreferences.Read(settings, out _warning);
        if (Array.IndexOf(_backends, preferences.Renderer) < 0)
            _warning = $"{preferences.Renderer} · {L("indisponível neste sistema", "unavailable on this system")}";
        _session.Set(preferences);
        Select(preferences);
    }

    private void CultureChanged(object? sender, CultureChangedEventArgs e) => OnPropertyChanged(string.Empty);
    private void Changed()
    {
        ++_revision;
        Status = "";
        OnPropertyChanged(nameof(Explanation));
    }

    private void Select(GraphicsPreferences preferences)
    {
        RendererIndex = Math.Max(0, Array.IndexOf(_backends, preferences.Renderer));
        PolicyIndex = (int)preferences.Policy;
        Changed();
        OnPropertyChanged(nameof(Current));
    }

    private async Task OpenAsync()
    {
        Select(_session.Preferences);
        OnPropertyChanged(nameof(HasScene));
        OnPropertyChanged(nameof(SceneSummary));
        OnPropertyChanged(nameof(SceneItems));
        var active = _session.Capture();
        Status = active.Error ?? _warning ?? active.Warning ?? "";
        if (ShowDialogAsync != null) await ShowDialogAsync();
    }

    internal async Task CheckAsync(bool apply, CancellationToken token, bool metal = false)
    {
        if (IsBusy) return;
        IsBusy = true;
        var revision = ++_revision;
        var selected = Selected;
        var route = _session.Capture(selected) with { Token = token };
        try
        {
            if (apply && !string.IsNullOrEmpty(route.EnvironmentBackend) && route.Backend != selected.Renderer)
                throw new InvalidOperationException(L("O ambiente fixou o renderizador em ", "The environment selected ") +
                    route.EnvironmentBackend + ".");
            Status = L("Desenhando e verificando os pixels…", "Drawing and checking pixels…");
            var candidate = await Task.Run(() => metal
                ? GraphicsConfigurationProbe.TestMetal(token) : _probe(route, token), token);
            if (revision != _revision) return;
            token.ThrowIfCancellationRequested();
            if (!metal && route.Backend is { } requested && requested != candidate.Backend)
                throw new InvalidOperationException($"{Name(requested)} ≠ {Name(candidate.Backend)}");
            if (candidate.Backend == ShaderPreviewBackendKind.Direct3D12 && candidate.Capabilities.IsSoftwareRenderer)
                throw new InvalidOperationException(L("Direct3D 12 requer uma GPU para este teste.", "This Direct3D 12 test requires a GPU."));
            GraphicsConfigurationProbe.Verify(candidate.Pixels);
            if (PresentAsync != null) await PresentAsync(candidate, token);
            if (apply && ValidatePreviewAsync != null) await ValidatePreviewAsync(route, token);
            token.ThrowIfCancellationRequested();
            if (revision != _revision) return;
            Status = $"{Describe(candidate)}\n{L("Todos os pixels conferem", "All pixels verified")} · {candidate.Size} × {candidate.Size}";
            if (!apply) return;
            var previous = _session.Preferences;
            if (previous != selected || _warning != null)
            {
                if (_persist == null) throw new InvalidOperationException("Settings storage is unavailable.");
                if (PrepareSceneChangeAsync != null)
                {
                    long current = _session.Generation;
                    await PrepareSceneChangeAsync(token);
                    token.ThrowIfCancellationRequested();
                    if (revision != _revision || current != _session.Generation) return;
                }
                _session.Set(selected);
                long generation = _session.Generation;
                try
                {
                    _refresh?.Invoke();
                    if (ApplySceneAsync != null)
                    {
                        Status = L("Aguardando a primeira imagem da cena…", "Waiting for the first scene frame…");
                        await ApplySceneAsync(candidate.Backend, token);
                    }
                    token.ThrowIfCancellationRequested();
                    if (revision != _revision || generation != _session.Generation)
                        throw new OperationCanceledException(token);
                    _persist(selected);
                }
                catch
                {
                    if (generation == _session.Generation)
                    {
                        _session.Set(previous);
                        try { _refresh?.Invoke(); }
                        finally { RestoreScene?.Invoke(); }
                    }
                    OnPropertyChanged(nameof(Current));
                    throw;
                }
            }
            _warning = null;
            _active = candidate;
            OnPropertyChanged(nameof(Current));
            CloseRequested?.Invoke();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (revision == _revision) Status = $"{L("Configuração não aplicada", "Configuration not applied")} · {error.Message}";
        }
        finally { IsBusy = false; }
    }

    internal void Abandon()
    {
        TestCommand.Cancel();
        TestMetalCommand.Cancel();
        ApplyCommand.Cancel();
        Select(_session.Preferences);
    }

    private void Cancel()
    {
        Abandon();
        CloseRequested?.Invoke();
    }

    public void Dispose()
    {
        _language.CultureChanged -= CultureChanged;
        Abandon();
        ShowDialogAsync = null;
        PresentAsync = null;
        ValidatePreviewAsync = null;
        GetSceneRoutes = null;
        GetSceneOpenGl = null;
        GetSceneDirect3D12 = null;
        PrepareSceneChangeAsync = null;
        ApplySceneAsync = null;
        RestoreScene = null;
        _persist = null;
        _refresh = null;
    }
}
