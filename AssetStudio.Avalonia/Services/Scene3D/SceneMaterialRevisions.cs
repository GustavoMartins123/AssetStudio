#nullable enable
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace AssetStudio.Avalonia.Services.Scene3D;

// The UI schedules revisions. Workers only validate them. Reusing an item index
// after a removal (or reverting to a previous material) must not revive an old upload.
internal sealed class SceneMaterialRevisions
{
    private readonly record struct Entry(
        int SessionTextures, MaterialLivePreviewOverride? Material,
        Scene3DFallbackMaterialTextureSignature Maps, long Revision, int? PendingGeneration);
    private readonly ConcurrentDictionary<int, Entry> _pending = new();
    private long _nextRevision;
    // Only the UI thread enumerates keys. Never snapshot a concurrent dictionary per frame.
    private readonly HashSet<int> _scheduled = new();
    public HashSet<int>.Enumerator GetEnumerator() => _scheduled.GetEnumerator();

    public bool IsEmpty => _scheduled.Count == 0;
    public int[] SnapshotKeys() => _scheduled.ToArray();

    public bool TrySchedule(int key, int signature, out long revision,
        MaterialLivePreviewOverride? material = null, Scene3DFallbackMaterialTextureSignature maps = default,
        int generation = 0)
    {
        if (_pending.TryGetValue(key, out var current) && current.SessionTextures == signature
            && ReferenceEquals(current.Material, material) && current.Maps == maps
            && (current.PendingGeneration == null || current.PendingGeneration == generation))
        {
            revision = current.Revision;
            return false;
        }

        _scheduled.Add(key);
        revision = ++_nextRevision;
        _pending[key] = new Entry(signature, material, maps, revision, generation);
        return true;
    }

    // A canceled transition may resume the same worker without clearing its scene.
    // Only unconfirmed work needs resubmission for that generation.
    public bool TryConfirm(int key, long revision)
    {
        if (!_pending.TryGetValue(key, out var current) || current.Revision != revision
            || current.PendingGeneration == null) return false;
        _pending[key] = current with { PendingGeneration = null };
        return true;
    }

    public bool IsCurrent(int key, long revision) =>
        _pending.TryGetValue(key, out var current) && current.Revision == revision;

    public bool ContainsKey(int key) => _pending.ContainsKey(key);
    public void Remove(int key)
    {
        _scheduled.Remove(key);
        _pending.TryRemove(key, out _);
    }

    public void Clear()
    {
        _scheduled.Clear();
        _pending.Clear();
    }
}
