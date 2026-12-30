using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.Shaders.Preparation;
using AssetStudio.Shaders.SpirV;

namespace AssetStudio.Avalonia.ViewModels;

public sealed partial class ShaderInspectionViewModel : ViewModelBase, IDisposable
{
    private readonly PreviewSessionViewModel _session;
    private readonly Action<Action> _dispatch;
    private readonly AsyncPreviewRequestCoordinator _requests = new();
    private ShaderInspectionService? _service;
    private LocalizationService? _localization;
    private IDialogService? _dialogs;
    private bool _disposed, _open, _updating;
    private Shader? _shader;
    private ShaderVariantDiagnosticReport? _preview;
    private InspectionInput? _input;
    private InspectionDocument? _document;
    private IReadOnlyList<InspectionPass> _passes = [];
    private IReadOnlyList<InspectionVariant> _variants = [];
    private IReadOnlyList<InspectionInput> _stages = [];
    private IReadOnlyList<string> _entries = [];
    private int _pass = -1, _variant = -1, _stage = -1, _entry = -1, _symbol = -1;
    private int _output;
    private string _status = "", _text = "";

    internal ShaderInspectionViewModel(PreviewSessionViewModel session, Action<Action> dispatch)
    {
        _session = session;
        _dispatch = dispatch;
        _session.ComputeShaderPreview.PropertyChanged += ComputeChanged;
        OpenCommand = new RelayCommand(Open);
        CloseCommand = new RelayCommand(Close);
        CopyCommand = new AsyncRelayCommand(CopyAsync, CanExport, onException: ShowError);
        SaveCommand = new AsyncRelayCommand(SaveAsync, CanExport, onException: ShowError);
        PinCommand = new RelayCommand(TogglePin, () => HasPinnedText || _document != null);
        CopyReportCommand = new AsyncRelayCommand(CopyReportAsync, CanReport, onException: ShowError);
        TestCommand = new AsyncRelayCommand(token => RunTestAsync(false, token), CanTest, onException: ShowError);
        CompareCommand = new AsyncRelayCommand(token => RunTestAsync(true, token), CanTest, onException: ShowError);
        DispatchCommand = new AsyncRelayCommand(token => RunTestAsync(false, token, dispatch: true),
            () => CanTest() && IsCompute && DispatchAsync != null, onException: ShowError);
        GlesCommand = new AsyncRelayCommand(token => RunTestAsync(false, token, gles: true),
            () => CanTest() && CanRunGles && _present != null && _glesWork?.IsCompleted != false, onException: ShowError);
        ResetCommand = new RelayCommand(() =>
        {
            ResetTest();
            if (_output == (int)InspectionOutput.Report) Inspect();
        }, () => HasTestResult || _testing);
        ApplySpecializationsCommand = new RelayCommand(ApplySpecializations, () => _input?.Stage != null && !_testing);
    }

    internal void Configure(IDialogService dialogs, LocalizationService localization)
    {
        if (_localization != null)
            _localization.CultureChanged -= CultureChanged;
        _dialogs = dialogs;
        _localization = localization;
        localization.CultureChanged += CultureChanged;
        RefreshLabels();
    }

    internal Task Pending { get; private set; } = Task.CompletedTask;
    public RelayCommand OpenCommand { get; }
    public RelayCommand CloseCommand { get; }
    public AsyncRelayCommand CopyCommand { get; }
    public AsyncRelayCommand SaveCommand { get; }
    public ComputeShaderPreviewViewModel Compute => _session.ComputeShaderPreview;
    public string OpenLabel => L("Open");
    public string CopyLabel => L("Copy");
    public string SaveLabel => L("Save");
    public string CloseLabel => L("Close");
    public string ResourceLabel => L("Resource");
    public string EntryLabel => L("Entry");
    public string StageLabel => L("Stage");
    public string VariantLabel => L("Variant");
    public string PassLabel => L("Pass");
    public IReadOnlyList<string> Outputs => [L("Reflection"), L("Original"), L("Disassembly"), "GLSL", "GLSL ES 3.1", "HLSL", "MSL",
        L("Diagnostics"), L("Report"), L("ResourceMap"), "GLSL ES 3.0", .. (_shader?.m_Script is { Length: > 0 } ? new[] { "ShaderLab" } : Array.Empty<string>())];

    public bool IsOpen { get => _open; private set => SetProperty(ref _open, value); }
    public string Text { get => _text; private set => SetProperty(ref _text, value); }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public IReadOnlyList<string> Passes => _passes.Select(static p => p.Label).ToArray();
    public IReadOnlyList<string> Variants => _variants.Select(static v => v.Label).ToArray();
    public IReadOnlyList<string> Stages => _stages.Select(static s => s.Label).ToArray();
    public IReadOnlyList<string> Entries => _entries;
    public IReadOnlyList<string> Resources => _document?.Symbols.Select(static s => s.Label).ToArray() ?? [];
    public bool HasPasses => _passes.Count > 0;
    public bool HasVariants => _variants.Count > 0;
    public bool HasStages => _stages.Count > 0;
    public bool HasEntries => _entries.Count > 0;
    public bool HasResources => _document?.Symbols.Count > 0;
    public int Start => SelectedSymbol?.Offset ?? 0;
    public int End => Start + (SelectedSymbol?.Length ?? 0);
    private InspectionSymbol? SelectedSymbol => _document is { } doc && (uint)_symbol < (uint)doc.Symbols.Count ? doc.Symbols[_symbol] : null;
    private string? Entry => (uint)_entry < (uint)_entries.Count ? _entries[_entry] : null;

    public int PassIndex
    {
        get => _pass;
        set
        {
            if (!Select(ref _pass, value, _passes.Count, nameof(PassIndex))) return;
            _preview = null;
            LoadPass();
        }
    }

    public int VariantIndex
    {
        get => _variant;
        set { if (Select(ref _variant, value, _variants.Count, nameof(VariantIndex))) LoadVariant(); }
    }

    public int StageIndex
    {
        get => _stage;
        set { if (Select(ref _stage, value, _stages.Count, nameof(StageIndex))) SetInput(_stages[value]); }
    }

    public int EntryIndex
    {
        get => _entry;
        set { if (Select(ref _entry, value, _entries.Count, nameof(EntryIndex))) { ResetTest(); Inspect(); } }
    }

    public int OutputIndex
    {
        get => _output;
        set { if (Select(ref _output, value, Outputs.Count, nameof(OutputIndex))) Inspect(); }
    }

    public int ResourceIndex
    {
        get => _symbol;
        set
        {
            if (!Select(ref _symbol, value, _document?.Symbols.Count ?? 0, nameof(ResourceIndex)))
                return;
            OnPropertyChanged(nameof(Start));
            OnPropertyChanged(nameof(End));
        }
    }

    private bool Select(ref int field, int value, int count, string name) =>
        IsOpen && !_updating && (uint)value < (uint)count && SetProperty(ref field, value, name);

    private void Open()
    {
        if (_disposed)
            return;
        Close();
        _output = (int)InspectionOutput.Reflection;
        IsOpen = true;
        Notify(nameof(Outputs), nameof(OutputIndex));
        if (_session.ActiveKind == PreviewSurfaceKind.ComputeShader)
        {
            LoadKernel();
            return;
        }
        var selection = CaptureSelection();
        _preview = _session.ActiveKind is PreviewSurfaceKind.Shader or PreviewSurfaceKind.Material
            ? _session.ShaderPreview.VariantDiagnostics?.FirstOrDefault() : null;
        Queue(token =>
        {
            var (shader, material) = selection(token);
            return (shader, material, passes: ShaderInspectionCatalog.ListPasses(shader, token));
        }, result =>
        {
            _shader = result.shader;
            _materialName = result.material;
            Notify(nameof(Outputs), nameof(OutputIndex));
            _passes = result.passes;
            _pass = _passes.Count == 0 ? -1 : PreferredPass();
            Notify(nameof(Passes), nameof(HasPasses), nameof(PassIndex));
            LoadPass();
        });
    }

    private int PreferredPass()
    {
        if (_preview is { } preview)
        {
            int match = -1;
            for (int i = 0; i < _passes.Count; ++i)
            {
                var pass = _passes[i];
                if (pass.SubShader == preview.SubShaderIndex && pass.Platform?.ToString() == preview.Platform && pass.Name == preview.PassName)
                {
                    if (match >= 0) return -1;
                    match = i;
                }
            }
            return match;
        }
        return 0;
    }

    private void LoadPass()
    {
        ResetVariants();
        if (_shader is not { } shader || _pass < 0)
        {
            ShowStoredScript();
            if (_preview != null) Status = L("NoMatch");
            return;
        }
        var pass = _passes[_pass];
        Queue(token => ShaderInspectionCatalog.Extract(shader, pass, token), variants =>
        {
            if (variants.Count == 0)
            {
                ShowStoredScript();
                return;
            }
            _variants = variants;
            int selected = ShaderInspectionCatalog.MatchVariant(variants, _preview);
            _variant = _preview == null ? 0 : selected;
            Notify(nameof(Variants), nameof(HasVariants), nameof(VariantIndex));
            if (_variant < 0)
            {
                Status = L("NoMatch");
                return;
            }
            LoadVariant();
        });
    }

    private void ShowStoredScript()
    {
        if (_shader?.m_Script is not { Length: > 0 } script)
        {
            Status = L("Unavailable");
            return;
        }
        _input ??= new InspectionInput(_shader.DisplayName, "ShaderLab", null, ShaderIrFormat.Unknown, script, null);
        if ((InspectionOutput)_output != InspectionOutput.ShaderLab)
        {
            Status = L("Unavailable");
            return;
        }
        Queue(token =>
        {
            token.ThrowIfCancellationRequested();
            return new UTF8Encoding(false, true).GetString(script);
        }, text => Publish(new(text, "ShaderLab", ".shader", [])));
    }

    private void LoadVariant()
    {
        _stages = _variants[_variant].Stages;
        _stage = 0;
        Notify(nameof(Stages), nameof(HasStages), nameof(StageIndex));
        SetInput(_stages[_stage]);
    }

    private void LoadKernel()
    {
        var compute = _session.ComputeShaderPreview;
        if (compute.SelectedKernelVariant is not { } variant || compute.SelectedVariant is not { } platform ||
            compute.SelectedKernelParent is not { } parent)
        {
            ResetVariants();
            Status = L("NoKernel");
            return;
        }
        SetInput(ShaderInspectionCatalog.Compute(compute.ShaderName, platform.Index, parent.Index, variant.KernelVariant)
            with { ComputeReport = compute.CurrentReport });
    }

    private void ComputeChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (IsOpen && _session.ActiveKind == PreviewSurfaceKind.ComputeShader &&
            e.PropertyName == nameof(ComputeShaderPreviewViewModel.SelectedKernelVariant))
            LoadKernel();
    }

    private void SetInput(InspectionInput input)
    {
        ResetTest();
        Specializations = "";
        _inspectionProfile = null;
        _input = input with { MaterialName = _materialName };
        OnPropertyChanged(nameof(GlesLabel));
        OnPropertyChanged(nameof(IsCompute));
        OnPropertyChanged(nameof(HasGlesProfile));
        _entries = [];
        _entry = -1;
        Notify(nameof(Entries), nameof(HasEntries), nameof(EntryIndex));
        Inspect();
    }

    private void Inspect()
    {
        if (_input is not { } input)
            return;
        var output = (InspectionOutput)_output;
        string? entry = Entry;
        if (input.Stage == null || output == InspectionOutput.ShaderLab)
        {
            _requests.CancelCurrent();
            ClearResult();
            ShowStoredScript();
            return;
        }
        var route = GraphicsRouting.Current;
        var test = TestResult;
        var profile = _inspectionProfile;
        Queue(token =>
        {
            if (output == InspectionOutput.Report)
                return new InspectionResult([], entry, ShaderInspectionService.ExecutionReport(input, entry, route, token, profile, test), null);
            var service = _service ??= new ShaderInspectionService(ShaderArtifactShareHub.Default);
            return service.Inspect(input, output, entry, token);
        }, result =>
        {
            if (result.Entries.Count > 0)
            {
                _entries = result.Entries;
                _entry = result.Entry is null ? -1 : Array.IndexOf(_entries.ToArray(), result.Entry);
                Notify(nameof(Entries), nameof(HasEntries), nameof(EntryIndex));
            }
            if (result.Document is { } document)
                Publish(document);
            else
                Status = result.Diagnostic ?? L("Unavailable");
        });
    }

    private void Publish(InspectionDocument document)
    {
        _document = document;
        if (document.Generated) _inspectionProfile = document.Profile;
        Text = document.Text;
        Status = $"{_materialName ?? _input?.AssetName} · {_input?.Variant} · {document.Profile} · {(document.Generated ? L("Generated") : Outputs[_output])}";
        Notify(nameof(Resources), nameof(HasResources));
        UpdateCommands();
    }

    private void Queue<T>(Func<CancellationToken, T> work, Action<T> apply)
    {
        ClearResult();
        Status = L("Preparing");
        var token = _requests.BeginNewRequest(out long request);
        Pending = RunAsync();
        async Task RunAsync()
        {
            try
            {
                var value = await Task.Run(() => work(token), token).WaitAsync(token).ConfigureAwait(false);
                _dispatch(() =>
                {
                    if (IsOpen && !token.IsCancellationRequested && _requests.IsCurrent(request))
                        apply(value);
                });
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error)
            {
                _dispatch(() =>
                {
                    if (IsOpen && !token.IsCancellationRequested && _requests.IsCurrent(request))
                        ShowError(error);
                });
            }
        }
    }

    private void ShowError(Exception error) => Status = error is ShaderFault fault
        ? JsonSerializer.Serialize(fault.Issue)
        : error.Message;

    private bool CanExport() => _dialogs != null && _document != null && _input != null && IsOpen;

    private async Task CopyAsync()
    {
        if (_dialogs is null || _document is not { } doc)
            return;
        bool copied = await _dialogs.CopyTextToClipboardAsync(doc.Text);
        if (ReferenceEquals(doc, _document))
            Status = copied ? L("Copied") : (_localization ?? LocalizationService.Default).GetString("PerfDiag.StatusCopyUnavailable");
    }

    private async Task SaveAsync(CancellationToken token)
    {
        if (_dialogs is null || _document is not { } doc || _input is not { } input)
            return;
        string? entry = Entry;
        var output = (InspectionOutput)_output;
        var folder = await _dialogs.PickOpenFolderAsync(new FolderPickerRequest(L("Save")));
        if (string.IsNullOrEmpty(folder) || !ReferenceEquals(doc, _document))
            return;
        string path = await Task.Run(() => ShaderInspectionExport.SaveAsync(folder,
            ShaderInspectionExport.FileName(input, entry, output, doc), doc.Text, token), token);
        if (ReferenceEquals(doc, _document))
            Status = $"{L("Saved")} · {path}";
    }

    private void ResetVariants()
    {
        ResetTest();
        _requests.CancelCurrent();
        _input = null;
        OnPropertyChanged(nameof(IsCompute));
        OnPropertyChanged(nameof(HasGlesProfile));
        Specializations = "";
        _variants = [];
        _stages = [];
        _entries = [];
        _variant = _stage = _entry = -1;
        Notify(nameof(Variants), nameof(HasVariants), nameof(VariantIndex), nameof(Stages), nameof(HasStages),
            nameof(StageIndex), nameof(Entries), nameof(HasEntries), nameof(EntryIndex));
        ClearResult();
    }

    private void ClearResult()
    {
        _document = null;
        _symbol = -1;
        Text = "";
        Status = "";
        Notify(nameof(Resources), nameof(HasResources), nameof(ResourceIndex), nameof(Start), nameof(End));
        UpdateCommands();
    }

    private void UpdateCommands()
    {
        SaveCommand.NotifyCanExecuteChanged();
        CopyCommand.NotifyCanExecuteChanged();
        UpdateInspectionCommands();
    }

    internal void Close()
    {
        if (_disposed || !IsOpen)
            return;
        IsOpen = false;
        _shader = null;
        _materialName = null;
        _inspectionProfile = null;
        ClearPin();
        _preview = null;
        _passes = [];
        _pass = -1;
        Notify(nameof(Passes), nameof(HasPasses), nameof(PassIndex));
        ResetVariants();
    }

    private string L(string key) => (_localization ?? LocalizationService.Default).GetString("ShaderCode." + key);

    private void Notify(params ReadOnlySpan<string> names)
    {
        _updating = true;
        try
        {
            foreach (var name in names)
                OnPropertyChanged(name);
        }
        finally { _updating = false; }
    }

    private void CultureChanged(object? sender, CultureChangedEventArgs args) => _dispatch(RefreshLabels);

    private void RefreshLabels() => Notify(nameof(OpenLabel), nameof(SaveLabel), nameof(CopyLabel), nameof(CloseLabel),
        nameof(ResourceLabel), nameof(EntryLabel), nameof(StageLabel), nameof(PassLabel), nameof(VariantLabel),
        nameof(Outputs), nameof(OutputIndex), nameof(PinLabel), nameof(TestLabel), nameof(CompareLabel), nameof(ResetLabel),
        nameof(CopyReportLabel), nameof(SpecializationLabel), nameof(ApplyLabel), nameof(DispatchLabel),
        nameof(GroupsLabel), nameof(WordsLabel), nameof(GlesLabel), nameof(GlesProfileLabel), nameof(GlesAttachmentLabel));

    public void Dispose()
    {
        if (_disposed)
            return;
        Close();
        _disposed = true;
        _session.ComputeShaderPreview.PropertyChanged -= ComputeChanged;
        if (_localization != null)
            _localization.CultureChanged -= CultureChanged;
        _requests.Dispose();
    }
}
