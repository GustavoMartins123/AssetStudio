using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services.Workspace;
using AssetStudio.Avalonia.ViewModels;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;

namespace AssetStudio.Avalonia;

public sealed class MeshMaterialPreviewSlot
{
    public int SlotIndex { get; init; }
    public string MaterialName { get; init; } = string.Empty;
    public string MaterialSourceFileName { get; init; } = string.Empty;
    public long MaterialPathId { get; init; }
    public global::OpenTK.Mathematics.Vector4 BaseColor { get; init; } = global::OpenTK.Mathematics.Vector4.One;
    public global::OpenTK.Mathematics.Vector4 CurrentColor { get; set; } = global::OpenTK.Mathematics.Vector4.One;

    public override string ToString() => $"{SlotIndex + 1}: {MaterialName}";
}

public sealed class PreviewCandidateItem
{
    public AssetStudio.AnimationClip? AnimationClip { get; init; }
    public AssetStudio.Avatar? Avatar { get; init; }
    public AssetStudio.Mesh? Mesh { get; init; }
    public string AvatarId { get; init; } = string.Empty;
    public string MeshId { get; init; } = string.Empty;
    public string ModelGroupId { get; init; } = string.Empty;
    public string ModelGroupName { get; init; } = string.Empty;
    public string ModelGroupKind { get; init; } = string.Empty;
    public IReadOnlyList<string> ModelGroupMeshIds { get; init; } = Array.Empty<string>();
    internal IReadOnlyList<ModelGroupMeshInfo> ModelGroupMeshInfos { get; init; } = Array.Empty<ModelGroupMeshInfo>();
    public IReadOnlyList<AssetStudio.Mesh> ModelGroupMeshes { get; init; } = Array.Empty<AssetStudio.Mesh>();
    public IReadOnlyList<float[]?> ModelGroupTransforms { get; init; } = Array.Empty<float[]?>();
    public int ModelGroupMeshCount { get; init; }
    public int ModelGroupConfidence { get; init; }
    public bool IsCurrentPreviewFallback { get; init; }
    public string Label { get; init; } = string.Empty;

    public bool IsModelGroup => !string.IsNullOrWhiteSpace(ModelGroupId);

    public override string ToString() => Label;
}

public partial class MainWindow
{
    private const double MinAvatarPreviewBoneScale = PreviewControlsCoordinator.MinAvatarPreviewBoneScale;
    private const double MaxAvatarPreviewBoneScale = PreviewControlsCoordinator.MaxAvatarPreviewBoneScale;
    private const double MinAvatarPreviewMeshDensityPercent = PreviewControlsCoordinator.MinAvatarPreviewMeshDensityPercent;
    private const double MaxAvatarPreviewMeshDensityPercent = PreviewControlsCoordinator.MaxAvatarPreviewMeshDensityPercent;

    private PreviewControlsCoordinator? _previewControlsCoordinator;
    private bool updatingAvatarPreviewControls;
    private DispatcherTimer? avatarPreviewSettingsSaveTimer;
    private bool updatingMeshMaterialControls;
    private bool updatingPreviewCandidateControls;

    private PreviewControlsCoordinator ControlsCoordinator =>
        Volatile.Read(ref _previewControlsCoordinator)
        ?? Interlocked.CompareExchange(ref _previewControlsCoordinator, CreatePreviewControlsCoordinator(), null)
        ?? _previewControlsCoordinator!;

    private ObservableCollection<MeshMaterialPreviewSlot> meshMaterialPreviewSlots => ControlsCoordinator.MaterialPreviewSlots;
    private ObservableCollection<PreviewCandidateItem> previewCandidateItems => ControlsCoordinator.CandidateItems;

    private CancellationTokenSource? previewCandidateSelectionCts
    {
        get => _previewControlsCoordinator?.CandidateSelectionCts;
        set { if (value != null || _previewControlsCoordinator != null) ControlsCoordinator.CandidateSelectionCts = value; }
    }

    private PreviewCandidateItem? SelectedPreviewCandidate =>
        (PreviewCandidateSelector?.SelectedItem as PreviewCandidateItem) ?? PreviewSession.SelectedPreviewCandidate;

    private MeshMaterialPreviewSlot? SelectedMeshMaterialSlot =>
        (MeshMaterialSelector?.SelectedItem as MeshMaterialPreviewSlot) ?? MeshPreview.SelectedMaterialSlot;

    private static void RunGuarded(ref bool flag, Action action)
    {
        flag = true;
        try { action(); }
        finally { flag = false; }
    }

    private PreviewControlsCoordinator CreatePreviewControlsCoordinator()
    {
        return new PreviewControlsCoordinator(
            new PreviewControlsHostContext
            {
                GetAppSettings = () => appSettings,
                GetAssetsManager = () => assetsManager,
                GetMeshPreview = () => MeshPreview,
                GetPreviewSession = () => PreviewSession,
                IsClosingOrClosed = () => IsWindowClosingOrClosed,
                GetSelectedAsset = () => AssetListDataGrid?.SelectedItem as AssetItem,
                GetSelectedPreviewCandidate = () => SelectedPreviewCandidate,
                GetCurrentPreviewAvatar = () => currentPreviewAvatar,
                GetCurrentPreviewMesh = () => currentPreviewMesh,
                GetCurrentPreviewAnimationClip = () => currentPreviewAnimationClip,
                QueueSettingsSave = () => QueueAvatarPreviewSettingsSave(),
                UpdateStatus = text => StatusStripUpdate(text),
                LogError = msg => logger.Log(LoggerEvent.Error, msg),
                SetGlWireframeMode = mode => { if (GLPreviewControl != null) GLPreviewControl.WireframeMode = mode; },
                SetGlShowMesh = value => { if (GLPreviewControl != null) GLPreviewControl.ShowMesh = value; },
                SetGlUseTextures = value => { if (GLPreviewControl != null) GLPreviewControl.UseTextures = value; },
                SetGlShowSkeleton = value => { if (GLPreviewControl != null) GLPreviewControl.ShowSkeleton = value; },
                SetGlSkeletonXRay = value => { if (GLPreviewControl != null) GLPreviewControl.SkeletonXRay = value; },
                SetGlViewPreset = preset => { if (GLPreviewControl != null) GLPreviewControl.ViewPreset = preset; },
                SetGlBoneScale = scale => { if (GLPreviewControl != null) GLPreviewControl.BoneScale = scale; },
                SetGlMeshDensityPercent = pct => { if (GLPreviewControl != null) GLPreviewControl.PreviewMeshDensityPercent = pct; },
                SetGlMaterialOverrides = overrides => GLPreviewControl?.SetMaterialOverrides(overrides),
                IsGlScene3DMode = () => GLPreviewControl is { IsScene3DMode: true },
                SetGlScene3DAnimationFrame = frame => { if (GLPreviewControl is { IsScene3DMode: true } gl) gl.SetScene3DAnimationFrame(frame); },
                ClearGlScene3DAnimationFrame = () => { if (GLPreviewControl is { IsScene3DMode: true } gl) gl.ClearScene3DAnimationFrame(); },
                SyncActiveAnimationLoopAndSpeed = () => SyncActiveAnimationLoopAndSpeed(),
                SyncRenderModeSelectorIndex = idx => { if (PreviewRenderModeSelector != null && PreviewRenderModeSelector.SelectedIndex != idx) PreviewRenderModeSelector.SelectedIndex = idx; },
                SetShowFullModelGroupSilently = showFull => RunGuarded(ref updatingAvatarPreviewControls, () => MeshPreview.ShowFullModelGroup = showFull),
                SyncCandidateSelectorSelectionSilently = target => RunGuarded(ref updatingPreviewCandidateControls, () =>
                {
                    if (PreviewCandidateSelector != null && !ReferenceEquals(PreviewCandidateSelector.SelectedItem, target))
                    {
                        PreviewCandidateSelector.SelectedItem = target;
                    }
                    PreviewSession.SelectedPreviewCandidate = target;
                }),
                TryApplyCachedAnimationTargetPreview = (clip, candidate) =>
                {
                    if (TryGetCachedAnimationTargetPreview(clip, candidate, out var cachedOutcome) && cachedOutcome != null)
                    {
                        _animationPreviewCoordinator.CancelCurrent();
                        ApplyPreparedAnimationClipPreviewOnUI(clip, cachedOutcome, rebuildCandidateControls: false);
                        return true;
                    }
                    return false;
                },
                ResolveAnimationClipPreviewCandidate = (candidate, cache) => ResolveAnimationClipPreviewCandidate(candidate, cacheRelation: cache),
                ResolveMeshPreviewCandidate = meshId => ResolveMeshPreviewCandidate(meshId),
                ResolveModelGroupMeshesForPreview = (candidate, token) => ResolveModelGroupMeshesForPreview(candidate, token),
                ResolveModelGroupTransformsForPreview = (candidate, count) => ResolveModelGroupTransformsForPreview(candidate, count),
                GetPreviewObjectKey = obj => GetPreviewObjectKey(obj),
                GetPreviewHandleName = (assetId, fallback) => GetPreviewHandleName(assetId, fallback),
                ResolveMaterialForPreview = mat => ResolveMaterialForPreview(mat),
                PreviewAnimationClip = (clip, avatar, mesh, avatarId, meshId, rebuild, selected) =>
                    PreviewAnimationClip(clip, avatar, mesh, avatarId, meshId, rebuildCandidateControls: rebuild, selectedCandidate: selected),
                PreviewAvatar = (avatar, mesh, meshId, selected, prepared) =>
                    PreviewAvatar(avatar, mesh, meshId, selected, preparedCandidates: prepared),
                PreviewModelGroupCandidate = candidate => PreviewModelGroupCandidate(candidate),
                PreviewMesh = (asset, mesh, rebuild, selected, preferGroup) =>
                    PreviewMesh(asset, mesh, rebuildCandidateControls: rebuild, selectedCandidate: selected, preferModelGroup: preferGroup),
                CaptureExecutionContextToken = () => CaptureCurrentExecutionToken(),
                CaptureGlDisplaySnapshot = () => GLPreviewControl != null
                    ? new GlPreviewDisplaySnapshot(
                        GLPreviewControl.WireframeMode,
                        GLPreviewControl.ShadeMode,
                        GLPreviewControl.NormalMode,
                        GLPreviewControl.ShowMesh,
                        GLPreviewControl.UseTextures,
                        GLPreviewControl.ShowSkeleton,
                        GLPreviewControl.SkeletonXRay)
                    : new GlPreviewDisplaySnapshot(
                        MeshPreview.WireframeMode,
                        MeshPreview.ShadeMode,
                        MeshPreview.NormalMode,
                        MeshPreview.ShowMesh,
                        MeshPreview.UseTextures,
                        MeshPreview.ShowSkeleton,
                        MeshPreview.SkeletonXRay),
                SetGlShadeMode = mode => { if (GLPreviewControl != null) GLPreviewControl.ShadeMode = mode; },
                SetGlNormalMode = mode => { if (GLPreviewControl != null) GLPreviewControl.NormalMode = mode; }
            },
            CompositionRoot?.UiDispatcher ?? AvaloniaUiDispatcher.Instance);
    }

    private void ExecuteResetMeshView() => GLPreviewControl?.ResetView();
    private void ExecuteRotateMeshLeft() => GLPreviewControl?.RotateLeft90();
    private void ExecuteRotateMeshRight() => GLPreviewControl?.RotateRight90();
    private void ExecuteRotateMeshUp() => GLPreviewControl?.RotateUp90();
    private void ExecuteRotateMeshDown() => GLPreviewControl?.RotateDown90();

    private void PreviewRenderModeSelector_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (updatingAvatarPreviewControls || PreviewRenderModeSelector == null) return;
        var idx = PreviewRenderModeSelector.SelectedIndex;
        if (idx >= 0 && idx < PreviewControlsCoordinator.PreviewRenderModeLabels.Length)
        {
            ApplyUnifiedDisplayWireframeMode(idx, saveSettings: true);
        }
    }

    private void ApplyUnifiedDisplayWireframeMode(int mode, bool saveSettings)
    {
        ControlsCoordinator.ApplyUnifiedDisplayWireframeMode(mode, saveSettings, normalized =>
            RunGuarded(ref updatingAvatarPreviewControls, () =>
            {
                MeshPreview.WireframeMode = normalized;
                if (PreviewRenderModeSelector != null && PreviewRenderModeSelector.SelectedIndex != normalized)
                {
                    PreviewRenderModeSelector.SelectedIndex = normalized;
                }
            }));
    }

    private void OnMeshPreviewViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!updatingAvatarPreviewControls && !IsWindowClosingOrClosed)
        {
            ControlsCoordinator.HandleMeshPreviewPropertyChanged(e.PropertyName);
        }
    }

    private void OnGlPreviewDisplayOptionsChanged()
    {
        if (IsWindowClosingOrClosed || GLPreviewControl == null) return;
        RunGuarded(ref updatingAvatarPreviewControls, () =>
            ControlsCoordinator.ApplyGlPreviewDisplayOptions(new GlPreviewDisplaySnapshot(
                GLPreviewControl.WireframeMode,
                GLPreviewControl.ShadeMode,
                GLPreviewControl.NormalMode,
                GLPreviewControl.ShowMesh,
                GLPreviewControl.UseTextures,
                GLPreviewControl.ShowSkeleton,
                GLPreviewControl.SkeletonXRay)));
    }

    private void PreviewViewPresetSelector_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!updatingAvatarPreviewControls && PreviewViewPresetSelector?.SelectedItem is MeshPreviewViewPreset preset)
        {
            ControlsCoordinator.ApplyViewPreset(preset);
        }
    }

    private void BoneSizeSlider_ValueChanged(object? sender, global::Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!updatingAvatarPreviewControls && BoneSizeSlider != null)
        {
            ControlsCoordinator.ApplyBoneScale(BoneSizeSlider.Value, persistSetting: true);
        }
    }

    private void AvatarMeshDensitySlider_ValueChanged(object? sender, global::Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!updatingAvatarPreviewControls && AvatarMeshDensitySlider != null)
        {
            ControlsCoordinator.ApplyMeshDensity(AvatarMeshDensitySlider.Value, persistSetting: true);
        }
    }

    private void ApplyAvatarPreviewControlSettings()
    {
        ControlsCoordinator.ApplyAvatarPreviewControlSettings(normalized =>
            RunGuarded(ref updatingAvatarPreviewControls, () =>
            {
                if (BoneSizeSlider != null) BoneSizeSlider.Value = normalized.BoneScale;
                if (AvatarMeshDensitySlider != null) AvatarMeshDensitySlider.Value = normalized.MeshDensityPercent;
                if (PreviewViewPresetSelector != null)
                {
                    PreviewViewPresetSelector.ItemsSource ??= Enum.GetValues<MeshPreviewViewPreset>();
                    PreviewViewPresetSelector.SelectedItem = normalized.ViewPreset;
                }
                if (PreviewRenderModeSelector != null)
                {
                    PreviewRenderModeSelector.ItemsSource ??= PreviewControlsCoordinator.PreviewRenderModeLabels;
                    PreviewRenderModeSelector.SelectedIndex = normalized.WireframeMode;
                }
                MeshPreview.WireframeMode = normalized.WireframeMode;
                MeshPreview.ShowMesh = normalized.ShowMesh;
                MeshPreview.UseTextures = normalized.UseTextures;
                MeshPreview.ShowSkeleton = normalized.ShowSkeleton;
                MeshPreview.SkeletonXRay = normalized.SkeletonXRay;
            }));
    }

    private void ShowPreviewGeometryControls(bool showBoneControls)
    {
        ControlsCoordinator.ShowGeometryControls(showBoneControls);
        TryApplyPendingWorkspaceTabPostLoadState();
    }

    private void HidePreviewGeometryControls() => ControlsCoordinator.HideGeometryControls();

    private void AttachInteractiveBlendShapes(
        AssetStudio.Models.Scene3DPreviewSnapshot snapshot,
        IReadOnlyList<Services.UnifiedMeshPartInput> parts,
        bool preserveMatchingWeights = false)
    {
        ControlsCoordinator.AttachInteractiveBlendShapes(snapshot, parts, preserveMatchingWeights);
        TryApplyPendingWorkspaceTabPostLoadState();
    }

    private void ExecuteResetBlendShapes() => ControlsCoordinator.ResetBlendShapes();
    private float[]? TryFindInMemoryBlendShapeWeights(Mesh mesh) => PreviewControlsCoordinator.TryFindInMemoryBlendShapeWeights(assetsManager, mesh);

    private void ClearPreviewCandidateControls()
    {
        ControlsCoordinator.ClearPreviewCandidates(clearItems =>
            RunGuarded(ref updatingPreviewCandidateControls, () =>
            {
                ResetSelectorControl(PreviewCandidateSelector, previewCandidateItems);
                clearItems();
            }));
    }

    private void BuildPreviewCandidateControls(
        IReadOnlyList<PreviewCandidateItem> candidates,
        PreviewCandidateItem? selectedCandidate,
        string label)
    {
        ControlsCoordinator.BuildPreviewCandidates(
            candidates,
            selectedCandidate,
            label,
            populateAndResolveIndex => RunGuarded(ref updatingPreviewCandidateControls, () =>
            {
                ResetSelectorControl(PreviewCandidateSelector, previewCandidateItems);
                var selectedIndex = populateAndResolveIndex();
                if (PreviewCandidateSelector != null && previewCandidateItems.Count > 0)
                {
                    PreviewCandidateSelector.SelectedIndex = selectedIndex;
                }
            }),
            () => PreviewCandidateSelector?.SelectedItem as PreviewCandidateItem);
        TryApplyPendingWorkspaceTabPostLoadState();
    }

    private static void ResetSelectorControl(ComboBox? selector, System.Collections.IEnumerable itemsSource)
    {
        if (selector == null) return;
        selector.SelectedItem = null;
        selector.SelectedIndex = -1;
        if (!ReferenceEquals(selector.ItemsSource, itemsSource))
        {
            selector.ItemsSource = itemsSource;
        }
    }

    private void PreviewCandidateSelector_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!updatingPreviewCandidateControls)
        {
            ControlsCoordinator.HandlePreviewCandidateSelectionChanged(PreviewCandidateSelector?.SelectedItem as PreviewCandidateItem);
        }
    }

    private void QueuePreviewCandidateSelection(PreviewCandidateItem candidate)
        => ControlsCoordinator.QueuePreviewCandidateSelection(candidate);

    private void QueueAvatarPreviewSettingsSave()
    {
        avatarPreviewSettingsSaveTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        avatarPreviewSettingsSaveTimer.Tick -= AvatarPreviewSettingsSaveTimer_Tick;
        avatarPreviewSettingsSaveTimer.Tick += AvatarPreviewSettingsSaveTimer_Tick;
        avatarPreviewSettingsSaveTimer.Stop();
        avatarPreviewSettingsSaveTimer.Start();
    }

    private void AvatarPreviewSettingsSaveTimer_Tick(object? sender, EventArgs e) { avatarPreviewSettingsSaveTimer?.Stop(); SaveAppSettings(); }
    private void FlushAvatarPreviewSettingsSave() { avatarPreviewSettingsSaveTimer?.Stop(); SaveAppSettings(); }

    private void ClearMeshMaterialControls()
    {
        ControlsCoordinator.ClearMaterialControls(clearSlots =>
            RunGuarded(ref updatingMeshMaterialControls, () =>
            {
                ResetSelectorControl(MeshMaterialSelector, meshMaterialPreviewSlots);
                clearSlots();
            }));
    }

    private void BuildMeshMaterialControls(AssetStudio.Mesh mesh, IReadOnlyList<AssetStudio.Material?> materials)
        => ApplyMaterialPreviewSlots(ControlsCoordinator.CreateMaterialSlots(mesh, materials));

    private void BuildMeshMaterialControlsFromResolved(AssetStudio.Mesh mesh, IReadOnlyList<ResolvedMeshSubMeshMaterial> resolvedSlots)
        => ApplyMaterialPreviewSlots(ControlsCoordinator.CreateMaterialSlotsFromResolved(mesh, resolvedSlots));

    private void BuildMeshMaterialControlsFromSlotSpecs(IReadOnlyList<(string MaterialName, global::OpenTK.Mathematics.Vector4 BaseColor)> slots)
        => ApplyMaterialPreviewSlots(PreviewControlsCoordinator.CreateMaterialSlotsFromSpecs(slots));

    private void BuildMeshMaterialControlsFromUnifiedSurfaces(IReadOnlyList<AssetStudio.Models.Scene3DResolvedSurface> surfaces)
        => ApplyMaterialPreviewSlots(PreviewControlsCoordinator.CreateMaterialSlotsFromUnifiedSurfaces(surfaces));

    private void BuildMeshMaterialControlsForSlots(IReadOnlyList<AssetStudio.Material?> materials)
        => ApplyMaterialPreviewSlots(ControlsCoordinator.CreateMaterialSlotsForMaterials(materials));

    private void ApplyMaterialPreviewSlots(IReadOnlyList<MeshMaterialPreviewSlot> slots)
    {
        RunGuarded(ref updatingMeshMaterialControls, () =>
        {
            ResetSelectorControl(MeshMaterialSelector, meshMaterialPreviewSlots);
            ControlsCoordinator.PopulateMaterialSlots(slots);
            if (MeshMaterialSelector != null)
            {
                MeshMaterialSelector.SelectedIndex = meshMaterialPreviewSlots.Count > 0 ? 0 : -1;
            }
        });
        ControlsCoordinator.CommitMaterialSlots(UpdateMeshMaterialControlValues);
        TryApplyPendingWorkspaceTabPostLoadState();
    }

    private global::OpenTK.Mathematics.Vector4 GetMeshMaterialBaseColor(AssetStudio.Material? material)
        => ControlsCoordinator.GetMeshMaterialBaseColor(material);

    private static float ClampPreviewColor(float value) => PreviewControlsCoordinator.ClampPreviewColor(value);

    private void MeshMaterialSelector_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (updatingMeshMaterialControls) return;
        MeshPreview.SelectedMaterialSlot = MeshMaterialSelector?.SelectedItem as MeshMaterialPreviewSlot;
        UpdateMeshMaterialControlValues();
        if (SelectedMeshMaterialSlot is { } selectedSlot) GLPreviewControl?.FocusSubMesh(selectedSlot.SlotIndex);
    }

    private void MeshMaterialSlider_ValueChanged(object? sender, global::Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (updatingMeshMaterialControls || SelectedMeshMaterialSlot is not { } slot) return;
        slot.CurrentColor = PreviewControlsCoordinator.CreateColorFromSliders(
            MeshMaterialRedSlider?.Value ?? 100,
            MeshMaterialGreenSlider?.Value ?? 100,
            MeshMaterialBlueSlider?.Value ?? 100,
            MeshMaterialAlphaSlider?.Value ?? 100);
        ApplyMaterialColorDisplay(PreviewControlsCoordinator.BuildMaterialColorDisplayState(slot.CurrentColor), updateSliders: false);
        ControlsCoordinator.ApplyMaterialOverrides();
    }

    private void ExecuteResetMeshMaterialColor()
    {
        if (SelectedMeshMaterialSlot is not { } slot) return;
        PreviewControlsCoordinator.ResetMaterialSlotRgb(slot);
        UpdateMeshMaterialControlValues();
        ControlsCoordinator.ApplyMaterialOverrides();
    }

    private void UpdateMeshMaterialControlValues()
    {
        var slot = SelectedMeshMaterialSlot;
        var color = slot?.CurrentColor ?? global::OpenTK.Mathematics.Vector4.One;
        ApplyMaterialColorDisplay(PreviewControlsCoordinator.BuildMaterialColorDisplayState(color), updateSliders: slot != null);
    }

    private void ApplyMaterialColorDisplay(MaterialColorDisplayState display, bool updateSliders)
    {
        if (updateSliders)
        {
            RunGuarded(ref updatingMeshMaterialControls, () =>
            {
                if (MeshMaterialAlphaSlider != null) MeshMaterialAlphaSlider.Value = display.AlphaPercent;
                if (MeshMaterialRedSlider != null) MeshMaterialRedSlider.Value = display.RedPercent;
                if (MeshMaterialGreenSlider != null) MeshMaterialGreenSlider.Value = display.GreenPercent;
                if (MeshMaterialBlueSlider != null) MeshMaterialBlueSlider.Value = display.BluePercent;
            });
        }

        if (MeshMaterialAlphaLabel != null) MeshMaterialAlphaLabel.Text = display.AlphaLabel;
        if (MeshMaterialRedLabel != null) MeshMaterialRedLabel.Text = display.RedLabel;
        if (MeshMaterialGreenLabel != null) MeshMaterialGreenLabel.Text = display.GreenLabel;
        if (MeshMaterialBlueLabel != null) MeshMaterialBlueLabel.Text = display.BlueLabel;
        if (MeshMaterialColorSwatch != null)
        {
            var swatchColor = global::Avalonia.Media.Color.FromArgb(255, display.SwatchR, display.SwatchG, display.SwatchB);
            if (_uiVirtualizationState.MeshMaterialColorSwatchBrush == null)
            {
                _uiVirtualizationState.MeshMaterialColorSwatchBrush = new SolidColorBrush(swatchColor);
                MeshMaterialColorSwatch.Background = _uiVirtualizationState.MeshMaterialColorSwatchBrush;
            }
            else
            {
                if (_uiVirtualizationState.MeshMaterialColorSwatchBrush.Color != swatchColor)
                {
                    _uiVirtualizationState.MeshMaterialColorSwatchBrush.Color = swatchColor;
                }

                if (!ReferenceEquals(MeshMaterialColorSwatch.Background, _uiVirtualizationState.MeshMaterialColorSwatchBrush))
                {
                    MeshMaterialColorSwatch.Background = _uiVirtualizationState.MeshMaterialColorSwatchBrush;
                }
            }
        }
    }
}
