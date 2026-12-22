#nullable enable
using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace AssetStudio.ProjectStorage;

public sealed class WorkspaceTabScrollState
{
    public double AssetListY { get; set; }
    public double SceneTreeY { get; set; }
    public double ContainerTreeY { get; set; }
    public double AssetClassesY { get; set; }
    public double GalleryY { get; set; }
    public double TextDumpY { get; set; }
    public double ScriptY { get; set; }
    public double ReferencesY { get; set; }

    [JsonIgnore]
    public bool HasAnyOffset =>
        AssetListY > 0.0
        || SceneTreeY > 0.0
        || ContainerTreeY > 0.0
        || AssetClassesY > 0.0
        || GalleryY > 0.0
        || TextDumpY > 0.0
        || ScriptY > 0.0
        || ReferencesY > 0.0;

    public WorkspaceTabScrollState Normalize() => new()
    {
        AssetListY = SanitizeOffset(AssetListY),
        SceneTreeY = SanitizeOffset(SceneTreeY),
        ContainerTreeY = SanitizeOffset(ContainerTreeY),
        AssetClassesY = SanitizeOffset(AssetClassesY),
        GalleryY = SanitizeOffset(GalleryY),
        TextDumpY = SanitizeOffset(TextDumpY),
        ScriptY = SanitizeOffset(ScriptY),
        ReferencesY = SanitizeOffset(ReferencesY)
    };

    public WorkspaceTabScrollState Clone() => new()
    {
        AssetListY = AssetListY,
        SceneTreeY = SceneTreeY,
        ContainerTreeY = ContainerTreeY,
        AssetClassesY = AssetClassesY,
        GalleryY = GalleryY,
        TextDumpY = TextDumpY,
        ScriptY = ScriptY,
        ReferencesY = ReferencesY
    };

    public bool ValueEquals(WorkspaceTabScrollState? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other == null) return false;
        return DoublesEqual(AssetListY, other.AssetListY)
            && DoublesEqual(SceneTreeY, other.SceneTreeY)
            && DoublesEqual(ContainerTreeY, other.ContainerTreeY)
            && DoublesEqual(AssetClassesY, other.AssetClassesY)
            && DoublesEqual(GalleryY, other.GalleryY)
            && DoublesEqual(TextDumpY, other.TextDumpY)
            && DoublesEqual(ScriptY, other.ScriptY)
            && DoublesEqual(ReferencesY, other.ReferencesY);
    }

    private static double SanitizeOffset(double value)
        => double.IsFinite(value) && value > 0.0 ? value : 0.0;

    private static bool DoublesEqual(double left, double right)
        => Math.Abs(left - right) <= 1e-4;
}

public sealed class WorkspaceTabOrbitCameraState
{
    public bool HasOrbit { get; set; }
    public float Yaw { get; set; }
    public float Pitch { get; set; }
    public float Distance { get; set; }
    public float TargetX { get; set; }
    public float TargetY { get; set; }
    public float TargetZ { get; set; }
    public float FieldOfViewDegrees { get; set; } = 60f;

    public bool HasLegacyMatrices { get; set; }
    public float[]? ViewMatrix16 { get; set; }
    public float[]? ModelMatrix16 { get; set; }

    public bool HasShaderCamera { get; set; }
    public float ShaderCameraYaw { get; set; }
    public float ShaderCameraPitch { get; set; }
    public float ShaderCameraDistance { get; set; } = 4f;
    public float ShaderCameraPanX { get; set; }
    public float ShaderCameraPanY { get; set; }

    public bool HasTextureViewport { get; set; }
    public double TexturePanX { get; set; }
    public double TexturePanY { get; set; }
    public double TextureZoom { get; set; } = 1.0;

    public bool HasUiViewport { get; set; }
    public float UiPanX { get; set; }
    public float UiPanY { get; set; }
    public double UiZoom { get; set; } = 1.0;

    public bool HasLive2DViewport { get; set; }
    public float Live2DPanX { get; set; }
    public float Live2DPanY { get; set; }
    public double Live2DZoom { get; set; } = 1.0;

    public bool HasParticleCamera { get; set; }
    public float ParticleYaw { get; set; } = 35f;
    public float ParticlePitch { get; set; } = 20f;
    public float ParticleDistance { get; set; } = 8f;
    public float ParticlePanX { get; set; }
    public float ParticlePanY { get; set; }
    public float ParticleTargetZ { get; set; }

    public WorkspaceTabOrbitCameraState Normalize()
    {
        var validOrbit = HasOrbit
            && float.IsFinite(Yaw)
            && float.IsFinite(Pitch)
            && float.IsFinite(Distance)
            && Distance > 0f
            && float.IsFinite(TargetX)
            && float.IsFinite(TargetY)
            && float.IsFinite(TargetZ);

        var viewMat = NormalizeMatrix16(ViewMatrix16);
        var modelMat = NormalizeMatrix16(ModelMatrix16);
        var hasMatrices = HasLegacyMatrices && (viewMat != null || modelMat != null);

        var validShader = HasShaderCamera
            && float.IsFinite(ShaderCameraYaw)
            && float.IsFinite(ShaderCameraPitch)
            && float.IsFinite(ShaderCameraDistance)
            && ShaderCameraDistance > 0f
            && float.IsFinite(ShaderCameraPanX)
            && float.IsFinite(ShaderCameraPanY);

        var validTex = HasTextureViewport
            && double.IsFinite(TexturePanX)
            && double.IsFinite(TexturePanY)
            && double.IsFinite(TextureZoom)
            && TextureZoom > 0.0;

        var validUi = HasUiViewport
            && float.IsFinite(UiPanX)
            && float.IsFinite(UiPanY)
            && double.IsFinite(UiZoom)
            && UiZoom > 0.0;

        var validLive2D = HasLive2DViewport
            && float.IsFinite(Live2DPanX)
            && float.IsFinite(Live2DPanY)
            && double.IsFinite(Live2DZoom)
            && Live2DZoom > 0.0;

        var validParticle = HasParticleCamera
            && float.IsFinite(ParticleYaw)
            && float.IsFinite(ParticlePitch)
            && float.IsFinite(ParticleDistance)
            && ParticleDistance > 0f
            && float.IsFinite(ParticlePanX)
            && float.IsFinite(ParticlePanY)
            && float.IsFinite(ParticleTargetZ);

        return new WorkspaceTabOrbitCameraState
        {
            HasOrbit = validOrbit,
            Yaw = validOrbit ? Yaw : 0f,
            Pitch = validOrbit ? Pitch : 0f,
            Distance = validOrbit ? Distance : 0f,
            TargetX = validOrbit ? TargetX : 0f,
            TargetY = validOrbit ? TargetY : 0f,
            TargetZ = validOrbit ? TargetZ : 0f,
            FieldOfViewDegrees = float.IsFinite(FieldOfViewDegrees) && FieldOfViewDegrees > 1f
                ? Math.Clamp(FieldOfViewDegrees, 5f, 150f)
                : 60f,
            HasLegacyMatrices = hasMatrices,
            ViewMatrix16 = hasMatrices ? viewMat : null,
            ModelMatrix16 = hasMatrices ? modelMat : null,
            HasShaderCamera = validShader,
            ShaderCameraYaw = validShader ? ShaderCameraYaw : 0f,
            ShaderCameraPitch = validShader ? ShaderCameraPitch : 0f,
            ShaderCameraDistance = validShader ? ShaderCameraDistance : 4f,
            ShaderCameraPanX = validShader ? ShaderCameraPanX : 0f,
            ShaderCameraPanY = validShader ? ShaderCameraPanY : 0f,
            HasTextureViewport = validTex,
            TexturePanX = validTex ? TexturePanX : 0.0,
            TexturePanY = validTex ? TexturePanY : 0.0,
            TextureZoom = validTex ? TextureZoom : 1.0,
            HasUiViewport = validUi,
            UiPanX = validUi ? UiPanX : 0f,
            UiPanY = validUi ? UiPanY : 0f,
            UiZoom = validUi ? UiZoom : 1.0,
            HasLive2DViewport = validLive2D,
            Live2DPanX = validLive2D ? Live2DPanX : 0f,
            Live2DPanY = validLive2D ? Live2DPanY : 0f,
            Live2DZoom = validLive2D ? Live2DZoom : 1.0,
            HasParticleCamera = validParticle,
            ParticleYaw = validParticle ? ParticleYaw : 35f,
            ParticlePitch = validParticle ? ParticlePitch : 20f,
            ParticleDistance = validParticle ? ParticleDistance : 8f,
            ParticlePanX = validParticle ? ParticlePanX : 0f,
            ParticlePanY = validParticle ? ParticlePanY : 0f,
            ParticleTargetZ = validParticle ? ParticleTargetZ : 0f
        };
    }

    public WorkspaceTabOrbitCameraState Clone() => new()
    {
        HasOrbit = HasOrbit,
        Yaw = Yaw,
        Pitch = Pitch,
        Distance = Distance,
        TargetX = TargetX,
        TargetY = TargetY,
        TargetZ = TargetZ,
        FieldOfViewDegrees = FieldOfViewDegrees,
        HasLegacyMatrices = HasLegacyMatrices,
        ViewMatrix16 = CloneFloatArray(ViewMatrix16),
        ModelMatrix16 = CloneFloatArray(ModelMatrix16),
        HasShaderCamera = HasShaderCamera,
        ShaderCameraYaw = ShaderCameraYaw,
        ShaderCameraPitch = ShaderCameraPitch,
        ShaderCameraDistance = ShaderCameraDistance,
        ShaderCameraPanX = ShaderCameraPanX,
        ShaderCameraPanY = ShaderCameraPanY,
        HasTextureViewport = HasTextureViewport,
        TexturePanX = TexturePanX,
        TexturePanY = TexturePanY,
        TextureZoom = TextureZoom,
        HasUiViewport = HasUiViewport,
        UiPanX = UiPanX,
        UiPanY = UiPanY,
        UiZoom = UiZoom,
        HasLive2DViewport = HasLive2DViewport,
        Live2DPanX = Live2DPanX,
        Live2DPanY = Live2DPanY,
        Live2DZoom = Live2DZoom,
        HasParticleCamera = HasParticleCamera,
        ParticleYaw = ParticleYaw,
        ParticlePitch = ParticlePitch,
        ParticleDistance = ParticleDistance,
        ParticlePanX = ParticlePanX,
        ParticlePanY = ParticlePanY,
        ParticleTargetZ = ParticleTargetZ
    };

    public bool ValueEquals(WorkspaceTabOrbitCameraState? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other == null) return false;
        return HasOrbit == other.HasOrbit
            && FloatsEqual(Yaw, other.Yaw)
            && FloatsEqual(Pitch, other.Pitch)
            && FloatsEqual(Distance, other.Distance)
            && FloatsEqual(TargetX, other.TargetX)
            && FloatsEqual(TargetY, other.TargetY)
            && FloatsEqual(TargetZ, other.TargetZ)
            && FloatsEqual(FieldOfViewDegrees, other.FieldOfViewDegrees)
            && HasLegacyMatrices == other.HasLegacyMatrices
            && FloatArraysEqual(ViewMatrix16, other.ViewMatrix16)
            && FloatArraysEqual(ModelMatrix16, other.ModelMatrix16)
            && HasShaderCamera == other.HasShaderCamera
            && FloatsEqual(ShaderCameraYaw, other.ShaderCameraYaw)
            && FloatsEqual(ShaderCameraPitch, other.ShaderCameraPitch)
            && FloatsEqual(ShaderCameraDistance, other.ShaderCameraDistance)
            && FloatsEqual(ShaderCameraPanX, other.ShaderCameraPanX)
            && FloatsEqual(ShaderCameraPanY, other.ShaderCameraPanY)
            && HasTextureViewport == other.HasTextureViewport
            && DoublesEqual(TexturePanX, other.TexturePanX)
            && DoublesEqual(TexturePanY, other.TexturePanY)
            && DoublesEqual(TextureZoom, other.TextureZoom)
            && HasUiViewport == other.HasUiViewport
            && FloatsEqual(UiPanX, other.UiPanX)
            && FloatsEqual(UiPanY, other.UiPanY)
            && DoublesEqual(UiZoom, other.UiZoom)
            && HasLive2DViewport == other.HasLive2DViewport
            && FloatsEqual(Live2DPanX, other.Live2DPanX)
            && FloatsEqual(Live2DPanY, other.Live2DPanY)
            && DoublesEqual(Live2DZoom, other.Live2DZoom)
            && HasParticleCamera == other.HasParticleCamera
            && FloatsEqual(ParticleYaw, other.ParticleYaw)
            && FloatsEqual(ParticlePitch, other.ParticlePitch)
            && FloatsEqual(ParticleDistance, other.ParticleDistance)
            && FloatsEqual(ParticlePanX, other.ParticlePanX)
            && FloatsEqual(ParticlePanY, other.ParticlePanY)
            && FloatsEqual(ParticleTargetZ, other.ParticleTargetZ);
    }

    private static float[]? NormalizeMatrix16(float[]? matrix)
    {
        if (matrix == null || matrix.Length != 16)
        {
            return null;
        }

        var copy = new float[16];
        for (var i = 0; i < 16; i++)
        {
            if (!float.IsFinite(matrix[i]))
            {
                return null;
            }

            copy[i] = matrix[i];
        }

        return copy;
    }

    private static float[]? CloneFloatArray(float[]? source)
    {
        if (source == null)
        {
            return null;
        }

        var copy = new float[source.Length];
        Array.Copy(source, copy, source.Length);
        return copy;
    }

    private static bool FloatsEqual(float left, float right) => MathF.Abs(left - right) <= 1e-4f;
    private static bool DoublesEqual(double left, double right) => Math.Abs(left - right) <= 1e-4;

    private static bool FloatArraysEqual(float[]? left, float[]? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left == null || right == null || left.Length != right.Length) return false;
        for (var i = 0; i < left.Length; i++)
        {
            if (!FloatsEqual(left[i], right[i]))
            {
                return false;
            }
        }

        return true;
    }
}

public sealed class WorkspaceTabTransformState
{
    public int FocusedSubMeshIndex { get; set; } = -1;
    public string GizmoMode { get; set; } = string.Empty;
    public string GizmoSpace { get; set; } = string.Empty;
    public List<string> PendingTransformOverrideKeys { get; set; } = new();

    public WorkspaceTabTransformState Normalize()
    {
        var keys = new List<string>(PendingTransformOverrideKeys?.Count ?? 0);
        if (PendingTransformOverrideKeys != null)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < PendingTransformOverrideKeys.Count; i++)
            {
                var raw = PendingTransformOverrideKeys[i];
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    var clean = raw.Trim();
                    if (seen.Add(clean))
                    {
                        keys.Add(clean);
                    }
                }
            }
        }

        return new WorkspaceTabTransformState
        {
            FocusedSubMeshIndex = FocusedSubMeshIndex >= 0 ? FocusedSubMeshIndex : -1,
            GizmoMode = (GizmoMode ?? string.Empty).Trim(),
            GizmoSpace = (GizmoSpace ?? string.Empty).Trim(),
            PendingTransformOverrideKeys = keys
        };
    }

    public WorkspaceTabTransformState Clone() => new()
    {
        FocusedSubMeshIndex = FocusedSubMeshIndex,
        GizmoMode = GizmoMode,
        GizmoSpace = GizmoSpace,
        PendingTransformOverrideKeys = PendingTransformOverrideKeys != null
            ? new List<string>(PendingTransformOverrideKeys)
            : new List<string>()
    };

    public bool ValueEquals(WorkspaceTabTransformState? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other == null) return false;
        if (FocusedSubMeshIndex != other.FocusedSubMeshIndex
            || !string.Equals(GizmoMode, other.GizmoMode, StringComparison.Ordinal)
            || !string.Equals(GizmoSpace, other.GizmoSpace, StringComparison.Ordinal))
        {
            return false;
        }

        return WorkspaceTabExtendedState.StringListsEqual(PendingTransformOverrideKeys, other.PendingTransformOverrideKeys);
    }
}

public sealed class WorkspaceTabAnimationSnapshotState
{
    public string? ActiveClipUniqueId { get; set; }
    public string? SelectedCandidateKey { get; set; }
    public double CurrentTimeSeconds { get; set; }
    public double PlaybackSpeed { get; set; } = 1.0;
    public bool IsPlaying { get; set; }
    public bool IsLooping { get; set; } = true;
    public string? Scene3DAnimationChoiceKey { get; set; }
    public double Scene3DAnimationTimeSeconds { get; set; }
    public double MediaPositionSeconds { get; set; }
    public int MediaVolume { get; set; } = 80;
    public bool MediaIsMuted { get; set; }
    public bool MediaIsLooping { get; set; }
    public double ParticleTimeSeconds { get; set; }
    public bool ParticleIsPlaying { get; set; }
    public bool ParticleIsLooping { get; set; } = true;
    public double ParticlePlaybackSpeed { get; set; } = 1.0;
    public Dictionary<string, float> BlendShapeWeights { get; set; } = new(StringComparer.Ordinal);

    public WorkspaceTabAnimationSnapshotState Normalize()
    {
        var weights = new Dictionary<string, float>(BlendShapeWeights?.Count ?? 0, StringComparer.Ordinal);
        if (BlendShapeWeights != null)
        {
            foreach (var kv in BlendShapeWeights)
            {
                if (!string.IsNullOrEmpty(kv.Key) && float.IsFinite(kv.Value))
                {
                    weights[kv.Key] = kv.Value;
                }
            }
        }

        return new WorkspaceTabAnimationSnapshotState
        {
            ActiveClipUniqueId = string.IsNullOrWhiteSpace(ActiveClipUniqueId) ? null : ActiveClipUniqueId.Trim(),
            SelectedCandidateKey = string.IsNullOrWhiteSpace(SelectedCandidateKey) ? null : SelectedCandidateKey.Trim(),
            CurrentTimeSeconds = double.IsFinite(CurrentTimeSeconds) && CurrentTimeSeconds >= 0.0 ? CurrentTimeSeconds : 0.0,
            PlaybackSpeed = double.IsFinite(PlaybackSpeed) && PlaybackSpeed > 0.0 ? Math.Clamp(PlaybackSpeed, 0.05, 8.0) : 1.0,
            IsPlaying = IsPlaying,
            IsLooping = IsLooping,
            Scene3DAnimationChoiceKey = string.IsNullOrWhiteSpace(Scene3DAnimationChoiceKey) ? null : Scene3DAnimationChoiceKey.Trim(),
            Scene3DAnimationTimeSeconds = double.IsFinite(Scene3DAnimationTimeSeconds) && Scene3DAnimationTimeSeconds >= 0.0 ? Scene3DAnimationTimeSeconds : 0.0,
            MediaPositionSeconds = double.IsFinite(MediaPositionSeconds) && MediaPositionSeconds >= 0.0 ? MediaPositionSeconds : 0.0,
            MediaVolume = Math.Clamp(MediaVolume, 0, 100),
            MediaIsMuted = MediaIsMuted,
            MediaIsLooping = MediaIsLooping,
            ParticleTimeSeconds = double.IsFinite(ParticleTimeSeconds) && ParticleTimeSeconds >= 0.0 ? ParticleTimeSeconds : 0.0,
            ParticleIsPlaying = ParticleIsPlaying,
            ParticleIsLooping = ParticleIsLooping,
            ParticlePlaybackSpeed = double.IsFinite(ParticlePlaybackSpeed) && ParticlePlaybackSpeed > 0.0 ? Math.Clamp(ParticlePlaybackSpeed, 0.05, 8.0) : 1.0,
            BlendShapeWeights = weights
        };
    }

    public WorkspaceTabAnimationSnapshotState Clone()
    {
        var weights = new Dictionary<string, float>(BlendShapeWeights?.Count ?? 0, StringComparer.Ordinal);
        if (BlendShapeWeights != null)
        {
            foreach (var kv in BlendShapeWeights)
            {
                weights[kv.Key] = kv.Value;
            }
        }

        return new WorkspaceTabAnimationSnapshotState
        {
            ActiveClipUniqueId = ActiveClipUniqueId,
            SelectedCandidateKey = SelectedCandidateKey,
            CurrentTimeSeconds = CurrentTimeSeconds,
            PlaybackSpeed = PlaybackSpeed,
            IsPlaying = IsPlaying,
            IsLooping = IsLooping,
            Scene3DAnimationChoiceKey = Scene3DAnimationChoiceKey,
            Scene3DAnimationTimeSeconds = Scene3DAnimationTimeSeconds,
            MediaPositionSeconds = MediaPositionSeconds,
            MediaVolume = MediaVolume,
            MediaIsMuted = MediaIsMuted,
            MediaIsLooping = MediaIsLooping,
            ParticleTimeSeconds = ParticleTimeSeconds,
            ParticleIsPlaying = ParticleIsPlaying,
            ParticleIsLooping = ParticleIsLooping,
            ParticlePlaybackSpeed = ParticlePlaybackSpeed,
            BlendShapeWeights = weights
        };
    }

    public bool ValueEquals(WorkspaceTabAnimationSnapshotState? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other == null) return false;
        if (!string.Equals(ActiveClipUniqueId, other.ActiveClipUniqueId, StringComparison.Ordinal)
            || !string.Equals(SelectedCandidateKey, other.SelectedCandidateKey, StringComparison.Ordinal)
            || Math.Abs(CurrentTimeSeconds - other.CurrentTimeSeconds) > 1e-4
            || Math.Abs(PlaybackSpeed - other.PlaybackSpeed) > 1e-4
            || IsPlaying != other.IsPlaying
            || IsLooping != other.IsLooping
            || !string.Equals(Scene3DAnimationChoiceKey, other.Scene3DAnimationChoiceKey, StringComparison.Ordinal)
            || Math.Abs(Scene3DAnimationTimeSeconds - other.Scene3DAnimationTimeSeconds) > 1e-4
            || Math.Abs(MediaPositionSeconds - other.MediaPositionSeconds) > 1e-4
            || MediaVolume != other.MediaVolume
            || MediaIsMuted != other.MediaIsMuted
            || MediaIsLooping != other.MediaIsLooping
            || Math.Abs(ParticleTimeSeconds - other.ParticleTimeSeconds) > 1e-4
            || ParticleIsPlaying != other.ParticleIsPlaying
            || ParticleIsLooping != other.ParticleIsLooping
            || Math.Abs(ParticlePlaybackSpeed - other.ParticlePlaybackSpeed) > 1e-4)
        {
            return false;
        }

        var leftCount = BlendShapeWeights?.Count ?? 0;
        var rightCount = other.BlendShapeWeights?.Count ?? 0;
        if (leftCount != rightCount) return false;
        if (leftCount > 0 && BlendShapeWeights != null && other.BlendShapeWeights != null)
        {
            foreach (var kv in BlendShapeWeights)
            {
                if (!other.BlendShapeWeights.TryGetValue(kv.Key, out var otherVal)
                    || MathF.Abs(kv.Value - otherVal) > 1e-4f)
                {
                    return false;
                }
            }
        }

        return true;
    }
}

public sealed class WorkspaceTabVisualizationState
{
    public int WireframeMode { get; set; }
    public int ShadeMode { get; set; }
    public int NormalMode { get; set; }
    public bool ShowMesh { get; set; } = true;
    public bool UseTextures { get; set; } = true;
    public bool ShowSkeleton { get; set; } = true;
    public bool SkeletonXRay { get; set; } = true;
    public int ViewPreset { get; set; }
    public double BoneScale { get; set; } = 1.0;
    public double MeshDensityPercent { get; set; } = 100.0;
    public bool ShowFullModelGroup { get; set; } = true;
    public bool IncludeInactiveFullObjectParts { get; set; }
    public Dictionary<int, float[]> MaterialSlotTintOverrides { get; set; } = new();
    public int TextureChannelsMask { get; set; } = 0x0F;
    public int TextureMipIndex { get; set; }
    public int TextureArraySliceIndex { get; set; }
    public int TextAssetDisplayMode { get; set; }
    public bool Scene3DEnableShadows { get; set; } = true;
    public bool Scene3DEnableSkybox { get; set; } = true;
    public bool Scene3DEnableSceneFog { get; set; } = true;
    public bool Scene3DUses2DRenderer { get; set; }

    public WorkspaceTabVisualizationState Normalize()
    {
        var tints = new Dictionary<int, float[]>(MaterialSlotTintOverrides?.Count ?? 0);
        if (MaterialSlotTintOverrides != null)
        {
            foreach (var kv in MaterialSlotTintOverrides)
            {
                if (kv.Key >= 0 && kv.Value is { Length: >= 4 } rgba
                    && float.IsFinite(rgba[0]) && float.IsFinite(rgba[1])
                    && float.IsFinite(rgba[2]) && float.IsFinite(rgba[3]))
                {
                    tints[kv.Key] = new[] { rgba[0], rgba[1], rgba[2], rgba[3] };
                }
            }
        }

        var normalizedWireframe = WireframeMode % 3;
        if (normalizedWireframe < 0) normalizedWireframe += 3;

        return new WorkspaceTabVisualizationState
        {
            WireframeMode = normalizedWireframe,
            ShadeMode = ShadeMode <= 0 ? 0 : 1,
            NormalMode = NormalMode <= 0 ? 0 : 1,
            ShowMesh = ShowMesh,
            UseTextures = UseTextures,
            ShowSkeleton = ShowSkeleton,
            SkeletonXRay = SkeletonXRay,
            ViewPreset = Math.Max(0, ViewPreset),
            BoneScale = double.IsFinite(BoneScale) ? Math.Clamp(BoneScale, 0.1, 5.0) : 1.0,
            MeshDensityPercent = double.IsFinite(MeshDensityPercent) ? Math.Clamp(MeshDensityPercent, 1.0, 100.0) : 100.0,
            ShowFullModelGroup = ShowFullModelGroup,
            IncludeInactiveFullObjectParts = IncludeInactiveFullObjectParts,
            MaterialSlotTintOverrides = tints,
            TextureChannelsMask = TextureChannelsMask & 0x0F,
            TextureMipIndex = Math.Max(0, TextureMipIndex),
            TextureArraySliceIndex = Math.Max(0, TextureArraySliceIndex),
            TextAssetDisplayMode = Math.Clamp(TextAssetDisplayMode, 0, 2),
            Scene3DEnableShadows = Scene3DEnableShadows,
            Scene3DEnableSkybox = Scene3DEnableSkybox,
            Scene3DEnableSceneFog = Scene3DEnableSceneFog,
            Scene3DUses2DRenderer = Scene3DUses2DRenderer
        };
    }

    public WorkspaceTabVisualizationState Clone()
    {
        var tints = new Dictionary<int, float[]>(MaterialSlotTintOverrides?.Count ?? 0);
        if (MaterialSlotTintOverrides != null)
        {
            foreach (var kv in MaterialSlotTintOverrides)
            {
                if (kv.Value != null)
                {
                    var copy = new float[kv.Value.Length];
                    Array.Copy(kv.Value, copy, kv.Value.Length);
                    tints[kv.Key] = copy;
                }
            }
        }

        return new WorkspaceTabVisualizationState
        {
            WireframeMode = WireframeMode,
            ShadeMode = ShadeMode,
            NormalMode = NormalMode,
            ShowMesh = ShowMesh,
            UseTextures = UseTextures,
            ShowSkeleton = ShowSkeleton,
            SkeletonXRay = SkeletonXRay,
            ViewPreset = ViewPreset,
            BoneScale = BoneScale,
            MeshDensityPercent = MeshDensityPercent,
            ShowFullModelGroup = ShowFullModelGroup,
            IncludeInactiveFullObjectParts = IncludeInactiveFullObjectParts,
            MaterialSlotTintOverrides = tints,
            TextureChannelsMask = TextureChannelsMask,
            TextureMipIndex = TextureMipIndex,
            TextureArraySliceIndex = TextureArraySliceIndex,
            TextAssetDisplayMode = TextAssetDisplayMode,
            Scene3DEnableShadows = Scene3DEnableShadows,
            Scene3DEnableSkybox = Scene3DEnableSkybox,
            Scene3DEnableSceneFog = Scene3DEnableSceneFog,
            Scene3DUses2DRenderer = Scene3DUses2DRenderer
        };
    }

    public bool ValueEquals(WorkspaceTabVisualizationState? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other == null) return false;
        if (WireframeMode != other.WireframeMode
            || ShadeMode != other.ShadeMode
            || NormalMode != other.NormalMode
            || ShowMesh != other.ShowMesh
            || UseTextures != other.UseTextures
            || ShowSkeleton != other.ShowSkeleton
            || SkeletonXRay != other.SkeletonXRay
            || ViewPreset != other.ViewPreset
            || Math.Abs(BoneScale - other.BoneScale) > 1e-4
            || Math.Abs(MeshDensityPercent - other.MeshDensityPercent) > 1e-4
            || ShowFullModelGroup != other.ShowFullModelGroup
            || IncludeInactiveFullObjectParts != other.IncludeInactiveFullObjectParts
            || TextureChannelsMask != other.TextureChannelsMask
            || TextureMipIndex != other.TextureMipIndex
            || TextureArraySliceIndex != other.TextureArraySliceIndex
            || TextAssetDisplayMode != other.TextAssetDisplayMode
            || Scene3DEnableShadows != other.Scene3DEnableShadows
            || Scene3DEnableSkybox != other.Scene3DEnableSkybox
            || Scene3DEnableSceneFog != other.Scene3DEnableSceneFog
            || Scene3DUses2DRenderer != other.Scene3DUses2DRenderer)
        {
            return false;
        }

        var leftCount = MaterialSlotTintOverrides?.Count ?? 0;
        var rightCount = other.MaterialSlotTintOverrides?.Count ?? 0;
        if (leftCount != rightCount) return false;
        if (leftCount > 0 && MaterialSlotTintOverrides != null && other.MaterialSlotTintOverrides != null)
        {
            foreach (var kv in MaterialSlotTintOverrides)
            {
                if (!other.MaterialSlotTintOverrides.TryGetValue(kv.Key, out var otherArr))
                {
                    return false;
                }

                if (kv.Value == null && otherArr == null) continue;
                if (kv.Value == null || otherArr == null || kv.Value.Length != otherArr.Length) return false;
                for (var i = 0; i < kv.Value.Length; i++)
                {
                    if (MathF.Abs(kv.Value[i] - otherArr[i]) > 1e-4f)
                    {
                        return false;
                    }
                }
            }
        }

        return true;
    }
}

public sealed class WorkspaceTabInspectorExtendedState
{
    public string? SortColumn { get; set; }
    public bool SortDescending { get; set; }
    public List<int> SelectedClassTypes { get; set; } = new();
    public string? ClassFilterOverrideKey { get; set; }
    public int AssetListViewMode { get; set; }
    public int GalleryTileSize { get; set; } = 132;
    public string SceneTreeSearchQuery { get; set; } = string.Empty;
    public int NextGameObjectSearchIndex { get; set; }
    public string? HierarchyViewMode { get; set; }
    public bool MonoBehaviourIsJsonMode { get; set; }
    public string MonoBehaviourFilterText { get; set; } = string.Empty;
    public string InspectorFilterText { get; set; } = string.Empty;
    public string ReferencesFilterText { get; set; } = string.Empty;
    public int ReferencesTypeFilter { get; set; }
    public string ScriptSearchText { get; set; } = string.Empty;
    public bool ScriptWordWrap { get; set; } = true;
    public string? SelectedAssemblyTypeName { get; set; }
    public List<string> ExpandedInspectorSections { get; set; } = new();
    public List<string> ExpandedHierarchyNodeIds { get; set; } = new();
    public List<string> ExpandedContainerNodePaths { get; set; } = new();
    public string? SelectedAssetClassKey { get; set; }
    public string? SelectedContainerPath { get; set; }
    public List<string> MultiSelectedAssetKeys { get; set; } = new();

    public WorkspaceTabInspectorExtendedState Normalize()
    {
        var classTypes = new List<int>(SelectedClassTypes?.Count ?? 0);
        if (SelectedClassTypes != null)
        {
            var seenTypes = new HashSet<int>();
            for (var i = 0; i < SelectedClassTypes.Count; i++)
            {
                if (seenTypes.Add(SelectedClassTypes[i]))
                {
                    classTypes.Add(SelectedClassTypes[i]);
                }
            }
        }

        var normalizedTileSize = GalleryTileSize switch
        {
            104 => 104,
            164 => 164,
            _ => 132
        };

        return new WorkspaceTabInspectorExtendedState
        {
            SortColumn = string.IsNullOrWhiteSpace(SortColumn) ? null : SortColumn.Trim(),
            SortDescending = SortDescending,
            SelectedClassTypes = classTypes,
            ClassFilterOverrideKey = string.IsNullOrWhiteSpace(ClassFilterOverrideKey) ? null : ClassFilterOverrideKey.Trim(),
            AssetListViewMode = AssetListViewMode == 1 ? 1 : 0,
            GalleryTileSize = normalizedTileSize,
            SceneTreeSearchQuery = SceneTreeSearchQuery ?? string.Empty,
            NextGameObjectSearchIndex = Math.Max(0, NextGameObjectSearchIndex),
            HierarchyViewMode = string.IsNullOrWhiteSpace(HierarchyViewMode) ? null : HierarchyViewMode.Trim(),
            MonoBehaviourIsJsonMode = MonoBehaviourIsJsonMode,
            MonoBehaviourFilterText = MonoBehaviourFilterText ?? string.Empty,
            InspectorFilterText = InspectorFilterText ?? string.Empty,
            ReferencesFilterText = ReferencesFilterText ?? string.Empty,
            ReferencesTypeFilter = Math.Clamp(ReferencesTypeFilter, 0, 5),
            ScriptSearchText = ScriptSearchText ?? string.Empty,
            ScriptWordWrap = ScriptWordWrap,
            SelectedAssemblyTypeName = string.IsNullOrWhiteSpace(SelectedAssemblyTypeName) ? null : SelectedAssemblyTypeName.Trim(),
            ExpandedInspectorSections = CloneDistinctStrings(ExpandedInspectorSections, StringComparer.Ordinal),
            ExpandedHierarchyNodeIds = CloneDistinctStrings(ExpandedHierarchyNodeIds, StringComparer.Ordinal),
            ExpandedContainerNodePaths = CloneDistinctStrings(ExpandedContainerNodePaths, StringComparer.OrdinalIgnoreCase),
            SelectedAssetClassKey = string.IsNullOrWhiteSpace(SelectedAssetClassKey) ? null : SelectedAssetClassKey.Trim(),
            SelectedContainerPath = string.IsNullOrWhiteSpace(SelectedContainerPath) ? null : SelectedContainerPath.Trim(),
            MultiSelectedAssetKeys = CloneDistinctStrings(MultiSelectedAssetKeys, StringComparer.OrdinalIgnoreCase)
        };
    }

    public WorkspaceTabInspectorExtendedState Clone() => new()
    {
        SortColumn = SortColumn,
        SortDescending = SortDescending,
        SelectedClassTypes = SelectedClassTypes != null ? new List<int>(SelectedClassTypes) : new List<int>(),
        ClassFilterOverrideKey = ClassFilterOverrideKey,
        AssetListViewMode = AssetListViewMode,
        GalleryTileSize = GalleryTileSize,
        SceneTreeSearchQuery = SceneTreeSearchQuery,
        NextGameObjectSearchIndex = NextGameObjectSearchIndex,
        HierarchyViewMode = HierarchyViewMode,
        MonoBehaviourIsJsonMode = MonoBehaviourIsJsonMode,
        MonoBehaviourFilterText = MonoBehaviourFilterText,
        InspectorFilterText = InspectorFilterText,
        ReferencesFilterText = ReferencesFilterText,
        ReferencesTypeFilter = ReferencesTypeFilter,
        ScriptSearchText = ScriptSearchText,
        ScriptWordWrap = ScriptWordWrap,
        SelectedAssemblyTypeName = SelectedAssemblyTypeName,
        ExpandedInspectorSections = ExpandedInspectorSections != null ? new List<string>(ExpandedInspectorSections) : new List<string>(),
        ExpandedHierarchyNodeIds = ExpandedHierarchyNodeIds != null ? new List<string>(ExpandedHierarchyNodeIds) : new List<string>(),
        ExpandedContainerNodePaths = ExpandedContainerNodePaths != null ? new List<string>(ExpandedContainerNodePaths) : new List<string>(),
        SelectedAssetClassKey = SelectedAssetClassKey,
        SelectedContainerPath = SelectedContainerPath,
        MultiSelectedAssetKeys = MultiSelectedAssetKeys != null ? new List<string>(MultiSelectedAssetKeys) : new List<string>()
    };

    public bool ValueEquals(WorkspaceTabInspectorExtendedState? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other == null) return false;
        return string.Equals(SortColumn, other.SortColumn, StringComparison.Ordinal)
            && SortDescending == other.SortDescending
            && IntListsEqual(SelectedClassTypes, other.SelectedClassTypes)
            && string.Equals(ClassFilterOverrideKey, other.ClassFilterOverrideKey, StringComparison.Ordinal)
            && AssetListViewMode == other.AssetListViewMode
            && GalleryTileSize == other.GalleryTileSize
            && string.Equals(SceneTreeSearchQuery, other.SceneTreeSearchQuery, StringComparison.Ordinal)
            && NextGameObjectSearchIndex == other.NextGameObjectSearchIndex
            && string.Equals(HierarchyViewMode, other.HierarchyViewMode, StringComparison.OrdinalIgnoreCase)
            && MonoBehaviourIsJsonMode == other.MonoBehaviourIsJsonMode
            && string.Equals(MonoBehaviourFilterText, other.MonoBehaviourFilterText, StringComparison.Ordinal)
            && string.Equals(InspectorFilterText, other.InspectorFilterText, StringComparison.Ordinal)
            && string.Equals(ReferencesFilterText, other.ReferencesFilterText, StringComparison.Ordinal)
            && ReferencesTypeFilter == other.ReferencesTypeFilter
            && string.Equals(ScriptSearchText, other.ScriptSearchText, StringComparison.Ordinal)
            && ScriptWordWrap == other.ScriptWordWrap
            && string.Equals(SelectedAssemblyTypeName, other.SelectedAssemblyTypeName, StringComparison.Ordinal)
            && WorkspaceTabExtendedState.StringListsEqual(ExpandedInspectorSections, other.ExpandedInspectorSections)
            && WorkspaceTabExtendedState.StringListsEqual(ExpandedHierarchyNodeIds, other.ExpandedHierarchyNodeIds)
            && WorkspaceTabExtendedState.StringListsEqual(ExpandedContainerNodePaths, other.ExpandedContainerNodePaths)
            && string.Equals(SelectedAssetClassKey, other.SelectedAssetClassKey, StringComparison.Ordinal)
            && string.Equals(SelectedContainerPath, other.SelectedContainerPath, StringComparison.OrdinalIgnoreCase)
            && WorkspaceTabExtendedState.StringListsEqual(MultiSelectedAssetKeys, other.MultiSelectedAssetKeys);
    }

    private static List<string> CloneDistinctStrings(List<string>? source, StringComparer comparer)
    {
        var result = new List<string>(source?.Count ?? 0);
        if (source == null) return result;
        var seen = new HashSet<string>(comparer);
        for (var i = 0; i < source.Count; i++)
        {
            var raw = source[i];
            if (!string.IsNullOrWhiteSpace(raw))
            {
                var clean = raw.Trim();
                if (seen.Add(clean))
                {
                    result.Add(clean);
                }
            }
        }

        return result;
    }

    private static bool IntListsEqual(List<int>? left, List<int>? right)
    {
        var lc = left?.Count ?? 0;
        var rc = right?.Count ?? 0;
        if (lc != rc) return false;
        for (var i = 0; i < lc; i++)
        {
            if (left![i] != right![i]) return false;
        }

        return true;
    }
}

public sealed class WorkspaceTabPanelState
{
    public bool ShowLeftPane { get; set; } = true;
    public double LeftPaneWidthRatio { get; set; } = 0.68;
    public bool IsPreviewInfoExpanded { get; set; } = true;
    public bool IsMeshControlsExpanded { get; set; } = true;
    public bool IsBlendShapesExpanded { get; set; } = true;
    public bool IsVisualReferencesExpanded { get; set; } = true;
    public bool IsAssemblyExplorerVisible { get; set; }
    public string? ActiveDockedEditorKind { get; set; }
    public string? ActiveDockedEditorTargetId { get; set; }
    public bool HasUnsavedDockedEditorChanges { get; set; }

    public WorkspaceTabPanelState Normalize() => new()
    {
        ShowLeftPane = ShowLeftPane,
        LeftPaneWidthRatio = WorkspaceLayoutPreset.ClampRatio(LeftPaneWidthRatio, 0.68),
        IsPreviewInfoExpanded = IsPreviewInfoExpanded,
        IsMeshControlsExpanded = IsMeshControlsExpanded,
        IsBlendShapesExpanded = IsBlendShapesExpanded,
        IsVisualReferencesExpanded = IsVisualReferencesExpanded,
        IsAssemblyExplorerVisible = IsAssemblyExplorerVisible,
        ActiveDockedEditorKind = string.IsNullOrWhiteSpace(ActiveDockedEditorKind) ? null : ActiveDockedEditorKind.Trim(),
        ActiveDockedEditorTargetId = string.IsNullOrWhiteSpace(ActiveDockedEditorTargetId) ? null : ActiveDockedEditorTargetId.Trim(),
        HasUnsavedDockedEditorChanges = HasUnsavedDockedEditorChanges
    };

    public WorkspaceTabPanelState Clone() => new()
    {
        ShowLeftPane = ShowLeftPane,
        LeftPaneWidthRatio = LeftPaneWidthRatio,
        IsPreviewInfoExpanded = IsPreviewInfoExpanded,
        IsMeshControlsExpanded = IsMeshControlsExpanded,
        IsBlendShapesExpanded = IsBlendShapesExpanded,
        IsVisualReferencesExpanded = IsVisualReferencesExpanded,
        IsAssemblyExplorerVisible = IsAssemblyExplorerVisible,
        ActiveDockedEditorKind = ActiveDockedEditorKind,
        ActiveDockedEditorTargetId = ActiveDockedEditorTargetId,
        HasUnsavedDockedEditorChanges = HasUnsavedDockedEditorChanges
    };

    public bool ValueEquals(WorkspaceTabPanelState? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other == null) return false;
        return ShowLeftPane == other.ShowLeftPane
            && Math.Abs(LeftPaneWidthRatio - other.LeftPaneWidthRatio) <= 1e-4
            && IsPreviewInfoExpanded == other.IsPreviewInfoExpanded
            && IsMeshControlsExpanded == other.IsMeshControlsExpanded
            && IsBlendShapesExpanded == other.IsBlendShapesExpanded
            && IsVisualReferencesExpanded == other.IsVisualReferencesExpanded
            && IsAssemblyExplorerVisible == other.IsAssemblyExplorerVisible
            && string.Equals(ActiveDockedEditorKind, other.ActiveDockedEditorKind, StringComparison.Ordinal)
            && string.Equals(ActiveDockedEditorTargetId, other.ActiveDockedEditorTargetId, StringComparison.Ordinal)
            && HasUnsavedDockedEditorChanges == other.HasUnsavedDockedEditorChanges;
    }
}

public sealed class WorkspaceTabPreviewSpecificState
{
    public string? ComputeShaderSelectedKernel { get; set; }
    public int ComputeShaderActiveViewTab { get; set; }
    public bool UiCanvasShowBounds { get; set; }
    public bool UiCanvasShowGrid { get; set; }
    public bool UiCanvasShowAnchors { get; set; } = true;
    public bool UiCanvasShowInactive { get; set; }
    public string? UiCanvasSelectedElementId { get; set; }
    public string? Live2DSelectedModelId { get; set; }
    public string? Live2DSelectedMotion { get; set; }
    public string? Live2DSelectedExpression { get; set; }

    public WorkspaceTabPreviewSpecificState Normalize() => new()
    {
        ComputeShaderSelectedKernel = string.IsNullOrWhiteSpace(ComputeShaderSelectedKernel) ? null : ComputeShaderSelectedKernel.Trim(),
        ComputeShaderActiveViewTab = Math.Clamp(ComputeShaderActiveViewTab, 0, 2),
        UiCanvasShowBounds = UiCanvasShowBounds,
        UiCanvasShowGrid = UiCanvasShowGrid,
        UiCanvasShowAnchors = UiCanvasShowAnchors,
        UiCanvasShowInactive = UiCanvasShowInactive,
        UiCanvasSelectedElementId = string.IsNullOrWhiteSpace(UiCanvasSelectedElementId) ? null : UiCanvasSelectedElementId.Trim(),
        Live2DSelectedModelId = string.IsNullOrWhiteSpace(Live2DSelectedModelId) ? null : Live2DSelectedModelId.Trim(),
        Live2DSelectedMotion = string.IsNullOrWhiteSpace(Live2DSelectedMotion) ? null : Live2DSelectedMotion.Trim(),
        Live2DSelectedExpression = string.IsNullOrWhiteSpace(Live2DSelectedExpression) ? null : Live2DSelectedExpression.Trim()
    };

    public WorkspaceTabPreviewSpecificState Clone() => new()
    {
        ComputeShaderSelectedKernel = ComputeShaderSelectedKernel,
        ComputeShaderActiveViewTab = ComputeShaderActiveViewTab,
        UiCanvasShowBounds = UiCanvasShowBounds,
        UiCanvasShowGrid = UiCanvasShowGrid,
        UiCanvasShowAnchors = UiCanvasShowAnchors,
        UiCanvasShowInactive = UiCanvasShowInactive,
        UiCanvasSelectedElementId = UiCanvasSelectedElementId,
        Live2DSelectedModelId = Live2DSelectedModelId,
        Live2DSelectedMotion = Live2DSelectedMotion,
        Live2DSelectedExpression = Live2DSelectedExpression
    };

    public bool ValueEquals(WorkspaceTabPreviewSpecificState? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other == null) return false;
        return string.Equals(ComputeShaderSelectedKernel, other.ComputeShaderSelectedKernel, StringComparison.Ordinal)
            && ComputeShaderActiveViewTab == other.ComputeShaderActiveViewTab
            && UiCanvasShowBounds == other.UiCanvasShowBounds
            && UiCanvasShowGrid == other.UiCanvasShowGrid
            && UiCanvasShowAnchors == other.UiCanvasShowAnchors
            && UiCanvasShowInactive == other.UiCanvasShowInactive
            && string.Equals(UiCanvasSelectedElementId, other.UiCanvasSelectedElementId, StringComparison.Ordinal)
            && string.Equals(Live2DSelectedModelId, other.Live2DSelectedModelId, StringComparison.Ordinal)
            && string.Equals(Live2DSelectedMotion, other.Live2DSelectedMotion, StringComparison.Ordinal)
            && string.Equals(Live2DSelectedExpression, other.Live2DSelectedExpression, StringComparison.Ordinal);
    }
}

public sealed class WorkspaceTabExtendedState
{
    public WorkspaceTabScrollState Scroll { get; set; } = new();
    public WorkspaceTabOrbitCameraState OrbitCamera { get; set; } = new();
    public WorkspaceTabTransformState Transform { get; set; } = new();
    public WorkspaceTabAnimationSnapshotState Animation { get; set; } = new();
    public WorkspaceTabVisualizationState Visualization { get; set; } = new();
    public WorkspaceTabInspectorExtendedState Inspector { get; set; } = new();
    public WorkspaceTabPanelState Panels { get; set; } = new();
    public WorkspaceTabPreviewSpecificState PreviewSpecific { get; set; } = new();

    public WorkspaceTabExtendedState Normalize() => new()
    {
        Scroll = (Scroll ?? new WorkspaceTabScrollState()).Normalize(),
        OrbitCamera = (OrbitCamera ?? new WorkspaceTabOrbitCameraState()).Normalize(),
        Transform = (Transform ?? new WorkspaceTabTransformState()).Normalize(),
        Animation = (Animation ?? new WorkspaceTabAnimationSnapshotState()).Normalize(),
        Visualization = (Visualization ?? new WorkspaceTabVisualizationState()).Normalize(),
        Inspector = (Inspector ?? new WorkspaceTabInspectorExtendedState()).Normalize(),
        Panels = (Panels ?? new WorkspaceTabPanelState()).Normalize(),
        PreviewSpecific = (PreviewSpecific ?? new WorkspaceTabPreviewSpecificState()).Normalize()
    };

    public WorkspaceTabExtendedState Clone() => new()
    {
        Scroll = (Scroll ?? new WorkspaceTabScrollState()).Clone(),
        OrbitCamera = (OrbitCamera ?? new WorkspaceTabOrbitCameraState()).Clone(),
        Transform = (Transform ?? new WorkspaceTabTransformState()).Clone(),
        Animation = (Animation ?? new WorkspaceTabAnimationSnapshotState()).Clone(),
        Visualization = (Visualization ?? new WorkspaceTabVisualizationState()).Clone(),
        Inspector = (Inspector ?? new WorkspaceTabInspectorExtendedState()).Clone(),
        Panels = (Panels ?? new WorkspaceTabPanelState()).Clone(),
        PreviewSpecific = (PreviewSpecific ?? new WorkspaceTabPreviewSpecificState()).Clone()
    };

    public bool ValueEquals(WorkspaceTabExtendedState? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other == null) return false;
        return (Scroll ?? new WorkspaceTabScrollState()).ValueEquals(other.Scroll ?? new WorkspaceTabScrollState())
            && (OrbitCamera ?? new WorkspaceTabOrbitCameraState()).ValueEquals(other.OrbitCamera ?? new WorkspaceTabOrbitCameraState())
            && (Transform ?? new WorkspaceTabTransformState()).ValueEquals(other.Transform ?? new WorkspaceTabTransformState())
            && (Animation ?? new WorkspaceTabAnimationSnapshotState()).ValueEquals(other.Animation ?? new WorkspaceTabAnimationSnapshotState())
            && (Visualization ?? new WorkspaceTabVisualizationState()).ValueEquals(other.Visualization ?? new WorkspaceTabVisualizationState())
            && (Inspector ?? new WorkspaceTabInspectorExtendedState()).ValueEquals(other.Inspector ?? new WorkspaceTabInspectorExtendedState())
            && (Panels ?? new WorkspaceTabPanelState()).ValueEquals(other.Panels ?? new WorkspaceTabPanelState())
            && (PreviewSpecific ?? new WorkspaceTabPreviewSpecificState()).ValueEquals(other.PreviewSpecific ?? new WorkspaceTabPreviewSpecificState());
    }

    public static bool AreEqual(WorkspaceTabExtendedState? left, WorkspaceTabExtendedState? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left == null || right == null) return false;
        return left.ValueEquals(right);
    }

    internal static bool StringListsEqual(List<string>? left, List<string>? right)
    {
        var lc = left?.Count ?? 0;
        var rc = right?.Count ?? 0;
        if (lc != rc) return false;
        for (var i = 0; i < lc; i++)
        {
            if (!string.Equals(left![i], right![i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}

public sealed class SessionRecoveryEntry
{
    public string SessionId { get; set; } = string.Empty;
    public string ProjectKey { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public string ProjectName { get; set; } = string.Empty;
    public string ProjectRootPath { get; set; } = string.Empty;
    public List<string> OpenLoadPaths { get; set; } = new();
    public bool IsLazyMode { get; set; } = true;
    public int SessionOrder { get; set; }
    public bool IsActive { get; set; }
    public WorkspaceActivityKind ActiveActivity { get; set; } = WorkspaceActivityKind.Inspection;
    public WorkspaceLeftTab SelectedLeftTab { get; set; } = WorkspaceLeftTab.AssetList;
    public WorkspaceRightTab SelectedRightTab { get; set; } = WorkspaceRightTab.Preview;
    public string ActiveSearchQuery { get; set; } = string.Empty;
    public string ActiveTabId { get; set; } = string.Empty;
    public List<WorkspaceTabContext> OpenTabs { get; set; } = new();
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastActivatedUtc { get; set; } = DateTime.UtcNow;
    public UncommittedEditsSummary UncommittedEdits { get; set; } = new();

    public SessionRecoveryEntry Normalize()
    {
        var now = DateTime.UtcNow;
        var created = WorkspaceTabContext.NormalizeUtc(CreatedUtc, now);
        var activated = WorkspaceTabContext.NormalizeUtc(LastActivatedUtc, created);

        var paths = new List<string>(OpenLoadPaths?.Count ?? 0);
        if (OpenLoadPaths != null)
        {
            for (var i = 0; i < OpenLoadPaths.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(OpenLoadPaths[i]))
                {
                    paths.Add(OpenLoadPaths[i].Trim());
                }
            }
        }

        var tabs = new List<WorkspaceTabContext>(OpenTabs?.Count ?? 0);
        var seenTabIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (OpenTabs != null)
        {
            for (var i = 0; i < OpenTabs.Count; i++)
            {
                var raw = OpenTabs[i];
                if (raw == null) continue;
                var clean = raw.Normalize();
                if (!seenTabIds.Add(clean.TabId))
                {
                    clean.TabId = Guid.NewGuid().ToString("N");
                    seenTabIds.Add(clean.TabId);
                }

                tabs.Add(clean);
            }
        }

        var desiredActiveTabId = (ActiveTabId ?? string.Empty).Trim();
        var activeTabIndex = -1;
        if (!string.IsNullOrEmpty(desiredActiveTabId))
        {
            for (var i = 0; i < tabs.Count; i++)
            {
                if (string.Equals(tabs[i].TabId, desiredActiveTabId, StringComparison.OrdinalIgnoreCase))
                {
                    activeTabIndex = i;
                    break;
                }
            }
        }

        if (activeTabIndex < 0)
        {
            for (var i = 0; i < tabs.Count; i++)
            {
                if (tabs[i].IsActive)
                {
                    activeTabIndex = i;
                    break;
                }
            }
        }

        if (activeTabIndex < 0 && tabs.Count > 0)
        {
            activeTabIndex = 0;
        }

        for (var i = 0; i < tabs.Count; i++)
        {
            tabs[i].IsActive = i == activeTabIndex;
        }

        return new SessionRecoveryEntry
        {
            SessionId = string.IsNullOrWhiteSpace(SessionId) ? Guid.NewGuid().ToString("N") : SessionId.Trim(),
            ProjectKey = WorkspaceProductivityStore.NormalizeProjectKey(ProjectKey),
            ProjectId = (ProjectId ?? string.Empty).Trim(),
            ProjectName = (ProjectName ?? string.Empty).Trim(),
            ProjectRootPath = (ProjectRootPath ?? string.Empty).Trim(),
            OpenLoadPaths = paths,
            IsLazyMode = IsLazyMode,
            SessionOrder = Math.Max(0, SessionOrder),
            IsActive = IsActive,
            ActiveActivity = Enum.IsDefined(ActiveActivity) ? ActiveActivity : WorkspaceActivityKind.Inspection,
            SelectedLeftTab = Enum.IsDefined(SelectedLeftTab) ? SelectedLeftTab : WorkspaceLeftTab.AssetList,
            SelectedRightTab = Enum.IsDefined(SelectedRightTab) ? SelectedRightTab : WorkspaceRightTab.Preview,
            ActiveSearchQuery = ActiveSearchQuery ?? string.Empty,
            ActiveTabId = activeTabIndex >= 0 ? tabs[activeTabIndex].TabId : string.Empty,
            OpenTabs = tabs,
            CreatedUtc = created,
            LastActivatedUtc = activated,
            UncommittedEdits = UncommittedEdits?.Clone() ?? new UncommittedEditsSummary()
        };
    }

    public SessionRecoveryEntry Clone()
    {
        var tabs = new List<WorkspaceTabContext>(OpenTabs?.Count ?? 0);
        if (OpenTabs != null)
        {
            for (var i = 0; i < OpenTabs.Count; i++)
            {
                if (OpenTabs[i] != null)
                {
                    tabs.Add(OpenTabs[i].Clone());
                }
            }
        }

        return new SessionRecoveryEntry
        {
            SessionId = SessionId,
            ProjectKey = ProjectKey,
            ProjectId = ProjectId,
            ProjectName = ProjectName,
            ProjectRootPath = ProjectRootPath,
            OpenLoadPaths = OpenLoadPaths != null ? new List<string>(OpenLoadPaths) : new List<string>(),
            IsLazyMode = IsLazyMode,
            SessionOrder = SessionOrder,
            IsActive = IsActive,
            ActiveActivity = Enum.IsDefined(ActiveActivity) ? ActiveActivity : WorkspaceActivityKind.Inspection,
            SelectedLeftTab = Enum.IsDefined(SelectedLeftTab) ? SelectedLeftTab : WorkspaceLeftTab.AssetList,
            SelectedRightTab = Enum.IsDefined(SelectedRightTab) ? SelectedRightTab : WorkspaceRightTab.Preview,
            ActiveSearchQuery = ActiveSearchQuery,
            ActiveTabId = ActiveTabId,
            OpenTabs = tabs,
            CreatedUtc = CreatedUtc,
            LastActivatedUtc = LastActivatedUtc,
            UncommittedEdits = UncommittedEdits?.Clone() ?? new UncommittedEditsSummary()
        };
    }
}

public sealed class MultiSessionRecoverySnapshot
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public DateTime CapturedUtc { get; set; } = DateTime.UtcNow;
    public string ActiveSessionId { get; set; } = string.Empty;
    public bool IsCleanShutdown { get; set; }
    public List<SessionRecoveryEntry> Sessions { get; set; } = new();

    [JsonIgnore]
    public bool HasMeaningfulData => Sessions != null && Sessions.Count > 0;

    [JsonIgnore]
    public bool IsFutureSchemaVersion => SchemaVersion > CurrentSchemaVersion;

    public bool HasCompatibleSchemaVersion() => SchemaVersion <= CurrentSchemaVersion;

    public MultiSessionRecoverySnapshot Normalize()
    {
        var normalizedSessions = new List<SessionRecoveryEntry>(Sessions?.Count ?? 0);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        if (Sessions != null)
        {
            for (var i = 0; i < Sessions.Count; i++)
            {
                var raw = Sessions[i];
                if (raw == null) continue;
                var clean = raw.Normalize();
                if (!seenIds.Add(clean.SessionId))
                {
                    clean.SessionId = Guid.NewGuid().ToString("N");
                    seenIds.Add(clean.SessionId);
                }

                normalizedSessions.Add(clean);
            }
        }

        normalizedSessions.Sort(static (left, right) => left.SessionOrder.CompareTo(right.SessionOrder));
        for (var i = 0; i < normalizedSessions.Count; i++)
        {
            normalizedSessions[i].SessionOrder = i;
        }

        var desiredActiveId = (ActiveSessionId ?? string.Empty).Trim();
        var activeIndex = -1;
        if (!string.IsNullOrEmpty(desiredActiveId))
        {
            for (var i = 0; i < normalizedSessions.Count; i++)
            {
                if (string.Equals(normalizedSessions[i].SessionId, desiredActiveId, StringComparison.Ordinal))
                {
                    activeIndex = i;
                    break;
                }
            }
        }

        if (activeIndex < 0)
        {
            for (var i = 0; i < normalizedSessions.Count; i++)
            {
                if (normalizedSessions[i].IsActive)
                {
                    activeIndex = i;
                    break;
                }
            }
        }

        if (activeIndex < 0 && normalizedSessions.Count > 0)
        {
            activeIndex = 0;
        }

        for (var i = 0; i < normalizedSessions.Count; i++)
        {
            normalizedSessions[i].IsActive = i == activeIndex;
        }

        var normalizedSchemaVersion = SchemaVersion > 0 ? SchemaVersion : CurrentSchemaVersion;
        if (normalizedSchemaVersion > CurrentSchemaVersion)
        {
            Logger.Warning($"Multi-session recovery snapshot uses unsupported future schemaVersion {normalizedSchemaVersion} (max supported {CurrentSchemaVersion}).");
        }

        return new MultiSessionRecoverySnapshot
        {
            SchemaVersion = normalizedSchemaVersion,
            CapturedUtc = WorkspaceTabContext.NormalizeUtc(CapturedUtc, DateTime.UtcNow),
            ActiveSessionId = activeIndex >= 0 ? normalizedSessions[activeIndex].SessionId : string.Empty,
            IsCleanShutdown = IsCleanShutdown,
            Sessions = normalizedSessions
        };
    }

    public MultiSessionRecoverySnapshot Clone()
    {
        var clonedSessions = new List<SessionRecoveryEntry>(Sessions?.Count ?? 0);
        if (Sessions != null)
        {
            for (var i = 0; i < Sessions.Count; i++)
            {
                if (Sessions[i] != null)
                {
                    clonedSessions.Add(Sessions[i].Clone());
                }
            }
        }

        return new MultiSessionRecoverySnapshot
        {
            SchemaVersion = SchemaVersion,
            CapturedUtc = CapturedUtc,
            ActiveSessionId = ActiveSessionId,
            IsCleanShutdown = IsCleanShutdown,
            Sessions = clonedSessions
        };
    }
}
