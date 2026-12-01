#nullable enable
using System;
using System.Collections.Generic;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;

namespace AssetStudio.Avalonia.Services;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Quaternion = System.Numerics.Quaternion;
using Vector3 = System.Numerics.Vector3;

public readonly record struct Scene3DEditKey(string FileName, long PathId)
{
    public static Scene3DEditKey Create(string? sourceFileName, long pathId)
    {
        var trimmed = (sourceFileName ?? string.Empty).Trim();
        int lastSlash = trimmed.LastIndexOfAny(new[] { '/', '\\' });
        var fileName = lastSlash >= 0 ? trimmed[(lastSlash + 1)..] : trimmed;
        return new Scene3DEditKey(fileName.ToLowerInvariant(), pathId);
    }
}

public sealed record Scene3DTransformEditState(
    Vector3 LocalPosition,
    Quaternion LocalRotation,
    Vector3 LocalScale,
    bool IsActive,
    int Layer)
{
    private const float CompareEpsilon = 1e-5f;

    public bool IsEquivalentTo(Scene3DTransformEditState other) =>
        PositionEquals(other) && RotationEquals(other) && ScaleEquals(other)
        && IsActive == other.IsActive && Layer == other.Layer;

    public bool PositionEquals(Scene3DTransformEditState other) => NearEqual(LocalPosition, other.LocalPosition);

    public bool RotationEquals(Scene3DTransformEditState other) =>
        MathF.Abs(Quaternion.Dot(NormalizeSafe(LocalRotation), NormalizeSafe(other.LocalRotation))) >= 1f - CompareEpsilon;

    public bool ScaleEquals(Scene3DTransformEditState other) => NearEqual(LocalScale, other.LocalScale);

    internal static Quaternion NormalizeSafe(Quaternion q)
    {
        if (!float.IsFinite(q.X) || !float.IsFinite(q.Y) || !float.IsFinite(q.Z) || !float.IsFinite(q.W) || q.LengthSquared() < 1e-12f)
        {
            return Quaternion.Identity;
        }

        return Quaternion.Normalize(q);
    }

    private static bool NearEqual(Vector3 a, Vector3 b) =>
        MathF.Abs(a.X - b.X) <= CompareEpsilon
        && MathF.Abs(a.Y - b.Y) <= CompareEpsilon
        && MathF.Abs(a.Z - b.Z) <= CompareEpsilon;
}

public abstract class Scene3DSessionEditEntry
{
    protected Scene3DSessionEditEntry(Scene3DEditKey key)
    {
        Key = key;
    }

    public Scene3DEditKey Key { get; }

    public abstract string DisplayName { get; }

    public abstract bool IsModified { get; }

    public bool HasQueuedState { get; private set; }

    public bool IsQueued => HasQueuedState && CurrentMatchesQueued();

    public bool IsPending => HasQueuedState ? !CurrentMatchesQueued() : IsModified;

    public List<string> QueuedBatchItemIds { get; } = new();

    internal void MarkQueued()
    {
        CaptureQueuedState();
        HasQueuedState = true;
    }

    protected abstract bool CurrentMatchesQueued();

    protected abstract void CaptureQueuedState();
}

public sealed class Scene3DTransformSessionEdit : Scene3DSessionEditEntry
{
    private Scene3DTransformEditState? _queued;

    internal Scene3DTransformSessionEdit(
        Scene3DEditKey key,
        string objectName,
        string sourceFileName,
        long gameObjectPathId,
        long transformPathId,
        string sourcePath,
        string? serializedEntryName,
        Matrix4x4 parentWorldMatrixLH,
        Scene3DTransformEditState initial)
        : base(key)
    {
        ObjectName = objectName;
        SourceFileName = sourceFileName;
        GameObjectPathId = gameObjectPathId;
        TransformPathId = transformPathId;
        SourcePath = sourcePath;
        SerializedEntryName = serializedEntryName;
        ParentWorldMatrixLH = parentWorldMatrixLH;
        Initial = initial;
        Current = initial;
    }

    public string ObjectName { get; }

    public override string DisplayName => ObjectName;

    public string SourceFileName { get; }

    public long GameObjectPathId { get; }

    public long TransformPathId { get; }

    public string SourcePath { get; }

    public string? SerializedEntryName { get; }

    public Matrix4x4 ParentWorldMatrixLH { get; }

    public Scene3DTransformEditState Initial { get; }

    public Scene3DTransformEditState Current { get; internal set; }

    public override bool IsModified => BuildTransformSpec() != null || BuildGameObjectSpec() != null;

    protected override bool CurrentMatchesQueued() => _queued != null && Current.IsEquivalentTo(_queued);

    protected override void CaptureQueuedState() => _queued = Current;

    public TransformEditSpec? BuildTransformSpec()
    {
        if (TransformPathId == 0)
        {
            return null;
        }

        var cur = Current;
        AssetStudio.Vector3? position = cur.PositionEquals(Initial)
            ? null
            : new AssetStudio.Vector3(cur.LocalPosition.X, cur.LocalPosition.Y, cur.LocalPosition.Z);
        var rot = Scene3DTransformEditState.NormalizeSafe(cur.LocalRotation);
        AssetStudio.Quaternion? rotation = cur.RotationEquals(Initial)
            ? null
            : new AssetStudio.Quaternion(rot.X, rot.Y, rot.Z, rot.W);
        AssetStudio.Vector3? scale = cur.ScaleEquals(Initial)
            ? null
            : new AssetStudio.Vector3(cur.LocalScale.X, cur.LocalScale.Y, cur.LocalScale.Z);

        if (!position.HasValue && !rotation.HasValue && !scale.HasValue)
        {
            return null;
        }

        return new TransformEditSpec
        {
            LocalPosition = position,
            LocalRotation = rotation,
            LocalScale = scale
        };
    }

    public GameObjectEditSpec? BuildGameObjectSpec()
    {
        if (GameObjectPathId == 0)
        {
            return null;
        }

        bool? isActive = Current.IsActive != Initial.IsActive ? Current.IsActive : null;
        int? layer = Current.Layer != Initial.Layer ? Current.Layer : null;
        if (!isActive.HasValue && !layer.HasValue)
        {
            return null;
        }

        return new GameObjectEditSpec
        {
            IsActive = isActive,
            Layer = layer
        };
    }

    public Matrix4x4 ComputeWorldMatrixRH()
    {
        var local = Scene3DGizmoMath.BuildUnityLocalMatrixLH(Current.LocalPosition, Current.LocalRotation, Current.LocalScale);
        return Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(local * ParentWorldMatrixLH);
    }
}

public sealed record Scene3DMaterialEditState(
    MaterialEditSpec? Spec,
    IReadOnlyList<MaterialPendingLocalTextureEdit> LocalTextureEdits,
    MaterialLivePreviewOverride? LiveOverride)
{
    public static readonly Scene3DMaterialEditState Empty = new(null, Array.Empty<MaterialPendingLocalTextureEdit>(), null);

    public bool IsEmpty => Spec == null && LocalTextureEdits.Count == 0;

    public bool IsEquivalentTo(Scene3DMaterialEditState other)
        => SpecEquals(Spec, other.Spec) && Scene3DEditComparison.ListEquals(LocalTextureEdits, other.LocalTextureEdits);

    private static bool SpecEquals(MaterialEditSpec? a, MaterialEditSpec? b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (a == null || b == null)
        {
            return false;
        }

        return Scene3DEditComparison.DictionaryEquals(a.Colors, b.Colors)
            && Scene3DEditComparison.DictionaryEquals(a.Floats, b.Floats)
            && Scene3DEditComparison.DictionaryEquals(a.Ints, b.Ints)
            && Scene3DEditComparison.ListEquals(a.Textures, b.Textures)
            && Scene3DEditComparison.ListEquals(a.RemoveProperties, b.RemoveProperties)
            && a.ShaderPPtr == b.ShaderPPtr
            && a.CustomRenderQueue == b.CustomRenderQueue
            && a.EnableInstancingVariants == b.EnableInstancingVariants
            && a.DoubleSidedGI == b.DoubleSidedGI
            && Scene3DEditComparison.ListEquals(a.AddValidKeywords, b.AddValidKeywords)
            && Scene3DEditComparison.ListEquals(a.RemoveValidKeywords, b.RemoveValidKeywords);
    }
}

public static class Scene3DEditComparison
{
    public static bool DictionaryEquals<TValue>(IReadOnlyDictionary<string, TValue>? a, IReadOnlyDictionary<string, TValue>? b)
    {
        int countA = a?.Count ?? 0;
        int countB = b?.Count ?? 0;
        if (countA != countB)
        {
            return false;
        }

        if (countA == 0)
        {
            return true;
        }

        var comparer = EqualityComparer<TValue>.Default;
        foreach (var kvp in a!)
        {
            if (!b!.TryGetValue(kvp.Key, out var other) || !comparer.Equals(kvp.Value, other))
            {
                return false;
            }
        }

        return true;
    }

    public static bool ListEquals<T>(IReadOnlyList<T>? a, IReadOnlyList<T>? b)
    {
        int countA = a?.Count ?? 0;
        int countB = b?.Count ?? 0;
        if (countA != countB)
        {
            return false;
        }

        var comparer = EqualityComparer<T>.Default;
        for (int i = 0; i < countA; i++)
        {
            if (!comparer.Equals(a![i], b![i]))
            {
                return false;
            }
        }

        return true;
    }
}

public sealed class Scene3DMaterialSessionEdit : Scene3DSessionEditEntry
{
    private Scene3DMaterialEditState? _queued;

    internal Scene3DMaterialSessionEdit(
        Scene3DEditKey key,
        string displayName,
        long materialPathId,
        string sourcePath,
        string? serializedEntryName,
        AssetItem item,
        Material? material)
        : base(key)
    {
        MaterialDisplayName = displayName;
        MaterialPathId = materialPathId;
        SourcePath = sourcePath;
        SerializedEntryName = serializedEntryName;
        Item = item;
        Material = material;
    }

    public string MaterialDisplayName { get; }

    public override string DisplayName => MaterialDisplayName;

    public long MaterialPathId { get; }

    public string SourcePath { get; }

    public string? SerializedEntryName { get; }

    public AssetItem Item { get; }

    public Material? Material { get; }

    public Scene3DMaterialEditState Current { get; internal set; } = Scene3DMaterialEditState.Empty;

    public override bool IsModified => !Current.IsEmpty;

    protected override bool CurrentMatchesQueued() => _queued != null && Current.IsEquivalentTo(_queued);

    protected override void CaptureQueuedState() => _queued = Current;
}

public enum Scene3DAssetEditKind
{
    Texture2D = 0,
    Mesh = 1,
    MonoBehaviour = 2
}

public abstract record Scene3DAssetEditState
{
    public abstract bool IsEmpty { get; }

    public abstract bool IsEquivalentTo(Scene3DAssetEditState other);
}

public sealed record Scene3DTextureEditState(
    string? ReplacementFilePath,
    int Width,
    int Height,
    byte[]? ThumbnailPng,
    bool GenerateMipmaps) : Scene3DAssetEditState
{
    public static readonly Scene3DTextureEditState Empty = new(null, 0, 0, null, true);

    public override bool IsEmpty => string.IsNullOrWhiteSpace(ReplacementFilePath);

    public override bool IsEquivalentTo(Scene3DAssetEditState other)
    {
        if (other is not Scene3DTextureEditState t)
        {
            return false;
        }

        if (IsEmpty || t.IsEmpty)
        {
            return IsEmpty == t.IsEmpty;
        }

        return string.Equals(ReplacementFilePath, t.ReplacementFilePath, StringComparison.OrdinalIgnoreCase)
            && GenerateMipmaps == t.GenerateMipmaps;
    }
}

public sealed record Scene3DMeshEditState(
    string? ReplacementFilePath,
    MeshReplacementSpec? Spec) : Scene3DAssetEditState
{
    public static readonly Scene3DMeshEditState Empty = new(null, null);

    public override bool IsEmpty => Spec == null;

    public override bool IsEquivalentTo(Scene3DAssetEditState other)
    {
        if (other is not Scene3DMeshEditState m)
        {
            return false;
        }

        if (IsEmpty || m.IsEmpty)
        {
            return IsEmpty == m.IsEmpty;
        }

        return ReferenceEquals(Spec, m.Spec)
            && string.Equals(ReplacementFilePath, m.ReplacementFilePath, StringComparison.OrdinalIgnoreCase);
    }
}

public sealed record Scene3DMonoBehaviourEditState(
    IReadOnlyList<MonoBehaviourFieldPatch> Patches) : Scene3DAssetEditState
{
    public static readonly Scene3DMonoBehaviourEditState Empty = new(Array.Empty<MonoBehaviourFieldPatch>());

    public override bool IsEmpty => Patches.Count == 0;

    public override bool IsEquivalentTo(Scene3DAssetEditState other)
        => other is Scene3DMonoBehaviourEditState mb && Scene3DEditComparison.ListEquals(Patches, mb.Patches);
}

public sealed class Scene3DAssetSessionEdit : Scene3DSessionEditEntry
{
    private Scene3DAssetEditState? _queued;

    internal Scene3DAssetSessionEdit(
        Scene3DEditKey key,
        Scene3DAssetEditKind kind,
        string displayName,
        long pathId,
        string sourcePath,
        string? serializedEntryName,
        AssetItem item,
        object? context)
        : base(key)
    {
        Kind = kind;
        AssetDisplayName = displayName;
        PathId = pathId;
        SourcePath = sourcePath;
        SerializedEntryName = serializedEntryName;
        Item = item;
        Context = context;
        Current = kind switch
        {
            Scene3DAssetEditKind.Texture2D => Scene3DTextureEditState.Empty,
            Scene3DAssetEditKind.Mesh => Scene3DMeshEditState.Empty,
            _ => Scene3DMonoBehaviourEditState.Empty
        };
    }

    public Scene3DAssetEditKind Kind { get; }

    public string AssetDisplayName { get; }

    public override string DisplayName => AssetDisplayName;

    public long PathId { get; }

    public string SourcePath { get; }

    public string? SerializedEntryName { get; }

    public AssetItem Item { get; }

    public object? Context { get; }

    public Scene3DAssetEditState Current { get; internal set; }

    public override bool IsModified => !Current.IsEmpty;

    protected override bool CurrentMatchesQueued() => _queued != null && Current.IsEquivalentTo(_queued);

    protected override void CaptureQueuedState() => _queued = Current;
}

public sealed class Scene3DSessionEditStore
{
    public const long MergeWindowMilliseconds = 800;

    private readonly Dictionary<Scene3DEditKey, Scene3DTransformSessionEdit> _transforms = new();
    private readonly Dictionary<Scene3DEditKey, Scene3DMaterialSessionEdit> _materials = new();
    private readonly Dictionary<(Scene3DAssetEditKind Kind, Scene3DEditKey Key), Scene3DAssetSessionEdit> _assets = new();
    private readonly Func<long> _clockMilliseconds;

    public Scene3DSessionEditStore(int historyCapacity = UndoRedoHistory.DefaultCapacity, Func<long>? clockMilliseconds = null)
    {
        History = new UndoRedoHistory(historyCapacity);
        _clockMilliseconds = clockMilliseconds ?? (() => Environment.TickCount64);
        History.Changed += () => Changed?.Invoke();
    }

    public event Action? Changed;

    public event Action<Scene3DTransformSessionEdit, bool>? TransformStateApplied;

    public event Action<Scene3DMaterialSessionEdit, bool>? MaterialStateApplied;

    public event Action<Scene3DAssetSessionEdit, bool>? AssetStateApplied;

    public UndoRedoHistory History { get; }

    public IReadOnlyCollection<Scene3DTransformSessionEdit> Transforms => _transforms.Values;

    public IReadOnlyCollection<Scene3DMaterialSessionEdit> Materials => _materials.Values;

    public IReadOnlyCollection<Scene3DAssetSessionEdit> Assets => _assets.Values;

    public IEnumerable<Scene3DSessionEditEntry> AllEntries
    {
        get
        {
            foreach (var edit in _transforms.Values) yield return edit;
            foreach (var edit in _materials.Values) yield return edit;
            foreach (var edit in _assets.Values) yield return edit;
        }
    }

    public int PendingCount
    {
        get
        {
            int count = 0;
            foreach (var entry in AllEntries)
            {
                if (entry.IsPending) count++;
            }
            return count;
        }
    }

    public int QueuedCount
    {
        get
        {
            int count = 0;
            foreach (var entry in AllEntries)
            {
                if (entry.IsQueued) count++;
            }
            return count;
        }
    }

    public bool HasPendingEdits => PendingCount > 0;

    public bool TryGetTransform(Scene3DEditKey key, out Scene3DTransformSessionEdit edit)
        => _transforms.TryGetValue(key, out edit!);

    public bool TryGetMaterial(Scene3DEditKey key, out Scene3DMaterialSessionEdit edit)
        => _materials.TryGetValue(key, out edit!);

    public bool TryGetAsset(Scene3DAssetEditKind kind, Scene3DEditKey key, out Scene3DAssetSessionEdit edit)
        => _assets.TryGetValue((kind, key), out edit!);

    public Scene3DTransformSessionEdit GetOrAddTransform(
        string objectName,
        string sourceFileName,
        long gameObjectPathId,
        long transformPathId,
        string sourcePath,
        string? serializedEntryName,
        Matrix4x4 parentWorldMatrixLH,
        Scene3DTransformEditState initial)
    {
        var key = Scene3DEditKey.Create(sourceFileName, gameObjectPathId);
        if (!_transforms.TryGetValue(key, out var edit))
        {
            edit = new Scene3DTransformSessionEdit(
                key,
                objectName,
                sourceFileName,
                gameObjectPathId,
                transformPathId,
                sourcePath,
                serializedEntryName,
                parentWorldMatrixLH,
                initial);
            _transforms[key] = edit;
        }

        return edit;
    }

    public Scene3DMaterialSessionEdit GetOrAddMaterial(
        string displayName,
        string? serializedEntryName,
        long materialPathId,
        string sourcePath,
        AssetItem item,
        Material? material)
    {
        var key = Scene3DEditKey.Create(serializedEntryName, materialPathId);
        if (!_materials.TryGetValue(key, out var edit))
        {
            edit = new Scene3DMaterialSessionEdit(
                key,
                displayName,
                materialPathId,
                sourcePath,
                serializedEntryName,
                item,
                material);
            _materials[key] = edit;
        }

        return edit;
    }

    public Scene3DAssetSessionEdit GetOrAddAsset(
        Scene3DAssetEditKind kind,
        string displayName,
        string? keyFileName,
        long pathId,
        string sourcePath,
        string? serializedEntryName,
        AssetItem item,
        object? context = null)
    {
        var key = Scene3DEditKey.Create(keyFileName, pathId);
        if (!_assets.TryGetValue((kind, key), out var edit))
        {
            edit = new Scene3DAssetSessionEdit(
                key,
                kind,
                displayName,
                pathId,
                sourcePath,
                serializedEntryName,
                item,
                context);
            _assets[(kind, key)] = edit;
        }

        return edit;
    }

    public bool CommitTransformState(Scene3DTransformSessionEdit edit, Scene3DTransformEditState next)
    {
        ArgumentNullException.ThrowIfNull(edit);
        ArgumentNullException.ThrowIfNull(next);
        if (History.IsApplying)
        {
            return false;
        }

        var before = edit.Current;
        if (before.IsEquivalentTo(next))
        {
            return false;
        }

        ApplyTransformState(edit, next, fromHistory: false);
        History.Record(new StateEdit<Scene3DTransformSessionEdit, Scene3DTransformEditState>(
            this, edit, before, next, _clockMilliseconds(), $"Transform '{edit.ObjectName}'", (e, s) => ApplyTransformState(e, s, fromHistory: true)));
        return true;
    }

    public bool CommitMaterialState(Scene3DMaterialSessionEdit edit, Scene3DMaterialEditState next)
    {
        ArgumentNullException.ThrowIfNull(edit);
        ArgumentNullException.ThrowIfNull(next);
        if (History.IsApplying)
        {
            return false;
        }

        var before = edit.Current;
        if (before.IsEquivalentTo(next))
        {
            if (!ReferenceEquals(before.LiveOverride, next.LiveOverride) && !next.IsEmpty)
            {
                var refreshed = before with { LiveOverride = next.LiveOverride };
                RefreshMaterialPreviewInHistory(edit, refreshed);
                ApplyMaterialState(edit, refreshed, fromHistory: false);
            }
            return false;
        }

        ApplyMaterialState(edit, next, fromHistory: false);
        History.Record(new StateEdit<Scene3DMaterialSessionEdit, Scene3DMaterialEditState>(
            this, edit, before, next, _clockMilliseconds(), $"Material '{edit.MaterialDisplayName}'", (e, s) => ApplyMaterialState(e, s, fromHistory: true)));
        return true;
    }

    public bool CommitAssetState(Scene3DAssetSessionEdit edit, Scene3DAssetEditState next)
    {
        ArgumentNullException.ThrowIfNull(edit);
        ArgumentNullException.ThrowIfNull(next);
        if (History.IsApplying)
        {
            return false;
        }

        var before = edit.Current;
        if (before.IsEquivalentTo(next))
        {
            return false;
        }

        ApplyAssetState(edit, next, fromHistory: false);
        History.Record(new StateEdit<Scene3DAssetSessionEdit, Scene3DAssetEditState>(
            this, edit, before, next, _clockMilliseconds(), $"{edit.Kind} '{edit.AssetDisplayName}'", (e, s) => ApplyAssetState(e, s, fromHistory: true)));
        return true;
    }

    public void BreakUndoMerge() => History.BreakMerge();

    public void MarkQueued(Scene3DSessionEditEntry entry, IEnumerable<string> batchItemIds)
    {
        ArgumentNullException.ThrowIfNull(entry);
        entry.QueuedBatchItemIds.Clear();
        if (batchItemIds != null)
        {
            entry.QueuedBatchItemIds.AddRange(batchItemIds);
        }

        entry.MarkQueued();
    }

    public void CompleteQueueRound()
    {
        History.Clear();
        Changed?.Invoke();
    }

    public void RemoveTransform(Scene3DTransformSessionEdit edit)
    {
        if (edit == null || !_transforms.Remove(edit.Key))
        {
            return;
        }

        RemoveHistoryFor(edit);
    }

    public void RemoveMaterial(Scene3DMaterialSessionEdit edit)
    {
        if (edit == null || !_materials.Remove(edit.Key))
        {
            return;
        }

        RemoveHistoryFor(edit);
    }

    public void RemoveAsset(Scene3DAssetSessionEdit edit)
    {
        if (edit == null || !_assets.Remove((edit.Kind, edit.Key)))
        {
            return;
        }

        RemoveHistoryFor(edit);
    }

    public void Clear()
    {
        bool hadEntries = _transforms.Count > 0 || _materials.Count > 0 || _assets.Count > 0;
        _transforms.Clear();
        _materials.Clear();
        _assets.Clear();
        History.Clear();
        if (hadEntries)
        {
            Changed?.Invoke();
        }
    }

    public void ClearHistoryFor(Scene3DSessionEditEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        RemoveHistoryFor(entry);
    }

    private void RemoveHistoryFor(Scene3DSessionEditEntry entry)
    {
        History.RemoveWhere(e => e is IStateEdit s && ReferenceEquals(s.Target, entry));
        Changed?.Invoke();
    }

    private void RefreshMaterialPreviewInHistory(Scene3DMaterialSessionEdit edit, Scene3DMaterialEditState refreshed)
    {
        History.ForEach(e =>
        {
            if (e is StateEdit<Scene3DMaterialSessionEdit, Scene3DMaterialEditState> m && ReferenceEquals(m.Target, edit))
            {
                m.ReplaceEquivalent(refreshed, static (a, b) => a.IsEquivalentTo(b));
            }
        });
    }

    private void ApplyTransformState(Scene3DTransformSessionEdit edit, Scene3DTransformEditState state, bool fromHistory)
    {
        edit.Current = state;
        TransformStateApplied?.Invoke(edit, fromHistory);
        Changed?.Invoke();
    }

    private void ApplyMaterialState(Scene3DMaterialSessionEdit edit, Scene3DMaterialEditState state, bool fromHistory)
    {
        edit.Current = state;
        MaterialStateApplied?.Invoke(edit, fromHistory);
        Changed?.Invoke();
    }

    private void ApplyAssetState(Scene3DAssetSessionEdit edit, Scene3DAssetEditState state, bool fromHistory)
    {
        edit.Current = state;
        AssetStateApplied?.Invoke(edit, fromHistory);
        Changed?.Invoke();
    }

    private interface IStateEdit
    {
        Scene3DSessionEditEntry Target { get; }
    }

    private sealed class StateEdit<TEntry, TState> : IUndoableEdit, IStateEdit
        where TEntry : Scene3DSessionEditEntry
        where TState : class
    {
        private readonly Action<TEntry, TState> _apply;
        private TState _before;
        private TState _after;
        private long _lastUpdateMs;

        public StateEdit(
            Scene3DSessionEditStore store,
            TEntry target,
            TState before,
            TState after,
            long timestampMs,
            string description,
            Action<TEntry, TState> apply)
        {
            Target = target;
            _before = before;
            _after = after;
            _lastUpdateMs = timestampMs;
            Description = description;
            _apply = apply;
        }

        public TEntry Target { get; }

        Scene3DSessionEditEntry IStateEdit.Target => Target;

        public string Description { get; }

        public void Undo() => _apply(Target, _before);

        public void Redo() => _apply(Target, _after);

        public void ReplaceEquivalent(TState refreshed, Func<TState, TState, bool> equivalent)
        {
            if (equivalent(_before, refreshed))
            {
                _before = refreshed;
            }

            if (equivalent(_after, refreshed))
            {
                _after = refreshed;
            }
        }

        public bool TryMerge(IUndoableEdit next)
        {
            if (next is not StateEdit<TEntry, TState> other
                || !ReferenceEquals(other.Target, Target)
                || other._lastUpdateMs - _lastUpdateMs > MergeWindowMilliseconds)
            {
                return false;
            }

            _after = other._after;
            _lastUpdateMs = other._lastUpdateMs;
            return true;
        }
    }
}
