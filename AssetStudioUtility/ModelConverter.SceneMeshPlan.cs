using System;
using System.Collections.Generic;
using System.Threading;

namespace AssetStudio;

public partial class ModelConverter
{
    private void BuildSceneHierarchy(IReadOnlyList<GameObject> rootGameObjects, bool includeInactive,
        bool discoverClips, Action<int, int, string>? progressCallback, CancellationToken cancellationToken)
    {
        var totalRoots = rootGameObjects.Count;
        for (int i = 0; i < totalRoots; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var go = rootGameObjects[i];
            if (go == null || (!includeInactive && !go.m_IsActive))
            {
                continue;
            }

            // Lazily materialized GameObjects (Lazy Mode) are not linked to their components by the
            // eager ProcessAssets pass, so link Transform / MeshFilter / Renderer components for the whole subtree.
            HydrateGameObjectHierarchy(go);

            if (discoverClips && go.m_Animator != null)
            {
                CollectAnimationClip(go.m_Animator);
            }

            var tr = go.m_Transform;
            if (tr != null)
            {
                ConvertTransformsForScene(tr, RootFrame, includeInactive, cancellationToken);
                CreateBonePathHash(tr);
            }

            if ((i & 31) == 0 || i == totalRoots - 1)
            {
                progressCallback?.Invoke(i + 1, Math.Max(1, totalRoots * 2), $"Building Transform tree ({i + 1}/{totalRoots})...");
            }
        }
    }

    private SceneMeshPlan PlanSceneMeshes(IReadOnlyList<GameObject> rootGameObjects,
        bool includeInactive, bool includeAnimations, bool discoverClips, HashSet<AnimationClip>? selectedClips,
        bool skipDisabledRenderers, SceneConversionOptions effectiveOptions, CancellationToken cancellationToken)
    {
        // Resolve materials and components in encounter order before any source mesh is decoded.
        var plan = new SceneMeshPlan();
        var visitedRenderers = new HashSet<Transform>();
        for (int i = 0; i < rootGameObjects.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var go = rootGameObjects[i];
            if (go == null || (!includeInactive && !go.m_IsActive))
            {
                continue;
            }

            var tr = go.m_Transform;
            if (tr != null)
            {
                CollectSceneRenderersAndComponents(
                    tr,
                    visitedRenderers,
                    includeInactive,
                    includeAnimations,
                    discoverClips,
                    selectedClips,
                    skipDisabledRenderers,
                    effectiveOptions,
                    plan,
                    cancellationToken);
            }
        }
        return plan;
    }

    private void ConvertSceneAnimations(IReadOnlyList<GameObject> rootGameObjects, SceneConversionOptions effectiveOptions)
    {
        foreach (var clip in effectiveOptions.SelectedClips)
            animationClipHashSet.Add(clip);
        if (avatar == null)
        {
            for (int i = 0; i < rootGameObjects.Count; i++)
            {
                var go = rootGameObjects[i];
                if (go != null)
                {
                    avatar = FindAvatar(go);
                    if (avatar != null) break;
                }
            }
        }
        ConvertAnimations();
    }

    // Slots preserve DFS order, even though workers process every use of a source mesh together.
    private sealed class SceneMeshPlan
    {
        private readonly List<ImportedMesh?> sceneMeshSlots = new();
        private readonly Dictionary<int, ImportedMorph> morphSlots = new();
        private readonly List<Mesh> meshGroupOrder = new();
        private readonly Dictionary<Mesh, List<PendingSceneRendererTask>> meshGroups = new(ReferenceEqualityComparer.Instance);

        internal int NextSlot => sceneMeshSlots.Count;

        internal void AddTerrain(ImportedMesh mesh) => sceneMeshSlots.Add(mesh);

        internal void AddRenderer(PendingSceneRendererTask task)
        {
            sceneMeshSlots.Add(null);
            var mesh = task.Mesh;
            if (!meshGroups.TryGetValue(mesh, out var list))
            {
                list = new List<PendingSceneRendererTask>(4);
                meshGroups[mesh] = list;
                meshGroupOrder.Add(mesh);
            }
            list.Add(task);
        }

        internal void ConvertMeshes(ModelConverter converter, int totalRoots, Action<int, int, string>? progressCallback,
            CancellationToken cancellationToken)
        {
            // Release only data decoded by this export, as soon as its last renderer is converted.
            int totalGroups = meshGroupOrder.Count;
            long releasedMeshBytesSinceGc = 0;
            for (int g = 0; g < totalGroups; g++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var mesh = meshGroupOrder[g];
                var tasks = meshGroups[mesh];
                bool wasProcessed = mesh.IsDataProcessed;
                mesh.EnsureProcessed();
                try
                {
                    for (int t = 0; t < tasks.Count; t++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var task = tasks[t];
                        var convertedMesh = converter.ConvertPreparedSceneRendererTask(task, out var convertedMorph);
                        sceneMeshSlots[task.SlotIndex] = convertedMesh;
                        if (convertedMorph != null)
                        {
                            morphSlots[task.SlotIndex] = convertedMorph;
                        }
                    }
                }
                finally
                {
                    if (!wasProcessed)
                    {
                        long releasedEst = mesh.EstimateProcessedByteSize();
                        if (mesh.ReleaseProcessedData())
                        {
                            releasedMeshBytesSinceGc += releasedEst;
                        }
                    }
                }

                if (converter._tempBlobStore != null && releasedMeshBytesSinceGc >= 128L * 1024 * 1024)
                {
                    releasedMeshBytesSinceGc = 0;
                    System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                    GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                }

                if (totalRoots > 0 && ((g & 7) == 0 || g == totalGroups - 1))
                {
                    int scaledDone = totalRoots + (int)Math.Ceiling((double)(g + 1) / Math.Max(1, totalGroups) * totalRoots);
                    progressCallback?.Invoke(
                        Math.Min(scaledDone, totalRoots * 2),
                        Math.Max(1, totalRoots * 2),
                        $"Converting scene meshes ({Math.Min(scaledDone - totalRoots, totalRoots)}/{totalRoots})...");
                }
            }

            if (totalGroups == 0 && totalRoots > 0)
            {
                progressCallback?.Invoke(totalRoots * 2, Math.Max(1, totalRoots * 2), $"Converting scene meshes ({totalRoots}/{totalRoots})...");
            }
        }

        internal void AppendInSceneOrder(List<ImportedMesh> meshes, List<ImportedMorph> morphs)
        {
            for (int s = 0; s < sceneMeshSlots.Count; s++)
            {
                var m = sceneMeshSlots[s];
                if (m != null)
                {
                    meshes.Add(m);
                }
                if (morphSlots.TryGetValue(s, out var morph))
                {
                    morphs.Add(morph);
                }
            }
        }
    }
}
