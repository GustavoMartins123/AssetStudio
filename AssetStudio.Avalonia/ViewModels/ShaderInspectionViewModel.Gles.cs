using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Shaders.SpirV;

namespace AssetStudio.Avalonia.ViewModels;

public sealed partial class ShaderInspectionViewModel
{
    private readonly EglInspectionProfile[] _glesProfiles = OperatingSystem.IsWindows()
        ? [new(GlslEsProfile.Es300, EglDriver.AngleD3D11), new(GlslEsProfile.Es310, EglDriver.AngleVulkan),
           new(GlslEsProfile.Es300, EglDriver.AngleVulkan)]
        : OperatingSystem.IsLinux()
            ? [new(GlslEsProfile.Es310, EglDriver.Native), new(GlslEsProfile.Es300, EglDriver.Native)]
            : [];
    private int _glesIndex, _colorIndex = -1;
    private string[] _attachments = [];
    private IReadOnlyDictionary<string, ShaderPreviewFrame>? _frames;
    private Task<GlesInspectionResult>? _glesWork;
    private Func<ShaderPreviewFrame, object>? _present;
    private object? _frame;
    public AsyncRelayCommand GlesCommand { get; }
    public string GlesLabel => IsCompute ? L("Dispatch") + " · GLES" : L("Gles");
    public string GlesProfileLabel => L("GlesProfile");
    public string GlesAttachmentLabel => L("GlesAttachment");
    public bool HasGlesProfile => _glesProfiles.Length != 0 && (_input?.Program != null || IsCompute);
    private bool CanRunGles => HasGlesProfile && (!IsCompute || _glesProfiles[_glesIndex].Language == GlslEsProfile.Es310);
    public IReadOnlyList<string> GlesProfiles => _glesProfiles.Select(static p => p.ToString()).ToArray();
    public IReadOnlyList<string> GlesAttachments => _attachments;
    public bool HasFrame => _frame != null;
    public object? Frame => _frame;

    public int GlesIndex
    {
        get => _glesIndex;
        set
        {
            if (!Select(ref _glesIndex, value, _glesProfiles.Length, nameof(GlesIndex))) return;
            if (_frames != null || _testing) ResetTest();
            GlesCommand.NotifyCanExecuteChanged();
        }
    }

    public int ColorIndex
    {
        get => _colorIndex;
        set
        {
            if (_frames is { } frames && Select(ref _colorIndex, value, _attachments.Length, nameof(ColorIndex)))
                ReplaceFrame(_present!(frames[_attachments[value]]));
        }
    }

    private void ReplaceFrame(object? next)
    {
        var previous = _frame;
        _frame = next;
        Notify(nameof(Frame), nameof(HasFrame));
        (previous as IDisposable)?.Dispose();
    }

    private void Present(IReadOnlyDictionary<string, ShaderPreviewFrame> frames)
    {
        var locations = frames.Keys.ToArray();
        var bitmap = _present!(frames[locations[0]]);
        _frames = frames;
        _attachments = locations;
        _colorIndex = 0;
        Notify(nameof(GlesAttachments), nameof(ColorIndex));
        ReplaceFrame(bitmap);
    }

    private void ClearFrame()
    {
        if (_glesWork?.IsCompleted == true) _glesWork = null;
        if (!HasFrame) return;
        ReplaceFrame(null);
        _attachments = [];
        _frames = null;
        _colorIndex = -1;
        Notify(nameof(GlesAttachments), nameof(ColorIndex));
    }

    private async Task ObserveGlesAsync(Task<GlesInspectionResult> work)
    {
        try { await work.ConfigureAwait(false); }
        catch (Exception) { /* The awaiting command owns the driver diagnostic. */ }
        _dispatch(() =>
        {
            if (!ReferenceEquals(work, _glesWork)) return;
            _glesWork = null;
            if (!_disposed) GlesCommand.NotifyCanExecuteChanged();
        });
    }
}
