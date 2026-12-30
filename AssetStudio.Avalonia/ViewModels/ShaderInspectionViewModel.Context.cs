using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Editing;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.Services.Shaders.Preparation;

namespace AssetStudio.Avalonia.ViewModels;

public sealed partial class ShaderInspectionViewModel
{
    private Func<SelectedMeshMaterialHint?>? _selectedMaterial;
    private Func<SelectedMeshMaterialHint, CancellationToken, Material?>? _resolveMaterial;
    private Func<Material, CancellationToken, Shader>? _resolveShader;
    private string? _materialName, _inspectionProfile, _testResult;
    private string _pinned = "", _pinnedLabel = "", _specializations = "";
    private bool _testing;
    private long _testGeneration;

    internal Func<InspectionInput, ShaderTranslationPolicy?, CancellationToken, Task<string>>? TestVariantAsync { get; set; }
    internal Func<InspectionInput, string, string, CancellationToken, Task<string>>? DispatchAsync { get; set; }

    internal void AttachContext(IEditingWorkflowHost host, Action<SerializedFile, CancellationToken> loadSources,
        Func<AssetHandle, AssetStudio.Object?> resolve, Func<ShaderPreviewFrame, object> present)
    {
        _selectedMaterial = () =>
        {
            if (!host.Scene3DPreview.IsSceneModeActive)
                return host.GetSelectedMeshMaterialSlotHint();
            var item = host.Scene3DPreview.SelectedItem;
            return item == null ? null : new(item.MaterialSourceFileName, item.MaterialPathId, item.MaterialName);
        };
        _resolveMaterial = (selection, token) =>
        {
            token.ThrowIfCancellationRequested();
            if (selection.MaterialPathId == 0 || string.IsNullOrEmpty(selection.MaterialSourceFileName))
                return null;
            var item = host.ResolveScene3DAssetItem(selection.MaterialSourceFileName, selection.MaterialPathId,
                ClassIDType.Material, null);
            if (item == null || item.PathID != selection.MaterialPathId)
                return null;
            token.ThrowIfCancellationRequested();
            return host.ResolveAssetForPreview(item) as Material;
        };
        _resolveShader = (material, token) => MaterialShaderPreviewCoordinator.ResolveShaderPreviewReference(
            material.m_Shader, material.assetsFile, loadSources, resolve, token);
        var probe = new ShaderInspectionProbe();
        TestVariantAsync = (input, policy, token) => probe.TestAsync(input, policy, L("PipelineReady"), token);
        DispatchAsync = probe.DispatchAsync;
        _present = present;
    }

    private Func<CancellationToken, (Shader, string?)> CaptureSelection()
    {
        var item = _session.ActiveAsset;
        var kind = _session.ActiveKind;
        var selected = kind is PreviewSurfaceKind.Shader or PreviewSurfaceKind.Material ? null : _selectedMaterial?.Invoke();
        string error = L("Selection");
        return token =>
        {
            token.ThrowIfCancellationRequested();
            if (kind == PreviewSurfaceKind.Shader && item?.Asset is Shader shader)
                return (shader, null);
            var material = kind == PreviewSurfaceKind.Material ? item?.Asset as Material :
                selected == null ? null : _resolveMaterial?.Invoke(selected, token);
            if (material == null || _resolveShader == null)
                throw new InvalidOperationException(error);
            return (_resolveShader(material, token), material.m_Name);
        };
    }

    public RelayCommand PinCommand { get; }
    public RelayCommand ResetCommand { get; }
    public AsyncRelayCommand CopyReportCommand { get; }
    public AsyncRelayCommand TestCommand { get; }
    public AsyncRelayCommand CompareCommand { get; }
    public AsyncRelayCommand DispatchCommand { get; }
    public bool IsCompute => _input?.Stage == ShaderStageKind.Compute;
    public string DispatchLabel => L("Dispatch");
    public string GroupsLabel => L("Groups");
    public string WordsLabel => L("Words");
    public RelayCommand ApplySpecializationsCommand { get; }
    public string TestLabel => L("Test");
    public string CompareLabel => L("Compare");
    public string ResetLabel => L("Reset");
    public string PinLabel => L(HasPinnedText ? "Clear" : "Pin");
    public string CopyReportLabel => L("CopyReport");
    public string SpecializationLabel => L("Specializations");
    public string ApplyLabel => L("Apply");
    public string Specializations { get => _specializations; set => SetProperty(ref _specializations, value); }
    public string PinnedText => _pinned;
    public string PinnedLabel => _pinnedLabel;
    public bool HasPinnedText => _pinnedLabel.Length != 0;
    public string? TestResult
    {
        get => _testResult;
        private set
        {
            if (SetProperty(ref _testResult, value))
                OnPropertyChanged(nameof(HasTestResult));
        }
    }
    public bool HasTestResult => TestResult != null;

    private void ClearPin()
    {
        _pinned = _pinnedLabel = "";
        Notify(nameof(PinnedText), nameof(PinnedLabel), nameof(HasPinnedText), nameof(PinLabel));
        PinCommand.NotifyCanExecuteChanged();
    }

    private void TogglePin()
    {
        if (HasPinnedText) { ClearPin(); return; }
        if (_document == null) return;
        _pinned = _document.Text;
        _pinnedLabel = $"{_input?.Variant} · {_input?.Stage} · {Entry} · {_document.Profile}";
        Notify(nameof(PinnedText), nameof(PinnedLabel), nameof(HasPinnedText), nameof(PinLabel));
    }

    private bool CanReport() => IsOpen && _dialogs != null && _input != null;
    private bool CanTest() => IsOpen && !_testing && TestVariantAsync != null && _input?.Stage != null &&
        (_entries.Count == 0 || Entry != null);

    private async Task CopyReportAsync(CancellationToken token)
    {
        if (_dialogs == null || _input is not { } input) return;
        var entry = Entry;
        var route = GraphicsRouting.Current;
        var profile = _inspectionProfile;
        var result = TestResult;
        var report = await Task.Run(() => ShaderInspectionService.ExecutionReport(input, entry, route, token, profile, result), token);
        if (!ReferenceEquals(input, _input) || !IsOpen || entry != Entry) return;
        bool ok = await _dialogs.CopyTextToClipboardAsync(report.Text);
        if (ReferenceEquals(input, _input) && IsOpen && entry == Entry)
            Status = ok ? L("Copied") : (_localization ?? LocalizationService.Default).GetString("PerfDiag.StatusCopyUnavailable");
    }

    private async Task RunTestAsync(bool compare, CancellationToken token, bool dispatch = false, bool gles = false)
    {
        if (_input is not { } input || TestVariantAsync is not { } test) return;
        var selection = input with { Entry = Entry ?? input.Entry };
        var frames = new Dictionary<string, ShaderPreviewFrame>();
        var snapshot = dispatch || gles ? null : _session.ShaderPreview.CaptureVariant(selection);
        long generation = ++_testGeneration;
        long session = GraphicsRouting.Current.Generation;
        _testing = true;
        ClearFrame();
        TestResult = L(dispatch ? "Dispatching" : "Testing");
        UpdateInspectionCommands();
        try
        {
            string result = await TryAsync(compare ? ShaderTranslationPolicy.Compatibility : null);
            if (compare)
            {
                token.ThrowIfCancellationRequested();
                result += Environment.NewLine + await TryAsync(ShaderTranslationPolicy.Require);
                if (frames.Count == 2)
                {
                    var original = frames.Values.First();
                    var translated = frames.Values.Last();
                    if (original.Width != translated.Width || original.Height != translated.Height)
                        result += Environment.NewLine + L("DifferentSize");
                    else
                    {
                        var diff = await Task.Run(() => ShaderInspectionProbe.CompareFrames(original, translated, token), token);
                        result += Environment.NewLine + string.Format(CultureInfo.CurrentCulture, L("PixelDifference"),
                            diff.Changed, diff.Count, diff.Maximum);
                    }
                }
            }
            if (!token.IsCancellationRequested && generation == _testGeneration && IsOpen)
            {
                bool current = session == GraphicsRouting.Current.Generation;
                TestResult = current ? result : L("Changed");
                if (current && frames.Count > 0) Present(frames);
            }
        }
        finally
        {
            if (generation == _testGeneration)
            {
                _testing = false;
                UpdateInspectionCommands();
                if (_output == (int)InspectionOutput.Report) Inspect();
            }
        }

        async Task<string> TryAsync(ShaderTranslationPolicy? policy)
        {
            try
            {
                if (gles)
                {
                    var profile = _glesProfiles[_glesIndex];
                    var groups = Compute.DispatchGroups;
                    var data = Compute.DispatchWords;
                    var work = _glesWork = Task.Run(() => selection.Stage == ShaderStageKind.Compute
                        ? GlesInspectionPreview.Dispatch(selection, profile, groups, data, token)
                        : GlesInspectionPreview.Render(selection, profile, token), token);
                    _ = ObserveGlesAsync(work);
                    var result = await work.WaitAsync(token);
                    foreach (var (attachment, frame) in result.Colors.OrderBy(static p => p.Key))
                        frames.Add($"{L("GlesAttachment")} {attachment}", frame);
                    return $"{result.Context}{result.Diagnostics}";
                }
                if (snapshot != null)
                {
                    string diagnostic = await _session.ShaderPreview.TestVariantAsync(snapshot, selection, policy, token).WaitAsync(token);
                    if (_session.ShaderPreview.TakeTestedFrame() is { } frame)
                    {
                        string label = policy switch
                        {
                            ShaderTranslationPolicy.Compatibility => L("Previous"),
                            ShaderTranslationPolicy.Require => L("Required"),
                            _ => L("Session")
                        };
                        frames.Add(label, frame);
                    }
                    return diagnostic;
                }
                var operation = dispatch
                    ? DispatchAsync!(selection, Compute.DispatchGroups, Compute.DispatchWords, token)
                    : test(selection, policy, token);
                return await operation.WaitAsync(token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return $"{(gles ? _glesProfiles[_glesIndex].ToString() : (policy ?? GraphicsRouting.Current.Policy).ToString())} · {ex.Message}";
            }
        }
    }

    private void ResetTest()
    {
        ++_testGeneration;
        TestCommand.Cancel();
        CompareCommand.Cancel();
        DispatchCommand.Cancel();
        GlesCommand.Cancel();
        ClearFrame();
        CopyReportCommand.Cancel();
        _testing = false;
        TestResult = null;
        UpdateInspectionCommands();
    }

    private void UpdateInspectionCommands()
    {
        TestCommand.NotifyCanExecuteChanged();
        CompareCommand.NotifyCanExecuteChanged();
        DispatchCommand.NotifyCanExecuteChanged();
        GlesCommand.NotifyCanExecuteChanged();
        PinCommand.NotifyCanExecuteChanged();
        ResetCommand.NotifyCanExecuteChanged();
        CopyReportCommand.NotifyCanExecuteChanged();
        ApplySpecializationsCommand.NotifyCanExecuteChanged();
    }

    private void ApplySpecializations()
    {
        if (_input is not { } input) return;
        try
        {
            var overrides = ParseSpecializations(Specializations);
            _input = input with { Overrides = overrides };
            ResetTest();
            _inspectionProfile = null;
            Inspect();
        }
        catch (FormatException)
        {
            Status = L("InvalidSpecialization");
        }
    }

    internal static IReadOnlyList<PreviewSpecializationConstantOverride>? ParseSpecializations(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var values = new List<PreviewSpecializationConstantOverride>();
        var ids = new HashSet<uint>();
        foreach (var entry in text.Split(',', StringSplitOptions.TrimEntries))
        {
            var parts = entry.Split('=', StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || !uint.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out uint id)
                || !ids.Add(id) || !uint.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out uint bits))
                throw new FormatException();
            values.Add(PreviewSpecializationConstantOverride.FromUInt32(id, bits));
        }
        values.Sort(static (a, b) => a.ConstantId.CompareTo(b.ConstantId));
        return values;
    }
}
