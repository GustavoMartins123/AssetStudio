using System;
using System.Collections.Generic;
using System.Linq;
using AssetStudio.Scheduling;
using static AssetStudio.AssetsManager;

namespace AssetStudio;

internal sealed class AssetReferenceLinker(AssetsManager manager)
{
    internal void ProcessAssets(LoadContext context)
    {
        manager.LogInfo("Process Assets...", context);

        SerializedFile[] snapshot;
        lock (manager.loadLock)
        {
            if (manager.IsCanceledOrSuperseded(context))
            {
                return;
            }
            snapshot = manager.assetsFileList.ToArray();
        }

        var configuredProcessThreads = GetConfiguredThreadCount("ASSETSTUDIO_PROCESS_THREADS", DefaultReadThreadRatio);
        var processDop = GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
            WorkloadKind.CpuBound,
            WorkloadPriority.Normal,
            configuredProcessThreads);
        var processOptions = new System.Threading.Tasks.ParallelOptions
        {
            MaxDegreeOfParallelism = processDop,
            CancellationToken = context.CancellationToken
        };

        var spriteAtlasEntries = new List<KeyValuePair<KeyValuePair<Guid, long>, SpriteAtlas>>?[snapshot.Length];

        void CollectSpriteAtlasEntries(int fileIndex)
        {
            if (manager.IsCanceledOrSuperseded(context))
            {
                return;
            }

            var assetsFile = snapshot[fileIndex];
            List<KeyValuePair<KeyValuePair<Guid, long>, SpriteAtlas>>? entries = null;
            foreach (var obj in assetsFile.SnapshotObjects())
            {
                if (obj is SpriteAtlas m_SpriteAtlas && m_SpriteAtlas.m_RenderDataMap != null)
                {
                    entries ??= new List<KeyValuePair<KeyValuePair<Guid, long>, SpriteAtlas>>(m_SpriteAtlas.m_RenderDataMap.Count);
                    foreach (var key in m_SpriteAtlas.m_RenderDataMap.Keys)
                    {
                        entries.Add(new KeyValuePair<KeyValuePair<Guid, long>, SpriteAtlas>(key, m_SpriteAtlas));
                    }
                }
            }

            spriteAtlasEntries[fileIndex] = entries;
        }

        if (processDop <= 1)
        {
            for (int fileIndex = 0; fileIndex < snapshot.Length; fileIndex++)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                CollectSpriteAtlasEntries(fileIndex);
            }
        }
        else
        {
            System.Threading.Tasks.Parallel.For(0, snapshot.Length, processOptions, CollectSpriteAtlasEntries);
        }

        if (manager.IsCanceledOrSuperseded(context))
        {
            return;
        }

        var spriteAtlasCache = new Dictionary<KeyValuePair<Guid, long>, SpriteAtlas>();
        foreach (var entries in spriteAtlasEntries)
        {
            if (entries == null)
            {
                continue;
            }

            foreach (var entry in entries)
            {
                spriteAtlasCache[entry.Key] = entry.Value;
            }
        }

        var gameObjects = snapshot
            .SelectMany(assetsFile => assetsFile.SnapshotObjects())
            .OfType<GameObject>()
            .ToArray();

        void LinkGameObjectComponents(GameObject m_GameObject)
        {
            if (manager.IsCanceledOrSuperseded(context))
            {
                return;
            }

            foreach (var pptr in m_GameObject.m_Components)
            {
                if (pptr.TryGet(out var m_Component))
                {
                    switch (m_Component)
                    {
                        case Transform m_Transform:
                            m_GameObject.m_Transform = m_Transform;
                            break;
                        case MeshRenderer m_MeshRenderer:
                            m_GameObject.m_MeshRenderer = m_MeshRenderer;
                            break;
                        case MeshFilter m_MeshFilter:
                            m_GameObject.m_MeshFilter = m_MeshFilter;
                            break;
                        case SkinnedMeshRenderer m_SkinnedMeshRenderer:
                            m_GameObject.m_SkinnedMeshRenderer = m_SkinnedMeshRenderer;
                            break;
                        case SpriteRenderer m_SpriteRenderer:
                            m_GameObject.m_SpriteRenderer = m_SpriteRenderer;
                            break;
                        case Animator m_Animator:
                            m_GameObject.m_Animator = m_Animator;
                            break;
                        case Animation m_Animation:
                            m_GameObject.m_Animation = m_Animation;
                            break;
                    }
                }
            }
        }

        if (processDop <= 1)
        {
            for (int i = 0; i < gameObjects.Length; i++)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                LinkGameObjectComponents(gameObjects[i]);
            }
        }
        else
        {
            System.Threading.Tasks.Parallel.ForEach(gameObjects, processOptions, LinkGameObjectComponents);
        }

        foreach (var assetsFile in snapshot)
        {
            if (manager.IsCanceledOrSuperseded(context))
            {
                return;
            }

            foreach (var obj in assetsFile.SnapshotObjects())
            {
                if (obj is SpriteAtlas m_SpriteAtlas)
                {
                    foreach (var m_PackedSprite in m_SpriteAtlas.m_PackedSprites)
                    {
                        if (m_PackedSprite.TryGet(out var m_Sprite))
                        {
                            if (m_Sprite.m_SpriteAtlas == null)
                            {
                                m_Sprite.m_SpriteAtlas = new PPtr<SpriteAtlas>(0, 0, m_Sprite.assetsFile);
                                m_Sprite.m_SpriteAtlas.Set(m_SpriteAtlas);
                            }
                            else if (m_Sprite.m_SpriteAtlas.IsNull)
                            {
                                m_Sprite.m_SpriteAtlas.Set(m_SpriteAtlas);
                            }
                            else
                            {
                                m_Sprite.m_SpriteAtlas.TryGet(out var m_SpriteAtlaOld);
                                if (m_SpriteAtlaOld != null && m_SpriteAtlaOld.m_IsVariant)
                                {
                                    m_Sprite.m_SpriteAtlas.Set(m_SpriteAtlas);
                                }
                            }
                        }
                    }
                }
                else if (obj is Sprite m_Sprite)
                {
                    if ((m_Sprite.m_SpriteAtlas == null || m_Sprite.m_SpriteAtlas.IsNull) && m_Sprite.m_RenderDataKey.Key != Guid.Empty)
                    {
                        if (spriteAtlasCache.TryGetValue(m_Sprite.m_RenderDataKey, out var atlas))
                        {
                            m_Sprite.m_SpriteAtlas ??= new PPtr<SpriteAtlas>(0, 0, m_Sprite.assetsFile);
                            m_Sprite.m_SpriteAtlas.Set(atlas);
                        }
                    }
                }
            }
        }
    }
}
