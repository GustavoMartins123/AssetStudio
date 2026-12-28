using System.Collections.Generic;

namespace AssetStudio.Avalonia.Services.Scene3D;

internal sealed class SceneHighlightBindings
{
    private readonly Dictionary<(string File, long PathId), List<Scene3DHighlightEffectInfo>> _owners = new();
    private readonly List<(int Item, Scene3DHighlightEffectInfo Effect, bool Direct)> _bindings = new();
    private Dictionary<int, Scene3DHighlightEffectInfo>? _resolved;
    private (bool PreviewAll, int? CameraLayer)? _lastRequest;

    internal SceneHighlightBindings(IReadOnlyList<Scene3DHighlightEffectInfo> effects)
    {
        foreach (var effect in effects)
        {
            if (effect.Ignore) continue;
            foreach (var target in effect.Targets)
            {
                var key = (target.SourceFileName, target.PathId);
                if (!_owners.TryGetValue(key, out var group))
                    _owners.Add(key, group = []);
                group.Add(effect);
            }
        }
    }

    internal void Bind(Scene3DRenderItem item, IReadOnlyList<Scene3DUniqueMesh> meshes)
    {
        if (item.IsCollider || item.IsShadowsOnly ||
            !_owners.TryGetValue((item.SourceFileName, item.GameObjectPathId), out var effects)) return;
        foreach (var effect in effects)
        {
            if (effect.SubMeshMask != -1)
            {
                if ((uint)item.MeshIndex >= (uint)meshes.Count) continue;
                int submesh = meshes[item.MeshIndex].FirstSubMesh;
                if ((uint)submesh >= sizeof(int) * 8 || (effect.SubMeshMask & (1 << submesh)) == 0) continue;
            }
            bool direct = effect.Owner.PathId == item.GameObjectPathId && effect.Owner.SourceFileName == item.SourceFileName;
            _bindings.Add((item.Index, effect, direct));
        }
    }

    internal IReadOnlyDictionary<int, Scene3DHighlightEffectInfo>? Resolve(bool previewAll, int? cameraLayer)
    {
        if (_lastRequest == (previewAll, cameraLayer)) return _resolved;
        Dictionary<int, Scene3DHighlightEffectInfo>? result = null;
        foreach (var (index, effect, direct) in _bindings)
        {
            if (!previewAll && (!effect.Enabled || !effect.ActiveInHierarchy || !effect.Highlighted)) continue;
            if (effect.CamerasLayerMask == 0 || (cameraLayer is int layer && (effect.CamerasLayerMask & (1u << layer)) == 0)) continue;
            result ??= new();
            // A renderer with its own component takes precedence over a group on an ancestor.
            if (direct) result[index] = effect;
            else result.TryAdd(index, effect);
        }
        _lastRequest = (previewAll, cameraLayer);
        return _resolved = result;
    }
}
