using System.Collections.Generic;

namespace AssetStudio.Modding
{
    public sealed partial class SemanticGraphService
    {
        private const int MaxRendererAncestorDepth = 256;
        private const int MaxAnimatorBoneDepth = 64;

        private static GameObject? GetRendererParent(SerializedFile file, GameObject child)
        {
            var transform = ResolveTransformForGameObjectBackground(file, child);
            if (transform?.m_Father == null || transform.m_Father.IsNull)
            {
                return null;
            }

            var parent = ResolveTransformBackground(file, transform.m_Father);
            return parent == null ? null : ResolveGameObjectBackground(file, parent.m_GameObject);
        }

        private sealed class AnimationHierarchyIndex
        {
            public sealed class RendererMatches
            {
                public List<int> Skinned { get; } = new();
                public List<int> Static { get; } = new();
            }

            public int AnimatorCount { get; }
            public Dictionary<long, RendererMatches> Renderers { get; } = new();
            private readonly Dictionary<long, List<int>> _boneRenderers = new();
            private bool _bonesIndexed;

            public AnimationHierarchyIndex(
                SerializedFile file,
                AssetStudio.Object[] objects,
                List<SkinnedMeshSemanticBinding> skinned,
                List<RendererMeshSemanticBinding> meshes)
            {
                foreach (var obj in objects)
                {
                    PPtr<GameObject> owner;
                    if (obj is Animator animator)
                    {
                        AnimatorCount++;
                        owner = animator.m_GameObject;
                    }
                    else if (obj is Animation { m_Animations.Length: > 0 } animation)
                    {
                        owner = animation.m_GameObject;
                    }
                    else
                    {
                        continue;
                    }

                    if (owner == null || owner.IsNull)
                    {
                        continue;
                    }

                    if (!Renderers.ContainsKey(owner.m_PathID))
                    {
                        Renderers.Add(owner.m_PathID, new RendererMatches());
                    }

                    if (obj is Animator && skinned.Count > 0 && ResolveGameObjectBackground(file, owner) is { } gameObject)
                    {
                        var transform = ResolveTransformForGameObjectBackground(file, gameObject);
                        if (transform != null && !_boneRenderers.ContainsKey(transform.m_PathID))
                        {
                            _boneRenderers.Add(transform.m_PathID, new List<int>());
                        }
                    }
                }

                if (Renderers.Count == 0)
                {
                    return;
                }

                // Keep indices in binding order. A renderer can belong to nested animators.
                var visited = new HashSet<long>();
                for (var i = 0; i < skinned.Count; i++)
                {
                    IndexRenderer(file, skinned[i].GameObject, i, true, visited);
                }
                for (var i = 0; i < meshes.Count; i++)
                {
                    IndexRenderer(file, meshes[i].GameObject, i, false, visited);
                }
            }

            public IReadOnlyList<int> GetBoneRenderers(SerializedFile file, List<SkinnedMeshSemanticBinding> skinned, long animatorTransformId)
            {
                if (!_bonesIndexed)
                {
                    var visited = new HashSet<long>();
                    for (var i = 0; i < skinned.Count; i++)
                    {
                        var renderer = skinned[i].Renderer;
                        if (renderer.m_Bones is not { Length: > 0 } bones)
                        {
                            continue;
                        }
                        foreach (var bone in bones)
                        {
                            IndexBone(file, bone, i, visited);
                        }
                        IndexBone(file, renderer.m_RootBone, i, visited);
                    }
                    _bonesIndexed = true;
                }
                return _boneRenderers[animatorTransformId];
            }

            private void IndexRenderer(SerializedFile file, GameObject? current, int index, bool skinned, HashSet<long> visited)
            {
                visited.Clear();
                for (var depth = 0; current != null && depth < MaxRendererAncestorDepth && visited.Add(current.m_PathID); depth++)
                {
                    if (Renderers.TryGetValue(current.m_PathID, out var matches))
                    {
                        (skinned ? matches.Skinned : matches.Static).Add(index);
                    }
                    current = GetRendererParent(file, current);
                }
            }

            private void IndexBone(SerializedFile file, PPtr<Transform>? bone, int index, HashSet<long> visited)
            {
                if (bone == null || bone.IsNull)
                {
                    return;
                }

                visited.Clear();
                var current = ResolveTransformBackground(file, bone);
                for (var depth = 0; current != null && depth < MaxAnimatorBoneDepth && visited.Add(current.m_PathID); depth++)
                {
                    // A bone at the animator itself has no relative path. Several bones from
                    // the same renderer need only one entry in the animator's list.
                    if (depth > 0 && _boneRenderers.TryGetValue(current.m_PathID, out var renderers)
                        && (renderers.Count == 0 || renderers[^1] != index))
                    {
                        renderers.Add(index);
                    }

                    if (current.m_Father == null || current.m_Father.IsNull)
                    {
                        break;
                    }
                    current = ResolveTransformBackground(current.assetsFile ?? file, current.m_Father);
                }
            }
        }
    }
}
