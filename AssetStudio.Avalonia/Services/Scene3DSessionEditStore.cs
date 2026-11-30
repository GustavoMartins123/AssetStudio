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

public sealed class Scene3DTransformSessionEdit
{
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
    {
        Key = key;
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

    public Scene3DEditKey Key { get; }

    public string ObjectName { get; }

    public string SourceFileName { get; }

    public long GameObjectPathId { get; }

    public long TransformPathId { get; }

    public string SourcePath { get; }

    public string? SerializedEntryName { get; }

    public Matrix4x4 ParentWorldMatrixLH { get; }

    public Scene3DTransformEditState Initial { get; }

    public Scene3DTransformEditState Current { get; internal set; }

    public bool IsModified => BuildTransformSpec() != null || BuildGameObjectSpec() != null;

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
        => SpecEquals(Spec, other.Spec) && ListEquals(LocalTextureEdits, other.LocalTextureEdits);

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

        return DictionaryEquals(a.Colors, b.Colors)
            && DictionaryEquals(a.Floats, b.Floats)
            && DictionaryEquals(a.Ints, b.Ints)
            && ListEquals(a.Textures, b.Textures)
            && ListEquals(a.RemoveProperties, b.RemoveProperties)
            && a.ShaderPPtr == b.ShaderPPtr
            && a.CustomRenderQueue == b.CustomRenderQueue
            && a.EnableInstancingVariants == b.EnableInstancingVariants
            && a.DoubleSidedGI == b.DoubleSidedGI
            && ListEquals(a.AddValidKeywords, b.AddValidKeywords)
            && ListEquals(a.RemoveValidKeywords, b.RemoveValidKeywords);
    }

    private static bool DictionaryEquals<TValue>(IReadOnlyDictionary<string, TValue>? a, IReadOnlyDictionary<string, TValue>? b)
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

    private static bool ListEquals<T>(IReadOnlyList<T>? a, IReadOnlyList<T>? b)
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

public sealed class Scene3DMaterialSessionEdit
{
    internal Scene3DMaterialSessionEdit(
        Scene3DEditKey key,
        string displayName,
        long materialPathId,
        string sourcePath,
        string? serializedEntryName,
        AssetItem item,
        Material? material)
    {
        Key = key;
        DisplayName = displayName;
        MaterialPathId = materialPathId;
        SourcePath = sourcePath;
        SerializedEntryName = serializedEntryName;
        Item = item;
        Material = material;
    }

    public Scene3DEditKey Key { get; }

    public string DisplayName { get; }

    public long MaterialPathId { get; }

    public string SourcePath { get; }

    public string? SerializedEntryName { get; }

    public AssetItem Item { get; }

    public Material? Material { get; }

    public Scene3DMaterialEditState Current { get; internal set; } = Scene3DMaterialEditState.Empty;

    public bool IsModified => !Current.IsEmpty;
}

public sealed class Scene3DSessionEditStore
{
    public const long MergeWindowMilliseconds = 800;

    private readonly Dictionary<Scene3DEditKey, Scene3DTransformSessionEdit> _transforms = new();
    private readonly Dictionary<Scene3DEditKey, Scene3DMaterialSessionEdit> _materials = new();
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

    public UndoRedoHistory History { get; }

    public IReadOnlyCollection<Scene3DTransformSessionEdit> Transforms => _transforms.Values;

    public IReadOnlyCollection<Scene3DMaterialSessionEdit> Materials => _materials.Values;

    public int PendingCount
    {
        get
        {
            int count = 0;
            foreach (var edit in _transforms.Values)
            {
                if (edit.IsModified) count++;
            }
            foreach (var edit in _materials.Values)
            {
                if (edit.IsModified) count++;
            }
            return count;
        }
    }

    public bool HasPendingEdits => PendingCount > 0;

    public bool TryGetTransform(Scene3DEditKey key, out Scene3DTransformSessionEdit edit)
        => _transforms.TryGetValue(key, out edit!);

    public bool TryGetMaterial(Scene3DEditKey key, out Scene3DMaterialSessionEdit edit)
        => _materials.TryGetValue(key, out edit!);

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
        History.Record(new TransformStateEdit(this, edit, before, next, _clockMilliseconds()));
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
                ApplyMaterialState(edit, before with { LiveOverride = next.LiveOverride }, fromHistory: false);
            }
            return false;
        }

        ApplyMaterialState(edit, next, fromHistory: false);
        History.Record(new MaterialStateEdit(this, edit, before, next, _clockMilliseconds()));
        return true;
    }

    public void BreakUndoMerge() => History.BreakMerge();

    public void RemoveTransform(Scene3DTransformSessionEdit edit)
    {
        if (edit == null || !_transforms.Remove(edit.Key))
        {
            return;
        }

        History.RemoveWhere(e => e is TransformStateEdit t && ReferenceEquals(t.Target, edit));
        Changed?.Invoke();
    }

    public void RemoveMaterial(Scene3DMaterialSessionEdit edit)
    {
        if (edit == null || !_materials.Remove(edit.Key))
        {
            return;
        }

        History.RemoveWhere(e => e is MaterialStateEdit m && ReferenceEquals(m.Target, edit));
        Changed?.Invoke();
    }

    public void Clear()
    {
        bool hadEntries = _transforms.Count > 0 || _materials.Count > 0;
        _transforms.Clear();
        _materials.Clear();
        History.Clear();
        if (hadEntries)
        {
            Changed?.Invoke();
        }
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

    private sealed class TransformStateEdit : IUndoableEdit
    {
        private readonly Scene3DSessionEditStore _store;
        private readonly Scene3DTransformEditState _before;
        private Scene3DTransformEditState _after;
        private long _lastUpdateMs;

        public TransformStateEdit(
            Scene3DSessionEditStore store,
            Scene3DTransformSessionEdit target,
            Scene3DTransformEditState before,
            Scene3DTransformEditState after,
            long timestampMs)
        {
            _store = store;
            Target = target;
            _before = before;
            _after = after;
            _lastUpdateMs = timestampMs;
        }

        public Scene3DTransformSessionEdit Target { get; }

        public string Description => $"Transform '{Target.ObjectName}'";

        public void Undo() => _store.ApplyTransformState(Target, _before, fromHistory: true);

        public void Redo() => _store.ApplyTransformState(Target, _after, fromHistory: true);

        public bool TryMerge(IUndoableEdit next)
        {
            if (next is not TransformStateEdit other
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

    private sealed class MaterialStateEdit : IUndoableEdit
    {
        private readonly Scene3DSessionEditStore _store;
        private readonly Scene3DMaterialEditState _before;
        private Scene3DMaterialEditState _after;
        private long _lastUpdateMs;

        public MaterialStateEdit(
            Scene3DSessionEditStore store,
            Scene3DMaterialSessionEdit target,
            Scene3DMaterialEditState before,
            Scene3DMaterialEditState after,
            long timestampMs)
        {
            _store = store;
            Target = target;
            _before = before;
            _after = after;
            _lastUpdateMs = timestampMs;
        }

        public Scene3DMaterialSessionEdit Target { get; }

        public string Description => $"Material '{Target.DisplayName}'";

        public void Undo() => _store.ApplyMaterialState(Target, _before, fromHistory: true);

        public void Redo() => _store.ApplyMaterialState(Target, _after, fromHistory: true);

        public bool TryMerge(IUndoableEdit next)
        {
            if (next is not MaterialStateEdit other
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
