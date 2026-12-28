#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using AssetStudio.Avalonia.Services;

namespace AssetStudio.Avalonia.ViewModels;

public sealed partial class Scene3DPreviewViewModel
{
    private LocalizationService _effectText = LocalizationService.Default;
    private bool _previewAllEffects;
    private bool _isEffectsExpanded;
    private bool _hasHighlightFeature;
    private bool _hasHighlightTargets;

    public RelayCommand ToggleEffectsExpandedCommand { get; }
    public IReadOnlyList<Scene3DEffectRow> Effects { get; private set; } = [];
    public string EffectsSummary { get; private set; } = string.Empty;
    public string EffectsToggleText => _effectText.GetString("Effects.Title") + (IsEffectsExpanded ? " ▴" : " ▾");
    public string PreviewAllEffectsLabel => _effectText.GetString("Effects.PreviewAll");
    public bool CanPreviewAllEffects => _hasHighlightFeature && _hasHighlightTargets && IsShaderViewEnabled;
    public string EffectsPreviewHint => _effectText.GetString(
        !_hasHighlightFeature ? "Effects.NoFeature" :
        !_hasHighlightTargets ? "Effects.NoTargets" :
        !IsShaderViewEnabled ? "Effects.NeedsShaders" : "Effects.PreviewHint");

    public bool IsEffectsExpanded
    {
        get => _isEffectsExpanded;
        private set
        {
            if (!SetProperty(ref _isEffectsExpanded, value)) return;
            OnPropertyChanged(nameof(EffectsToggleText));
            if (value)
                RefreshEffects();
            else
            {
                Effects = [];
                EffectsSummary = string.Empty;
                OnPropertyChanged(nameof(Effects));
                OnPropertyChanged(nameof(EffectsSummary));
            }
        }
    }

    public bool PreviewAllEffects
    {
        get => _previewAllEffects;
        set
        {
            if (SetProperty(ref _previewAllEffects, value))
                ShaderOptionsChanged?.Invoke();
        }
    }

    internal void AttachEffectsLocalization(LocalizationService service)
    {
        DetachEffectsLocalization();
        _effectText = service;
        _effectText.CultureChanged += OnEffectsCultureChanged;
        RefreshEffectsText();
    }

    internal void DetachEffectsLocalization() => _effectText.CultureChanged -= OnEffectsCultureChanged;

    private void OnEffectsCultureChanged(object? sender, CultureChangedEventArgs args) => RefreshEffectsText();

    private void RefreshEffectsText()
    {
        OnPropertyChanged(nameof(EffectsToggleText));
        OnPropertyChanged(nameof(PreviewAllEffectsLabel));
        RefreshEffects();
    }

    private void ResetEffects()
    {
        IsEffectsExpanded = false;
        PreviewAllEffects = false;
        _hasHighlightFeature = false;
        _hasHighlightTargets = false;
        NotifyEffectPreviewAvailability();
    }

    private void NotifyEffectPreviewAvailability()
    {
        OnPropertyChanged(nameof(CanPreviewAllEffects));
        OnPropertyChanged(nameof(EffectsPreviewHint));
    }

    private void RefreshEffects()
    {
        if (!IsEffectsExpanded && !PreviewAllEffects) return;

        var environment = _currentSnapshot?.Environment;
        var camera = SelectedCamera.FromCurrentScene ? SelectedCamera.Camera : null;
        var features = environment?.GetRendererFeaturesForCamera(camera) ?? [];
        var components = environment?.HighlightEffects ?? [];
        _hasHighlightFeature = features.Any(f => f.Kind == Scene3DUrpFeatureKind.HighlightPlus);
        _hasHighlightTargets = components.Any(c => !c.Ignore && c.Targets.Count != 0);
        if (!_hasHighlightFeature || !_hasHighlightTargets)
            PreviewAllEffects = false;

        if (!IsEffectsExpanded) return;
        Effects = new Scene3DEffectList(features, components, _effectText);
        EffectsSummary = _effectText.FormatString("Effects.Summary", features.Count, components.Count);
        OnPropertyChanged(nameof(Effects));
        OnPropertyChanged(nameof(EffectsSummary));
        NotifyEffectPreviewAvailability();
    }
}

public sealed record Scene3DEffectRow(string Name, string State, string Detail)
{
    internal int Index { get; init; }
}

// Avalonia can index an IList directly. A plain enumerable would be copied in full
// before the virtualizing panel requested its first visible component.
internal sealed class Scene3DEffectList(
    IReadOnlyList<Scene3DRendererFeatureDescriptor> features,
    IReadOnlyList<Scene3DHighlightEffectInfo> components,
    LocalizationService text) : IReadOnlyList<Scene3DEffectRow>, IList
{
    public int Count => checked(features.Count + components.Count);

    public Scene3DEffectRow this[int index]
    {
        get
        {
            if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
            if (index < features.Count)
            {
                var feature = features[index];
                string status = feature.SupportKind switch
                {
                    Scene3DRendererFeatureSupportKind.MissingResource when !feature.IsActive => "Effects.Unresolved",
                    _ when !feature.IsActive => "Effects.Disabled",
                    Scene3DRendererFeatureSupportKind.Supported => "Effects.Supported",
                    Scene3DRendererFeatureSupportKind.PartiallySupported => "Effects.Partial",
                    Scene3DRendererFeatureSupportKind.Disabled => "Effects.Disabled",
                    Scene3DRendererFeatureSupportKind.UnavailableCustomLogic => "Effects.Unavailable",
                    Scene3DRendererFeatureSupportKind.MissingResource => "Effects.MissingResource",
                    _ => throw new ArgumentOutOfRangeException(nameof(feature.SupportKind))
                };
                string description = feature.Kind == Scene3DUrpFeatureKind.HighlightPlus
                    ? text.GetString(feature.IsActive ? "Effects.Reconstruction" : "Effects.HighlightDisabled")
                    : feature.Detail;
                return new(feature.Name, text.GetString(status), description) { Index = index };
            }

            var component = components[index - features.Count];
            string state = text.GetString(component.Highlighted ? "Effects.HighlightOn" : "Effects.HighlightOff");
            string detail = text.FormatString("Effects.Component",
                text.GetString(component.Enabled ? "Effects.Enabled" : "Effects.Disabled"),
                text.GetString(component.ActiveInHierarchy ? "Effects.ObjectActive" : "Effects.ObjectInactive"),
                component.Targets.Count);
            if (component.Ignore) detail += text.GetString("Effects.Ignored");
            return new(component.Name, state, detail) { Index = index };
        }
    }

    public IEnumerator<Scene3DEffectRow> GetEnumerator()
    {
        for (int i = 0; i < Count; i++) yield return this[i];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    object? IList.this[int index] { get => this[index]; set => throw new NotSupportedException(); }
    int IList.IndexOf(object? value) => value is Scene3DEffectRow row && (uint)row.Index < (uint)Count &&
        row == this[row.Index] ? row.Index : -1;
    bool IList.Contains(object? value) => ((IList)this).IndexOf(value) >= 0;
    void ICollection.CopyTo(Array array, int index)
    {
        foreach (var row in this) array.SetValue(row, index++);
    }
    bool ICollection.IsSynchronized => false;
    object ICollection.SyncRoot => this;
    bool IList.IsFixedSize => true;
    bool IList.IsReadOnly => true;
    int IList.Add(object? value) => throw new NotSupportedException();
    void IList.Clear() => throw new NotSupportedException();
    void IList.Insert(int index, object? value) => throw new NotSupportedException();
    void IList.Remove(object? value) => throw new NotSupportedException();
    void IList.RemoveAt(int index) => throw new NotSupportedException();
}
