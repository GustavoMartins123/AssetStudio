using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using AssetStudio.Avalonia.ViewModels;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Avalonia;

public sealed class MeshMaterialPreviewSlot
{
    public int SlotIndex { get; init; }
    public string MaterialName { get; init; } = string.Empty;
    public string MaterialSourceFileName { get; init; } = string.Empty;
    public long MaterialPathId { get; init; }
    public global::OpenTK.Mathematics.Vector4 BaseColor { get; init; } = global::OpenTK.Mathematics.Vector4.One;
    public global::OpenTK.Mathematics.Vector4 CurrentColor { get; set; } = global::OpenTK.Mathematics.Vector4.One;

    public override string ToString()
    {
        return $"{SlotIndex + 1}: {MaterialName}";
    }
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

    public override string ToString()
    {
        return Label;
    }
}

public partial class MainWindow
{
    private const double MinAvatarPreviewBoneScale = 0.1;
    private const double MaxAvatarPreviewBoneScale = 5.0;
    private const double MinAvatarPreviewMeshDensityPercent = 1.0;
    private const double MaxAvatarPreviewMeshDensityPercent = 100.0;
    private bool updatingAvatarPreviewControls;
    private DispatcherTimer? avatarPreviewSettingsSaveTimer;
    private readonly ObservableCollection<MeshMaterialPreviewSlot> meshMaterialPreviewSlots = new();
    private readonly ObservableCollection<PreviewCandidateItem> previewCandidateItems = new();
    private bool updatingMeshMaterialControls;
    private bool updatingPreviewCandidateControls;
    private long previewCandidateListVersion;
    private long previewCandidateSelectionVersion;
    private CancellationTokenSource? previewCandidateSelectionCts;
    private const int PreviewCandidateInitialBatchSize = 64;
    private const int PreviewCandidateAppendBatchSize = 128;

    private void ExecuteResetMeshView()
    {
        GLPreviewControl?.ResetView();
    }

    private void ExecuteRotateMeshLeft()
    {
        GLPreviewControl?.RotateLeft90();
    }

    private void ExecuteRotateMeshRight()
    {
        GLPreviewControl?.RotateRight90();
    }

    private void ExecuteRotateMeshUp()
    {
        GLPreviewControl?.RotateUp90();
    }

    private void ExecuteRotateMeshDown()
    {
        GLPreviewControl?.RotateDown90();
    }

    private static readonly string[] PreviewRenderModeLabels =
    {
        "Solid",
        "Wireframe",
        "Solid + Wire"
    };

    private void PreviewRenderModeSelector_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (updatingAvatarPreviewControls || PreviewRenderModeSelector == null)
        {
            return;
        }

        var idx = PreviewRenderModeSelector.SelectedIndex;
        if (idx < 0 || idx >= PreviewRenderModeLabels.Length)
        {
            return;
        }

        ApplyUnifiedDisplayWireframeMode(idx, saveSettings: true);
    }

    private void ApplyUnifiedDisplayWireframeMode(int mode, bool saveSettings)
    {
        var normalized = ((mode % PreviewRenderModeLabels.Length) + PreviewRenderModeLabels.Length) % PreviewRenderModeLabels.Length;
        updatingAvatarPreviewControls = true;
        try
        {
            MeshPreview.WireframeMode = normalized;
            if (PreviewRenderModeSelector != null && PreviewRenderModeSelector.SelectedIndex != normalized)
            {
                PreviewRenderModeSelector.SelectedIndex = normalized;
            }
        }
        finally
        {
            updatingAvatarPreviewControls = false;
        }

        if (GLPreviewControl != null)
        {
            GLPreviewControl.WireframeMode = normalized;
        }

        appSettings.ModelPreviewWireframeMode = normalized;
        if (saveSettings)
        {
            QueueAvatarPreviewSettingsSave();
        }
    }

    private void OnMeshPreviewViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (updatingAvatarPreviewControls || IsWindowClosingOrClosed)
        {
            return;
        }

        switch (e.PropertyName)
        {
            case nameof(MeshPreviewViewModel.ShowMesh):
                appSettings.ModelPreviewShowMesh = MeshPreview.ShowMesh;
                if (GLPreviewControl != null)
                {
                    GLPreviewControl.ShowMesh = MeshPreview.ShowMesh;
                }
                QueueAvatarPreviewSettingsSave();
                break;

            case nameof(MeshPreviewViewModel.UseTextures):
                appSettings.ModelPreviewUseTextures = MeshPreview.UseTextures;
                if (GLPreviewControl != null)
                {
                    GLPreviewControl.UseTextures = MeshPreview.UseTextures;
                }
                QueueAvatarPreviewSettingsSave();
                break;

            case nameof(MeshPreviewViewModel.ShowSkeleton):
                appSettings.ModelPreviewShowSkeleton = MeshPreview.ShowSkeleton;
                if (GLPreviewControl != null)
                {
                    GLPreviewControl.ShowSkeleton = MeshPreview.ShowSkeleton;
                }
                QueueAvatarPreviewSettingsSave();
                break;

            case nameof(MeshPreviewViewModel.SkeletonXRay):
                appSettings.ModelPreviewSkeletonXRay = MeshPreview.SkeletonXRay;
                if (GLPreviewControl != null)
                {
                    GLPreviewControl.SkeletonXRay = MeshPreview.SkeletonXRay;
                }
                QueueAvatarPreviewSettingsSave();
                break;

            case nameof(MeshPreviewViewModel.ShowFullModelGroup):
                OnShowFullModelGroupChanged();
                break;

            case nameof(MeshPreviewViewModel.IncludeInactiveFullObjectParts):
                OnIncludeInactiveFullObjectPartsChanged();
                break;

            case nameof(MeshPreviewViewModel.IsLooping):
            case nameof(MeshPreviewViewModel.PlaybackSpeed):
                SyncActiveAnimationLoopAndSpeed();
                break;
        }
    }

    private void OnShowFullModelGroupChanged()
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        var showFull = MeshPreview.ShowFullModelGroup;
        var selectedCandidate = SelectedPreviewCandidate;
        var selectedAsset = AssetListDataGrid?.SelectedItem as AssetItem;

        // 1. AnimationClip preview
        if (selectedCandidate?.AnimationClip != null)
        {
            PreviewAnimationClip(
                selectedCandidate.AnimationClip,
                selectedCandidate.Avatar,
                selectedCandidate.Mesh,
                selectedCandidate.AvatarId,
                selectedCandidate.MeshId,
                rebuildCandidateControls: false,
                selectedCandidate: selectedCandidate);
            return;
        }

        // 2. Avatar preview
        if (currentPreviewAvatar != null)
        {
            var targetCandidate = showFull
                ? (selectedCandidate?.IsModelGroup == true
                    ? selectedCandidate
                    : previewCandidateItems.FirstOrDefault(c => c.IsModelGroup) ?? selectedCandidate)
                : selectedCandidate;
            if (targetCandidate != null && PreviewCandidateSelector != null && !ReferenceEquals(PreviewCandidateSelector.SelectedItem, targetCandidate))
            {
                updatingPreviewCandidateControls = true;
                try
                {
                    PreviewCandidateSelector.SelectedItem = targetCandidate;
                    PreviewSession.SelectedPreviewCandidate = targetCandidate;
                }
                finally
                {
                    updatingPreviewCandidateControls = false;
                }
            }

            PreviewAvatar(
                currentPreviewAvatar,
                targetCandidate?.Mesh,
                targetCandidate?.MeshId,
                targetCandidate,
                preparedCandidates: previewCandidateItems.ToArray());
            return;
        }

        // 3. Mesh preview
        if (selectedAsset != null && previewCandidateItems.Count > 0)
        {
            PreviewCandidateItem? target = null;
            if (showFull)
            {
                target = previewCandidateItems.FirstOrDefault(c => c.IsModelGroup);
            }
            else
            {
                target = previewCandidateItems.FirstOrDefault(c => !c.IsModelGroup);
            }

            if (target == null)
            {
                return;
            }

            updatingPreviewCandidateControls = true;
            try
            {
                if (PreviewCandidateSelector != null)
                {
                    PreviewCandidateSelector.SelectedItem = target;
                }
                PreviewSession.SelectedPreviewCandidate = target;
            }
            finally
            {
                updatingPreviewCandidateControls = false;
            }

            if (target.IsModelGroup)
            {
                QueuePreviewCandidateSelection(target);
            }
            else if (target.Mesh != null)
            {
                PreviewMesh(selectedAsset, target.Mesh, rebuildCandidateControls: false, selectedCandidate: target, preferModelGroup: false);
            }
            else
            {
                QueuePreviewCandidateSelection(target);
            }
        }
    }

    private void OnIncludeInactiveFullObjectPartsChanged()
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        var selectedCandidate = SelectedPreviewCandidate;
        if (selectedCandidate?.AnimationClip != null)
        {
            PreviewAnimationClip(
                selectedCandidate.AnimationClip,
                selectedCandidate.Avatar,
                selectedCandidate.Mesh,
                selectedCandidate.AvatarId,
                selectedCandidate.MeshId,
                rebuildCandidateControls: false,
                selectedCandidate: selectedCandidate);
            return;
        }

        if (currentPreviewAnimationClip != null)
        {
            PreviewAnimationClip(
                currentPreviewAnimationClip,
                currentPreviewAvatar,
                currentPreviewMesh,
                rebuildCandidateControls: false,
                selectedCandidate: selectedCandidate);
            return;
        }

        if (currentPreviewAvatar != null)
        {
            PreviewAvatar(
                currentPreviewAvatar,
                selectedCandidate?.Mesh,
                selectedCandidate?.MeshId,
                selectedCandidate,
                preparedCandidates: previewCandidateItems.ToArray());
        }
    }

    private void OnGlPreviewDisplayOptionsChanged()
    {
        if (IsWindowClosingOrClosed || GLPreviewControl == null)
        {
            return;
        }

        updatingAvatarPreviewControls = true;
        try
        {
            var wf = ((GLPreviewControl.WireframeMode % PreviewRenderModeLabels.Length) + PreviewRenderModeLabels.Length) % PreviewRenderModeLabels.Length;
            MeshPreview.WireframeMode = wf;
            MeshPreview.ShadeMode = GLPreviewControl.ShadeMode;
            MeshPreview.NormalMode = GLPreviewControl.NormalMode;
            MeshPreview.ShowMesh = GLPreviewControl.ShowMesh;
            MeshPreview.UseTextures = GLPreviewControl.UseTextures;
            MeshPreview.ShowSkeleton = GLPreviewControl.ShowSkeleton;
            MeshPreview.SkeletonXRay = GLPreviewControl.SkeletonXRay;
            if (PreviewRenderModeSelector != null && PreviewRenderModeSelector.SelectedIndex != wf)
            {
                PreviewRenderModeSelector.SelectedIndex = wf;
            }
        }
        finally
        {
            updatingAvatarPreviewControls = false;
        }

        appSettings.ModelPreviewWireframeMode = MeshPreview.WireframeMode;
        appSettings.ModelPreviewShowMesh = MeshPreview.ShowMesh;
        appSettings.ModelPreviewUseTextures = MeshPreview.UseTextures;
        appSettings.ModelPreviewShowSkeleton = MeshPreview.ShowSkeleton;
        appSettings.ModelPreviewSkeletonXRay = MeshPreview.SkeletonXRay;
        QueueAvatarPreviewSettingsSave();
    }

    private void PreviewViewPresetSelector_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (updatingAvatarPreviewControls
            || PreviewViewPresetSelector?.SelectedItem is not MeshPreviewViewPreset preset)
        {
            return;
        }

        appSettings.ModelPreviewViewPreset = preset.ToString();
        MeshPreview.ViewPreset = preset;
        if (GLPreviewControl != null)
        {
            GLPreviewControl.ViewPreset = preset;
        }
        QueueAvatarPreviewSettingsSave();
    }

    private void BoneSizeSlider_ValueChanged(object? sender, global::Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (updatingAvatarPreviewControls || BoneSizeSlider == null)
        {
            return;
        }

        var boneScale = Math.Clamp(BoneSizeSlider.Value, MinAvatarPreviewBoneScale, MaxAvatarPreviewBoneScale);
        appSettings.AvatarPreviewBoneScale = boneScale;
        ApplyAvatarPreviewBoneScale(boneScale);
        QueueAvatarPreviewSettingsSave();
    }

    private void AvatarMeshDensitySlider_ValueChanged(object? sender, global::Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (updatingAvatarPreviewControls || AvatarMeshDensitySlider == null)
        {
            return;
        }

        var densityPercent = Math.Clamp(AvatarMeshDensitySlider.Value, MinAvatarPreviewMeshDensityPercent, MaxAvatarPreviewMeshDensityPercent);
        appSettings.AvatarPreviewMeshDensityPercent = densityPercent;
        ApplyAvatarPreviewMeshDensity(densityPercent);
        QueueAvatarPreviewSettingsSave();
    }

    private void ApplyAvatarPreviewControlSettings()
    {
        var boneScale = Math.Clamp(appSettings.AvatarPreviewBoneScale, MinAvatarPreviewBoneScale, MaxAvatarPreviewBoneScale);
        var densityPercent = Math.Clamp(appSettings.AvatarPreviewMeshDensityPercent, MinAvatarPreviewMeshDensityPercent, MaxAvatarPreviewMeshDensityPercent);
        var viewPreset = Enum.TryParse<MeshPreviewViewPreset>(appSettings.ModelPreviewViewPreset, ignoreCase: true, out var parsedViewPreset)
            && Enum.IsDefined(parsedViewPreset)
                ? parsedViewPreset
                : MeshPreviewViewPreset.Auto;
        var wireframeMode = ((appSettings.ModelPreviewWireframeMode % PreviewRenderModeLabels.Length) + PreviewRenderModeLabels.Length) % PreviewRenderModeLabels.Length;
        var showMesh = appSettings.ModelPreviewShowMesh;
        var useTextures = appSettings.ModelPreviewUseTextures;
        var showSkeleton = appSettings.ModelPreviewShowSkeleton;
        var skeletonXRay = appSettings.ModelPreviewSkeletonXRay;

        appSettings.AvatarPreviewBoneScale = boneScale;
        appSettings.AvatarPreviewMeshDensityPercent = densityPercent;
        appSettings.ModelPreviewViewPreset = viewPreset.ToString();
        appSettings.ModelPreviewWireframeMode = wireframeMode;

        updatingAvatarPreviewControls = true;
        try
        {
            if (BoneSizeSlider != null)
            {
                BoneSizeSlider.Value = boneScale;
            }
            if (AvatarMeshDensitySlider != null)
            {
                AvatarMeshDensitySlider.Value = densityPercent;
            }
            if (PreviewViewPresetSelector != null)
            {
                PreviewViewPresetSelector.ItemsSource ??= Enum.GetValues<MeshPreviewViewPreset>();
                PreviewViewPresetSelector.SelectedItem = viewPreset;
            }
            if (PreviewRenderModeSelector != null)
            {
                PreviewRenderModeSelector.ItemsSource ??= PreviewRenderModeLabels;
                PreviewRenderModeSelector.SelectedIndex = wireframeMode;
            }

            MeshPreview.WireframeMode = wireframeMode;
            MeshPreview.ShowMesh = showMesh;
            MeshPreview.UseTextures = useTextures;
            MeshPreview.ShowSkeleton = showSkeleton;
            MeshPreview.SkeletonXRay = skeletonXRay;
        }
        finally
        {
            updatingAvatarPreviewControls = false;
        }

        ApplyAvatarPreviewBoneScale(boneScale);
        ApplyAvatarPreviewMeshDensity(densityPercent);
        MeshPreview.ViewPreset = viewPreset;
        if (GLPreviewControl != null)
        {
            GLPreviewControl.ViewPreset = viewPreset;
            GLPreviewControl.WireframeMode = wireframeMode;
            GLPreviewControl.ShowMesh = showMesh;
            GLPreviewControl.UseTextures = useTextures;
            GLPreviewControl.ShowSkeleton = showSkeleton;
            GLPreviewControl.SkeletonXRay = skeletonXRay;
        }
    }

    private void ApplyAvatarPreviewBoneScale(double boneScale)
    {
        MeshPreview.BoneScale = boneScale;
        if (GLPreviewControl != null)
        {
            GLPreviewControl.BoneScale = (float)boneScale;
        }
    }

    private void ApplyAvatarPreviewMeshDensity(double densityPercent)
    {
        MeshPreview.MeshDensityPercent = densityPercent;
        if (GLPreviewControl != null)
        {
            GLPreviewControl.PreviewMeshDensityPercent = (float)densityPercent;
        }
    }

    private void ShowPreviewGeometryControls(bool showBoneControls)
    {
        MeshPreview.IsGeometryControlsVisible = true;
        MeshPreview.IsBoneControlsVisible = showBoneControls;
    }

    private Services.MeshPreviewBlendShapeSession? _activeBlendShapeSession;

    private void AttachInteractiveBlendShapes(
        AssetStudio.Models.Scene3DPreviewSnapshot snapshot,
        IReadOnlyList<Services.UnifiedMeshPartInput> parts,
        bool preserveMatchingWeights = false)
    {
        var previousSession = _activeBlendShapeSession;
        var session = Services.MeshPreviewBlendShapeSession.TryCreate(snapshot, parts);
        if (session == null || !session.HasBlendShapes)
        {
            ClearInteractiveBlendShapes();
            return;
        }

        if (preserveMatchingWeights
            && previousSession != null
            && previousSession.Channels.Count == session.Channels.Count)
        {
            bool sameLayout = true;
            for (int i = 0; i < session.Channels.Count; i++)
            {
                if (!string.Equals(previousSession.Channels[i].ChannelName, session.Channels[i].ChannelName, StringComparison.Ordinal))
                {
                    sameLayout = false;
                    break;
                }
            }

            if (sameLayout)
            {
                for (int i = 0; i < session.Channels.Count; i++)
                {
                    session.SetWeight(i, previousSession.GetWeight(i));
                }
            }
        }

        _activeBlendShapeSession = session;
        var channelVms = new List<MeshBlendShapeChannelViewModel>(session.Channels.Count);
        for (int i = 0; i < session.Channels.Count; i++)
        {
            var ch = session.Channels[i];
            var vm = new MeshBlendShapeChannelViewModel(
                channelIndex: ch.GlobalIndex,
                meshName: ch.MeshName,
                channelName: ch.ChannelName,
                defaultWeight: ch.DefaultWeight,
                minWeight: ch.MinWeight,
                maxWeight: ch.MaxWeight,
                prefixMeshName: ch.PrefixMeshName,
                onWeightChanged: OnInteractiveBlendShapeWeightChanged);
            vm.SetWeightSilently(session.GetWeight(ch.GlobalIndex));
            channelVms.Add(vm);
        }

        MeshPreview.SetBlendShapes(channelVms);
        if (session.HasAnyNonZeroWeight && GLPreviewControl is { IsScene3DMode: true } glPreview)
        {
            glPreview.SetScene3DAnimationFrame(session.EvaluateFrame());
        }
    }

    private void ClearInteractiveBlendShapes()
    {
        var hadSession = _activeBlendShapeSession != null;
        _activeBlendShapeSession = null;
        MeshPreview.ClearBlendShapes();
        if (hadSession && GLPreviewControl is { IsScene3DMode: true } glPreview)
        {
            glPreview.ClearScene3DAnimationFrame();
        }
    }

    private void OnInteractiveBlendShapeWeightChanged(int channelIndex, float weight)
    {
        var session = _activeBlendShapeSession;
        if (session == null || GLPreviewControl is not { IsScene3DMode: true } glPreview)
        {
            return;
        }

        if (!session.SetWeight(channelIndex, weight))
        {
            return;
        }

        if (!session.HasAnyNonZeroWeight)
        {
            glPreview.ClearScene3DAnimationFrame();
        }
        else
        {
            glPreview.SetScene3DAnimationFrame(session.EvaluateFrame());
        }
    }

    private void ExecuteResetBlendShapes()
    {
        var session = _activeBlendShapeSession;
        MeshPreview.ResetAllBlendShapeValuesSilently(toDefaultWeights: false);
        if (session == null)
        {
            return;
        }

        session.ResetAll(toDefaultWeights: false);
        if (GLPreviewControl is { IsScene3DMode: true } glPreview)
        {
            glPreview.ClearScene3DAnimationFrame();
        }
    }

    /// <summary>
    /// Strictly in-memory lookup (zero disk I/O) for serialized SkinnedMeshRenderer default BlendShape weights.
    /// </summary>
    private float[]? TryFindInMemoryBlendShapeWeights(Mesh mesh)
    {
        if (mesh?.m_Shapes is not { channels.Length: > 0 } || mesh.assetsFile == null)
        {
            return null;
        }

        var loadedFiles = assetsManager?.assetsFileList;
        if (loadedFiles == null || loadedFiles.Count == 0)
        {
            return null;
        }

        var meshPathId = mesh.m_PathID;
        var meshFile = mesh.assetsFile;
        for (int f = 0; f < loadedFiles.Count; f++)
        {
            var objs = loadedFiles[f]?.Objects;
            if (objs == null)
            {
                continue;
            }

            for (int i = 0; i < objs.Count; i++)
            {
                if (objs[i] is SkinnedMeshRenderer smr
                    && smr.m_BlendShapeWeights is { Length: > 0 } weights
                    && smr.m_Mesh != null
                    && !smr.m_Mesh.IsNull
                    && smr.m_Mesh.m_PathID == meshPathId)
                {
                    if (smr.m_Mesh.TryGet(out var resolved) && ReferenceEquals(resolved, mesh))
                    {
                        return weights;
                    }

                    if (smr.m_Mesh.m_FileID == 0 && ReferenceEquals(smr.assetsFile, meshFile))
                    {
                        return weights;
                    }
                }
            }
        }

        return null;
    }

    private void HidePreviewGeometryControls()
    {
        ClearInteractiveBlendShapes();
        MeshPreview.IsGeometryControlsVisible = false;
        MeshPreview.IsBoneControlsVisible = false;
    }

    private void ClearPreviewCandidateControls()
    {
        previewCandidateListVersion++;
        previewCandidateSelectionVersion++;
        previewCandidateSelectionCts?.Cancel();
        PreviewSession.ClearCandidates();
        MeshPreview.SetAvailableAnimations(null, null);
        MeshPreview.ClearModelGroupContext();
        updatingPreviewCandidateControls = true;
        try
        {
            if (PreviewCandidateSelector != null)
            {
                PreviewCandidateSelector.SelectedItem = null;
                PreviewCandidateSelector.SelectedIndex = -1;
                if (PreviewCandidateSelector.ItemsSource != previewCandidateItems)
                {
                    PreviewCandidateSelector.ItemsSource = previewCandidateItems;
                }
            }

            previewCandidateItems.Clear();
        }
        finally
        {
            updatingPreviewCandidateControls = false;
        }
    }

    private void BuildPreviewCandidateControls(
        IReadOnlyList<PreviewCandidateItem> candidates,
        PreviewCandidateItem? selectedCandidate,
        string label)
    {
        var version = ++previewCandidateListVersion;
        updatingPreviewCandidateControls = true;
        var initialCount = Math.Min(candidates.Count, PreviewCandidateInitialBatchSize);
        try
        {
            if (PreviewCandidateSelector != null)
            {
                PreviewCandidateSelector.SelectedItem = null;
                PreviewCandidateSelector.SelectedIndex = -1;
                if (PreviewCandidateSelector.ItemsSource != previewCandidateItems)
                {
                    PreviewCandidateSelector.ItemsSource = previewCandidateItems;
                }
            }

            previewCandidateItems.Clear();
            for (var i = 0; i < initialCount; i++)
            {
                previewCandidateItems.Add(candidates[i]);
            }

            if (PreviewCandidateSelector != null && previewCandidateItems.Count > 0)
            {
                var selectedIndex = -1;
                if (selectedCandidate != null)
                {
                    selectedIndex = previewCandidateItems.IndexOf(selectedCandidate);
                    if (selectedIndex < 0)
                    {
                        for (var i = 0; i < previewCandidateItems.Count; i++)
                        {
                            var item = previewCandidateItems[i];
                            bool groupMatch = !string.IsNullOrWhiteSpace(selectedCandidate.ModelGroupId)
                                && string.Equals(item.ModelGroupId, selectedCandidate.ModelGroupId, StringComparison.Ordinal);
                            bool pairMatch = string.Equals(item.AvatarId, selectedCandidate.AvatarId, StringComparison.Ordinal)
                                && string.Equals(item.MeshId, selectedCandidate.MeshId, StringComparison.Ordinal)
                                && (!string.IsNullOrWhiteSpace(selectedCandidate.AvatarId) || !string.IsNullOrWhiteSpace(selectedCandidate.MeshId));
                            bool labelMatch = !string.IsNullOrWhiteSpace(selectedCandidate.Label)
                                && string.Equals(item.Label, selectedCandidate.Label, StringComparison.Ordinal);
                            if (groupMatch || pairMatch || labelMatch)
                            {
                                previewCandidateItems[i] = selectedCandidate;
                                selectedIndex = i;
                                break;
                            }
                        }
                    }
                }
                PreviewCandidateSelector.SelectedIndex = selectedIndex >= 0 ? selectedIndex : 0;
            }
        }
        finally
        {
            updatingPreviewCandidateControls = false;
        }

        var initialSlice = previewCandidateItems.ToArray();
        var effectiveSelected = PreviewCandidateSelector?.SelectedItem as PreviewCandidateItem ?? selectedCandidate;
        PreviewSession.SetCandidates(initialSlice, effectiveSelected, label);
        if (candidates.Any(c => c.AnimationClip != null))
        {
            MeshPreview.SetAvailableAnimations(initialSlice, effectiveSelected);
        }

        if (initialCount < candidates.Count)
        {
            _ = AppendPreviewCandidatesAsync(candidates.Skip(initialCount).ToList(), version);
        }
    }

    private async Task AppendPreviewCandidatesAsync(IReadOnlyList<PreviewCandidateItem> candidates, long version)
    {
        var index = 0;
        while (index < candidates.Count && version == previewCandidateListVersion)
        {
            var start = index;
            var count = Math.Min(PreviewCandidateAppendBatchSize, candidates.Count - index);
            index += count;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (version != previewCandidateListVersion)
                {
                    return;
                }

                var chunk = new PreviewCandidateItem[count];
                for (var i = 0; i < count; i++)
                {
                    var item = candidates[start + i];
                    previewCandidateItems.Add(item);
                    chunk[i] = item;
                }
                PreviewSession.AppendCandidates(chunk);
            }, DispatcherPriority.Background);

            await Task.Delay(1);
        }
    }

    private PreviewCandidateItem? SelectedPreviewCandidate =>
        (PreviewCandidateSelector?.SelectedItem as PreviewCandidateItem) ?? PreviewSession.SelectedPreviewCandidate;

    private void PreviewCandidateSelector_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (updatingPreviewCandidateControls)
        {
            return;
        }

        var candidate = PreviewCandidateSelector?.SelectedItem as PreviewCandidateItem;
        PreviewSession.SelectedPreviewCandidate = candidate;
        if (candidate?.AnimationClip != null)
        {
            MeshPreview.SelectedAnimation = candidate;
        }
        if (candidate == null)
        {
            return;
        }

        if (candidate.AnimationClip != null
            || candidate.Avatar != null
            || candidate.Mesh != null
            || candidate.IsModelGroup)
        {
            if (candidate.AnimationClip == null && MeshPreview.HasMultiPartModelGroup)
            {
                updatingAvatarPreviewControls = true;
                try
                {
                    MeshPreview.ShowFullModelGroup = candidate.IsModelGroup;
                }
                finally
                {
                    updatingAvatarPreviewControls = false;
                }
            }

            QueuePreviewCandidateSelection(candidate);
        }
    }

    private void QueuePreviewCandidateSelection(PreviewCandidateItem candidate)
    {
        previewCandidateSelectionCts?.Cancel();
        previewCandidateSelectionCts?.Dispose();
        previewCandidateSelectionCts = new CancellationTokenSource();
        var token = previewCandidateSelectionCts.Token;
        var version = ++previewCandidateSelectionVersion;

        if (candidate.AnimationClip != null
            && TryGetCachedAnimationTargetPreview(candidate.AnimationClip, candidate, out var cachedOutcome)
            && cachedOutcome != null)
        {
            _animationPreviewCoordinator.CancelCurrent();
            ApplyPreparedAnimationClipPreviewOnUI(candidate.AnimationClip, cachedOutcome, rebuildCandidateControls: false);
            return;
        }

        StatusStripUpdate(candidate.AnimationClip != null
            ? "Preparing animation target..."
            : candidate.Avatar != null
                ? "Preparing avatar target..."
                : candidate.IsModelGroup
                    ? "Preparing model group target..."
                    : "Preparing mesh target...");

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(10, token);
                var preparedCandidate = PreparePreviewCandidateSelection(candidate, token);
                token.ThrowIfCancellationRequested();

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested || version != previewCandidateSelectionVersion)
                    {
                        return;
                    }

                    ApplyPreparedPreviewCandidateSelection(preparedCandidate);
                });
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logger.Log(LoggerEvent.Error, $"Preview candidate selection failed: {ex}");
                Dispatcher.UIThread.Post(() =>
                {
                    if (version == previewCandidateSelectionVersion)
                    {
                        StatusStripUpdate($"Preview target error: {ex.Message}");
                    }
                });
            }
        }, token);
    }

    private PreviewCandidateItem PreparePreviewCandidateSelection(PreviewCandidateItem candidate, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        if (candidate.AnimationClip != null)
        {
            var resolvedCandidate = ResolveAnimationClipPreviewCandidate(candidate, cacheRelation: false) ?? candidate;
            token.ThrowIfCancellationRequested();
            var groupMeshes = ResolveModelGroupMeshesForPreview(resolvedCandidate, token);
            var mesh = resolvedCandidate.Mesh ?? groupMeshes.FirstOrDefault();

            return new PreviewCandidateItem
            {
                AnimationClip = resolvedCandidate.AnimationClip,
                Avatar = resolvedCandidate.Avatar,
                Mesh = mesh,
                AvatarId = resolvedCandidate.AvatarId,
                MeshId = !string.IsNullOrWhiteSpace(resolvedCandidate.MeshId) ? resolvedCandidate.MeshId : GetPreviewObjectKey(mesh),
                ModelGroupId = resolvedCandidate.ModelGroupId,
                ModelGroupName = resolvedCandidate.ModelGroupName,
                ModelGroupKind = resolvedCandidate.ModelGroupKind,
                ModelGroupMeshIds = resolvedCandidate.ModelGroupMeshIds,
                ModelGroupMeshInfos = resolvedCandidate.ModelGroupMeshInfos,
                ModelGroupMeshes = groupMeshes,
                ModelGroupTransforms = ResolveModelGroupTransformsForPreview(resolvedCandidate, groupMeshes.Count),
                ModelGroupMeshCount = resolvedCandidate.ModelGroupMeshCount,
                ModelGroupConfidence = resolvedCandidate.ModelGroupConfidence,
                IsCurrentPreviewFallback = resolvedCandidate.IsCurrentPreviewFallback,
                Label = resolvedCandidate.Label
            };
        }

        if (candidate.Avatar != null)
        {
            var mesh = candidate.Mesh;
            if (mesh == null && !string.IsNullOrWhiteSpace(candidate.MeshId))
            {
                mesh = ResolveMeshPreviewCandidate(candidate.MeshId);
            }

            token.ThrowIfCancellationRequested();
            var groupMeshes = ResolveModelGroupMeshesForPreview(candidate, token);
            mesh ??= groupMeshes.FirstOrDefault();

            return new PreviewCandidateItem
            {
                Avatar = candidate.Avatar,
                Mesh = mesh,
                AvatarId = candidate.AvatarId,
                MeshId = !string.IsNullOrWhiteSpace(candidate.MeshId) ? candidate.MeshId : GetPreviewObjectKey(mesh),
                ModelGroupId = candidate.ModelGroupId,
                ModelGroupName = candidate.ModelGroupName,
                ModelGroupKind = candidate.ModelGroupKind,
                ModelGroupMeshIds = candidate.ModelGroupMeshIds,
                ModelGroupMeshInfos = candidate.ModelGroupMeshInfos,
                ModelGroupMeshes = groupMeshes,
                ModelGroupTransforms = ResolveModelGroupTransformsForPreview(candidate, groupMeshes.Count),
                ModelGroupMeshCount = candidate.ModelGroupMeshCount,
                ModelGroupConfidence = candidate.ModelGroupConfidence,
                IsCurrentPreviewFallback = candidate.IsCurrentPreviewFallback,
                Label = candidate.Label
            };
        }

        if (candidate.Mesh != null || !string.IsNullOrWhiteSpace(candidate.MeshId) || candidate.IsModelGroup)
        {
            var mesh = candidate.Mesh;
            if (mesh == null && !string.IsNullOrWhiteSpace(candidate.MeshId))
            {
                mesh = ResolveMeshPreviewCandidate(candidate.MeshId);
            }

            token.ThrowIfCancellationRequested();
            var groupMeshes = ResolveModelGroupMeshesForPreview(candidate, token);
            mesh ??= groupMeshes.FirstOrDefault();

            return new PreviewCandidateItem
            {
                AnimationClip = candidate.AnimationClip,
                Avatar = candidate.Avatar,
                Mesh = mesh,
                AvatarId = candidate.AvatarId,
                MeshId = !string.IsNullOrWhiteSpace(candidate.MeshId) ? candidate.MeshId : GetPreviewObjectKey(mesh),
                ModelGroupId = candidate.ModelGroupId,
                ModelGroupName = candidate.ModelGroupName,
                ModelGroupKind = candidate.ModelGroupKind,
                ModelGroupMeshIds = candidate.ModelGroupMeshIds,
                ModelGroupMeshInfos = candidate.ModelGroupMeshInfos,
                ModelGroupMeshes = groupMeshes,
                ModelGroupTransforms = ResolveModelGroupTransformsForPreview(candidate, groupMeshes.Count),
                ModelGroupMeshCount = candidate.ModelGroupMeshCount,
                ModelGroupConfidence = candidate.ModelGroupConfidence,
                IsCurrentPreviewFallback = candidate.IsCurrentPreviewFallback,
                Label = candidate.Label
            };
        }

        return candidate;
    }

    private void ApplyPreparedPreviewCandidateSelection(PreviewCandidateItem candidate)
    {
        if (candidate.AnimationClip != null)
        {
            PreviewAnimationClip(
                candidate.AnimationClip,
                candidate.Avatar,
                candidate.Mesh,
                candidate.AvatarId,
                candidate.MeshId,
                rebuildCandidateControls: false,
                selectedCandidate: candidate);
        }
        else if (candidate.Avatar != null)
        {
            PreviewAvatar(
                candidate.Avatar,
                candidate.Mesh,
                candidate.MeshId,
                candidate,
                preparedCandidates: previewCandidateItems.ToArray());
        }
        else if (candidate.IsModelGroup)
        {
            PreviewModelGroupCandidate(candidate);
        }
        else if (candidate.Mesh != null && AssetListDataGrid.SelectedItem is AssetItem selectedAsset)
        {
            PreviewMesh(selectedAsset, candidate.Mesh, rebuildCandidateControls: false, selectedCandidate: candidate, preferModelGroup: false);
        }
    }

    private void QueueAvatarPreviewSettingsSave()
    {
        avatarPreviewSettingsSaveTimer ??= new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(300)
        };
        avatarPreviewSettingsSaveTimer.Tick -= AvatarPreviewSettingsSaveTimer_Tick;
        avatarPreviewSettingsSaveTimer.Tick += AvatarPreviewSettingsSaveTimer_Tick;
        avatarPreviewSettingsSaveTimer.Stop();
        avatarPreviewSettingsSaveTimer.Start();
    }

    private void AvatarPreviewSettingsSaveTimer_Tick(object? sender, EventArgs e)
    {
        avatarPreviewSettingsSaveTimer?.Stop();
        SaveAppSettings();
    }

    private void FlushAvatarPreviewSettingsSave()
    {
        avatarPreviewSettingsSaveTimer?.Stop();
        SaveAppSettings();
    }

    private void ClearMeshMaterialControls()
    {
        ClearInteractiveBlendShapes();
        MeshPreview.ClearMaterialSlots();
        updatingMeshMaterialControls = true;
        try
        {
            if (MeshMaterialSelector != null)
            {
                MeshMaterialSelector.SelectedItem = null;
                MeshMaterialSelector.SelectedIndex = -1;
                if (MeshMaterialSelector.ItemsSource != meshMaterialPreviewSlots)
                {
                    MeshMaterialSelector.ItemsSource = meshMaterialPreviewSlots;
                }
            }
            meshMaterialPreviewSlots.Clear();
        }
        finally
        {
            updatingMeshMaterialControls = false;
        }

        GLPreviewControl?.SetMaterialOverrides(null);
    }

    private void BuildMeshMaterialControls(AssetStudio.Mesh mesh, IReadOnlyList<AssetStudio.Material?> materials)
    {
        updatingMeshMaterialControls = true;
        try
        {
            if (MeshMaterialSelector != null)
            {
                MeshMaterialSelector.SelectedItem = null;
                MeshMaterialSelector.SelectedIndex = -1;
                if (MeshMaterialSelector.ItemsSource != meshMaterialPreviewSlots)
                {
                    MeshMaterialSelector.ItemsSource = meshMaterialPreviewSlots;
                }
            }

            meshMaterialPreviewSlots.Clear();
            int slotCount = Math.Max(mesh.m_SubMeshes?.Length ?? 0, materials.Count);

            for (int i = 0; i < slotCount; i++)
            {
                var material = i < materials.Count ? materials[i] : null;
                var baseColor = GetMeshMaterialBaseColor(material);
                meshMaterialPreviewSlots.Add(new MeshMaterialPreviewSlot
                {
                    SlotIndex = i,
                    MaterialName = string.IsNullOrEmpty(material?.m_Name) ? "No Material" : material!.m_Name,
                    BaseColor = baseColor,
                    CurrentColor = baseColor
                });
            }

            if (MeshMaterialSelector != null)
            {
                MeshMaterialSelector.SelectedIndex = meshMaterialPreviewSlots.Count > 0 ? 0 : -1;
            }
        }
        finally
        {
            updatingMeshMaterialControls = false;
        }

        MeshPreview.SetMaterialSlots(meshMaterialPreviewSlots.ToArray(), selectedIndex: 0);
        UpdateMeshMaterialControlValues();
        ApplyMeshMaterialOverrides();
    }

    private void BuildMeshMaterialControlsFromResolved(
        AssetStudio.Mesh mesh,
        IReadOnlyList<ResolvedMeshSubMeshMaterial> resolvedSlots)
    {
        var maxResolvedIndex = resolvedSlots.Count > 0 ? resolvedSlots.Max(s => s.SubMeshIndex) + 1 : 0;
        var slotCount = Math.Max(mesh.m_SubMeshes?.Length ?? 0, maxResolvedIndex);
        var bySubMesh = new Dictionary<int, ResolvedMeshSubMeshMaterial>(resolvedSlots.Count);
        foreach (var slot in resolvedSlots)
        {
            if (slot.SubMeshIndex >= 0 && !bySubMesh.ContainsKey(slot.SubMeshIndex))
            {
                bySubMesh[slot.SubMeshIndex] = slot;
            }
        }

        var specs = new List<(string MaterialName, global::OpenTK.Mathematics.Vector4 BaseColor)>(slotCount);
        for (int i = 0; i < slotCount; i++)
        {
            if (bySubMesh.TryGetValue(i, out var resolved))
            {
                var name = !string.IsNullOrWhiteSpace(resolved.MaterialName)
                    ? resolved.MaterialName
                    : !string.IsNullOrWhiteSpace(resolved.MaterialAssetId)
                        ? GetPreviewHandleName(resolved.MaterialAssetId, "Material")
                        : "No Material";
                var baseColor = new global::OpenTK.Mathematics.Vector4(
                    ClampPreviewColor(resolved.BaseColorR),
                    ClampPreviewColor(resolved.BaseColorG),
                    ClampPreviewColor(resolved.BaseColorB),
                    ClampPreviewColor(resolved.BaseColorA));
                specs.Add((name, baseColor));
            }
            else
            {
                specs.Add(("No Material", global::OpenTK.Mathematics.Vector4.One));
            }
        }

        BuildMeshMaterialControlsFromSlotSpecs(specs);
    }

    private void BuildMeshMaterialControlsFromSlotSpecs(
        IReadOnlyList<(string MaterialName, global::OpenTK.Mathematics.Vector4 BaseColor)> slots)
    {
        updatingMeshMaterialControls = true;
        try
        {
            if (MeshMaterialSelector != null)
            {
                MeshMaterialSelector.SelectedItem = null;
                MeshMaterialSelector.SelectedIndex = -1;
                if (MeshMaterialSelector.ItemsSource != meshMaterialPreviewSlots)
                {
                    MeshMaterialSelector.ItemsSource = meshMaterialPreviewSlots;
                }
            }

            meshMaterialPreviewSlots.Clear();
            for (int i = 0; i < slots.Count; i++)
            {
                var slot = slots[i];
                meshMaterialPreviewSlots.Add(new MeshMaterialPreviewSlot
                {
                    SlotIndex = i,
                    MaterialName = string.IsNullOrEmpty(slot.MaterialName) ? "No Material" : slot.MaterialName,
                    BaseColor = slot.BaseColor,
                    CurrentColor = slot.BaseColor
                });
            }

            if (MeshMaterialSelector != null)
            {
                MeshMaterialSelector.SelectedIndex = meshMaterialPreviewSlots.Count > 0 ? 0 : -1;
            }
        }
        finally
        {
            updatingMeshMaterialControls = false;
        }

        MeshPreview.SetMaterialSlots(meshMaterialPreviewSlots.ToArray(), selectedIndex: 0);
        UpdateMeshMaterialControlValues();
        ApplyMeshMaterialOverrides();
    }

    private void BuildMeshMaterialControlsFromUnifiedSurfaces(
        IReadOnlyList<AssetStudio.Models.Scene3DResolvedSurface> surfaces)
    {
        updatingMeshMaterialControls = true;
        try
        {
            if (MeshMaterialSelector != null)
            {
                MeshMaterialSelector.SelectedItem = null;
                MeshMaterialSelector.SelectedIndex = -1;
                if (MeshMaterialSelector.ItemsSource != meshMaterialPreviewSlots)
                {
                    MeshMaterialSelector.ItemsSource = meshMaterialPreviewSlots;
                }
            }

            meshMaterialPreviewSlots.Clear();
            for (int i = 0; i < surfaces.Count; i++)
            {
                var surface = surfaces[i];
                var baseColor = new global::OpenTK.Mathematics.Vector4(
                    ClampPreviewColor(surface.BaseColor.X),
                    ClampPreviewColor(surface.BaseColor.Y),
                    ClampPreviewColor(surface.BaseColor.Z),
                    ClampPreviewColor(surface.BaseColor.W));
                meshMaterialPreviewSlots.Add(new MeshMaterialPreviewSlot
                {
                    SlotIndex = i,
                    MaterialName = string.IsNullOrWhiteSpace(surface.MaterialName) ? "No Material" : surface.MaterialName,
                    MaterialSourceFileName = surface.MaterialSourceFileName ?? string.Empty,
                    MaterialPathId = surface.MaterialPathId,
                    BaseColor = baseColor,
                    CurrentColor = baseColor
                });
            }

            if (MeshMaterialSelector != null)
            {
                MeshMaterialSelector.SelectedIndex = meshMaterialPreviewSlots.Count > 0 ? 0 : -1;
            }
        }
        finally
        {
            updatingMeshMaterialControls = false;
        }

        MeshPreview.SetMaterialSlots(meshMaterialPreviewSlots.ToArray(), selectedIndex: 0);
        UpdateMeshMaterialControlValues();
        ApplyMeshMaterialOverrides();
    }

    private void BuildMeshMaterialControlsForSlots(IReadOnlyList<AssetStudio.Material?> materials)
    {
        updatingMeshMaterialControls = true;
        try
        {
            if (MeshMaterialSelector != null)
            {
                MeshMaterialSelector.SelectedItem = null;
                MeshMaterialSelector.SelectedIndex = -1;
                if (MeshMaterialSelector.ItemsSource != meshMaterialPreviewSlots)
                {
                    MeshMaterialSelector.ItemsSource = meshMaterialPreviewSlots;
                }
            }

            meshMaterialPreviewSlots.Clear();
            for (int i = 0; i < materials.Count; i++)
            {
                var material = materials[i];
                var baseColor = GetMeshMaterialBaseColor(material);
                meshMaterialPreviewSlots.Add(new MeshMaterialPreviewSlot
                {
                    SlotIndex = i,
                    MaterialName = string.IsNullOrEmpty(material?.m_Name) ? "No Material" : material!.m_Name,
                    BaseColor = baseColor,
                    CurrentColor = baseColor
                });
            }

            if (MeshMaterialSelector != null)
            {
                MeshMaterialSelector.SelectedIndex = meshMaterialPreviewSlots.Count > 0 ? 0 : -1;
            }
        }
        finally
        {
            updatingMeshMaterialControls = false;
        }

        MeshPreview.SetMaterialSlots(meshMaterialPreviewSlots.ToArray(), selectedIndex: 0);
        UpdateMeshMaterialControlValues();
        ApplyMeshMaterialOverrides();
    }

    private global::OpenTK.Mathematics.Vector4 GetMeshMaterialBaseColor(AssetStudio.Material? material)
    {
        var displayMaterial = material == null ? null : ResolveMaterialForPreview(material) ?? material;
        var colors = displayMaterial?.m_SavedProperties?.m_Colors;
        if (colors == null || colors.Length == 0)
        {
            return global::OpenTK.Mathematics.Vector4.One;
        }

        string[] preferredNames = { "_BaseColor", "_Color", "_TintColor", "_MainColor", "Color" };
        foreach (var preferred in preferredNames)
        {
            var match = colors.FirstOrDefault(x => string.Equals(x.Key, preferred, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(match.Key))
            {
                return ToPreviewTint(match.Value);
            }
        }

        var fallback = colors.FirstOrDefault(x =>
            !string.IsNullOrEmpty(x.Key)
            && x.Key.Contains("color", StringComparison.OrdinalIgnoreCase)
            && !x.Key.Contains("emission", StringComparison.OrdinalIgnoreCase)
            && !x.Key.Contains("spec", StringComparison.OrdinalIgnoreCase));

        return string.IsNullOrEmpty(fallback.Key)
            ? global::OpenTK.Mathematics.Vector4.One
            : ToPreviewTint(fallback.Value);
    }

    private static global::OpenTK.Mathematics.Vector4 ToPreviewTint(AssetStudio.Color color)
    {
        return new global::OpenTK.Mathematics.Vector4(
            ClampPreviewColor(color.R),
            ClampPreviewColor(color.G),
            ClampPreviewColor(color.B),
            ClampPreviewColor(color.A));
    }

    private static float ClampPreviewColor(float value)
    {
        return float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : 1f;
    }

    private MeshMaterialPreviewSlot? SelectedMeshMaterialSlot =>
        (MeshMaterialSelector?.SelectedItem as MeshMaterialPreviewSlot) ?? MeshPreview.SelectedMaterialSlot;

    private void MeshMaterialSelector_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (updatingMeshMaterialControls)
        {
            return;
        }

        MeshPreview.SelectedMaterialSlot = MeshMaterialSelector?.SelectedItem as MeshMaterialPreviewSlot;
        UpdateMeshMaterialControlValues();
        if (SelectedMeshMaterialSlot is { } selectedSlot)
        {
            GLPreviewControl?.FocusSubMesh(selectedSlot.SlotIndex);
        }
    }

    private void MeshMaterialSlider_ValueChanged(object? sender, global::Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (updatingMeshMaterialControls)
        {
            return;
        }

        var slot = SelectedMeshMaterialSlot;
        if (slot == null)
        {
            return;
        }

        slot.CurrentColor = new global::OpenTK.Mathematics.Vector4(
            (float)((MeshMaterialRedSlider?.Value ?? 100) / 100.0),
            (float)((MeshMaterialGreenSlider?.Value ?? 100) / 100.0),
            (float)((MeshMaterialBlueSlider?.Value ?? 100) / 100.0),
            (float)((MeshMaterialAlphaSlider?.Value ?? 100) / 100.0));

        UpdateMeshMaterialLabels(slot.CurrentColor);
        ApplyMeshMaterialOverrides();
    }

    private void ExecuteResetMeshMaterialColor()
    {
        var slot = SelectedMeshMaterialSlot;
        if (slot == null)
        {
            return;
        }

        slot.CurrentColor = new global::OpenTK.Mathematics.Vector4(
            slot.BaseColor.X,
            slot.BaseColor.Y,
            slot.BaseColor.Z,
            slot.CurrentColor.W);

        UpdateMeshMaterialControlValues();
        ApplyMeshMaterialOverrides();
    }

    private void UpdateMeshMaterialControlValues()
    {
        var slot = SelectedMeshMaterialSlot;
        if (slot == null)
        {
            UpdateMeshMaterialLabels(global::OpenTK.Mathematics.Vector4.One);
            return;
        }

        updatingMeshMaterialControls = true;
        try
        {
            if (MeshMaterialAlphaSlider != null) MeshMaterialAlphaSlider.Value = slot.CurrentColor.W * 100.0;
            if (MeshMaterialRedSlider != null) MeshMaterialRedSlider.Value = slot.CurrentColor.X * 100.0;
            if (MeshMaterialGreenSlider != null) MeshMaterialGreenSlider.Value = slot.CurrentColor.Y * 100.0;
            if (MeshMaterialBlueSlider != null) MeshMaterialBlueSlider.Value = slot.CurrentColor.Z * 100.0;
        }
        finally
        {
            updatingMeshMaterialControls = false;
        }

        UpdateMeshMaterialLabels(slot.CurrentColor);
    }

    private void UpdateMeshMaterialLabels(global::OpenTK.Mathematics.Vector4 color)
    {
        if (MeshMaterialAlphaLabel != null) MeshMaterialAlphaLabel.Text = $"{color.W * 100f:0}%";
        if (MeshMaterialRedLabel != null) MeshMaterialRedLabel.Text = $"{color.X * 100f:0}%";
        if (MeshMaterialGreenLabel != null) MeshMaterialGreenLabel.Text = $"{color.Y * 100f:0}%";
        if (MeshMaterialBlueLabel != null) MeshMaterialBlueLabel.Text = $"{color.Z * 100f:0}%";
        if (MeshMaterialColorSwatch != null)
        {
            MeshMaterialColorSwatch.Background = new SolidColorBrush(global::Avalonia.Media.Color.FromArgb(
                255,
                (byte)Math.Clamp((int)Math.Round(color.X * 255), 0, 255),
                (byte)Math.Clamp((int)Math.Round(color.Y * 255), 0, 255),
                (byte)Math.Clamp((int)Math.Round(color.Z * 255), 0, 255)));
        }
    }

    private void ApplyMeshMaterialOverrides()
    {
        if (meshMaterialPreviewSlots.Count == 0)
        {
            GLPreviewControl?.SetMaterialOverrides(null);
            return;
        }

        GLPreviewControl?.SetMaterialOverrides(meshMaterialPreviewSlots
            .OrderBy(x => x.SlotIndex)
            .Select(x => x.CurrentColor)
            .ToArray());
    }
}
