using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using AssetStudio;
using AssetStudio.Caching;
using AssetStudio.Indexing;
using AssetStudio.Indexing.Graph;

namespace AssetStudio.Modding
{

    public sealed class AssetReferencesSnapshot
    {
        public static readonly AssetReferencesSnapshot Empty = new();

        public string TargetUniqueId { get; init; } = string.Empty;
        public string TargetName { get; init; } = string.Empty;
        public ClassIDType TargetType { get; init; }
        public IReadOnlyList<AssetReferenceItem> ReferencedBy { get; init; } = Array.Empty<AssetReferenceItem>();
        public IReadOnlyList<AssetReferenceItem> References { get; init; } = Array.Empty<AssetReferenceItem>();
    }

    public sealed class AssetReferencesQueryContext
    {
        public IReadOnlyList<SerializedFile> LoadedFiles { get; init; } = Array.Empty<SerializedFile>();
        public ProjectIndex? ProjectIndex { get; init; }
        public Action<string, List<AssetReferenceItem>, List<AssetReferenceItem>, int>? SemanticCacheLoader { get; init; }
        public int MaxItemsPerDirection { get; init; } = int.MaxValue;
        public LoadedReferencesCompactIndex? CompactIndex { get; init; }
    }

    public sealed class LoadedReferencesCompactIndex
    {
        internal const int EdgeKindPlain = 0;
        internal const int EdgeKindMeshFilterMesh = 1;
        internal const int EdgeKindSkinnedMesh = 2;
        internal const int EdgeKindSkinnedMaterial = 3;
        internal const int EdgeKindMeshRendererMaterial = 4;
        internal const int EdgeKindAnimatorAvatar = 5;
        internal const int EdgeKindAnimatorController = 6;
        internal const int EdgeKindClipReferencingController = 7;

        private readonly WeakReference<SerializedFile>[] _weakFiles;
        private readonly long[] _fileObjectVersions;
        private readonly int _fileCount;
        private readonly ConditionalWeakTable<SerializedFile, ScopeBox> _scopeByFile;
        private readonly CompactNodeIdTable _nodeTable;
        private readonly CompactStringTable _labelTable;
        private readonly CompactDirectedGraph _graph;

        private sealed class ScopeBox
        {
            public readonly int ScopeId;
            public ScopeBox(int scopeId) => ScopeId = scopeId;
        }

        private LoadedReferencesCompactIndex(
            WeakReference<SerializedFile>[] weakFiles,
            long[] fileObjectVersions,
            int fileCount,
            ConditionalWeakTable<SerializedFile, ScopeBox> scopeByFile,
            CompactNodeIdTable nodeTable,
            CompactStringTable labelTable,
            CompactDirectedGraph graph)
        {
            _weakFiles = weakFiles;
            _fileObjectVersions = fileObjectVersions;
            _fileCount = fileCount;
            _scopeByFile = scopeByFile;
            _nodeTable = nodeTable;
            _labelTable = labelTable;
            _graph = graph;
        }

        public int NodeCount => _graph.NodeCount;

        public int EdgeCount => _graph.EdgeCount;

        public CompactDirectedGraph Graph => _graph;

        public bool IsValidFor(IReadOnlyList<SerializedFile> loadedFiles)
        {
            if (loadedFiles == null || loadedFiles.Count != _fileCount)
            {
                return false;
            }

            try
            {
                for (var i = 0; i < _fileCount; i++)
                {
                    var current = loadedFiles[i];
                    if (current == null)
                    {
                        if (_weakFiles[i].TryGetTarget(out _) || _fileObjectVersions[i] != -1)
                        {
                            return false;
                        }

                        continue;
                    }

                    if (!_weakFiles[i].TryGetTarget(out var cached)
                        || !ReferenceEquals(cached, current)
                        || current.ObjectsVersion != _fileObjectVersions[i])
                    {
                        return false;
                    }
                }
            }
            catch (ArgumentOutOfRangeException)
            {
                return false;
            }

            return true;
        }

        internal bool ContainsFile(SerializedFile file) => _scopeByFile.TryGetValue(file, out _);

        internal bool TryGetNodeId(SerializedFile file, long pathId, out int nodeId)
        {
            if (!_scopeByFile.TryGetValue(file, out var box))
            {
                nodeId = -1;
                return false;
            }

            return _nodeTable.TryGetNodeId(box.ScopeId, pathId, out nodeId);
        }

        internal bool TryResolveFile(int scopeId, out SerializedFile? file)
        {
            if ((uint)scopeId >= (uint)_weakFiles.Length)
            {
                file = null;
                return false;
            }

            return _weakFiles[scopeId].TryGetTarget(out file) && file != null;
        }

        internal string GetLabel(int labelId) => _labelTable.GetString(labelId);

        internal (int ScopeId, long PathId) GetNodeKey(int nodeId) => _nodeTable.GetKey(nodeId);

        public static LoadedReferencesCompactIndex Build(
            IReadOnlyList<SerializedFile> loadedFiles,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(loadedFiles);

            var fileCount = loadedFiles.Count;
            var weakFiles = new WeakReference<SerializedFile>[fileCount];
            var fileObjectVersions = new long[fileCount];
            var scopeByFile = new ConditionalWeakTable<SerializedFile, ScopeBox>();
            var scopeMap = new Dictionary<SerializedFile, int>(fileCount);
            var uniqueFiles = new List<SerializedFile>(fileCount);

            for (var i = 0; i < fileCount; i++)
            {
                var file = loadedFiles[i];
                if (file == null)
                {
                    weakFiles[i] = new WeakReference<SerializedFile>(null!);
                    fileObjectVersions[i] = -1;
                    continue;
                }

                weakFiles[i] = new WeakReference<SerializedFile>(file);
                fileObjectVersions[i] = file.ObjectsVersion;

                if (!scopeMap.ContainsKey(file))
                {
                    scopeMap.Add(file, i);
                    scopeByFile.Add(file, new ScopeBox(i));
                    uniqueFiles.Add(file);
                }
            }

            var nodeTable = new CompactNodeIdTable(1024);
            var labelTable = new CompactStringTable(StringComparer.Ordinal, 32);
            var builder = new CompactDirectedGraphBuilder(initialEdgeCapacity: 0, trackPartitions: false);
            var seenTargets = new HashSet<int>();
            var seenSecondaryTargets = new HashSet<int>();

            int AddNode(int scopeId, long pathId) => nodeTable.GetOrAdd(scopeId, pathId);

            bool TryResolveTargetNode<T>(PPtr<T>? pptr, out int targetNode) where T : AssetStudio.Object
            {
                targetNode = -1;
                if (pptr == null || pptr.IsNull)
                {
                    return false;
                }

                if (!pptr.TryGetAssetsFile(out var targetFile)
                    || targetFile == null
                    || !scopeMap.TryGetValue(targetFile, out var targetScopeId))
                {
                    return false;
                }

                targetNode = AddNode(targetScopeId, pptr.m_PathID);
                return true;
            }

            void EmitEdge(int srcNode, int dstNode, string label, int auxKind = EdgeKindPlain, int slotIndex = -1)
            {
                if (srcNode == dstNode)
                {
                    return;
                }

                var labelId = labelTable.GetOrAdd(label);
                var flags = auxKind != EdgeKindPlain ? CompactEdgeFlags.HasAuxData : CompactEdgeFlags.None;
                builder.AddEdge(new CompactEdgeRecord(
                    srcNode,
                    dstNode,
                    labelId,
                    CompactEvidenceKind.SerializedPPtr,
                    CompactResolutionStatus.Resolved,
                    slotIndex,
                    auxKind,
                    flags,
                    CompactEdgeRecord.DefaultConfidenceBasisPoints));
            }

            for (var f = 0; f < uniqueFiles.Count; f++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var file = uniqueFiles[f];
                var scopeId = scopeMap[file];
                var objectsSnapshot = file.SnapshotObjects();

                for (var i = 0; i < objectsSnapshot.Length; i++)
                {
                    if ((i & 0xFF) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    var candidate = objectsSnapshot[i];
                    if (candidate == null)
                    {
                        continue;
                    }

                    var srcFile = candidate.assetsFile;
                    var srcScopeId = scopeId;
                    if (srcFile != null && !ReferenceEquals(srcFile, file))
                    {
                        if (!scopeMap.TryGetValue(srcFile, out srcScopeId))
                        {
                            continue;
                        }
                    }

                    var srcNode = AddNode(srcScopeId, candidate.m_PathID);

                    switch (candidate)
                    {
                        case Material mat:
                            if (TryResolveTargetNode(mat.m_Shader, out var dst))
                            {
                                EmitEdge(srcNode, dst, "Shader");
                            }
                            if (TryResolveTargetNode(mat.m_Parent, out dst))
                            {
                                EmitEdge(srcNode, dst, "Child Material");
                            }
                            if (mat.m_SavedProperties?.m_TexEnvs != null)
                            {
                                foreach (var kv in mat.m_SavedProperties.m_TexEnvs)
                                {
                                    if (TryResolveTargetNode(kv.Value?.m_Texture, out dst))
                                    {
                                        var slot = string.IsNullOrWhiteSpace(kv.Key) ? "Texture" : kv.Key;
                                        EmitEdge(srcNode, dst, $"Material ({slot})");
                                    }
                                }
                            }
                            break;

                        case Sprite sprite:
                            if (TryResolveTargetNode(sprite.m_SpriteAtlas, out dst))
                            {
                                EmitEdge(srcNode, dst, "SpriteAtlas");
                            }
                            if (sprite.m_RD != null)
                            {
                                if (TryResolveTargetNode(sprite.m_RD.texture, out dst))
                                {
                                    EmitEdge(srcNode, dst, "Sprite Texture");
                                }
                                if (TryResolveTargetNode(sprite.m_RD.alphaTexture, out dst))
                                {
                                    EmitEdge(srcNode, dst, "Sprite Alpha Texture");
                                }
                                if (sprite.m_RD.secondaryTextures != null)
                                {
                                    foreach (var sec in sprite.m_RD.secondaryTextures)
                                    {
                                        if (TryResolveTargetNode(sec?.texture, out dst))
                                        {
                                            EmitEdge(srcNode, dst, string.IsNullOrWhiteSpace(sec?.name) ? "Sprite Secondary Texture" : $"Sprite ({sec!.name})");
                                        }
                                    }
                                }
                            }
                            break;

                        case SpriteAtlas atlas:
                            if (atlas.m_PackedSprites != null)
                            {
                                seenTargets.Clear();
                                for (var s = 0; s < atlas.m_PackedSprites.Length; s++)
                                {
                                    if (TryResolveTargetNode(atlas.m_PackedSprites[s], out dst) && seenTargets.Add(dst))
                                    {
                                        EmitEdge(srcNode, dst, "Packed in SpriteAtlas");
                                    }
                                }
                            }
                            if (atlas.m_RenderDataMap != null)
                            {
                                seenTargets.Clear();
                                foreach (var data in atlas.m_RenderDataMap.Values)
                                {
                                    if (TryResolveTargetNode(data.texture, out dst) && seenTargets.Add(dst))
                                    {
                                        EmitEdge(srcNode, dst, "SpriteAtlas Texture");
                                    }
                                    if (TryResolveTargetNode(data.alphaTexture, out dst) && seenTargets.Add(dst))
                                    {
                                        EmitEdge(srcNode, dst, "SpriteAtlas Texture");
                                    }
                                }
                            }
                            break;

                        case AssetStudio.Font font:
                            if (TryResolveTargetNode(font.m_Texture, out dst))
                            {
                                EmitEdge(srcNode, dst, "Font Atlas");
                            }
                            if (TryResolveTargetNode(font.m_DefaultMaterial, out dst))
                            {
                                EmitEdge(srcNode, dst, "Font Default Material");
                            }
                            break;

                        case MeshFilter mf:
                            if (TryResolveTargetNode(mf.m_Mesh, out dst))
                            {
                                EmitEdge(srcNode, dst, "MeshFilter", EdgeKindMeshFilterMesh);
                            }
                            if (TryResolveTargetNode(mf.m_GameObject, out dst))
                            {
                                EmitEdge(srcNode, dst, "Component");
                            }
                            break;

                        case SkinnedMeshRenderer smr:
                            if (TryResolveTargetNode(smr.m_Mesh, out dst))
                            {
                                EmitEdge(srcNode, dst, "SkinnedMeshRenderer", EdgeKindSkinnedMesh);
                            }
                            if (smr.m_Materials != null)
                            {
                                seenTargets.Clear();
                                for (var m = 0; m < smr.m_Materials.Length; m++)
                                {
                                    if (TryResolveTargetNode(smr.m_Materials[m], out dst) && seenTargets.Add(dst))
                                    {
                                        EmitEdge(srcNode, dst, $"Material[{m}]", EdgeKindSkinnedMaterial, m);
                                    }
                                }
                            }
                            if (TryResolveTargetNode(smr.m_GameObject, out dst))
                            {
                                EmitEdge(srcNode, dst, "Component");
                            }
                            break;

                        case MeshRenderer mr:
                            if (mr.m_Materials != null)
                            {
                                seenTargets.Clear();
                                for (var m = 0; m < mr.m_Materials.Length; m++)
                                {
                                    if (TryResolveTargetNode(mr.m_Materials[m], out dst) && seenTargets.Add(dst))
                                    {
                                        EmitEdge(srcNode, dst, $"Material[{m}]", EdgeKindMeshRendererMaterial, m);
                                    }
                                }
                            }
                            if (TryResolveTargetNode(mr.m_GameObject, out dst))
                            {
                                EmitEdge(srcNode, dst, "Component");
                            }
                            break;

                        case Animator animator:
                            if (TryResolveTargetNode(animator.m_Avatar, out dst))
                            {
                                EmitEdge(srcNode, dst, "Animator Avatar", EdgeKindAnimatorAvatar);
                            }
                            if (TryResolveTargetNode(animator.m_Controller, out dst))
                            {
                                EmitEdge(srcNode, dst, "Animator Controller", EdgeKindAnimatorController);
                            }
                            if (TryResolveTargetNode(animator.m_GameObject, out dst))
                            {
                                EmitEdge(srcNode, dst, "Component");
                            }
                            break;

                        case AnimatorController controller:
                            if (controller.m_AnimationClips != null)
                            {
                                seenTargets.Clear();
                                for (var c = 0; c < controller.m_AnimationClips.Length; c++)
                                {
                                    if (TryResolveTargetNode(controller.m_AnimationClips[c], out dst) && seenTargets.Add(dst))
                                    {
                                        EmitEdge(srcNode, dst, "AnimatorController Clip", EdgeKindClipReferencingController);
                                    }
                                }
                            }
                            if (controller.m_StateMachineBehaviours != null)
                            {
                                seenSecondaryTargets.Clear();
                                for (var b = 0; b < controller.m_StateMachineBehaviours.Length; b++)
                                {
                                    if (TryResolveTargetNode(controller.m_StateMachineBehaviours[b], out dst) && seenSecondaryTargets.Add(dst))
                                    {
                                        EmitEdge(srcNode, dst, "StateMachineBehaviour", EdgeKindClipReferencingController);
                                    }
                                }
                            }
                            break;

                        case AnimatorOverrideController overrideController:
                            if (TryResolveTargetNode(overrideController.m_Controller, out dst))
                            {
                                EmitEdge(srcNode, dst, "Override Controller", EdgeKindClipReferencingController);
                            }
                            if (overrideController.m_Clips != null)
                            {
                                seenTargets.Clear();
                                foreach (var pair in overrideController.m_Clips)
                                {
                                    if (TryResolveTargetNode(pair?.m_OriginalClip, out dst) && seenTargets.Add(dst))
                                    {
                                        EmitEdge(srcNode, dst, "Original Clip", EdgeKindClipReferencingController);
                                    }
                                    if (TryResolveTargetNode(pair?.m_OverrideClip, out dst) && seenTargets.Add(dst))
                                    {
                                        EmitEdge(srcNode, dst, "Override Clip", EdgeKindClipReferencingController);
                                    }
                                }
                            }
                            break;

                        case Animation legacyAnim:
                            if (legacyAnim.m_Animations != null)
                            {
                                seenTargets.Clear();
                                for (var c = 0; c < legacyAnim.m_Animations.Length; c++)
                                {
                                    if (TryResolveTargetNode(legacyAnim.m_Animations[c], out dst) && seenTargets.Add(dst))
                                    {
                                        EmitEdge(srcNode, dst, "Legacy Animation");
                                    }
                                }
                            }
                            break;

                        case AnimationClip otherClip:
                            if (otherClip.m_PPtrCurves != null)
                            {
                                seenTargets.Clear();
                                foreach (var curve in otherClip.m_PPtrCurves)
                                {
                                    if (curve?.curve == null)
                                    {
                                        continue;
                                    }

                                    var label = string.IsNullOrWhiteSpace(curve.attribute) ? "PPtr Curve" : $"Animation ({curve.attribute})";
                                    foreach (var keyframe in curve.curve)
                                    {
                                        if (TryResolveTargetNode(keyframe?.value, out dst) && seenTargets.Add(dst))
                                        {
                                            EmitEdge(srcNode, dst, label);
                                        }
                                    }
                                }
                            }
                            break;

                        case GameObject go:
                            if (go.m_Components != null)
                            {
                                seenTargets.Clear();
                                for (var c = 0; c < go.m_Components.Length; c++)
                                {
                                    if (TryResolveTargetNode(go.m_Components[c], out dst) && seenTargets.Add(dst))
                                    {
                                        EmitEdge(srcNode, dst, "Owning GameObject");
                                    }
                                }
                            }
                            break;

                        case VideoPlayer vp:
                            if (TryResolveTargetNode(vp.m_VideoClip, out dst))
                            {
                                EmitEdge(srcNode, dst, "VideoPlayer");
                            }
                            break;

                        case MonoBehaviour mb:
                            if (TryResolveTargetNode(mb.m_Script, out dst))
                            {
                                EmitEdge(srcNode, dst, "Script Instance");
                            }
                            if (TryResolveTargetNode(mb.m_GameObject, out dst))
                            {
                                EmitEdge(srcNode, dst, "Component");
                            }
                            break;
                    }
                }
            }

            nodeTable.TrimExcess();
            labelTable.TrimExcess();
            var graph = builder.Build(nodeTable.Count);
            return new LoadedReferencesCompactIndex(weakFiles, fileObjectVersions, fileCount, scopeByFile, nodeTable, labelTable, graph);
        }
    }

    public static class AssetReferencesService
    {
        private static readonly ConditionalWeakTable<IReadOnlyList<SerializedFile>, LoadedReferencesCompactIndex> s_loadedIndexCache = new();
        private static readonly SingleFlightCoalescer<IReadOnlyList<SerializedFile>, LoadedReferencesCompactIndex> s_loadedIndexCoalescer =
            new(ReferenceEqualityComparer.Instance);

        public static LoadedReferencesCompactIndex GetOrBuildCompactIndex(
            IReadOnlyList<SerializedFile> loadedFiles,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(loadedFiles);
            cancellationToken.ThrowIfCancellationRequested();

            while (true)
            {
                if (s_loadedIndexCache.TryGetValue(loadedFiles, out var existing) && existing.IsValidFor(loadedFiles))
                {
                    CacheCoordinatorRegistry.Default.RecordHit(CacheCategory.Reference);
                    return existing;
                }

                var built = s_loadedIndexCoalescer.Execute(
                    loadedFiles,
                    files =>
                    {
                        if (s_loadedIndexCache.TryGetValue(files, out var cached) && cached.IsValidFor(files))
                        {
                            return cached;
                        }

                        CacheCoordinatorRegistry.Default.RecordMiss(CacheCategory.Reference);
                        long startTicks = Stopwatch.GetTimestamp();
                        var created = LoadedReferencesCompactIndex.Build(files, CancellationToken.None);
                        double rebuildMs = Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds;
                        s_loadedIndexCache.AddOrUpdate(files, created);
                        CacheCoordinatorRegistry.Default.RecordRebuild(CacheCategory.Reference, rebuildMs: rebuildMs);
                        return created;
                    },
                    cancellationToken);

                if (built.IsValidFor(loadedFiles))
                {
                    return built;
                }
            }
        }

        public static GraphPageResult<AssetReferenceItem> BuildReferencesPage(
            AssetItem? selectedItem,
            AssetStudio.Object? resolvedObject,
            AssetReferenceDirection direction,
            GraphPageRequest page,
            AssetReferencesQueryContext? context = null,
            CancellationToken cancellationToken = default)
        {
            var uncappedContext = context == null
                ? null
                : context.MaxItemsPerDirection == int.MaxValue
                    ? context
                    : new AssetReferencesQueryContext
                    {
                        LoadedFiles = context.LoadedFiles,
                        ProjectIndex = context.ProjectIndex,
                        SemanticCacheLoader = context.SemanticCacheLoader,
                        MaxItemsPerDirection = int.MaxValue,
                        CompactIndex = context.CompactIndex
                    };
            var snapshot = BuildReferences(selectedItem, resolvedObject, uncappedContext, cancellationToken);
            var list = direction == AssetReferenceDirection.ReferencedBy
                ? snapshot.ReferencedBy
                : snapshot.References;
            var total = list.Count;
            if (page.Offset >= total || page.Limit == 0)
            {
                return new GraphPageResult<AssetReferenceItem>(Array.Empty<AssetReferenceItem>(), page.Offset, page.Limit, total);
            }

            var take = Math.Min(page.Limit, total - page.Offset);
            var items = new AssetReferenceItem[take];
            for (var i = 0; i < take; i++)
            {
                items[i] = list[page.Offset + i];
            }

            return new GraphPageResult<AssetReferenceItem>(items, page.Offset, page.Limit, total);
        }
        public static AssetReferencesSnapshot BuildReferences(
            AssetItem? selectedItem,
            AssetStudio.Object? resolvedObject,
            AssetReferencesQueryContext? context = null,
            CancellationToken cancellationToken = default)
        {
            if (selectedItem == null && resolvedObject == null)
            {
                return AssetReferencesSnapshot.Empty;
            }

            cancellationToken.ThrowIfCancellationRequested();

            var maxItems = Math.Max(1, context?.MaxItemsPerDirection ?? int.MaxValue);
            var targetUniqueId = ResolveTargetUniqueId(selectedItem, resolvedObject);
            var targetPathId = resolvedObject?.m_PathID ?? selectedItem?.PathID ?? 0L;
            var targetFile = resolvedObject?.assetsFile ?? selectedItem?.SourceFile;
            var targetName = !string.IsNullOrWhiteSpace(selectedItem?.Name)
                ? selectedItem!.Name
                : GetObjectDisplayName(resolvedObject);
            var targetType = resolvedObject?.type ?? selectedItem?.Type ?? ClassIDType.UnknownType;

            var rawReferencedBy = new List<AssetReferenceItem>();
            var rawReferences = new List<AssetReferenceItem>();

            // Indexed semantic graph cache lookup (safe in lazy mode without loading files).
            if (context?.SemanticCacheLoader != null && !string.IsNullOrWhiteSpace(targetUniqueId))
            {
                cancellationToken.ThrowIfCancellationRequested();
                context.SemanticCacheLoader(targetUniqueId, rawReferencedBy, rawReferences, maxItems);
            }

            // Direct outgoing references from the currently materialized object in memory.
            if (resolvedObject != null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                CollectOutgoingReferencesFromObject(
                    resolvedObject,
                    targetUniqueId,
                    context?.ProjectIndex,
                    rawReferences.Add,
                    cancellationToken);
            }

            // Incoming back-references from currently loaded SerializedFiles via compact CSR when available.
            var loadedFiles = context?.LoadedFiles;
            if (loadedFiles != null && loadedFiles.Count > 0 && targetPathId != 0)
            {
                var compactIndex = context?.CompactIndex;
                if (compactIndex == null || !compactIndex.IsValidFor(loadedFiles))
                {
                    compactIndex = GetOrBuildCompactIndex(loadedFiles, cancellationToken);
                }

                if (!TryCollectIncomingReferencesFromCompactIndex(
                    compactIndex,
                    targetUniqueId,
                    targetFile,
                    targetPathId,
                    resolvedObject,
                    context?.ProjectIndex,
                    rawReferencedBy.Add,
                    rawReferences.Add,
                    cancellationToken))
                {
                    CollectIncomingReferencesFromLoadedFiles(
                        loadedFiles,
                        targetUniqueId,
                        targetFile,
                        targetPathId,
                        resolvedObject,
                        context?.ProjectIndex,
                        rawReferencedBy.Add,
                        rawReferences.Add,
                        cancellationToken);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            var dedupedReferencedBy = DeduplicateAndSort(rawReferencedBy, targetUniqueId, maxItems);
            var dedupedReferences = DeduplicateAndSort(rawReferences, targetUniqueId, maxItems);

            return new AssetReferencesSnapshot
            {
                TargetUniqueId = targetUniqueId,
                TargetName = targetName,
                TargetType = targetType,
                ReferencedBy = dedupedReferencedBy,
                References = dedupedReferences
            };
        }

        public static AssetReferenceBrowser OpenLoadedReferenceBrowser(
            AssetItem item, AssetStudio.Object source, IReadOnlyList<SerializedFile> loadedFiles,
            ProjectIndex? projectIndex, CancellationToken cancellationToken = default)
        {
            var uid = ResolveTargetUniqueId(item, source);
            var compactIndex = loadedFiles != null && loadedFiles.Count > 0
                ? GetOrBuildCompactIndex(loadedFiles, cancellationToken)
                : null;
            return AssetReferenceBrowser.FromLoadedAssets(emit =>
            {
                CollectOutgoingReferencesFromObject(source, uid, projectIndex, emit, cancellationToken);
                if (compactIndex != null
                    && TryCollectIncomingReferencesFromCompactIndex(
                        compactIndex,
                        uid,
                        source.assetsFile,
                        source.m_PathID,
                        source,
                        projectIndex,
                        emit,
                        emit,
                        cancellationToken))
                {
                    return;
                }

                if (loadedFiles != null && loadedFiles.Count > 0)
                {
                    CollectIncomingReferencesFromLoadedFiles(loadedFiles, uid, source.assetsFile, source.m_PathID,
                        source, projectIndex, emit, emit, cancellationToken);
                }
            }, cancellationToken);
        }

        public static string ResolveTargetUniqueId(AssetItem? selectedItem, AssetStudio.Object? resolvedObject)
        {
            if (resolvedObject?.assetsFile != null)
            {
                return AssetHandle.BuildUniqueID(resolvedObject.assetsFile, resolvedObject.m_PathID);
            }

            if (selectedItem?.Handle != null && !string.IsNullOrWhiteSpace(selectedItem.Handle.UniqueID))
            {
                return selectedItem.Handle.UniqueID;
            }

            if (selectedItem != null && !string.IsNullOrWhiteSpace(selectedItem.UniqueID))
            {
                return selectedItem.UniqueID;
            }

            if (resolvedObject != null)
            {
                return $"runtime:{resolvedObject.type}:{resolvedObject.m_PathID.ToString(CultureInfo.InvariantCulture)}";
            }

            return string.Empty;
        }

        private static void CollectOutgoingReferencesFromObject(
            AssetStudio.Object obj,
            string selfUniqueId,
            ProjectIndex? projectIndex,
            Action<AssetReferenceItem> referencesOut,
            CancellationToken cancellationToken)
        {
            var sourceFile = obj.assetsFile;

            void AddPPtr<T>(PPtr<T>? pptr, string relation, ClassIDType fallbackType = ClassIDType.UnknownType) where T : AssetStudio.Object
            {
                if (pptr == null || pptr.IsNull)
                {
                    return;
                }

                var item = BuildReferenceItemFromPPtr(
                    sourceFile,
                    pptr.m_FileID,
                    pptr.m_PathID,
                    relation,
                    AssetReferenceDirection.References,
                    fallbackType,
                    projectIndex);
                if (item != null && !string.Equals(item.AssetUniqueId, selfUniqueId, StringComparison.Ordinal))
                {
                    referencesOut(item);
                }
            }

            switch (obj)
            {
                case Material mat:
                    AddPPtr(mat.m_Shader, "Shader", ClassIDType.Shader);
                    AddPPtr(mat.m_Parent, "Parent Material", ClassIDType.Material);
                    if (mat.m_SavedProperties?.m_TexEnvs != null)
                    {
                        foreach (var kv in mat.m_SavedProperties.m_TexEnvs)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var slot = string.IsNullOrWhiteSpace(kv.Key) ? "Texture" : $"Texture ({kv.Key})";
                            AddPPtr(kv.Value?.m_Texture, slot, ClassIDType.Texture2D);
                        }
                    }
                    break;

                case Sprite sprite:
                    AddPPtr(sprite.m_SpriteAtlas, "SpriteAtlas", ClassIDType.SpriteAtlas);
                    if (sprite.m_RD != null)
                    {
                        AddPPtr(sprite.m_RD.texture, "Texture", ClassIDType.Texture2D);
                        AddPPtr(sprite.m_RD.alphaTexture, "Alpha Texture", ClassIDType.Texture2D);
                        if (sprite.m_RD.secondaryTextures != null)
                        {
                            foreach (var sec in sprite.m_RD.secondaryTextures)
                            {
                                var label = string.IsNullOrWhiteSpace(sec?.name)
                                    ? "Secondary Texture"
                                    : $"Secondary Texture ({sec!.name})";
                                AddPPtr(sec?.texture, label, ClassIDType.Texture2D);
                            }
                        }
                    }
                    break;

                case SpriteAtlas atlas:
                    if (atlas.m_PackedSprites != null)
                    {
                        var limit = atlas.m_PackedSprites.Length;
                        for (var i = 0; i < limit; i++)
                        {
                            AddPPtr(atlas.m_PackedSprites[i], "Packed Sprite", ClassIDType.Sprite);
                        }
                    }
                    if (atlas.m_RenderDataMap != null)
                    {
                        foreach (var data in atlas.m_RenderDataMap.Values)
                        {
                            AddPPtr(data.texture, "Atlas Texture", ClassIDType.Texture2D);
                            AddPPtr(data.alphaTexture, "Atlas Alpha Texture", ClassIDType.Texture2D);
                        }
                    }
                    break;

                case AssetStudio.Font font:
                    AddPPtr(font.m_Texture, "Font Atlas Texture", ClassIDType.Texture2D);
                    AddPPtr(font.m_DefaultMaterial, "Default Material", ClassIDType.Material);
                    break;

                case MeshFilter mf:
                    AddPPtr(mf.m_Mesh, "Mesh", ClassIDType.Mesh);
                    AddPPtr(mf.m_GameObject, "GameObject", ClassIDType.GameObject);
                    break;

                case SkinnedMeshRenderer smr:
                    AddPPtr(smr.m_Mesh, "Skinned Mesh", ClassIDType.Mesh);
                    AddPPtr(smr.m_GameObject, "GameObject", ClassIDType.GameObject);
                    AddPPtr(smr.m_RootBone, "Root Bone", ClassIDType.Transform);
                    if (smr.m_Materials != null)
                    {
                        for (var i = 0; i < smr.m_Materials.Length; i++)
                        {
                            AddPPtr(smr.m_Materials[i], $"Material[{i}]", ClassIDType.Material);
                        }
                    }
                    break;

                case Renderer renderer:
                    AddPPtr(renderer.m_GameObject, "GameObject", ClassIDType.GameObject);
                    if (renderer.m_Materials != null)
                    {
                        for (var i = 0; i < renderer.m_Materials.Length; i++)
                        {
                            AddPPtr(renderer.m_Materials[i], $"Material[{i}]", ClassIDType.Material);
                        }
                    }
                    break;

                case Animator animator:
                    AddPPtr(animator.m_Avatar, "Avatar", ClassIDType.Avatar);
                    AddPPtr(animator.m_Controller, "Animator Controller", ClassIDType.RuntimeAnimatorController);
                    AddPPtr(animator.m_GameObject, "GameObject", ClassIDType.GameObject);
                    break;

                case AnimatorController controller:
                    if (controller.m_AnimationClips != null)
                    {
                        for (var i = 0; i < controller.m_AnimationClips.Length; i++)
                        {
                            AddPPtr(controller.m_AnimationClips[i], "AnimationClip", ClassIDType.AnimationClip);
                        }
                    }
                    if (controller.m_StateMachineBehaviours != null)
                    {
                        for (var i = 0; i < controller.m_StateMachineBehaviours.Length; i++)
                        {
                            AddPPtr(controller.m_StateMachineBehaviours[i], "StateMachineBehaviour", ClassIDType.MonoBehaviour);
                        }
                    }
                    break;

                case AnimatorOverrideController overrideController:
                    AddPPtr(overrideController.m_Controller, "Base Controller", ClassIDType.RuntimeAnimatorController);
                    if (overrideController.m_Clips != null)
                    {
                        foreach (var pair in overrideController.m_Clips)
                        {
                            AddPPtr(pair?.m_OriginalClip, "Original Clip", ClassIDType.AnimationClip);
                            AddPPtr(pair?.m_OverrideClip, "Override Clip", ClassIDType.AnimationClip);
                        }
                    }
                    break;

                case Animation legacyAnim:
                    AddPPtr(legacyAnim.m_GameObject, "GameObject", ClassIDType.GameObject);
                    if (legacyAnim.m_Animations != null)
                    {
                        for (var i = 0; i < legacyAnim.m_Animations.Length; i++)
                        {
                            AddPPtr(legacyAnim.m_Animations[i], "AnimationClip", ClassIDType.AnimationClip);
                        }
                    }
                    break;

                case AnimationClip animClip:
                    if (animClip.m_PPtrCurves != null)
                    {
                        foreach (var curve in animClip.m_PPtrCurves)
                        {
                            if (curve?.curve == null) continue;
                            var slot = string.IsNullOrWhiteSpace(curve.attribute) ? "PPtr Curve" : $"PPtr Curve ({curve.attribute})";
                            foreach (var keyframe in curve.curve)
                            {
                                AddPPtr(keyframe?.value, slot);
                            }
                        }
                    }
                    break;

                case GameObject go:
                    if (go.m_Components != null)
                    {
                        for (var i = 0; i < go.m_Components.Length; i++)
                        {
                            AddPPtr(go.m_Components[i], "Component");
                        }
                    }
                    break;

                case Transform tr:
                    AddPPtr(tr.m_GameObject, "GameObject", ClassIDType.GameObject);
                    AddPPtr(tr.m_Father, "Parent Transform", ClassIDType.Transform);
                    if (tr.m_Children != null)
                    {
                        var limit = tr.m_Children.Length;
                        for (var i = 0; i < limit; i++)
                        {
                            AddPPtr(tr.m_Children[i], "Child Transform", ClassIDType.Transform);
                        }
                    }
                    break;

                case VideoPlayer videoPlayer:
                    AddPPtr(videoPlayer.m_VideoClip, "VideoClip", ClassIDType.VideoClip);
                    AddPPtr(videoPlayer.m_GameObject, "GameObject", ClassIDType.GameObject);
                    break;

                case MonoBehaviour mb:
                    AddPPtr(mb.m_Script, "MonoScript", ClassIDType.MonoScript);
                    AddPPtr(mb.m_GameObject, "GameObject", ClassIDType.GameObject);
                    // Extract embedded TypeTree PPtrs safely without ever prompting for assembly loading!
                    if (mb.serializedType?.m_Type != null && sourceFile != null)
                    {
                        var fields = mb.ToType();
                        if (fields != null)
                        {
                            ExtractGenericPPtrsFromDictionary(fields, string.Empty, sourceFile, selfUniqueId,
                                projectIndex, referencesOut, cancellationToken);
                        }
                    }
                    break;

                case AssetBundle ab:
                    if (ab.m_PreloadTable != null)
                    {
                        var limit = ab.m_PreloadTable.Length;
                        for (var i = 0; i < limit; i++)
                        {
                            AddPPtr(ab.m_PreloadTable[i], "Preload Asset");
                        }
                    }
                    break;

                case Component comp:
                    AddPPtr(comp.m_GameObject, "GameObject", ClassIDType.GameObject);
                    break;
            }
        }

        private static bool TryCollectIncomingReferencesFromCompactIndex(
            LoadedReferencesCompactIndex compactIndex,
            string targetUniqueId,
            SerializedFile? targetFile,
            long targetPathId,
            AssetStudio.Object? targetObj,
            ProjectIndex? projectIndex,
            Action<AssetReferenceItem> referencedByOut,
            Action<AssetReferenceItem> referencesOut,
            CancellationToken cancellationToken)
        {
            if (targetFile == null || !compactIndex.ContainsFile(targetFile))
            {
                return false;
            }

            if (!compactIndex.TryGetNodeId(targetFile, targetPathId, out var targetNode))
            {
                return true;
            }

            var meshTarget = targetObj as Mesh;
            var avatarTarget = targetObj as Avatar;
            var clipTarget = targetObj as AnimationClip;
            HashSet<int>? referencingControllerNodes = null;
            var graph = compactIndex.Graph;
            var incoming = graph.GetIncomingEdgeIds(targetNode);

            void AddUsedBy(AssetStudio.Object source, string relation)
            {
                var item = BuildReferenceItemFromObject(source, relation, AssetReferenceDirection.ReferencedBy);
                if (!string.Equals(item.AssetUniqueId, targetUniqueId, StringComparison.Ordinal))
                {
                    referencedByOut(item);
                }
            }

            void AddUses(AssetStudio.Object target, string relation)
            {
                var item = BuildReferenceItemFromObject(target, relation, AssetReferenceDirection.References);
                if (!string.Equals(item.AssetUniqueId, targetUniqueId, StringComparison.Ordinal))
                {
                    referencesOut(item);
                }
            }

            for (var i = 0; i < incoming.Length; i++)
            {
                if ((i & 0xFF) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                ref readonly var edge = ref graph.GetEdge(incoming[i]);
                if (edge.SourceNode == targetNode)
                {
                    continue;
                }

                var (srcScopeId, srcPathId) = compactIndex.GetNodeKey(edge.SourceNode);
                if (!compactIndex.TryResolveFile(srcScopeId, out var srcFile)
                    || srcFile == null
                    || !srcFile.TryGetObject(srcPathId, out var srcObj)
                    || srcObj == null
                    || ReferenceEquals(srcObj, targetObj))
                {
                    continue;
                }

                var relation = compactIndex.GetLabel(edge.LabelId);
                AddUsedBy(srcObj, relation);

                if (edge.HasAuxData)
                {
                    switch (edge.AuxIndex)
                    {
                        case LoadedReferencesCompactIndex.EdgeKindMeshFilterMesh when srcObj is MeshFilter mf:
                            if (TryGetLoadedGameObject(mf.m_GameObject, out var mfGo))
                            {
                                AddUsedBy(mfGo, "GameObject (via MeshFilter)");
                                if (meshTarget != null && mfGo.m_MeshRenderer?.m_Materials != null)
                                {
                                    for (var m = 0; m < mfGo.m_MeshRenderer.m_Materials.Length; m++)
                                    {
                                        var matPtr = mfGo.m_MeshRenderer.m_Materials[m];
                                        var matItem = BuildReferenceItemFromPPtr(
                                            mfGo.m_MeshRenderer.assetsFile,
                                            matPtr.m_FileID,
                                            matPtr.m_PathID,
                                            $"SubMesh {m} Material",
                                            AssetReferenceDirection.References,
                                            ClassIDType.Material,
                                            projectIndex);
                                        if (matItem != null)
                                        {
                                            referencesOut(matItem);
                                        }
                                    }
                                }
                            }
                            break;

                        case LoadedReferencesCompactIndex.EdgeKindSkinnedMesh when srcObj is SkinnedMeshRenderer smr:
                            if (TryGetLoadedGameObject(smr.m_GameObject, out var smrGo))
                            {
                                AddUsedBy(smrGo, "GameObject (via SkinnedMeshRenderer)");
                            }
                            if (meshTarget != null && smr.m_Materials != null)
                            {
                                for (var m = 0; m < smr.m_Materials.Length; m++)
                                {
                                    var matPtr = smr.m_Materials[m];
                                    var matItem = BuildReferenceItemFromPPtr(
                                        smr.assetsFile,
                                        matPtr.m_FileID,
                                        matPtr.m_PathID,
                                        $"SubMesh {m} Material",
                                        AssetReferenceDirection.References,
                                        ClassIDType.Material,
                                        projectIndex);
                                    if (matItem != null)
                                    {
                                        referencesOut(matItem);
                                    }
                                }
                            }
                            break;

                        case LoadedReferencesCompactIndex.EdgeKindSkinnedMaterial when srcObj is SkinnedMeshRenderer smrMat:
                            if (TryGetLoadedObject(smrMat.m_Mesh, out var smrMesh))
                            {
                                AddUsedBy(smrMesh, $"Mesh (SubMesh {edge.LabelSlotIndex})");
                            }
                            break;

                        case LoadedReferencesCompactIndex.EdgeKindMeshRendererMaterial when srcObj is MeshRenderer mr:
                            if (TryGetLoadedGameObject(mr.m_GameObject, out var mrGo)
                                && mrGo.m_MeshFilter != null
                                && TryGetLoadedObject(mrGo.m_MeshFilter.m_Mesh, out var mrMesh))
                            {
                                AddUsedBy(mrMesh, $"Mesh (SubMesh {edge.LabelSlotIndex})");
                            }
                            break;

                        case LoadedReferencesCompactIndex.EdgeKindAnimatorAvatar when srcObj is Animator animator:
                            if (TryGetLoadedGameObject(animator.m_GameObject, out var animGo))
                            {
                                AddUsedBy(animGo, "Animator GameObject");
                                if (avatarTarget != null)
                                {
                                    var subtreeMeshes = new List<Mesh>();
                                    var subtreeRenderers = new List<Renderer>();
                                    AssetExportService.CollectSubtreeMeshesAndRenderers(animGo, subtreeMeshes, subtreeRenderers);
                                    foreach (var subMesh in subtreeMeshes)
                                    {
                                        AddUses(subMesh, "Rig Mesh");
                                    }
                                }
                            }
                            break;

                        case LoadedReferencesCompactIndex.EdgeKindClipReferencingController when clipTarget != null:
                            (referencingControllerNodes ??= new HashSet<int>()).Add(edge.SourceNode);
                            break;
                    }
                }
            }

            if (clipTarget != null && referencingControllerNodes != null)
            {
                foreach (var controllerNode in referencingControllerNodes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var ctrlIncoming = graph.GetIncomingEdgeIds(controllerNode);
                    for (var c = 0; c < ctrlIncoming.Length; c++)
                    {
                        ref readonly var ctrlEdge = ref graph.GetEdge(ctrlIncoming[c]);
                        if (!ctrlEdge.HasAuxData || ctrlEdge.AuxIndex != LoadedReferencesCompactIndex.EdgeKindAnimatorController)
                        {
                            continue;
                        }

                        var (animScopeId, animPathId) = compactIndex.GetNodeKey(ctrlEdge.SourceNode);
                        if (!compactIndex.TryResolveFile(animScopeId, out var animFile)
                            || animFile == null
                            || !animFile.TryGetObject(animPathId, out var animObj)
                            || animObj is not Animator anim
                            || anim.m_Avatar == null
                            || anim.m_Avatar.IsNull)
                        {
                            continue;
                        }

                        var avatarItem = BuildReferenceItemFromPPtr(
                            anim.assetsFile,
                            anim.m_Avatar.m_FileID,
                            anim.m_Avatar.m_PathID,
                            "Target Avatar (via Controller)",
                            AssetReferenceDirection.References,
                            ClassIDType.Avatar,
                            projectIndex);
                        if (avatarItem != null)
                        {
                            referencesOut(avatarItem);
                        }
                    }
                }
            }

            return true;
        }

        private static void CollectIncomingReferencesFromLoadedFiles(
            IReadOnlyList<SerializedFile> loadedFiles,
            string targetUniqueId,
            SerializedFile? targetFile,
            long targetPathId,
            AssetStudio.Object? targetObj,
            ProjectIndex? projectIndex,
            Action<AssetReferenceItem> referencedByOut,
            Action<AssetReferenceItem> referencesOut,
            CancellationToken cancellationToken)
        {
            var meshTarget = targetObj as Mesh;
            var avatarTarget = targetObj as Avatar;
            var clipTarget = targetObj as AnimationClip;
            var referencingControllerIds = clipTarget != null ? new HashSet<string>(StringComparer.Ordinal) : null;
            var animatorCandidates = clipTarget != null ? new List<Animator>() : null;

            for (var f = 0; f < loadedFiles.Count; f++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var file = loadedFiles[f];
                if (file == null)
                {
                    continue;
                }

                var objectsSnapshot = file.SnapshotObjects();

                for (var i = 0; i < objectsSnapshot.Length; i++)
                {
                    if ((i & 0xFF) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    var candidate = objectsSnapshot[i];
                    if (candidate == null || ReferenceEquals(candidate, targetObj))
                    {
                        continue;
                    }

                    if (animatorCandidates != null
                        && candidate is Animator clipAnimator
                        && clipAnimator.m_Controller != null
                        && !clipAnimator.m_Controller.IsNull
                        && clipAnimator.m_Avatar != null
                        && !clipAnimator.m_Avatar.IsNull)
                    {
                        animatorCandidates.Add(clipAnimator);
                    }

                    bool MatchesPPtr<T>(PPtr<T>? pptr) where T : AssetStudio.Object
                    {
                        return pptr != null
                            && !pptr.IsNull
                            && pptr.m_PathID == targetPathId
                            && pptr.TryGetAssetsFile(out var referencedFile)
                            && (targetFile != null
                                ? ReferenceEquals(referencedFile, targetFile)
                                : string.Equals(AssetHandle.BuildUniqueID(referencedFile, targetPathId), targetUniqueId, StringComparison.Ordinal));
                    }

                    void AddUsedBy(AssetStudio.Object source, string relation)
                    {
                        var item = BuildReferenceItemFromObject(source, relation, AssetReferenceDirection.ReferencedBy);
                        if (!string.Equals(item.AssetUniqueId, targetUniqueId, StringComparison.Ordinal))
                        {
                            if (referencingControllerIds != null && item.AssetType is ClassIDType.AnimatorController or ClassIDType.AnimatorOverrideController)
                                referencingControllerIds.Add(item.AssetUniqueId);
                            referencedByOut(item);
                        }
                    }

                    void AddUses(AssetStudio.Object target, string relation)
                    {
                        var item = BuildReferenceItemFromObject(target, relation, AssetReferenceDirection.References);
                        if (!string.Equals(item.AssetUniqueId, targetUniqueId, StringComparison.Ordinal))
                        {
                            referencesOut(item);
                        }
                    }

                    switch (candidate)
                    {
                        case Material mat:
                            if (MatchesPPtr(mat.m_Shader))
                            {
                                AddUsedBy(mat, "Shader");
                            }
                            if (MatchesPPtr(mat.m_Parent))
                            {
                                AddUsedBy(mat, "Child Material");
                            }
                            if (mat.m_SavedProperties?.m_TexEnvs != null)
                            {
                                foreach (var kv in mat.m_SavedProperties.m_TexEnvs)
                                {
                                    if (MatchesPPtr(kv.Value?.m_Texture))
                                    {
                                        var slot = string.IsNullOrWhiteSpace(kv.Key) ? "Texture" : kv.Key;
                                        AddUsedBy(mat, $"Material ({slot})");
                                    }
                                }
                            }
                            break;

                        case Sprite sprite:
                            if (MatchesPPtr(sprite.m_SpriteAtlas))
                            {
                                AddUsedBy(sprite, "SpriteAtlas");
                            }
                            if (sprite.m_RD != null)
                            {
                                if (MatchesPPtr(sprite.m_RD.texture))
                                {
                                    AddUsedBy(sprite, "Sprite Texture");
                                }
                                if (MatchesPPtr(sprite.m_RD.alphaTexture))
                                {
                                    AddUsedBy(sprite, "Sprite Alpha Texture");
                                }
                                if (sprite.m_RD.secondaryTextures != null)
                                {
                                    foreach (var sec in sprite.m_RD.secondaryTextures)
                                    {
                                        if (MatchesPPtr(sec?.texture))
                                        {
                                            AddUsedBy(sprite, string.IsNullOrWhiteSpace(sec?.name) ? "Sprite Secondary Texture" : $"Sprite ({sec!.name})");
                                        }
                                    }
                                }
                            }
                            break;

                        case SpriteAtlas atlas:
                            if (atlas.m_PackedSprites != null)
                            {
                                for (var s = 0; s < atlas.m_PackedSprites.Length; s++)
                                {
                                    if (MatchesPPtr(atlas.m_PackedSprites[s]))
                                    {
                                        AddUsedBy(atlas, "Packed in SpriteAtlas");
                                        break;
                                    }
                                }
                            }
                            if (atlas.m_RenderDataMap != null)
                            {
                                foreach (var data in atlas.m_RenderDataMap.Values)
                                {
                                    if (MatchesPPtr(data.texture) || MatchesPPtr(data.alphaTexture))
                                    {
                                        AddUsedBy(atlas, "SpriteAtlas Texture");
                                        break;
                                    }
                                }
                            }
                            break;

                        case AssetStudio.Font font:
                            if (MatchesPPtr(font.m_Texture))
                            {
                                AddUsedBy(font, "Font Atlas");
                            }
                            if (MatchesPPtr(font.m_DefaultMaterial))
                            {
                                AddUsedBy(font, "Font Default Material");
                            }
                            break;

                        case MeshFilter mf:
                            if (MatchesPPtr(mf.m_Mesh))
                            {
                                AddUsedBy(mf, "MeshFilter");
                                if (TryGetLoadedGameObject(mf.m_GameObject, out var go))
                                {
                                    AddUsedBy(go, "GameObject (via MeshFilter)");
                                    if (meshTarget != null && go.m_MeshRenderer?.m_Materials != null)
                                    {
                                        for (var m = 0; m < go.m_MeshRenderer.m_Materials.Length; m++)
                                        {
                                            var matPtr = go.m_MeshRenderer.m_Materials[m];
                                            var matItem = BuildReferenceItemFromPPtr(
                                                go.m_MeshRenderer.assetsFile,
                                                matPtr.m_FileID,
                                                matPtr.m_PathID,
                                                $"SubMesh {m} Material",
                                                AssetReferenceDirection.References,
                                                ClassIDType.Material,
                                                projectIndex);
                                            if (matItem != null)
                                            {
                                                referencesOut(matItem);
                                            }
                                        }
                                    }
                                }
                            }
                            if (MatchesPPtr(mf.m_GameObject))
                            {
                                AddUsedBy(mf, "Component");
                            }
                            break;

                        case SkinnedMeshRenderer smr:
                            if (MatchesPPtr(smr.m_Mesh))
                            {
                                AddUsedBy(smr, "SkinnedMeshRenderer");
                                if (TryGetLoadedGameObject(smr.m_GameObject, out var go))
                                {
                                    AddUsedBy(go, "GameObject (via SkinnedMeshRenderer)");
                                }
                                if (meshTarget != null && smr.m_Materials != null)
                                {
                                    for (var m = 0; m < smr.m_Materials.Length; m++)
                                    {
                                        var matPtr = smr.m_Materials[m];
                                        var matItem = BuildReferenceItemFromPPtr(
                                            smr.assetsFile,
                                            matPtr.m_FileID,
                                            matPtr.m_PathID,
                                            $"SubMesh {m} Material",
                                            AssetReferenceDirection.References,
                                            ClassIDType.Material,
                                            projectIndex);
                                        if (matItem != null)
                                        {
                                            referencesOut(matItem);
                                        }
                                    }
                                }
                            }
                            if (smr.m_Materials != null)
                            {
                                for (var m = 0; m < smr.m_Materials.Length; m++)
                                {
                                    if (MatchesPPtr(smr.m_Materials[m]))
                                    {
                                        AddUsedBy(smr, $"Material[{m}]");
                                        if (TryGetLoadedObject(smr.m_Mesh, out var smrMesh))
                                        {
                                            AddUsedBy(smrMesh, $"Mesh (SubMesh {m})");
                                        }
                                        break;
                                    }
                                }
                            }
                            if (MatchesPPtr(smr.m_GameObject))
                            {
                                AddUsedBy(smr, "Component");
                            }
                            break;

                        case MeshRenderer mr:
                            if (mr.m_Materials != null)
                            {
                                for (var m = 0; m < mr.m_Materials.Length; m++)
                                {
                                    if (MatchesPPtr(mr.m_Materials[m]))
                                    {
                                        AddUsedBy(mr, $"Material[{m}]");
                                        if (TryGetLoadedGameObject(mr.m_GameObject, out var mrGo)
                                            && mrGo.m_MeshFilter != null
                                            && TryGetLoadedObject(mrGo.m_MeshFilter.m_Mesh, out var mrMesh))
                                        {
                                            AddUsedBy(mrMesh, $"Mesh (SubMesh {m})");
                                        }
                                        break;
                                    }
                                }
                            }
                            if (MatchesPPtr(mr.m_GameObject))
                            {
                                AddUsedBy(mr, "Component");
                            }
                            break;

                        case Animator animator:
                            if (MatchesPPtr(animator.m_Avatar))
                            {
                                AddUsedBy(animator, "Animator Avatar");
                                if (TryGetLoadedGameObject(animator.m_GameObject, out var animGo))
                                {
                                    AddUsedBy(animGo, "Animator GameObject");
                                    if (avatarTarget != null)
                                    {
                                        var subtreeMeshes = new List<Mesh>();
                                        var subtreeRenderers = new List<Renderer>();
                                        AssetExportService.CollectSubtreeMeshesAndRenderers(animGo, subtreeMeshes, subtreeRenderers);
                                        foreach (var subMesh in subtreeMeshes)
                                        {
                                            AddUses(subMesh, "Rig Mesh");
                                        }
                                    }
                                }
                            }
                            if (MatchesPPtr(animator.m_Controller))
                            {
                                AddUsedBy(animator, "Animator Controller");
                            }
                            if (MatchesPPtr(animator.m_GameObject))
                            {
                                AddUsedBy(animator, "Component");
                            }
                            break;

                        case AnimatorController controller:
                            if (controller.m_AnimationClips != null)
                            {
                                for (var c = 0; c < controller.m_AnimationClips.Length; c++)
                                {
                                    if (MatchesPPtr(controller.m_AnimationClips[c]))
                                    {
                                        AddUsedBy(controller, "AnimatorController Clip");
                                        break;
                                    }
                                }
                            }
                            if (controller.m_StateMachineBehaviours != null)
                            {
                                for (var b = 0; b < controller.m_StateMachineBehaviours.Length; b++)
                                {
                                    if (MatchesPPtr(controller.m_StateMachineBehaviours[b]))
                                    {
                                        AddUsedBy(controller, "StateMachineBehaviour");
                                        break;
                                    }
                                }
                            }
                            break;

                        case AnimatorOverrideController overrideController:
                            if (MatchesPPtr(overrideController.m_Controller))
                            {
                                AddUsedBy(overrideController, "Override Controller");
                            }
                            if (overrideController.m_Clips != null)
                            {
                                foreach (var pair in overrideController.m_Clips)
                                {
                                    if (MatchesPPtr(pair?.m_OriginalClip))
                                    {
                                        AddUsedBy(overrideController, "Original Clip");
                                        break;
                                    }
                                    if (MatchesPPtr(pair?.m_OverrideClip))
                                    {
                                        AddUsedBy(overrideController, "Override Clip");
                                        break;
                                    }
                                }
                            }
                            break;

                        case Animation legacyAnim:
                            if (legacyAnim.m_Animations != null)
                            {
                                for (var c = 0; c < legacyAnim.m_Animations.Length; c++)
                                {
                                    if (MatchesPPtr(legacyAnim.m_Animations[c]))
                                    {
                                        AddUsedBy(legacyAnim, "Legacy Animation");
                                        break;
                                    }
                                }
                            }
                            break;

                        case AnimationClip otherClip:
                            if (otherClip.m_PPtrCurves != null)
                            {
                                var matched = false;
                                foreach (var curve in otherClip.m_PPtrCurves)
                                {
                                    if (curve?.curve == null) continue;
                                    foreach (var keyframe in curve.curve)
                                    {
                                        if (MatchesPPtr(keyframe?.value))
                                        {
                                            AddUsedBy(otherClip, string.IsNullOrWhiteSpace(curve.attribute) ? "PPtr Curve" : $"Animation ({curve.attribute})");
                                            matched = true;
                                            break;
                                        }
                                    }
                                    if (matched) break;
                                }
                            }
                            break;

                        case GameObject go:
                            if (go.m_Components != null)
                            {
                                for (var c = 0; c < go.m_Components.Length; c++)
                                {
                                    if (MatchesPPtr(go.m_Components[c]))
                                    {
                                        AddUsedBy(go, "Owning GameObject");
                                        break;
                                    }
                                }
                            }
                            break;

                        case VideoPlayer vp:
                            if (MatchesPPtr(vp.m_VideoClip))
                            {
                                AddUsedBy(vp, "VideoPlayer");
                            }
                            break;

                        case MonoBehaviour mb:
                            if (MatchesPPtr(mb.m_Script))
                            {
                                AddUsedBy(mb, "Script Instance");
                            }
                            if (MatchesPPtr(mb.m_GameObject))
                            {
                                AddUsedBy(mb, "Component");
                            }
                            break;
                    }
                }
            }

            // Single-pass enrichment: resolve target Avatars from Animator candidates gathered during the scan above.
            if (referencingControllerIds != null && referencingControllerIds.Count > 0 && animatorCandidates != null)
            {
                for (var i = 0; i < animatorCandidates.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var anim = animatorCandidates[i];
                    if (anim.m_Controller.TryGetAssetsFile(out var controllerFile)
                        && referencingControllerIds.Contains(AssetHandle.BuildUniqueID(controllerFile, anim.m_Controller.m_PathID)))
                    {
                        var avatarItem = BuildReferenceItemFromPPtr(
                            anim.assetsFile,
                            anim.m_Avatar.m_FileID,
                            anim.m_Avatar.m_PathID,
                            "Target Avatar (via Controller)",
                            AssetReferenceDirection.References,
                            ClassIDType.Avatar,
                            projectIndex);
                        if (avatarItem != null)
                        {
                            referencesOut(avatarItem);
                        }
                    }
                }
            }
        }

        private sealed class PrefixNode
        {
            public readonly PrefixNode? Parent;
            public readonly string Key;
            public readonly int ArrayIndex;

            public PrefixNode(PrefixNode? parent, string key, int arrayIndex = -1)
            {
                Parent = parent;
                Key = key;
                ArrayIndex = arrayIndex;
            }

            public string Format()
            {
                var chain = new List<PrefixNode>(8);
                for (var current = this; current != null; current = current.Parent)
                {
                    chain.Add(current);
                }

                var sb = new System.Text.StringBuilder(chain.Count * 16);
                for (var i = chain.Count - 1; i >= 0; i--)
                {
                    var node = chain[i];
                    if (node.ArrayIndex >= 0)
                    {
                        sb.Append('[');
                        sb.Append(node.ArrayIndex.ToString(CultureInfo.InvariantCulture));
                        sb.Append(']');
                    }
                    else
                    {
                        if (sb.Length > 0)
                        {
                            sb.Append('.');
                        }

                        sb.Append(node.Key);
                    }
                }

                return sb.ToString();
            }
        }

        private static void ExtractGenericPPtrsFromDictionary(
            IDictionary dict,
            string prefix,
            SerializedFile sourceFile,
            string selfUniqueId,
            ProjectIndex? projectIndex,
            Action<AssetReferenceItem> referencesOut,
            CancellationToken cancellationToken)
        {
            var rootPrefix = string.IsNullOrEmpty(prefix) ? null : new PrefixNode(null, prefix);
            var stack = new Stack<(IDictionary Dict, PrefixNode? Prefix)>();
            stack.Push((dict, rootPrefix));

            while (stack.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (currentDict, currentPrefix) = stack.Pop();

                if (TryReadPPtrFields(currentDict, out var fileId, out var pathId))
                {
                    if (pathId != 0)
                    {
                        var formatted = currentPrefix?.Format();
                        var label = string.IsNullOrWhiteSpace(formatted) ? "PPtr" : $"PPtr ({formatted})";
                        var item = BuildReferenceItemFromPPtr(
                            sourceFile,
                            fileId,
                            pathId,
                            label,
                            AssetReferenceDirection.References,
                            ClassIDType.UnknownType,
                            projectIndex,
                            AssetReferenceEvidenceKind.TypeTree);
                        if (item != null && !string.Equals(item.AssetUniqueId, selfUniqueId, StringComparison.Ordinal))
                        {
                            referencesOut(item);
                        }
                    }

                    continue;
                }

                var children = new List<(IDictionary Dict, PrefixNode? Prefix)>();
                foreach (DictionaryEntry entry in currentDict)
                {
                    var key = entry.Key?.ToString() ?? string.Empty;
                    if (key is "m_Script" or "m_GameObject")
                    {
                        continue;
                    }

                    var value = entry.Value;
                    if (value is IDictionary childDict)
                    {
                        children.Add((childDict, new PrefixNode(currentPrefix, key)));
                    }
                    else if (value is IEnumerable enumerable and not string)
                    {
                        PrefixNode? keyNode = null;
                        var elemIdx = 0;
                        foreach (var elem in enumerable)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (elem is IDictionary elemDict)
                            {
                                keyNode ??= new PrefixNode(currentPrefix, key);
                                children.Add((elemDict, new PrefixNode(keyNode, string.Empty, elemIdx)));
                            }

                            elemIdx++;
                        }
                    }
                }

                for (var c = children.Count - 1; c >= 0; c--)
                {
                    stack.Push(children[c]);
                }
            }
        }

        private static bool TryReadPPtrFields(IDictionary dict, out int fileId, out long pathId)
        {
            fileId = 0;
            pathId = 0;
            if (dict.Count != 2)
            {
                return false;
            }

            if (!dict.Contains("m_FileID") || !dict.Contains("m_PathID"))
            {
                return false;
            }

            var rawFile = dict["m_FileID"];
            var rawPath = dict["m_PathID"];
            switch (rawFile)
            {
                case int i:
                    fileId = i;
                    break;
                case long l when l >= int.MinValue && l <= int.MaxValue:
                    fileId = (int)l;
                    break;
                case uint ui when ui <= int.MaxValue:
                    fileId = (int)ui;
                    break;
                default:
                    return false;
            }

            switch (rawPath)
            {
                case long l:
                    pathId = l;
                    break;
                case int i:
                    pathId = i;
                    break;
                case uint ui:
                    pathId = ui;
                    break;
                case ulong ul when ul <= long.MaxValue:
                    pathId = (long)ul;
                    break;
                default:
                    return false;
            }

            return true;
        }

        private static AssetReferenceItem? BuildReferenceItemFromPPtr(
            SerializedFile? sourceFile,
            int fileId,
            long pathId,
            string relation,
            AssetReferenceDirection direction,
            ClassIDType fallbackType,
            ProjectIndex? projectIndex,
            AssetReferenceEvidenceKind? evidenceOverride = null)
        {
            if (pathId == 0)
            {
                return null;
            }

            SerializedFile? targetFile = null;
            string serializedFileName = string.Empty;
            var hasExternalEntry = false;
            if (sourceFile != null)
            {
                var pointer = new PPtr<AssetStudio.Object>(fileId, pathId, sourceFile);
                if (pointer.TryGetAssetsFile(out targetFile))
                {
                    serializedFileName = targetFile.fileName;
                    if (targetFile.TryGetObject(pathId, out var loadedObj) && loadedObj != null)
                    {
                        return BuildReferenceItemFromObject(
                            loadedObj,
                            relation,
                            direction,
                            evidenceOverride ?? AssetReferenceEvidenceKind.DirectPPtr);
                    }
                }
                else if (fileId > 0 && sourceFile.m_Externals != null && fileId - 1 < sourceFile.m_Externals.Count)
                {
                    hasExternalEntry = true;
                    var ext = sourceFile.m_Externals[fileId - 1];
                    serializedFileName = NormalizeExternalFileName(ext?.fileName, ext?.pathName);
                }
            }

            string uniqueId = targetFile != null ? AssetHandle.BuildUniqueID(targetFile, pathId) : string.Empty;
            var handle = projectIndex?.GetHandle(uniqueId);
            if (handle != null)
            {
                return new AssetReferenceItem
                {
                    AssetUniqueId = handle.UniqueID,
                    Name = !string.IsNullOrWhiteSpace(handle.Name) ? handle.Name : $"{handle.Type} ({handle.PathID})",
                    AssetType = handle.Type,
                    TypeName = AssetItem.GetCachedTypeString(handle.Type),
                    Relation = relation,
                    PathId = handle.PathID,
                    SerializedFileName = handle.SerializedFileName ?? serializedFileName,
                    Direction = direction,
                    EvidenceKind = evidenceOverride ?? AssetReferenceEvidenceKind.DirectPPtr,
                    ResolutionStatus = AssetReferenceResolutionStatus.Resolved,
                    IsResolved = true,
                    Confidence = 1.0f
                };
            }

            var resolvedType = fallbackType;
            var foundInObjectInfo = false;
            if (targetFile != null && targetFile.ObjectInfoDic != null && targetFile.ObjectInfoDic.TryGetValue(pathId, out var objInfo))
            {
                resolvedType = (ClassIDType)objInfo.classID;
                foundInObjectInfo = true;
            }

            var isResolved = foundInObjectInfo;
            var evidence = evidenceOverride ?? (hasExternalEntry
                ? AssetReferenceEvidenceKind.ExternalFile
                : (targetFile != null ? AssetReferenceEvidenceKind.DirectPPtr : AssetReferenceEvidenceKind.Unknown));
            var status = isResolved
                ? AssetReferenceResolutionStatus.Resolved
                : AssetReferenceResolutionStatus.Missing;

            var typeName = resolvedType != ClassIDType.UnknownType
                ? AssetItem.GetCachedTypeString(resolvedType)
                : "Object";
            return new AssetReferenceItem
            {
                AssetUniqueId = uniqueId,
                Name = $"{typeName} ({pathId.ToString(CultureInfo.InvariantCulture)})",
                AssetType = resolvedType,
                TypeName = typeName,
                Relation = relation,
                PathId = pathId,
                SerializedFileName = serializedFileName,
                Direction = direction,
                EvidenceKind = evidence,
                ResolutionStatus = status,
                IsResolved = isResolved,
                Confidence = isResolved ? 1.0f : 0.0f
            };
        }

        private static AssetReferenceItem BuildReferenceItemFromObject(
            AssetStudio.Object obj,
            string relation,
            AssetReferenceDirection direction,
            AssetReferenceEvidenceKind evidenceKind = AssetReferenceEvidenceKind.DirectPPtr)
        {
            var uniqueId = obj.assetsFile != null
                ? AssetHandle.BuildUniqueID(obj.assetsFile, obj.m_PathID)
                : $"runtime:{obj.type}:{obj.m_PathID.ToString(CultureInfo.InvariantCulture)}";

            return new AssetReferenceItem
            {
                AssetUniqueId = uniqueId,
                Name = GetObjectDisplayName(obj),
                AssetType = obj.type,
                TypeName = AssetItem.GetCachedTypeString(obj.type),
                Relation = relation,
                PathId = obj.m_PathID,
                SerializedFileName = obj.assetsFile?.fileName ?? string.Empty,
                Direction = direction,
                EvidenceKind = evidenceKind,
                ResolutionStatus = AssetReferenceResolutionStatus.Resolved,
                IsResolved = true,
                Confidence = 1.0f
            };
        }

        private static bool TryGetLoadedGameObject(PPtr<GameObject>? pptr, out GameObject gameObject)
        {
            return TryGetLoadedObject(pptr, out gameObject);
        }

        private static bool TryGetLoadedObject<T>(PPtr<T>? pptr, out T result) where T : AssetStudio.Object
        {
            result = null!;
            if (pptr == null || pptr.IsNull)
            {
                return false;
            }

            if (pptr.TryGetAssetsFile(out var sourceFile)
                && sourceFile != null
                && sourceFile.TryGetObject(pptr.m_PathID, out var existing)
                && existing is T typed)
            {
                result = typed;
                return true;
            }

            return false;
        }

        private static string GetObjectDisplayName(AssetStudio.Object? obj)
        {
            if (obj == null)
            {
                return string.Empty;
            }

            switch (obj)
            {
                case NamedObject named when !string.IsNullOrWhiteSpace(named.m_Name):
                    return named.m_Name;
                case GameObject go when !string.IsNullOrWhiteSpace(go.m_Name):
                    return go.m_Name;
                case MonoBehaviour mb when !string.IsNullOrWhiteSpace(mb.m_Name):
                    return mb.m_Name;
                case MonoBehaviour mb when TryGetLoadedObject(mb.m_Script, out var script) && !string.IsNullOrWhiteSpace(script.m_ClassName):
                    return script.m_ClassName;
                case Component comp when TryGetLoadedGameObject(comp.m_GameObject, out var ownerGo) && !string.IsNullOrWhiteSpace(ownerGo.m_Name):
                    return $"{ownerGo.m_Name} ({obj.type})";
                default:
                    return $"{obj.type} ({obj.m_PathID.ToString(CultureInfo.InvariantCulture)})";
            }
        }

        private static string NormalizeExternalFileName(string? fileName, string? pathName)
        {
            var candidate = !string.IsNullOrWhiteSpace(fileName) ? fileName! : (pathName ?? string.Empty);
            if (string.IsNullOrWhiteSpace(candidate))
            {
                return string.Empty;
            }

            var normalized = candidate.Replace('\\', '/').TrimEnd('/');
            var slash = normalized.LastIndexOf('/');
            return slash >= 0 ? normalized.Substring(slash + 1) : normalized;
        }

        private static List<AssetReferenceItem> DeduplicateAndSort(
            List<AssetReferenceItem> items,
            string selfUniqueId,
            int maxItems)
        {
            if (items.Count == 0)
            {
                return new List<AssetReferenceItem>();
            }

            // Group identical targets so e.g. a Material using a Texture in both _MainTex and _EmissionMap
            // appears once with merged relation "_MainTex, _EmissionMap", while taking the entire
            // classification tuple atomically from the single highest-ranked link.
            var mergedByKey = new Dictionary<string, (AssetReferenceItem Best, AssetReferenceItem ClassificationWinner, long ClassificationRank, List<string> Relations)>(StringComparer.Ordinal);

            foreach (var item in items)
            {
                if (item == null)
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(selfUniqueId)
                    && string.Equals(item.AssetUniqueId, selfUniqueId, StringComparison.Ordinal))
                {
                    continue;
                }

                var key = !string.IsNullOrWhiteSpace(item.AssetUniqueId)
                    ? item.AssetUniqueId
                    : $"{item.SerializedFileName}#{item.PathId.ToString(CultureInfo.InvariantCulture)}";
                var rank = AssetReferenceBrowser.ComputeLinkRankKey(
                    item.EvidenceKind,
                    item.ResolutionStatus,
                    item.IsResolved,
                    item.Confidence);

                if (!mergedByKey.TryGetValue(key, out var entry))
                {
                    var relations = new List<string>(2);
                    if (!string.IsNullOrWhiteSpace(item.Relation))
                    {
                        relations.Add(item.Relation);
                    }
                    mergedByKey[key] = (item, item, rank, relations);
                }
                else
                {
                    // Prefer richer name / non-unknown type if duplicate arrived from a secondary source.
                    var best = entry.Best;
                    var replaceBest = (best.AssetType == ClassIDType.UnknownType && item.AssetType != ClassIDType.UnknownType)
                        || (string.IsNullOrWhiteSpace(best.Name) && !string.IsNullOrWhiteSpace(item.Name));
                    if (replaceBest)
                    {
                        best = item;
                    }

                    var winner = entry.ClassificationWinner;
                    var winnerRank = entry.ClassificationRank;
                    if (rank < winnerRank)
                    {
                        winner = item;
                        winnerRank = rank;
                    }

                    if (!string.IsNullOrWhiteSpace(item.Relation)
                        && !entry.Relations.Contains(item.Relation, StringComparer.OrdinalIgnoreCase))
                    {
                        entry.Relations.Add(item.Relation);
                    }

                    mergedByKey[key] = (best, winner, winnerRank, entry.Relations);
                }
            }

            var result = new List<AssetReferenceItem>(mergedByKey.Count);
            foreach (var entry in mergedByKey.Values)
            {
                var best = entry.Best;
                var winner = entry.ClassificationWinner;
                var relation = entry.Relations.Count > 0 ? string.Join(", ", entry.Relations) : best.Relation;
                result.Add(new AssetReferenceItem
                {
                    AssetUniqueId = best.AssetUniqueId,
                    Name = best.Name,
                    AssetType = best.AssetType,
                    TypeName = !string.IsNullOrWhiteSpace(best.TypeName)
                        ? best.TypeName
                        : AssetItem.GetCachedTypeString(best.AssetType),
                    Relation = relation,
                    PathId = best.PathId,
                    SerializedFileName = best.SerializedFileName,
                    Direction = best.Direction,
                    EvidenceKind = winner.EvidenceKind,
                    ResolutionStatus = winner.ResolutionStatus,
                    IsResolved = winner.IsResolved,
                    Confidence = winner.Confidence
                });
            }

            result.Sort((a, b) =>
            {
                var typeCmp = string.Compare(a.TypeName, b.TypeName, StringComparison.OrdinalIgnoreCase);
                if (typeCmp != 0) return typeCmp;
                var nameCmp = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
                if (nameCmp != 0) return nameCmp;
                return a.PathId.CompareTo(b.PathId);
            });

            if (result.Count > maxItems)
            {
                result.RemoveRange(maxItems, result.Count - maxItems);
            }

            return result;
        }
    }
}
