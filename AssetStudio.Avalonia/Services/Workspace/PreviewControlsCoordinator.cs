#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Models;
using OpenTK.Mathematics;

namespace AssetStudio.Avalonia.Services.Workspace;

public readonly record struct NormalizedPreviewDisplaySettings(
    double BoneScale,
    double MeshDensityPercent,
    MeshPreviewViewPreset ViewPreset,
    int WireframeMode,
    bool ShowMesh,
    bool UseTextures,
    bool ShowSkeleton,
    bool SkeletonXRay);

public readonly record struct GlPreviewDisplaySnapshot(
    int WireframeMode,
    int ShadeMode,
    int NormalMode,
    bool ShowMesh,
    bool UseTextures,
    bool ShowSkeleton,
    bool SkeletonXRay);

public sealed record TabPreviewVisualizationSnapshot(
    int WireframeMode,
    int ShadeMode,
    int NormalMode,
    bool ShowMesh,
    bool UseTextures,
    bool ShowSkeleton,
    bool SkeletonXRay,
    MeshPreviewViewPreset ViewPreset,
    double BoneScale,
    double MeshDensityPercent,
    bool ShowFullModelGroup,
    bool IncludeInactiveFullObjectParts,
    IReadOnlyDictionary<int, float[]> MaterialSlotTintOverrides);

public readonly record struct MaterialColorDisplayState(
    double AlphaPercent,
    double RedPercent,
    double GreenPercent,
    double BluePercent,
    string AlphaLabel,
    string RedLabel,
    string GreenLabel,
    string BlueLabel,
    byte SwatchR,
    byte SwatchG,
    byte SwatchB);

public sealed class PreviewControlsHostContext
{
    public required Func<AppSettings> GetAppSettings { get; init; }
    public required Func<AssetsManager?> GetAssetsManager { get; init; }
    public required Func<MeshPreviewViewModel> GetMeshPreview { get; init; }
    public required Func<PreviewSessionViewModel> GetPreviewSession { get; init; }
    public required Func<bool> IsClosingOrClosed { get; init; }
    public required Func<AssetItem?> GetSelectedAsset { get; init; }
    public required Func<PreviewCandidateItem?> GetSelectedPreviewCandidate { get; init; }
    public required Func<Avatar?> GetCurrentPreviewAvatar { get; init; }
    public required Func<Mesh?> GetCurrentPreviewMesh { get; init; }
    public required Func<AnimationClip?> GetCurrentPreviewAnimationClip { get; init; }
    public required Action QueueSettingsSave { get; init; }
    public required Action<string> UpdateStatus { get; init; }
    public required Action<string> LogError { get; init; }
    public required Action<int> SetGlWireframeMode { get; init; }
    public required Action<bool> SetGlShowMesh { get; init; }
    public required Action<bool> SetGlUseTextures { get; init; }
    public required Action<bool> SetGlShowSkeleton { get; init; }
    public required Action<bool> SetGlSkeletonXRay { get; init; }
    public required Action<MeshPreviewViewPreset> SetGlViewPreset { get; init; }
    public required Action<float> SetGlBoneScale { get; init; }
    public required Action<float> SetGlMeshDensityPercent { get; init; }
    public required Action<global::OpenTK.Mathematics.Vector4[]?> SetGlMaterialOverrides { get; init; }
    public required Func<bool> IsGlScene3DMode { get; init; }
    public required Action<Scene3DAnimationFrame> SetGlScene3DAnimationFrame { get; init; }
    public required Action ClearGlScene3DAnimationFrame { get; init; }
    public required Action SyncActiveAnimationLoopAndSpeed { get; init; }
    public required Action<int> SyncRenderModeSelectorIndex { get; init; }
    public required Action<bool> SetShowFullModelGroupSilently { get; init; }
    public required Action<PreviewCandidateItem?> SyncCandidateSelectorSelectionSilently { get; init; }
    public required Func<AnimationClip, PreviewCandidateItem, bool> TryApplyCachedAnimationTargetPreview { get; init; }
    public required Func<PreviewCandidateItem, bool, PreviewCandidateItem?> ResolveAnimationClipPreviewCandidate { get; init; }
    public required Func<string, Mesh?> ResolveMeshPreviewCandidate { get; init; }
    public required Func<PreviewCandidateItem, CancellationToken, List<Mesh>> ResolveModelGroupMeshesForPreview { get; init; }
    public required Func<PreviewCandidateItem, int, IReadOnlyList<float[]?>> ResolveModelGroupTransformsForPreview { get; init; }
    public required Func<AssetStudio.Object?, string> GetPreviewObjectKey { get; init; }
    public required Func<string, string, string> GetPreviewHandleName { get; init; }
    public required Func<Material, Material?> ResolveMaterialForPreview { get; init; }
    public required Action<AnimationClip, Avatar?, Mesh?, string?, string?, bool, PreviewCandidateItem?> PreviewAnimationClip { get; init; }
    public required Action<Avatar, Mesh?, string?, PreviewCandidateItem?, IReadOnlyList<PreviewCandidateItem>?> PreviewAvatar { get; init; }
    public required Action<PreviewCandidateItem> PreviewModelGroupCandidate { get; init; }
    public required Action<AssetItem, Mesh, bool, PreviewCandidateItem?, bool?> PreviewMesh { get; init; }
    public Func<ExecutionContextToken>? CaptureExecutionContextToken { get; init; }
    public Func<GlPreviewDisplaySnapshot>? CaptureGlDisplaySnapshot { get; init; }
    public Action<int>? SetGlShadeMode { get; init; }
    public Action<int>? SetGlNormalMode { get; init; }
}

public sealed class PreviewControlsCoordinator : IDisposable
{
    public const double MinAvatarPreviewBoneScale = 0.1;
    public const double MaxAvatarPreviewBoneScale = 5.0;
    public const double MinAvatarPreviewMeshDensityPercent = 1.0;
    public const double MaxAvatarPreviewMeshDensityPercent = 100.0;
    public const int PreviewCandidateInitialBatchSize = 64;
    public const int PreviewCandidateAppendBatchSize = 128;

    public static readonly string[] PreviewRenderModeLabels =
    {
        "Solid",
        "Wireframe",
        "Solid + Wire"
    };

    private static readonly string[] PreferredMaterialColorNames =
    {
        "_BaseColor",
        "_Color",
        "_TintColor",
        "_MainColor",
        "Color"
    };

    private readonly PreviewControlsHostContext _host;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly BulkObservableCollection<MeshMaterialPreviewSlot> _materialPreviewSlots = new();
    private readonly BulkObservableCollection<PreviewCandidateItem> _candidateItems = new();
    private readonly ScopedAsyncGate _candidateSelectionGate = new();
    private readonly ScopedAsyncGate _candidateListGate = new();
    private MeshPreviewBlendShapeSession? _activeBlendShapeSession;
    private Dictionary<string, float>? _pendingTabBlendShapeWeights;
    private bool _suppressGlobalSettingsPersistence;
    private long _previewCandidateListVersion;
    private long _previewCandidateSelectionVersion;
    private CancellationTokenSource? _externalCandidateSelectionCts;
    private int _disposed;

    public PreviewControlsCoordinator(
        PreviewControlsHostContext host,
        IUiDispatcher? uiDispatcher = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _uiDispatcher = uiDispatcher ?? ImmediateUiDispatcher.Instance;
    }

    public ObservableCollection<MeshMaterialPreviewSlot> MaterialPreviewSlots => _materialPreviewSlots;

    public ObservableCollection<PreviewCandidateItem> CandidateItems => _candidateItems;

    public CancellationTokenSource? CandidateSelectionCts
    {
        get => Volatile.Read(ref _externalCandidateSelectionCts);
        set
        {
            var previous = Interlocked.Exchange(ref _externalCandidateSelectionCts, value);
            if (previous != null && !ReferenceEquals(previous, value))
            {
                try { previous.Cancel(); } catch (ObjectDisposedException) { }
                try { previous.Dispose(); } catch (ObjectDisposedException) { }
            }
        }
    }

    public void CancelCandidateSelection()
    {
        _candidateSelectionGate.CancelCurrent();
        _candidateListGate.CancelCurrent();
        CandidateSelectionCts = null;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _candidateSelectionGate.Dispose();
        _candidateListGate.Dispose();
        CandidateSelectionCts = null;
    }

    public static int NormalizeWireframeMode(int mode)
    {
        int count = PreviewRenderModeLabels.Length;
        return ((mode % count) + count) % count;
    }

    public static double ClampBoneScale(double value)
        => Math.Clamp(value, MinAvatarPreviewBoneScale, MaxAvatarPreviewBoneScale);

    public static double ClampMeshDensityPercent(double value)
        => Math.Clamp(value, MinAvatarPreviewMeshDensityPercent, MaxAvatarPreviewMeshDensityPercent);

    public static MeshPreviewViewPreset ParseViewPreset(string? presetName)
    {
        return Enum.TryParse<MeshPreviewViewPreset>(presetName, ignoreCase: true, out var parsed)
            && Enum.IsDefined(parsed)
                ? parsed
                : MeshPreviewViewPreset.Auto;
    }

    public static float ClampPreviewColor(float value)
        => float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : 1f;

    public static global::OpenTK.Mathematics.Vector4 ToPreviewTint(AssetStudio.Color color)
    {
        return new global::OpenTK.Mathematics.Vector4(
            ClampPreviewColor(color.R),
            ClampPreviewColor(color.G),
            ClampPreviewColor(color.B),
            ClampPreviewColor(color.A));
    }

    public static global::OpenTK.Mathematics.Vector4 CreateColorFromSliders(
        double redPercent,
        double greenPercent,
        double bluePercent,
        double alphaPercent)
    {
        return new global::OpenTK.Mathematics.Vector4(
            (float)(redPercent / 100.0),
            (float)(greenPercent / 100.0),
            (float)(bluePercent / 100.0),
            (float)(alphaPercent / 100.0));
    }

    public static MaterialColorDisplayState BuildMaterialColorDisplayState(global::OpenTK.Mathematics.Vector4 color)
    {
        return new MaterialColorDisplayState(
            AlphaPercent: color.W * 100.0,
            RedPercent: color.X * 100.0,
            GreenPercent: color.Y * 100.0,
            BluePercent: color.Z * 100.0,
            AlphaLabel: $"{color.W * 100f:0}%",
            RedLabel: $"{color.X * 100f:0}%",
            GreenLabel: $"{color.Y * 100f:0}%",
            BlueLabel: $"{color.Z * 100f:0}%",
            SwatchR: (byte)Math.Clamp((int)Math.Round(color.X * 255), 0, 255),
            SwatchG: (byte)Math.Clamp((int)Math.Round(color.Y * 255), 0, 255),
            SwatchB: (byte)Math.Clamp((int)Math.Round(color.Z * 255), 0, 255));
    }

    public static global::OpenTK.Mathematics.Vector4 ResetMaterialSlotRgb(MeshMaterialPreviewSlot slot)
    {
        ArgumentNullException.ThrowIfNull(slot);
        slot.CurrentColor = new global::OpenTK.Mathematics.Vector4(
            slot.BaseColor.X,
            slot.BaseColor.Y,
            slot.BaseColor.Z,
            slot.CurrentColor.W);
        return slot.CurrentColor;
    }

    public NormalizedPreviewDisplaySettings ApplyAvatarPreviewControlSettings(
        Action<NormalizedPreviewDisplaySettings> syncControlsAndViewModel)
    {
        ArgumentNullException.ThrowIfNull(syncControlsAndViewModel);

        var normalized = NormalizeAndPersistDisplaySettings();
        syncControlsAndViewModel(normalized);

        _host.GetMeshPreview().ViewPreset = normalized.ViewPreset;

        ApplyBoneScale(normalized.BoneScale, persistSetting: false);
        ApplyMeshDensity(normalized.MeshDensityPercent, persistSetting: false);

        _host.SetGlViewPreset(normalized.ViewPreset);
        _host.SetGlWireframeMode(normalized.WireframeMode);
        _host.SetGlShowMesh(normalized.ShowMesh);
        _host.SetGlUseTextures(normalized.UseTextures);
        _host.SetGlShowSkeleton(normalized.ShowSkeleton);
        _host.SetGlSkeletonXRay(normalized.SkeletonXRay);

        return normalized;
    }

    public NormalizedPreviewDisplaySettings NormalizeAndPersistDisplaySettings()
    {
        var settings = _host.GetAppSettings();
        var boneScale = ClampBoneScale(settings.AvatarPreviewBoneScale);
        var densityPercent = ClampMeshDensityPercent(settings.AvatarPreviewMeshDensityPercent);
        var viewPreset = ParseViewPreset(settings.ModelPreviewViewPreset);
        var wireframeMode = NormalizeWireframeMode(settings.ModelPreviewWireframeMode);

        settings.AvatarPreviewBoneScale = boneScale;
        settings.AvatarPreviewMeshDensityPercent = densityPercent;
        settings.ModelPreviewViewPreset = viewPreset.ToString();
        settings.ModelPreviewWireframeMode = wireframeMode;

        return new NormalizedPreviewDisplaySettings(
            BoneScale: boneScale,
            MeshDensityPercent: densityPercent,
            ViewPreset: viewPreset,
            WireframeMode: wireframeMode,
            ShowMesh: settings.ModelPreviewShowMesh,
            UseTextures: settings.ModelPreviewUseTextures,
            ShowSkeleton: settings.ModelPreviewShowSkeleton,
            SkeletonXRay: settings.ModelPreviewSkeletonXRay);
    }

    public int ApplyUnifiedDisplayWireframeMode(int mode, bool saveSettings, Action<int> syncViewAndControl)
    {
        ArgumentNullException.ThrowIfNull(syncViewAndControl);

        var normalized = NormalizeWireframeMode(mode);
        syncViewAndControl(normalized);
        _host.SetGlWireframeMode(normalized);
        _host.GetAppSettings().ModelPreviewWireframeMode = normalized;
        if (saveSettings)
        {
            _host.QueueSettingsSave();
        }

        return normalized;
    }

    public void HandleMeshPreviewPropertyChanged(string? propertyName)
    {
        if (_host.IsClosingOrClosed())
        {
            return;
        }

        var meshPreview = _host.GetMeshPreview();
        var settings = _host.GetAppSettings();

        switch (propertyName)
        {
            case nameof(MeshPreviewViewModel.ShowMesh):
                _host.SetGlShowMesh(meshPreview.ShowMesh);
                if (!_suppressGlobalSettingsPersistence)
                {
                    settings.ModelPreviewShowMesh = meshPreview.ShowMesh;
                    _host.QueueSettingsSave();
                }
                break;

            case nameof(MeshPreviewViewModel.UseTextures):
                _host.SetGlUseTextures(meshPreview.UseTextures);
                if (!_suppressGlobalSettingsPersistence)
                {
                    settings.ModelPreviewUseTextures = meshPreview.UseTextures;
                    _host.QueueSettingsSave();
                }
                break;

            case nameof(MeshPreviewViewModel.ShowSkeleton):
                _host.SetGlShowSkeleton(meshPreview.ShowSkeleton);
                if (!_suppressGlobalSettingsPersistence)
                {
                    settings.ModelPreviewShowSkeleton = meshPreview.ShowSkeleton;
                    _host.QueueSettingsSave();
                }
                break;

            case nameof(MeshPreviewViewModel.SkeletonXRay):
                _host.SetGlSkeletonXRay(meshPreview.SkeletonXRay);
                if (!_suppressGlobalSettingsPersistence)
                {
                    settings.ModelPreviewSkeletonXRay = meshPreview.SkeletonXRay;
                    _host.QueueSettingsSave();
                }
                break;

            case nameof(MeshPreviewViewModel.ShowFullModelGroup):
                if (!_suppressGlobalSettingsPersistence)
                {
                    HandleShowFullModelGroupChanged();
                }
                break;

            case nameof(MeshPreviewViewModel.IncludeInactiveFullObjectParts):
                if (!_suppressGlobalSettingsPersistence)
                {
                    HandleIncludeInactiveFullObjectPartsChanged();
                }
                break;

            case nameof(MeshPreviewViewModel.IsLooping):
            case nameof(MeshPreviewViewModel.PlaybackSpeed):
                _host.SyncActiveAnimationLoopAndSpeed();
                break;
        }
    }

    public TabPreviewVisualizationSnapshot CaptureTabVisualizationState()
    {
        var meshPreview = _host.GetMeshPreview();
        var glSnapshot = _host.CaptureGlDisplaySnapshot?.Invoke();

        var tintOverrides = new Dictionary<int, float[]>(MaterialPreviewSlots.Count);
        for (var i = 0; i < MaterialPreviewSlots.Count; i++)
        {
            var slot = MaterialPreviewSlots[i];
            tintOverrides[slot.SlotIndex] = new[]
            {
                slot.CurrentColor.X,
                slot.CurrentColor.Y,
                slot.CurrentColor.Z,
                slot.CurrentColor.W
            };
        }

        return new TabPreviewVisualizationSnapshot(
            WireframeMode: NormalizeWireframeMode(glSnapshot?.WireframeMode ?? meshPreview.WireframeMode),
            ShadeMode: glSnapshot?.ShadeMode ?? meshPreview.ShadeMode,
            NormalMode: glSnapshot?.NormalMode ?? meshPreview.NormalMode,
            ShowMesh: glSnapshot?.ShowMesh ?? meshPreview.ShowMesh,
            UseTextures: glSnapshot?.UseTextures ?? meshPreview.UseTextures,
            ShowSkeleton: glSnapshot?.ShowSkeleton ?? meshPreview.ShowSkeleton,
            SkeletonXRay: glSnapshot?.SkeletonXRay ?? meshPreview.SkeletonXRay,
            ViewPreset: meshPreview.ViewPreset,
            BoneScale: ClampBoneScale(meshPreview.BoneScale),
            MeshDensityPercent: ClampMeshDensityPercent(meshPreview.MeshDensityPercent),
            ShowFullModelGroup: meshPreview.ShowFullModelGroup,
            IncludeInactiveFullObjectParts: meshPreview.IncludeInactiveFullObjectParts,
            MaterialSlotTintOverrides: tintOverrides);
    }

    public void RestoreTabVisualizationState(TabPreviewVisualizationSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var meshPreview = _host.GetMeshPreview();
        var wf = NormalizeWireframeMode(snapshot.WireframeMode);
        var boneScale = ClampBoneScale(snapshot.BoneScale);
        var meshDensity = ClampMeshDensityPercent(snapshot.MeshDensityPercent);
        var viewPreset = Enum.IsDefined(snapshot.ViewPreset) ? snapshot.ViewPreset : MeshPreviewViewPreset.Auto;

        var previousSuppress = _suppressGlobalSettingsPersistence;
        _suppressGlobalSettingsPersistence = true;
        try
        {
            meshPreview.WireframeMode = wf;
            meshPreview.ShadeMode = snapshot.ShadeMode;
            meshPreview.NormalMode = snapshot.NormalMode;
            meshPreview.ShowMesh = snapshot.ShowMesh;
            meshPreview.UseTextures = snapshot.UseTextures;
            meshPreview.ShowSkeleton = snapshot.ShowSkeleton;
            meshPreview.SkeletonXRay = snapshot.SkeletonXRay;
            meshPreview.ViewPreset = viewPreset;
            meshPreview.BoneScale = boneScale;
            meshPreview.MeshDensityPercent = meshDensity;
            meshPreview.IncludeInactiveFullObjectParts = snapshot.IncludeInactiveFullObjectParts;

            _host.SetShowFullModelGroupSilently(snapshot.ShowFullModelGroup);
            _host.SyncRenderModeSelectorIndex(wf);
            _host.SetGlWireframeMode(wf);
            _host.SetGlShadeMode?.Invoke(snapshot.ShadeMode);
            _host.SetGlNormalMode?.Invoke(snapshot.NormalMode);
            _host.SetGlShowMesh(snapshot.ShowMesh);
            _host.SetGlUseTextures(snapshot.UseTextures);
            _host.SetGlShowSkeleton(snapshot.ShowSkeleton);
            _host.SetGlSkeletonXRay(snapshot.SkeletonXRay);
            _host.SetGlViewPreset(viewPreset);
            _host.SetGlBoneScale((float)boneScale);
            _host.SetGlMeshDensityPercent((float)meshDensity);

            if (snapshot.MaterialSlotTintOverrides != null && snapshot.MaterialSlotTintOverrides.Count > 0 && MaterialPreviewSlots.Count > 0)
            {
                var updatedAny = false;
                for (var i = 0; i < MaterialPreviewSlots.Count; i++)
                {
                    var slot = MaterialPreviewSlots[i];
                    if (snapshot.MaterialSlotTintOverrides.TryGetValue(slot.SlotIndex, out var rgba) && rgba is { Length: >= 4 })
                    {
                        slot.CurrentColor = new global::OpenTK.Mathematics.Vector4(
                            ClampPreviewColor(rgba[0]),
                            ClampPreviewColor(rgba[1]),
                            ClampPreviewColor(rgba[2]),
                            ClampPreviewColor(rgba[3]));
                        updatedAny = true;
                    }
                }

                if (updatedAny)
                {
                    ApplyMaterialOverrides();
                }
            }
        }
        finally
        {
            _suppressGlobalSettingsPersistence = previousSuppress;
        }
    }

    public Dictionary<string, float> CaptureBlendShapeWeights()
    {
        var weights = new Dictionary<string, float>(StringComparer.Ordinal);
        var session = _activeBlendShapeSession;
        if (session != null && session.HasBlendShapes)
        {
            for (var i = 0; i < session.Channels.Count; i++)
            {
                var ch = session.Channels[i];
                var weight = session.GetWeight(ch.GlobalIndex);
                if (!string.IsNullOrEmpty(ch.ChannelName) && Math.Abs(weight - ch.DefaultWeight) > 1e-4f)
                {
                    weights[ch.ChannelName] = weight;
                }
            }

            return weights;
        }

        var vmChannels = _host.GetMeshPreview().BlendShapes;
        for (var i = 0; i < vmChannels.Count; i++)
        {
            var ch = vmChannels[i];
            if (!string.IsNullOrEmpty(ch.ChannelName) && Math.Abs(ch.Weight - ch.DefaultWeight) > 1e-4)
            {
                weights[ch.ChannelName] = (float)ch.Weight;
            }
        }

        return weights;
    }

    public void SetPendingTabBlendShapeWeights(IReadOnlyDictionary<string, float>? weights)
    {
        if (weights == null || weights.Count == 0)
        {
            _pendingTabBlendShapeWeights = null;
            return;
        }

        var copy = new Dictionary<string, float>(weights.Count, StringComparer.Ordinal);
        foreach (var kv in weights)
        {
            if (!string.IsNullOrEmpty(kv.Key) && float.IsFinite(kv.Value))
            {
                copy[kv.Key] = kv.Value;
            }
        }

        _pendingTabBlendShapeWeights = copy.Count > 0 ? copy : null;
    }

    public void ClearPendingTabBlendShapeWeights()
    {
        _pendingTabBlendShapeWeights = null;
    }

    public bool RestoreBlendShapeWeights(IReadOnlyDictionary<string, float>? weights)
    {
        if (weights == null || weights.Count == 0)
        {
            return false;
        }

        var session = _activeBlendShapeSession;
        var vmChannels = _host.GetMeshPreview().BlendShapes;
        var appliedAny = false;

        if (session != null && session.HasBlendShapes)
        {
            for (var i = 0; i < session.Channels.Count; i++)
            {
                var ch = session.Channels[i];
                if (!string.IsNullOrEmpty(ch.ChannelName) && weights.TryGetValue(ch.ChannelName, out var weight) && float.IsFinite(weight))
                {
                    session.SetWeight(ch.GlobalIndex, weight);
                    appliedAny = true;
                }
            }
        }

        for (var i = 0; i < vmChannels.Count; i++)
        {
            var ch = vmChannels[i];
            if (!string.IsNullOrEmpty(ch.ChannelName) && weights.TryGetValue(ch.ChannelName, out var weight) && float.IsFinite(weight))
            {
                ch.SetWeightSilently(weight);
                appliedAny = true;
            }
        }

        if (appliedAny && session != null && _host.IsGlScene3DMode())
        {
            if (session.HasAnyNonZeroWeight)
            {
                _host.SetGlScene3DAnimationFrame(session.EvaluateFrame());
            }
            else
            {
                _host.ClearGlScene3DAnimationFrame();
            }
        }

        return appliedAny;
    }

    public void HandleShowFullModelGroupChanged()
    {
        if (_host.IsClosingOrClosed())
        {
            return;
        }

        var showFull = _host.GetMeshPreview().ShowFullModelGroup;
        var selectedCandidate = _host.GetSelectedPreviewCandidate();
        var selectedAsset = _host.GetSelectedAsset();

        if (selectedCandidate?.AnimationClip != null)
        {
            _host.PreviewAnimationClip(
                selectedCandidate.AnimationClip,
                selectedCandidate.Avatar,
                selectedCandidate.Mesh,
                selectedCandidate.AvatarId,
                selectedCandidate.MeshId,
                false,
                selectedCandidate);
            return;
        }

        var currentAvatar = _host.GetCurrentPreviewAvatar();
        if (currentAvatar != null)
        {
            var targetCandidate = showFull
                ? (selectedCandidate?.IsModelGroup == true
                    ? selectedCandidate
                    : CandidateItems.FirstOrDefault(c => c.IsModelGroup) ?? selectedCandidate)
                : selectedCandidate;
            if (targetCandidate != null)
            {
                _host.SyncCandidateSelectorSelectionSilently(targetCandidate);
            }

            _host.PreviewAvatar(
                currentAvatar,
                targetCandidate?.Mesh,
                targetCandidate?.MeshId,
                targetCandidate,
                CandidateItems.ToArray());
            return;
        }

        if (selectedAsset != null && CandidateItems.Count > 0)
        {
            var target = showFull
                ? CandidateItems.FirstOrDefault(c => c.IsModelGroup)
                : CandidateItems.FirstOrDefault(c => !c.IsModelGroup);
            if (target == null)
            {
                return;
            }

            _host.SyncCandidateSelectorSelectionSilently(target);
            if (target.IsModelGroup)
            {
                QueuePreviewCandidateSelection(target);
            }
            else if (target.Mesh != null)
            {
                _host.PreviewMesh(selectedAsset, target.Mesh, false, target, false);
            }
            else
            {
                QueuePreviewCandidateSelection(target);
            }
        }
    }

    public void HandleIncludeInactiveFullObjectPartsChanged()
    {
        if (_host.IsClosingOrClosed())
        {
            return;
        }

        var selectedCandidate = _host.GetSelectedPreviewCandidate();
        if (selectedCandidate?.AnimationClip != null)
        {
            _host.PreviewAnimationClip(
                selectedCandidate.AnimationClip,
                selectedCandidate.Avatar,
                selectedCandidate.Mesh,
                selectedCandidate.AvatarId,
                selectedCandidate.MeshId,
                false,
                selectedCandidate);
            return;
        }

        var currentClip = _host.GetCurrentPreviewAnimationClip();
        if (currentClip != null)
        {
            _host.PreviewAnimationClip(
                currentClip,
                _host.GetCurrentPreviewAvatar(),
                _host.GetCurrentPreviewMesh(),
                null,
                null,
                false,
                selectedCandidate);
            return;
        }

        var currentAvatar = _host.GetCurrentPreviewAvatar();
        if (currentAvatar != null)
        {
            _host.PreviewAvatar(
                currentAvatar,
                selectedCandidate?.Mesh,
                selectedCandidate?.MeshId,
                selectedCandidate,
                CandidateItems.ToArray());
        }
    }

    public void ApplyGlPreviewDisplayOptions(GlPreviewDisplaySnapshot snapshot)
    {
        var meshPreview = _host.GetMeshPreview();
        var wf = NormalizeWireframeMode(snapshot.WireframeMode);

        meshPreview.WireframeMode = wf;
        meshPreview.ShadeMode = snapshot.ShadeMode;
        meshPreview.NormalMode = snapshot.NormalMode;
        meshPreview.ShowMesh = snapshot.ShowMesh;
        meshPreview.UseTextures = snapshot.UseTextures;
        meshPreview.ShowSkeleton = snapshot.ShowSkeleton;
        meshPreview.SkeletonXRay = snapshot.SkeletonXRay;
        _host.SyncRenderModeSelectorIndex(wf);

        var settings = _host.GetAppSettings();
        settings.ModelPreviewWireframeMode = wf;
        settings.ModelPreviewShowMesh = snapshot.ShowMesh;
        settings.ModelPreviewUseTextures = snapshot.UseTextures;
        settings.ModelPreviewShowSkeleton = snapshot.ShowSkeleton;
        settings.ModelPreviewSkeletonXRay = snapshot.SkeletonXRay;
        _host.QueueSettingsSave();
    }

    public void ApplyViewPreset(MeshPreviewViewPreset preset)
    {
        _host.GetAppSettings().ModelPreviewViewPreset = preset.ToString();
        _host.GetMeshPreview().ViewPreset = preset;
        _host.SetGlViewPreset(preset);
        _host.QueueSettingsSave();
    }

    public void ApplyBoneScale(double rawBoneScale, bool persistSetting)
    {
        var boneScale = ClampBoneScale(rawBoneScale);
        if (persistSetting)
        {
            _host.GetAppSettings().AvatarPreviewBoneScale = boneScale;
        }

        _host.GetMeshPreview().BoneScale = boneScale;
        _host.SetGlBoneScale((float)boneScale);
        if (persistSetting)
        {
            _host.QueueSettingsSave();
        }
    }

    public void ApplyMeshDensity(double rawDensityPercent, bool persistSetting)
    {
        var densityPercent = ClampMeshDensityPercent(rawDensityPercent);
        if (persistSetting)
        {
            _host.GetAppSettings().AvatarPreviewMeshDensityPercent = densityPercent;
        }

        _host.GetMeshPreview().MeshDensityPercent = densityPercent;
        _host.SetGlMeshDensityPercent((float)densityPercent);
        if (persistSetting)
        {
            _host.QueueSettingsSave();
        }
    }

    public void ShowGeometryControls(bool showBoneControls)
    {
        var meshPreview = _host.GetMeshPreview();
        meshPreview.IsGeometryControlsVisible = true;
        meshPreview.IsBoneControlsVisible = showBoneControls;
    }

    public void HideGeometryControls()
    {
        ClearInteractiveBlendShapes();
        var meshPreview = _host.GetMeshPreview();
        meshPreview.IsGeometryControlsVisible = false;
        meshPreview.IsBoneControlsVisible = false;
    }

    public void AttachInteractiveBlendShapes(
        Scene3DPreviewSnapshot snapshot,
        IReadOnlyList<UnifiedMeshPartInput> parts,
        bool preserveMatchingWeights = false)
    {
        var previousSession = _activeBlendShapeSession;
        var session = MeshPreviewBlendShapeSession.TryCreate(snapshot, parts);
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
        var pendingWeights = _pendingTabBlendShapeWeights;
        _pendingTabBlendShapeWeights = null;
        if (pendingWeights != null)
        {
            for (int i = 0; i < session.Channels.Count; i++)
            {
                var ch = session.Channels[i];
                if (!string.IsNullOrEmpty(ch.ChannelName)
                    && pendingWeights.TryGetValue(ch.ChannelName, out var pendingWeight)
                    && float.IsFinite(pendingWeight))
                {
                    session.SetWeight(ch.GlobalIndex, pendingWeight);
                }
            }
        }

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

        _host.GetMeshPreview().SetBlendShapes(channelVms);
        if (session.HasAnyNonZeroWeight && _host.IsGlScene3DMode())
        {
            _host.SetGlScene3DAnimationFrame(session.EvaluateFrame());
        }
    }

    public void ClearInteractiveBlendShapes()
    {
        var hadSession = _activeBlendShapeSession != null;
        _activeBlendShapeSession = null;
        _host.GetMeshPreview().ClearBlendShapes();
        if (hadSession && _host.IsGlScene3DMode())
        {
            _host.ClearGlScene3DAnimationFrame();
        }
    }

    public void ResetBlendShapes()
    {
        var session = _activeBlendShapeSession;
        _host.GetMeshPreview().ResetAllBlendShapeValuesSilently(toDefaultWeights: false);
        if (session == null)
        {
            return;
        }

        session.ResetAll(toDefaultWeights: false);
        if (_host.IsGlScene3DMode())
        {
            _host.ClearGlScene3DAnimationFrame();
        }
    }

    public static float[]? TryFindInMemoryBlendShapeWeights(AssetsManager? assetsManager, Mesh? mesh)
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
            var objs = loadedFiles[f]?.SnapshotObjects();
            if (objs == null)
            {
                continue;
            }

            for (int i = 0; i < objs.Length; i++)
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

    public void ClearPreviewCandidates(Action<Action> runGuardedControlUpdate)
    {
        ArgumentNullException.ThrowIfNull(runGuardedControlUpdate);

        Interlocked.Increment(ref _previewCandidateListVersion);
        Interlocked.Increment(ref _previewCandidateSelectionVersion);
        _candidateSelectionGate.CancelCurrent();
        _candidateListGate.CancelCurrent();
        CandidateSelectionCts = null;
        _host.GetPreviewSession().ClearCandidates();
        var meshPreview = _host.GetMeshPreview();
        meshPreview.SetAvailableAnimations(null, null);
        meshPreview.ClearModelGroupContext();
        runGuardedControlUpdate(() => _candidateItems.ReplaceAll(Array.Empty<PreviewCandidateItem>()));
    }

    public void BuildPreviewCandidates(
        IReadOnlyList<PreviewCandidateItem> candidates,
        PreviewCandidateItem? selectedCandidate,
        string label,
        Action<Func<int>> runGuardedControlPopulate,
        Func<PreviewCandidateItem?> readEffectiveSelected)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(runGuardedControlPopulate);
        ArgumentNullException.ThrowIfNull(readEffectiveSelected);

        var version = Interlocked.Increment(ref _previewCandidateListVersion);
        var initialCount = Math.Min(candidates.Count, PreviewCandidateInitialBatchSize);

        runGuardedControlPopulate(() =>
        {
            var initialItems = new PreviewCandidateItem[initialCount];
            for (var i = 0; i < initialCount; i++)
            {
                initialItems[i] = candidates[i];
            }

            _candidateItems.ReplaceAll(initialItems);
            return ResolveAndAlignSelectedCandidateIndex(_candidateItems, selectedCandidate);
        });

        var initialSlice = CandidateItems.ToArray();
        var effectiveSelected = readEffectiveSelected() ?? selectedCandidate;
        _host.GetPreviewSession().SetCandidates(initialSlice, effectiveSelected, label);
        if (candidates.Any(c => c.AnimationClip != null))
        {
            _host.GetMeshPreview().SetAvailableAnimations(initialSlice, effectiveSelected);
        }

        if (initialCount < candidates.Count)
        {
            var capturedToken = _host.CaptureExecutionContextToken?.Invoke() ?? ExecutionContextToken.Empty;
            var (_, listCt) = _candidateListGate.BeginNext(
                sessionId: capturedToken.SessionId,
                sessionGeneration: capturedToken.SessionGeneration,
                tabId: capturedToken.TabId,
                tabGeneration: capturedToken.TabGeneration);
            AsyncTaskObserver.Observe(
                AppendPreviewCandidatesAsync(candidates.Skip(initialCount).ToList(), version, capturedToken, listCt),
                "preview-candidates-append");
        }
        else
        {
            _candidateListGate.CancelCurrent();
        }
    }

    public static int ResolveAndAlignSelectedCandidateIndex(
        ObservableCollection<PreviewCandidateItem> items,
        PreviewCandidateItem? selectedCandidate)
    {
        ArgumentNullException.ThrowIfNull(items);

        if (items.Count == 0)
        {
            return -1;
        }

        var selectedIndex = -1;
        if (selectedCandidate != null)
        {
            selectedIndex = items.IndexOf(selectedCandidate);
            if (selectedIndex < 0)
            {
                for (var i = 0; i < items.Count; i++)
                {
                    var item = items[i];
                    bool groupMatch = !string.IsNullOrWhiteSpace(selectedCandidate.ModelGroupId)
                        && string.Equals(item.ModelGroupId, selectedCandidate.ModelGroupId, StringComparison.Ordinal);
                    bool pairMatch = string.Equals(item.AvatarId, selectedCandidate.AvatarId, StringComparison.Ordinal)
                        && string.Equals(item.MeshId, selectedCandidate.MeshId, StringComparison.Ordinal)
                        && (!string.IsNullOrWhiteSpace(selectedCandidate.AvatarId) || !string.IsNullOrWhiteSpace(selectedCandidate.MeshId));
                    bool labelMatch = !string.IsNullOrWhiteSpace(selectedCandidate.Label)
                        && string.Equals(item.Label, selectedCandidate.Label, StringComparison.Ordinal);
                    if (groupMatch || pairMatch || labelMatch)
                    {
                        items[i] = selectedCandidate;
                        selectedIndex = i;
                        break;
                    }
                }
            }
        }

        return selectedIndex >= 0 ? selectedIndex : 0;
    }

    public void HandlePreviewCandidateSelectionChanged(PreviewCandidateItem? candidate)
    {
        _host.GetPreviewSession().SelectedPreviewCandidate = candidate;
        var meshPreview = _host.GetMeshPreview();
        if (candidate?.AnimationClip != null)
        {
            meshPreview.SelectedAnimation = candidate;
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
            if (candidate.AnimationClip == null && meshPreview.HasMultiPartModelGroup)
            {
                _host.SetShowFullModelGroupSilently(candidate.IsModelGroup);
            }

            QueuePreviewCandidateSelection(candidate);
        }
    }

    private bool IsCandidateExecutionCurrent(ExecutionContextToken capturedToken, CancellationToken ct)
    {
        if (_host.IsClosingOrClosed() || ct.IsCancellationRequested)
        {
            return false;
        }

        if (!capturedToken.IsEmpty && _host.CaptureExecutionContextToken != null)
        {
            var current = _host.CaptureExecutionContextToken();
            return capturedToken.HasTab
                ? ExecutionContextValidator.IsTabCurrent(capturedToken, current, ct)
                : ExecutionContextValidator.IsSessionCurrent(capturedToken, current, ct);
        }

        return true;
    }

    public void QueuePreviewCandidateSelection(PreviewCandidateItem candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        var capturedToken = _host.CaptureExecutionContextToken?.Invoke() ?? ExecutionContextToken.Empty;
        var (_, token) = _candidateSelectionGate.BeginNext(
            sessionId: capturedToken.SessionId,
            sessionGeneration: capturedToken.SessionGeneration,
            tabId: capturedToken.TabId,
            tabGeneration: capturedToken.TabGeneration);
        var version = Interlocked.Increment(ref _previewCandidateSelectionVersion);

        if (candidate.AnimationClip != null
            && _host.TryApplyCachedAnimationTargetPreview(candidate.AnimationClip, candidate))
        {
            return;
        }

        _host.UpdateStatus(GetCandidatePreparationStatusMessage(candidate));

        var selectTask = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(10, token).ConfigureAwait(false);
                var preparedCandidate = PreparePreviewCandidateSelection(candidate, token);
                token.ThrowIfCancellationRequested();

                await _uiDispatcher.InvokeAsync(() =>
                {
                    if (version != Volatile.Read(ref _previewCandidateSelectionVersion)
                        || !IsCandidateExecutionCurrent(capturedToken, token))
                    {
                        return;
                    }

                    ApplyPreparedPreviewCandidateSelection(preparedCandidate);
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _host.LogError($"Preview candidate selection failed: {ex}");
                _uiDispatcher.Post(() =>
                {
                    if (version == Volatile.Read(ref _previewCandidateSelectionVersion)
                        && IsCandidateExecutionCurrent(capturedToken, token))
                    {
                        _host.UpdateStatus($"Preview target error: {ex.Message}");
                    }
                });
            }
        }, token);
        AsyncTaskObserver.Observe(selectTask, "preview-candidate-selection");
    }

    public static string GetCandidatePreparationStatusMessage(PreviewCandidateItem candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        return candidate.AnimationClip != null
            ? "Preparing animation target..."
            : candidate.Avatar != null
                ? "Preparing avatar target..."
                : candidate.IsModelGroup
                    ? "Preparing model group target..."
                    : "Preparing mesh target...";
    }

    public PreviewCandidateItem PreparePreviewCandidateSelection(PreviewCandidateItem candidate, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        token.ThrowIfCancellationRequested();

        if (candidate.AnimationClip != null)
        {
            var resolvedCandidate = _host.ResolveAnimationClipPreviewCandidate(candidate, false) ?? candidate;
            token.ThrowIfCancellationRequested();
            var groupMeshes = _host.ResolveModelGroupMeshesForPreview(resolvedCandidate, token);
            var mesh = resolvedCandidate.Mesh ?? groupMeshes.FirstOrDefault();

            return new PreviewCandidateItem
            {
                AnimationClip = resolvedCandidate.AnimationClip,
                Avatar = resolvedCandidate.Avatar,
                Mesh = mesh,
                AvatarId = resolvedCandidate.AvatarId,
                MeshId = !string.IsNullOrWhiteSpace(resolvedCandidate.MeshId) ? resolvedCandidate.MeshId : _host.GetPreviewObjectKey(mesh),
                ModelGroupId = resolvedCandidate.ModelGroupId,
                ModelGroupName = resolvedCandidate.ModelGroupName,
                ModelGroupKind = resolvedCandidate.ModelGroupKind,
                ModelGroupMeshIds = resolvedCandidate.ModelGroupMeshIds,
                ModelGroupMeshInfos = resolvedCandidate.ModelGroupMeshInfos,
                ModelGroupMeshes = groupMeshes,
                ModelGroupTransforms = _host.ResolveModelGroupTransformsForPreview(resolvedCandidate, groupMeshes.Count),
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
                mesh = _host.ResolveMeshPreviewCandidate(candidate.MeshId);
            }

            token.ThrowIfCancellationRequested();
            var groupMeshes = _host.ResolveModelGroupMeshesForPreview(candidate, token);
            mesh ??= groupMeshes.FirstOrDefault();

            return new PreviewCandidateItem
            {
                Avatar = candidate.Avatar,
                Mesh = mesh,
                AvatarId = candidate.AvatarId,
                MeshId = !string.IsNullOrWhiteSpace(candidate.MeshId) ? candidate.MeshId : _host.GetPreviewObjectKey(mesh),
                ModelGroupId = candidate.ModelGroupId,
                ModelGroupName = candidate.ModelGroupName,
                ModelGroupKind = candidate.ModelGroupKind,
                ModelGroupMeshIds = candidate.ModelGroupMeshIds,
                ModelGroupMeshInfos = candidate.ModelGroupMeshInfos,
                ModelGroupMeshes = groupMeshes,
                ModelGroupTransforms = _host.ResolveModelGroupTransformsForPreview(candidate, groupMeshes.Count),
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
                mesh = _host.ResolveMeshPreviewCandidate(candidate.MeshId);
            }

            token.ThrowIfCancellationRequested();
            var groupMeshes = _host.ResolveModelGroupMeshesForPreview(candidate, token);
            mesh ??= groupMeshes.FirstOrDefault();

            return new PreviewCandidateItem
            {
                AnimationClip = candidate.AnimationClip,
                Avatar = candidate.Avatar,
                Mesh = mesh,
                AvatarId = candidate.AvatarId,
                MeshId = !string.IsNullOrWhiteSpace(candidate.MeshId) ? candidate.MeshId : _host.GetPreviewObjectKey(mesh),
                ModelGroupId = candidate.ModelGroupId,
                ModelGroupName = candidate.ModelGroupName,
                ModelGroupKind = candidate.ModelGroupKind,
                ModelGroupMeshIds = candidate.ModelGroupMeshIds,
                ModelGroupMeshInfos = candidate.ModelGroupMeshInfos,
                ModelGroupMeshes = groupMeshes,
                ModelGroupTransforms = _host.ResolveModelGroupTransformsForPreview(candidate, groupMeshes.Count),
                ModelGroupMeshCount = candidate.ModelGroupMeshCount,
                ModelGroupConfidence = candidate.ModelGroupConfidence,
                IsCurrentPreviewFallback = candidate.IsCurrentPreviewFallback,
                Label = candidate.Label
            };
        }

        return candidate;
    }

    public void ApplyPreparedPreviewCandidateSelection(PreviewCandidateItem candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        if (candidate.AnimationClip != null)
        {
            _host.PreviewAnimationClip(
                candidate.AnimationClip,
                candidate.Avatar,
                candidate.Mesh,
                candidate.AvatarId,
                candidate.MeshId,
                false,
                candidate);
        }
        else if (candidate.Avatar != null)
        {
            _host.PreviewAvatar(
                candidate.Avatar,
                candidate.Mesh,
                candidate.MeshId,
                candidate,
                CandidateItems.ToArray());
        }
        else if (candidate.IsModelGroup)
        {
            _host.PreviewModelGroupCandidate(candidate);
        }
        else if (candidate.Mesh != null && _host.GetSelectedAsset() is { } selectedAsset)
        {
            _host.PreviewMesh(selectedAsset, candidate.Mesh, false, candidate, false);
        }
    }

    public void ClearMaterialControls(Action<Action> runGuardedControlUpdate)
    {
        ArgumentNullException.ThrowIfNull(runGuardedControlUpdate);

        ClearInteractiveBlendShapes();
        _host.GetMeshPreview().ClearMaterialSlots();
        runGuardedControlUpdate(() => _materialPreviewSlots.ReplaceAll(Array.Empty<MeshMaterialPreviewSlot>()));
        _host.SetGlMaterialOverrides(null);
    }

    public List<MeshMaterialPreviewSlot> CreateMaterialSlots(Mesh mesh, IReadOnlyList<Material?> materials)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        ArgumentNullException.ThrowIfNull(materials);

        int slotCount = Math.Max(mesh.m_SubMeshes?.Length ?? 0, materials.Count);
        var result = new List<MeshMaterialPreviewSlot>(slotCount);
        for (int i = 0; i < slotCount; i++)
        {
            var material = i < materials.Count ? materials[i] : null;
            var baseColor = GetMeshMaterialBaseColor(material);
            result.Add(new MeshMaterialPreviewSlot
            {
                SlotIndex = i,
                MaterialName = string.IsNullOrEmpty(material?.m_Name) ? "No Material" : material!.m_Name,
                BaseColor = baseColor,
                CurrentColor = baseColor
            });
        }

        return result;
    }

    internal List<MeshMaterialPreviewSlot> CreateMaterialSlotsFromResolved(
        Mesh mesh,
        IReadOnlyList<ResolvedMeshSubMeshMaterial> resolvedSlots)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        ArgumentNullException.ThrowIfNull(resolvedSlots);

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
                        ? _host.GetPreviewHandleName(resolved.MaterialAssetId, "Material")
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

        return CreateMaterialSlotsFromSpecs(specs);
    }

    public static List<MeshMaterialPreviewSlot> CreateMaterialSlotsFromSpecs(
        IReadOnlyList<(string MaterialName, global::OpenTK.Mathematics.Vector4 BaseColor)> slots)
    {
        ArgumentNullException.ThrowIfNull(slots);

        var result = new List<MeshMaterialPreviewSlot>(slots.Count);
        for (int i = 0; i < slots.Count; i++)
        {
            var slot = slots[i];
            result.Add(new MeshMaterialPreviewSlot
            {
                SlotIndex = i,
                MaterialName = string.IsNullOrEmpty(slot.MaterialName) ? "No Material" : slot.MaterialName,
                BaseColor = slot.BaseColor,
                CurrentColor = slot.BaseColor
            });
        }

        return result;
    }

    public static List<MeshMaterialPreviewSlot> CreateMaterialSlotsFromUnifiedSurfaces(
        IReadOnlyList<Scene3DResolvedSurface> surfaces)
    {
        ArgumentNullException.ThrowIfNull(surfaces);

        var result = new List<MeshMaterialPreviewSlot>(surfaces.Count);
        for (int i = 0; i < surfaces.Count; i++)
        {
            var surface = surfaces[i];
            var baseColor = new global::OpenTK.Mathematics.Vector4(
                ClampPreviewColor(surface.BaseColor.X),
                ClampPreviewColor(surface.BaseColor.Y),
                ClampPreviewColor(surface.BaseColor.Z),
                ClampPreviewColor(surface.BaseColor.W));
            result.Add(new MeshMaterialPreviewSlot
            {
                SlotIndex = i,
                MaterialName = string.IsNullOrWhiteSpace(surface.MaterialName) ? "No Material" : surface.MaterialName,
                MaterialSourceFileName = surface.MaterialSourceFileName ?? string.Empty,
                MaterialPathId = surface.MaterialPathId,
                BaseColor = baseColor,
                CurrentColor = baseColor
            });
        }

        return result;
    }

    public List<MeshMaterialPreviewSlot> CreateMaterialSlotsForMaterials(IReadOnlyList<Material?> materials)
    {
        ArgumentNullException.ThrowIfNull(materials);

        var result = new List<MeshMaterialPreviewSlot>(materials.Count);
        for (int i = 0; i < materials.Count; i++)
        {
            var material = materials[i];
            var baseColor = GetMeshMaterialBaseColor(material);
            result.Add(new MeshMaterialPreviewSlot
            {
                SlotIndex = i,
                MaterialName = string.IsNullOrEmpty(material?.m_Name) ? "No Material" : material!.m_Name,
                BaseColor = baseColor,
                CurrentColor = baseColor
            });
        }

        return result;
    }

    public void PopulateMaterialSlots(IReadOnlyList<MeshMaterialPreviewSlot> slots)
    {
        ArgumentNullException.ThrowIfNull(slots);

        _materialPreviewSlots.ReplaceAll(slots);
    }

    public void CommitMaterialSlots(Action? onBeforeApplyOverrides = null)
    {
        _host.GetMeshPreview().SetMaterialSlots(MaterialPreviewSlots.ToArray(), selectedIndex: 0);
        onBeforeApplyOverrides?.Invoke();
        ApplyMaterialOverrides();
    }

    public global::OpenTK.Mathematics.Vector4 GetMeshMaterialBaseColor(Material? material)
    {
        var displayMaterial = material == null ? null : _host.ResolveMaterialForPreview(material) ?? material;
        return ExtractMaterialBaseColor(displayMaterial);
    }

    public static global::OpenTK.Mathematics.Vector4 ExtractMaterialBaseColor(Material? displayMaterial)
    {
        var colors = displayMaterial?.m_SavedProperties?.m_Colors;
        if (colors == null || colors.Length == 0)
        {
            return global::OpenTK.Mathematics.Vector4.One;
        }

        foreach (var preferred in PreferredMaterialColorNames)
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

    public void ApplyMaterialOverrides()
    {
        if (MaterialPreviewSlots.Count == 0)
        {
            _host.SetGlMaterialOverrides(null);
            return;
        }

        _host.SetGlMaterialOverrides(MaterialPreviewSlots
            .OrderBy(x => x.SlotIndex)
            .Select(x => x.CurrentColor)
            .ToArray());
    }

    private void OnInteractiveBlendShapeWeightChanged(int channelIndex, float weight)
    {
        var session = _activeBlendShapeSession;
        if (session == null || !_host.IsGlScene3DMode())
        {
            return;
        }

        if (!session.SetWeight(channelIndex, weight))
        {
            return;
        }

        if (!session.HasAnyNonZeroWeight)
        {
            _host.ClearGlScene3DAnimationFrame();
        }
        else
        {
            _host.SetGlScene3DAnimationFrame(session.EvaluateFrame());
        }
    }

    private async Task AppendPreviewCandidatesAsync(
        IReadOnlyList<PreviewCandidateItem> candidates,
        long version,
        ExecutionContextToken capturedToken,
        CancellationToken cancellationToken)
    {
        try
        {
            var index = 0;
            while (index < candidates.Count
                && version == Volatile.Read(ref _previewCandidateListVersion)
                && IsCandidateExecutionCurrent(capturedToken, cancellationToken))
            {
                var start = index;
                var count = Math.Min(PreviewCandidateAppendBatchSize, candidates.Count - index);
                index += count;

                await Task.Delay(1, cancellationToken).ConfigureAwait(false);
                if (version != Volatile.Read(ref _previewCandidateListVersion)
                    || !IsCandidateExecutionCurrent(capturedToken, cancellationToken))
                {
                    return;
                }

                await _uiDispatcher.InvokeAsync(() =>
                {
                    if (version != Volatile.Read(ref _previewCandidateListVersion)
                        || !IsCandidateExecutionCurrent(capturedToken, cancellationToken))
                    {
                        return;
                    }

                    var chunk = new PreviewCandidateItem[count];
                    for (var i = 0; i < count; i++)
                    {
                        chunk[i] = candidates[start + i];
                    }

                    _candidateItems.AppendRange(chunk);
                    _host.GetPreviewSession().AppendCandidates(chunk);
                }, UiDispatchPriority.Background).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
