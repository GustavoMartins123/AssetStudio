#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;

namespace AssetStudio.Avalonia.Services.Viewport;

internal readonly struct PendingScene3DMeshUpload
{
    public PendingScene3DMeshUpload(int loadId, int meshIndex, Scene3DMeshGeometryPayload payload)
    {
        LoadId = loadId;
        MeshIndex = meshIndex;
        Payload = payload;
    }

    public int LoadId { get; }
    public int MeshIndex { get; }
    public Scene3DMeshGeometryPayload Payload { get; }
}

internal readonly struct PendingScene3DTextureUpload
{
    public PendingScene3DTextureUpload(
        int loadId,
        int textureIndex,
        byte[] rgba,
        int width,
        int height,
        bool preserveAlpha,
        ShaderPreviewTexture? highPrecisionTexture = null)
    {
        LoadId = loadId;
        TextureIndex = textureIndex;
        Rgba = rgba;
        Width = width;
        Height = height;
        PreserveAlpha = preserveAlpha;
        HighPrecisionTexture = highPrecisionTexture;
    }

    public int LoadId { get; }
    public int TextureIndex { get; }
    public byte[] Rgba { get; }
    public int Width { get; }
    public int Height { get; }
    public bool PreserveAlpha { get; }
    public ShaderPreviewTexture? HighPrecisionTexture { get; }
}

/// <summary>Bounded to one viewport. Producers publish under SyncRoot. The GL thread
/// exchanges lists instead of copying payload references and returns the drained lists
/// by clearing the batch after upload. A reset never mutates a batch held by GL.</summary>
internal sealed class SceneUploadQueue
{
    internal readonly object SyncRoot = new();
    private int _generation;
    private long _meshBytes;
    private long _textureBytes;
    private volatile bool _hasMeshes;
    private volatile MeshPreviewControl.PreparedUniqueMeshCpu[]? _full;
    private List<PendingScene3DMeshUpload> _meshes = new(), _spareMeshes = new();
    private List<PendingScene3DTextureUpload> _textures = new(), _spareTextures = new();
    private bool _resetMeshes, _resetTextures;

    internal int Generation => Volatile.Read(ref _generation);
    internal long PendingBytes => Interlocked.Read(ref _meshBytes);
    internal long PendingMeshBytes => Interlocked.Read(ref _meshBytes);
    internal long PendingTextureBytes => Interlocked.Read(ref _textureBytes);
    internal long TotalPendingBytes => Interlocked.Read(ref _meshBytes) + Interlocked.Read(ref _textureBytes);
    internal int MeshCount => _meshes.Count;
    internal int TextureCount => _textures.Count;
    internal bool HasMeshes => _hasMeshes;
    internal bool HasFullUpload => _full != null;

    internal int BeginLocked(bool active)
    {
        int next = Interlocked.Increment(ref _generation);
        _full = null;
        _meshes.Clear();
        _textures.Clear();
        if (!active)
        {
            _meshes.TrimExcess();
            _spareMeshes.TrimExcess();
            _textures.TrimExcess();
            _spareTextures.TrimExcess();
        }
        _hasMeshes = false;
        _resetMeshes = _resetTextures = active;
        Interlocked.Exchange(ref _meshBytes, 0);
        Interlocked.Exchange(ref _textureBytes, 0);
        return next;
    }

    internal bool TryPublish(int generation, MeshPreviewControl.PreparedUniqueMeshCpu[] full, Scene3DPreviewSnapshot snapshot)
    {
        lock (SyncRoot)
        {
            if (generation != _generation) return false;
            // Clear only the references this batch consumed. A stale worker cannot release
            // the same snapshot's geometry after returning to a previous tab.
            var unique = snapshot.UniqueMeshes;
            for (int i = 0; i < full.Length; i++)
            {
                var mesh = unique[i];
                if (ReferenceEquals(mesh.PreparedGeometry?.InterleavedPosNormUv, full[i].InterleavedPosNormUv))
                    mesh.PreparedGeometry = null;
            }
            _full = full;
            return true;
        }
    }

    internal bool AddMeshesLocked(IReadOnlyList<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> batch)
    {
        long added = 0;
        int before = _meshes.Count;
        for (int i = 0; i < batch.Count; i++)
        {
            var item = batch[i];
            if (item.MeshIndex < 0 || item.Payload is not { IsValid: true }) continue;
            _meshes.Add(new PendingScene3DMeshUpload(_generation, item.MeshIndex, item.Payload));
            added += item.Payload.EstimatedCpuBytes;
        }
        if (_meshes.Count == before) return false;
        Interlocked.Add(ref _meshBytes, added);
        _hasMeshes = true;
        return true;
    }

    internal void AddInitialLocked(List<PendingScene3DMeshUpload>? initial, long bytes)
    {
        if (initial is not { Count: > 0 }) return;
        _meshes.AddRange(initial);
        Interlocked.Add(ref _meshBytes, bytes);
        _hasMeshes = true;
    }

    internal void AddTexturesLocked(IReadOnlyList<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)> batch)
    {
        long added = 0;
        for (int i = 0; i < batch.Count; i++)
        {
            var item = batch[i];
            if (item.TextureIndex >= 0 && item.Rgba is { Length: > 0 } && item.Width > 0 && item.Height > 0)
            {
                _textures.Add(new PendingScene3DTextureUpload(_generation, item.TextureIndex, item.Rgba,
                    item.Width, item.Height, item.PreserveAlpha));
                added += item.Rgba.LongLength;
            }
        }
        if (added > 0)
        {
            Interlocked.Add(ref _textureBytes, added);
        }
    }

    internal void AddHighPrecisionTexturesLocked(IReadOnlyList<(int TextureIndex, ShaderPreviewTexture Texture)> batch)
    {
        long added = 0;
        for (int i = 0; i < batch.Count; i++)
        {
            var item = batch[i];
            if (item.TextureIndex >= 0 && item.Texture is { Width: > 0, Height: > 0, Pixels.Length: > 0 })
            {
                bool preserveAlpha = item.Texture.Format is PreviewTextureFormat.Rgba16Float or PreviewTextureFormat.Rgba32Float;
                _textures.Add(new PendingScene3DTextureUpload(
                    _generation, item.TextureIndex, Array.Empty<byte>(),
                    item.Texture.Width, item.Texture.Height, preserveAlpha: preserveAlpha, highPrecisionTexture: item.Texture));
                added += item.Texture.Pixels.LongLength;
            }
        }
        if (added > 0)
        {
            Interlocked.Add(ref _textureBytes, added);
        }
    }

    internal readonly record struct Batch(
        int Generation, bool ResetMeshes, bool ResetTextures,
        MeshPreviewControl.PreparedUniqueMeshCpu[]? Full,
        List<PendingScene3DMeshUpload> Meshes, List<PendingScene3DTextureUpload> Textures)
    {
        internal void Release()
        {
            Meshes.Clear();
            Textures.Clear();
        }
    }

    internal Batch TakeLocked()
    {
        var result = new Batch(_generation, _resetMeshes, _resetTextures, _full, _meshes, _textures);
        (_meshes, _spareMeshes) = (_spareMeshes, _meshes);
        (_textures, _spareTextures) = (_spareTextures, _textures);
        _resetMeshes = _resetTextures = _hasMeshes = false;
        _full = null;
        Interlocked.Exchange(ref _meshBytes, 0);
        Interlocked.Exchange(ref _textureBytes, 0);
        return result;
    }
}
